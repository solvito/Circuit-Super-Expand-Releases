using System.Collections.Generic;
using System.Linq;
using CircuitSuperstars;
using CircuitSuperstars.TrackData;
using Cinemachine;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Playables;
using PackageTrackData=CircuitSuperExpand.TrackFormat.TrackData;

namespace CircuitSuperExpand.RuntimeIntegration
{
    public sealed partial class ProofSceneGeometry
    {
        private void BuildGridOverview(PackageTrackData data,CircuitSuperExpand.TrackFormat.Spawn[] starts,float[] cumulative,ref TrackRoutes.ExtraPathData extra)
        {
            if(physicsOnly||!CircuitSuperExpand.TrackFormat.BarrierGeometry.UsesExtendedFeatures(data))return;
            var root=Child("Authored grid overview",Root.transform);root.SetActive(false);
            // The native rig controls playback, fades and skipping. Its cart assumes
            // twelve slots, so drive the pose from animationT for all field sizes.
            var cart=Child("Grid overview dolly",root.transform).AddComponent<CinemachineDollyCart>();
            cart.enabled=false;
            var vcam=Child("Grid overview camera",cart.transform).AddComponent<CinemachineVirtualCamera>();
            vcam.Priority=100;vcam.m_Lens.FieldOfView=42f;
            var rig=root.AddComponent<GridCameraRig>();rig.cart=cart;rig.minAnimationPeriod=3;rig.maxAnimationPeriod=6;
            extra.preRaceDirector=null;extra.preRaceGridCameraRig=rig;
            var overview=root.AddComponent<PackageGridOverviewLifetime>();
            overview.Configure(rig, vcam, data.centreline.Select(Graded).ToArray(), cumulative, data.roadWidth, data.playerCameraYaw);
            overview.SetGrid(starts.Select(s=>Graded(s.position)).ToArray(), starts.Select(s=>s.yaw).ToArray());
            root.SetActive(true);
        }
    }

    public sealed class PackageGridOverviewLifetime : MonoBehaviour
    {
        private GridCameraRig rig;
        private CinemachineVirtualCamera gridCamera;
        private CinemachineVirtualCamera courseCamera;
        private Vector3[] gridPoints;
        private float[] gridYaw;
        private int occupied;
        private Transform stadium;
        private bool stadiumWelcome;
        private readonly Vector3[] shotCenters = new Vector3[3];
        private float courseDistance, courseYaw, panStart, panDuration;

        internal void Configure(GridCameraRig gridRig, CinemachineVirtualCamera gridView,
            Vector3[] line, float[] cumulative, float roadWidth, float yaw)
        {
            rig = gridRig;
            gridCamera = gridView;
            courseDistance = Mathf.Clamp(roadWidth * 3.6f, 28f, 46f);
            courseYaw = yaw;
            stadium = transform.parent?.Find("Circuit exterior/" + ExteriorScenery.StadiumMarker);
            // The scene is still inactive here. A failed exterior is deactivated
            // immediately, but Unity can defer its destruction until the next frame.
            if (stadium != null && !stadium.parent.gameObject.activeSelf) stadium = null;

            // Sample by lap distance so dense authoring points don't bias the shots.
            float length = cumulative[line.Length];
            Vector3 Sample(float distance)
            {
                distance = Mathf.Repeat(distance, length);
                int i = System.Array.BinarySearch(cumulative, distance);
                if (i >= 0) return line[i % line.Length];
                i = ~i - 1;
                return Vector3.Lerp(line[i], line[(i + 1) % line.Length],
                    Mathf.InverseLerp(cumulative[i], cumulative[i + 1], distance));
            }

            // Prefer a bend in each third, keeping clear of adjacent shot boundaries.
            float span = Mathf.Min(roadWidth, length / 24f);
            for (int shot = 0; shot < shotCenters.Length; shot++)
            {
                float best = -1f;
                for (int j = -8; j <= 8; j++)
                {
                    float d = length * (shot + .5f + j / 20f) / shotCenters.Length;
                    var center = Sample(d);
                    float score = Vector3.Angle(center - Sample(d - span), Sample(d + span) - center)
                        - Mathf.Abs(j) * .1f;
                    if (score <= best) continue;
                    best = score;
                    shotCenters[shot] = center;
                }
            }
        }

        internal void SetGrid(Vector3[] points, float[] yaw)
        {
            gridPoints = points;
            gridYaw = yaw;
            StartGrid(PlayingCount());
        }

        private int PlayingCount()
        {
            int count = RacingTeamConfigurationManager.IsValid ? RacingTeamConfigurationManager.NumPlayingConfigs : 0;
            if (count <= 0) count = GameStateManager.Instance?.ChosenRaceScenario?.numRacersToPadTo ?? 0;
            return count > 0 ? count : gridPoints.Length;
        }

        private void StartGrid(int count)
        {
            occupied = Mathf.Clamp(count, 1, gridPoints.Length);
            PositionGrid(0);
        }

        private Vector3 Row(int row)
        {
            int i = row * 2;
            // Keep the camera on the centre of the straight even on an odd last row.
            return (gridPoints[i] + gridPoints[Mathf.Min(i + 1, gridPoints.Length - 1)]) * .5f;
        }

        private void PositionGrid(float progress)
        {
            // Give the rear row time to appear through the fade, then reach pole
            // before RaceUI starts fading back to the player's camera.
            float t = Mathf.InverseLerp(.09f, .84f, progress);
            float u = (1f - t) * ((occupied - 1) / 2);
            int a = Mathf.FloorToInt(u), b = Mathf.CeilToInt(u);
            float yaw = Mathf.LerpAngle(gridYaw[2*a], gridYaw[2*b], u-a);
            var heading = Quaternion.Euler(0, yaw, 0);
            var focus = Vector3.Lerp(Row(a), Row(b), u-a) + heading * Vector3.forward * Mathf.Lerp(-2f, 2f, t);
            var rotation = Quaternion.Euler(46f, yaw + 13f, 0f);
            gridCamera.transform.localRotation = rotation;
            gridCamera.transform.localPosition = focus + rotation * (Vector3.back * 12f);
        }

        private void BeginWelcome(bool qualifying, double duration, ref GridCameraRig grid)
        {
            if (!qualifying && stadium == null) return;
            stadiumWelcome = !qualifying;
            BeginCoursePan(duration);
            // RaceUI plays the starting grid after the welcome fade. Retain its
            // reference for races, including when the player skips the welcome.
            if (qualifying) grid = null;
        }

        internal void BeginCoursePan(double duration)
        {
            if (courseCamera == null)
            {
                var shot = new GameObject("Qualifying circuit overview");
                shot.layer = gridCamera.gameObject.layer;
                shot.transform.SetParent(transform, false);
                courseCamera = shot.AddComponent<CinemachineVirtualCamera>();
                courseCamera.Priority = gridCamera.Priority;
                courseCamera.m_Lens.FieldOfView = 40f;
                courseCamera.m_Lens.FarClipPlane = gridCamera.m_Lens.FarClipPlane;
            }
            panDuration = duration > 0 && !double.IsInfinity(duration) ? (float)duration : 5f;
            panStart = Time.time;
            PositionCourseCamera(0f);
            gridCamera.enabled = false;
            courseCamera.gameObject.SetActive(true);
            gameObject.SetActive(true);
        }

        private void PositionCourseCamera(float progress)
        {
            float phase = Mathf.Clamp01(progress) * shotCenters.Length;
            int shot = Mathf.Min((int)phase, shotCenters.Length - 1);
            // La Diez is in the middle third of the lap. Qualifying retains the
            // opening and closing bends. Races use the entire welcome for the sweep.
            if (stadium != null && (stadiumWelcome || shot == 1))
            {
                PanOverStadium(stadiumWelcome ? progress : phase - shot);
                return;
            }
            float yaw = courseYaw + (shot - 1) * 32f + Mathf.SmoothStep(-5f, 5f, phase - shot);
            var rotation = Quaternion.Euler(55f, yaw, 0f);
            var offset = rotation * (Vector3.back * courseDistance);
            var cameraTransform = courseCamera.transform;
            cameraTransform.localPosition = shotCenters[shot] + offset;
            cameraTransform.localRotation = rotation;
        }

        private void PanOverStadium(float progress)
        {
            // Travel from the left goal to the right, keeping the shirt facing
            // the viewer. The shorter qualifying shot uses a gentler arc.
            float t = Mathf.SmoothStep(0f, 1f, progress);
            float sweep = stadiumWelcome ? 23f : 10f;
            float bearing = Mathf.Lerp(sweep, -sweep, t);
            float pitch = stadiumWelcome ? Mathf.Lerp(44f, 36f, t) : 40f;
            var view = stadium.rotation * Quaternion.Euler(pitch, bearing, 0f);
            var focus = stadium.TransformPoint(new Vector3(0f, 3.5f, 0f));
            // Leave room for the entire pitch at 4:3, including the three stars.
            float distance = 57f + 7f * (bearing / 23f) * (bearing / 23f);
            courseCamera.transform.SetPositionAndRotation(focus + view * (Vector3.back * distance), view);
        }

        private void RestoreGrid()
        {
            stadiumWelcome = false;
            if (courseCamera != null) courseCamera.gameObject.SetActive(false);
            gridCamera.enabled = true;
        }

        internal void Finish()
        {
            // Stop the camera even when native AlongTrack starts skipped GridCameraRig.Play.
            rig.Stop();
            RestoreGrid();
        }

        private void Update()
        {
            // Immediate starts can bypass the opening-stage camera handoff.
            var manager = RespawnManagerServer.Instance;
            if (manager != null && manager.IsRacing) { Finish(); return; }
            if (courseCamera != null && courseCamera.isActiveAndEnabled)
                PositionCourseCamera(Mathf.Clamp01((Time.time - panStart) / panDuration));
            else if (occupied > 0) PositionGrid(rig.animationT);
        }

        [HarmonyPatch(typeof(RaceUI), nameof(RaceUI.PreRaceCoroutine))]
        internal static class PreRaceIntroPatch
        {
            private static void Prefix(RaceUI __instance, ref GridCameraRig gridCamera, PlayableDirector[] preRaceDirectors)
            {
                if (gridCamera == null || !gridCamera.TryGetComponent<PackageGridOverviewLifetime>(out var overview)) return;
                var state = GameStateManager.Instance;
                var scenario = state?.ChosenRaceScenario;
                if (scenario?.raceConfigurations == null) return;
                if (preRaceDirectors != null && preRaceDirectors.Any(director => director != null)) return;

                overview.BeginWelcome(scenario.IsQualifier(state.IndexInRaceScenario),
                    __instance.welcomeDirector == null ? 0 : __instance.welcomeDirector.duration, ref gridCamera);
            }
        }

        [HarmonyPatch(typeof(GridCameraRig), nameof(GridCameraRig.Play))]
        internal static class GridPlayPatch
        {
            private static void Prefix(GridCameraRig __instance)
            {
                if (!__instance.TryGetComponent<PackageGridOverviewLifetime>(out var overview)) return;
                if (overview.stadiumWelcome) overview.RestoreGrid();
                if (overview.gridPoints != null) overview.StartGrid(overview.PlayingCount());
            }
        }

        [HarmonyPatch(typeof(RaceUI), nameof(RaceUI.EnsureGridCameraIsDisabled))]
        internal static class CameraHandoffPatch
        {
            private static void Postfix()
            {
                if (!DynamicTrackData.IsInitialized) return;
                var rig = DynamicTrackData.ExtraPathData.preRaceGridCameraRig;
                if (rig != null && rig.TryGetComponent<PackageGridOverviewLifetime>(out var overview)) overview.Finish();
            }
        }
    }

    // Scene-owned scaling of native settings, applied once and restored on unload.
    public sealed class PackageDrivingCamera : MonoBehaviour
    {
        internal float Scale=1;
        private readonly Dictionary<PlayerVehicleCamera,Vector3> originals=new Dictionary<PlayerVehicleCamera,Vector3>();
        private float nextPoll;
        private void Update()
        {
            if(Time.unscaledTime<nextPoll)return;nextPoll=Time.unscaledTime+.1f;
            var progress=RacerProgressManager.Instance;var manager=ViewportManager.Instance;
            if(progress==null||manager==null)return;
            foreach(var team in progress.racingTeamIds)
            {
                ViewportManager.Viewport viewport;if(!manager.TryFindViewport(team,out viewport))continue;
                var camera=viewport.playerVehicleCamera;
                if(camera==null||camera.GetTarget()==null||camera.GetTarget().gameObject.scene!=gameObject.scene||originals.ContainsKey(camera))continue;
                originals.Add(camera,new Vector3(camera.baseDistance,camera.distanceMultiplier,camera.maxDistance));
                camera.baseDistance*=Scale;camera.distanceMultiplier*=Scale;camera.maxDistance*=Scale;camera.ResetCamera();
                FeatureLog.Source.LogInfo("Authored driving camera distance scale="+Scale+"; base="+camera.baseDistance+"; speed multiplier="+camera.distanceMultiplier+"; maximum="+camera.maxDistance);
            }
        }
        private void OnDestroy()
        {
            foreach(var entry in originals)if(entry.Key!=null){entry.Key.baseDistance=entry.Value.x;entry.Key.distanceMultiplier=entry.Value.y;entry.Key.maxDistance=entry.Value.z;}
            originals.Clear();
        }
    }
}
