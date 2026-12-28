using System;

namespace CircuitSuperExpand.TrackFormat
{
    public static class PitServiceAreaRules
    {
        // Express a rectangle in the native crew's distance units, retaining
        // its normal start/exit hysteresis without accepting a surrounding disk.
        public static float Distance(float x, float y, float width, float height, float nativeRadius)
        {
            if (!Finite(x) || !Finite(y) || !Finite(width) || !Finite(height) || !Finite(nativeRadius)
                || width <= 0 || height <= 0 || nativeRadius <= 0) return float.PositiveInfinity;
            float normalized = Math.Max(Math.Abs(x) / (width * .5f), Math.Abs(y) / (height * .5f));
            // The native comparison is strict '<'; the painted edge belongs to the box.
            bool edge = Math.Abs(x) <= width * .5f + .001f && Math.Abs(y) <= height * .5f + .001f;
            return nativeRadius * (edge ? Math.Min(normalized, .999999f) : normalized);
        }
        private static bool Finite(float value) { return !float.IsNaN(value) && !float.IsInfinity(value); }
    }
}
