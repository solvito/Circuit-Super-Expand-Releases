namespace CircuitSuperExpand.RuntimeIntegration
{
    internal enum SectorTimingHighlight { Neutral, Green, Purple, Yellow }

    internal static class SectorTimingHighlightRules
    {
        internal static SectorTimingHighlight CompletedLap(double seconds, double? historicalBest, double sessionBest)
        {
            if (!SectorTimingRecord.Finite(seconds) || seconds <= 0) return SectorTimingHighlight.Neutral;
            // Compare at the precision shown on the clock. The race clock uses floats.
            double lap = System.Math.Round(seconds, 3);
            if (historicalBest.HasValue && lap <= System.Math.Round(historicalBest.Value, 3))
                return SectorTimingHighlight.Purple;
            if (sessionBest <= 0 || lap <= System.Math.Round(sessionBest, 3))
                return SectorTimingHighlight.Green;
            return SectorTimingHighlight.Neutral;
        }

        internal static SectorTimingHighlight Classify(double seconds, double? previous, double? personal, double? overall)
        {
            const double epsilon = .000001;
            if (!SectorTimingRecord.Finite(seconds) || seconds <= 0) return SectorTimingHighlight.Neutral;
            if (!overall.HasValue || seconds <= overall.Value + epsilon) return SectorTimingHighlight.Purple;
            var reference = previous ?? personal;
            if (reference.HasValue && seconds < reference.Value - epsilon) return SectorTimingHighlight.Green;
            if (personal.HasValue && seconds > personal.Value + epsilon) return SectorTimingHighlight.Yellow;
            return SectorTimingHighlight.Neutral;
        }
    }
}
