using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CircuitSuperExpand.RuntimeIntegration
{
    internal sealed class SectorTimingStore
    {
        // Accept valid histories that outgrew the original reader. The same
        // ceilings apply on both sides of the atomic replace.
        internal const int MaximumRecords = 100000;
        internal const int MaximumBytes = 256 * 1024 * 1024;
        internal sealed class Archive
        {
            public int SchemaVersion = 1;
            public SectorTimingRecord[] Records = new SectorTimingRecord[0];
        }
        private readonly string path;
        private readonly object gate = new object();
        private SectorRecordBook requested;
        private Task pending = Task.CompletedTask;
        private Exception lastError;
        private DateTime retryAfter;
        private bool running;
        internal Task<SectorTimingRecord[]> Loading { get; private set; }
        internal readonly SectorRecordBook Book = new SectorRecordBook(restoring: true);
        internal bool Loaded;
        private int loadedCount;
        private bool saveAfterLoad;

        internal SectorTimingStore(string path)
        {
            this.path = path;
            Loading = Task.Run(() => Read(path));
        }
        internal static SectorTimingRecord[] Read(string path)
        {
            FileStream stream;
            try { stream = File.OpenRead(path); }
            catch (FileNotFoundException) { return Array.Empty<SectorTimingRecord>(); }
            catch (DirectoryNotFoundException) { return Array.Empty<SectorTimingRecord>(); }
            using (stream)
            using (var input = new StreamReader(stream, new UTF8Encoding(false, true)))
            using (var reader = new JsonTextReader(input) { MaxDepth = 8, DateParseHandling = DateParseHandling.None })
            {
                if (stream.Length > MaximumBytes) throw new InvalidDataException("Sector archive is too large.");
                // Read one row at a time. Serializer defaults cannot distinguish an
                // empty history from an absent or renamed Records property.
                var rows = new List<SectorTimingRecord>();
                var ids = new HashSet<string>(StringComparer.Ordinal);
                var settings = new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error };
                bool version = false, records = false;
                long reserved = 64;
                if (!reader.Read() || reader.TokenType != JsonToken.StartObject) throw InvalidArchive();
                while (reader.Read() && reader.TokenType == JsonToken.PropertyName)
                {
                    string name = (string)reader.Value;
                    if (!reader.Read()) throw InvalidArchive();
                    if (name == "SchemaVersion" && !version && reader.TokenType == JsonToken.Integer && reader.Value.Equals(1L))
                        version = true;
                    else if (name == "Records" && !records && reader.TokenType == JsonToken.StartArray)
                    {
                        records = true;
                        while (reader.Read() && reader.TokenType == JsonToken.StartObject)
                        {
                            if (rows.Count >= MaximumRecords) throw InvalidArchive();
                            var row = JObject.Load(reader, settings);
                            if (row.Properties().Any(p => p.Name != "Key" && p.Name != "Owner" && p.Name != "Name" &&
                                p.Name != "Source" && p.Name != "Seconds" && p.Name != "Sectors" && p.Name != "BestSectors"))
                                throw InvalidArchive();
                            var record = row.ToObject<SectorTimingRecord>();
                            if (record == null || !record.Valid || !ids.Add(record.Key + ":" + record.Owner)) throw InvalidArchive();
                            reserved += SectorRecordBook.Reservation(record);
                            if (reserved > MaximumBytes) throw InvalidArchive();
                            rows.Add(record);
                        }
                        if (reader.TokenType != JsonToken.EndArray) throw InvalidArchive();
                    }
                    else throw InvalidArchive();
                }
                if (!version || !records || reader.TokenType != JsonToken.EndObject || reader.Read()) throw InvalidArchive();
                return rows.ToArray();
            }
        }
        private static InvalidDataException InvalidArchive() =>
            new InvalidDataException("Unrecognized sector history. Original file preserved. Check the profile before retrying.");
        internal bool LoadNext(int limit)
        {
            if (Loaded) return true;
            if (!Loading.IsCompleted) return false;
            var records = Loading.GetAwaiter().GetResult();
            int end = Math.Min(records.Length, loadedCount + limit);
            while (loadedCount < end)
            {
                var record = records[loadedCount];
                if (!Book.Retain(record, fromArchive: true))
                    throw new InvalidDataException("Sector history full. Prior records preserved.");
                loadedCount++;
            }
            if (loadedCount != records.Length) return false;
            Book.FinishRestore();
            Loading = Task.FromResult(Array.Empty<SectorTimingRecord>());
            Loaded = true;
            if (saveAfterLoad) { saveAfterLoad = false; Save(Book); }
            return true;
        }
        internal bool RetryLoad()
        {
            var error = Loading.Exception?.GetBaseException();
            if (!(error is IOException || error is UnauthorizedAccessException) || error is InvalidDataException) return false;
            Loading = Task.Run(async () => { await Task.Delay(5000).ConfigureAwait(false); return Read(path); });
            return true;
        }
        internal void Save(SectorRecordBook book)
        {
            if (book == null) throw new ArgumentNullException(nameof(book));
            // The owner may unload while its prior records are still being
            // merged. Never replace those records with a half-loaded book.
            if (!Loaded && ReferenceEquals(Book, book)) { saveAfterLoad = true; return; }
            if (!Loaded) Loading.GetAwaiter().GetResult();
            lock (gate)
            {
                requested = book;
                TryStart(false);
            }
        }
        private void TryStart(bool force)
        {
            if (running || requested == null || (!force && DateTime.UtcNow < retryAfter)) return;
            running = true;
            pending = Task.Run(Drain);
        }
        private void Drain()
        {
            // At most one active snapshot and one request for the latest state.
            // A new lap while an earlier write is pending never queues a full copy.
            while (true)
            {
                SectorRecordBook book;
                lock (gate)
                {
                    book = requested;
                    if (book == null) { running = false; return; }
                    requested = null;
                }
                try
                {
                    Write(book.CaptureForStorage());
                    lock (gate) { lastError = null; retryAfter = default(DateTime); }
                }
                catch (Exception error)
                {
                    lock (gate)
                    {
                        if (requested == null) requested = book;
                        lastError = error;
                        retryAfter = DateTime.UtcNow.AddSeconds(error is InvalidDataException ? 60 : 5);
                        running = false;
                    }
                    return;
                }
            }
        }
        private void Write(SectorTimingRecord[] records)
        {
            if (records.Length > MaximumRecords) throw new InvalidDataException("Sector record count exceeds the archive limit.");
            string temporary = path + ".tmp";
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            try
            {
                using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                {
                    JsonSerializer.CreateDefault().Serialize(writer, new Archive { Records = records });
                    writer.Flush();
                    if (stream.Length > MaximumBytes) throw new InvalidDataException("Sector archive is too large.");
                }
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        internal Exception Check()
        {
            lock (gate)
            {
                var error = lastError;
                lastError = null;
                TryStart(false);
                return error;
            }
        }
        internal void Flush()
        {
            if (saveAfterLoad)
            {
                Loading.GetAwaiter().GetResult();
                LoadNext(MaximumRecords);
            }
            Task work;
            lock (gate) { TryStart(true); work = pending; }
            work.GetAwaiter().GetResult();
            lock (gate)
                if (lastError != null) throw new IOException("Could not save sector history.", lastError);
        }
    }
}
