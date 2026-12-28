using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using BepInEx;
using CircuitSuperstars;
using CircuitSuperstars.TrackData;
using CircuitSuperExpand.TrackFormat;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CircuitSuperExpand.RuntimeIntegration
{
    [BepInPlugin("local.circuitsuperexpand.trackprobe", "Circuit Super Expand Track Probe", RuntimeBuild.Version)]
    [BepInDependency(CatalogueExperimentPlugin.PluginId, BepInDependency.DependencyFlags.SoftDependency)]
    public sealed class TrackProbePlugin : BaseUnityPlugin
    {
        private bool compatible;
        private void Awake()
        {
            var file = Path.Combine(Paths.GameRootPath, "circuit-superstars_Data", "Managed", "Assembly-CSharp.dll");
            compatible = File.Exists(file) && Hash(File.ReadAllBytes(file)) == PackageRules.AssemblySha256
                && Application.unityVersion == PackageRules.UnityVersion;
            if (!compatible) { Logger.LogError("Unsupported game/Unity identity. Probe disabled."); return; }
            Logger.LogInfo("Static build identity matched. This probe does not install or register custom tracks.");
            Logger.LogInfo("Runtime paths: data=" + Application.dataPath + "; persistent=" + Application.persistentDataPath + "; gameRoot=" + Paths.GameRootPath);
            ValidatePackages();
            SceneManager.sceneLoaded += OnSceneLoaded;
        }

        private void OnDestroy() { SceneManager.sceneLoaded -= OnSceneLoaded; }
        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        { if (compatible) StartCoroutine(InspectScene(scene)); }

        private IEnumerator InspectScene(Scene scene)
        {
            // Observe after normal Awake/Start without patching or driving the game.
            yield return null;
            Logger.LogInfo("Scene observed: " + scene.name + "; loaded=" + scene.isLoaded);
            var routes = UnityEngine.Object.FindObjectsOfType<TrackRoutes>().FirstOrDefault(r => r.gameObject.scene == scene);
            if (routes == null) yield break;
            var state = GameStateManager.Instance;
            Logger.LogInfo("Race track identity: " + (state != null ? state.ActiveTrackDescriptorID : "<no manager>"));
            Logger.LogInfo("TrackRoutes: points=" + routes.controlPoints.Length + "; checkpoints=" + routes.checkpoints.Length + "; paths=" + routes.paths.Length);
            foreach (var path in routes.paths)
            {
                var grid = path.extraPathData.vehicleSpawnMarkerList;
                Logger.LogInfo("Path " + path.id + "; closed=" + path.isClosed + "; route point count=" + (path.controlPointIDs != null ? path.controlPointIDs.Length : 0)
                    + "; checkpoint order=" + string.Join(",", path.checkpoints.Select(c => c.id.ToString()).ToArray())
                    + "; grid=" + (grid != null && grid.markers != null ? grid.markers.Length : 0));
            }
            Logger.LogInfo("Ground=" + LayerMask.NameToLayer("Ground") + "; RaceSystems=" + LayerMask.NameToLayer("RaceSystems"));
            var systems = RacingSystemsConfig.Instance;
            if (systems != null)
                Logger.LogInfo("Race layer masks: wheel=" + systems.wheelRaycastLayerMask.value + "; track=" + systems.trackLayerMask.value
                    + "; checkpoint prefab=" + (systems.checkpointPrefab != null ? systems.checkpointPrefab.name : "<missing>"));
            Logger.LogInfo("Driving surfaces observed: " + string.Join(",", UnityEngine.Object.FindObjectsOfType<DrivingSurfaceMaterialComponent>()
                .Where(s => s.surfaceMaterialDescriptor != null).Select(s => s.surfaceMaterialDescriptor.name).Distinct().ToArray()));
        }

        private void ValidatePackages()
        {
            var directory = Path.Combine(Paths.PluginPath, "CircuitSuperExpand", "tracks");
            if (!Directory.Exists(directory)) return;
            foreach (var id in TrackPackageReader.InstalledIds())
            {
                try
                {
                    StartupPackageDiagnostics.Summary summary;
                    if (StartupPackageDiagnostics.TryGet(id, out summary))
                    {
                        if (summary.Error != null) Logger.LogError("Startup catalogue rejected package " + id + ": " + summary.Error);
                        else Logger.LogInfo("Reused startup package validation (diagnostic only): " + id
                            + "; centreline points=" + summary.CentrelinePoints + "; content SHA256=" + summary.ContentSha256);
                        continue;
                    }
                    var validated = TrackPackageReader.ReadInstalled(id);
                    Logger.LogInfo("Package validated without activation: " + validated.Manifest.trackId
                        + "; centreline points=" + validated.Data.centreline.Length);
                }
                catch (Exception error) { Logger.LogError("Rejected package " + id + ": " + error.Message); }
            }
        }

        private static string Hash(byte[] bytes)
        { using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant(); }
    }
}
