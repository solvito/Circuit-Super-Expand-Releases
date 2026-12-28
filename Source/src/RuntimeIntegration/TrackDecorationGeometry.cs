using System;
using System.Collections.Generic;
using System.Linq;
using CircuitSuperExpand.TrackFormat;
using CircuitSuperstars;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    public sealed partial class ProofSceneGeometry
    {
        // These are locally installed prefab keys, not exported models or materials.
        // The pinned gameobj bundle contains only Transform/MeshFilter/MeshRenderer
        // components for these selected variants (including shader-animated crowds).
        private sealed class DecorationSource
        {
            internal readonly string key, name;
            internal DecorationSource(string key, string name) { this.key = key; this.name = name; }
        }
        private static readonly DecorationSource pine = new DecorationSource("8a7fb754726f3ad4ba21a9e5253afb78", "Pine_A_NoCollider Variant");
        private static readonly DecorationSource birch = new DecorationSource("be1d76585323d074aa209e99a4ce4fbc", "Birch_Tree_A_NoCollider Variant");
        private static readonly DecorationSource pole = new DecorationSource("fabe2574771738f4ab4b18f5f9aeb93e", "Plastic_Pole_8");
        private static readonly DecorationSource[] spectators = {
            new DecorationSource("6d0b78fbaaf6fbe4fb948b607d9d661c", "Crowd_Female_Animated_1"),
            new DecorationSource("07228b54fc5e2654da4cd08eed103e6e", "Crowd_Male_Animated_2")
        };
        private readonly Dictionary<string, GameObject> decorationPrefabs = new Dictionary<string, GameObject>();
        private Material decorationPoleMaterial;
        private SlowdownBoundaryMarkers.Layout slowdownBoundaryLayout;

        private void BuildDecoration(PrimitivePlacement placement, int visualLayer)
        {
            if (placement.kind == "limit-post")
            {
                BuildLimitPostTrigger(placement);
                if(slowdownBoundaryLayout!=null)return;
            }
            var source = placement.kind == "tree-pine" ? pine
                : placement.kind == "tree-birch" ? birch
                : placement.kind == "limit-post" ? pole
                : spectators[StableVariant(placement.id, spectators.Length)];
            var prefab = DecorationPrefab(source);
            // The geometry root remains inactive until construction commits. In
            // addition, the selected prefab must be a pure visual hierarchy so
            // no native Awake, impact, respawn or network scripts can run here.
            var container = Child(placement.id + " - " + placement.kind, Root.transform);
            var visual = UnityEngine.Object.Instantiate(prefab, container.transform, false);
            visual.name = "Installed visual - " + source.name;
            visual.transform.localPosition = Vector3.zero;
            visual.transform.localRotation = Quaternion.identity;
            // The female crowd mesh faces local -Z; the male mesh faces +Z.
            // Authored spectator yaw always means the direction of the circuit.
            if (placement.kind == "spectator" && source.name == "Crowd_Female_Animated_1")
                visual.transform.localRotation = Quaternion.Euler(0,180,0);
            if (placement.kind == "limit-post")
                foreach (var renderer in visual.GetComponentsInChildren<MeshRenderer>(true))
                    renderer.sharedMaterial = DecorationPoleMaterial();
            if(placement.id.StartsWith("monza-venue-tree-",StringComparison.Ordinal))
                foreach(var renderer in visual.GetComponentsInChildren<MeshRenderer>(true))
                {
                    renderer.shadowCastingMode=UnityEngine.Rendering.ShadowCastingMode.Off;
                    renderer.receiveShadows=false;
                }
            foreach (var transform in visual.GetComponentsInChildren<Transform>(true))
            {
                transform.gameObject.layer = visualLayer;
                transform.gameObject.tag = "Untagged";
            }
            var bounds = DecorationBounds(visual, container.transform);
            if (bounds.size.x <= .001f || bounds.size.y <= .001f || bounds.size.z <= .001f)
                throw new InvalidOperationException("Installed decoration has empty visual bounds: " + source.name);
            var size = V(placement.size);
            var scale = new Vector3(size.x / bounds.size.x, size.y / bounds.size.y, size.z / bounds.size.z);
            visual.transform.localPosition = -bounds.center;
            container.transform.localScale = scale;
            container.transform.localPosition = FeaturePosition(placement);
            container.transform.localRotation = Quaternion.Euler(0, placement.yaw, 0);
        }

        private Material DecorationPoleMaterial()
        {
            if (decorationPoleMaterial != null) return decorationPoleMaterial;
            // Same pole mesh and red material as Copperwood/Rennvoort. The
            // source model prefab itself carries a generic grey editor material.
            const string address = "dba7c129796f5524e8b70ace1cb03d2a";
            foreach (var bundle in AssetBundle.GetAllLoadedAssetBundles())
                if (bundle.Contains(address))
                {
                    var material = bundle.LoadAsset<Material>(address);
                    if (material == null || material.name != "Plastic_Pole_Red_Mat") break;
                    decorationPoleMaterial = material;
                    return material;
                }
            throw new InvalidOperationException("Installed red chicane-post material is unavailable.");
        }

        private GameObject DecorationPrefab(DecorationSource source)
        {
            GameObject prefab;
            if (decorationPrefabs.TryGetValue(source.key, out prefab)) return prefab;
            prefab = null;
            foreach (var bundle in AssetBundle.GetAllLoadedAssetBundles())
                if (bundle.Contains(source.key)) { prefab = bundle.LoadAsset<GameObject>(source.key); break; }
            if (prefab == null || prefab.name != source.name)
                throw new InvalidOperationException("Required installed scenery prefab is unavailable: " + source.name);
            var components = prefab.GetComponentsInChildren<Component>(true);
            if (components.Length == 0 || components.Any(c => c == null
                || !(c is Transform || c is MeshFilter || c is MeshRenderer)))
                throw new InvalidOperationException("Installed scenery differs from its verified visual-only hierarchy: " + source.name);
            if (!prefab.GetComponentsInChildren<MeshRenderer>(true).Any()
                || prefab.GetComponentsInChildren<MeshRenderer>(true).Any(r => r.sharedMaterials.Any(m => m == null)))
                throw new InvalidOperationException("Installed scenery materials are incomplete: " + source.name);
            decorationPrefabs.Add(source.key, prefab);
            FeatureLog.Source.LogInfo("Installed visual decoration: " + source.name + "; key=" + source.key + "; no scripts, colliders or network components");
            return prefab;
        }

        private static Bounds DecorationBounds(GameObject visual, Transform relativeTo)
        {
            var bounds = new Bounds(); bool first = true;
            foreach (var filter in visual.GetComponentsInChildren<MeshFilter>(true))
            {
                if (filter.sharedMesh == null) throw new InvalidOperationException("Installed decoration mesh is missing.");
                var local = filter.sharedMesh.bounds;
                var matrix = relativeTo.worldToLocalMatrix * filter.transform.localToWorldMatrix;
                for (int x = -1; x <= 1; x += 2) for (int y = -1; y <= 1; y += 2) for (int z = -1; z <= 1; z += 2)
                {
                    var p = matrix.MultiplyPoint3x4(local.center + Vector3.Scale(local.extents, new Vector3(x, y, z)));
                    if (first) { bounds = new Bounds(p, Vector3.zero); first = false; }
                    else bounds.Encapsulate(p);
                }
            }
            if (first) throw new InvalidOperationException("Installed decoration contains no mesh.");
            return bounds;
        }

        private static int StableVariant(string id, int count)
        {
            uint hash = 2166136261;
            foreach (char value in id) hash = unchecked((hash ^ value) * 16777619);
            return (int)(hash % count);
        }

    }
}
