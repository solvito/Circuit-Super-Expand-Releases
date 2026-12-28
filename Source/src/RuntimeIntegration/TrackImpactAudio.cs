using System;
using System.Collections.Generic;
using CircuitSuperExpand.TrackFormat;
using CircuitSuperstars;
using Impact.Materials;
using Impact.Objects;
using Impact.Triggers;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    public sealed partial class ProofSceneGeometry
    {
        // Use the same scene-local choice for ground paint, transferred dirt and
        // native wheel/body feedback. Never replace the physical driving surface.
        private enum Runoff { Grass, Lush, Autumn, Sand }
        private Runoff runoff;
        private bool dryCoastalAppearance => runoff==Runoff.Sand;
        private bool autumnGroundAppearance => runoff==Runoff.Autumn;
        private bool lushGroundAppearance => runoff==Runoff.Lush;

        private void ConfigureRunoff(string circuitId)
        {
            if (AutumnGroundLayout.UsesStyle(circuitId)) runoff=Runoff.Autumn;
            else switch (circuitId)
            {
                case "cse.phillip-island":
                case "cse.barcelona":
                case "cse.jmg-faenza": runoff=Runoff.Sand; break;
                case "cse.road-america":
                case "cse.indianapolis-road":
                case "cse.zandvoort": runoff=Runoff.Lush; break;
                default: runoff=Runoff.Grass; break;
            }
        }

        private void BindRunoff(GameObject apron, DrivingSurfaceMaterialDescriptor grass)
        {
            apron.AddComponent<DrivingSurfaceMaterialComponent>().surfaceMaterialDescriptor=grass;
            // Monaco has a dusty hard shoulder. Keep the driving descriptor
            // so tyre grip, telemetry and existing lap comparisons are unchanged.
            AttachSurfaceImpact(apron,waterfront ? "drivingsurfacematerial-dusty-tarmac" : grass.name);
        }

        private const string KerbImpact = "a0e55ecd6c00b1b49a8650b1be2de86f";
        private const string PoleImpact = "8638ed1c48b3f3c4dab74293444cd341";
        private static readonly Dictionary<string, string> SurfaceImpactKeys = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "drivingsurfacematerial-tarmac", "fb836a4914e972f4dbf3064f71262c27" },
            { "drivingsurfacematerial-dusty-tarmac", "d442a192029cae54d88fbe2776ec127b" },
            { "drivingsurfacematerial-grass", "cd403d2c1e53a9c438d6c7098ea94920" },
            { "drivingsurfacematerial-dirt", "9df21e5f38a25304eb3e3d9ff7c3b5d4" },
            { "drivingsurfacematerial-dirt-loose", "9df21e5f38a25304eb3e3d9ff7c3b5d4" },
            { "drivingsurfacematerial-gravel", "730b6d6ea66456341a3d41ae94c0b2a4" },
            { "drivingsurfacematerial-ice", "bfbeb9291e060964384181d5adf1904a" },
            { "drivingsurfacematerial-mud", "260387dcc67a9dd469efbf85eb7dfc04" },
            { "drivingsurfacematerial-sand", "c433bc118d6e5dc4c9d609e6ae35be4e" },
            { "drivingsurfacematerial-snow", "07be03a6e0d44674297cb87a069dc788" },
            { "drivingsurfacematerial-concrete", "e0c4c961054f808499edf73b0f116a3d" }
        };
        private readonly Dictionary<string, ImpactMaterialBase> nativeImpactMaterials = new Dictionary<string, ImpactMaterialBase>();

        private void AttachSurfaceImpact(GameObject surface, string surfaceId)
        {
            // Grass patches share the apron's rendered colour. Explicit gravel,
            // tarmac, kerbs and other materials keep their own feedback.
            if (surfaceId=="drivingsurfacematerial-grass")
            {
                if (dryCoastalAppearance) surfaceId="drivingsurfacematerial-sand";
                else if (autumnGroundAppearance) surfaceId="drivingsurfacematerial-dirt";
            }
            if (SurfaceImpactKeys.TryGetValue(surfaceId, out var key)) AttachStaticImpact(surface, key);
        }

        private void AttachStaticImpact(GameObject target, string key)
        {
            if (physicsOnly) return;
            var material = GetNativeImpactMaterial(key);
            // Wheels and body contacts both read the Impact material up the collider's parent chain.
            if (material != null) target.AddComponent<ImpactObjectSingleMaterial>().Material = material;
        }

        private ImpactMaterialBase GetNativeImpactMaterial(string key)
        {
            if (nativeImpactMaterials.TryGetValue(key, out var material)) return material;
            foreach (var bundle in AssetBundle.GetAllLoadedAssetBundles())
            {
                if (!bundle.Contains(key)) continue;
                material = bundle.LoadAsset<ImpactMaterialBase>(key);
                if (material != null) break;
            }
            nativeImpactMaterials.Add(key, material);
            if (material == null) FeatureLog.Source.LogWarning("Native track impact material is unavailable: " + key);
            return material;
        }

        private static void AttachMovingImpact(GameObject prop, ImpactMaterialBase material)
        {
            var target = prop.AddComponent<ImpactObjectRigidbody>();
            target.Material = material;
            var trigger = prop.AddComponent<ImpactCollisionTrigger3D>();
            trigger.MainTarget = target;
            trigger.UseMaterialComposition = false;
            trigger.ContactMode = ImpactTriggerContactMode.Single;
            trigger.HighPriority = false;
        }
    }
}
