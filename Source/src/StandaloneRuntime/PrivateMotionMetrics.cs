namespace CircuitSuperExpand.StandaloneRuntime
{
    // Main-thread segment counters only. Enabled by the development physics
    // recorder, never by joining a room. No identities, input values or I/O.
    internal static class PrivateMotionMetrics
    {
        internal struct Counts
        {
            public uint generation { get; set; }
            public uint lastGeneratedTick { get; set; }
            public uint lastSentTick { get; set; }
            public uint lastArrivalInputTick { get; set; }
            public uint lastSimulatedAtArrival { get; set; }
            public uint lastCompletedServerTick { get; set; }
            public long inputStepsSent { get; set; }
            public long timelyLatestInputs { get; set; }
            public long lateLatestInputs { get; set; }
            public long futureFills { get; set; }
            public long heldInputs { get; set; }
            public long guessAttempts { get; set; }
            public long nativeUncertainty { get; set; }
            public long missingBounds { get; set; }
            public long laneBudget { get; set; }
            public long laneOverlap { get; set; }
            public long clear { get; set; }
        }
        internal static volatile bool Enabled = false;
        internal static Counts Current;
    }
}
