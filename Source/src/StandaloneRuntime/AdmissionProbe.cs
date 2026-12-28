using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using CircuitSuperstars;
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
        private sealed class AdmissionConfiguration
        {
            public string roomId { get; set; }
            public string signingKey { get; set; }
            public string ownerProofKey {get;set;}
            public string contentFingerprint { get; set; }
            public string ticket { get; set; }
            public string proofKey { get; set; }
            public string clientNonce { get; set; }
            public string address { get; set; }
            public int port { get; set; }
            public long expiresAt { get; set; }
            public bool invitation { get; set; }
            public string invitationKey { get; set; }
            public bool steamRelay { get; set; }
            public bool publicRoom { get; set; }
        }
        private PrivateRoomAuthenticator roomAuthenticator;
        private AdmissionConfiguration admissionConfiguration;
        private bool identityPublished, admissionStarted, admissionObserved, stoppingAdmission;
        private double admissionObservedAt = -1, nextLeaseRead;
        private static IPEndPoint labEndpoint;

        private static void InstallAdmissionServerPatches(Harmony harmony)
        {
            Patch(harmony, typeof(GameStateManager), "InitializeFrontEndDesignRaceSequenceConfiguration", nameof(Skip));
            Patch(harmony, typeof(KcpServer), "Start", nameof(StartLoopbackServer));
        }

        private static bool StartLoopbackServer(KcpServer __instance, ushort port)
        {
            if (context.mode != "admission-server") return true;
            var socketField = AccessTools.Field(typeof(KcpServer), "socket");
            var endpointField = AccessTools.Field(typeof(KcpServer), "newClientEP");
            if (socketField == null || endpointField == null || socketField.GetValue(__instance) != null)
                throw new InvalidOperationException("Unexpected KCP socket lifecycle.");
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                socket.Bind(new IPEndPoint(IPAddress.Loopback, port));
                labEndpoint = (IPEndPoint)socket.LocalEndPoint;
                endpointField.SetValue(__instance, new IPEndPoint(IPAddress.Any, 0));
                socketField.SetValue(__instance, socket);
            }
            catch { socket.Dispose(); throw; }
            return false;
        }

        private string SessionFile(string suffix)
        {
            string path = Path.Combine(context.privateSessionDirectory, context.instanceId + suffix);
            NoLinks(path);
            return path;
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "MoveFileExW",
            CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool MoveReceiptFile(string source, string destination, int flags);

        private static void WriteAdmissionFile(string path, object value)
        { WriteAdmissionText(path, JsonConvert.SerializeObject(value, Formatting.Indented)); }

        private static void WriteAdmissionText(string path, string json)
        {
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            NoLinks(path); NoLinks(temporary);
            try
            {
                File.WriteAllText(temporary, json);
                for (int attempt = 0; ; attempt++)
                {
                    // ReplaceFile exposed a missing-name window on the target
                    // volume. Rename with replacement preserves continuous reads.
                    if (MoveReceiptFile(temporary, path, 1 | 8)) return;
                    if (attempt >= 4) throw new IOException("Atomic receipt rename failed: "
                        + System.Runtime.InteropServices.Marshal.GetLastWin32Error());
                    System.Threading.Thread.Sleep(25);
                }
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        private AdmissionConfiguration ReadAdmissionConfiguration()
        {
            string path = SessionFile(".json");
            if (!File.Exists(path)) return null;
            if (new FileInfo(path).Length > 4096) throw new InvalidOperationException("Oversized private probe configuration.");
            var config = JsonConvert.DeserializeObject<AdmissionConfiguration>(File.ReadAllText(path));
            if (config == null || config.address != "127.0.0.1" || config.port < 1024 || config.port > 65535
                || config.contentFingerprint != context.privateContentFingerprint || config.invitation != context.privateInvitation
                || !PrivateRoomTicket.IsHex(config.roomId, 32))
                throw new InvalidOperationException("Private probe configuration differs from the verified lab.");
            return config;
        }

        private void UpdateAdmissionProbe(bool joined)
        {
            if (File.Exists(SessionFile("-abort"))) throw new OperationCanceledException("Private admission supervisor canceled this probe.");
            if (nativeGameExceptions != 0) throw new InvalidOperationException("A native game exception occurred during private admission; inspect game-events.log.");
            if (clock.Elapsed.TotalSeconds > (context.privateRaceProbe ? 300 : 150)) throw new TimeoutException("Private admission/race probe timed out.");
            bool server = context.mode == "admission-server";
            var state = GameStateManager.Instance;
            if (!admissionStarted)
            {
                if (!AppBoot.IsBootComplete || !joined || state == null || state.IsTransitioning
                    || !state.IsGameStateValid || state.GameState != GameState.FrontEndOffline
                    || GameFlowManager.GameFlow != null) return;
                if (readyAt < 0) readyAt = clock.Elapsed.TotalSeconds;
                if (clock.Elapsed.TotalSeconds - readyAt < 2) return;
                if (!identityPublished)
                {
                    var team = LocalPlayerManager.States[0].RacingTeamID.value;
                    WriteAdmissionFile(SessionFile("-identity.json"), new { pid = Process.GetCurrentProcess().Id,
                        context.instanceId, playerId = PrivatePlayerId.Encode(team.front, team.back),
                        platformUserId = PlatformId, contentFingerprint = context.privateContentFingerprint });
                    identityPublished = true;
                }
                admissionConfiguration = ReadAdmissionConfiguration();
                if (admissionConfiguration == null) return;
                if (NetworkClient.active || NetworkServer.active) throw new InvalidOperationException("Probe already has a network role.");
                var manager = NetworkManager.singleton as CSNetworkManager;
                if (manager == null) throw new InvalidOperationException("Native network manager missing.");
                roomAuthenticator = manager.gameObject.AddComponent<PrivateRoomAuthenticator>();
                roomAuthenticator.Diagnostic = message => Logger.LogInfo(message);
                manager.authenticator = roomAuthenticator;
                if (server)
                {
                    roomAuthenticator.ConfigureServer(admissionConfiguration.roomId, admissionConfiguration.signingKey,
                        context.privateContentFingerprint, 2, admissionConfiguration.expiresAt, admissionConfiguration.invitation);
                    var wrapper = manager.GetComponent<StatisticsTransportWrapper>();
                    var kcp = wrapper == null ? null : wrapper.wrappedTransport as KcpTransport;
                    if (kcp == null) throw new InvalidOperationException("Native KCP transport missing.");
                    kcp.Port = (ushort)admissionConfiguration.port;
                    manager.maxConnections = 8; // Bounded pending handshakes; admission caps playing clients at two.
                    NetworkServer.dontListen = false;
                    manager.StartServer();
                    if (labEndpoint == null || !IPAddress.IsLoopback(labEndpoint.Address)
                        || labEndpoint.Port != admissionConfiguration.port || !NetworkServer.active || NetworkClient.active)
                        throw new InvalidOperationException("Dedicated probe did not bind its loopback-only listener.");
                    GameFlowManager.SetGameFlow(new GameFlow { repeats = false, nodes = new List<GameFlowNode> {
                        GameFlowNode.DesignRaceScenario(RaceScenarioDesignerType.Normal) } }, 0);
                    WriteAdmissionFile(SessionFile("-ready.json"), new { pid = Process.GetCurrentProcess().Id,
                        address = labEndpoint.Address.ToString(), port = labEndpoint.Port,
                        serverActive = NetworkServer.active, networkClientActive = NetworkClient.active,
                        roomId = admissionConfiguration.roomId, contentFingerprint = context.privateContentFingerprint });
                }
                else
                {
                    // The ordinary menu selects this context before joining;
                    // a direct headless join must establish it explicitly too.
                    LocalPlayerManager.SetProfileContextPlayer(1);
                    if (admissionConfiguration.invitation)
                    {
                        var player = LocalPlayerManager.States[0].RacingTeamID.value;
                        roomAuthenticator.ConfigureInviteClient(admissionConfiguration.roomId, admissionConfiguration.invitationKey,
                            context.privateContentFingerprint, PrivatePlayerId.Encode(player.front, player.back), admissionConfiguration.clientNonce);
                    }
                    else roomAuthenticator.ConfigureClient(admissionConfiguration.ticket, admissionConfiguration.proofKey, admissionConfiguration.clientNonce);
                    ClientConnectionManager.Instance.ConnectToRemoteGame("127.0.0.1", (ushort)admissionConfiguration.port, ClientConnectionPingMode.None, 1);
                }
                admissionStarted = true;
            }
            if (server && clock.Elapsed.TotalSeconds >= nextLeaseRead && !stoppingAdmission)
            {
                nextLeaseRead = clock.Elapsed.TotalSeconds + 2;
                var update = ReadAdmissionConfiguration();
                if (update == null || update.roomId != admissionConfiguration.roomId
                    || update.signingKey != admissionConfiguration.signingKey || update.port != admissionConfiguration.port
                    || update.invitation != admissionConfiguration.invitation || !roomAuthenticator.RenewLease(update.expiresAt))
                    throw new InvalidOperationException("Private room lease was lost.");
            }
            var players = ConnectedClient.Registry.Values.SelectMany(c => c.playerRacingTeamIDs)
                .Select(id => PrivatePlayerId.Encode(id.value.front, id.value.back)).Distinct().OrderBy(id => id).ToArray();
            bool observed = players.Length == 2 && GameFlowManager.GameFlow != null
                && state.IsGameStateValid && !state.IsTransitioning && state.GameState == GameState.FrontEndDesignRaceScenario
                && GameFlowManager.IndexInFlow == 0
                && (server ? NetworkServer.active && !NetworkClient.active && roomAuthenticator.AcceptedCount == 2
                    : !NetworkServer.active && roomAuthenticator.ClientAccepted
                        && ClientConnectionManager.Instance.ConnectionState == ClientConnectionState.RemoteGame
                        && ConnectedClient.FindLocalClient() != null && ConnectedClient.FindLocalClient().NumPlayers == 1);
            if (!admissionObserved)
            {
                if (!observed) admissionObservedAt = -1;
                else if (admissionObservedAt < 0) admissionObservedAt = clock.Elapsed.TotalSeconds;
                else if (clock.Elapsed.TotalSeconds - admissionObservedAt >= 3)
                {
                    var result = new { schemaVersion = 1, status = "joined", pid = Process.GetCurrentProcess().Id,
                        context.instanceId, role = server ? "server" : "client", players,
                        roomId = admissionConfiguration.roomId, contentFingerprint = context.privateContentFingerprint,
                        invitation = admissionConfiguration.invitation,
                        connectionState = ClientConnectionManager.Instance.ConnectionState.ToString(),
                        nativePlayerCount = ConnectedClient.Registry.Values.Sum(c => c.NumPlayers),
                        gameState = state.GameState.ToString(), stateValid = state.IsGameStateValid, transitioning = state.IsTransitioning,
                        flowChecksum = GameFlow.Checksum(GameFlowManager.GameFlow), flowIndex = GameFlowManager.IndexInFlow,
                        steamInitializationCalls, unexpectedSteamCalls, nativeGameExceptions,
                        limitations = "Two players admitted and native game flow replicated over loopback; no race or Internet reachability proven." };
                    WriteAdmissionFile(Path.Combine(evidence, "admission-joined.json"), result);
                    WriteAdmissionFile(SessionFile("-joined.json"), result);
                    admissionObserved = true;
                }
            }
            if (admissionObserved && context.privateRaceProbe) UpdatePrivateRaceProbe(server, state);
            if (admissionObserved && File.Exists(SessionFile("-stop")))
            {
                if (context.privateRaceProbe && !privateRaceComplete)
                    throw new InvalidOperationException("Supervisor requested stop before private race completion.");
                if (!stoppingAdmission)
                {
                    stoppingAdmission = true;
                    if (server) NetworkManager.singleton.StopServer();
                    else ClientConnectionManager.Instance.Disconnect(ConnectionMessageCategory.Canceled,
                        LocText.NonLocalized("Private test complete"), LocText.Empty);
                }
                if (NetworkClient.active || NetworkServer.active) return;
                WriteAdmissionFile(Path.Combine(evidence, "admission-stopped.json"), new { status = "passed",
                    pid = Process.GetCurrentProcess().Id, serverActive = NetworkServer.active, clientActive = NetworkClient.active });
                WriteResult("passed", null); recorded = true; Application.Quit(0);
            }
        }
    }
}
