using System;
using System.IO;
using System.Linq;
using Mirror;

namespace CircuitSuperExpand.RuntimeIntegration
{
    internal sealed partial class CircuitSectorTiming
    {
        internal struct TimingMessage : NetworkMessage { internal Packet Data; }
        internal sealed class Packet
        {
            public uint Race;
            public string Track, Revision;
            public SectorTimingFrame Frame;
            public SectorTimingRecord[] Records;
        }
        internal static bool ValidFrame(SectorTimingFrame f) => f != null && f.Lap >= 1 && f.CompletedLap >= 0 && f.CompletedLap <= f.Lap
            && SectorTimingRecord.Finite(f.Start) && SectorTimingRecord.Finite(f.Elapsed) && f.Elapsed >= 0 && f.Elapsed <= 86400
            && SectorTimingRecord.Finite(f.LastSeconds) && f.LastSeconds >= 0 && f.LastSeconds <= 86400
            && f.Splits != null && f.Splits.Length == 2 && f.Splits.All(s => SectorTimingRecord.Finite(s) && s >= 0 && s <= f.Elapsed + .1)
            && (f.Splits[1] == 0 || f.Splits[0] > 0 && f.Splits[1] > f.Splits[0])
            && (f.LastSectors == null || f.LastSectors.Length == 3 && f.LastSectors.All(s => SectorTimingRecord.Finite(s) && s > 0)
                && Math.Abs(f.LastSectors.Sum() - f.LastSeconds) < .002);

        internal static void Write(NetworkWriter w, TimingMessage message)
        {
            var p = message.Data; var f = p.Frame;
            w.WriteUInt32(p.Race); w.WriteString(p.Track); w.WriteString(p.Revision);
            w.WriteString(f.Key); w.WriteString(f.Owner); w.WriteInt32(f.Lap); w.WriteInt32(f.CompletedLap);
            w.WriteDouble(f.Start); w.WriteDouble(f.Elapsed); w.WriteDouble(f.LastSeconds);
            w.WriteDouble(f.Splits[0]); w.WriteDouble(f.Splits[1]); w.WriteBoolean(f.Invalid); w.WriteBoolean(f.LastInvalid);
            WriteSectors(w, f.LastSectors);
            w.WriteByte((byte)p.Records.Length);
            foreach (var r in p.Records)
            {
                w.WriteString(r.Key); w.WriteString(r.Owner); w.WriteString(r.Name);
                w.WriteDouble(r.Seconds); WriteSectors(w, r.Sectors); WriteSectors(w, r.BestSectors);
            }
        }
        internal static TimingMessage Read(NetworkReader r)
        {
            var p = new Packet { Race = r.ReadUInt32(), Track = r.ReadString(), Revision = r.ReadString() };
            p.Frame = new SectorTimingFrame { Key = r.ReadString(), Owner = r.ReadString(), Lap = r.ReadInt32(), CompletedLap = r.ReadInt32(),
                Start = r.ReadDouble(), Elapsed = r.ReadDouble(), LastSeconds = r.ReadDouble(),
                Splits = new[] { r.ReadDouble(), r.ReadDouble() }, Invalid = r.ReadBoolean(), LastInvalid = r.ReadBoolean(), LastSectors = ReadSectors(r) };
            int count = r.ReadByte();
            if (count > SectorRecordBook.MaximumShared) throw new InvalidDataException("Too many circuit timing references.");
            p.Records = new SectorTimingRecord[count];
            for (int i = 0; i < count; i++)
                p.Records[i] = new SectorTimingRecord { Key = r.ReadString(), Owner = r.ReadString(), Name = r.ReadString(),
                    Seconds = r.ReadDouble(), Sectors = ReadSectors(r), BestSectors = ReadSectors(r), Source = "native-server" };
            return new TimingMessage { Data = p };
        }
        private static void WriteSectors(NetworkWriter w, double[] sectors)
        {
            w.WriteBoolean(sectors != null);
            if (sectors != null) for (int i = 0; i < 3; i++) w.WriteDouble(sectors[i]);
        }
        private static double[] ReadSectors(NetworkReader r) => r.ReadBoolean() ? new[] { r.ReadDouble(), r.ReadDouble(), r.ReadDouble() } : null;
    }
}
