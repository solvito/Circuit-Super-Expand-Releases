using System;
using System.Collections.Generic;
using CircuitSuperstars;
using HarmonyLib;
using Contact = CircuitSuperstars.VehicleCollisionManager.NewVehicleCollision;
using Vehicle = CircuitSuperstars.VehicleCollisionManager.IColliderVehicle;
using Sustained = CircuitSuperstars.VehicleCollisionManager.SustainedVehicleCollision;
using Pair = CircuitSuperstars.UnorderedPair<CircuitSuperstars.VehicleCollisionManager.IColliderVehicle>;

namespace CircuitSuperExpand.StandaloneRuntime
{
    // The pinned manager runs on the main physics thread in local races and
    // on both Online peers. Only the event bookkeeping is affected here.
    internal static class VehicleContactFixes
    {
        private static readonly List<Pair> Expired = new List<Pair>();
        private static Action<VehicleCollisionManager, float, Contact> single;
        private static Action<VehicleCollisionManager, float, Contact, Contact> paired;

        internal static void Install(Harmony harmony)
        {
            var manager = typeof(VehicleCollisionManager);
            single = (Action<VehicleCollisionManager, float, Contact>)Delegate.CreateDelegate(
                typeof(Action<VehicleCollisionManager, float, Contact>), AccessTools.DeclaredMethod(manager, "ProcessNewSoloCollision"));
            paired = (Action<VehicleCollisionManager, float, Contact, Contact>)Delegate.CreateDelegate(
                typeof(Action<VehicleCollisionManager, float, Contact, Contact>), AccessTools.DeclaredMethod(manager, "ProcessNewPairedCollision"));
            harmony.Patch(AccessTools.DeclaredMethod(manager, "ProcessNewCollisions"),
                prefix: new HarmonyMethod(typeof(VehicleContactFixes), nameof(Process)));
            harmony.Patch(AccessTools.DeclaredMethod(manager, "ProcessSustainedPairedCollisions"),
                prefix: new HarmonyMethod(typeof(VehicleContactFixes), nameof(Expire)));
        }

        internal static int Reciprocal(List<Contact> collisions, int index, int count)
        {
            var hit = collisions[index];
            if (hit.hitVehicle == null) return -1;
            for (int j = index + 1; j < count; j++)
            {
                var candidate = collisions[j];
                if (ReferenceEquals(candidate.sourceVehicle, hit.hitVehicle)
                    && ReferenceEquals(candidate.hitVehicle, hit.sourceVehicle)) return j;
            }
            return -1;
        }

        private static bool Process(VehicleCollisionManager __instance, List<Contact> ___newCollisions,
            float vehicleDamageCoefficient, float environmentDamageCoefficient)
        {
            var collisions = ___newCollisions;
            for (int i = 0, count = collisions.Count; i < count; i++)
            {
                var hit = collisions[i];
                if (hit.sourceVehicle == null || hit.hitCollider == null) continue;
                int j = Reciprocal(collisions, i, count);
                if (j < 0 || collisions[j].hitCollider == null)
                {
                    single(__instance, environmentDamageCoefficient, hit);
                    continue;
                }
                var other = collisions[j];
                collisions[j] = default(Contact);
                paired(__instance, vehicleDamageCoefficient, hit, other);
            }
            collisions.Clear();
            return false;
        }

        private static void Expire(Dictionary<Pair, Sustained> ___sustainedPairedCollisions,
            ulong ___physicsTickNumber, Action<Vehicle, Vehicle> ___OnVehicleSustainCollisionEnd)
        {
            if (___sustainedPairedCollisions.Count == 0) return;
            var systems = RacingSystemsConfig.Instance;
            int ghost = systems == null ? -1 : systems.ghostingLayer;
            Prune(___sustainedPairedCollisions, ___physicsTickNumber, ghost, ___OnVehicleSustainCollisionEnd);
        }

        internal static void Prune(Dictionary<Pair, Sustained> contacts, ulong tick, int ghost, Action<Vehicle, Vehicle> ended)
        {
            // PhysicsUpdate increments its counter before visiting the previous
            // solver step. A missed exit must not leave permanent uncertainty.
            ulong previous = unchecked(tick - 1);
            try
            {
                foreach (var pair in contacts)
                {
                    var contact = pair.Value;
                    if (contact.physicsTickNumber != previous || !Active(contact.sourceRigidbody, ghost)
                        || !Active(contact.hitRigidbody, ghost)) Expired.Add(pair.Key);
                }
                foreach (var pair in Expired)
                    if (contacts.Remove(pair)) ended?.Invoke(pair.first, pair.second);
            }
            finally { Expired.Clear(); }
        }

        private static bool Active(UnityEngine.Rigidbody body, int ghost)
        { return body != null && body.gameObject.activeInHierarchy && body.gameObject.layer != ghost; }
    }
}
