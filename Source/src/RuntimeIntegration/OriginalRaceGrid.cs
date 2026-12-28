using System;
using System.Collections.Generic;
using System.Linq;
using CircuitSuperExpand.TrackFormat;
using CircuitSuperstars;
using CircuitSuperstars.TrackData;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CircuitSuperExpand.RuntimeIntegration
{
    public sealed partial class CatalogueExperimentPlugin
    {
        [HarmonyPatch(typeof(TrackBootstrapper), "Start")]
        private static class OriginalGridBootstrap
        {
            private static bool Prefix(TrackBootstrapper __instance)
            {
                var state = GameStateManager.Instance;
                if (state == null || !OriginalRaceGrid.Supports(state.ActiveTrackDescriptorID) ||
                    !LargeField(state.ChosenRaceScenario)) return true;
                try
                {
                    if (!fieldPatchesReady || WindowsTestGuard.VerifiedStandaloneProvider == null ||
                        !(OriginalRaceGrid.NetworkSession || IsVerifiedLocalCircuitSession()))
                        throw new InvalidOperationException("Expanded grid requires a verified standalone race.");
                    ValidateExpansionField(state.ChosenRaceScenario);
                    OriginalRaceGrid.Install(__instance.gameObject.scene, state.ActiveTrackDescriptorID, state.ActiveTrackPathIndex);
                    return true;
                }
                catch (Exception error)
                {
                    instance.Logger.LogError(state.ActiveTrackDescriptorID + " grid unavailable. Leaving the race before spawning: " + error);
                    state.FlowToFrontEndOffline();
                    return false;
                }
            }
        }
    }

    // Keep the native path, timing, AI, pit splines, cameras and recovery. Only the
    // selected scene's starting markers and brackets change, before native initialization.
    internal sealed class OriginalRaceGrid : MonoBehaviour
    {
        // Only race venues. Do not offer extra drivers in solo challenges, test
        // scenes, or an unrelated package that uses Dirt Oval as its bootstrap.
        private static readonly Dictionary<string, int> layouts = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            { "buffalo-track", 3 }, { "copperwood-track", 4 }, { "dirt-oval-track", 1 },
            { "rivazza-track", 1 }, { "grand-canyon-track", 2 }, { "lost-lagoons-track", 1 },
            { "magdalena-track", 2 }, { "maple-ridge-track", 2 }, { "oval1-track", 1 },
            { "rennvoort-track", 2 }, { "siena-track", 2 }, { "speedopolis-track", 1 },
            { "sugar-hill-track", 2 }, { "sunny-side-track", 1 }, { "thunder-valley-track", 4 },
            { "tilksport-track", 5 }, { "whistlevalley-track", 2 }
        };

        internal static bool Supports(string id, int index = 0) =>
            id != null && layouts.TryGetValue(id, out var count) && index >= 0 && index < count;

        internal static bool NetworkSession => PrivateTrackCapability.IsNativeSetup ||
            Application.isBatchMode &&
            WindowsTestGuard.VerifiedStandaloneProvider?.GetProperty("IsOriginalGridProbe")?.GetValue(null) is bool probe && probe;

        private static OriginalRaceGrid current;
        private VehicleMarkerList list;
        private Transform[] original, starts;
        private MeshRenderer[] originalPaint;
        private Mesh mesh;
        private Material material;
        private int pathIndex;
        private string track;
        private int groundMask;

        internal static bool Active => current != null && current.list != null &&
            ReferenceEquals(current.list.markers, current.starts);

        internal static void Install(Scene scene, string id, int index)
        {
            if (Active && current.gameObject.scene == scene && current.track == id && current.pathIndex == index) return;
            if (Active || !Supports(id, index)) throw new InvalidOperationException("Unexpected original layout.");
            var roots = scene.GetRootGameObjects();
            var routes = roots.SelectMany(r => r.GetComponentsInChildren<TrackRoutes>(true)).Single();
            var descriptor = TrackDescriptors.All.Single(t => t != null && t.name == id);
            var path = routes.paths[index];
            var markers = path.extraPathData.vehicleSpawnMarkerList;
            bool pits = path.pitLane.mode != TrackRoutes.PathPitLaneMode.Disabled;
            if (path.id != descriptor.namedPaths[index].pathID || pits != descriptor.namedPaths[index].hasPitLane ||
                markers == null || markers.markers.Length != ExpansionStartingGrid.Standard || markers.markers.Any(t => t == null))
                throw new InvalidOperationException("The original race descriptor or starting layout changed.");
            if (pits)
            {
                // Match DynamicTrackData's override, default and scene lookup. A
                // reverse path changes order at initialization, never bay count.
                var boxes = path.pitLane.mode == TrackRoutes.PathPitLaneMode.Override
                    ? path.pitLane.overridePitCrewSpawnMarkerList : routes.pitCrewSpawnMarkerList;
                if (boxes == null)
                    boxes = roots.SelectMany(r => r.GetComponentsInChildren<PitCrewSpawnMarkerList>())
                        .FirstOrDefault();
                if (boxes == null || boxes.markers.Length != ExpansionStartingGrid.Standard ||
                    boxes.markers.Any(t => t == null || boxes.markers.Any(u => u != null && u != t &&
                        (t.position - u.position).sqrMagnitude < 16f)) || boxes.markers.Distinct().Count() != 12)
                    throw new InvalidOperationException("Expected twelve separate service bays.");
            }
            Physics.SyncTransforms();
            var root = new GameObject("CSE original race grid");
            root.transform.SetParent(markers.transform, true);
            var grid = root.AddComponent<OriginalRaceGrid>();
            grid.list = markers;
            grid.original = markers.markers;
            grid.track = id;
            grid.pathIndex = index;
            try
            {
                grid.Build(roots, routes);
                if (grid.originalPaint != null)
                    foreach (var renderer in grid.originalPaint) renderer.enabled = false;
                markers.markers = grid.starts;
                current = grid;
                FeatureLog.Source.LogInfo(id + " " + path.id + " ready: 24 grid positions, " +
                    (pits ? "12 shared boxes" : "native pit-free race") + "; scene=" + scene.name +
                    "; mode=" + (PrivateTrackCapability.PhysicsOnly ? "headless" : NetworkSession ? "online" : "local"));
            }
            catch
            {
                Destroy(root);
                throw;
            }
        }

        private static Vector3 Flat(Vector3 v) => new Vector3(v.x, 0, v.z);

        // Follow each staggered file independently. Short tracks start on bends,
        // so the measured distance and heading on the inside differ from the outside.
        private void Sample(int column, int step, float distance, out Vector3 position, out Quaternion facing)
        {
            Transform a = original[column];
            Vector3 direction = Flat(a.forward).normalized;
            if (distance <= 0)
            {
                position = a.position - distance * direction;
                facing = Quaternion.LookRotation(direction);
                return;
            }
            for (int j = column + step; j < original.Length; j += step)
            {
                Transform b = original[j];
                float length = Flat(b.position - a.position).magnitude;
                if (length < 5f) throw new InvalidOperationException("Degenerate original start row.");
                if (distance <= length)
                {
                    // Cubic Hermite interpolation through the factory start poses.
                    float t = distance / length, u = 1 - t;
                    Vector3 start = -Flat(a.forward).normalized * length, end = -Flat(b.forward).normalized * length;
                    position = Vector3.Lerp(a.position, b.position, t*t*(3-2*t)) + u*t*(u*start-t*end);
                    var tangent = 6*t*u*(b.position-a.position) + u*(1-3*t)*start + t*(3*t-2)*end;
                    facing = Quaternion.LookRotation(-Flat(tangent));
                    return;
                }
                distance -= length;
                a = b;
            }
            if (distance > 5f) throw new InvalidOperationException("Insufficient start row length.");
            facing = Quaternion.LookRotation(Flat(a.forward));
            position = a.position - distance * (facing * Vector3.forward);
        }

        private void Build(GameObject[] roots, TrackRoutes routes)
        {
            int columns = track == "buffalo-track" || track == "siena-track" || track == "lost-lagoons-track" ? 3 : 2;
            float pitch = track == "lost-lagoons-track" ? 7f : columns == 3 ? 7.35f : track == "dirt-oval-track" ? 5.25f :
                track == "rivazza-track" ? 6f : 6.5f;
            groundMask = LayerMask.GetMask("Ground");
            starts = new Transform[ExpansionStartingGrid.Maximum];
            for (int i = 0; i < starts.Length; ++i)
            {
                int col = i % columns;
                float gap = Vector3.Dot(original[0].position - original[col].position, Flat(original[0].forward).normalized);
                Sample(col, columns, i * pitch / columns - gap, out var point, out var facing);
                var center = Surface(point);
                foreach (float side in new[] { -1.25f, 1.25f })
                    foreach (float end in new[] { -2f, 2f })
                        Surface(center + facing * new Vector3(side, 0, end));
                if (Physics.CheckBox(center + Vector3.up * .65f, new Vector3(1.25f, .6f, 2f),
                    facing, LayerMask.GetMask("Static Environment"), QueryTriggerInteraction.Ignore) ||
                    starts.Any(t => t != null && Overlaps(t, center, facing)))
                    throw new InvalidOperationException("Obstructed grid slot " + (i + 1) + " at " + center);
                var slot = new GameObject("Grid " + (i + 1)).transform;
                slot.SetParent(transform, false);
                slot.SetPositionAndRotation(center + Vector3.up * .06f, facing);
                starts[i] = slot;
            }
            if (PrivateTrackCapability.PhysicsOnly) return;
            if (track != "dirt-oval-track" && track != "lost-lagoons-track")
                originalPaint = FindPaint(roots, routes);
            Paint();
        }

        // Separating axes for two full 2.5 x 4 m car envelopes on a bend.
        private static bool Overlaps(Transform a, Vector3 center, Quaternion facing)
        {
            var delta = Flat(a.position - center);
            var right = facing * Vector3.right;
            var forward = facing * Vector3.forward;
            foreach (var axis in new[] { a.right, a.forward, right, forward })
                if (Mathf.Abs(Vector3.Dot(axis, delta)) >
                    1.25f * (Mathf.Abs(Vector3.Dot(axis, a.right)) + Mathf.Abs(Vector3.Dot(axis, right))) +
                    2f * (Mathf.Abs(Vector3.Dot(axis, a.forward)) + Mathf.Abs(Vector3.Dot(axis, forward)))) return false;
            return true;
        }

        private Vector3 Surface(Vector3 point)
        {
            if (!Physics.Raycast(point + Vector3.up * 3f, Vector3.down, out var hit, 6f, groundMask,
                QueryTriggerInteraction.Ignore) || hit.normal.y < .92f || hit.collider.gameObject.scene != gameObject.scene)
                throw new InvalidOperationException("Grid leaves the road at " + point);
            return hit.point;
        }

        private MeshRenderer[] FindPaint(GameObject[] roots, TrackRoutes routes)
        {
            // Some paths share paint, others have coincident brackets in inactive
            // layout groups. Match by pose and group without hiding the finish line.
            var groups = routes.paths.SelectMany(p => p.objects).Where(o => o != null).Distinct().ToArray();
            var active = routes.paths[pathIndex].objects;
            var candidates = roots.SelectMany(o => o.GetComponentsInChildren<MeshRenderer>(true))
                .Where(r => r.enabled && (r.name.StartsWith("_Instance", StringComparison.Ordinal) ||
                    r.name.StartsWith("Grid Slot", StringComparison.Ordinal)) &&
                    !groups.Any(g => !active.Contains(g) && r.transform.IsChildOf(g.transform))).ToArray();
            var paint = new HashSet<MeshRenderer>();
            foreach (var marker in original)
            {
                var target = marker.position + marker.forward * ExpansionStartingGrid.PaintCenterAheadOfCar;
                var bracket = candidates.Where(r => Flat(r.transform.position - target).sqrMagnitude < .25f)
                    .OrderBy(r => Flat(r.transform.position - target).sqrMagnitude).FirstOrDefault();
                if (bracket == null || !paint.Add(bracket))
                    throw new InvalidOperationException("Missing original grid bracket near " + target);
            }
            return paint.ToArray();
        }

        private void Paint()
        {
            var vertices = new List<Vector3>();
            var triangles = new List<int>();
            foreach (var slot in starts)
            {
                void Corner(float x, float z)
                {
                    var world = slot.position + slot.rotation * new Vector3(x, 0, z);
                    vertices.Add(transform.InverseTransformPoint(Surface(world) + Vector3.up * .025f));
                }
                void Stripe(float left, float right, float rear, float front)
                {
                    int n = vertices.Count;
                    Corner(left, rear); Corner(left, front); Corner(right, front); Corner(right, rear);
                    triangles.AddRange(new[] { n, n+1, n+2, n, n+2, n+3 });
                }
                const float mid = ExpansionStartingGrid.PaintCenterAheadOfCar;
                Stripe(-1.47f, 1.47f, mid + .27f, mid + .42f);
                Stripe(-1.47f, -1.32f, mid - .42f, mid + .27f);
                Stripe(1.32f, 1.47f, mid - .42f, mid + .27f);
            }
            mesh = new Mesh { name = "Expanded grid brackets" };
            mesh.SetVertices(vertices);
            mesh.SetTriangles(triangles, 0);
            mesh.RecalculateNormals();
            var shader = Shader.Find("Universal Render Pipeline/Unlit") ?? Shader.Find("Universal Render Pipeline/Lit");
            material = new Material(shader) { color = new Color(.94f, .94f, .91f) };
            gameObject.AddComponent<MeshFilter>().sharedMesh = mesh;
            var renderer = gameObject.AddComponent<MeshRenderer>();
            renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            renderer.sharedMaterial = material;
        }

        private void OnDestroy()
        {
            if (ReferenceEquals(current, this))
            {
                current = null;
                if (list != null && ReferenceEquals(list.markers, starts)) list.markers = original;
                if (originalPaint != null)
                    foreach (var renderer in originalPaint) if (renderer != null) renderer.enabled = true;
            }
            if (mesh != null) Destroy(mesh);
            if (material != null) Destroy(material);
        }
    }
}
