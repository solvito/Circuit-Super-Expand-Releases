using System;
using CircuitSuperstars;
using HarmonyLib;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // The larger trigger forwards the assigned car's callbacks. The original
    // trigger still handles other cars, and its radius still controls slowdown.
    internal sealed class PackagePitServiceTrigger : MonoBehaviour
    {
        private static Action<PitCrew, Collider> enter, stay, exit;
        private PitCrew crew;
        private bool forwarding;

        internal static void Install(Harmony harmony)
        {
            enter = PatchTrigger(harmony, nameof(OnTriggerEnter));
            stay = PatchTrigger(harmony, nameof(OnTriggerStay));
            exit = PatchTrigger(harmony, nameof(OnTriggerExit));
        }

        private static Action<PitCrew, Collider> PatchTrigger(Harmony harmony, string name)
        {
            var method = AccessTools.DeclaredMethod(typeof(PitCrew), name);
            harmony.Patch(method, prefix: new HarmonyMethod(typeof(PackagePitServiceTrigger), nameof(AllowNativeTrigger)));
            return (Action<PitCrew, Collider>)Delegate.CreateDelegate(typeof(Action<PitCrew, Collider>), method);
        }

        internal static PackagePitServiceTrigger Create(PitCrew crew, SphereCollider original, float radius)
        {
            var obj = new GameObject("Online pit service detection") { layer = crew.gameObject.layer };
            obj.transform.SetParent(crew.transform, false);
            var trigger = obj.AddComponent<SphereCollider>();
            trigger.center = original.center;
            trigger.radius = radius;
            trigger.isTrigger = true;
            var relay = obj.AddComponent<PackagePitServiceTrigger>();
            relay.crew = crew;
            return relay;
        }

        private static bool AllowNativeTrigger(PitCrew __instance, Collider __0)
        {
            // Overlapping crews must never reset the other car's jack positions
            // on exit, or interfere with its ongoing service on a stay.
            if (CatalogueExperimentPlugin.UsesSharedRaceBoxes)
            {
                var id = __0.GetComponentInParent<RacingTeamIDComponent>();
                if (id == null || id.RacingTeamId != __instance.racingTeamID) return false;
            }
            var relay = PackagePitServiceArea.OnlineTrigger(__instance);
            return relay == null || relay.forwarding || !relay.IsAssignedCar(__0);
        }

        private bool IsAssignedCar(Collider other)
        {
            var team = other.GetComponentInParent<RacingTeamIDComponent>();
            return team != null && team.RacingTeamId == crew.racingTeamID;
        }

        private void OnTriggerEnter(Collider other) { Forward(enter, other); }
        private void OnTriggerStay(Collider other)
        {
            // Native lane entry registers the car with its crew before service.
            if (crew != null && crew.automobile != null) Forward(stay, other);
        }
        private void OnTriggerExit(Collider other) { Forward(exit, other); }

        private void Forward(Action<PitCrew, Collider> callback, Collider other)
        {
            if (crew == null || !crew.isActiveAndEnabled || PackagePitServiceArea.OnlineTrigger(crew) != this
                || !IsAssignedCar(other)) return;
            forwarding = true;
            try { callback(crew, other); }
            finally { forwarding = false; }
        }
    }
}
