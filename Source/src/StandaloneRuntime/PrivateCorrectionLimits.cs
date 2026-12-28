using System;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal static class PrivateCorrectionLimits
    {
        // Small grounded discrepancies are blended instead of applying the
        // native half-error jump in one update. Large recovery remains native.
        internal static float Ratio(float error, float nativeRatio, float maximumStep, float maximumError)
        {
            if (float.IsNaN(error) || float.IsInfinity(error) || error <= 0 || error > maximumError
                || nativeRatio <= 0 || nativeRatio > 1) return nativeRatio;
            return Math.Min(nativeRatio, maximumStep / error);
        }
        internal static float Position(float error, float ratio)
        {
            if (float.IsNaN(error) || float.IsInfinity(error) || error <= 0 || ratio <= 0 || ratio > 1)
                return ratio;
            // A fixed six-centimetre ceiling let traffic errors accumulate;
            // restoring the native blend above 1.5m then caused a visible snap.
            // Increase catch-up continuously, with zero slope at the start of
            // the ramp. Never increase the native/collision-softened correction.
            float excess=Math.Max(0,error-.5f);
            float step=.06f+.12f*excess*excess/(excess+.5f);
            float bounded=Math.Min(ratio,step/error);
            // Extreme divergence still needs prompt recovery. Join the native
            // ratio smoothly from 3 to 10m instead of adding another cutoff.
            return Recover(error, bounded, ratio, 3f, 10f);
        }
        internal static float Rotation(float error, float ratio)
        { return Recover(error, Ratio(error, ratio, 1f, 75f), ratio, 45f, 75f); }

        internal static float AngularVelocity(float error, float ratio)
        { return Recover(error, Ratio(error, ratio, .08f, 6f), ratio, 3f, 6f); }

        private static float Recover(float error, float bounded, float nativeRatio, float start, float end)
        {
            if (bounded == nativeRatio) return nativeRatio;
            // A hard cutoff can turn a 1-degree correction into more than
            // 22 degrees at the very next snapshot. Restore strength gradually.
            float progress = Math.Max(0f, Math.Min(1f, (error - start) / (end - start)));
            progress *= progress * (3f - 2f * progress);
            return bounded + (nativeRatio - bounded) * progress;
        }
    }
}
