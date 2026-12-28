using System;
using System.IO;
using System.Text;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal static class HandoffClock
    {
        internal const float LoadSeconds = 15f;
        internal const float CountdownSeconds = 15f;
        internal static bool CanStart(float joined, float now, bool visible) => visible && now-joined >= LoadSeconds;
        internal static bool Done(float start, float now) => start >= 0 && now-start >= CountdownSeconds;
        internal static int Remaining(float start, float now) =>
            start < 0 ? 15 : Math.Max(0, (int)Math.Ceiling(CountdownSeconds-(now-start)));
    }

    // Each spectator update is self-contained. Grid positions are implicit in
    // the standing order. Only a car's race-local ID is needed to follow a pass.
    internal sealed class RaceWatchFrame
    {
        internal enum Phase : byte { Loading, VehicleSelect, Grid, Countdown, Racing, Finishing, Results, Podium, Lobby }
        [Flags]
        internal enum Status : byte { Ai = 1, Pit = 2, Finished = 4, OnMap = 8 }
        internal struct Point
        {
            // Normalized coordinates. The client never needs a scene or a track file.
            internal ushort X, Y;
            internal Point(ushort x, ushort y) { X=x; Y=y; }
        }

        internal struct Driver
        {
            internal uint Car;
            internal string Name;
            internal Point Position;
            internal Status Flags;
            internal ushort Lap;
            internal int LapMs;
        }

        internal const int MaxCars=24, MaxPoints=320, MaxBytes=8000;
        internal Phase Stage;
        internal int RaceId, Elapsed, Duration;
        internal ushort TotalLaps;
        internal string Track;
        internal bool ByBestLap;
        internal Point[] Route = Array.Empty<Point>();
        internal Driver[] Order = Array.Empty<Driver>();
        // Anchor to a network car, never a standings row. On loss prefer
        // another human before falling back to an AI.
        internal int FollowIndex(uint car, int step)
        {
            int first = -1, anchor = -1;
            for (int i = 0; i < Order.Length; i++)
            {
                var d = Order[i];
                if (d.Car == 0 || (d.Flags & Status.OnMap) == 0) continue;
                if (first < 0 || ((Order[first].Flags & Status.Ai) != 0 && (d.Flags & Status.Ai) == 0)) first = i;
                if (d.Car == car) anchor = i;
            }
            if (anchor < 0 || step == 0) return anchor < 0 ? first : anchor;
            do
            {
                anchor = (anchor + Math.Sign(step) + Order.Length) % Order.Length;
            } while (Order[anchor].Car == 0 || (Order[anchor].Flags & Status.OnMap) == 0);
            return anchor;
        }

        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

        private static void Label(BinaryWriter writer, string value, int limit)
        {
            if (string.IsNullOrWhiteSpace(value)) value = "—";
            int count = Math.Min(value.Length,limit);
            if (char.IsHighSurrogate(value[count-1])) count--;
            value = value.Substring(0,count);
            foreach (char c in value)
                if (char.IsControl(c)) { value = "—"; break; }
            var data = Encoding.UTF8.GetBytes(string.IsNullOrWhiteSpace(value) ? "—" : value);
            writer.Write((byte)data.Length);
            writer.Write(data);
        }

        private static string Label(BinaryReader reader, int limit)
        {
            int count = reader.ReadByte();
            if (count == 0 || count > limit * 3) throw new InvalidDataException();
            var bytes = reader.ReadBytes(count);
            if (bytes.Length != count) throw new EndOfStreamException();
            var name = Utf8.GetString(bytes);
            if (name.Length > limit || string.IsNullOrWhiteSpace(name)) throw new InvalidDataException();
            foreach (char c in name) if (char.IsControl(c)) throw new InvalidDataException();
            return name;
        }

        internal byte[] Encode()
        {
            if (Order.Length > MaxCars || Route.Length > MaxPoints || Route.Length == 1)
                throw new InvalidDataException();
            if (Route.Length == 0) return new[] { (byte)Stage };
            using (var stream = new MemoryStream(2048))
            using (var w = new BinaryWriter(stream))
            {
                w.Write((byte)Stage);
                w.Write(RaceId);
                w.Write(Elapsed);
                w.Write(Duration);
                w.Write(TotalLaps);
                w.Write(ByBestLap);
                Label(w, Track, 64);
                w.Write((ushort)Route.Length);
                foreach (var point in Route) { w.Write(point.X); w.Write(point.Y); }
                w.Write((byte)Order.Length);
                foreach (var driver in Order)
                {
                    w.Write(driver.Car);
                    w.Write(driver.Position.X);
                    w.Write(driver.Position.Y);
                    w.Write((byte)driver.Flags);
                    w.Write(driver.Lap);
                    w.Write(driver.LapMs);
                    Label(w,driver.Name,32);
                }
                return stream.ToArray();
            }
        }

        internal static RaceWatchFrame Decode(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 1 || bytes.Length > MaxBytes || bytes[0] > (byte)Phase.Lobby)
                return null;
            var result = new RaceWatchFrame { Stage = (Phase)bytes[0] };
            bool waiting = result.Stage == Phase.Loading || result.Stage == Phase.VehicleSelect ||
                result.Stage == Phase.Podium || result.Stage == Phase.Lobby;
            if (bytes.Length == 1 || waiting) return bytes.Length == 1 && waiting ? result : null;
            try
            {
                using (var reader = new BinaryReader(new MemoryStream(bytes,false)))
                {
                    reader.ReadByte();
                    result.RaceId = reader.ReadInt32();
                    result.Elapsed = reader.ReadInt32();
                    result.Duration = reader.ReadInt32();
                    if (result.Elapsed < 0 || result.Duration < 0) return null;
                    result.TotalLaps = reader.ReadUInt16();
                    int mode = reader.ReadByte();
                    if (mode>1) return null;
                    result.ByBestLap = mode==1;
                    result.Track = Label(reader,64);
                    int points = reader.ReadUInt16();
                    if (points < 2 || points > MaxPoints) return null;
                    result.Route = new Point[points];
                    for (int i=0; i<points; i++) result.Route[i] = new Point(reader.ReadUInt16(), reader.ReadUInt16());
                    int count = reader.ReadByte();
                    if (count > MaxCars) return null;
                    result.Order = new Driver[count];
                    for (int i=0; i<count; i++)
                    {
                        var d = new Driver {
                            Car=reader.ReadUInt32(), Position=new Point(reader.ReadUInt16(),reader.ReadUInt16()),
                            Flags=(Status)reader.ReadByte(), Lap=reader.ReadUInt16(),
                            LapMs=reader.ReadInt32(), Name=Label(reader,32)
                        };
                        if ((byte)d.Flags > 15 || d.LapMs < 0) return null;
                        result.Order[i] = d;
                    }
                    return reader.BaseStream.Position == bytes.Length ? result : null;
                }
            }
            catch (Exception e) when (e is IOException || e is InvalidDataException || e is DecoderFallbackException)
            { return null; }
        }
    }
}
