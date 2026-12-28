using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using CircuitSuperstars;
using FireCore;
using FireUI;
using FireUI.Localization;
using HarmonyLib;
using kcp2k;
using Mirror;
using Newtonsoft.Json;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public sealed partial class StandalonePlugin
    {
        private AdmissionConfiguration liveConfiguration;
        private PrivateRoomFileWorker<AdmissionConfiguration> liveFiles;
        private bool liveStartRequested;
        private long liveStatusRetries, livePitWriteFailures;
        private string liveCompletionState = "complete";
        private PrivateResultSeries liveSeries;
        private int liveReceipts;
        private bool liveIncomplete;
        private string CompletionState => liveIncomplete ? "incomplete" :
            liveFiles?.CompletionState(liveReceipts) ?? liveCompletionState;
        private IPEndPoint liveEndpoint;
        private bool liveStarted, liveReadyPublished, liveClientAdmitted, liveIdentityPublished;
        private bool liveStopping, liveStopInitiated, liveStopSucceeded = true;
        private bool liveStoppedReceiptWritten;
        private bool liveRaceAdvanced, liveTestReady;
        private double liveStartedAt, liveNextStatus, liveStopAt, liveStopRetryAt;
        private string liveStopReason, liveStartRequest;
        private int liveCompletedRaces;
        private double liveLaunchAt;
        private readonly PrivatePodiumReturn privatePodiumReturn = new PrivatePodiumReturn();

        private static bool IsPrivateLiveServer { get { return context != null && context.privateLive && context.mode == "private-server"; } }

        private static void ValidatePrivateLiveContext(string instanceRoot, bool isMain)
        {
            bool mode = context.mode == "private-server" || context.mode == "private-client";
            if (!mode)
            {
                if (context.privateLive || context.privateLiveTest || context.privateHeadlessClient)
                    throw new InvalidOperationException("Live-room flags are only valid for a private live role.");
                return;
            }
            bool server = context.mode == "private-server";
            string standaloneRoot = Path.GetDirectoryName(Path.GetDirectoryName(instanceRoot));
            if (!context.privateLive || context.privateRaceProbe || isMain
                || !Within(Path.Combine(standaloneRoot, "labs"), context.privateSessionDirectory)
                || !Directory.Exists(context.privateSessionDirectory)
                || !PrivateRoomTicket.IsHex(context.privateContentFingerprint, 64)
                || !Regex.IsMatch(context.privateTrackId ?? "", @"\Acse\.[a-z0-9][a-z0-9.-]{2,63}\z")
                || !PrivateRoomTicket.IsHex(context.privateTrackContentSha256, 64)
                || (server && (!Application.isBatchMode || context.privateHeadlessClient))
                || (!server && Application.isBatchMode != context.privateHeadlessClient))
                throw new InvalidOperationException("Private live room requires a separate role, profile and selected circuit.");
            if (context.privateLiveTest)
            {
                if (!Application.isBatchMode || (server ? context.instanceId != "live-test-server"
                    : !context.privateHeadlessClient || (context.instanceId != "live-test-client-1" && context.instanceId != "live-test-client-2")))
                    throw new InvalidOperationException("Automated live tests require the isolated test instance identities.");
            }
            else if (context.privateHeadlessClient || (server ? context.instanceId != "live-server"
                : !Regex.IsMatch(context.instanceId, @"\Alive-player-[0-9a-f]{16}\z")))
                throw new InvalidOperationException("Interactive private clients require a unique persistent player instance.");
            NoLinks(context.privateSessionDirectory);
        }

        private static void InstallPrivateLivePatches(Harmony harmony)
        {
            Patch(harmony, typeof(KcpConnection), "HandleTimeout", nameof(AllowPrivateLoadingTimeout));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(KcpConnection), nameof(KcpConnection.TickOutgoing)),
                prefix: new HarmonyMethod(typeof(StandalonePlugin), nameof(ExtendPrivateLoadingRetries)),
                finalizer: new HarmonyMethod(typeof(StandalonePlugin), nameof(RestoreTransportRetries)));
            PatchPrivateHandshakeDeadline(harmony, "ClientWaitForAllClients");
            PatchPrivateHandshakeDeadline(harmony, "HeadlessServerWaitForAllClients");
            // Early supervisor cancellation can precede AppSettings/player setup.
            // The stock close hook only emits official-service usage telemetry.
            Patch(harmony, typeof(PlayFabClientPlayStreamEvents), "OnClientCloseGame", nameof(AllowPrivateLiveCloseTelemetry));
            // Keep the native room state and synchronization; hide its unrelated
            // free-play designer on both roles. Vehicle choice remains native.
            Patch(harmony, typeof(GameStateManager), "InitializeFrontEndDesignRaceSequenceConfiguration", nameof(AllowNonPrivateLiveDesigner));
            FireUI.FireUIRootInputReceiver.IgnoreInputPredicates.Add(IgnorePrivateLiveMenuInput);
            if (IsPrivateLiveServer)
            {
                Patch(harmony, typeof(KcpServer), "Start", nameof(StartPrivateLiveServer));
                Patch(harmony, typeof(GameStateManager), "InitializeFrontEndVehicleSelect", nameof(Skip));
                Patch(harmony, typeof(RaceUI), "PostRaceCoroutine", nameof(HoldPrivateLiveServerResults));
                if(context.privateNativeSetup)Patch(harmony, typeof(Podium), "Start", nameof(SkipPrivateServerResultsPresentation));
            }
            else
            {
                Patch(harmony, typeof(CircuitSuperstars.ScenarioSetupUi.VehicleSelectPanel), "OnEnable", nameof(SelectAdmissionProfileContext));
                Patch(harmony, typeof(KcpClientConnection), "Connect", nameof(ValidatePrivateLiveClientEndpoint));
            }
            Patch(harmony, typeof(TrackBootstrapper), "Start", nameof(ValidatePrivateLiveRaceBootstrap));
            if(context.privateNativeSetup)
            {
                if (IsPrivateLiveServer) PrivateScenarioPart.InstallServer(harmony);
                InstallRaceEntryPatches(harmony);
                InstallPrivateNativeDesignerPatches(harmony);
                Patch(harmony,typeof(LocalPlayerConnectedClientSync),"OnPlayerStateChanged",nameof(UseNativeLocalPlayerSync));
                Patch(harmony,typeof(LocalPlayerJoinWidget),"TryConsumeInput",nameof(UseNativeLocalPlayerJoin));
                Patch(harmony,typeof(LocalPlayerDropButton),"OnPlayerActivateButton",nameof(UseNativeLocalPlayerSync));
                Patch(harmony,typeof(ServerCapacityUtil),"ServerHasCapacityForAdditionalPlayer",nameof(ShowNativeAdditionalPlayerAvailability));
                // A remote Skip advances only that client's flow. The server
                // owns the synchronized podium exit for the complete room.
                Patch(harmony, typeof(Podium), "Skip", nameof(AllowNonPrivateTournamentPodiumSkip));
            }
            if (context.privateLiveTest)
                Patch(harmony, typeof(AutomobilePlayerInput), "CalcPlayerInputs", nameof(NeutralPrivateProbeInput));
        }

        private static bool IgnorePrivateLiveMenuInput()
        {
            if (context == null || !context.privateLive) return false;
            if (IsPrivateLiveServer || context.privateHeadlessClient || instance?.seasonPrompt != null) return true;
            var state = GameStateManager.Instance;
            return state != null && state.GameState == GameState.FrontEndDesignRaceScenario
                && !(instance!=null&&instance.PrivateNativeDesignerVisible);
        }
        private static bool AllowNonPrivateLiveDesigner() { return context == null || !context.privateLive; }

        private static bool HasFixedPrivateLocalRoster() => context != null && context.privateLive && context.privateNativeSetup
            && instance != null && instance.liveStarted && !instance.liveStopping && !IsPrivateLiveServer;

        // The native input objects keep their slot during a controller disconnect.
        // LocalPlayerManager reattaches that slot when its controller returns.
        private static bool UseNativeLocalPlayerSync() => !HasFixedPrivateLocalRoster();

        private static bool UseNativeLocalPlayerJoin(InputEvent e, ref FireUIStackOperation stackOperation, ref IFireUIElement __result)
        {
            if (!HasFixedPrivateLocalRoster() || e.type != InputEventType.Enter) return true;
            stackOperation = FireUIStackOperation.None();
            __result = null;
            return false;
        }

        private static bool ShowNativeAdditionalPlayerAvailability(ref bool __result)
        {
            if (!HasFixedPrivateLocalRoster()) return true;
            __result = false;
            return false;
        }

        private static void PatchPrivateHandshakeDeadline(Harmony harmony, string coroutine)
        {
            var factory = AccessTools.DeclaredMethod(typeof(GameStateManager), coroutine);
            var iterator = factory?.GetCustomAttribute<IteratorStateMachineAttribute>()?.StateMachineType;
            var moveNext = iterator == null ? null : AccessTools.DeclaredMethod(iterator, "MoveNext");
            if (moveNext == null) throw new MissingMethodException(typeof(GameStateManager).FullName, coroutine + ".MoveNext");
            harmony.Patch(moveNext, transpiler: new HarmonyMethod(typeof(StandalonePlugin), nameof(UsePrivateHandshakeDuration)));
            if (IsPrivateLiveServer && context.privateNativeSetup && coroutine == "HeadlessServerWaitForAllClients")
                harmony.Patch(moveNext, transpiler: new HarmonyMethod(typeof(StandalonePlugin), nameof(FilterFlowConnections)));
        }

        private static IEnumerable<CodeInstruction> UsePrivateHandshakeDuration(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var nativeDuration = AccessTools.Field(typeof(AppConfig), nameof(AppConfig.serverMaxHandshakeDurationSeconds));
            var readDuration = code.Single(instruction => instruction.opcode == OpCodes.Ldfld && Equals(instruction.operand, nativeDuration));
            readDuration.opcode = OpCodes.Call;
            readDuration.operand = AccessTools.DeclaredMethod(typeof(StandalonePlugin), nameof(ReadHandshakeDuration));
            return code;
        }

        private static float ReadHandshakeDuration(AppConfig config)
        { return PrivateLoadingTimeout.HandshakeSeconds(context != null && context.privateLive, config.serverMaxHandshakeDurationSeconds); }

        private static bool AllowPrivateLoadingTimeout(uint time, uint ___lastReceiveTime)
        { return !PrivateLoadingTimeout.Defer(IsPrivateRaceLoading(), time, ___lastReceiveTime); }

        private static bool IsPrivateRaceLoading()
        {
            if (context == null || !context.privateLive) return false;
            var state = GameStateManager.Instance;
            if (state == null) return false;
            if (state.IsTransitioning || state.InHandshakedTransition) return true;
            // The scene handshake ends BEFORE WaitingForPreRace spawns cars.
            // Custom AI route construction can suspend the server network pump
            // here while clients wait for their first automobile spawn packets.
            var race = RaceManager.Instance;
            return state.GameState == GameState.Racing && race != null && race.LocalStageId == RaceStageID.WaitingForPreRace;
        }

        private static class KcpLoadingFields
        {
            internal static readonly AccessTools.FieldRef<Kcp, uint> RetryLimit =
                AccessTools.FieldRefAccess<Kcp, uint>("dead_link");
        }

        private static void ExtendPrivateLoadingRetries(Kcp ___kcp, Stopwatch ___refTime, uint ___lastReceiveTime, out uint? __state)
        {
            __state = null;
            if (!IsPrivateRaceLoading() || ___kcp == null
                || !PrivateLoadingTimeout.WithinGrace((uint)___refTime.ElapsedMilliseconds, ___lastReceiveTime)) return;
            // KCP's retry count can mark the link dead independently of the
            // silence deadline. Give loading peers more attempts per segment.
            ref uint retryLimit = ref KcpLoadingFields.RetryLimit(___kcp);
            __state = retryLimit;
            retryLimit = System.Math.Max(retryLimit, 40u);
        }

        private static void RestoreTransportRetries(Kcp ___kcp, uint? __state)
        {
            if (__state.HasValue) KcpLoadingFields.RetryLimit(___kcp) = __state.Value;
        }

        private static bool AllowPrivateLiveCloseTelemetry()
        { return !context.privateLive || AppBoot.IsBootComplete; }

        private static bool HoldPrivateLiveServerResults(RaceUI __instance, ref IEnumerator __result)
        {
            var scenarioState = RaceScenarioState.Instance;
            var scoringTables = scenarioState?.Scenario?.raceScoringTables;
            int raceIndex = scenarioState?.IndexInScenario ?? -1;
            bool showPoints = scoringTables != null && raceIndex >= 0 && raceIndex < scoringTables.Length
                && scoringTables[raceIndex] != RaceScoringTable.Empty;
            __result = PrivateLiveResultsHold(PrivateRaceResults.HoldSeconds(__instance.postRaceTableDisplayTime, showPoints, activeTeams != null));
            return false;
        }

        private static IEnumerator PrivateLiveResultsHold(double seconds)
        {
            yield return TimeSpan.FromSeconds(seconds);
            if (!IsPrivateLiveServer || !context.privateNativeSetup || instance == null) yield break;
            yield return instance.HoldChampionshipBreak();
        }

        private static bool AllowNonPrivateTournamentPodiumSkip()
        { return context == null || !context.privateLive || !context.privateNativeSetup; }

        private static void ValidatePrivateLiveRaceBootstrap()
        {
            if (!context.privateLive) return;
            bool native=context.privateNativeSetup;
            var state=GameStateManager.Instance;
            string active=state==null?null:state.ActiveTrackDescriptorID;
            bool custom=active!=null&&active.StartsWith("cse.",StringComparison.Ordinal);
            string hash=native&&context.privateTrackCatalogue!=null
                ?context.privateTrackCatalogue.FirstOrDefault(t=>t.trackId==active)?.contentSha256:context.privateTrackContentSha256;
            if ((native?(!LoadingAssignedCar && ConnectedClient.CalcTotalNumPlayers()<1):ConnectedClient.CalcTotalNumPlayers()!=2) || instance.roomAuthenticator == null
                || (IsPrivateLiveServer ? native?instance.roomAuthenticator.AcceptedCount<1:instance.roomAuthenticator.AcceptedCount!=2 : !instance.roomAuthenticator.ClientAccepted)
                || state == null || (!native&&active != context.privateTrackId)
                || (custom&&!CanUsePrivateTrack(active,hash,true)))
                throw new InvalidOperationException("Private race construction requires admitted players and an authorized circuit.");
        }

        private static IPAddress ParseLiveAddress(string text, bool server)
        { return ParseLiveAddress(text, server, context.privateLiveTest); }

        private static IPAddress ParseLiveAddress(string text, bool server, bool loopbackOnly)
        {
            IPAddress address;
            if (string.IsNullOrEmpty(text) || text.Trim() != text || text.IndexOfAny(new[] { '%', '[', ']' }) >= 0
                || !IPAddress.TryParse(text, out address))
                throw new InvalidOperationException("Private room endpoint must be an unscoped numeric IP address.");
            byte[] bytes = address.GetAddressBytes();
            bool allowed;
            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                bool wildcard = address.Equals(IPAddress.Any);
                allowed = address.ToString() == text && (wildcard ? server : bytes[0] != 0 && bytes[0] < 224);
            }
            else if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                bool wildcard = address.Equals(IPAddress.IPv6Any);
                bool globalOrPrivateUnicast = (bytes[0] & 0xe0) == 0x20 || (bytes[0] & 0xfe) == 0xfc;
                allowed = address.ScopeId == 0 && !address.IsIPv4MappedToIPv6 && !address.IsIPv6Multicast
                    && !address.IsIPv6LinkLocal && !address.IsIPv6SiteLocal
                    && (wildcard ? server : IPAddress.IsLoopback(address) || globalOrPrivateUnicast);
            }
            else allowed = false;
            if (!allowed || (loopbackOnly && !IPAddress.IsLoopback(address)))
                throw new InvalidOperationException("Private room endpoint is not an allowed unicast/listener address.");
            return address;
        }

        private static bool ValidatePrivateLiveClientEndpoint(ref string host, ushort port)
        {
            if (context == null || !context.privateLive || (context.mode != "private-client" && !instance.onlineAttached)) return true;
            var config = instance.liveConfiguration;
            if (config == null || port != config.port)
                throw new InvalidOperationException("Private client endpoint differs from its verified configuration.");
            // Mirror.Transport passes Uri.Host, which includes brackets for IPv6.
            // Give the original KCP numeric-resolution path a plain, verified host.
            string candidate = host != null && host.StartsWith("[", StringComparison.Ordinal)
                && host.EndsWith("]", StringComparison.Ordinal) ? host.Substring(1, host.Length - 2) : host;
            var expected = ParseLiveAddress(config.address, false);
            if (!ParseLiveAddress(candidate, false).Equals(expected))
                throw new InvalidOperationException("Private client destination changed during connection.");
            host = expected.ToString();
            return true;
        }

        private Func<AdmissionConfiguration, AdmissionConfiguration> RoomConfigurationReader(string path)
        {
            bool server = IsPrivateLiveServer, native = context.privateNativeSetup;
            bool loopbackOnly = context.privateLiveTest, steam = context.steamExpand;
            string fingerprint = context.privateContentFingerprint;
            return existing => ReadPrivateLiveConfiguration(path, existing, server, native, loopbackOnly, steam, fingerprint);
        }

        private static AdmissionConfiguration ReadPrivateLiveConfiguration(string path, AdmissionConfiguration existing,
            bool server, bool native, bool loopbackOnly, bool steam, string fingerprint)
        {
            NoLinks(path);
            string json = null;
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        if (stream.Length > 4096) throw new InvalidOperationException("Oversized private live configuration.");
                        using (var reader = new StreamReader(stream)) json = reader.ReadToEnd();
                    }
                    break;
                }
                catch (IOException error)
                {
                    if (attempt >= 4)
                    {
                        if (error is FileNotFoundException) return null;
                        throw;
                    }
                    System.Threading.Thread.Sleep(25);
                }
            }
            var config = JsonConvert.DeserializeObject<AdmissionConfiguration>(json);
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (config == null || !config.invitation || config.ticket != null || config.proofKey != null
                || config.port < 1024 || config.port > 65535 || !PrivateRoomTicket.IsHex(config.roomId, 32)
                || config.contentFingerprint != fingerprint
                || (server ? !PrivateRoomTicket.IsHex(config.signingKey, 64) || config.invitationKey != null
                    || config.expiresAt <= now || config.expiresAt - now > 60
                    : !PrivateRoomTicket.IsHex(config.invitationKey, 64) || config.signingKey != null
                        || !PrivateRoomTicket.IsHex(config.clientNonce, 32)))
                throw new InvalidOperationException("Private live configuration differs from its role or launch grant.");
            if(native&&(server?!PrivateRoomTicket.IsHex(config.ownerProofKey,64)
                :config.ownerProofKey!=null&&!PrivateRoomTicket.IsHex(config.ownerProofKey,64)))
                throw new InvalidOperationException("Native tournament owner authority is invalid.");
            var address = ParseLiveAddress(config.address, server, loopbackOnly);
            if (config.steamRelay && (server || !steam || !IPAddress.IsLoopback(address)))
                throw new InvalidOperationException("A Steam relay endpoint must be local to an Expand client.");
            if (existing != null && (config.address != existing.address || config.port != existing.port
                || config.roomId != existing.roomId || config.signingKey != existing.signingKey
                || config.invitationKey != existing.invitationKey || config.clientNonce != existing.clientNonce
                || config.ownerProofKey != existing.ownerProofKey
                || config.invitation != existing.invitation || config.contentFingerprint != existing.contentFingerprint
                || config.steamRelay != existing.steamRelay || config.publicRoom != existing.publicRoom
                || (!server && config.expiresAt != existing.expiresAt)))
                throw new InvalidOperationException("Private live endpoint, room or credentials changed during the session.");
            return config;
        }

        private PrivateRoomFileWorker<AdmissionConfiguration> OpenPrivateRoomFiles()
        {
            string prefix = Path.Combine(context.privateSessionDirectory, context.instanceId);
            string progress = Path.Combine(evidence, "live-progress.json");
            bool server = IsPrivateLiveServer;
            return new PrivateRoomFileWorker<AdmissionConfiguration>(liveConfiguration, RoomConfigurationReader(prefix + ".json"),
                () => ReadRoomCommands(prefix, server), snapshot => WriteRoomStatusFiles(prefix + "-status.json", progress, snapshot),
                snapshot => WriteAdmissionFile(prefix + "-pit-service.json", snapshot));
        }

        private static void WriteRoomStatusFiles(string path, string progress, object snapshot)
        {
            var json = JsonConvert.SerializeObject(snapshot, Formatting.Indented);
            WriteAdmissionText(path, json);
            // The controller consumes the session file. This second copy is diagnostic.
            try { WriteAdmissionText(progress, json); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static PrivateRoomCommand ReadRoomCommands(string prefix, bool server)
        {
            bool Exists(string path) { NoLinks(path); return File.Exists(path); }
            if (Exists(prefix + "-stop")) return PrivateRoomCommand.Stop;
            if (Exists(prefix + "-abort")) return PrivateRoomCommand.Abort;
            string start = prefix + "-start-race";
            if (!server || !Exists(start)) return PrivateRoomCommand.None;
            File.Delete(start);
            return PrivateRoomCommand.StartRace;
        }

        private static bool StartPrivateLiveServer(KcpServer __instance, ushort port)
        {
            if (!IsPrivateLiveServer) return true;
            var config = instance.liveConfiguration;
            if (config == null || port != config.port) throw new InvalidOperationException("Private listener differs from its verified configuration.");
            var socketField = AccessTools.Field(typeof(KcpServer), "socket");
            var endpointField = AccessTools.Field(typeof(KcpServer), "newClientEP");
            if (socketField == null || endpointField == null || socketField.GetValue(__instance) != null)
                throw new InvalidOperationException("Unexpected private KCP socket lifecycle.");
            var address = ParseLiveAddress(config.address, true);
            bool ipv6 = address.AddressFamily == AddressFamily.InterNetworkV6;
            var socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                if (ipv6) socket.DualMode = false;
                socket.Bind(new IPEndPoint(address, port));
                instance.liveEndpoint = (IPEndPoint)socket.LocalEndPoint;
                endpointField.SetValue(__instance, new IPEndPoint(ipv6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
                socketField.SetValue(__instance, socket);
            }
            catch { socket.Dispose(); throw; }
            return false;
        }

        private static GameFlow PrivateLiveRoomFlow()
        {
            return new GameFlow { repeats = false, nodes = new List<GameFlowNode> {
                GameFlowNode.DesignRaceScenario(RaceScenarioDesignerType.Normal) } };
        }

        private static bool StablePrivateLiveRoom()
        {
            var state = GameStateManager.Instance;
            return state != null && state.IsGameStateValid && !state.IsTransitioning && !state.InHandshakedTransition
                && state.GameState == GameState.FrontEndDesignRaceScenario && RaceManager.Instance == null;
        }

        private bool CanStartPrivateLiveRace()
        {
            int driverCount = ConnectedClient.CalcTotalNumPlayers();
            return IsPrivateLiveServer && liveStarted && !liveStopping && StablePrivateLiveRoom()
                && roomAuthenticator != null && roomAuthenticator.AllRostersRegistered && roomAuthenticator.WaitingDriverCount == 0
                && roomAuthenticator.AcceptedDriverCount == driverCount && PrivateLivePlayers().Length == driverCount
                && (context.privateNativeSetup ? driverCount >= 1 : driverCount == 2);
        }

        private static string[] PrivateLivePlayers()
        {
            return ConnectedClient.Registry.Values.SelectMany(c => c.playerRacingTeamIDs)
                .Select(id => PrivatePlayerId.Encode(id.value.front, id.value.back)).Distinct().OrderBy(id => id).ToArray();
        }

        private static PrivateRoomRoster GatherPrivateLocalRoster()
        {
            if (!context.privateNativeSetup)
            {
                var team = LocalPlayerManager.States[0].RacingTeamID.value;
                return PrivateRoomRoster.Single(PrivatePlayerId.Encode(team.front, team.back));
            }
            var seats = new string[PrivateRoomRoster.MaxSeats];
            foreach (var player in LocalPlayerManager.States)
            {
                if (player.Mode != LocalPlayerMode.Joined) continue;
                var team = player.RacingTeamID.value;
                seats[player.PlayerIndex] = PrivatePlayerId.Encode(team.front, team.back);
            }
            if (!PrivateRoomRoster.TryParse(string.Join(",", seats), out var roster))
                throw new InvalidOperationException("Join local drivers from the main menu before opening the private room.");
            return roster;
        }

        private void UpdatePrivateLiveSession(bool joined)
        {
            if (liveStopping) { UpdatePrivateLiveStop(); return; }
            if (liveFiles == null) liveFiles = OpenPrivateRoomFiles();
            // Status is bound to the immutable room identity from its first write,
            // including cancellation while the native client is still booting.
            var update = liveFiles.Configuration;
            bool changed = update != null && !ReferenceEquals(update, liveConfiguration);
            if (changed) liveConfiguration = update;
            var commands = liveFiles.TakeCommands();
            if ((commands & PrivateRoomCommand.Stop) != 0) RequestPrivateLiveStop("supervisor-stop", true);
            if ((commands & PrivateRoomCommand.Abort) != 0) RequestPrivateLiveStop("supervisor-abort", true);
            if (liveStopping) { UpdatePrivateLiveStop(); return; }
            if (liveFiles.Failure != null) throw new InvalidOperationException("Private room file worker failed.", liveFiles.Failure);
            if ((commands & PrivateRoomCommand.StartRace) != 0) liveStartRequested = true;
            if (nativeExceptions.RoomCount != 0) throw new InvalidOperationException("Native game exception during the private live session.");
            var state = GameStateManager.Instance;
            bool server = IsPrivateLiveServer;
            if (liveConfiguration == null)
            {
                if (clock.Elapsed.TotalSeconds > 120) throw new TimeoutException("Private room configuration was not supplied.");
                return;
            }
            WritePrivateLiveStatus(false);
            if (!liveStarted)
            {
                if (clock.Elapsed.TotalSeconds-liveLaunchAt > 120) throw new TimeoutException("Private room startup timed out.");
                if (!AppBoot.IsBootComplete || !joined || state == null || state.IsTransitioning || !state.IsGameStateValid
                    || state.GameState != GameState.FrontEndOffline || GameFlowManager.GameFlow != null) return;
                if (readyAt < 0) readyAt = clock.Elapsed.TotalSeconds;
                if (clock.Elapsed.TotalSeconds - readyAt < 2) return;
                if (!liveIdentityPublished)
                {
                    var team = LocalPlayerManager.States[0].RacingTeamID.value;
                    WriteAdmissionFile(SessionFile("-identity.json"), new { pid = Process.GetCurrentProcess().Id,
                        context.instanceId, playerId = PrivatePlayerId.Encode(team.front, team.back), platformUserId = PlatformId,
                        contentFingerprint = context.privateContentFingerprint });
                    liveIdentityPublished = true;
                }
                if (NetworkServer.active || NetworkClient.active) throw new InvalidOperationException("Private live role requires an inactive native network manager.");
                var manager = NetworkManager.singleton as CSNetworkManager;
                if (manager == null) throw new InvalidOperationException("Native race network manager is unavailable.");
                roomAuthenticator = manager.gameObject.AddComponent<PrivateRoomAuthenticator>();
                roomAuthenticator.Diagnostic = message => Logger.LogInfo(message);
                if(onlineAttached)onlinePreviousAuthenticator=manager.authenticator;
                manager.authenticator = roomAuthenticator;
                if (server)
                {
                    var sessionFiles = liveFiles;
                    roomAuthenticator.ConfigureServer(liveConfiguration.roomId, liveConfiguration.signingKey,
                        context.privateContentFingerprint, context.privateNativeSetup?12:2, liveConfiguration.expiresAt,
                        invitation: true, allowCouch: context.privateNativeSetup,
                        readSupervisorLease: () => sessionFiles.Configuration?.expiresAt);
                    roomAuthenticator.CanAcceptPlayer = () => !liveStopping && StablePrivateLiveRoom();
                    if (context.privateNativeSetup)
                    {
                        roomAuthenticator.CanWatch = () => !liveStopping && liveStarted;
                        roomAuthenticator.CoveredCarFor = roster => {
                            foreach (var id in coveredDrivers.Keys)
                                if (roster.Contains(DriverIdentity(id)) && RacingTeamIDComponent.AutomobileRegistry.TryGetValue(id, out var car) && car)
                                    return car.netId;
                            return 0;
                        };
                        roomAuthenticator.LockedOutOfCurrentTeams = roster => {
                            if (seasonRoster != null)
                                return roster.Encode().Split(',').Count(id => id.Length > 0 && !seasonRoster.Contains(id)) >
                                    System.Math.Min(12-seasonRoster.Count,SeasonMidfield(RacingTeamConfigurationManager.PlayingIds).Length);
                            var humans = LockedHumanIds();
                            return humans != null && roster.Encode().Split(',').Count(id => id.Length > 0 && !humans.Contains(id)) >
                                teamSeats.Values.Count(seat => activeTeams.Driver(seat).StartsWith("A", StringComparison.Ordinal));
                        };
                        roomAuthenticator.RegisterAtIntermission = () => !liveStopping && !liveRaceAdvanced && StableCarSelection();
                    }
                    var wrapper = manager.GetComponent<StatisticsTransportWrapper>();
                    var kcp = wrapper == null ? null : wrapper.wrappedTransport as KcpTransport;
                    if (kcp == null) throw new InvalidOperationException("Native private KCP transport missing.");
                    kcp.Port = (ushort)liveConfiguration.port;
                    manager.maxConnections = context.privateNativeSetup?16:8;
                    NetworkServer.dontListen = false;
                    manager.StartServer();
                    RegisterPrivateNativeScenarioServer();
                    if (liveEndpoint == null || liveEndpoint.Port != liveConfiguration.port
                        || !liveEndpoint.Address.Equals(ParseLiveAddress(liveConfiguration.address, true))
                        || !NetworkServer.active || NetworkClient.active)
                        throw new InvalidOperationException("Private listener did not bind its selected endpoint.");
                    GameFlowManager.SetGameFlow(PrivateLiveRoomFlow(), 0);
                    WriteAdmissionFile(SessionFile("-ready.json"), new { pid = Process.GetCurrentProcess().Id,
                        context.instanceId, role = "server", roomId = liveConfiguration.roomId,
                        address = liveEndpoint.Address.ToString(), port = liveEndpoint.Port,
                        serverActive = NetworkServer.active, networkClientActive = NetworkClient.active,
                        contentFingerprint = context.privateContentFingerprint, trackId = context.privateTrackId,
                        trackContentSha256 = context.privateTrackContentSha256 });
                    liveReadyPublished = true;
                }
                else
                {
                    LocalPlayerManager.SetProfileContextPlayer(1);
                    var roster = GatherPrivateLocalRoster();
                    roomAuthenticator.ConfigureInviteRoster(liveConfiguration.roomId, liveConfiguration.invitationKey,
                        context.privateContentFingerprint, roster, liveConfiguration.clientNonce);
                    ClientConnectionManager.Instance.ConnectToRemoteGame(liveConfiguration.address,
                        (ushort)liveConfiguration.port, ClientConnectionPingMode.None, roster.Count);
                    RegisterPrivateNativeScenarioClient();
                }
                liveStarted = true; liveStartedAt = clock.Elapsed.TotalSeconds;
            }
            if (changed && server && !roomAuthenticator.RenewLease(liveConfiguration.expiresAt))
                throw new InvalidOperationException("Private room supervisor or its sixty-second lease was lost.");
            if (server && !NetworkServer.active)
                throw new InvalidOperationException("Private server stopped unexpectedly.");
            if (context.privateNativeSetup && !server) UpdateHandoffClient();
            if (!server)
            {
                bool admitted = !liveReadyPublished && NetworkClient.active
                    && ClientConnectionManager.Instance.ConnectionState == ClientConnectionState.RemoteGame
                    && roomAuthenticator.ClientRosterRegistered(ConnectedClient.FindLocalClient());
                if (admitted) liveClientAdmitted = true;
                if (roomAuthenticator.Watch != null && NetworkClient.active) liveStartedAt = clock.Elapsed.TotalSeconds;
                if (admitted && (StablePrivateLiveRoom() || (context.privateNativeSetup && (StableCarSelection() || localHandoff?.Initialized == true))))
                {
                    WriteAdmissionFile(SessionFile("-ready.json"), new { pid = Process.GetCurrentProcess().Id,
                        context.instanceId, role = "client", roomId = liveConfiguration.roomId, connected = true,
                        contentFingerprint = context.privateContentFingerprint, trackId = context.privateTrackId,
                        trackContentSha256 = context.privateTrackContentSha256 });
                    liveReadyPublished = true;
                }
                if (!NetworkClient.active && clock.Elapsed.TotalSeconds - liveStartedAt > 2)
                {
                    bool wasConnected = liveClientAdmitted || roomAuthenticator.ClientStage == "watching";
                    RequestPrivateLiveStop(wasConnected ? "private-room-disconnected" : "private-admission-rejected", wasConnected);
                    UpdatePrivateLiveStop(); return;
                }
                if (!liveClientAdmitted && clock.Elapsed.TotalSeconds - liveStartedAt > 45)
                    throw new TimeoutException("Private room admission timed out.");
            }
            UpdatePrivateLiveRace(state);
            UpdatePrivateLobbyNetwork();
            ObservePrivatePitService();
        }

        private RaceScenario MakePrivateLiveScenario()
        {
            bool handoffProbe = context.privateLiveTest && context.privateNativeSetup && IsPrivateNativeHost;
            if (!handoffProbe && (!CanStartPrivateLiveRace() || PrivateTrackId == null))
                throw new InvalidOperationException("Two admitted players and the selected circuit are required to start a private race.");
            var track = TrackDescriptors.All.Single(t => t != null && t.name == context.privateTrackId);
            if (track.sceneFileName != "Dirt Oval" || track.namedPaths == null || track.namedPaths.Length != 1
                || track.namedPaths[0].pathID != "Path-A" || !track.namedPaths[0].isPathClosed)
                throw new InvalidOperationException("Selected private track descriptor is unavailable.");
            var scenario = new RaceScenario {
                id = FireGuid.NewGuid(), displayName = LocText.NonLocalized("Private race"),
                raceConfigurations = new[] { new RaceConfiguration {
                    eventName = LocText.NonLocalized("Private race"),
                    startConfiguration = new RaceStartConfiguration(StartOrderMode.ByLobbyOrder, StartPositionMode.StartingGrid, StartTimingMode.StationaryCountdown),
                    raceEndConditionConfig = new RaceEndConditionConfig(context.privateLiveTest ? RaceEndConditionType.Timed : RaceEndConditionType.LapRace,
                        context.privateLiveTest ? (handoffProbe ? 165 : PrivatePitProbeEnabled ? 120 : 10) : 3),
                    standingComparison = StandingComparisonType.NumLaps, penaltyMode = PenaltyMode.SpeedLimiter,
                    proximityGhostingMode = ProximityGhostingMode.None, wearCoefficients = PrivatePitProbeEnabled ? AutomobileWearCoefficients.One : AutomobileWearCoefficients.Zero
                } },
                trackDescriptorIDs = new[] { track.name }, trackPathIndices = new[] { 0 },
                vehicleTagPattern = SupportedCars(TagPattern.Empty), aiTagPattern = TagPattern.Empty,
                maximumRacerCount = handoffProbe ? 4 : 2, numRacersToPadTo = handoffProbe ? 4 : 0, allowRestarts = false,
                statsAndRewardsMode = RaceScenarioStatsAndRewardsMode.None, recordingMode = RaceScenarioRecordingMode.RecordEachRace
            };
            if (handoffProbe) return scenario;
            var catalogue = Type.GetType("CircuitSuperExpand.RuntimeIntegration.CatalogueExperimentPlugin, CircuitSuperExpand.RuntimeIntegration", true);
            var prepare = catalogue.GetMethod("PreparePrivateScenario", BindingFlags.Public | BindingFlags.Static);
            if (prepare == null) throw new InvalidOperationException("Private circuit preparation API is unavailable.");
            prepare.Invoke(null, new object[] { scenario });
            return scenario;
        }

        private void UpdatePrivateLiveRace(GameStateManager state)
        {
            bool server = IsPrivateLiveServer;
            if (server && liveStartRequested)
            {
                liveStartRequested = false;
                if(context.privateNativeSetup)
                {liveStartRequest="rejected: Choose the tournament in the native Race setup screen.";}
                else if (CanStartPrivateLiveRace())
                {
                    RaceScenario scenario;
                    if (TryPreparePrivateLiveScenario(out scenario))
                    {
                        liveStartRequest = "accepted";
                        GameFlowManager.SetGameFlow(new GameFlow { repeats = false, nodes = new List<GameFlowNode> {
                            GameFlowNode.SetRaceScenario(scenario), GameFlowNode.VehicleSelect(0, 0), GameFlowNode.Race(),
                            GameFlowNode.DesignRaceScenario(RaceScenarioDesignerType.Normal) } }, 0);
                    }
                }
                else { liveStartRequest = "rejected-not-ready"; Logger.LogWarning("Private race start refused until both players are in the room."); }
                WritePrivateLiveStatus(true);
            }
            if (state == null) return;
            if (!server && context.privateLiveTest && context.privateNativeSetup && liveReadyPublished &&
                IsPrivateNativeHost && StablePrivateLiveRoom() && nativeScenarioSequence == 0)
                SubmitPrivateNativeScenario(MakePrivateLiveScenario());
            if (server && context.privateNativeSetup)
            {
                UpdateHandoffServer(state);
                AdmitWaitingDrivers(state);
            }
            bool atPodium = state.GameState == GameState.Podium;
            if (privatePodiumReturn.Update(server && context.privateNativeSetup && !liveStopping, atPodium,
                server && atPodium && state.IsGameStateValid && !state.IsTransitioning && !state.InHandshakedTransition
                    && ConnectedClient.CalcTotalNumPlayers() > 0, clock.Elapsed.TotalSeconds))
            {
                Logger.LogInfo("Private tournament podium complete; returning connected players to race selection.");
                ReturnPrivateLiveRoomAfterCancellation();
                WritePrivateLiveStatus(true);
            }
            if (state.GameState == GameState.FrontEndVehicleSelect && state.ChosenRaceScenario != null)
            {
                var scenarioGuid = state.ChosenRaceScenario.id;
                string scenarioId = PrivatePlayerId.Encode(scenarioGuid.front, scenarioGuid.back);
                if (liveSeries?.Scenario != scenarioId)
                {
                    // Only a verified resume has a nonzero starting event. A late
                    // join cannot claim to have witnessed earlier rounds.
                    liveSeries = new PrivateResultSeries(scenarioId, state.ChosenRaceScenario.raceConfigurations?.Length ?? 0,
                        seasonFirstEvent);
                    liveRaceAdvanced = liveTestReady = false;
                }
                if (!state.IsTransitioning && state.IsGameStateValid)
                {
                    if (!server && context.privateLiveTest && context.privateHeadlessClient && !liveTestReady
                        && NetworkClient.ready && ConnectedClient.FindLocalClient() != null)
                    {
                        ConnectedClient.FindLocalClient().ClientReadyForRace(0, true); liveTestReady = true;
                    }
                    if (server && pendingGrid.Count == 0 && !liveRaceAdvanced && !state.InHandshakedTransition && roomAuthenticator.AllRostersRegistered
                        && roomAuthenticator.AcceptedDriverCount == ConnectedClient.CalcTotalNumPlayers()
                        && (context.privateNativeSetup?roomAuthenticator.AcceptedCount>=1:roomAuthenticator.AcceptedCount==2)
                        && (context.privateNativeSetup?ConnectedClient.CalcTotalNumPlayers()>=1:ConnectedClient.CalcTotalNumPlayers()==2)
                        && ConnectedClient.Registry.Values.All(c => c.CalcAllPlayersReadyForRace()))
                    { liveRaceAdvanced = true; GameFlowManager.ForceFinishCurrentTimer(); }
                    else if (server && roomAuthenticator.AcceptedCount < (context.privateNativeSetup?1:2))
                    {
                        FinishPrivateEvidence(false);
                        ReturnPrivateLiveRoomAfterCancellation();
                    }
                }
            }
            var race = RaceManager.Instance;
            if (race != null)
            {
                liveTestReady = false;
                if (race.LocalStageId == RaceStageID.Racing && state.ChosenRaceScenario != null)
                {
                    if (liveSeries == null)
                    {
                        var scenario = state.ChosenRaceScenario;
                        liveSeries = new PrivateResultSeries(PrivatePlayerId.Encode(scenario.id.front, scenario.id.back),
                            scenario.raceConfigurations?.Length ?? 0);
                    }
                    liveSeries.Racing(state.IndexInRaceScenario);
                }
                // RaceScoring waits for replicated results before entering PostRace.
                if (race.LocalStageId == RaceStageID.PostRace && liveSeries?.NeedsResult == true)
                    CapturePrivateEvent(state, race);
            }
            if (liveSeries != null && StablePrivateLiveRoom()) FinishPrivateEvidence(true);
            if (server && roomAuthenticator.AcceptedCount == 0 && state.GameState == GameState.Racing && !state.IsTransitioning)
            {
                FinishPrivateEvidence(false);
                ReturnPrivateLiveRoomAfterCancellation();
            }
        }

        private void CapturePrivateEvent(GameStateManager state, RaceManager race)
        {
            try
            {
                var scenario = state.ChosenRaceScenario;
                var results = state.RaceScenarioResult;
                int i = state.IndexInRaceScenario;
                if (scenario == null || results == null || results.raceScenarioID != scenario.id ||
                    i != liveSeries.ActiveIndex || scenario.raceConfigurations.Length != liveSeries.Expected)
                    throw new InvalidDataException("Race identity changed during scoring.");
                string track = state.ActiveTrackDescriptorID;
                int path = state.ActiveTrackPathIndex;
                var descriptor = TrackDescriptors.All.Single(t => t != null && t.name == track);
                string digest = null;
                if (track.StartsWith("cse.", StringComparison.Ordinal))
                    digest = context.privateNativeSetup
                        ? context.privateTrackCatalogue?.FirstOrDefault(t => t.trackId == track)?.contentSha256
                        : track == context.privateTrackId ? context.privateTrackContentSha256 : null;
                liveSeries.Record(PrivatePlayerId.Encode(scenario.id.front, scenario.id.back),
                    PrivatePlayerId.Encode(results.resultID.front, results.resultID.back),
                    PrivateEventEvidence.Capture(i, track, digest, path, descriptor.namedPaths[path].pathID,
                        scenario.IsQualifier(i), scenario.raceConfigurations[i], results,
                        race.PhysicsTicksSinceRaceStart, IsPrivateLiveServer));
            }
            catch (Exception error)
            {
                // A bad diagnostic must never take a functioning room down.
                liveSeries.Reject();
                Logger.LogWarning("Private event evidence unavailable. " + error.GetType().Name);
            }
        }

        private void FinishPrivateEvidence(bool returnedToRoom)
        {
            var series = liveSeries;
            liveSeries = null;
            if (series == null || series.ActiveIndex < 0) return;
            liveIncomplete = !returnedToRoom || !series.Complete;
            if (!liveIncomplete) liveCompletedRaces++;
            liveReceipts++;
            var result = new { schemaVersion = 2, status = liveIncomplete ? "unverified" : "passed",
                pid = Process.GetCurrentProcess().Id, context.instanceId, role = IsPrivateLiveServer ? "server" : "client",
                participant = IsPrivateLiveServer ? "server" : (IsPrivateNativeHost || context.privateReceiptHost) ? "host" : "guest",
                roomId = liveConfiguration.roomId, contentFingerprint = context.privateContentFingerprint,
                scenarioId = series.Scenario, resultId = series.ResultId, eventCount = series.Expected, firstEvent = series.FirstEvent,
                events = series.Snapshot(), returnedToRoom, completedRaces = liveCompletedRaces,
                automatedTest = context.privateLiveTest, steamInitializationCalls, unexpectedSteamCalls,
                nativeGameExceptions = nativeExceptions.RoomCount, utc = DateTime.UtcNow.ToString("o") };
            PublishLiveResult(result, series.Scenario);
        }

        private void PublishLiveResult(object snapshot, string scenario)
        {
            // Capture detached paths and data before a second event or a room
            // switch changes the main-thread context. All IO runs on the worker.
            string session = context.privateSessionDirectory, id = context.instanceId;
            string folder = evidence;
            bool copied = false;
            liveFiles.PublishCompletion(() =>
            {
                string json = JsonConvert.SerializeObject(snapshot, Formatting.Indented);
                if (!copied)
                {
                    copied = true;
                    // History is best effort even if the primary receipt is unavailable.
                    foreach (string name in new[] { "live-race-result.json", "live-race-" + scenario + ".json" })
                    {
                        try { WriteAdmissionText(Path.Combine(folder, name), json); }
                        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException) { }
                    }
                }
                WriteAdmissionText(Path.Combine(session, id + "-race-complete.json"), json);
            });
        }

        private bool TryPreparePrivateLiveScenario(out RaceScenario scenario)
        {
            scenario = null;
            try { scenario = MakePrivateLiveScenario(); return true; }
            catch (TargetInvocationException error) when (error.InnerException is InvalidOperationException)
            {
                RejectPrivateLiveRaceStart(error.InnerException.Message);
                return false;
            }
            catch (InvalidOperationException error)
            {
                RejectPrivateLiveRaceStart(error.Message);
                return false;
            }
        }

        private void RejectPrivateLiveRaceStart(string reason)
        {
            // A rejected scenario has not changed the native flow or started
            // physics. Keep the admitted room alive so the host can correct the
            // selection instead of closing both players' game windows.
            liveStartRequest = "rejected: " + reason;
            Logger.LogWarning("Private race start rejected; room retained: " + reason);
        }

        private static void ReturnPrivateLiveRoomAfterCancellation()
        {
            var physics = CircuitSuperstars.NetworkPhysics.PhysicsServer.Instance;
            if (physics != null) physics.EndNetworkedPhysics();
            GameFlowManager.SetGameFlow(PrivateLiveRoomFlow(), 0);
        }

        private string PrivateLivePhase()
        {
            if (recorded) return "stopped";
            if (liveStopping) return "stopping";
            if (!IsPrivateLiveServer && roomAuthenticator?.Watch != null) return "watching";
            var state = GameStateManager.Instance;
            if (state == null || !liveStarted) return "starting";
            if (state.GameState == GameState.FrontEndVehicleSelect) return "vehicle-select";
            if (state.GameState == GameState.Racing)
                return RaceManager.Instance != null && RaceManager.Instance.LocalStageId == RaceStageID.PostRace ? "post-race" : "racing";
            return state.GameState == GameState.FrontEndDesignRaceScenario ? "room" : "starting";
        }

        private void WritePrivateLiveStatus(bool force)
        {
            if (liveConfiguration == null) return;
            if (!force && clock.Elapsed.TotalSeconds < liveNextStatus) return;
            liveNextStatus = clock.Elapsed.TotalSeconds + 1;
            var state = GameStateManager.Instance;
            var race = RaceManager.Instance;
            var localClient = IsPrivateLiveServer ? null : ConnectedClient.FindLocalClient();
            bool localRosterRegistered = roomAuthenticator?.ClientRosterRegistered(localClient) == true;
            int acceptedDrivers = IsPrivateLiveServer ? roomAuthenticator?.AcceptedDriverCount ?? 0
                : localRosterRegistered ? localClient.NumPlayers : 0;
            string roomEvent = onlineRoomEvent;
            if (IsPrivateNativeHost && onlineRoomPublic == true && state != null &&
                state.GameState == GameState.Racing && state.IsGameStateValid && !state.IsTransitioning && race != null)
            {
                string active = state.ActiveTrackDescriptorID;
                var track = TrackDescriptors.All.FirstOrDefault(t => t != null && t.name == active);
                roomEvent = track?.displayName?.Localize()?.Trim() ?? roomEvent;
            }
            var status = new { schemaVersion = 1, status = recorded ? (liveStopSucceeded ? "passed" : "failed") : "running",
                phase = PrivateLivePhase(), pid = Process.GetCurrentProcess().Id, context.instanceId,
                role = IsPrivateLiveServer ? "server" : "client", roomId = liveConfiguration?.roomId,
                playerCount = ConnectedClient.CalcTotalNumPlayers(), players = PrivateLivePlayers(),
                roomEvent,
                acceptedCount = roomAuthenticator == null ? 0 : IsPrivateLiveServer ? roomAuthenticator.AcceptedCount : roomAuthenticator.ClientAccepted ? 1 : 0,
                acceptedDriverCount = acceptedDrivers,
                waitingDrivers = IsPrivateLiveServer ? roomAuthenticator?.WaitingDriverCount ?? 0 : 0,
                admissionStage = IsPrivateLiveServer ? null : roomAuthenticator?.ClientStage,
                admissionFailure = IsPrivateLiveServer ? null : roomAuthenticator?.ClientFailure,
                readyPlayerCount = ConnectedClient.CalcTotalReadyPlayers(), state = state == null ? null : state.GameState.ToString(),
                stateValid = state != null && state.IsGameStateValid, transitioning = state != null && state.IsTransitioning,
                stage = race == null ? null : race.LocalStageId.ToString(), canStartRace = CanStartPrivateLiveRace(),
                completionState = CompletionState,
                completedRaces = liveCompletedRaces, trackId = context.privateTrackId, trackContentSha256 = context.privateTrackContentSha256,
                serverActive = NetworkServer.active, clientActive = NetworkClient.active, startRequest = liveStartRequest,
                reason = liveStopReason, utc = DateTime.UtcNow.ToString("o") };
            if (liveFiles != null) liveFiles.PublishStatus(status);
            else WriteRoomStatusFiles(SessionFile("-status.json"), Path.Combine(evidence, "live-progress.json"), status);
        }

        private void RequestPrivateLiveStop(string reason, bool succeeded)
        {
            if (liveStopping) { liveStopSucceeded &= succeeded; return; }
            liveStopping = true; liveStopSucceeded = succeeded; liveStopReason = reason; liveStopAt = clock.Elapsed.TotalSeconds;
            liveStopRetryAt = 0;
            if(onlineAttached)BeginPrivateOnlineExit(OnlineMenuVisible);
        }

        private void UpdatePrivateLiveStop()
        {
            if (clock.Elapsed.TotalSeconds < liveStopRetryAt) return;
            if (!liveStopInitiated)
            {
                FinishPrivateEvidence(false);
                if (NetworkServer.active) NetworkManager.singleton.StopServer();
                else if (NetworkClient.active) ClientConnectionManager.Instance.Disconnect(ConnectionMessageCategory.Canceled,
                    LocText.NonLocalized("Left online room"), LocText.Empty);
                liveStopInitiated = true;
            }
            if (NetworkServer.active || NetworkClient.active)
            {
                if (clock.Elapsed.TotalSeconds - liveStopAt > 10)
                {
                    if (!onlineAttached || NetworkServer.active) throw new TimeoutException("Private role did not shut down cleanly.");
                    // Retry only the private client disconnect. Never terminate
                    // the player's running game for a slow network shutdown.
                    liveStopRetryAt = clock.Elapsed.TotalSeconds + 1;
                    NetworkManager.singleton.StopClient();
                    return;
                }
                WritePrivateLiveStatus(false); return;
            }
            if (liveFiles != null)
            {
                if (!liveFiles.Complete()) return;
                liveStatusRetries = liveFiles.StatusRetries;
                livePitWriteFailures = liveFiles.PitWriteFailures;
                liveCompletionState = liveFiles.CompletionState(liveReceipts);
                if (liveFiles.Failure != null && liveStopSucceeded)
                {
                    liveStopSucceeded = false;
                    liveStopReason = "Private room file worker failed: " + liveFiles.Failure.GetType().Name;
                }
                liveFiles = null;
            }
            if(!liveStoppedReceiptWritten)
            {
                if (nativeExceptions.RoomCount != 0 && liveStopSucceeded)
                {
                    liveStopSucceeded = false;
                    liveStopReason = "Native game exception during the private live session.";
                }
                recorded=true;
                if(onlineAttached)
                {
                    // Even a missing/unwritable session directory must not block
                    // release of the catalogue and the previous authenticator.
                    TryPrivateRoomNotification("final room status",()=>WritePrivateLiveStatus(true));
                    TryPrivateRoomNotification("client shutdown receipt",WritePrivateLiveStoppedReceipt);
                }
                else
                {
                    WritePrivateLiveStatus(true);
                    WritePrivateLiveStoppedReceipt();
                }
                liveStoppedReceiptWritten=true;
                privatePitSamples.Clear();
            }
            if(onlineAttached)
            {
                CompletePrivateOnlineStop();return;
            }
            WriteResult(liveStopSucceeded ? "passed" : "failed", liveStopSucceeded ? null : liveStopReason);
            recorded = true;
            Application.Quit(liveStopSucceeded ? 0 : 1);
        }

        private void WritePrivateLiveStoppedReceipt()
        {
            var stopped = new { schemaVersion = 1, status = liveStopSucceeded ? "passed" : "failed",
                pid = Process.GetCurrentProcess().Id, context.instanceId, role = IsPrivateLiveServer ? "server" : "client",
                roomId = liveConfiguration?.roomId, trackId = context.privateTrackId, trackContentSha256 = context.privateTrackContentSha256,
                serverActive = NetworkServer.active, clientActive = NetworkClient.active, reason = liveStopReason,
                admissionStage = IsPrivateLiveServer ? null : roomAuthenticator?.ClientStage,
                admissionFailure = IsPrivateLiveServer ? null : roomAuthenticator?.ClientFailure,
                completedRaces = liveCompletedRaces, liveStatusRetries, livePitWriteFailures,
                completionState = CompletionState,
                steamInitializationCalls, unexpectedSteamCalls, nativeGameExceptions = nativeExceptions.RoomCount,
                utc = DateTime.UtcNow.ToString("o") };
            WriteAdmissionFile(SessionFile("-stopped.json"), stopped);
            TryPrivateRoomNotification("shutdown evidence",()=>WriteAdmissionFile(Path.Combine(evidence, "live-stopped.json"), stopped));
        }

        private void TryPrivateRoomNotification(string operation, System.Action notify)
        {
            try { notify(); }
            catch (Exception error)
            {
                Logger.LogWarning("Private room " + operation + " failed: " + error.GetType().Name);
            }
        }

        private void HandlePrivateLiveFailure(Exception error)
        {
            Logger.LogError("Private live session refused: " + error);
            if (onlineAttached)
            {
                // The interactive frontend outlives the room. Continue the
                // normal cleanup state machine on a later Update, even when
                // native disconnect throws or scene unloading is incomplete.
                OnlineError=error.Message;
                if (!liveStopping) RequestPrivateLiveStop(error.Message, false);
                else
                {
                    liveStopSucceeded=false;
                    liveStopRetryAt=clock.Elapsed.TotalSeconds+1;
                }
                return;
            }
            if (liveStopping && liveStopInitiated) { Fail(error); return; }
            RequestPrivateLiveStop(error.Message, false);
            try { UpdatePrivateLiveStop(); } catch (Exception shutdownError) { Fail(shutdownError); }
        }

        private bool legacyConfirm, legacyLeave;
        private int legacyInputFrame = -1;

        private void OnGUI()
        {
            if (seasonPrompt.HasValue) { DrawSeasonBreak(); return; }
            DrawHandoff();
            DrawTeamSaveNotice();
            if (teamMenuOpen && editingTeam >= 0) { DrawTeamNameEditor(); return; }
            if (teamMenuOpen || dayPanel!=null || teamBackFrame==Time.frameCount) return;
            if (DrawRacerNameMenu()) return;
            if(context!=null&&context.privateOnlineMenu){DrawPrivateOnlineMenu();return;}
            if (context == null || !context.privateLive || IsPrivateLiveServer || Application.isBatchMode || liveStopping) return;
            var state = GameStateManager.Instance;
            if (state == null || state.GameState != GameState.FrontEndDesignRaceScenario || state.IsTransitioning) return;
            PrepareOnlineStyles();
            var matrix = GUI.matrix;
            float scale = Mathf.Min(Screen.width / 1280f, Screen.height / 720f);
            try
            {
                GUI.matrix = Matrix4x4.TRS(new Vector3((Screen.width - 1280*scale)/2,
                    (Screen.height - 720*scale)/2,0),Quaternion.identity,new Vector3(scale,scale,1));
                DrawLegacyRoom();
            }
            finally { GUI.matrix = matrix; }
        }

        private void DrawLegacyRoom()
        {
            OnlinePanel(new Rect(330,198,620,244));
            PanelTitle(new Rect(350,208,580,44),legacyConfirm ? "Leave this room?" : "Private room");
            RoomLine(new Rect(350,266,580,36),legacyConfirm ? "You will disconnect from this room." :
                "Drivers   " + ConnectedClient.CalcTotalNumPlayers() + " / 2",18,Color.white,center:true);
            DrawMenuFooter(legacyConfirm ? "Choose Stay to return to the room." : "Waiting for the host to start a race.");
            if (legacyInputFrame != Time.frameCount)
            {
                legacyInputFrame = Time.frameCount;
                if (Input.GetMouseButtonDown(1) || Input.GetKeyDown(KeyCode.Escape) || MenuPlayer?.GetButtonDown("UICancel") == true)
                { legacyConfirm = !legacyConfirm; legacyLeave = false; }
                else if (legacyConfirm && (Input.GetKeyDown(KeyCode.LeftArrow) || Input.GetKeyDown(KeyCode.RightArrow)
                    || Input.GetKeyDown(KeyCode.UpArrow) || Input.GetKeyDown(KeyCode.DownArrow) || Input.GetKeyDown(KeyCode.Tab)
                    || MenuPlayer?.GetButtonDown("UIHorizontal") == true || MenuPlayer?.GetNegativeButtonDown("UIHorizontal") == true
                    || MenuPlayer?.GetButtonDown("UIVertical") == true || MenuPlayer?.GetNegativeButtonDown("UIVertical") == true))
                    legacyLeave = !legacyLeave;
                else if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter) || MenuPlayer?.GetButtonDown("UISubmit") == true)
                {
                    if (legacyConfirm && legacyLeave) { RequestPrivateLiveStop("player-left-room", true); return; }
                    legacyConfirm = !legacyConfirm;
                    legacyLeave = false;
                }
            }
            if (!legacyConfirm)
            {
                if (GUI.Button(new Rect(350,316,580,46),"Leave room",onlineSelectedStyle)) { legacyConfirm = true; legacyLeave = false; }
            }
            else
            {
                if (GUI.Button(new Rect(350,316,580,46),"Stay",legacyLeave ? onlineButtonStyle : onlineSelectedStyle)) legacyConfirm = false;
                if (GUI.Button(new Rect(350,366,580,46),"Leave room",legacyLeave ? onlineSelectedStyle : onlineButtonStyle))
                    RequestPrivateLiveStop("player-left-room", true);
            }
        }
    }
}
