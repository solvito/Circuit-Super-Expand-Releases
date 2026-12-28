using System;
using System.Collections.Generic;
using System.IO;
using CircuitSuperstars.NetworkPhysics;
using Mirror;

namespace CircuitSuperExpand.StandaloneRuntime
{
    // Private clients and server have matching runtime fingerprints. Keep the
    // game's exact input/pose codecs and add an explicit input-history epoch.
    public struct PrivateRaceInputGroup : NetworkMessage
    {
        internal uint PhysicsNetId, SegmentStart, Generation, FirstTick, Tick;
        internal ArraySegment<byte> Records;
        internal const int MaximumSeats = 4;
        internal const int HeaderBytes = 24; // Mirror ID, five uints and length
        private const int BodyBytes = 59; // full native pose, count and free fall
        private const int InputBytes = 5;

        internal static void Write(NetworkWriter writer, PrivateRaceInputGroup group)
        {
            CheckSize(group.Records.Count);
            writer.WriteUInt32(group.PhysicsNetId);
            writer.WriteUInt32(group.SegmentStart);
            writer.WriteUInt32(group.Generation);
            writer.WriteUInt32(group.FirstTick);
            writer.WriteUInt32(group.Tick);
            writer.WriteUInt16((ushort)group.Records.Count);
            writer.WriteBytes(group.Records.Array, group.Records.Offset, group.Records.Count);
        }

        internal static PrivateRaceInputGroup Read(NetworkReader reader)
        {
            var group = new PrivateRaceInputGroup {
                PhysicsNetId = reader.ReadUInt32(), SegmentStart = reader.ReadUInt32(),
                Generation = reader.ReadUInt32(), FirstTick = reader.ReadUInt32(), Tick = reader.ReadUInt32()
            };
            int size = reader.ReadUInt16();
            CheckSize(size);
            group.Records = reader.ReadBytesSegment(size);
            return group;
        }

        private static void CheckSize(int size)
        {
            if (size < BodyBytes || size > PrivateRaceSnapshotGroup.MaximumPacketBytes - HeaderBytes)
                throw new InvalidDataException("Invalid private input group size.");
        }

        internal bool Matches(uint owner, uint start)
        {
            return owner != 0 && PhysicsNetId == owner && SegmentStart == start
                && Generation != 0 && FirstTick > start && Tick >= FirstTick;
        }

        internal struct Source
        {
            internal List<NetworkRigidbodySnapshotWithExtras> History;
            internal uint Ack, PreviousGenerationHigh;

            internal bool Changed()
            {
                if (History.Count < 2) return true;
                var a = History[0].userInputs;
                var b = History[1].userInputs;
                return a.hasInputs != b.hasInputs || a.steer != b.steer || a.brake != b.brake
                    || a.throttle != b.throttle || a.clutch != b.clutch || a.respawn != b.respawn;
            }
        }

        internal void Send(Source[] seats, int count, int transportMaximum, Action<PrivateRaceInputGroup> deliver)
        {
            int budget = Math.Min(PrivateRaceSnapshotGroup.MaximumPacketBytes, transportMaximum) - HeaderBytes;
            int perPacket = budget / (BodyBytes + InputBytes);
            if (perPacket < 1) throw new InvalidOperationException("Private transport cannot fit a single driver.");
            using (var writer = NetworkWriterPool.GetWriter())
            {
                for (int offset = 0; offset < count; offset += perPacket)
                {
                    int n = Math.Min(perPacket, count - offset);
                    int limit = Math.Min(PhysicsClientSnapshotBundle.MaxUserInputsPerRigidbody, (budget / n - BodyBytes) / InputBytes);
                    for (int i = 0; i < n; i++)
                    {
                        var seat = seats[offset + i];
                        var history = seat.History;
                        var latest = history[0];
                        writer.WriteNetworkRigidbodySnapshot(latest.rigidbodySnapshot);
                        // An ACK has no generation. Even after our tick passes
                        // the old high-water mark, the ACK can still refer to
                        // old intent. Only an ACK above every old send is safe.
                        int inputs = Math.Min(limit, history.Count);
                        inputs = (int)Math.Min((uint)inputs, Tick - FirstTick + 1);
                        if (seat.Ack > seat.PreviousGenerationHigh && Tick > seat.Ack)
                            inputs = (int)Math.Min((uint)inputs, Tick - seat.Ack);
                        writer.WriteByte((byte)inputs);
                        for (int j = 0; j < inputs; j++) writer.WriteNetworkRigidbodyInputs(history[j].userInputs);
                        writer.WriteBoolean(latest.isFreeFalling);
                    }
                    Records = writer.ToArraySegment();
                    deliver(this);
                    writer.SetLength(0);
                }
            }
        }

        // The Mirror callback, native receipt, and pending-frame insertion
        // are synchronous. Only value copies survive this reusable decoder.
        internal sealed class Decoder
        {
            private PhysicsClientSnapshotBundle bundle;
            private readonly List<NetworkRigidbodyInputs>[] seats = new List<NetworkRigidbodyInputs>[MaximumSeats];

            internal PhysicsClientSnapshotBundle Decode(in PrivateRaceInputGroup group)
            {
                bundle.Initialize(group.Tick);
                using (var reader = NetworkReaderPool.GetReader(group.Records))
                {
                    int index = 0;
                    while (reader.Position < reader.Length)
                    {
                        var pose = reader.ReadNetworkRigidbodySnapshot();
                        int count = reader.ReadByte();
                        if (index >= MaximumSeats || pose.netId == 0 || bundle.dataByNetId.ContainsKey(pose.netId)
                            || count < 1 || count > PhysicsClientSnapshotBundle.MaxUserInputsPerRigidbody
                            || count - 1 > group.Tick - group.FirstTick)
                            throw new InvalidDataException("Invalid private driver history.");
                        var list = seats[index] ?? (seats[index] = new List<NetworkRigidbodyInputs>(PhysicsClientSnapshotBundle.MaxUserInputsPerRigidbody));
                        list.Clear();
                        for (int i = 0; i < count; i++) list.Add(reader.ReadNetworkRigidbodyInputs());
                        bool falling = reader.ReadBoolean();
                        index++;
                        if (!PrivateRaceSnapshotGroup.ValidPose(in pose)) continue;
                        bundle.dataByNetId.Add(pose.netId, new PhysicsClientSnapshotBundle.RigidbodyData {
                            mostRecentSnapshot = pose, allUserInputs = list, mostRecentIsFreeFalling = falling
                        });
                    }
                }
                return bundle;
            }
        }
    }
}
