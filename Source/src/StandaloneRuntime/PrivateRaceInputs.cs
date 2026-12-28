using System;
using System.Collections.Generic;
using CircuitSuperstars;
using CircuitSuperstars.NetworkPhysics;
using HarmonyLib;
using Mirror;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal static class PrivateRaceInputs
    {
        private static Func<bool> privateSession;
        private static PhysicsClient serverOwner, clientOwner;
        private static uint serverStart, clientStart, generation, firstTick, lastSent, previousGenerationHigh;
        private static readonly PrivateRaceInputGroup.Source[] Sources = new PrivateRaceInputGroup.Source[PrivateRaceInputGroup.MaximumSeats];
        private static readonly PrivateRaceInputGroup.Decoder Decoder = new PrivateRaceInputGroup.Decoder();
        private static readonly Action<PrivateRaceInputGroup> Deliver = group => NetworkClient.Send(group, 1);
        private static readonly Action<PhysicsServer, PhysicsClientSnapshotBundle, NetworkConnectionToClient> ReceiveNative =
            (Action<PhysicsServer, PhysicsClientSnapshotBundle, NetworkConnectionToClient>)Delegate.CreateDelegate(
                typeof(Action<PhysicsServer, PhysicsClientSnapshotBundle, NetworkConnectionToClient>),
                AccessTools.DeclaredMethod(typeof(PhysicsServer), "ServerReceivedClientSnapshotBundle"));
        // Native receipt is synchronous on the main thread. Never retain the
        // borrowed Mirror packet or connection beyond this one callback.
        private static NetworkConnectionToClient submitting;
        private static uint submittingGeneration, submittingFirst;

        internal static void Install(Harmony harmony, Func<bool> isPrivateSession)
        {
            privateSession = isPrivateSession;
            Writer<PrivateRaceInputGroup>.write = PrivateRaceInputGroup.Write;
            Reader<PrivateRaceInputGroup>.read = PrivateRaceInputGroup.Read;
            harmony.Patch(AccessTools.DeclaredMethod(typeof(PhysicsClient), "SendClientSnapshotBundle"),
                prefix: new HarmonyMethod(typeof(PrivateRaceInputs), nameof(UseNativeSender)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(PhysicsClient), "PostPhysicsUpdate"),
                postfix: new HarmonyMethod(typeof(PrivateRaceInputs), nameof(Submit)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(PhysicsServer), "ServerReceivedClientRigidbodySnapshot"),
                prefix: new HarmonyMethod(typeof(PrivateRaceInputs), nameof(AdmitDriver)));
        }

        internal static void BeginServer(PhysicsClient server, uint start)
        {
            serverOwner = server;
            serverStart = start;
            if (server == null) return;
            NetworkServer.UnregisterHandler<PrivateRaceInputGroup>();
            NetworkServer.RegisterHandler<PrivateRaceInputGroup>(Receive, true);
        }

        internal static void BeginClient(PhysicsClient client, uint start)
        {
            clientOwner = client;
            clientStart = start;
            generation = firstTick = lastSent = previousGenerationHigh = 0;
        }

        // The dedicated server itself calls the native sender inside SimulateFrame
        // for locally owned bodies. Only replace the pure private client path.
        private static bool UseNativeSender()
        { return NetworkServer.active || !NetworkClient.active || !privateSession(); }

        private static void Submit(PhysicsClient __instance, bool ___isPhysicsNetworked, uint ___clientTickNumber,
            List<ClientRigidbody> ___clientRigidbodies)
        {
            if (!___isPhysicsNetworked || !ReferenceEquals(clientOwner, __instance) || UseNativeSender()
                || PhysicsServer.Instance == null || ___clientTickNumber <= clientStart) return;
            uint tick = ___clientTickNumber;
            uint current = OriginalGameNetcodeFixes.InputGeneration(__instance);
            if (current == 0) return;
            if (current != generation)
            {
                previousGenerationHigh = Math.Max(previousGenerationHigh, lastSent);
                generation = current;
                firstTick = tick;
                lastSent = 0;
            }
            var local = ConnectedClient.FindLocalClient();
            if (local == null) return;
            int count = 0;
            bool changed = false;
            try
            {
                foreach (var body in ___clientRigidbodies)
                {
                    if (!body.isLocalRigidbody || body.localHistory.Count == 0 || body.netId == 0
                        || body.ccssr.FindOwnerClient() != local) continue;
                    if (count == Sources.Length) break;
                    Sources[count] = new PrivateRaceInputGroup.Source {
                        History = body.localHistory, Ack = body.ServerLastAcknowledgedTickNumber,
                        PreviousGenerationHigh = previousGenerationHigh
                    };
                    changed |= Sources[count].Changed();
                    count++;
                }
                if (count == 0) return;
                if (PrivateMotionMetrics.Enabled)
                {
                    PrivateMotionMetrics.Current.generation = current;
                    PrivateMotionMetrics.Current.lastGeneratedTick = tick;
                }
                if (!NetcodePolicies.InputDue(tick, lastSent, NetworkTime.rtt, changed)) return;
                var group = new PrivateRaceInputGroup {
                    PhysicsNetId = __instance.netId, SegmentStart = clientStart,
                    Generation = current, FirstTick = firstTick, Tick = tick
                };
                group.Send(Sources, count, Transport.activeTransport.GetMaxPacketSize(1), Deliver);
                lastSent = tick;
                if (PrivateMotionMetrics.Enabled)
                {
                    PrivateMotionMetrics.Current.inputStepsSent++;
                    PrivateMotionMetrics.Current.lastSentTick = tick;
                }
            }
            finally { Array.Clear(Sources, 0, count); }
        }

        private static void Receive(NetworkConnection sender, PrivateRaceInputGroup group)
        {
            if (!NetworkServer.active || NetworkClient.active || !privateSession()
                || !(sender is NetworkConnectionToClient connection) || !connection.isAuthenticated || !connection.isReady
                || serverOwner == null || serverOwner != PhysicsClient.Instance || !group.Matches(serverOwner.netId, serverStart)) return;
            var server = PhysicsServer.Instance;
            if (server == null) return;
            if (NetcodePolicies.TooFarAhead(group.Tick, server.LastSimulatedTickNumber))
            {
                serverOwner.TargetNotifyRunningAhead(connection, group.Tick, server.LastSimulatedTickNumber);
                return;
            }
            var bundle = Decoder.Decode(in group);
            if (bundle.dataByNetId.Count == 0) return;
            submitting = connection;
            submittingGeneration = group.Generation;
            submittingFirst = group.FirstTick;
            try { ReceiveNative(server, bundle, connection); }
            finally { submitting = null; }
        }

        // Runs after the native kicked-client and ownership checks, before
        // native first-writer-wins insertion. Legacy untagged remote bundles
        // cannot overwrite a rebase. The server's own AI calls have no sender.
        private static bool AdmitDriver(PhysicsServer __instance, ServerRigidbody serverRigidbody,
            uint tickNumber, NetworkConnectionToClient sender, NetworkRigidbodySnapshot? rigidbodySnapshot)
        {
            if (sender == null || !privateSession()) return true;
            if (!ReferenceEquals(sender, submitting) || serverRigidbody.connectedClient == null
                || !ReferenceEquals(sender, serverRigidbody.connectedClient.connectionToClient)
                || !OriginalGameNetcodeFixes.AdmitGeneration(__instance, serverRigidbody,
                    submittingGeneration, submittingFirst, tickNumber)) return false;
            if (PrivateMotionMetrics.Enabled && rigidbodySnapshot.HasValue)
            {
                PrivateMotionMetrics.Current.lastArrivalInputTick = tickNumber;
                PrivateMotionMetrics.Current.lastSimulatedAtArrival = __instance.LastSimulatedTickNumber;
                if (tickNumber <= __instance.LastSimulatedTickNumber) PrivateMotionMetrics.Current.lateLatestInputs++;
                else PrivateMotionMetrics.Current.timelyLatestInputs++;
            }
            return true;
        }
    }
}
