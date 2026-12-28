using System;
using System.Collections.Generic;
using System.Linq;
using CircuitSuperstars;
using HarmonyLib;
using Mirror;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public struct RoomHello : NetworkMessage { public string Ticket, ClockNonce; }
    public struct RoomClock : NetworkMessage { public long Timestamp; public string Nonce, Proof; }
    public struct RoomChallenge : NetworkMessage { public string Nonce, ServerProof; }
    public struct RoomAnswer : NetworkMessage { public string Proof; }
    public struct RoomAccepted : NetworkMessage { public string Proof; public bool Racing; }
    public struct RoomWatch : NetworkMessage { public string Proof; public bool Locked; public uint CoveredCar; }
    public struct RoomWatchFrame : NetworkMessage { public byte[] Data; }

    // Used only when explicitly installed before starting a private connection.
    // The default local Practice authenticator is not changed by this class.
    public sealed class PrivateRoomAuthenticator : NetworkAuthenticator
    {
        private sealed class Binding { public PrivateRoomRoster Roster; }
        private sealed class ChallengeState { public string Nonce, ProofKey, ClientNonce; }
        private PrivateRoomAdmission admission;
        private string roomId, signingKey, content;
        private string clientTicket, clientKey, clientNonce, challenge;
        private string inviteKey, inviteRoom, inviteContent, clientClockNonce;
        private PrivateRoomRoster inviteRoster;
        private bool serverUsesInvite, allowCouch;
        private readonly Dictionary<int, string> clockNonces = new Dictionary<int, string>();
        private readonly Dictionary<int, float> waiting = new Dictionary<int, float>();
        private readonly Dictionary<int, ChallengeState> challenges = new Dictionary<int, ChallengeState>();
        private readonly HashSet<int> accepted = new HashSet<int>();
        private readonly List<int> watchQueue = new List<int>();
        private readonly Dictionary<int, string> watchAcceptances = new Dictionary<int, string>();
        private float nextFrame;
        internal PrivateRaceWatch Watch { get; private set; }
        internal bool WaitingForTeamSetup { get; private set; }
        public int WaitingDriverCount => admission?.WaitingDriverCount ?? 0;
        private readonly List<int> rosterSnapshot = new List<int>(40);
        private readonly Dictionary<int, float> registrationDeadlines = new Dictionary<int, float>();
        private float clientDeadline;
        private bool clientAnswered, clientAccepted, serverRunning;
        public int AcceptedCount { get { return accepted.Count; } }
        public int AcceptedDriverCount => admission?.AdmittedDriverCount ?? 0;
        public bool AllRostersRegistered => accepted.Count != 0 && registrationDeadlines.Count == 0;
        public bool ClientAccepted { get { return clientAccepted; } }
        // Credential-free evidence survives OnStopClient so the controller can
        // distinguish a blocked route from a transport or admission failure.
        public string ClientStage { get; private set; }
        public string ClientFailure { get; private set; }
        public bool MatchesAdmittedPlayer(NetworkConnection connection,string player)
        {
            var binding=connection?.authenticationData as Binding;
            return connection!=null&&connection.isAuthenticated&&accepted.Contains(connection.connectionId)
                &&!registrationDeadlines.ContainsKey(connection.connectionId)
                &&binding!=null&&binding.Roster.Primary==player&&admission!=null&&admission.MatchesPlayer(connection.connectionId,player,Now);
        }
        public bool OwnsAdmittedDriver(NetworkConnection connection, string primary, string driver)
        {
            return MatchesAdmittedPlayer(connection, primary) && ((Binding)connection.authenticationData).Roster.Contains(driver);
        }
        public Action<string> Diagnostic;
        public Func<bool> CanAcceptPlayer;
        public Func<bool> CanWatch;
        internal Func<PrivateRoomRoster, bool> LockedOutOfCurrentTeams;
        internal Func<PrivateRoomRoster, uint> CoveredCarFor;
        internal Func<bool> RegisterAtIntermission;
        internal Func<ConnectedClient, AddPlayerRequest, bool> RegisterRacingDriver;
        internal bool LoadingRace { get; set; }
        internal string AssignedCarId;
        private bool Accepting => CanAcceptPlayer == null || CanAcceptPlayer();
        private static long Now { get { return DateTimeOffset.UtcNow.ToUnixTimeSeconds(); } }

        public void ConfigureServer(string id, string key, string fingerprint, int capacity, long leaseExpires,
            bool invitation = false, bool allowCouch = false, Func<long?> readSupervisorLease = null)
        {
            if (NetworkServer.active || NetworkClient.active) throw new InvalidOperationException("Configure before network startup.");
            admission = new PrivateRoomAdmission(id, key, fingerprint, capacity, leaseExpires, Now, allowCouch, readSupervisorLease);
            roomId = id; signingKey = key; content = fingerprint;
            serverUsesInvite = invitation;
            this.allowCouch = allowCouch;
        }

        public void ConfigureClient(string ticket, string proofKey, string nonce)
        {
            if (NetworkServer.active || NetworkClient.active || ticket == null || ticket.Length > 512
                || !PrivateRoomTicket.IsHex(proofKey, 64) || !PrivateRoomTicket.IsHex(nonce, 32))
                throw new InvalidOperationException("Invalid client admission configuration.");
            clientTicket = ticket; clientKey = proofKey; clientNonce = nonce;
            ClientStage = "waiting-for-server"; ClientFailure = null;
        }

        public void ConfigureInviteClient(string id, string key, string fingerprint, string playerId, string nonce)
            => ConfigureInviteRoster(id, key, fingerprint, PrivateRoomRoster.Single(playerId), nonce);

        public void ConfigureInviteRoster(string id, string key, string fingerprint, PrivateRoomRoster roster, string nonce)
        {
            if (NetworkServer.active || NetworkClient.active || !PrivateRoomTicket.IsHex(id, 32)
                || !PrivateRoomTicket.IsHex(key, 64) || !PrivateRoomTicket.IsHex(fingerprint, 64)
                || roster == null || !PrivateRoomTicket.IsHex(nonce, 32))
                throw new InvalidOperationException("Invalid private invitation configuration.");
            inviteRoom = id; inviteKey = key; inviteContent = fingerprint; inviteRoster = roster; clientNonce = nonce;
            ClientStage = "waiting-for-server"; ClientFailure = null;
        }

        public bool ClientRosterRegistered(ConnectedClient localClient)
        {
            if (!clientAccepted || localClient == null || localClient.NumPlayers != (inviteRoster?.Count ?? 1)) return false;
            return inviteRoster == null || localClient.playerRacingTeamIDs.All(team =>
                inviteRoster.Contains(PrivatePlayerId.Encode(team.value.front, team.value.back)) ||
                (inviteRoster.Count == 1 && AssignedCarId == PrivatePlayerId.Encode(team.value.front, team.value.back)));
        }

        public bool RenewLease(long expires) { return admission != null && admission.Renew(expires, Now); }

        public override void OnStartServer()
        {
            if (admission == null || !admission.IsOpen(Now)) throw new InvalidOperationException("Private room is not open.");
            PrepareCodec();
            var harmony = new Harmony("local.circuitsuperexpand.private-admission");
            harmony.UnpatchSelf();
            harmony.Patch(AccessTools.Method(typeof(ConnectedClient), "ServerAddPlayer"),
                prefix: new HarmonyMethod(typeof(PrivateRoomAuthenticator), nameof(AllowPlayerAdd)),
                postfix: new HarmonyMethod(typeof(PrivateRoomAuthenticator), nameof(CheckRosterRegistered)));
            harmony.Patch(AccessTools.Method(typeof(ConnectedClient), "ServerUpdatePlayer"),
                prefix: new HarmonyMethod(typeof(PrivateRoomAuthenticator), nameof(RefusePlayerReplacement)));
            if (allowCouch)
            {
                foreach (string command in new[] { "UserCode_CmdRemovePlayer", "UserCode_CmdRemoveAllPlayersExcept" })
                    harmony.Patch(AccessTools.Method(typeof(ConnectedClient), command),
                        prefix: new HarmonyMethod(typeof(PrivateRoomAuthenticator), nameof(KeepRegisteredRoster)));
                harmony.Patch(AccessTools.Method(typeof(ConnectedClient), "UserCode_CmdRemoveAllPlayers"),
                    postfix: new HarmonyMethod(typeof(PrivateRoomAuthenticator), nameof(DisconnectDroppedRoster)));
            }
            harmony.Patch(AccessTools.Method(typeof(CSNetworkManager), "OnServerDisconnect"),
                prefix: new HarmonyMethod(typeof(PrivateRoomAuthenticator), nameof(ReleaseDisconnectedPeer)));
            NetworkServer.RegisterHandler<RoomHello>(OnHello, false);
            NetworkServer.RegisterHandler<RoomAnswer>(OnAnswer, false);
            serverRunning = true;
        }

        public override void OnStopServer()
        {
            serverRunning = false;
            admission?.Close(); waiting.Clear(); challenges.Clear(); accepted.Clear();
            watchQueue.Clear(); watchAcceptances.Clear();
            clockNonces.Clear(); registrationDeadlines.Clear();
            NetworkServer.UnregisterHandler<RoomHello>(); NetworkServer.UnregisterHandler<RoomAnswer>();
            new Harmony("local.circuitsuperexpand.private-admission").UnpatchSelf();
        }

        public override void OnStartClient()
        {
            if (clientTicket == null && inviteKey == null) throw new InvalidOperationException("Resolve a private room code first.");
            PrepareCodec();
            clientAnswered = clientAccepted = false; challenge = null;
            NetworkClient.RegisterHandler<RoomChallenge>(OnChallenge, false);
            NetworkClient.RegisterHandler<RoomAccepted>(OnAccepted, false);
            NetworkClient.RegisterHandler<RoomWatch>(OnWatch, false);
            NetworkClient.RegisterHandler<RoomWatchFrame>(OnWatchFrame, false);
            NetworkClient.RegisterHandler<RoomClock>(OnClock, false);
        }

        public override void OnStopClient()
        {
            NetworkClient.UnregisterHandler<RoomChallenge>(); NetworkClient.UnregisterHandler<RoomAccepted>();
            NetworkClient.UnregisterHandler<RoomClock>();
            NetworkClient.UnregisterHandler<RoomWatch>(); NetworkClient.UnregisterHandler<RoomWatchFrame>();
            Watch?.Clear(); Watch = null;
            clientDeadline = 0; clientAnswered = clientAccepted = false;
            clientTicket = clientKey = clientNonce = challenge = null;
            inviteKey = inviteRoom = inviteContent = clientClockNonce = null;
            LoadingRace = false; AssignedCarId = null;
            inviteRoster = null;
        }

        public override void OnServerAuthenticate(NetworkConnection conn)
        {
            if (admission == null || !admission.IsOpen(Now) || conn.connectionId == 0 || waiting.Count >= 16
                || (!Accepting && CanWatch?.Invoke() != true))
            { ServerReject(conn); return; }
            waiting[conn.connectionId] = Time.realtimeSinceStartup + 10;
            if (serverUsesInvite)
            {
                long timestamp = Now;
                string nonce = PrivateRoomTicket.NewChallenge();
                clockNonces[conn.connectionId] = nonce;
                conn.Send(new RoomClock { Timestamp = timestamp, Nonce = nonce,
                    Proof = PrivateRoomTicket.ClockProof(signingKey, roomId, timestamp, nonce) });
            }
        }

        public override void OnClientAuthenticate(NetworkConnection conn)
        {
            ClientStage = "transport-connected";
            clientDeadline = Time.realtimeSinceStartup + 10;
            if (inviteKey == null) conn.Send(new RoomHello { Ticket = clientTicket, ClockNonce = "" });
        }

        private void OnClock(RoomClock clock)
        {
            var conn = NetworkClient.connection;
            if (inviteKey == null || clientTicket != null || clientDeadline == 0 || Time.realtimeSinceStartup >= clientDeadline
                || clock.Timestamp <= 0 || clock.Timestamp > long.MaxValue - 30 || !PrivateRoomTicket.IsHex(clock.Nonce, 64)
                || !PrivateRoomTicket.EqualHex(PrivateRoomTicket.ClockProof(inviteKey, inviteRoom, clock.Timestamp, clock.Nonce), clock.Proof))
            { ClientFailure = "server-clock-proof-rejected"; ClientReject(conn); return; }
            // Use authenticated server time, not the joining PC's wall clock.
            ClientStage = "server-verified";
            clientClockNonce = clock.Nonce;
            clientTicket = PrivateRoomTicket.IssueRoster(inviteKey, inviteRoom, inviteRoster, clientNonce, clock.Timestamp + 30, inviteContent);
            if (!PrivateRoomTicket.TryValidate(clientTicket, inviteKey, inviteRoom, inviteContent, clock.Timestamp, out var ticket))
                throw new InvalidOperationException("Private invitation ticket construction failed.");
            clientKey = ticket.DeriveProofKey(inviteKey);
            conn.Send(new RoomHello { Ticket = clientTicket, ClockNonce = clientClockNonce });
        }

        private void OnHello(NetworkConnection conn, RoomHello hello)
        {
            if (!waiting.ContainsKey(conn.connectionId) || challenges.ContainsKey(conn.connectionId)
                || (serverUsesInvite && (!clockNonces.TryGetValue(conn.connectionId, out var nonce) || hello.ClockNonce != nonce))
                || !admission.Begin(conn.connectionId, hello.Ticket, Now, out var request)
                || !PrivateRoomTicket.TryValidate(hello.Ticket, signingKey, roomId, content, Now, out var ticket))
            { Reject(conn); return; }
            challenges[conn.connectionId] = new ChallengeState { Nonce = request.Nonce,
                ProofKey = ticket.DeriveProofKey(signingKey), ClientNonce = ticket.ClientNonce };
            conn.Send(new RoomChallenge { Nonce = request.Nonce, ServerProof = request.ServerProof });
        }

        private void OnAnswer(NetworkConnection conn, RoomAnswer answer)
        {
            bool watch = !Accepting;
            if ((watch && CanWatch?.Invoke() != true) || !challenges.TryGetValue(conn.connectionId, out var state)
                || !admission.CompleteRoster(conn.connectionId, answer.Proof, Now, out var roster, watch))
            { Reject(conn); return; }
            challenges.Remove(conn.connectionId); waiting.Remove(conn.connectionId);
            clockNonces.Remove(conn.connectionId);
            conn.authenticationData = new Binding { Roster = roster };
            string proof = PrivateRoomTicket.AcceptanceProof(state.ProofKey, state.Nonce, state.ClientNonce);
            if (watch)
            {
                // Keep Mirror in its pre-spawn state. A spectator cannot issue
                // player commands or participate in a scene readiness handshake.
                watchQueue.Add(conn.connectionId);
                watchAcceptances.Add(conn.connectionId, proof);
                conn.Send(new RoomWatch { Proof = PrivateRoomTicket.WatchProof(state.ProofKey, state.Nonce, state.ClientNonce),
                    CoveredCar = CoveredCarFor?.Invoke(roster) ?? 0,
                    Locked = LockedOutOfCurrentTeams?.Invoke(roster) == true });
                return;
            }
            AcceptDrivers(conn, proof);
        }

        private void AcceptDrivers(NetworkConnection conn, string proof, Action<NetworkConnection> beforeScene = null)
        {
            accepted.Add(conn.connectionId);
            registrationDeadlines.Add(conn.connectionId, Time.realtimeSinceStartup + (beforeScene == null ? 15 : 45));
            // Reliable channel preserves this before the manager's scene/spawn
            // messages, which require the client to have accepted authentication.
            conn.Send(new RoomAccepted { Proof = proof, Racing = beforeScene != null });
            beforeScene?.Invoke(conn);
            ServerAccept(conn);
            Diagnostic?.Invoke("Private client authenticated; room drivers=" + AcceptedDriverCount);
        }

        internal IEnumerable<PrivateRoomRoster> QueuedRosters()
        {
            foreach (int id in watchQueue)
                if (NetworkServer.connections.TryGetValue(id, out var conn) && conn.authenticationData is Binding binding)
                    yield return binding.Roster;
        }

        internal void PromoteWatchers(Func<PrivateRoomRoster, bool> reserve)
        {
            if (watchQueue.Count == 0 || (!Accepting && RegisterAtIntermission?.Invoke() != true)) return;
            foreach (int id in watchQueue.ToArray())
            {
                if (!NetworkServer.connections.TryGetValue(id, out var conn)
                    || !(conn.authenticationData is Binding binding) || !reserve(binding.Roster)) continue;
                string proof = watchAcceptances[id];
                if (!admission.Promote(id, Now)) { Reject(conn); continue; }
                RemoveWatch(id);
                AcceptDrivers(conn, proof);
            }
        }

        internal bool PromoteRacingDriver(PrivateRoomRoster roster, Action<NetworkConnection> beforeScene)
        {
            if (roster.Count != 1 || beforeScene == null || CanWatch?.Invoke() != true) return false;
            foreach (int id in watchQueue.ToArray())
            {
                if (!NetworkServer.connections.TryGetValue(id, out var conn) ||
                    !(conn.authenticationData is Binding binding) || binding.Roster != roster) continue;
                if (!admission.Promote(id, Now)) { Reject(conn); return false; }
                string proof = watchAcceptances[id];
                RemoveWatch(id);
                AcceptDrivers(conn, proof, beforeScene);
                return true;
            }
            return false;
        }

        private void RemoveWatch(int id)
        {
            if (watchAcceptances.Remove(id)) watchQueue.Remove(id);
        }

        private void SendWatchFrames()
        {
            if (watchQueue.Count == 0 || Time.realtimeSinceStartup < nextFrame) return;
            nextFrame = Time.realtimeSinceStartup + 1f / 6f;
            // One shared snapshot, even when several local rosters are waiting.
            byte[] data = PrivateRaceWatch.Capture();
            if (data == null || data.Length == 0 || data.Length > RaceWatchFrame.MaxBytes) return;
            foreach (int id in watchQueue)
                if (NetworkServer.connections.TryGetValue(id, out var conn))
                    conn.Send(new RoomWatchFrame { Data = data });
        }

        private void OnWatch(RoomWatch response)
        {
            if (!clientAnswered || clientAccepted || Watch != null || Time.realtimeSinceStartup >= clientDeadline
                || !PrivateRoomTicket.EqualHex(PrivateRoomTicket.WatchProof(clientKey, challenge, clientNonce), response.Proof))
            { ClientFailure = "server-watch-proof-rejected"; ClientReject(NetworkClient.connection); return; }
            WaitingForTeamSetup = response.Locked;
            Watch = new PrivateRaceWatch(response.CoveredCar);
            ClientStage = "watching";
            clientDeadline = 0; // The transport monitors disconnects for the duration of the race.
        }

        private void OnWatchFrame(RoomWatchFrame frame)
        {
            if (Watch == null) { ClientReject(NetworkClient.connection); return; }
            Watch.Receive(frame.Data);
        }

        private void OnChallenge(RoomChallenge request)
        {
            var conn = NetworkClient.connection;
            if (clientAnswered || clientAccepted || clientDeadline == 0 || Time.realtimeSinceStartup >= clientDeadline
                || !PrivateRoomTicket.IsHex(request.Nonce, 64)
                || !PrivateRoomTicket.EqualHex(PrivateRoomTicket.CreateProof(clientKey, request.Nonce, clientNonce, true), request.ServerProof))
            { ClientFailure = "server-challenge-proof-rejected"; ClientReject(conn); return; }
            challenge = request.Nonce; clientAnswered = true;
            ClientStage = "answer-sent";
            conn.Send(new RoomAnswer { Proof = PrivateRoomTicket.CreateProof(clientKey, challenge, clientNonce, false) });
        }

        private void OnAccepted(RoomAccepted response)
        {
            var conn = NetworkClient.connection;
            if (!clientAnswered || clientAccepted || (Watch == null && Time.realtimeSinceStartup >= clientDeadline)
                || !PrivateRoomTicket.EqualHex(PrivateRoomTicket.AcceptanceProof(clientKey, challenge, clientNonce), response.Proof))
            { ClientFailure = "server-acceptance-proof-rejected"; ClientReject(conn); return; }
            Watch?.Clear(); Watch = null;
            clientAccepted = true; clientDeadline = 0;
            LoadingRace = response.Racing;
            ClientStage = "authenticated";
            ClientAccept(conn);
            Diagnostic?.Invoke("Private server and room admission authenticated.");
        }

        private void Reject(NetworkConnection conn)
        {
            RemoveWatch(conn.connectionId);
            waiting.Remove(conn.connectionId); challenges.Remove(conn.connectionId); accepted.Remove(conn.connectionId);
            clockNonces.Remove(conn.connectionId); registrationDeadlines.Remove(conn.connectionId);
            admission?.Disconnect(conn.connectionId);
            conn.authenticationData = null;
            conn.isAuthenticated = false;
            ServerReject(conn);
        }

        private static void ReleaseDisconnectedPeer(NetworkConnection conn)
        {
            var auth = NetworkManager.singleton?.authenticator as PrivateRoomAuthenticator;
            if (auth == null) return;
            auth.RemoveWatch(conn.connectionId);
            auth.waiting.Remove(conn.connectionId); auth.challenges.Remove(conn.connectionId);
            auth.clockNonces.Remove(conn.connectionId); auth.registrationDeadlines.Remove(conn.connectionId);
            auth.accepted.Remove(conn.connectionId); auth.admission?.Disconnect(conn.connectionId);
            conn.authenticationData = null;
            conn.isAuthenticated = false;
        }

        public void CloseRoom()
        {
            admission?.Close();
            foreach (var conn in NetworkServer.connections.Values.ToArray()) Reject(conn);
        }

        private void Update()
        {
            if (serverRunning)
            {
                if (!admission.IsOpen(Now)) { CloseRoom(); return; }
                // Admission removes the pending ID before accepting it. Snapshot
                // both disjoint sets because rejection can remove a connection.
                rosterSnapshot.Clear();
                foreach (int id in waiting.Keys) rosterSnapshot.Add(id);
                foreach (int id in accepted) rosterSnapshot.Add(id);
                rosterSnapshot.AddRange(watchQueue);
                foreach (int id in rosterSnapshot)
                {
                    if (!NetworkServer.connections.TryGetValue(id, out var conn))
                    {
                        waiting.Remove(id); challenges.Remove(id); clockNonces.Remove(id);
                        RemoveWatch(id); accepted.Remove(id); registrationDeadlines.Remove(id); admission.Disconnect(id);
                    }
                    else if ((waiting.TryGetValue(id, out float deadline) || registrationDeadlines.TryGetValue(id, out deadline))
                        && Time.realtimeSinceStartup >= deadline) Reject(conn);
                }
                SendWatchFrames();
            }
            if (clientDeadline != 0 && Time.realtimeSinceStartup >= clientDeadline && NetworkClient.connection != null)
            { clientDeadline = 0; ClientFailure = "handshake-timeout"; ClientReject(NetworkClient.connection); }
        }

        private static bool AllowPlayerAdd(ConnectedClient __instance, AddPlayerRequest addPlayerRequest)
        {
            var auth = NetworkManager.singleton?.authenticator as PrivateRoomAuthenticator;
            if (auth == null) return true;
            var conn = __instance.connectionToClient;
            var binding = conn?.authenticationData as Binding;
            string player = PrivatePlayerId.Encode(addPlayerRequest.playerTeamId.value.front, addPlayerRequest.playerTeamId.value.back);
            bool allowed = conn != null && conn.isAuthenticated && binding != null && auth.accepted.Contains(conn.connectionId)
                && auth.registrationDeadlines.ContainsKey(conn.connectionId)
                && __instance.NumPlayers < binding.Roster.Count && !__instance.playerRacingTeamIDs.Contains(addPlayerRequest.playerTeamId)
                && auth.admission.MatchesSeat(conn.connectionId, addPlayerRequest.inputSource, player, Now)
                && (addPlayerRequest.inputSource == (int)RacerInputSource.LocalPlayer1 || string.IsNullOrEmpty(addPlayerRequest.playFabEntityId));
            if (allowed && auth.RegisterRacingDriver?.Invoke(__instance, addPlayerRequest) == true) return false;
            allowed = allowed && (auth.Accepting || auth.RegisterAtIntermission?.Invoke() == true);
            if (!allowed && conn != null) auth.Reject(conn);
            return allowed;
        }

        private static void CheckRosterRegistered(ConnectedClient __instance)
        {
            var auth = NetworkManager.singleton?.authenticator as PrivateRoomAuthenticator;
            var conn = __instance.connectionToClient;
            var binding = conn?.authenticationData as Binding;
            if (auth != null && binding != null && __instance.NumPlayers == binding.Roster.Count)
                auth.registrationDeadlines.Remove(conn.connectionId);
        }

        private static bool RefusePlayerReplacement(ConnectedClient __instance)
        {
            var auth = NetworkManager.singleton?.authenticator as PrivateRoomAuthenticator;
            if (auth == null) return true;
            // Rejoin with a fresh grant to change the fixed roster. Vehicle
            // configuration uses other native commands.
            if (__instance.connectionToClient != null) auth.Reject(__instance.connectionToClient);
            return false;
        }

        private static bool KeepRegisteredRoster(ConnectedClient __instance)
        {
            // A peer may leave the room (including native race Quit), which
            // removes its entire roster. Direct partial-drop commands must not
            // leave reserved controller slots absent from the native roster.
            var auth = NetworkManager.singleton?.authenticator as PrivateRoomAuthenticator;
            var binding = __instance.connectionToClient?.authenticationData as Binding;
            return auth == null || !auth.allowCouch || binding == null;
        }

        private static void DisconnectDroppedRoster(ConnectedClient __instance)
        {
            var auth = NetworkManager.singleton?.authenticator as PrivateRoomAuthenticator;
            var conn = __instance.connectionToClient;
            var binding = conn?.authenticationData as Binding;
            if (auth != null && auth.allowCouch && binding != null && __instance.NumPlayers == 0)
                conn.Disconnect();
        }

        private static string ReadBounded(NetworkReader reader, int max)
        {
            string value = reader.ReadString();
            if (value == null || value.Length > max) throw new FormatException("Invalid private message length.");
            return value;
        }

        public static void PrepareCodec()
        {
            var messages = new[] { typeof(RoomHello), typeof(RoomChallenge), typeof(RoomAnswer), typeof(RoomAccepted),
                typeof(RoomClock), typeof(RoomWatch), typeof(RoomWatchFrame) };
            var getId = typeof(MessagePacking).GetMethod("GetId");
            var ids = messages.ToDictionary(t => (int)getId.MakeGenericMethod(t).Invoke(null, null), t => t);
            foreach (var assembly in new[] { typeof(NetworkMessage).Assembly, typeof(CSNetworkManager).Assembly, typeof(RoomHello).Assembly })
                foreach (var type in assembly.GetTypes())
                    if (type.IsValueType && !type.ContainsGenericParameters && typeof(NetworkMessage).IsAssignableFrom(type))
                    {
                        int id = (int)getId.MakeGenericMethod(type).Invoke(null, null);
                        if (ids.TryGetValue(id, out var ours) && ours != type)
                            throw new InvalidOperationException("Private network message ID collision: " + type.FullName);
                    }
            Writer<RoomHello>.write = (w, m) => { w.WriteString(m.Ticket); w.WriteString(m.ClockNonce); };
            Reader<RoomHello>.read = r => new RoomHello { Ticket = ReadBounded(r, 512), ClockNonce = ReadBounded(r, 64) };
            Writer<RoomClock>.write = (w, m) => { w.WriteInt64(m.Timestamp); w.WriteString(m.Nonce); w.WriteString(m.Proof); };
            Reader<RoomClock>.read = r => new RoomClock { Timestamp = r.ReadInt64(), Nonce = ReadBounded(r, 64), Proof = ReadBounded(r, 64) };
            Writer<RoomChallenge>.write = (w, m) => { w.WriteString(m.Nonce); w.WriteString(m.ServerProof); };
            Reader<RoomChallenge>.read = r => new RoomChallenge { Nonce = ReadBounded(r, 64), ServerProof = ReadBounded(r, 64) };
            Writer<RoomAnswer>.write = (w, m) => w.WriteString(m.Proof);
            Reader<RoomAnswer>.read = r => new RoomAnswer { Proof = ReadBounded(r, 64) };
            Writer<RoomAccepted>.write = (w, m) => { w.WriteString(m.Proof); if (m.Racing) w.WriteByte(1); };
            Reader<RoomAccepted>.read = r => new RoomAccepted { Proof = ReadBounded(r, 64), Racing = r.Position < r.Length && r.ReadByte() == 1 };
            Writer<RoomWatch>.write = (w, m) => {
                w.WriteString(m.Proof);
                w.WriteByte((byte)((m.Locked ? 1 : 0) | (m.CoveredCar != 0 ? 2 : 0)));
                if (m.CoveredCar != 0) w.WriteInt32(unchecked((int)m.CoveredCar));
            };
            Reader<RoomWatch>.read = r => {
                string proof = ReadBounded(r, 64);
                byte flags = r.ReadByte();
                if (flags > 3) throw new FormatException("Invalid spectator flags.");
                return new RoomWatch { Proof = proof, Locked = (flags & 1) != 0,
                    CoveredCar = (flags & 2) == 0 ? 0u : unchecked((uint)r.ReadInt32()) };
            };
            Writer<RoomWatchFrame>.write = (w, m) => { w.WriteInt32(m.Data.Length); w.WriteBytes(m.Data, 0, m.Data.Length); };
            Reader<RoomWatchFrame>.read = r =>
            {
                int size = r.ReadInt32();
                if (size < 1 || size > RaceWatchFrame.MaxBytes) throw new FormatException("Invalid race watch snapshot length.");
                return new RoomWatchFrame { Data = r.ReadBytes(size) };
            };
        }
    }
}
