using System;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal static class PrivateRaceResults
    {
        private const double MinimumHoldSeconds = 10;
        private const double PerTableTransitionSeconds = 1;

        internal static double HoldSeconds(float tableDisplaySeconds, bool showPoints, bool teamChampionship = false)
        {
            // Give every results page its native display time and transition.
            int tableCount = 1 + (showPoints ? 1 : 0) + (showPoints && teamChampionship ? 1 : 0);
            return Math.Max(MinimumHoldSeconds, tableCount * (tableDisplaySeconds + PerTableTransitionSeconds));
        }
    }
}
