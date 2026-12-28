using System;
using System.Collections.Generic;
using System.IO;
using CircuitSuperstars.NetworkPhysics;
using Mirror;

namespace CircuitSuperExpand.StandaloneRuntime
{
    // Mirror's batch may contain other messages after this one. The length
    // delimits just this group's records and the segment borrows the reader buffer.
    public struct PrivateRaceSnapshotGroup : NetworkMessage
    {
        internal uint PhysicsNetId, SegmentStart, Tick;
        internal double ServerTime;
        internal ArraySegment<byte> Records;

        // Message ID (2), three uints, double, record byte count (2).
        internal const int HeaderBytes = 24;
        // Native pose (57), inputs (1..5), ACK (4), last recovery tick (4), flags (1).
        internal const int MaximumRecordBytes = 71;
        internal const int MaximumPacketBytes = 1199;

        internal static void Write(NetworkWriter writer, PrivateRaceSnapshotGroup group)
        {
            if (group.Records.Count <= 0 || group.Records.Count > MaximumPacketBytes - HeaderBytes)
                throw new InvalidDataException("Invalid private snapshot group size.");
            writer.WriteUInt32(group.PhysicsNetId);
            writer.WriteUInt32(group.SegmentStart);
            writer.WriteUInt32(group.Tick);
            writer.WriteDouble(group.ServerTime);
            writer.WriteUInt16((ushort)group.Records.Count);
            writer.WriteBytes(group.Records.Array, group.Records.Offset, group.Records.Count);
        }

        internal static PrivateRaceSnapshotGroup Read(NetworkReader reader)
        {
            var group = new PrivateRaceSnapshotGroup {
                PhysicsNetId = reader.ReadUInt32(), SegmentStart = reader.ReadUInt32(),
                Tick = reader.ReadUInt32(), ServerTime = reader.ReadDouble()
            };
            int size = reader.ReadUInt16();
            if (size <= 0 || size > MaximumPacketBytes - HeaderBytes)
                throw new InvalidDataException("Invalid private snapshot group size.");
            group.Records = reader.ReadBytesSegment(size);
            return group;
        }

        internal static void WriteRecord(NetworkWriter writer, in PhysicsServerSimulationResult result, int i, uint recoveryTick)
        {
            writer.WriteNetworkRigidbodySnapshot(result.allSnapshots[i]);
            writer.WriteNetworkRigidbodyInputs(result.allUserInputs[i]);
            writer.WriteUInt32(result.allLastReceivedClientTickNumbers[i]);
            writer.WriteUInt32(recoveryTick);
            writer.WriteByte((byte)((result.allIsFullyServerControlled[i] ? 1 : 0) | (result.allIsFreeFalling[i] ? 2 : 0)));
        }

        internal struct BodyRecord
        {
            internal NetworkRigidbodySnapshot Pose;
            internal NetworkRigidbodyInputs Inputs;
            internal uint Ack, RecoveryTick;
            internal bool ServerControlled, FreeFalling;
        }

        internal static bool ValidPose(in NetworkRigidbodySnapshot pose)
        {
            // Native delta comparisons cannot reject NaN. Both directions
            // carry raw solver quaternions, which should already be unit length.
            var q = pose.rotation;
            float squared = q.x*q.x + q.y*q.y + q.z*q.z + q.w*q.w;
            return pose.netId != 0 && pose.layer >= 0 && pose.layer <= 31
                && squared >= .99f && squared <= 1.01f
                && Finite(pose.position) && Finite(pose.velocity) && Finite(pose.angularVelocity);
        }

        private static bool Finite(UnityEngine.Vector3 vector)
        {
            return NetcodePolicies.Finite(vector.x) && NetcodePolicies.Finite(vector.y) && NetcodePolicies.Finite(vector.z);
        }

        internal static BodyRecord ReadRecord(NetworkReader reader)
        {
            var record = new BodyRecord {
                Pose = reader.ReadNetworkRigidbodySnapshot(), Inputs = reader.ReadNetworkRigidbodyInputs(),
                Ack = reader.ReadUInt32(), RecoveryTick = reader.ReadUInt32()
            };
            byte flags = reader.ReadByte();
            if (flags > 3) throw new InvalidDataException("Invalid private snapshot flags.");
            // Consume the entire record before discarding it so a bad car
            // cannot suppress the other poses in an otherwise valid group.
            if (!ValidPose(in record.Pose)) return default(BodyRecord);
            record.ServerControlled = (flags & 1) != 0;
            record.FreeFalling = (flags & 2) != 0;
            return record;
        }

        internal static void SendGroups(uint owner, uint segmentStart, in PhysicsServerSimulationResult result,
            int transportMaximum, Dictionary<uint, uint> lastRecovery, Action<PrivateRaceSnapshotGroup, int> deliver)
        {
            var group = new PrivateRaceSnapshotGroup {
                PhysicsNetId = owner, SegmentStart = segmentStart,
                Tick = result.tickNumber, ServerTime = result.serverLocalTime
            };
            int maximum = Math.Min(PrivateRaceSnapshotGroup.MaximumPacketBytes, transportMaximum);
            int budget = maximum - PrivateRaceSnapshotGroup.HeaderBytes;
            if (budget < PrivateRaceSnapshotGroup.MaximumRecordBytes)
                throw new InvalidOperationException("Private transport cannot fit a single physics body.");
            using (var writer = NetworkWriterPool.GetWriter())
            {
                for (int i = 0; i < result.allSnapshots.Count; i++)
                {
                    if (writer.Position + PrivateRaceSnapshotGroup.MaximumRecordBytes > budget)
                    {
                        group.Records = writer.ToArraySegment();
                        deliver(group, 1);
                        writer.SetLength(0);
                    }
                    uint netId = result.allSnapshots[i].netId;
                    if (result.allIsTeleporting[i]) lastRecovery[netId] = result.tickNumber;
                    lastRecovery.TryGetValue(netId, out uint recoveryTick);
                    int offset = writer.Position;
                    PrivateRaceSnapshotGroup.WriteRecord(writer, in result, i, recoveryTick);
                    if (result.allIsTeleporting[i])
                    {
                        // A reliable recovery copy also covers the last result
                        // of a segment. Later unreliable poses carry the epoch.
                        var bytes = writer.ToArraySegment();
                        group.Records = new ArraySegment<byte>(bytes.Array, bytes.Offset + offset, bytes.Count - offset);
                        deliver(group, 0);
                    }
                }
                if (writer.Position > 0)
                {
                    group.Records = writer.ToArraySegment();
                    deliver(group, 1);
                }
            }
        }

        // Recovery and snapshot ordering are independent per body. Losing
        // chunk A cannot cause the arrival of chunk B to discard A's next pose.
        internal sealed class Timeline
        {
            private uint physicsNetId, segmentStart;
            private readonly Dictionary<uint, BodyCursor> bodies = new Dictionary<uint, BodyCursor>();
            private struct BodyCursor { internal uint Tick, Recovery; }

            internal void Reset(uint owner, uint start)
            {
                physicsNetId = owner;
                segmentStart = start;
                bodies.Clear();
            }

            internal bool Accepts(in PrivateRaceSnapshotGroup group)
            {
                return physicsNetId != 0 && group.PhysicsNetId == physicsNetId && group.SegmentStart == segmentStart
                    && group.Tick > segmentStart && !double.IsInfinity(group.ServerTime) && !double.IsNaN(group.ServerTime);
            }

            internal bool Admit(uint netId, uint tick, uint recovery, out bool teleport)
            {
                teleport = false;
                bodies.TryGetValue(netId, out var last);
                if (netId == 0 || tick <= last.Tick || recovery < last.Recovery || recovery > tick
                    || (recovery != 0 && recovery <= segmentStart)) return false;
                teleport = recovery != last.Recovery;
                bodies[netId] = new BodyCursor { Tick = tick, Recovery = recovery };
                return true;
            }
        }
    }
}
