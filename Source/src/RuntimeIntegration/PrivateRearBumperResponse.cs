using System.Collections.Generic;
using CircuitSuperstars;
using HarmonyLib;
using Mirror;
using UnityEngine;
using CollisionManager = CircuitSuperstars.VehicleCollisionManager;

namespace CircuitSuperExpand.RuntimeIntegration
{
    [HarmonyPatch(typeof(CollisionManager), "PhysicsUpdate")]
    internal static class PrivateRearBumperResponse
    {
        private static readonly AccessTools.FieldRef<CollisionManager, ulong> PhysicsTick =
            AccessTools.FieldRefAccess<CollisionManager, ulong>("physicsTickNumber");
        private static readonly Dictionary<Rigidbody, Vector3> Releases = new Dictionary<Rigidbody, Vector3>();
        private static CollisionManager manager;

        internal static void Prefix(CollisionManager __instance)
        {
            var race = RaceManager.Instance;
            if (NetworkServer.active == NetworkClient.active || race == null
                || (race.LocalStageId != RaceStageID.Racing && race.LocalStageId != RaceStageID.RaceFinalizing)
                || !CatalogueExperimentPlugin.TryGetPrivateActiveGeometry(out _, out _))
            {
                Reset();
                return;
            }
            if (manager == __instance) return;
            Reset();
            manager = __instance;
            manager.OnVehicleCollisionSustain += Observe;
        }

        internal static void Postfix(CollisionManager __instance)
        {
            if (__instance != manager) return;
            // The native manager has finished reporting the last step's pairs.
            // Resolve the strongest release once per follower before the next
            // simulation step, using the same unmodified velocities for every pair.
            foreach (var pair in Releases)
                if (pair.Key != null && !pair.Key.isKinematic)
                    pair.Key.velocity -= pair.Value;
            Releases.Clear();
        }

        internal static void Reset()
        {
            if (manager != null) manager.OnVehicleCollisionSustain -= Observe;
            manager = null;
            Releases.Clear();
        }

        private static void Observe(CollisionManager.IColliderVehicle first, CollisionManager.IColliderVehicle second,
            CollisionManager.SustainedVehicleCollision contact)
        {
            // A dictionary entry can outlive its most recent CollisionStay.
            // Only the event captured by the immediately preceding solver step can act.
            if (contact.physicsTickNumber != unchecked(PhysicsTick(manager) - 1)) return;
            var systems = RacingSystemsConfig.Instance;
            if (systems == null || !TryCar(contact.sourceRigidbody, systems.ghostingLayer, out var source)
                || !TryCar(contact.hitRigidbody, systems.ghostingLayer, out var hit)) return;

            QueueRelease(source, hit, contact);
            QueueRelease(hit, source, contact);
        }

        private static bool TryCar(Rigidbody body, int ghostLayer, out AutomobilePipeline car)
        {
            car = body != null && !body.isKinematic ? body.GetComponent<AutomobilePipeline>() : null;
            return car != null && car.cachedRigidbody == body && car.isActiveAndEnabled && car.gameObject.layer != ghostLayer
                && car.IsAnyWheelGrounded && !car.IsFreeFalling
                && car.motorController != null && car.motorController.numPitSpeedLimiters == 0;
        }

        private static void QueueRelease(AutomobilePipeline follower, AutomobilePipeline leader,
            CollisionManager.SustainedVehicleCollision contact)
        {
            if (!follower.IsFullyServerControlled || follower.FindOwnerClient() != null) return;
            var point = contact.contactPosition;
            var body = follower.cachedRigidbody;
            var other = leader.cachedRigidbody;
            var followerAxis = body.rotation * Vector3.forward;
            var leaderAxis = other.rotation * Vector3.forward;
            float front = Vector3.Dot(point - body.position, followerAxis);
            float rear = Vector3.Dot(point - other.position, leaderAxis);
            float leaderHalfLength = leader.localSize2d.x * Mathf.Abs(leader.cachedTransform.lossyScale.z);
            if (!(front > follower.localSize2d.x * Mathf.Abs(follower.cachedTransform.lossyScale.z) * .55f
                && rear < -leaderHalfLength * .55f)) return;
            var forward = Horizontal(followerAxis);
            var leaderForward = Horizontal(leaderAxis);
            float alignment = Vector3.Dot(forward, leaderForward);
            if (!(alignment > .78f
                && Mathf.Abs(Vector3.Dot(contact.contactNormal, forward)) > .70f)) return;

            float leadSpeed = Vector3.Dot(leader.cachedRigidbody.velocity, forward);
            float followingSpeed = Vector3.Dot(body.velocity, forward);
            // Stopped blockers, impacts and already separating contacts keep
            // their full solver response. Bleed sustained compressive force on
            // the trailing body only, without moving or steering the lead car.
            if (!(leadSpeed > 2 && followingSpeed > 2
                && Mathf.Abs(Vector3.Dot(contact.relativeVelocity, forward)) < 2.5f)) return;
            float compression = Mathf.Abs(Vector3.Dot(contact.impulse, forward)) / body.mass;
            float release = Mathf.Min(.30f, Mathf.Min(.75f * compression, followingSpeed - leadSpeed + .26f));
            if (!(release > .001f)) return;

            if (!Releases.TryGetValue(body, out var queued) || release * release > queued.sqrMagnitude)
                Releases[body] = forward * release;
        }

        private static Vector3 Horizontal(Vector3 forward)
        {
            forward.y = 0;
            return forward.normalized;
        }
    }
}
