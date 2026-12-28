using System;
using System.IO;
using System.Linq;
using CircuitSuperExpand.RuntimeIntegration;
using CircuitSuperstars;
using CircuitSuperstars.TrackData;
using Newtonsoft.Json;
using UnityEngine;

namespace CircuitSuperExpand.AI
{
    public sealed partial class NativeCircuitAiPlugin
    {
        // Stock AI is deliberately absent from the package controller's cars dictionary.
        // Observe the native Free Race directly, only in a muted standalone test profile.
        private RacingTeamID[] gridRivals;
        private float nextGridCheck;
        private float openingObservedAt;
        private RacingTeamID[] pitPair;
        private readonly System.Collections.Generic.HashSet<RacingTeamID> servicedPair =
            new System.Collections.Generic.HashSet<RacingTeamID>();
        private void CheckOriginalGrid(RaceManager race)
        {
            if (race.LocalStageId == RaceStageID.RaceOpening && openingObservedAt==0) openingObservedAt=Time.realtimeSinceStartup;
            if (race.LocalStageId != RaceStageID.Countdown && race.LocalStageId != RaceStageID.Racing &&
                !(benchmark.gridStartOnly && race.LocalStageId == RaceStageID.RaceOpening && race.RacerData != null &&
                    Time.realtimeSinceStartup > openingObservedAt + 1f)) return;
            if (Time.realtimeSinceStartup < nextGridCheck) return;
            nextGridCheck = Time.realtimeSinceStartup + .25f;
            var data = race.RacerData;
            int count = benchmark.aiCount + 1;
            var markers = DynamicTrackData.VehicleSpawnMarkers;
            if (gridRivals == null)
            {
                var game = GameStateManager.Instance;
                bool pits = benchmark.track != "dirt-oval-track";
                if (game.ActiveTrackDescriptorID != benchmark.track || game.ActiveTrackPathIndex != benchmark.gridPath ||
                    OriginalRaceGrid.Active != (count > 12) || markers.Length != (count > 12 ? 24 : 12) ||
                    (DynamicTrackData.PitLaneData?.PitCrewSpawnMarkers?.Length ?? 0) != (pits ? 12 : 0) ||
                    data.StartPositionIndices.Count != count || data.NumRacers != count)
                    throw new InvalidOperationException("Incorrect original circuit race, roster, grid or service capacity.");
                var scene = markers[0].gameObject.scene;
                var staticScenery = scene.GetRootGameObjects().SelectMany(r=>r.GetComponentsInChildren<MeshRenderer>())
                    .Count(r=>r.enabled && r.isPartOfStaticBatch);
                var lamps = FindObjectsOfType<Light>().Count(l=>l.enabled && l.name.StartsWith("CSE floodlight ",StringComparison.Ordinal));
                File.WriteAllText(Path.Combine(benchmarkOutput,"original-scene.json"),JsonConvert.SerializeObject(new {
                    scene=scene.name, staticScenery, lamps, quality=QualitySettings.GetQualityLevel(), fidelity=AppSettings.Fidelity.Value.ToString()
                },Formatting.Indented));
                if ((Environment.GetEnvironmentVariable("CSE_TEST_FULL_NIGHT")=="1" && lamps==0) ||
                    (Environment.GetEnvironmentVariable("CSE_TEST_FIXED_NOON")=="1" && lamps!=0))
                    throw new InvalidOperationException("Unexpected active lamp count for the test time.");
                var ordered = data.StartPositionIndices.OrderBy(e => e.Value).ToArray();
                var crews = PitManager.Instance.PitCrewsByRacingTeamID;
                var spawned = FindObjectsOfType<AutomobilePipeline>().Where(c => c.cachedRacingTeamIDComponent != null)
                    .ToDictionary(c => c.cachedRacingTeamIDComponent.RacingTeamId);
                // The native manager registers an AI controller for local cars as well.
                var human = LocalPlayerManager.States[0].RacingTeamID;
                var rows = ordered.Select(e => new {
                    index=e.Value, id=e.Key.ToString(), box=pits ? crews[e.Key].pitBoxIndex : -1,
                    ai=e.Key!=human && RacerAiManager.Instance.IndexOfAi(e.Key)>=0,
                    offset=Vector3.Distance(spawned[e.Key].transform.position, markers[e.Value].position),
                    x=markers[e.Value].position.x,y=markers[e.Value].position.y,z=markers[e.Value].position.z
                }).ToArray();
                File.WriteAllText(Path.Combine(benchmarkOutput,"original-grid.json"),JsonConvert.SerializeObject(rows,Formatting.Indented));
                if (crews.Count != (pits ? count : 0) || rows.Where((r,i) => r.index!=i || r.box!=(pits ? i%12 : -1) || r.offset>1f).Any() ||
                    rows.Count(r=>r.ai)!=benchmark.aiCount || rows.Select(r=>r.id).Distinct().Count()!=count)
                    throw new InvalidOperationException("Start order, vehicle positions or shared pit assignments failed.");
                gridRivals=ordered.Where(e=>e.Key!=human).Select(e=>e.Key).ToArray();
                if (benchmark.gridPitPair)
                {
                    pitPair=gridRivals.GroupBy(id=>crews[id].pitBoxIndex).First(group=>group.Count()==2).ToArray();
                    pitTestRace=race;
                    foreach (var id in pitPair)
                    {
                        spawned[id].condition.Fuel=.45f;
                        pitTestPending.Add(spawned[id]);
                    }
                }
                StartCoroutine(CaptureOriginalGrid(markers));
            }
            if (benchmark.gridStartOnly)
            {
                WriteBenchmark("completed",null);
                benchmarkCompleted=true;
                benchmarkDoneAt=Time.realtimeSinceStartup;
                return;
            }
            if (race.LocalStageId != RaceStageID.Racing) return;
            if (benchmarkRaceAt==0) benchmarkRaceAt=Time.realtimeSinceStartup;
            if (pitPair!=null)
            {
                foreach (var id in pitPair)
                {
                    var crew=PitManager.Instance.PitCrewsByRacingTeamID[id];
                    var car=RacerAiManager.Instance.GetAutomobile(RacerAiManager.Instance.IndexOfAi(id));
                    if (crew.PitcrewState==PitCrew.PitCrewState.attending && car.condition.Fuel>.46f && servicedPair.Add(id))
                        File.AppendAllText(Path.Combine(benchmarkOutput,"original-service.jsonl"),
                            JsonConvert.SerializeObject(new { driver=id.ToString(), box=crew.pitBoxIndex,
                                seconds=Time.realtimeSinceStartup-benchmarkRaceAt, fuel=car.condition.Fuel })+Environment.NewLine);
                }
            }
            if (!gridRivals.All(id=>data.IsFinished(id))) return;
            if (pitPair!=null && servicedPair.Count!=2)
                throw new InvalidOperationException("The two AI partners did not both receive fuel in their shared box.");
            var times=gridRivals.Select(id=>new {id=id.ToString(),
                laps=data.AllLapTimes.Where(l=>l.racingTeamID==id).Select(l=>l.lapTime).ToArray()}).ToArray();
            File.WriteAllText(Path.Combine(benchmarkOutput,"original-laps.json"),JsonConvert.SerializeObject(times,Formatting.Indented));
            if (times.Any(t=>t.laps.Length!=benchmark.laps))
                throw new InvalidOperationException("Missing native race laps.");
            WriteBenchmark("completed",null);
            benchmarkCompleted=true;
            benchmarkDoneAt=Time.realtimeSinceStartup;
        }

        private System.Collections.IEnumerator CaptureOriginalGrid(Transform[] grid)
        {
            var cameraObject = new GameObject("original circuit test overview");
            var camera = cameraObject.AddComponent<Camera>();
            var rt = new RenderTexture(2048, 1024, 24);
            var image = new Texture2D(rt.width, rt.height, TextureFormat.RGB24, false);
            try
            {
                var center = (grid[0].position + grid[grid.Length - 1].position) * .5f;
                var direction = (grid[0].position - grid[grid.Length - 1].position).normalized;
                var side = Vector3.Cross(direction, Vector3.up).normalized;
                camera.transform.position = center + Vector3.up * 53f - side * 32f - direction * 10f;
                camera.transform.LookAt(center,side);
                camera.orthographic=true;
                camera.orthographicSize=23f;
                camera.targetTexture=rt;
                camera.cullingMask=~LayerMask.GetMask("UI","Minimap");
                yield return new WaitForEndOfFrame();
                var prior=RenderTexture.active;
                try
                {
                    RenderTexture.active=rt;
                    image.ReadPixels(new Rect(0,0,rt.width,rt.height),0,0);
                    image.Apply();
                    File.WriteAllBytes(Path.Combine(benchmarkOutput,"original-grid.png"),image.EncodeToPNG());
                }
                finally { RenderTexture.active=prior; }
            }
            finally
            {
                camera.targetTexture=null;
                Destroy(cameraObject); Destroy(image); rt.Release(); Destroy(rt);
            }
        }
    }
}
