namespace CircuitSuperExpand.StandaloneRuntime
{
    // Dedicated servers do not play the native podium timeline. Own its exit
    // here, after all peers have finished loading, without ending the room.
    internal sealed class PrivatePodiumReturn
    {
        internal const double DisplaySeconds = 10;
        private double readyAt = double.NaN;
        private bool returned;

        internal bool Update(bool authoritativePrivateTournament, bool atPodium, bool ready, double now)
        {
            if (!authoritativePrivateTournament || !atPodium)
            { readyAt = double.NaN; returned = false; return false; }
            if (returned) return false;
            if (!ready) { readyAt = double.NaN; return false; }
            if (double.IsNaN(readyAt) || now < readyAt) readyAt = now;
            if (now - readyAt < DisplaySeconds) return false;
            returned = true;
            return true;
        }
    }
}
