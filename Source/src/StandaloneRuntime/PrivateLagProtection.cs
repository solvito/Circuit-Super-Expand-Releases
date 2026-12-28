using System;
using System.Collections.Generic;
using System.Diagnostics;
using CircuitSuperstars;
using HarmonyLib;
using Mirror;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal struct PrivateLagProbe : NetworkMessage
    {
        internal ulong Ticket;
        internal static void Write(NetworkWriter writer, PrivateLagProbe message) => writer.WriteUInt64(message.Ticket);
        internal static PrivateLagProbe Read(NetworkReader reader) => new PrivateLagProbe { Ticket = reader.ReadUInt64() };
    }

    internal static class PrivateLagProtection
    {
        private sealed class Peer
        {
            internal readonly LagProbeWindow window = new LagProbeWindow();
            internal uint seen;
            internal bool racing;
        }

        private struct Protection
        {
            internal uint seen;
            private AutomobileMotorController motor;
            private LagLimiter limiter;

            internal void Update(AutomobileMotorController controller, bool slow)
            {
                if (!ReferenceEquals(motor, controller))
                {
                    SetLimited(false);
                    motor = controller;
                    limiter = default;
                }
                SetLimited(slow);
            }

            internal void SetLimited(bool slow)
            {
                if (motor == null) return;
                int current = motor.numPenaltySpeedLimiters;
                int next = limiter.Update(current, slow);
                if (next != current) motor.NetworknumPenaltySpeedLimiters = next;
            }
        }

        private static Func<bool> privateSession;
        private static bool serverSegment;
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static long lastService;
        private static ulong ticket;
        private static uint step;
        private static readonly Dictionary<NetworkConnection, Peer> Peers = new Dictionary<NetworkConnection, Peer>();
        private static readonly Dictionary<AutomobilePipeline, Protection> Cars = new Dictionary<AutomobilePipeline, Protection>();
        private static readonly List<NetworkConnection> Departed = new List<NetworkConnection>();
        private static readonly List<AutomobilePipeline> Recovered = new List<AutomobilePipeline>();

        internal static void Install(Harmony harmony, Func<bool> isPrivateSession)
        {
            privateSession = isPrivateSession;
            Writer<PrivateLagProbe>.write = PrivateLagProbe.Write;
            Reader<PrivateLagProbe>.read = PrivateLagProbe.Read;
            harmony.Patch(AccessTools.DeclaredMethod(typeof(GhostingManager), "PhysicsUpdate"),
                prefix: new HarmonyMethod(typeof(PrivateLagProtection), nameof(BeforeGhosting)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(GhostingManager), "OnDisable"),
                prefix: new HarmonyMethod(typeof(PrivateLagProtection), nameof(Disable)));
        }

        internal static void RegisterClient()
        {
            NetworkClient.UnregisterHandler<PrivateLagProbe>();
            NetworkClient.RegisterHandler<PrivateLagProbe>(Echo, true);
        }

        internal static void ServerSegment(bool active)
        {
            Clear();
            serverSegment = active;
            if (!active) return;
            NetworkServer.UnregisterHandler<PrivateLagProbe>();
            NetworkServer.RegisterHandler<PrivateLagProbe>(Receive, true);
        }

        private static void Echo(PrivateLagProbe probe)
        {
            if (NetworkClient.active && !NetworkServer.active && privateSession())
                NetworkClient.Send(probe, 1);
        }

        private static long Now()
        {
            long now = Clock.ElapsedMilliseconds;
            // A long gap in servicing *all* clients invalidates the in-flight
            // timings. Discard before processing the first queued reply.
            long gap = now - lastService;
            if (gap > 100)
                foreach (var pair in Peers) pair.Value.window.DiscardAcrossServerStall(gap);
            lastService = now;
            return now;
        }

        private static void Receive(NetworkConnection sender, PrivateLagProbe probe)
        {
            if (serverSegment && NetworkServer.active && !NetworkClient.active && privateSession()
                && sender.isAuthenticated && sender.isReady && Peers.TryGetValue(sender, out var peer))
                peer.window.Receive(Now(), probe.Ticket);
        }

        // Keep the authoritative pose throughout the ghost-only interval too.
        internal static bool Protects(AutomobilePipeline car) => Cars.ContainsKey(car);

        private static void BeforeGhosting(GhostingManager __instance, float __0)
        {
            if (!serverSegment) return;
            var race = RaceManager.Instance;
            if (!NetworkServer.active || NetworkClient.active || !privateSession() || race == null
                || race.RacerData == null || (race.LocalStageId != RaceStageID.Countdown && race.LocalStageId != RaceStageID.Racing
                    && race.LocalStageId != RaceStageID.RaceFinalizing))
            {
                Clear();
                return;
            }

            long now = Now();
            bool racing = race.LocalStageId != RaceStageID.Countdown;
            step++;
            foreach (var pair in ConnectedClient.Registry)
            {
                var client = pair.Value;
                if (client == null || !(client.connectionToClient is NetworkConnectionToClient connection)
                    || !connection.isAuthenticated || !connection.isReady
                    || !NetworkServer.connections.TryGetValue(connection.connectionId, out var owner)
                    || !ReferenceEquals(connection, owner)) continue;
                Peer peer = null;
                for (int i = 0; i < client.playerRacingTeamIDs.Count; i++)
                {
                    var id = client.playerRacingTeamIDs[i];
                    if (race.RacerData.IsFinished(id) || !RacingTeamConfigurationManager.TryGetPlayingConfig(id, out var team)
                        || team.isAITeam || !RacingTeamIDComponent.AutomobileRegistry.TryGetValue(id, out var car)
                        || car == null || !car.isActiveAndEnabled) continue;
                    if (peer == null)
                    {
                        if (!Peers.TryGetValue(connection, out peer)) Peers.Add(connection, peer = new Peer());
                        peer.seen = step;
                        if (racing && !peer.racing) peer.window.BeginRacing(now);
                        peer.racing = racing;
                        if (peer.window.TrySend(now, ticket + 1))
                            connection.Send(new PrivateLagProbe { Ticket = ++ticket }, 1);
                    }
                    if (!racing || !peer.window.Ghosted(now)) continue;
                    // Native code consumes one step immediately, shares longer
                    // penalty/recovery timers and checks overlap before re-entry.
                    __instance.GhostForDuration(car.gameObject, __0 * 2f);
                    Cars.TryGetValue(car, out var protection);
                    protection.seen = step;
                    protection.Update(car.motorController, peer.window.Limited(now));
                    Cars[car] = protection;
                }
            }
            Sweep();
        }

        private static void Sweep()
        {
            foreach (var pair in Peers)
                if (pair.Value.seen != step) Departed.Add(pair.Key);
            foreach (var connection in Departed) Peers.Remove(connection);
            Departed.Clear();
            foreach (var pair in Cars)
                if (pair.Value.seen != step)
                {
                    pair.Value.SetLimited(false);
                    Recovered.Add(pair.Key);
                }
            foreach (var car in Recovered) Cars.Remove(car);
            Recovered.Clear();
        }

        private static void Disable(GhostingManager __instance)
        {
            if (ReferenceEquals(GhostingManager.Instance, __instance)) Clear();
        }

        private static void Clear()
        {
            foreach (var pair in Cars) pair.Value.SetLimited(false);
            Cars.Clear();
            Peers.Clear();
        }
    }
}
