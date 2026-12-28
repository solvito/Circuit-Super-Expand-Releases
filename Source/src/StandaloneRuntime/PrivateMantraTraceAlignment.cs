using System;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal static class PrivateMantraTraceAlignment
    {
        internal static bool IsNewReconciliation(uint pending, uint previous, uint newestReceipt)
        {
            return pending > previous && pending <= newestReceipt;
        }

        internal static double? RenderPhase(bool extrapolate, Vector3 previous, Vector3 current, Vector3 shown)
        {
            // Unity physics is manually stepped. Measure phase from the actual guest
            // transforms without assuming the render thread uses the FixedUpdate clock.
            double dx = current.x - previous.x, dz = current.z - previous.z;
            double sx = shown.x - previous.x, sz = shown.z - previous.z;
            double lengthSquared = dx * dx + dz * dz;
            if (lengthSquared < .0001) return null;
            double fraction = (sx * dx + sz * dz) / lengthSquared;
            double phase = extrapolate ? fraction - 1 : fraction;
            double errorX = sx - fraction * dx, errorZ = sz - fraction * dz;
            if (!(phase >= -.001 && phase <= 1.001 && errorX * errorX + errorZ * errorZ <= .000025)) return null;
            return Math.Max(0, Math.Min(1, phase));
        }
    }
}
