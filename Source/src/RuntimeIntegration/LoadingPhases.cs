using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // Coarse setup phases only. No driving samples or invitation credentials.
    internal static class LoadingPhases
    {
        private static readonly List<object> records = new List<object>();
        private static long nextFlush, dropped;
        private static bool dirty;
        private static Task<bool> writer = Task.FromResult(true);
        internal sealed class Scope : IDisposable
        {
            private readonly Stopwatch clock = Stopwatch.StartNew();
            private readonly string phase, track, detail;
            internal string Content;
            internal bool CacheHit;
            private bool success;
            internal Scope(string phase, string track, string content, string detail)
            { this.phase = phase; this.track = track; Content = content; this.detail = detail; }
            internal void Complete() { success = true; }
            public void Dispose()
            {
                clock.Stop(); // Evidence collection and disk I/O are outside measured compute.
                lock (records)
                {
                    if (records.Count == 1024) { records.RemoveAt(0); dropped++; }
                    records.Add(new { phase, track, contentSha256 = Content, detail, cacheHit = CacheHit,
                        success, milliseconds = clock.Elapsed.TotalMilliseconds, utc = DateTime.UtcNow.ToString("o") });
                    dirty = true;
                }
            }
        }
        internal static Scope Begin(string phase, string track = null, string content = null, string detail = null)
        { return new Scope(phase, track, content, detail); }
        internal static T Run<T>(string phase, string track, string content, string detail, Func<T> action)
        { using (var timer = Begin(phase, track, content, detail)) { var result = action(); timer.Complete(); return result; } }
        internal static void Flush(bool force = false)
        {
            // Verification may involve the host. Only pass plain data to the worker.
            // The regular Update call never joins a writer, including a slow disk.
            while (true)
            {
                Task<bool> pending;
                lock (records)
                {
                    if (!force && (!dirty || !writer.IsCompleted || Stopwatch.GetTimestamp() < nextFlush)) return;
                    if (writer.IsCompleted)
                    {
                        if (!dirty) return;
                        nextFlush = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
                        try
                        {
                            string folder = WindowsTestGuard.VerifiedStandaloneEvidenceDirectory;
                            if (folder == null) return;
                            writer = Task.Run(() => WriteSnapshot(folder));
                        }
                        catch (Exception) { return; }
                    }
                    pending = writer;
                }
                if (!force || !pending.GetAwaiter().GetResult()) return;
                // Shutdown drains rows collected during the previous write.
            }
        }

        private static bool WriteSnapshot(string folder)
        {
            try
            {
                object[] rows;
                long skipped;
                lock (records)
                {
                    rows = records.ToArray();
                    skipped = dropped;
                    dirty = false;
                }
                string path = Path.Combine(folder, "loading-phases.json");
                string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllText(temp, JsonConvert.SerializeObject(new {
                        schemaVersion = 1, capacity = 1024, dropped = skipped, records = rows }));
                    if (File.Exists(path)) File.Replace(temp, path, null);
                    else File.Move(temp, path);
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
                return true;
            }
            catch (Exception)
            {
                lock (records)
                {
                    dirty = true;
                    nextFlush = Stopwatch.GetTimestamp() + 30 * Stopwatch.Frequency;
                }
                return false;
            }
        }
    }
}
