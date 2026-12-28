using System;
using System.Collections.Generic;
using System.IO;
using CircuitSuperExpand.NativeAssets;
using CircuitSuperExpand.TrackFormat;
using Newtonsoft.Json;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // Built once while the scene is inactive. No per-frame scripts or edits to the driving package.
    internal sealed partial class ExteriorScenery
    {
#pragma warning disable 0649 // Embedded, reviewed per-layout placements read by Json.NET.
        [Serializable] private sealed class Plan { public string layout; public District[] groups; }
        [Serializable] private sealed class District { public string title; public Dressing[] items; }
        [Serializable] private sealed class Dressing
        {
            public string kind, tint;
            public float x, z, yaw, w, h, d, up;
            public int style;
            public bool beginSection;
        }
#pragma warning restore 0649

        private static string Read(string id)
        {
            using (var input = typeof(ExteriorScenery).Assembly.GetManifestResourceStream(
                "CircuitSuperExpand.Exterior." + id + ".json"))
            {
                if (input == null) return null;
                using (var reader = new StreamReader(input)) return reader.ReadToEnd();
            }
        }

        internal static void Attach(string id, TrackData track, Transform parent, int layer, Shader shader, Action<Object> own)
        {
            GameObject root = null;
            try
            {
                string json = Read(id);
                if (json == null) return;
                // The standalone player can return a layout but no nested arrays for
                // plugin-defined DTOs read by JsonUtility. Use the track library reader.
                var plan = JsonConvert.DeserializeObject<Plan>(json);
                if (plan == null || string.IsNullOrEmpty(plan.layout) || plan.groups == null || plan.groups.Length == 0)
                    throw new InvalidDataException("Missing exterior layout or districts.");
                if (plan.layout != TrackLayoutIdentity.Compute(track))
                {
                    Debug.LogWarning("Circuit exterior skipped for " + id + " because the driving layout changed.");
                    return;
                }
                int count = 0;
                foreach (var group in plan.groups)
                {
                    if (group == null || group.items == null || group.items.Length == 0)
                        throw new InvalidDataException("Empty exterior district after " + count + " placements.");
                    count += group.items.Length;
                }
                root = new GameObject("Circuit exterior") { layer = layer };
                root.transform.SetParent(parent, false);
                root.transform.localPosition = Vector3.up * KerbRampBuilder.RunoffHeight;
                new ExteriorScenery(root.transform, shader, own).Build(plan);
                if (root.transform.childCount == 0) throw new InvalidDataException("No exterior meshes built.");
                Debug.Log("Circuit exterior loaded for " + id + " with " + plan.groups.Length +
                    " districts and " + count + " placements.");
            }
            catch (Exception error)
            {
                // A visual asset must never prevent an otherwise valid track from loading.
                if (root != null) { root.SetActive(false); Object.Destroy(root); }
                Debug.LogWarning("Circuit exterior unavailable for " + id + ": " + error);
            }
        }

        private readonly Transform site;
        private readonly Action<Object> own;
        private readonly Material paint;
        private Material timber;
        private const int VertexLimit = 64000;
        private readonly Dictionary<string, Model> models = new Dictionary<string, Model>(StringComparer.Ordinal);
        private readonly Dictionary<Material, Batch> batches = new Dictionary<Material, Batch>();

        private ExteriorScenery(Transform site, Shader shader, Action<Object> own)
        {
            this.site = site;
            this.own = own;
            paint = new Material(shader) { name = "Exterior colours" };
            own(paint);
            paint.SetColor("_BaseColor", Color.white);
            paint.SetFloat("_Smoothness", .075f);
        }

        private void Build(Plan plan)
        {
            try
            {
                foreach (var group in plan.groups)
                {
                    foreach (var item in group.items) Place(item);
                    // Keep each group independently culled. Never batch across the whole lap.
                    EndSection();
                }
                FinishPalette();
            }
            finally
            {
                foreach (var model in models.Values) Object.Destroy(model.template);
            }
        }

        private void EndSection()
        {
            FlushShapes();
            foreach (var pair in batches)
                if (pair.Value.entries.Count != 0) FlushModels(pair.Key, pair.Value);
        }

        private void Draw(Mesh mesh, Material material, bool casts, string label)
        {
            var obj = new GameObject(label) { layer = site.gameObject.layer };
            obj.transform.SetParent(site, false);
            obj.AddComponent<MeshFilter>().sharedMesh = mesh;
            var renderer = obj.AddComponent<MeshRenderer>();
            renderer.sharedMaterial = material;
            if (!casts) renderer.shadowCastingMode = ShadowCastingMode.Off;
        }

        private sealed class Part
        {
            public Mesh mesh;
            public Matrix4x4 transform;
            public Material material;
        }
        private sealed class Model
        {
            public GameObject template;
            public bool merge;
            public readonly List<Part> parts = new List<Part>();
        }
        private sealed class Batch
        {
            public int vertices;
            public bool casts;
            public readonly List<CombineInstance> entries = new List<CombineInstance>();
        }

        // Never instantiate a source prefab. NativePropVisuals copies only mesh and material
        // references into an inactive, unit-sized template with an identity world transform.
        private Model Prototype(string kind)
        {
            if (models.TryGetValue(kind, out var cached)) return cached;
            var definition = NativePropCatalog.Find(kind);
            if (definition == null) throw new InvalidDataException(kind);
            var template = new GameObject(kind) { layer = site.gameObject.layer };
            template.SetActive(false);
            var model = new Model { template = template, merge = !definition.parkedCar };
            models.Add(kind, model);
            NativePropVisuals.Create(definition, template.transform, new Point3(1, 1, 1));
            // These two recovered models have a plain grey placeholder. Only change
            // our own visual copies and never modify a shared original material.
            if (kind == "native-recovered-view-tower-wood" || kind == "native-recovered-park-bench-1")
            {
                if (timber == null)
                {
                    timber = new Material(paint.shader) { name = "Exterior timber" };
                    own(timber);
                    timber.SetColor("_BaseColor", new Color32(159, 101, 67, 255));
                    timber.SetFloat("_Smoothness", .12f);
                }
                foreach (var renderer in template.GetComponentsInChildren<MeshRenderer>(true))
                    renderer.sharedMaterial = timber;
            }
            foreach (var t in template.GetComponentsInChildren<Transform>(true))
                t.gameObject.layer = site.gameObject.layer;
            foreach (var filter in template.GetComponentsInChildren<MeshFilter>(true))
            {
                var mesh = filter.sharedMesh;
                var material = filter.GetComponent<MeshRenderer>().sharedMaterial;
                model.merge &= mesh.isReadable && mesh.subMeshCount == 1 && mesh.vertexCount <= VertexLimit;
                model.parts.Add(new Part { mesh = mesh, material = material, transform = filter.transform.localToWorldMatrix });
            }
            return model;
        }

        private void Native(Dressing item)
        {
            var model = Prototype(item.kind);
            var pos = P(item.x, item.up + item.h * .5f, item.z);
            var size = P(item.w, item.h, item.d);
            var pose = Matrix4x4.TRS(pos, orient, size);
            foreach (var part in model.parts)
            {
                var matrix = pose * part.transform;
                if (!model.merge) continue;
                if (!batches.TryGetValue(part.material, out var batch))
                    batches.Add(part.material, batch = new Batch());
                if (batch.vertices + part.mesh.vertexCount > VertexLimit)
                    FlushModels(part.material, batch);
                batch.entries.Add(new CombineInstance { mesh = part.mesh, transform = matrix });
                batch.vertices += part.mesh.vertexCount;
                batch.casts |= item.h >= .8f;
            }
            if (model.merge) return;
            // Non-readable models share their original GPU buffers and cull individually.
            var clone = Object.Instantiate(model.template, site, false);
            clone.transform.localPosition = pos;
            clone.transform.localRotation = orient;
            clone.transform.localScale = size;
            clone.SetActive(true);
        }

        private void FlushModels(Material material, Batch batch)
        {
            var mesh = new Mesh { name = "Exterior models" };
            own(mesh);
            mesh.CombineMeshes(batch.entries.ToArray(), true, true);
            mesh.UploadMeshData(true);
            Draw(mesh, material, batch.casts, "Exterior models");
            batch.entries.Clear();
            batch.vertices = 0;
            batch.casts = false;
        }
    }
}
