using System.Runtime.CompilerServices;
using CircuitSuperstars;
using CircuitSuperstars.NetworkPhysics;
using HarmonyLib;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal static class PrivateLocalMotion
    {
        // 400 ms at the native 50 Hz tick rate. Longer gaps use the native predictor.
        internal const int MaximumAge = 20;
        private static readonly ConditionalWeakTable<IClientControlledServerSimulatedRigidbody, History> Histories
            = new ConditionalWeakTable<IClientControlledServerSimulatedRigidbody, History>();
        private static readonly AccessTools.FieldRef<AutomobilePipeline, bool> WheelsEnabled
            = AccessTools.FieldRefAccess<AutomobilePipeline, bool>("wheelsEnabled");

        private enum MotionState { Grounded, PitLane, TrafficContact, Unsafe }

        internal struct Projection
        {
            internal bool valid;
            internal float rotation, velocity, angular;
            internal bool Complete => valid && rotation == 1f && velocity == 1f && angular == 1f;
        }

        private struct Step
        {
            internal MotionState motion;
            internal int layer;
            internal Vector3 position, rotation, velocity, angularVelocity;
        }

        private sealed class History
        {
            public History() { }
            internal readonly Step[] steps = new Step[MaximumAge + 1];
            internal Step pending;
            internal int newest, count;
            internal bool contactProjection, contactRecovery;

            internal void Append(bool reset, MotionState motion, int layer)
            {
                contactProjection = false;
                if (reset || motion == MotionState.Unsafe) contactRecovery = false;
                if (reset) { count = 0; pending = default(Step); }
                newest = (newest + 1) % steps.Length;
                pending.motion = motion;
                pending.layer = layer;
                steps[newest] = pending;
                pending = default(Step);
                if (count < steps.Length) count++;
            }

            internal Step AtAge(int age) { return steps[(newest + steps.Length - age) % steps.Length]; }
        }

        internal static void ObserveCompletedStep(ClientRigidbody __instance)
        {
            if (!PrivatePhysicsReconciliation.Active || !__instance.isLocalRigidbody
                || !(__instance.ccssr is AutomobilePipeline car) || __instance.localHistory.Count == 0) return;
            var sample = __instance.localHistory[0];
            Histories.GetOrCreateValue(__instance.ccssr).Append(__instance.localHistory.Count == 1,
                sample.isFreeFalling ? MotionState.Unsafe : Classify(car),
                sample.rigidbodySnapshot.layer);
        }

        private static MotionState Classify(AutomobilePipeline car)
        {
            if (car.IsFullyServerControlled || car.IsFreeFalling) return MotionState.Unsafe;
            if (!car.IsUncertaintyExpected) return MotionState.Grounded;
            var motor = car.motorController;
            if (motor == null || motor.numPitSpeedLimiters < 0 || motor.numPenaltySpeedLimiters != 0
                || !car.IsAnyWheelGrounded || !WheelsEnabled(car)) return MotionState.Unsafe;
            var contacts = Singleton<VehicleCollisionManager>.Instance;
            if (contacts == null) return MotionState.Unsafe;
            // The limiter alone sets native uncertainty for the entire lane.
            // Keep the driver's measured braking and turn-in between snapshots.
            if (!contacts.IsVehicleInAnyCollision(car))
                return motor.numPitSpeedLimiters > 0 ? MotionState.PitLane : MotionState.Unsafe;
            return motor.numPitSpeedLimiters == 0 && !contacts.IsVehicleInSustainedSoloCollision(car, ~0)
                ? MotionState.TrafficContact : MotionState.Unsafe;
        }

        private static bool Window(ClientRigidbody body, int age, in NetworkRigidbodySnapshotWithExtras past,
            in NetworkRigidbodySnapshotWithExtras server, out History history, out bool traffic, out Step accounted)
        {
            history = null; traffic = false; accounted = default(Step);
            if (!body.isLocalRigidbody || age < 1 || age > MaximumAge || past.isFreeFalling || server.isFreeFalling
                || !(body.ccssr is AutomobilePipeline car)
                || !Histories.TryGetValue(body.ccssr, out history) || age >= history.count) return false;

            var currentMotion = Classify(car);
            if (currentMotion == MotionState.Unsafe) return false;
            traffic = currentMotion == MotionState.TrafficContact;
            bool pit = currentMotion == MotionState.PitLane;
            int layer = past.rigidbodySnapshot.layer;
            if (layer != server.rigidbodySnapshot.layer || layer != body.transform.gameObject.layer) return false;

            for (int offset = age; offset >= 0; offset--)
            {
                var step = history.AtAge(offset);
                if (step.motion == MotionState.Unsafe || step.layer != layer) return false;
                traffic |= step.motion == MotionState.TrafficContact;
                pit |= step.motion == MotionState.PitLane;
                // Never extend contact recovery across a limiter boundary.
                if (traffic && pit) return false;
                // The anchor pose already contains corrections from its own step.
                if (offset == age) continue;
                accounted.position += step.position;
                accounted.rotation += step.rotation;
                accounted.velocity += step.velocity;
                accounted.angularVelocity += step.angularVelocity;
            }
            return true;
        }

        // The native call chooses a full correction before its emergency test when
        // this argument is true. Change only that decision, never input ownership.
        internal static bool UseFullCorrection(bool remote, ClientRigidbody body, int age,
            in NetworkRigidbodySnapshotWithExtras past, in NetworkRigidbodySnapshotWithExtras server, PhysicsClientConfigData config)
        {
            if (remote || !body.isLocalRigidbody || !PrivatePhysicsReconciliation.Active) return remote;
            var limits = config.correctionTeleportAboveThresholds;
            float threshold = limits.positionDeltaThreshold;
            float distanceSquared = (server.rigidbodySnapshot.position - past.rigidbodySnapshot.position).sqrMagnitude;
            // Reconcile contact divergence up to twice the game's emergency
            // distance. Larger discontinuities keep the native hard recovery.
            if (!(threshold > 0 && distanceSquared > threshold * threshold && distanceSquared <= 4f * threshold * threshold)) return false;
            var driver = ConnectedClient.FindLocalClient();
            if (driver == null || body.ccssr.FindOwnerClient() != driver
                || (body.rigidbody.velocity.sqrMagnitude <= config.restSpeedClientMax * config.restSpeedClientMax
                    && server.rigidbodySnapshot.velocity.sqrMagnitude <= config.restSpeedServerMax * config.restSpeedServerMax)) return false;
            var deltas = NetworkRigidbodyDeltas.CalcDeltas(in server.rigidbodySnapshot, in past.rigidbodySnapshot);
            if (!limits.CalcExceededMask(in deltas, out var exceeded) || exceeded != CorrectionMask.Position
                || !Window(body, age, in past, in server, out var history, out bool traffic, out _) || !traffic) return false;
            history.contactRecovery = true;
            return true;
        }

        internal static float LimitContactPosition(IClientControlledServerSimulatedRigidbody car, float distance, float ratio)
        {
            if (!(distance > 0) || !Histories.TryGetValue(car, out var history) || !history.contactProjection) return ratio;
            // The native 18-tick contact softening restarts on each enter/exit.
            // Keep positional recovery moving when repeated impacts reset it to zero.
            if (history.contactRecovery && distance > .4f) ratio = Mathf.Max(ratio, .05f);
            return System.Math.Min(ratio, .30f / distance);
        }

        internal static Projection Project(ClientRigidbody body, int age, in NetworkRigidbodySnapshotWithExtras past,
            in NetworkRigidbodySnapshotWithExtras server, ref NetworkRigidbodySnapshot target)
        {
            if (!Window(body, age, in past, in server, out var history, out bool trafficContact, out var accounted))
            {
                if (history != null) history.contactRecovery = false;
                return default(Projection);
            }
            history.contactProjection = trafficContact;
            var old = past.rigidbodySnapshot;
            var authoritative = server.rigidbodySnapshot;
            var current = PrivatePhysicsPose.FromBody(body.netId, body.transform, body.rigidbody);

            var positionError = authoritative.position - old.position;
            if (!trafficContact || positionError.sqrMagnitude <= .4f * .4f) history.contactRecovery = false;
            var rotationError = RotationVector(old.rotation, authoritative.rotation);
            var velocityError = authoritative.velocity - old.velocity;
            var angularError = authoritative.angularVelocity - old.angularVelocity;
            // Advance the server's same-tick error using measured client motion.
            // Braking and steering during the gap are already in the current pose.
            var rotation = Remaining(rotationError, accounted.rotation);
            target = authoritative;
            target.position = current.position + Remaining(positionError, accounted.position);
            target.rotation = rotation.sqrMagnitude > 0f
                ? Quaternion.AngleAxis(rotation.magnitude, rotation) * current.rotation : current.rotation;
            target.velocity = current.velocity + Remaining(velocityError, accounted.velocity);
            target.angularVelocity = current.angularVelocity + Remaining(angularError, accounted.angularVelocity);
            // A spin or impulse on one channel cannot turn the position target
            // into a straight-line projection through the corner. Each remaining
            // channel independently yields to large authoritative disagreement.
            return new Projection { valid = true,
                rotation = trafficContact ? ContactWeight(rotationError.magnitude, 8f, 16f) : 1f,
                velocity = trafficContact ? ContactWeight(velocityError.magnitude, 2f, 4f) : 1f,
                angular = trafficContact ? ContactWeight(angularError.magnitude, .75f, 2f) : 1f };
        }

        private static float ContactWeight(float value, float full, float zero)
        {
            float difference = float.IsNaN(value) ? 1f : Mathf.Clamp01((value - full) / (zero - full));
            return 1f - difference * difference * (3f - 2f * difference);
        }

        private static Vector3 Remaining(Vector3 error, Vector3 accounted)
        {
            float squared = error.sqrMagnitude;
            if (squared == 0f) return error;
            // A queued MovePosition/MoveRotation can be limited by the next
            // simulation step. Count its contribution toward this old error,
            // but never let it reverse the correction before a newer snapshot.
            return error * (1f - Mathf.Clamp01(Vector3.Dot(error, accounted) / squared));
        }

        private static Vector3 RotationVector(Quaternion from, Quaternion to)
        {
            (to * Quaternion.Inverse(from)).ToAngleAxis(out float angle, out Vector3 axis);
            return axis * (angle > 180f ? angle - 360f : angle);
        }

        internal static void RecordPosition(IClientControlledServerSimulatedRigidbody car, Vector3 delta)
        { if (Histories.TryGetValue(car, out var history)) history.pending.position += delta; }

        internal static void RecordRotation(IClientControlledServerSimulatedRigidbody car, Quaternion from, Quaternion to)
        { if (Histories.TryGetValue(car, out var history)) history.pending.rotation += RotationVector(from, to); }

        internal static void RecordVelocity(IClientControlledServerSimulatedRigidbody car, Vector3 delta)
        { if (Histories.TryGetValue(car, out var history)) history.pending.velocity += delta; }

        internal static void RecordAngularVelocity(IClientControlledServerSimulatedRigidbody car, Vector3 delta)
        { if (Histories.TryGetValue(car, out var history)) history.pending.angularVelocity += delta; }
    }
}
