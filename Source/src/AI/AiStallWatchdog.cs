namespace CircuitSuperExpand.AI
{
    internal struct AiStallWatchdog
    {
        internal const float RecoverySeconds = 4;
        private const float EscapeDistanceSquared = 4 * 4;
        // A shunt can keep the speed high while the vehicle never escapes.
        // Give those cars longer to get moving than a stationary car. A
        // missing native acknowledgement also uses this longer interval.
        internal const float ConfinedSeconds = RecoverySeconds * 2;
        private double confinedSeconds;
        private bool stopped;
        internal int Requests { get; private set; }
        internal float Seconds { get { return (float)confinedSeconds; } }
        private float anchorX, anchorZ;

        internal bool Observe(bool shouldBeMoving, float x, float z, float planarSpeedSquared, float deltaTime)
        {
            if (!shouldBeMoving)
            {
                Reset();
                return false;
            }
            if (!(deltaTime > 0) || float.IsInfinity(deltaTime)) return false;
            if (float.IsNaN(x) || float.IsNaN(z) || float.IsInfinity(x) || float.IsInfinity(z)
                || !(planarSpeedSquared >= 0) || float.IsInfinity(planarSpeedSquared))
            {
                Reset();
                return false;
            }
            if (confinedSeconds == 0 || (!stopped && Requests == 0 && planarSpeedSquared < 1))
            {
                anchorX = x;
                anchorZ = z;
                stopped = planarSpeedSquared < 1;
                confinedSeconds = 0;
            }
            // A shove or short reverse can raise speed without freeing the car.
            float dx = x - anchorX, dz = z - anchorZ;
            if (dx * dx + dz * dz >= EscapeDistanceSquared)
            {
                Reset();
                return false;
            }
            confinedSeconds += deltaTime;
            double due = (stopped ? RecoverySeconds : ConfinedSeconds) + Requests * (double)ConfinedSeconds;
            if (confinedSeconds + .000001 < due) return false;
            Requests++;
            return true;
        }

        internal void Reset()
        {
            confinedSeconds = 0;
            stopped = false;
            Requests = 0;
        }
    }
}
