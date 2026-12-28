using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using CircuitSuperExpand.TrackFormat;
using CircuitSuperstars;
using HarmonyLib;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // Scene-owned registration for package circuits. Online has extra room
    // around the same paint on the visible and authoritative copies.
    public sealed class PackagePitServiceArea : MonoBehaviour
    {
        private const float OnlineMargin = 1.25f;
        private static readonly Dictionary<int, PackagePitServiceArea> scenes = new Dictionary<int, PackagePitServiceArea>();
        private static readonly ConditionalWeakTable<PitCrew, Area> areas = new ConditionalWeakTable<PitCrew, Area>();
        private static ulong physicsStep;
        internal bool Online { private get; set; }
        internal Action<PitCrew> CrewSpawned { private get; set; }

        private sealed class Area
        {
            internal Matrix4x4 inverse;
            internal Vector2 center;
            internal float width, height;
            internal PackagePitServiceTrigger onlineTrigger;
            internal ulong lastServiceStep;
        }
        private void OnEnable() { scenes[gameObject.scene.handle] = this; }
        private void OnDisable()
        {
            PackagePitServiceArea owner;
            if (scenes.TryGetValue(gameObject.scene.handle, out owner) && ReferenceEquals(owner, this))
                scenes.Remove(gameObject.scene.handle);
        }
        internal static void Install(Harmony harmony)
        {
            harmony.Patch(AccessTools.DeclaredMethod(typeof(PitCrew), "Start"),
                prefix: new HarmonyMethod(typeof(PackagePitServiceArea), nameof(Capture)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(PitCrew), "AttendVehicle"),
                transpiler: new HarmonyMethod(typeof(PackagePitServiceArea), nameof(Transpile)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(CSup_PhysicsUpdate), "ExecuteInternal"),
                prefix: new HarmonyMethod(typeof(PackagePitServiceArea), nameof(BeginPhysicsStep)));
            PackagePitServiceTrigger.Install(harmony);
        }
        private static PackagePitServiceArea ActiveOwner(PitCrew crew)
        {
            return crew != null && scenes.TryGetValue(crew.gameObject.scene.handle, out var owner)
                && owner != null && owner.isActiveAndEnabled ? owner : null;
        }
        internal static PackagePitServiceTrigger OnlineTrigger(PitCrew crew)
        {
            return ActiveOwner(crew) != null && areas.TryGetValue(crew, out var area) ? area.onlineTrigger : null;
        }
        private static void Capture(PitCrew __instance)
        {
            var owner = ActiveOwner(__instance);
            if (owner == null || areas.TryGetValue(__instance, out _)) return;
            owner.CrewSpawned?.Invoke(__instance);
            if (!ReadFootprint(__instance, out var matrix, out var center, out var width, out var height)) return;
            var trigger = __instance.GetComponent<SphereCollider>();
            var area = new Area { inverse = matrix.inverse, width = width, height = height, center = center };
            if (trigger != null)
            {
                trigger.radius = CoverCorners(matrix, center, width, height, trigger.center, trigger.radius);
                if (owner.Online && __instance.minimumDistance > 0)
                {
                    // Margin is measured in the world, including scaled gizmos.
                    var world = __instance.transform.localToWorldMatrix * matrix;
                    area.width += 2 * OnlineMargin / world.MultiplyVector(new Vector3(1, 0, 0)).magnitude;
                    area.height += 2 * OnlineMargin / world.MultiplyVector(new Vector3(0, 1, 0)).magnitude;
                    // AttendVehicle continues service until minimumDistance + 0.5.
                    float exitScale = 1 + .5f / __instance.minimumDistance;
                    var radius = CoverCorners(matrix, center, area.width * exitScale, area.height * exitScale,
                        trigger.center, trigger.radius);
                    area.onlineTrigger = PackagePitServiceTrigger.Create(__instance, trigger, radius);
                }
            }
            areas.Add(__instance, area);
        }
        private static float CoverCorners(Matrix4x4 matrix, Vector2 center, float width, float height,
            Vector3 sphereCenter, float radius)
        {
            foreach (float x in new[] { -.5f, .5f }) foreach (float y in new[] { -.5f, .5f })
            {
                var corner = matrix.MultiplyPoint3x4(new Vector3(center.x + width * x, center.y + height * y, 0));
                radius = Mathf.Max(radius, Vector3.Distance(corner, sphereCenter));
            }
            return radius;
        }
        // Read-only, shared by the native service adapter and persistent paint.
        // It works while the native gizmo is hidden and never activates service.
        internal static bool ReadFootprint(PitCrew crew,out Matrix4x4 matrix,out Vector2 center,out float width,out float height)
        {
            matrix=Matrix4x4.identity;center=Vector2.zero;width=height=0;
            if(crew==null)return false;
            var gizmo = crew.pitcrewGizmo;
            if (gizmo == null || gizmo.areaHighlight == null) return false;
            var rectangle = gizmo.areaHighlight;
            if (rectangle.Width <= 0 || rectangle.Height <= 0) return false;
            var node = rectangle.transform;
            int depth = 0;
            while (node != null && node != crew.transform && depth++ < 32)
            {
                // The native area pulses between scales. Service uses its
                // unpulsed painted footprint on headless and visible peers.
                var scale = node == gizmo.area ? Vector3.one : node.localScale;
                matrix = Matrix4x4.TRS(node.localPosition, node.localRotation, scale) * matrix;
                node = node.parent;
            }
            if (node != crew.transform || Mathf.Abs(matrix.determinant) < .000001f) return false;
            width=rectangle.Width;height=rectangle.Height;
            center = rectangle.Pivot == Shapes.RectPivot.Center ? Vector2.zero : new Vector2(width * .5f, height * .5f);
            return true;
        }
        public static float ServiceDistance(Vector2 nativeCenter, Vector2 nativePosition, PitCrew crew)
        {
            // Each driver retains a native stop target. Queue service, never move that
            // target behind the box where the AI could miss it on release.
            if (CatalogueExperimentPlugin.UsesSharedRaceBoxes && crew != null && crew.automobile != null
                && PitManager.Instance != null)
            {
                foreach (var pair in PitManager.Instance.PitCrewsByRacingTeamID)
                {
                    var other = pair.Value;
                    if (other == null || other == crew || other.pitBoxIndex != crew.pitBoxIndex ||
                        other.automobile == null || !other.isActiveAndEnabled || other.gameObject.scene != crew.gameObject.scene) continue;
                    // Filtering foreign triggers also removed native pit ghosting.
                    // Restore it without applying the other crew's slowdown or jack callbacks.
                    if (GhostingManager.Instance != null)
                        GhostingManager.Instance.GhostForDuration(crew.automobile.gameObject, .1f);
                    if (CatalogueExperimentPlugin.IsChampionship && other.PitcrewState == PitCrew.PitCrewState.attending)
                        return float.PositiveInfinity;
                }
            }
            var owner = ActiveOwner(crew);
            if (owner == null || crew.automobile == null || !TryGetArea(crew, out var area))
                return Vector2.Distance(nativeCenter, nativePosition);
            var car = crew.automobile;
            var body = car.cachedRigidbody;
            return FootprintDistance(crew, area, owner.Online && body != null ? body.position : car.cachedTransform.position);
        }

        internal static bool OccupiesBox(PitCrew crew, Vector3 position, float distanceSquared)
        {
            if (ActiveOwner(crew) != null && TryGetArea(crew, out var area))
                return FootprintDistance(crew, area, position) < crew.minimumDistance;
            return distanceSquared < crew.minimumDistance * crew.minimumDistance;
        }

        private static bool TryGetArea(PitCrew crew, out Area area)
        {
            if (areas.TryGetValue(crew, out area)) return true;
            Capture(crew);
            return areas.TryGetValue(crew, out area);
        }

        private static float FootprintDistance(PitCrew crew, Area area, Vector3 position)
        {
            var point = area.inverse.MultiplyPoint3x4(crew.transform.InverseTransformPoint(position));
            return PitServiceAreaRules.Distance(point.x - area.center.x, point.y - area.center.y, area.width, area.height, crew.minimumDistance);
        }

        private static void BeginPhysicsStep() { physicsStep = unchecked(physicsStep + 1); }

        private static float ServiceStep(PitCrew crew)
        {
            var owner = ActiveOwner(crew);
            if (owner == null || !owner.Online || !CSup_PhysicsUpdate.IsExecuting || !TryGetArea(crew, out var area))
                return Time.deltaTime;
            if (area.lastServiceStep == physicsStep) return 0f;
            area.lastServiceStep = physicsStep;
            HoldStoppedCar(crew, area);
            // The dedicated server manually simulates this fixed step. A
            // render-frame delta makes pit service depend on the server's FPS.
            return .02f;
        }

        private static void HoldStoppedCar(PitCrew crew, Area area)
        {
            var car = crew.automobile;
            if (car == null || car.RacingTeamId != crew.racingTeamID || car.playerInput == null) return;
            var input = car.playerInput;
            if (!(input.Throttle <= .05f && input.Brake <= .05f) || input.Respawn) return;
            if (!car.IsAnyWheelGrounded && crew.PitcrewState != PitCrew.PitCrewState.attending) return;
            var body = car.cachedRigidbody;
            if (body == null || body.isKinematic) return;

            float maximumSpeed = crew.vehicleStopSpeed;
            var velocity = body.velocity;
            float planarSpeedSquared = velocity.x * velocity.x + velocity.z * velocity.z;
            if (!(maximumSpeed > 0f && planarSpeedSquared < maximumSpeed * maximumSpeed
                && Mathf.Abs(car.AverageWheelForwardSpeed) < maximumSpeed
                && FootprintDistance(crew, area, body.position) < crew.minimumDistance)) return;
            // The native crew zeros velocity only when attendance starts.
            // Hold a near-rest car against idle creep while it waits or is
            // serviced. Preserve height/jack travel and release on pedal input.
            body.velocity = new Vector3(0, velocity.y, 0);
        }

        private static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions)
        {
            int geometry = 0, clock = 0;
            var distance = AccessTools.Method(typeof(Vector2), "Distance");
            var delta = AccessTools.PropertyGetter(typeof(Time), "deltaTime");
            foreach (var code in instructions)
            {
                string replacement = null;
                if (code.Calls(distance)) { geometry++; replacement = nameof(ServiceDistance); }
                if (code.Calls(delta)) { clock++; replacement = nameof(ServiceStep); }
                if (replacement != null)
                {
                    // Copy branch/exception metadata onto the newly first
                    // instruction without exposing framework-specific Label.
                    var load = new CodeInstruction(code) { opcode = OpCodes.Ldarg_0, operand = null };
                    yield return load;
                    yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(PackagePitServiceArea), replacement));
                    continue;
                }
                yield return code;
            }
            if (geometry != 1 || clock != 1) throw new InvalidOperationException("Unexpected native pit service distance or clock layout.");
        }
    }
}
