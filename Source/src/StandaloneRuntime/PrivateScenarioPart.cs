using System;
using System.IO;
using CircuitSuperstars;
using HarmonyLib;
using Mirror;

namespace CircuitSuperExpand.StandaloneRuntime
{
    // RaceScenarioState replicates the entire result history, including every
    // driver's lap times. A late join also receives that history in its spawn.
    // Split only oversized messages for this object on the ordered channel.
    public struct PrivateScenarioPart : NetworkMessage
    {
        private const int MaximumBytes = 8 * 1024 * 1024;
        private const int HeaderBytes = 2 + 4 + 4 + 2; // Mirror ID, total, offset, size
        private int total, offset;
        private ArraySegment<byte> bytes;

        internal static void InstallServer(Harmony harmony)
        {
            harmony.Patch(AccessTools.DeclaredMethod(typeof(NetworkConnectionToClient), "Send",
                new[] {typeof(ArraySegment<byte>), typeof(int)}),
                prefix: new HarmonyMethod(typeof(PrivateScenarioPart), nameof(Send)));
        }

        private static bool Send(NetworkConnectionToClient __instance, ArraySegment<byte> segment, int channelId)
        {
            if (channelId != 0 || segment.Count <= ushort.MaxValue) return true;
            int limit = Transport.activeTransport.GetMaxPacketSize(channelId);
            if (segment.Count <= limit || RaceScenarioState.Instance == null) return true;
            return !TrySplit(segment, RaceScenarioState.Instance.netId, limit, __instance.Send<PrivateScenarioPart>);
        }

        internal static bool TrySplit(ArraySegment<byte> packet, uint scenarioId, int packetLimit,
            Action<PrivateScenarioPart, int> send)
        {
            if (packet.Count <= packetLimit || packet.Count > MaximumBytes || scenarioId == 0) return false;
            var reader = new NetworkReader(packet);
            // Both native messages start with the object ID immediately after the Mirror header.
            if (!MessagePacking.Unpack(reader, out int type) ||
                (type != MessagePacking.GetId<UpdateVarsMessage>() && type != MessagePacking.GetId<SpawnMessage>()) ||
                reader.ReadUInt32() != scenarioId) return false;

            int chunk = Math.Min(ushort.MaxValue, packetLimit - HeaderBytes);
            if (chunk <= 0) return false;
            for (int i = 0; i < packet.Count; i += chunk)
                send(new PrivateScenarioPart {
                    total = packet.Count, offset = i,
                    bytes = new ArraySegment<byte>(packet.Array, packet.Offset + i, Math.Min(chunk, packet.Count - i))
                }, 0);
            return true;
        }

        internal static void Write(NetworkWriter writer, PrivateScenarioPart part)
        {
            writer.WriteInt32(part.total);
            writer.WriteInt32(part.offset);
            writer.WriteUInt16(checked((ushort)part.bytes.Count));
            writer.WriteBytes(part.bytes.Array, part.bytes.Offset, part.bytes.Count);
        }

        internal static PrivateScenarioPart Read(NetworkReader reader)
        {
            var part = new PrivateScenarioPart { total = reader.ReadInt32(), offset = reader.ReadInt32() };
            int size = reader.ReadUInt16();
            if (size < 1 || part.total < size || part.total > MaximumBytes ||
                part.offset < 0 || part.offset > part.total - size)
                throw new InvalidDataException("Invalid tournament result fragment.");
            part.bytes = reader.ReadBytesSegment(size);
            return part;
        }

        // One stream per connection. The server sends all parts consecutively.
        internal sealed class Receiver
        {
            private byte[] buffer;
            private int next;

            internal void Accept(PrivateScenarioPart part, Action<UpdateVarsMessage> update, Action<SpawnMessage> spawn)
            {
                if (part.offset != next || (buffer != null && buffer.Length != part.total))
                    throw new InvalidDataException("Out-of-order tournament results.");
                if (buffer == null) buffer = new byte[part.total];
                Buffer.BlockCopy(part.bytes.Array, part.bytes.Offset, buffer, next, part.bytes.Count);
                next += part.bytes.Count;
                if (next != buffer.Length) return;
                var reader = new NetworkReader(new ArraySegment<byte>(buffer));
                buffer = null;
                next = 0;
                // Never recursively dispatch arbitrary packets or a trailing batch.
                if (MessagePacking.Unpack(reader, out int type))
                {
                    if (type == MessagePacking.GetId<UpdateVarsMessage>())
                    {
                        var message = reader.Read<UpdateVarsMessage>();
                        if (reader.Position == reader.Length) { update(message); return; }
                    }
                    else if (type == MessagePacking.GetId<SpawnMessage>())
                    {
                        var message = reader.Read<SpawnMessage>();
                        if (reader.Position == reader.Length) { spawn(message); return; }
                    }
                }
                throw new InvalidDataException("Unexpected tournament result message.");
            }
        }

        internal static void RegisterClient()
        {
            var receiver = new Receiver();
            var update = (Action<UpdateVarsMessage>)Delegate.CreateDelegate(typeof(Action<UpdateVarsMessage>),
                AccessTools.DeclaredMethod(typeof(NetworkClient), "OnUpdateVarsMessage"));
            var spawn = (Action<SpawnMessage>)Delegate.CreateDelegate(typeof(Action<SpawnMessage>),
                AccessTools.DeclaredMethod(typeof(NetworkClient), "OnSpawn"));
            NetworkClient.UnregisterHandler<PrivateScenarioPart>();
            NetworkClient.RegisterHandler<PrivateScenarioPart>(part => receiver.Accept(part, update, spawn), true);
        }
    }
}
