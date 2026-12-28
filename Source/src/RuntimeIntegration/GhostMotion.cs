using CircuitSuperstars;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // Native playback handles spawning, inputs, livery, ghost layers and teardown.
    // Sample the recorded path again after physics, at the actual render instant.
    internal sealed class GhostMotion
    {
        private readonly RacerRecording lap;
        private readonly Transform target;
        private int left;
        private float previousTime = -1;
        private float previousTick = -1;
        internal int SubTickFrames { get; private set; }

        internal GhostMotion(RacerRecording lap, AutomobilePipeline car)
        {
            this.lap = lap;
            target = car.cachedTransform;
            // Unity's delayed rigidbody interpolation would compete with the replay curve.
            car.cachedRigidbody.interpolation = RigidbodyInterpolation.None;
        }

        private Vector3 Tangent(int index, Vector3 segment, float duration)
        {
            int a = Mathf.Max(0, index - 1);
            int b = Mathf.Min(lap.positions.Count - 1, index + 1);
            float span = (float)lap.timeStamps[b] - lap.timeStamps[a];
            if (span <= 0 || span > 250) return segment;
            var tangent = (lap.positions[b] - lap.positions[a]) * (duration / span);
            // Keep abrupt stops and respawns from pulling adjacent corners off the line.
            if (Vector3.Dot(tangent, segment) <= 0 || tangent.sqrMagnitude > 4 * segment.sqrMagnitude)
                return segment;
            return tangent;
        }

        internal void Render(float tickSeconds)
        {
            if (!target || lap.timeStamps.Count < 2 || Time.timeScale == 0) return;
            float phase = Mathf.Clamp((float)(Time.timeAsDouble - Time.fixedTimeAsDouble), 0, Time.fixedDeltaTime);
            float ms = (tickSeconds + phase) * 1000f;
            if (ms < previousTime && tickSeconds >= previousTick) ms = previousTime;
            var stamps = lap.timeStamps;
            int last = stamps.Count - 1;
            if (ms < stamps[left]) left = 0;
            while (left + 1 < last && stamps[left + 1] <= ms) ++left;
            int right = left + 1;
            float duration = (float)stamps[right] - stamps[left];
            float t = duration > 0 ? Mathf.Clamp01((ms - stamps[left]) / duration) : 1;
            var a = lap.positions[left];
            var b = lap.positions[right];
            var segment = b - a;
            // A real teleport must not draw a fast sweep through intervening scenery.
            float maxTravel = 1f + duration * .12f;
            if (duration > 250 || segment.sqrMagnitude > maxTravel * maxTravel)
            {
                if (t < 1) t = 0;
            }
            else if (tickSeconds == previousTick && ms > previousTime && t > 0 && t < 1)
                ++SubTickFrames;
            var start = Tangent(left, segment, duration);
            var end = Tangent(right, segment, duration);
            float u = 1 - t;
            var position = a + segment * (t * t * (3 - 2 * t)) + (start * u - end * t) * (t * u);
            var rotation = Quaternion.Slerp(lap.rotations[left], lap.rotations[right], t);
            target.SetPositionAndRotation(position, rotation);
            previousTime = ms;
            previousTick = tickSeconds;
        }
    }
}
