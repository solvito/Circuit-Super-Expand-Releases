using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using CircuitSuperstars;
using CircuitSuperstars.NetworkPhysics;
using HarmonyLib;
using Mirror;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal static class PrivateServerTrafficAuthority
    {
        private const float NativeStepSeconds = .02f;
        // Only the ambiguous close pairs reach the collider queries. A single
        // Mantra has three physical colliders. Keep dense-grid work bounded.
        private const int LaneQueryBudget = 8;
        private struct LaneQueries
        {
            internal int remaining;
            internal bool exhausted;
            internal float? positiveExtent, negativeExtent;
        }
        private static Func<bool> privateServer;
        private static Func<AutomobilePipeline, bool> lagProtected;
        private static readonly ConditionalWeakTable<Rigidbody, Collider[]> vehicleColliders = new ConditionalWeakTable<Rigidbody, Collider[]>();
        private static readonly ConditionalWeakTable<Rigidbody, Collider[]>.CreateValueCallback ReadColliders =
            body => body.GetComponentsInChildren<Collider>(true);

        internal static void Install(Harmony harmony, Func<bool> isPrivateServer, Func<AutomobilePipeline, bool> protects = null)
        {
            privateServer = isPrivateServer ?? throw new ArgumentNullException(nameof(isPrivateServer));
            lagProtected = protects;
            var target = AccessTools.DeclaredMethod(typeof(PhysicsServer), "SimulateFrame")
                ?? throw new MissingMethodException(typeof(PhysicsServer).FullName, "SimulateFrame");
            harmony.Patch(target, transpiler: new HarmonyMethod(typeof(PrivateServerTrafficAuthority), nameof(Transpile)));
        }

        internal static bool PreserveServerState(IClientControlledServerSimulatedRigidbody body, PhysicsServerConfig config)
        {
            // The native server already keeps its own result in a collision,
            // limiter or wheels-disabled interval. Keep that short-circuit.
            if (body.IsUncertaintyExpected)
            {
                if (PrivateMotionMetrics.Enabled) PrivateMotionMetrics.Current.nativeUncertainty++;
                return true;
            }
            if (!NetworkServer.active || NetworkClient.active || privateServer?.Invoke() != true
                || !(body is AutomobilePipeline car) || config == null) return false;
            if (lagProtected?.Invoke(car) == true) return true;
            var systems = RacingSystemsConfig.Instance;
            if (systems == null || !TryFootprint(car, systems.ghostingLayer, out var current, out float radius)) return false;

            float tolerance = config.serverAcceptClientSnapshotThresholds.positionDeltaThreshold;
            if (!(tolerance >= 0f) || float.IsInfinity(tolerance)) return false;
            bool measured = false;
            Bounds ownBounds = default(Bounds);
            float ownSkin = 0;
            var queries = new LaneQueries { remaining = LaneQueryBudget };
            foreach (var other in RacingTeamIDComponent.AutomobileRegistry.Values)
            {
                if (other == car || !TryFootprint(other, systems.ghostingLayer, out var peer, out float peerRadius)) continue;
                // A client position inside the native acceptance tolerance can
                // still enter another car's collision volume before the next
                // authoritative step. Keep all four motion components together.
                float reach = radius + peerRadius + tolerance;
                var relativeVelocity = peer.velocity - current.velocity;
                if (!WithinNextStep(peer.position - current.position, relativeVelocity, reach)) continue;
                if (!measured)
                {
                    if (!TryBounds(current, out ownBounds, out ownSkin))
                    {
                        if (PrivateMotionMetrics.Enabled) PrivateMotionMetrics.Current.missingBounds++;
                        return true;
                    }
                    measured = true;
                }
                if (!HaveClearLane(current, ownBounds, ownSkin, peer, relativeVelocity, config.serverAcceptClientSnapshotThresholds, ref queries))
                {
                    if (PrivateMotionMetrics.Enabled)
                    {
                        if (queries.exhausted) PrivateMotionMetrics.Current.laneBudget++;
                        else PrivateMotionMetrics.Current.laneOverlap++;
                    }
                    return true;
                }
            }
            if (PrivateMotionMetrics.Enabled) PrivateMotionMetrics.Current.clear++;
            return false;
        }

        // A circle around a long car also covers the open lane beside its doors.
        // Release the proximity veto only if all physical colliders stay separated
        // along at least one axis throughout the next step, including a maximum
        // native correction. Actual collision uncertainty still wins above.
        private static bool HaveClearLane(Rigidbody own, Bounds a, float skinA, Rigidbody other, Vector3 relativeVelocity,
            NetworkPhysicsThresholds limits, ref LaneQueries queries)
        {
            if (!TryBounds(other, out var b, out float skinB)) return false;
            float radiusA = (a.center - own.position).magnitude + a.extents.magnitude;
            float radiusB = (b.center - other.position).magnitude + b.extents.magnitude;
            var angles = limits.angleDeltaThresholds;
            float extraAngle = (Mathf.Abs(angles.x) + Mathf.Abs(angles.y) + Mathf.Abs(angles.z)) * Mathf.Deg2Rad;
            float padding = skinA + skinB + limits.positionDeltaThreshold + NativeStepSeconds * limits.deltaVelocityThreshold
                + radiusA * (extraAngle + NativeStepSeconds * (own.angularVelocity.magnitude + limits.deltaAngularVelocityThreshold))
                + radiusB * NativeStepSeconds * other.angularVelocity.magnitude;
            var offset = b.center - a.center;
            var half = a.extents + b.extents;
            var end = offset + relativeVelocity * NativeStepSeconds;
            if (Separated(offset.x, end.x, half.x + padding) || Separated(offset.z, end.z, half.z + padding)) return true;
            if (queries.remaining <= 0) { queries.exhausted = true; return false; }
            var axis = own.rotation * Vector3.right;
            axis.y = 0;
            if (!(axis.sqrMagnitude > .001f)) return false;
            axis = axis.normalized;
            bool positive = Vector3.Dot(offset, axis) >= 0;
            if (!positive) axis *= -1f;
            float? cached = positive ? queries.positiveExtent : queries.negativeExtent;
            if (!cached.HasValue)
            {
                if (!TryExtent(own, a, axis, ref queries, out float ownExtent)) return false;
                cached = ownExtent;
                if (positive) queries.positiveExtent = cached; else queries.negativeExtent = cached;
            }
            return TryExtent(other, b, axis * -1f, ref queries, out float peerExtent)
                && Separated(Vector3.Dot(offset, axis), Vector3.Dot(end, axis), cached.Value + peerExtent + padding);
        }

        private static bool TryExtent(Rigidbody body, Bounds bounds, Vector3 axis, ref LaneQueries queries, out float extent)
        {
            extent = float.NegativeInfinity;
            float radius = bounds.extents.magnitude;
            if (!(radius > 0f) || float.IsInfinity(radius)) return false;
            float distance = Mathf.Max(32f, 32f * radius);
            Vector3 origin = bounds.center;
            Vector3 query = origin + axis * distance;
            // Include float-coordinate and native closest-point roundoff, even
            // on circuits authored far from the origin.
            float epsilon = .005f + 2e-6f * (Mathf.Abs(origin.x) + Mathf.Abs(origin.y) + Mathf.Abs(origin.z) + distance);
            foreach (var collider in vehicleColliders.GetValue(body, ReadColliders))
            {
                if (!Solid(collider, body)) continue;
                if (queries.remaining <= 0) { queries.exhausted = true; return false; }
                if (!(collider is BoxCollider || collider is SphereCollider || collider is CapsuleCollider
                    || collider is MeshCollider mesh && mesh.convex)) return false;
                queries.remaining--;
                Vector3 nearest = collider.ClosestPoint(query) - origin;
                if (!(nearest.sqrMagnitude <= (radius + epsilon) * (radius + epsilon))) return false;
                // For every collider point x, |q-x|² >= |q-p|², with p the
                // nearest point to q=origin+D*axis. Expand the squares and use
                // |x-origin|<=radius to obtain an upper bound on the projection.
                float allowance = Mathf.Max(0f, radius * radius - nearest.sqrMagnitude) / (2f * distance);
                float upper = Vector3.Dot(nearest, axis) + allowance + epsilon;
                if (float.IsNaN(upper) || float.IsInfinity(upper)) return false;
                extent = Mathf.Max(extent, upper);
            }
            return !float.IsNegativeInfinity(extent);
        }

        private static bool Solid(Collider collider, Rigidbody body)
        {
            return collider != null && collider.enabled && !collider.isTrigger && collider.gameObject.activeInHierarchy
                && collider.attachedRigidbody == body;
        }

        private static bool Separated(float start, float end, float reach)
        { return (start > reach && end > reach) || (start < -reach && end < -reach); }

        private static bool TryBounds(Rigidbody body, out Bounds bounds, out float skin)
        {
            bounds = default(Bounds);
            skin = 0f;
            bool found = false;
            foreach (var collider in vehicleColliders.GetValue(body, ReadColliders))
            {
                if (!Solid(collider, body)) continue;
                var current = collider.bounds;
                if (found) bounds.Encapsulate(current);
                else { bounds = current; found = true; }
                skin = Mathf.Max(skin, collider.contactOffset);
            }
            return found;
        }

        private static bool TryFootprint(AutomobilePipeline car, int ghostingLayer, out Rigidbody body, out float radius)
        {
            body = null;
            radius = 0f;
            if (car == null || !car.isActiveAndEnabled || !car.IsAnyWheelGrounded || car.gameObject.layer == ghostingLayer)
                return false;
            body = car.cachedRigidbody;
            if (body == null || body.isKinematic) return false;
            // Native localSize2d stores half-length (x) and half-width (y).
            var scale = body.transform.lossyScale;
            float halfLength = car.localSize2d.x * scale.z;
            float halfWidth = car.localSize2d.y * scale.x;
            radius = Mathf.Sqrt(halfLength * halfLength + halfWidth * halfWidth);
            return radius > 0f && !float.IsInfinity(radius);
        }

        private static bool WithinNextStep(Vector3 offset, Vector3 relativeVelocity, float reach)
        {
            float maximumSquared = reach * reach;
            if (offset.sqrMagnitude <= maximumSquared) return true;
            var step = relativeVelocity * NativeStepSeconds;
            float stepSquared = step.sqrMagnitude;
            if (!(stepSquared > 0f) || float.IsInfinity(stepSquared)) return false;
            float progress = Mathf.Clamp01(-Vector3.Dot(offset, step) / stepSquared);
            return (offset + step * progress).sqrMagnitude <= maximumSquared;
        }

        internal static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            var native = AccessTools.PropertyGetter(typeof(IClientControlledServerSimulatedRigidbody), "IsUncertaintyExpected");
            int site = -1;
            for (int i = 0; i < code.Count; i++)
            {
                if (!code[i].Calls(native)) continue;
                if (site != -1 || i + 1 == code.Count
                    || code[i].opcode != OpCodes.Callvirt
                    || (code[i + 1].opcode != OpCodes.Brtrue && code[i + 1].opcode != OpCodes.Brtrue_S))
                    throw new InvalidOperationException("Unexpected native server snapshot adoption branch.");
                site = i;
            }
            if (site < 0) throw new InvalidOperationException("Missing native server snapshot adoption branch.");

            // This gate is after native input application and physics. The
            // existing branch skips only copying the received client state.
            code[site].opcode = OpCodes.Ldarg_1;
            code[site].operand = null;
            code.Insert(site + 1, new CodeInstruction(OpCodes.Call,
                AccessTools.DeclaredMethod(typeof(PrivateServerTrafficAuthority), nameof(PreserveServerState))));
            return code;
        }
    }
}
