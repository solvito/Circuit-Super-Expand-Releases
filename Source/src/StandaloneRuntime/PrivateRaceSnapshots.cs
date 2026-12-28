using System;
using System.Collections.Generic;
using CircuitSuperstars.NetworkPhysics;
using HarmonyLib;
using Mirror;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal static class PrivateRaceSnapshots
    {
        private static Func<bool> privateSession;
        private static PhysicsClient serverOwner, clientOwner;
        private static uint serverSegment;
        internal static uint ActiveSegment => serverSegment;
        internal static float LastHandoffPose { get; private set; }
        internal static uint AwaitingCar;
        private static readonly Dictionary<uint, uint> LastRecovery = new Dictionary<uint, uint>();
        private static readonly PrivateRaceSnapshotGroup.Timeline Received = new PrivateRaceSnapshotGroup.Timeline();

        private delegate bool FindBody(PhysicsClient client, uint netId, out ClientRigidbody body);
        private static readonly FindBody Find = (FindBody)Delegate.CreateDelegate(typeof(FindBody),
            AccessTools.DeclaredMethod(typeof(PhysicsClient), "TryFindOrCreateClientRigidbody"));
        private static readonly AccessTools.FieldRef<PhysicsClient, uint> ServerTickSeen =
            AccessTools.FieldRefAccess<PhysicsClient, uint>("lastServerTickNumber");
        private static readonly AccessTools.FieldRef<ClientRigidbody, uint> PendingTick =
            AccessTools.FieldRefAccess<ClientRigidbody, uint>("pendingRemoteTickNumber");
        private static readonly AccessTools.FieldRef<ClientRigidbody, uint> ProcessedTick =
            AccessTools.FieldRefAccess<ClientRigidbody, uint>("lastProcessedRemoteTickNumber");
        private static readonly AccessTools.FieldRef<ClientRigidbody, bool> PendingTeleport =
            AccessTools.FieldRefAccess<ClientRigidbody, bool>("pendingRemoteTeleported");
        private static readonly AccessTools.FieldRef<ClientRigidbody, NetworkRigidbodySnapshotWithExtras> PendingSnapshot =
            AccessTools.FieldRefAccess<ClientRigidbody, NetworkRigidbodySnapshotWithExtras>("pendingRemoteSnapshot");

        internal static void Install(Harmony harmony, Func<bool> isPrivateSession)
        {
            privateSession = isPrivateSession;
            PrivateRaceInputs.Install(harmony, isPrivateSession);
            PrivateLagProtection.Install(harmony, isPrivateSession);
            VehicleContactFixes.Install(harmony);
            PrivateRaceSnapshotPose.Install(harmony, isPrivateSession);
            Writer<PrivateRaceSnapshotGroup>.write = PrivateRaceSnapshotGroup.Write;
            Reader<PrivateRaceSnapshotGroup>.read = PrivateRaceSnapshotGroup.Read;
            harmony.Patch(AccessTools.DeclaredMethod(typeof(PhysicsClient), "ServerSetIsPhysicsNetworked"),
                prefix: Hook(nameof(ServerSegment)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(PhysicsClient), "UserCode_RpcSetIsPhysicsNetworked"),
                postfix: Hook(nameof(ClientSegment)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(PhysicsClient), "RpcServerSimulationResult"),
                prefix: Hook(nameof(Send)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(ClientRigidbody), "PrePhysicsUpdate"),
                prefix: Hook(nameof(PrepareClientPose)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(PhysicsClient), "OnDisable"),
                postfix: Hook(nameof(Disable)));
        }

        private static HarmonyMethod Hook(string method) { return new HarmonyMethod(typeof(PrivateRaceSnapshots), method); }

        internal static void RegisterClient()
        {
            PrivateLagProtection.RegisterClient();
            NetworkClient.UnregisterHandler<PrivateRaceSnapshotGroup>();
            NetworkClient.RegisterHandler<PrivateRaceSnapshotGroup>(Receive, true);
        }

        private static void ServerSegment(PhysicsClient __instance, bool v, uint serverTickNumber)
        {
            if (!privateSession() || !NetworkServer.active || NetworkClient.active) return;
            serverOwner = v ? __instance : null;
            serverSegment = serverTickNumber;
            PrivateRaceInputs.BeginServer(serverOwner, serverSegment);
            PrivateLagProtection.ServerSegment(v);
            LastRecovery.Clear();
        }

        private static void ClientSegment(PhysicsClient __instance, bool v, uint serverTickNumber)
        {
            if (!privateSession() || !NetworkClient.active || NetworkServer.active) return;
            clientOwner = v ? __instance : null;
            PrivateRaceInputs.BeginClient(clientOwner, serverTickNumber);
            Received.Reset(v ? __instance.netId : 0, serverTickNumber);
        }

        internal static void ResumeSegment(PhysicsClient client, uint segment, uint car)
        {
            // The joining client's clock starts at the current tick, but grouped
            // snapshots and input still identify the original race segment.
            ClientSegment(client, true, segment);
            AwaitingCar = car;
            LastHandoffPose = -1;
        }

        private static void Disable(PhysicsClient __instance)
        {
            if (ReferenceEquals(clientOwner, __instance))
            {
                clientOwner = null;
                PrivateRaceInputs.BeginClient(null, 0);
                Received.Reset(0, 0);
            }
            if (ReferenceEquals(serverOwner, __instance))
            {
                serverOwner = null;
                PrivateRaceInputs.BeginServer(null, 0);
                PrivateLagProtection.ServerSegment(false);
                LastRecovery.Clear();
            }
        }

        private static readonly Action<PrivateRaceSnapshotGroup, int> Deliver = (group, channel) =>
            NetworkServer.SendToReady(serverOwner.netIdentity, group, true, channel);

        private static bool Send(PhysicsClient __instance, PhysicsServerSimulationResult result)
        {
            if (!privateSession() || !NetworkServer.active || NetworkClient.active) return true;
            if (!ReferenceEquals(serverOwner, __instance) || result.allSnapshots == null) return false;
            PrivateRaceSnapshotGroup.SendGroups(__instance.netId, serverSegment, in result,
                Transport.activeTransport.GetMaxPacketSize(1), LastRecovery, Deliver);
            return false;
        }

        private static void Receive(PrivateRaceSnapshotGroup group)
        {
            var client = clientOwner;
            if (!privateSession() || NetworkServer.active || !NetworkClient.active || client == null
                || client != PhysicsClient.Instance || !Received.Accepts(in group)) return;
            bool accepted = false;
            using (var reader = NetworkReaderPool.GetReader(group.Records))
            {
                while (reader.Position < reader.Length)
                {
                    var data = PrivateRaceSnapshotGroup.ReadRecord(reader);
                    var pose = data.Pose;
                    if (pose.netId == 0 || !Find(client, pose.netId, out var body)
                        || !Received.Admit(pose.netId, group.Tick, data.RecoveryTick, out bool teleport)) continue;
                    body.StoreServerSimulationResult(group.Tick, group.ServerTime, in pose, data.Inputs,
                        data.Ack, data.ServerControlled, teleport, data.FreeFalling);
                    if (pose.netId == AwaitingCar) LastHandoffPose = UnityEngine.Time.realtimeSinceStartup;
                    accepted = true;
                }
            }
            // The native clock still tracks the newest batch. Independent bodies
            // in an earlier group can be accepted without rewinding that clock.
            if (accepted) ServerTickSeen(client) = Math.Max(ServerTickSeen(client), group.Tick);
        }

        private static void PrepareClientPose(ClientRigidbody __instance, uint clientTickNumber)
        {
            if (clientOwner == null || !privateSession()) return;
            uint tick = PendingTick(__instance);
            if (tick <= ProcessedTick(__instance)) return;
            OriginalGameNetcodeFixes.PreserveGhostLayer(__instance);
            if (!PendingTeleport(__instance) || tick >= clientTickNumber
                || clientTickNumber - tick < __instance.localHistory.Count) return;
            // Native PrePhysicsUpdate discards an old pose outside its history
            // before reaching its teleport branch. Honor the discontinuity on
            // this physics step; native code still consumes the inputs and ACK.
            var pose = PendingSnapshot(__instance).rigidbodySnapshot;
            PhysicsClientCorrector.TeleportRigidbody(__instance.transform, __instance.rigidbody, in pose);
            __instance.localHistory.Clear();
            PendingTeleport(__instance) = false;
        }
    }
}
