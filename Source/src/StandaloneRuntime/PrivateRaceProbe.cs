using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using CircuitSuperstars;
using CircuitSuperstars.TrackData;
using FireCore;
using FireUI.Localization;
using HarmonyLib;
using Mirror;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public sealed partial class StandalonePlugin
    {
        // Only the isolated, authenticated two-client loopback harness can select
        // this case. Never grant access to a custom package or a live room here.
        public static bool IsOriginalGridProbe => IsVerifiedPrivateRuntime && context.privateOriginalGridProbe &&
            context.privateRaceProbe && !context.privateLive && context.privateTrackId == null &&
            context.mode.StartsWith("admission-",StringComparison.Ordinal) && UnityEngine.Application.isBatchMode;
        private static int ProbeCars => IsOriginalGridProbe ? 24 : 2;
        private const string GridProbeTrack = "thunder-valley-track";
        private const string GridProbePath = "Path-B-Reverse";
        private bool gridObserved;
        private bool privateRaceRequested, privateRaceReady, privateRaceAdvanced, privateRaceComplete;
        private readonly HashSet<string> privateRaceStages = new HashSet<string>();
        private int privateRacePhysicsTicks, privateRaceCars;
        private string privateRaceScenarioId, privateRaceResultId;
        private string[] privateRaceResultPlayers;
        private float privateRaceDuration;
        private string privateRaceLastStage;

        private static void InstallPrivateRaceProbePatches(Harmony harmony)
        {
            if (!context.mode.StartsWith("admission-", StringComparison.Ordinal) || !UnityEngine.Application.isBatchMode)
                throw new InvalidOperationException("Race probe is only valid in isolated headless admission modes.");
            Patch(harmony, typeof(AutomobilePlayerInput), "CalcPlayerInputs", nameof(NeutralPrivateProbeInput));
            if (context.mode == "admission-server")
            {
                Patch(harmony, typeof(GameStateManager), "InitializeFrontEndVehicleSelect", nameof(Skip));
                Patch(harmony, typeof(RaceUI), "PostRaceCoroutine", nameof(SkipPrivateServerResultsPresentation));
            }
        }

        private static bool NeutralPrivateProbeInput(AutomobileAIInput aiInput, ConnectedPlayerInput cpi, ref AutomobileInputs __result)
        {
            if (cpi == null || cpi.RewiredPlayer == null || aiInput.mode == AutomobileAIInput.AIMode.Drive) return true;
            __result = default(AutomobileInputs);
            __result.throttle.AsFloat = 0; __result.brake.AsFloat = 0; __result.steer.AsFloat = 0;
            __result.clutch = true; __result.respawn = false;
            return false;
        }

        private static bool SkipPrivateServerResultsPresentation(ref IEnumerator __result)
        { __result = EmptyPresentation(); return false; }
        private static IEnumerator EmptyPresentation() { yield break; }

        private static RaceScenario MakePrivateProbeScenario()
        {
            string selectedId = IsOriginalGridProbe ? GridProbeTrack : PrivateTrackId ?? "dirt-oval-track";
            var track = TrackDescriptors.All.Single(t => t != null && t.name == selectedId);
            if (IsOriginalGridProbe)
            {
                if (track.namedPaths[3].pathID != GridProbePath || !track.namedPaths[3].hasPitLane ||
                    !track.SelectablePathIndicesByContext[TrackPathVisiblityContext.FreePlay].Contains(3))
                    throw new InvalidOperationException("The alternate pit layout is unavailable.");
            }
            else if (track.sceneFileName != "Dirt Oval" || track.namedPaths == null || track.namedPaths.Length == 0
                || track.namedPaths[0].pathID != "Path-A" || !track.namedPaths[0].isPathClosed
                || track.namedPaths[0].dlcRequiredForVisibility != DlcId.None
                || (PrivateTrackId == null && !track.SelectablePathIndicesByContext[TrackPathVisiblityContext.FreePlay].Contains(0)))
                throw new InvalidOperationException("Probe circuit differs from its verified descriptor.");
            var scenario = new RaceScenario {
                id = FireGuid.NewGuid(), displayName = LocText.NonLocalized("Private lifecycle test"),
                raceConfigurations = new[] { new RaceConfiguration {
                    eventName = LocText.NonLocalized("Private lifecycle test"),
                    startConfiguration = new RaceStartConfiguration(StartOrderMode.ByLobbyOrder, StartPositionMode.StartingGrid, StartTimingMode.StationaryCountdown),
                    raceEndConditionConfig = new RaceEndConditionConfig(RaceEndConditionType.Timed, 10),
                    standingComparison = StandingComparisonType.NumLaps, penaltyMode = PenaltyMode.SpeedLimiter,
                    proximityGhostingMode = ProximityGhostingMode.None, wearCoefficients = AutomobileWearCoefficients.Zero
                } },
                trackDescriptorIDs = new[] { track.name }, trackPathIndices = new[] { 0 },
                vehicleTagPattern = TagPattern.Empty, aiTagPattern = TagPattern.Empty,
                numRacersToPadTo = 0, maximumRacerCount = 2, allowRestarts = false,
                statsAndRewardsMode = RaceScenarioStatsAndRewardsMode.None,
                recordingMode = RaceScenarioRecordingMode.RecordEachRace
            };
            if (IsOriginalGridProbe)
            {
                scenario.trackPathIndices[0] = 3;
                scenario.maximumRacerCount = scenario.numRacersToPadTo = ProbeCars;
                scenario.raceConfigurations[0].wearCoefficients = AutomobileWearCoefficients.One;
                scenario.vehicleTagPattern = TagPattern.Require("class-80s-grand-prix");
                scenario.aiTagPattern = TagPattern.Require("aitag-difficulty-superstar");
                scenario.aiCopiesHumanVehicleChoice = true;
            }
            if (PrivateTrackId != null)
            {
                var catalogue = Type.GetType("CircuitSuperExpand.RuntimeIntegration.CatalogueExperimentPlugin, CircuitSuperExpand.RuntimeIntegration", true);
                var prepare = catalogue.GetMethod("PreparePrivateScenario", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                if (prepare == null) throw new InvalidOperationException("Circuit runtime does not support private scenario preparation.");
                prepare.Invoke(null, new object[] { scenario });
            }
            return scenario;
        }

        private void UpdatePrivateRaceProbe(bool server, GameStateManager state)
        {
            if (privateRaceComplete) return;
            if (!privateRaceRequested)
            {
                if (!File.Exists(SessionFile("-race-start"))) return;
                if (state.IsTransitioning || !state.IsGameStateValid) return;
                if (PrivateTrackId != null && !TrackDescriptors.All.Any(t => t != null && t.name == PrivateTrackId)) return;
                privateRaceRequested = true;
                if (IsOriginalGridProbe && !server) PrivateRaceSnapshots.RegisterClient();
                if (server)
                {
                    var scenario = MakePrivateProbeScenario();
                    GameFlowManager.SetGameFlow(new GameFlow { repeats = false, nodes = new List<GameFlowNode> {
                        GameFlowNode.SetRaceScenario(scenario), GameFlowNode.VehicleSelect(0, 0), GameFlowNode.Race(),
                        GameFlowNode.DesignRaceScenario(RaceScenarioDesignerType.Normal)
                    } }, 0);
                }
            }
            if (state.GameState == GameState.FrontEndVehicleSelect && !state.IsTransitioning && state.IsGameStateValid)
            {
                if (!server && !privateRaceReady && NetworkClient.ready && ConnectedClient.FindLocalClient() != null)
                {
                    if (IsOriginalGridProbe)
                        RacingTeamConfigurationManager.ClientSetVehicleDescriptorId(LocalPlayerManager.States[0].RacingTeamID,
                            CalcChecksum.ForString("80s-gp-generic"));
                    ConnectedClient.FindLocalClient().ClientReadyForRace(0, true);
                    privateRaceReady = true;
                }
                if (server && !privateRaceAdvanced && ConnectedClient.Registry.Values.Sum(c => c.NumPlayers) == 2
                    && ConnectedClient.Registry.Values.All(c => c.CalcAllPlayersReadyForRace()))
                {
                    privateRaceAdvanced = true;
                    GameFlowManager.ForceFinishCurrentTimer();
                }
            }
            var manager = RaceManager.Instance;
            if (manager != null)
            {
                string stage = manager.LocalStageId.ToString();
                privateRaceStages.Add(stage);
                privateRacePhysicsTicks = System.Math.Max(privateRacePhysicsTicks, manager.PhysicsTicksSinceRaceStart);
                if (manager.RacerData != null) privateRaceCars = System.Math.Max(privateRaceCars, manager.RacerData.RacingTeamIDs.Count);
                if (privateRaceLastStage != stage)
                {
                    privateRaceLastStage = stage;
                    Logger.LogInfo("Private race probe stage: " + stage);
                    WriteAdmissionFile(Path.Combine(evidence, "race-progress.json"), new {
                        pid = Process.GetCurrentProcess().Id, stage, state = state.GameState.ToString(),
                        physicsTicks = privateRacePhysicsTicks, cars = privateRaceCars,
                        clientStages = manager.ClientStageIDs.ToDictionary(p => p.Key.ToString(), p => p.Value.ToString()) });
                }
                if (IsOriginalGridProbe && !gridObserved && stage == "Racing" && manager.PhysicsTicksSinceRaceStart > 10)
                {
                    var starts = DynamicTrackData.VehicleSpawnMarkers;
                    var boxes = DynamicTrackData.PitLaneData?.PitCrewSpawnMarkers;
                    var crews = PitManager.Instance.PitCrewsByRacingTeamID;
                    var order = manager.RacerData.StartPositionIndices.OrderBy(p => p.Value).ToArray();
                    if (starts.Length != 24 || order.Length != 24 || boxes?.Length != 12 || crews.Count != 24 ||
                        order.Where((p,i) => p.Value != i || crews[p.Key].pitBoxIndex != i%12).Any())
                        throw new InvalidOperationException("The online original grid or crew assignments differ.");
                    var proof = new {
                        track = state.ActiveTrackDescriptorID, path = state.ActiveTrackPathIndex,
                        scene = starts[0].gameObject.scene.name,
                        positions = starts.Select(t => new[]{t.position.x,t.position.y,t.position.z}).ToArray(),
                        boxes = boxes.Select(b => new[]{b.position.x,b.position.y,b.position.z}).ToArray(),
                        order = order.Select(p => new {id=p.Key.ToString(), box=crews[p.Key].pitBoxIndex}).ToArray(),
                        lamps = UnityEngine.Object.FindObjectsOfType<UnityEngine.Light>().Count(l => l.enabled &&
                            l.name.StartsWith("CSE floodlight ",StringComparison.Ordinal)),
                        staticScenery = starts[0].gameObject.scene.GetRootGameObjects()
                            .SelectMany(r => r.GetComponentsInChildren<UnityEngine.MeshRenderer>())
                            .Count(r => r.enabled && r.isPartOfStaticBatch),
                        fidelity = AppSettings.Fidelity.Value.ToString(),
                        quality = UnityEngine.QualitySettings.GetQualityLevel()
                    };
                    WriteAdmissionFile(SessionFile("-original-grid.json"),proof);
                    gridObserved = true;
                }
                var result = state.CurrentRaceResult;
                if ((stage == "RaceScoring" || stage == "PostRace") && result != null && result.racerResults.Length == ProbeCars
                    && state.RaceScenarioResult != null && state.ChosenRaceScenario != null)
                {
                    var scenarioId = state.ChosenRaceScenario.id;
                    var resultId = state.RaceScenarioResult.resultID;
                    privateRaceScenarioId = PrivatePlayerId.Encode(scenarioId.front, scenarioId.back);
                    privateRaceResultId = PrivatePlayerId.Encode(resultId.front, resultId.back);
                    privateRaceDuration = result.durationSeconds;
                    var people = ConnectedClient.Registry.Values.SelectMany(c => c.playerRacingTeamIDs).ToArray();
                    privateRaceResultPlayers = result.racerResults.Where(r => people.Contains(r.racingTeamID)).Select(r => PrivatePlayerId.Encode(r.racingTeamID.value.front, r.racingTeamID.value.back)).OrderBy(id => id).ToArray();
                }
            }
            if (state.GameState != GameState.FrontEndDesignRaceScenario || !state.IsGameStateValid || state.IsTransitioning
                || GameFlowManager.IndexInFlow != 3 || !privateRaceStages.Contains("Racing")
                || !privateRaceStages.Contains("RaceScoring") || !privateRaceStages.Contains("PostRace")
                || privateRacePhysicsTicks <= 0 || privateRaceCars != ProbeCars || (IsOriginalGridProbe && !gridObserved) || privateRaceResultPlayers == null) return;
            var report = new { status = "passed", pid = Process.GetCurrentProcess().Id, context.instanceId,
                role = server ? "server" : "client", trackId = IsOriginalGridProbe ? GridProbeTrack : PrivateTrackId ?? "dirt-oval-track",
                trackPath = IsOriginalGridProbe ? GridProbePath : "Path-A",
                trackContentSha256 = context.privateTrackContentSha256,
                scenarioId = privateRaceScenarioId, resultId = privateRaceResultId, players = privateRaceResultPlayers,
                stages = privateRaceStages.OrderBy(s => s).ToArray(), physicsTicks = privateRacePhysicsTicks, cars = privateRaceCars,
                durationSeconds = privateRaceDuration, returnedToRoom = true,
                steamInitializationCalls, unexpectedSteamCalls, nativeGameExceptions,
                limitation = "Stationary headless players completed a bounded native race lifecycle on loopback. No driven laps, visual presentation or Internet reachability proven." };
            WriteAdmissionFile(Path.Combine(evidence, "race-result.json"), report);
            WriteAdmissionFile(SessionFile("-race-complete.json"), report);
            privateRaceComplete = true;
        }
    }
}
