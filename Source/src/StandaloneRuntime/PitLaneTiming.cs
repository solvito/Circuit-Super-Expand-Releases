namespace CircuitSuperExpand.StandaloneRuntime
{
    internal enum PitLaneTimerState { Hidden, Running, Complete }

    internal sealed class PitLaneTiming
    {
        private const double ResultDisplaySeconds = 5;
        private double enteredAt;
        private double exitedAt;

        internal PitLaneTimerState State { get; private set; }
        internal double ElapsedSeconds { get; private set; }

        internal void Observe(double now, bool inPitLane)
        {
            if (inPitLane)
            {
                if (State != PitLaneTimerState.Running) enteredAt = now;
                State = PitLaneTimerState.Running;
                ElapsedSeconds = now - enteredAt;
            }
            else if (State == PitLaneTimerState.Running)
            {
                ElapsedSeconds = now - enteredAt;
                exitedAt = now;
                State = PitLaneTimerState.Complete;
            }
            else if (State == PitLaneTimerState.Complete && now - exitedAt >= ResultDisplaySeconds)
            {
                Reset();
            }
        }

        internal void Reset()
        {
            State = PitLaneTimerState.Hidden;
            ElapsedSeconds = 0;
        }
    }
}
