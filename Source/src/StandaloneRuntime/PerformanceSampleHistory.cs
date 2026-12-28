using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Newtonsoft.Json;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal sealed class PerformanceSampleHistory
    {
        internal const int Capacity = 360;
        internal const int IntervalSeconds = 60;
        private const string Scope = "Main-thread frame intervals with a focused active-racing subset. Percentile bounds use 0.25 ms buckets with a 64 ms overflow bucket. Native physics timing includes replay capture. Replay save measures synchronous work. Bank totals may include duplicate descriptions. Playback-state details are bounded. JSON serialization and disk writes run off the main thread.";
        private readonly Queue<Sample> samples = new Queue<Sample>(Capacity);
        private int dropped;

        internal int Count => samples.Count;

        internal PerformanceReport Add(object value)
        {
            if (samples.Count == Capacity)
            {
                samples.Dequeue();
                dropped++;
            }
            samples.Enqueue(new Sample(value));
            return new PerformanceReport(this);
        }

        private sealed class Sample
        {
            private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
            private object value;
            private byte[] encoded;

            internal Sample(object value) { this.value = value; }

            // Only the single report worker touches these fields after capture.
            // Overlapping snapshots share this entry even if a pending write is superseded.
            internal void WriteTo(Stream output)
            {
                if (encoded == null)
                {
                    using (var buffer = new MemoryStream())
                    {
                        using (var writer = new StreamWriter(buffer, Utf8, 1024, true))
                            JsonSerializer.CreateDefault().Serialize(writer, value);
                        encoded = buffer.ToArray();
                    }
                    value = null;
                }
                output.Write(encoded, 0, encoded.Length);
            }
        }

        internal sealed class PerformanceReport
        {
            private static readonly byte[] Prefix = Encoding.UTF8.GetBytes(
                "{\"schemaVersion\":1,\"sampleIntervalSeconds\":" + IntervalSeconds.ToString(CultureInfo.InvariantCulture)
                + ",\"capacity\":" + Capacity.ToString(CultureInfo.InvariantCulture)
                + ",\"scope\":" + JsonConvert.ToString(Scope) + ",\"samplesDropped\":");
            private static readonly byte[] StartSamples = Encoding.UTF8.GetBytes(",\"samples\":[");
            private readonly Sample[] samples;
            private readonly int dropped;

            internal PerformanceReport(PerformanceSampleHistory history)
            {
                samples = history.samples.ToArray();
                dropped = history.dropped;
            }

            internal void WriteTo(Stream output)
            {
                output.Write(Prefix, 0, Prefix.Length);
                byte[] count = Encoding.ASCII.GetBytes(dropped.ToString(CultureInfo.InvariantCulture));
                output.Write(count, 0, count.Length);
                output.Write(StartSamples, 0, StartSamples.Length);
                for (int i = 0; i < samples.Length; i++)
                {
                    if (i > 0) output.WriteByte((byte)',');
                    samples[i].WriteTo(output);
                }
                output.WriteByte((byte)']');
                output.WriteByte((byte)'}');
            }
        }
    }
}
