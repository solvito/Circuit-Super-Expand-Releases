using System;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal static class PrivateRaceSchedule
    {
        internal const int MaximumRaces = 30;
        // The native designer can insert a qualifying session before each race.
        internal const int MaximumEvents = 2 * MaximumRaces;

        internal static bool Fits(int events, Func<int, bool> isQualifier)
        {
            if (events < 1 || events > MaximumEvents) return false;
            int races = 0;
            for (int i = 0; i < events; i++)
                if (!isQualifier(i)) races++;
            return races <= MaximumRaces && events - races <= races;
        }
    }
}
