using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using Newtonsoft.Json;

namespace CircuitSuperExpand.Diagnostics
{
    // One disk worker serves every car. Streams enter and leave only at setup and teardown.
    internal static class RaceTracePump
    {
        internal interface IStream { void Drain(); void Finish(); bool Complete(int milliseconds); }
        private static readonly object gate = new object();
        private static readonly AutoResetEvent wake = new AutoResetEvent(false);
        private static IStream[] streams = new IStream[0];
        private static Thread worker;

        internal static void Add(IStream stream)
        {
            lock (gate)
            {
                var next = new List<IStream>(streams) { stream };
                streams = next.ToArray();
                if (worker == null)
                {
                    worker = new Thread(Run) { IsBackground = true, Name = "CSE race telemetry" };
                    worker.Start();
                }
            }
            Wake();
        }
        internal static void Remove(IStream stream)
        {
            lock (gate)
            {
                var next = new List<IStream>(streams);
                next.Remove(stream);
                streams = next.ToArray();
            }
        }
        internal static void Wake() { wake.Set(); }
        internal static bool CompleteAll(int milliseconds)
        {
            IStream[] current;
            lock (gate) current = streams;
            foreach (var stream in current) stream.Finish();
            var timer = Stopwatch.StartNew();
            bool complete = true;
            foreach (var stream in current)
                complete &= stream.Complete(Math.Max(0, milliseconds - (int)timer.ElapsedMilliseconds));
            return complete;
        }
        private static void Run()
        {
            while (true)
            {
                IStream[] current;
                lock (gate) current = streams;
                foreach (var stream in current) stream.Drain();
                wake.WaitOne(current.Length == 0 ? Timeout.Infinite : 100);
            }
        }
    }

    // Producers submit detached values only. Disk speed cannot block a physics tick.
    internal sealed class RaceTraceWriter<T> : IDisposable, RaceTracePump.IStream where T : struct
    {
        private struct Entry { internal T Tick; internal object Event; }
        private readonly object gate = new object();
        private readonly Entry[] ring, batch;
        private readonly string path;
        private StreamWriter output;
        private JsonTextWriter json;
        private JsonSerializer serializer;
        private int head, count;
        private long submitted, written, dropped, reportedDrops;
        private long flushRequest, flushTarget, flushedRequest, lastFlush;
        private bool finishing, closed;
        private Exception error;

        internal RaceTraceWriter(string path, int capacity = 512)
        {
            if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity));
            this.path = path ?? throw new ArgumentNullException(nameof(path));
            ring = new Entry[capacity];
            batch = new Entry[Math.Min(64, capacity)];
            RaceTracePump.Add(this);
        }
        internal long Dropped { get { lock (gate) return dropped; } }
        internal bool TryWrite(T row) { return Put(new Entry { Tick = row }); }
        internal bool TryWriteEvent(object detachedRow)
        {
            if (detachedRow == null) throw new ArgumentNullException(nameof(detachedRow));
            return Put(new Entry { Event = detachedRow });
        }
        private bool Put(Entry item)
        {
            lock (gate)
            {
                if (finishing || closed) return false;
                if (count == ring.Length) { dropped++; return false; }
                ring[(head + count) % ring.Length] = item;
                count++;
                submitted++;
                if (count == batch.Length) RaceTracePump.Wake();
                return true;
            }
        }
        public void Drain()
        {
            try
            {
                if (output == null)
                {
                    string directory = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                    output = new StreamWriter(path, false, new UTF8Encoding(false), 32768);
                    json = new JsonTextWriter(output) { CloseOutput = false };
                    serializer = JsonSerializer.CreateDefault();
                }
                int size;
                long lost, request, target;
                lock (gate)
                {
                    size = Math.Min(batch.Length, count);
                    for (int i = 0; i < size; i++)
                    {
                        batch[i] = ring[head];
                        ring[head] = default(Entry);
                        head = (head + 1) % ring.Length;
                    }
                    count -= size;
                    lost = dropped; request = flushRequest; target = flushTarget;
                }
                for (int i = 0; i < size; i++)
                {
                    var row = batch[i];
                    if (row.Event != null) serializer.Serialize(json, row.Event);
                    else serializer.Serialize(json, row.Tick);
                    output.WriteLine();
                    batch[i] = default(Entry);
                }
                if (reportedDrops != lost)
                {
                    serializer.Serialize(json, new { kind = "trace-dropped", count = lost });
                    output.WriteLine();
                    reportedDrops = lost;
                }
                written += size;
                bool finish, more;
                lock (gate) { finish = finishing && count == 0; more = count != 0; }
                long now = Stopwatch.GetTimestamp();
                bool force = request != flushedRequest && written >= target;
                if (force || finish || now - lastFlush >= Stopwatch.Frequency)
                {
                    output.Flush();
                    lastFlush = now;
                }
                if (force)
                    lock (gate) { flushedRequest = request; Monitor.PulseAll(gate); }
                if (finish) Close(null);
                else if (more) RaceTracePump.Wake();
            }
            catch (Exception failure) { Close(failure); }
        }
        private void Close(Exception failure)
        {
            try { output?.Dispose(); }
            catch (Exception closing) { if (failure == null) failure = closing; }
            RaceTracePump.Remove(this);
            lock (gate)
            {
                error = failure; closed = true;
                Monitor.PulseAll(gate);
            }
        }
        internal void Flush()
        {
            lock (gate)
            {
                flushTarget = submitted;
                long request = ++flushRequest;
                RaceTracePump.Wake();
                var timer = Stopwatch.StartNew();
                while (!closed && flushedRequest < request)
                {
                    int remaining = 2000 - (int)timer.ElapsedMilliseconds;
                    if (remaining <= 0) throw new IOException("Race telemetry did not flush within two seconds.");
                    Monitor.Wait(gate, remaining);
                }
                if (error != null) throw new IOException("Race telemetry write failed.", error);
            }
        }
        internal void Finish()
        {
            lock (gate) finishing = true;
            RaceTracePump.Wake();
        }
        void RaceTracePump.IStream.Finish() { Finish(); }
        bool RaceTracePump.IStream.Complete(int milliseconds) { return Complete(milliseconds); }
        internal bool Complete(int milliseconds)
        {
            if (milliseconds < 0) throw new ArgumentOutOfRangeException(nameof(milliseconds));
            var timer = Stopwatch.StartNew();
            Finish();
            lock (gate)
            {
                while (!closed)
                {
                    int remaining = milliseconds - (int)timer.ElapsedMilliseconds;
                    if (remaining <= 0) return false;
                    Monitor.Wait(gate, remaining);
                }
                if (error != null) throw new IOException("Race telemetry write failed.", error);
                return true;
            }
        }
        public void Dispose()
        {
            if (!Complete(2000)) throw new IOException("Race telemetry did not close within two seconds.");
        }
    }
}
