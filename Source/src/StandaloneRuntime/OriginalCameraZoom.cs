using System;

namespace CircuitSuperExpand.StandaloneRuntime
{
    // Additional distance as a fraction of this frame's native camera orbit.
    // Each local viewport keeps its own response to acceleration and braking.
    internal struct OriginalCameraZoom
    {
        private const float Begin = .62f, Full = .96f;
        internal float Extra { get; private set; }

        internal void Step(float speed, float reference, float seconds)
        {
            if (!(seconds > 0)) return;
            float ratio = reference > 0 ? speed / reference : 0;
            float t = Math.Max(0f, Math.Min(1f, (ratio - Begin) / (Full - Begin)));
            float target = .20f * t * t * (3f - 2f * t);
            // Keep the wider view through turn-in as the driver lifts or brakes.
            float response = target > Extra ? .16f : .55f;
            Extra += (target - Extra) * (float)(1 - Math.Exp(-seconds / response));
            if (Math.Abs(target - Extra) < .0001f) Extra = target;
        }
    }
}
