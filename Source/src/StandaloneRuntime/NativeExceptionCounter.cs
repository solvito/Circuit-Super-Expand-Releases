using System.Threading;

namespace CircuitSuperExpand.StandaloneRuntime
{
    // Count only. Log text and driving telemetry are independent of the room
    // health check. A dedicated process starts with a zero baseline.
    internal sealed class NativeExceptionCounter
    {
        private int count, baseline;
        internal int Total => Volatile.Read(ref count);
        internal void Record() => Interlocked.Increment(ref count);
        internal void BeginRoom() => Volatile.Write(ref baseline, Total);
        internal int RoomCount
        {
            get
            {
                int start = Volatile.Read(ref baseline);
                return unchecked(Total - start);
            }
        }
    }
}
