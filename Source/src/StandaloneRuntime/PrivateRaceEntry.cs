using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using CircuitSuperstars;
using CircuitSuperstars.TrackData;
using HarmonyLib;
using Mirror;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public sealed partial class StandalonePlugin
    {
        private static void InstallRaceEntryPatches(Harmony harmony)
        {
            if (!IsPrivateLiveServer)
            {
                InstallHandoffClient(harmony);
                harmony.Patch(AccessTools.DeclaredMethod(typeof(ClientConnectionManager), "AddPlayersToRemoteGameCoroutine"),
                    postfix: new HarmonyMethod(typeof(StandalonePlugin), nameof(WaitForDriverGrant)));
                return;
            }
            InstallServerEntryPatches(harmony);
        }

        private static void InstallServerEntryPatches(Harmony harmony)
        {
            harmony.Patch(AccessTools.DeclaredMethod(typeof(CSNetworkManager), nameof(CSNetworkManager.OnServerDisconnect)),
                prefix: new HarmonyMethod(typeof(StandalonePlugin), nameof(ReleaseCoveredSeats)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(ConnectedClient), nameof(ConnectedClient.ServerRemovePlayerAtIndex)),
                transpiler: new HarmonyMethod(typeof(StandalonePlugin), nameof(KeepDisconnectedEntry)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(RacingTeamConfigurationManager), nameof(RacingTeamConfigurationManager.ServerAddPlayingConfig)),
                prefix: new HarmonyMethod(typeof(StandalonePlugin), nameof(RestoreReturningDriver)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(GameFlowManager), nameof(GameFlowManager.SetGameFlow)),
                transpiler: new HarmonyMethod(typeof(StandalonePlugin), nameof(FilterFlowConnections)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(NetworkManager), nameof(NetworkManager.ServerChangeScene)),
                transpiler: new HarmonyMethod(typeof(StandalonePlugin), nameof(FilterSceneBroadcast)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(GameFlowManager), nameof(GameFlowManager.AdvanceFlow)),
                prefix: new HarmonyMethod(typeof(StandalonePlugin), nameof(CheckGridBreak)));
        }

        // The stock coroutine starts a ten-second spawn countdown at transport
        // connect. Start it only after Mirror admission. Let the original unwind
        // on cancellation so the native disconnect callback clears its handle.
        private static void WaitForDriverGrant(ClientConnectionManager __instance, ref IEnumerator __result)
        {
            if (context?.privateLive == true && context.privateNativeSetup && instance?.roomAuthenticator != null)
                __result = WaitForDriverGrantRoutine(__instance, instance.roomAuthenticator, __result);
        }

        private static IEnumerator WaitForDriverGrantRoutine(ClientConnectionManager manager,
            PrivateRoomAuthenticator auth, IEnumerator original)
        {
            while (manager.ConnectionState == ClientConnectionState.ConnectingToRemoteGame
                && NetworkClient.isConnected && auth != null && !auth.ClientAccepted)
                yield return null;
            while (manager.ConnectionState == ClientConnectionState.ConnectingToRemoteGame &&
                NetworkClient.isConnected && auth != null && auth.LoadingRace && ConnectedClient.FindLocalClient() == null)
                yield return null;
            while (original.MoveNext()) yield return original.Current;
        }

        // Keep the transport's connection dictionary intact for keepalives,
        // disconnects and proofs. Only the native flow and handshake iterators
        // see this subset. The same filter covers joins during a scene swap.
        private static Dictionary<int, NetworkConnectionToClient> DriverConnections()
        {
            var all = NetworkServer.connections;
            if (!IsPrivateLiveServer || !context.privateNativeSetup || all.Values.All(c => c.isAuthenticated)) return all;
            return all.Where(pair => pair.Value.isAuthenticated).ToDictionary(pair => pair.Key, pair => pair.Value);
        }

        private static IEnumerable<CodeInstruction> FilterFlowConnections(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var field = AccessTools.Field(typeof(NetworkServer), nameof(NetworkServer.connections));
            var reads = code.Where(i => i.opcode == OpCodes.Ldsfld && Equals(i.operand, field)).ToList();
            if (reads.Count == 0) throw new MissingFieldException("Native scene connection list not found.");
            foreach (var read in reads)
            {
                read.opcode = OpCodes.Call;
                read.operand = AccessTools.DeclaredMethod(typeof(StandalonePlugin), nameof(DriverConnections));
            }
            return code;
        }

        private static IEnumerable<CodeInstruction> FilterSceneBroadcast(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var send = code.Single(i => i.opcode == OpCodes.Call && i.operand is MethodInfo m
                && m.DeclaringType == typeof(NetworkServer) && m.Name == nameof(NetworkServer.SendToAll));
            send.operand = AccessTools.DeclaredMethod(typeof(StandalonePlugin), nameof(SendDriverScene))
                .MakeGenericMethod(((MethodInfo)send.operand).GetGenericArguments());
            return code;
        }

        private static void SendDriverScene<T>(T scene, int channel, bool readyOnly) where T : struct, NetworkMessage
        {
            foreach (var driver in DriverConnections().Values)
                if (!readyOnly || driver.isReady) driver.Send(scene, channel);
        }

        private static bool StableCarSelection()
        {
            var state = GameStateManager.Instance;
            return state != null && state.GameState == GameState.FrontEndVehicleSelect
                && state.IsGameStateValid && !state.IsTransitioning && !state.InHandshakedTransition
                && RaceManager.Instance == null;
        }

        // A server-side substitute keeps the original racing ID in both the
        // playing roster and RacerData. Native scoring filters out dropped IDs.
        private readonly Dictionary<RacingTeamID, RacingTeamConfiguration> coveredDrivers =
            new Dictionary<RacingTeamID, RacingTeamConfiguration>();

        private static IEnumerable<CodeInstruction> KeepDisconnectedEntry(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            int start = code.FindIndex(i => i.Calls(AccessTools.PropertyGetter(typeof(RaceManager), nameof(RaceManager.Instance))));
            int drop = code.FindIndex(i => i.Calls(AccessTools.Method(typeof(RacingTeamConfigurationManager),
                nameof(RacingTeamConfigurationManager.ServerDropPlayingConfig))));
            if (start < 0 || drop <= start || code[drop-1].opcode != OpCodes.Ldloc_0 || !code.Skip(start).Take(drop-start).Any(i =>
                i.operand is MethodInfo m && m.Name == "RemoveRacer"))
                throw new InvalidOperationException("Unexpected server disconnect cleanup.");
            // Skip just the native car destruction, race removal and config
            // drop. Still destroy the old input object and release client lists.
            code[drop].operand = AccessTools.DeclaredMethod(typeof(StandalonePlugin), nameof(DropUnlessCovered));
            // Reuse the native null-race branch. Retain all incoming labels.
            code[start].opcode = OpCodes.Ldloc_0;
            code[start].operand = null;
            code.Insert(start+1, new CodeInstruction(OpCodes.Call,
                AccessTools.DeclaredMethod(typeof(StandalonePlugin), nameof(RaceForRemoval))));
            return code;
        }

        private static RaceManager RaceForRemoval(RacingTeamID id)
            => CoverDisconnectedDriver(id) ? null : RaceManager.Instance;

        private static void DropUnlessCovered(RacingTeamID id)
        {
            if (instance == null || !instance.coveredDrivers.ContainsKey(id))
                RacingTeamConfigurationManager.ServerDropPlayingConfig(id);
        }

        // CSNetworkManager destroys each still-listed car before its normal
        // player cleanup. Release covered seats first through that same cleanup
        // path so the manager sees only cars that should actually be destroyed.
        private static void ReleaseCoveredSeats(NetworkConnection conn)
        {
            if (conn?.identity == null || !RaceManager.Instance ||
                !conn.identity.TryGetComponent<ConnectedClient>(out var client)) return;
            for (int i=client.NumPlayers-1; i>=0; --i)
                if (CoverDisconnectedDriver(client.playerRacingTeamIDs[i]))
                    client.ServerRemovePlayerAtIndex(i);
        }

        private static bool CoverDisconnectedDriver(RacingTeamID id)
        {
            var state = GameStateManager.Instance;
            if (!IsPrivateLiveServer || !context.privateNativeSetup || instance == null || instance.liveStopping ||
                state == null || state.ChosenRaceScenario == null ||
                (state.GameState != GameState.Racing &&
                 !(state.GameState == GameState.FrontEndVehicleSelect && (state.IndexInRaceScenario > 0 || instance.seasonRoster != null)))) return false;
            return BeginDriverCover(state, id);
        }

        private static bool BeginDriverCover(GameStateManager state, RacingTeamID id)
        {
            var manager = ConfigurationManager();
            if (manager == null || !PlayingConfigNetIds(manager).TryGetValue(id, out uint netId) ||
                !NetworkIdentity.spawned.TryGetValue(netId, out var net) || !net ||
                !net.TryGetComponent<RacingTeamConfigurationComponent>(out var component)) return false;
            var config = component.racingTeamConfiguration;
            if (config.isAITeam) return instance.coveredDrivers.ContainsKey(id);
            instance.coveredDrivers[id] = config;
            config.isAITeam = true;
            config.cpiID = default;
            var race = RaceManager.Instance;
            try
            {
                var vehicle = VehicleDescriptors.All.FindByName(config.vehicleDescriptorID);
                var skill = TeamAiPool(state.ChosenRaceScenario.vehicleTagPattern, state.ChosenRaceScenario.aiTagPattern)
                    .Select(c => c.skill).FirstOrDefault(d => d != null);
                if (!skill && vehicle) skill = RacerAIDescriptors.ChooseRandomDescriptorFor(RacerAIDescriptors.Competitive, vehicle);
                config.aiDescriptorID = skill ? skill.name : "";
                component.NetworkracingTeamConfiguration = config;
                if (race && race.RacerData != null && race.RacerData.RacerIDs.ContainsKey(id))
                {
                    race.RacerData.ConnectedPlayerInputIDs[id] = default;
                    if (RacingTeamIDComponent.AutomobileRegistry.TryGetValue(id, out var car) && car)
                    {
                        car.playerInput.NetworkcpiID = 0;
                        car.playerInput.ServerInputOverride = null;
                        if (!race.RacerData.IsFinished(id))
                        {
                            car.aiInput.Networkmode = AutomobileAIInput.AIMode.Drive;
                            var tracks = Singleton<AITrackDataManager>.Instance;
                            if (skill && vehicle && tracks && RacerAiManager.Instance)
                            {
                                var path = tracks.ChooseRandomPathFor(vehicle, skill);
                                car.aiInput.StartAi(car, skill, path?.Spline,
                                    !state.ChosenRaceScenario.IsQualifier(state.IndexInRaceScenario));
                            }
                        }
                    }
                }
                instance.Logger.LogInfo("Private driver disconnected. AI covering reserved championship entry.");
            }
            catch (Exception error)
            {
                // Keep the original scoring identity even during scene teardown.
                component.NetworkracingTeamConfiguration = config;
                instance.Logger.LogWarning("Private AI cover during transition: " + error.Message);
            }
            return true;
        }

        private static bool RestoreReturningDriver(RacingTeamID racingTeamId, ref RacingTeamConfiguration config)
        {
            if (instance != null && instance.configuringCar != null && instance.configuringCar.Id == racingTeamId && !config.isAITeam)
            {
                instance.configuringCar.Driver = config;
                return false;
            }
            if (config.isAITeam || instance == null ||
                !instance.coveredDrivers.TryGetValue(racingTeamId, out var saved)) return true;
            // The new authenticated connection owns a new input object.
            saved.cpiID = config.cpiID;
            saved.racerName = config.racerName;
            config = saved;
            instance.coveredDrivers.Remove(racingTeamId);
            return true;
        }

        private static HashSet<string> LockedHumanIds() => activeTeams == null ? null :
            new HashSet<string>(teamSeats.Where(p => activeTeams.Driver(p.Value).StartsWith("H", StringComparison.Ordinal))
                .Select(p => instance.DriverIdentity(p.Key)), StringComparer.Ordinal);

        private PrivateGridEntry PlanGridEntry(RaceScenario scenario, RaceResult lastRace, out RacingTeamID[] padding,
            IEnumerable<PrivateRoomRoster> queued = null)
        {
            var configs = RacingTeamConfigurationManager.GatherPlayingConfigsById();
            padding = configs.Where(p => p.Value.isAITeam && !coveredDrivers.ContainsKey(p.Key) && (activeTeams == null ||
                    (teamSeats.TryGetValue(p.Key, out int seat) && activeTeams.Driver(seat).StartsWith("A", StringComparison.Ordinal))))
                .Select(p => p.Key)
                .OrderByDescending(id => lastRace?.IndexOfRacer(id) ?? -1)
                .ThenBy(TeamId, StringComparer.Ordinal).ToArray();
            if (seasonRoster != null) padding = SeasonMidfield(padding).Take(12-seasonRoster.Count).ToArray();
            return new PrivateGridEntry(queued ?? roomAuthenticator.QueuedRosters(), scenario.maximumRacerCount,
                scenario.numRacersToPadTo, configs.Count, padding.Length, seasonRoster ?? LockedHumanIds(),
                new HashSet<string>(coveredDrivers.Keys.Where(configs.ContainsKey).Select(DriverIdentity), StringComparer.Ordinal));
        }

        // Intercept the shared advance, including timer-driven advances. Never
        // allow the native ready timer to race a pending Mirror registration.
        private static bool CheckGridBreak()
        {
            if (!IsPrivateLiveServer || !context.privateNativeSetup || instance == null || instance.liveStopping)
                return true;
            var state = GameStateManager.Instance;
            if (state == null) return true;
            if (state.GameState == GameState.FrontEndVehicleSelect)
            {
                if (instance.pendingGrid.Count != 0 || instance.roomAuthenticator?.AllRostersRegistered != true) return false;
                instance.ConfirmSeasonCars();
                return true;
            }
            var flow = GameFlowManager.GameFlow;
            var scenario = state.ChosenRaceScenario;
            if (state.GameState == GameState.Racing && state.CurrentRaceResult != null
                && instance.roomAuthenticator?.WaitingDriverCount > 0 && scenario != null
                && state.IndexInRaceScenario + 1 < scenario.raceConfigurations.Length
                && flow?.nodes != null && GameFlowManager.IndexInFlow > 0
                && flow.nodes[GameFlowManager.IndexInFlow].nodeType == GameFlowNodeType.Race)
            {
                int vehicle = flow.nodes.FindLastIndex(GameFlowManager.IndexInFlow - 1,
                    node => node.nodeType == GameFlowNodeType.VehicleSelect);
                if (vehicle >= 0 && instance.PlanGridEntry(scenario, state.CurrentRaceResult, out _).Drivers > 0)
                {
                    // Re-choosing the scenario would zero the championship.
                    RaceScenarioState.Instance.SetIndexInScenario(state.IndexInRaceScenario + 1);
                    instance.liveRaceAdvanced = false;
                    GameFlowManager.SetGameFlow(flow, vehicle);
                    return false;
                }
            }
            return true;
        }

        private sealed class GridSwap
        {
            internal RacingTeamID ai;
            internal RacingTeamConfiguration config;
            internal string incoming;
        }
        private readonly List<GridSwap> pendingGrid = new List<GridSwap>();

        private void CompleteGridSwaps()
        {
            var humans = new HashSet<string>(TeamHumans());
            bool changed = false;
            foreach (var swap in pendingGrid)
            {
                // A failed admission must leave the original team intact.
                if (!humans.Contains("H" + swap.incoming) &&
                    !(DriverIdentity(swap.ai) == swap.incoming && humans.Contains("H"+TeamId(swap.ai))))
                {
                    RacingTeamConfigurationManager.ServerAddPlayingConfig(swap.ai, swap.config);
                    continue;
                }
                if (DriverIdentity(swap.ai) == swap.incoming) continue;
                PrivatePlayerId.TryDecode(swap.incoming, out ulong front, out ulong back);
                var id = new RacingTeamID(front, back);
                if (seasonRoster != null) AssignSeasonCar(swap.ai,id,swap.config);
                if (activeTeams == null) continue;
                int seat = teamSeats[swap.ai];
                teamSeats.Remove(swap.ai);
                teamSkills.Remove(swap.ai);
                activeTeams.SetDriver(seat, "H" + swap.incoming);
                driversBySeat[seat] = id;
                teamSeats[id] = seat;
                changed = true;
            }
            pendingGrid.Clear();
            if (!changed) return;
            PublishTeamChanges();
        }

        private void PublishTeamChanges()
        {
            // Keep the native scenario, host revision and per-seat awards intact.
            var view = serverPrivateLobbyView.Value;
            ReadTeamScenario(view.Payload, out _, out var native, out var day, out var enhanced);
            view.Payload = RaceSetupEnvelope.Pack(native, activeTeams, day, enhanced, seasonRoster!=null,previewEvent:seasonFirstEvent);
            serverPrivateLobbyView = view;
            privateLobbySentPeers.Clear();
            privateLobbyRetryAt = 0;
            UpdatePrivateLobbyNetwork();
        }

        private void ReserveGridCar(RacingTeamID id, string incoming)
        {
            RacingTeamConfigurationManager.TryGetPlayingConfig(id, out var config);
            pendingGrid.Add(new GridSwap { ai = id, config = config, incoming = incoming });
            RacingTeamConfigurationManager.ServerDropPlayingConfig(id);
        }

        private void AdmitWaitingDrivers(GameStateManager state)
        {
            if (state.InHandshakedTransition) return;
            if (StablePrivateLiveRoom())
            {
                seasonRoster=null; heldSeasonEvent=0; seasonCars.Clear();
                pendingGrid.Clear();
                coveredDrivers.Clear();
                // The last championship can have a smaller field than the
                // lobby. Its maximum must not cap new drivers after the podium.
                if (serverPrivateLobbyView?.Started == true && state.ChosenRaceScenario != null)
                {
                    // The host republishes its next draft. Do not send a new
                    // arrival the old championship's locked team assignment.
                    serverPrivateLobbyView = null;
                    RacingTeamConfigurationManager.ServerDestroyPlayingAndPaddingAiConfigs();
                    RaceScenarioState.Instance.SetRaceScenario(null, "Online room reopened");
                }
                roomAuthenticator.PromoteWatchers(_ => true);
                return;
            }
            if (liveRaceAdvanced || !StableCarSelection() || !roomAuthenticator.AllRostersRegistered
                || state.ChosenRaceScenario == null) return;
            if (pendingGrid.Count > 0) CompleteGridSwaps();
            if (roomAuthenticator.WaitingDriverCount == 0) return;
            var plan = PlanGridEntry(state.ChosenRaceScenario, state.PreviousRaceResult, out var padding);
            foreach (var returning in plan.Returns)
            {
                ReserveGridCar(coveredDrivers.Keys.First(id => DriverIdentity(id) == returning), returning);
            }
            for (int i = 0; i < plan.DropPadding; i++)
                ReserveGridCar(padding[i], plan.Replacements[i]);
            if (plan.Drivers > 0)
                Logger.LogInfo($"Private grid entry: event {state.IndexInRaceScenario + 1}, drivers {plan.Drivers}, AI replaced {plan.DropPadding}, returning {plan.Returns.Count}.");
            roomAuthenticator.PromoteWatchers(plan.Includes);
        }
    }
}
