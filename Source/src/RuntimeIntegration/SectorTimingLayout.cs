using System;

namespace CircuitSuperExpand.RuntimeIntegration
{
    internal static class SectorTimingLayout
    {
        internal static double Fit(double availableWidth, double availableHeight, double width, double height)
        {
            const double margin = 12;
            return Math.Max(.01, Math.Min(1, Math.Min((availableWidth - margin) / width,
                (availableHeight - margin) / height)));
        }
    }
}
