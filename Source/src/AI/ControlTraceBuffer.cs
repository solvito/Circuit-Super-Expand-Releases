using System;

namespace CircuitSuperExpand.AI
{
    // Single Unity main-thread producer/consumer. Full means drop the new record,
    // never overwrite older evidence or grow the physics-side allocation.
    internal sealed class ControlTraceBuffer<T> where T : struct
    {
        private readonly T[] records;
        private int head;
        internal int Count { get; private set; }
        internal int Capacity { get { return records.Length; } }
        internal int HighWater { get; private set; }
        internal long Added { get; private set; }
        internal long Removed { get; private set; }
        internal long Dropped { get; private set; }

        internal ControlTraceBuffer(int capacity)
        {
            if(capacity<1 || capacity>65536) throw new ArgumentOutOfRangeException(nameof(capacity));
            records=new T[capacity];
        }
        internal bool TryAdd(T record)
        {
            if(Count==records.Length) { Dropped++; return false; }
            records[(head+Count)%records.Length]=record;
            Count++; Added++; if(Count>HighWater) HighWater=Count;
            return true;
        }
        internal bool TryTake(out T record)
        {
            if(Count==0) { record=default(T); return false; }
            record=records[head]; records[head]=default(T);
            head=(head+1)%records.Length; Count--; Removed++;
            return true;
        }
    }
}
