using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // Progress is the native distance-normalised, checkpoint-clamped progress path.
    // Sector 3 always ends at the native, intra-tick-adjusted finish time.
    internal sealed class SectorLapClock
    {
        internal readonly double[] Splits = new double[2];
        private double previousProgress, previousSeconds;
        internal bool Invalid { get; private set; }

        internal void Invalidate() { Invalid = true; }

        internal double FromFinish(double path, double finish)
        {
            double relative = path - finish;
            if (relative < 0) relative += 1;
            // A checkpoint callback and the nearest spline sample can straddle the line.
            if (relative > .85 && previousProgress < .15) return 0;
            if (relative < .15 && previousProgress > .85) return 1;
            return relative;
        }

        internal void Observe(double progress, double seconds)
        {
            if (!SectorTimingRecord.Finite(progress) || !SectorTimingRecord.Finite(seconds)
                || progress < 0 || progress > 1 || seconds < previousSeconds) { Invalid = true; return; }
            double distance = progress - previousProgress;
            // A teleport or a skipped recording interval cannot manufacture a split.
            if (distance > .15 || seconds - previousSeconds > .5) Invalid = true;
            for (int i = 0; i < 2; i++)
            {
                double boundary = (i + 1) / 3.0;
                if (Splits[i] == 0 && previousProgress < boundary && progress >= boundary && distance > 0)
                    Splits[i] = previousSeconds + (seconds - previousSeconds) * (boundary - previousProgress) / distance;
            }
            previousProgress = progress;
            previousSeconds = seconds;
        }

        internal double[] Complete(double seconds)
        {
            // The native finish may precede this tick's progress sample by up to
            // one physics tick. Keep the same forward gap limits as Observe.
            return !Invalid && SectorTimingRecord.Finite(seconds) && previousProgress >= .85
                && seconds - previousSeconds <= .5 && previousSeconds - seconds <= .0201
                && Splits[0] > 0 && Splits[1] > Splits[0] && seconds > Splits[1]
                ? new[] { Splits[0], Splits[1] - Splits[0], seconds - Splits[1] } : null;
        }
    }

    internal sealed class SectorTimingRecord
    {
        public string Key, Owner, Name, Source;
        public double Seconds;
        public double[] Sectors, BestSectors;
        internal int Revision; // process-local change counter, excluded from files and wire

        internal static bool Finite(double value) { return !double.IsNaN(value) && !double.IsInfinity(value); }
        internal bool Valid => !string.IsNullOrEmpty(Key) && Key.Length == 64 && !string.IsNullOrEmpty(Owner)
            && Owner.Length <= 128 && Name != null && Name.Length <= 128 && Finite(Seconds) && Seconds >= 5 && Seconds <= 86400
            && (Sectors == null || (Sectors.Length == 3 && Sectors.All(s => Finite(s) && s > 0)
                && Math.Abs(Sectors.Sum() - Seconds) < .002))
            && (BestSectors == null || BestSectors.Length == 3 && BestSectors.All(s => Finite(s) && s > 0 && s <= 86400));
        internal SectorTimingRecord Copy() => new SectorTimingRecord { Key = Key, Owner = Owner, Name = Name,
            Source = Source, Seconds = Seconds, Revision = Revision, Sectors = Sectors == null ? null : (double[])Sectors.Clone(),
            BestSectors = BestSectors == null ? null : (double[])BestSectors.Clone() };
    }

    internal sealed class SectorRecordBook
    {
        internal const int MaximumShared = 6;
        internal bool AtCapacity { get; private set; }
        private long reservedBytes = 64;
        private SectorRecordBook duringRestore;

        internal SectorRecordBook(bool restoring = false)
        {
            if (restoring) duringRestore = new SectorRecordBook();
        }

        internal void FinishRestore()
        {
            var early = duringRestore;
            duringRestore = null;
            if (early == null) return;
            foreach (var record in early.CaptureForStorage()) Retain(record);
            AtCapacity |= early.AtCapacity;
        }
        // Reserve the largest escaped key, owner, name, labels, seven doubles
        // and a normal source tag up front. A later PB never needs another slot.
        internal static long Reservation(SectorTimingRecord record)
        {
            long source = 0;
            if (record.Source != null)
                foreach (char c in record.Source)
                    source += c >= ' ' && c <= '~' && c != '"' && c != '\\' ? 1 : 6;
            return 6 * (64 + 128 + 128) + 448 + Math.Max(128, source);
        }
        internal int Version { get; private set; }
        private readonly Dictionary<string, SectorTimingRecord> records = new Dictionary<string, SectorTimingRecord>();
        private readonly Dictionary<string, Dictionary<string, SectorTimingRecord>> byKey =
            new Dictionary<string, Dictionary<string, SectorTimingRecord>>();
        internal bool Retain(SectorTimingRecord record, bool fromArchive = false)
        {
            // Prioritize every saved key. While loading, a new guest must not
            // consume the final slot before we reach the last archived PB.
            if (!fromArchive && duringRestore != null) return duringRestore.Retain(record);
            if (record == null || !record.Valid) return false;
            string id = record.Key + ":" + record.Owner;
            records.TryGetValue(id, out var previous);
            bool faster = previous == null || record.Seconds < previous.Seconds
                || record.Seconds == previous.Seconds && previous.Sectors == null && record.Sectors != null;
            var best = MinSectors(previous?.BestSectors ?? previous?.Sectors, MinSectors(record.BestSectors, record.Sectors));
            if (!faster && SameSectors(best, previous.BestSectors ?? previous.Sectors)) return false;
            var copy = (faster ? record : previous).Copy();
            copy.BestSectors = best;
            long size = reservedBytes + Reservation(copy) - (previous == null ? 0 : Reservation(previous));
            if ((previous == null && records.Count >= SectorTimingStore.MaximumRecords) ||
                size > SectorTimingStore.MaximumBytes)
            {
                AtCapacity = true;
                return false;
            }
            reservedBytes = size;
            // Never mutate a published record. The file worker takes a shallow
            // snapshot of these private values, then serializes outside the lock.
            copy.Revision = ++Version;
            lock (records) records[id] = copy;
            if (!byKey.TryGetValue(record.Key, out var group)) byKey[record.Key] = group = new Dictionary<string, SectorTimingRecord>();
            group[record.Owner] = copy;
            return true;
        }
        private static double[] MinSectors(double[] a, double[] b)
        {
            if (a == null) return b == null ? null : (double[])b.Clone();
            if (b == null) return (double[])a.Clone();
            return new[] { Math.Min(a[0], b[0]), Math.Min(a[1], b[1]), Math.Min(a[2], b[2]) };
        }
        private static bool SameSectors(double[] a, double[] b) => a == null ? b == null
            : b != null && a[0] == b[0] && a[1] == b[1] && a[2] == b[2];
        internal SectorTimingRecord Personal(string key, string owner) =>
            records.TryGetValue(key + ":" + owner, out var record) ? record.Copy() : null;
        internal SectorTimingRecord Others(string key, string owner)
        {
            SectorTimingRecord best = null;
            if (byKey.TryGetValue(key, out var group))
                foreach (var record in group.Values)
                    if (record.Owner != owner && (best == null || record.Seconds < best.Seconds)) best = record;
            return best?.Copy();
        }
        internal SectorTimingRecord[] Export() => records.Values.Select(r => r.Copy()).ToArray();
        internal SectorTimingRecord[] CaptureForStorage()
        {
            lock (records)
            {
                var snapshot = new SectorTimingRecord[records.Count];
                records.Values.CopyTo(snapshot, 0);
                return snapshot;
            }
        }
        internal double? BestSector(string key, int sector)
        {
            double? best = null;
            if (byKey.TryGetValue(key, out var group))
                foreach (var record in group.Values)
                {
                    var sectors = record.BestSectors ?? record.Sectors;
                    if (sectors != null && (!best.HasValue || sectors[sector] < best.Value)) best = sectors[sector];
                }
            return best;
        }
        internal double? BestLap(string key)
        {
            double? best = null;
            if (byKey.TryGetValue(key, out var group))
                foreach (var record in group.Values)
                    if (!best.HasValue || record.Seconds < best.Value) best = record.Seconds;
            return best;
        }
        internal SectorTimingRecord[] Shared(string key, string owner)
        {
            SectorTimingRecord first = null, second = null;
            if (byKey.TryGetValue(key, out var group))
                foreach (var record in group.Values)
                    if (first == null || record.Seconds < first.Seconds) { second = first; first = record; }
                    else if (second == null || record.Seconds < second.Seconds) second = record;
            var selected = new List<SectorTimingRecord>(MaximumShared);
            AddShared(selected, first); AddShared(selected, second); AddShared(selected, Personal(key, owner));
            if (group != null)
                for (int i = 0; i < 3; i++)
                {
                    SectorTimingRecord winner = null; double best = double.MaxValue;
                    foreach (var record in group.Values)
                    {
                        var sectors = record.BestSectors ?? record.Sectors;
                        if (sectors != null && sectors[i] < best) { winner = record; best = sectors[i]; }
                    }
                    AddShared(selected, winner);
                }
            return selected.ToArray();
        }
        private static void AddShared(List<SectorTimingRecord> selected, SectorTimingRecord record)
        {
            if (record == null) return;
            foreach (var existing in selected) if (existing.Owner == record.Owner) return;
            selected.Add(record.Copy());
        }
    }

    // Reliable split/lap events stay immediate. The background refresh visits
    // one driver at a time, deduplicating shared records across drivers.
    internal sealed class SectorTimingSync
    {
        private readonly Dictionary<string, int> observed = new Dictionary<string, int>();
        private readonly Dictionary<string, int> sent = new Dictionary<string, int>();
        private int cursor;
        private float next;
        internal void Reset()
        {
            cursor = 0;
            next = 0;
            InvalidateRecords();
        }
        internal void InvalidateRecords()
        {
            observed.Clear();
            sent.Clear();
        }
        internal int Due(float now, int count)
        {
            if (count <= 0 || now < next) return -1;
            float interval = 2f / count;
            next = Math.Max(next + interval, now + interval * .5f);
            if (cursor >= count) cursor = 0;
            return cursor++;
        }
        internal SectorTimingRecord[] Changed(SectorRecordBook book, string key, string owner)
        {
            if (observed.TryGetValue(owner, out int previous) && previous == book.Version)
                return Array.Empty<SectorTimingRecord>();
            observed[owner] = book.Version;
            var records = book.Shared(key, owner);
            int count = 0;
            foreach (var record in records)
            {
                string id = key + ":" + record.Owner;
                if (sent.TryGetValue(id, out int version) && version == record.Revision) continue;
                sent[id] = record.Revision;
                records[count++] = record;
            }
            if (count == 0) return Array.Empty<SectorTimingRecord>();
            if (count < records.Length) Array.Resize(ref records, count);
            return records;
        }
    }

    internal sealed class SectorTimingFrame
    {
        public string Key, Owner;
        public int Lap, CompletedLap;
        public double Start, Elapsed, LastSeconds;
        public double[] Splits = new double[2], LastSectors;
        public bool Invalid, LastInvalid;
    }

    internal sealed class SectorTimingComparison
    {
        internal SectorTimingFrame Frame;
        internal SectorTimingRecord Personal, Others;
        internal SectorTimingRecord LastPersonal, LastOthers;
        internal SectorTimingRecord LatestPersonal, LatestOthers;
        internal readonly SectorTimingHighlight[] CurrentHighlights = new SectorTimingHighlight[3], LastHighlights = new SectorTimingHighlight[3];
        internal SectorTimingHighlight LapHighlight;
        private int latestVersion = -1;
        internal readonly double?[] SectorYou = new double?[3], SectorOthers = new double?[3];
        internal double? LapYou, LapOthers;
        private int completedLap;

        internal void Observe(SectorTimingFrame frame, SectorRecordBook book, double sessionBest = -1)
        {
            var previous = Frame;
            if (Frame == null || Frame.Lap != frame.Lap)
            {
                // Finish against the OLD records, before the new personal best is retained.
                if (Frame != null) Finish(frame, book, sessionBest);
                else completedLap = frame.CompletedLap;
                Personal = book.Personal(frame.Key, frame.Owner);
                Others = book.Others(frame.Key, frame.Owner);
                Array.Clear(SectorYou, 0, 3); Array.Clear(SectorOthers, 0, 3);
                Array.Clear(CurrentHighlights, 0, 3);
            }
            else Finish(frame, book, sessionBest);
            Frame = frame;
            for (int i = 0; i < 2; i++)
                if (frame.Splits[i] > 0 && !frame.Invalid)
                {
                    double value = frame.Splits[i] - (i == 0 ? 0 : frame.Splits[i - 1]);
                    SectorYou[i] = Delta(value, Personal, i);
                    SectorOthers[i] = Delta(value, Others, i);
                    if (previous == null || previous.Lap != frame.Lap || previous.Splits[i] == 0)
                        CurrentHighlights[i] = SectorTimingHighlightRules.Classify(value,
                            !frame.LastInvalid && frame.LastSectors != null ? frame.LastSectors[i] : (double?)null,
                            Personal?.Sectors == null ? (double?)null : Personal.Sectors[i], book.BestSector(frame.Key, i));
                }
            RefreshLatest(book);
        }

        internal void RefreshReferences(SectorRecordBook book, bool replace = false)
        {
            if (Frame == null) return;
            if (replace || Personal == null) Personal = book.Personal(Frame.Key, Frame.Owner);
            if (replace || Others == null) Others = book.Others(Frame.Key, Frame.Owner);
            RefreshLatest(book);
        }
        internal void RefreshLatest(SectorRecordBook book)
        {
            if (Frame == null || latestVersion == book.Version) return;
            latestVersion = book.Version;
            LatestPersonal = book.Personal(Frame.Key, Frame.Owner);
            LatestOthers = book.Others(Frame.Key, Frame.Owner);
        }

        private void Finish(SectorTimingFrame frame, SectorRecordBook book, double sessionBest)
        {
            if (frame.CompletedLap <= completedLap) return;
            completedLap = frame.CompletedLap;
            LastPersonal = Personal; LastOthers = Others;
            LapYou = frame.LastInvalid ? null : Delta(frame.LastSeconds, Personal, -1);
            LapOthers = frame.LastInvalid ? null : Delta(frame.LastSeconds, Others, -1);
            LapHighlight = frame.LastInvalid ? SectorTimingHighlight.Neutral : SectorTimingHighlightRules.CompletedLap(
                frame.LastSeconds, Personal?.Seconds, sessionBest);
            for (int i = 0; i < 3; i++)
                LastHighlights[i] = frame.LastInvalid || frame.LastSectors == null ? SectorTimingHighlight.Neutral
                    : i < 2 && Frame.Lap == frame.CompletedLap && Frame.Splits[i] > 0 ? CurrentHighlights[i]
                    : SectorTimingHighlightRules.Classify(frame.LastSectors[i],
                        !Frame.LastInvalid && Frame.LastSectors != null ? Frame.LastSectors[i] : (double?)null,
                        Personal?.Sectors == null ? (double?)null : Personal.Sectors[i], book.BestSector(frame.Key, i));
        }

        internal static double? Delta(double seconds, SectorTimingRecord best, int sector) => best == null
            || sector >= 0 && best.Sectors == null ? (double?)null : seconds - (sector < 0 ? best.Seconds : best.Sectors[sector]);
        internal static string Time(double seconds) => !SectorTimingRecord.Finite(seconds) || seconds < 0 ? "--:--.---"
            : ((int)(Math.Round(seconds, 3) / 60)).ToString("00", CultureInfo.InvariantCulture) + ":"
                + (Math.Round(seconds, 3) % 60).ToString("00.000", CultureInfo.InvariantCulture);
        internal static string DeltaText(double? seconds) => !seconds.HasValue ? "+--.---"
            : (Math.Abs(seconds.Value) < .0005 ? "+ 0.000" : seconds.Value.ToString("+ 0.000;- 0.000", CultureInfo.InvariantCulture));
    }
}
