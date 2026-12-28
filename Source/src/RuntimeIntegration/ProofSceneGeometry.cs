using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using CircuitSuperstars;
using CircuitSuperstars.TrackData;
using CircuitSuperExpand.TrackFormat;
using FMODUnity;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;
using PackageTrackData = CircuitSuperExpand.TrackFormat.TrackData;

namespace CircuitSuperExpand.RuntimeIntegration
{
    /// <summary>
    /// Scene-scoped geometry experiment, without registration, patches or vehicle control.
    /// The caller must validate the package/build and authorize the isolated session.
    /// Physics-only construction is an explicit opt-in for verified headless roles;
    /// this adapter does not grant private-network or other session authorization.
    /// Call before TrackBootstrapper.Start instantiates the race systems. Static Start
    /// ordering is not a runtime guarantee; this method refuses an initialized race.
    ///
    /// Package coordinates are track-local and placed at the native TrackRoutes world
    /// position. The native transform and cinematic references remain unchanged.
    /// Generated meshes/materials/sprite are owned by the scene. Descriptor references
    /// to MinimapMesh/MinimapSprite must be cleared by their owner on scene unload.
    /// Dispose is a rollback BEFORE race initialization, not an in-race track switch.
    /// </summary>
    public sealed partial class ProofSceneGeometry : IDisposable
    {
        public GameObject Root { get; private set; }
        public TrackRoutes Routes { get; private set; }
        internal bool HasSharedPitBoxes { get; private set; }
        public Mesh RoadMesh { get; private set; }
        public Mesh MinimapMesh { get { return RoadMesh; } }
        public Sprite MinimapSprite { get; private set; }
        public float PathLength { get; private set; }
        public Vector3 WorldOrigin { get; private set; }
        public bool PhysicsOnly { get { return physicsOnly; } }
        public int DisabledRendererCount { get { return renderers.Length; } }
        public int DisabledColliderCount { get { return colliders.Length; } }
        public int DisabledBoundaryCount { get { return boundaries.Length; } }

        private readonly Scene scene;
        private readonly bool physicsOnly;
        private readonly RouteSnapshot originalRoutes;
        private readonly Renderer[] renderers;
        private readonly bool[] rendererEnabled;
        private readonly Collider[] colliders;
        private readonly bool[] colliderEnabled;
        private readonly Terrain[] terrains;
        private readonly bool[] terrainEnabled;
        private readonly Behaviour[] boundaries;
        private readonly bool[] boundaryEnabled;
        private readonly BodySnapshot[] bodies;
        private readonly MinimapSnapshot minimap;
        private TrackAmbience ambience;
        private bool committed;
        private bool disposed;
        private readonly List<Object> ownedAssets = new List<Object>();

        private ProofSceneGeometry(Scene scene, TrackRoutes routes, MinimapManager minimapManager, bool physicsOnly)
        {
            this.scene = scene;
            this.physicsOnly = physicsOnly;
            Routes = routes;
            WorldOrigin = routes.transform.position;
            originalRoutes = new RouteSnapshot(routes);
            // Viewport/camera/vehicle objects remain under the game's ownership.
            var protectedRoots = SceneComponents<ViewportManager>(scene).Select(v => v.transform)
                .Concat(SceneComponents<Camera>(scene).Select(v => v.transform))
                .Concat(SceneComponents<AutomobilePipeline>(scene).Select(v => v.transform)).ToArray();
            Func<Component, bool> isGeometry = c => !protectedRoots.Any(root => c.transform == root || c.transform.IsChildOf(root));
            renderers = SceneComponents<Renderer>(scene).Where(component => isGeometry(component)).ToArray();
            rendererEnabled = renderers.Select(r => r.enabled).ToArray();
            colliders = SceneComponents<Collider>(scene).Where(component => isGeometry(component)).ToArray();
            colliderEnabled = colliders.Select(c => c.enabled).ToArray();
            terrains = SceneComponents<Terrain>(scene).Where(component => isGeometry(component)).ToArray();
            terrainEnabled = terrains.Select(t => t.enabled).ToArray();
            var handlers = SceneComponents<StrictPolygonalBoundary>(scene).Cast<Behaviour>()
                .Concat(SceneComponents<SoftPolygonalBoundary>(scene))
                .Concat(SceneComponents<HardBoundary>(scene)).Concat(SceneComponents<SoftBoundary>(scene))
                .Concat(SceneComponents<StrictPolygonalPlayableArea>(scene))
                .Concat(SceneComponents<Polygon2DTriggerSet>(scene)).Concat(SceneComponents<PitLaneArea>(scene))
                .Concat(SceneComponents<RacerAiPitLaneEntryTrigger>(scene)).Concat(SceneComponents<PenaltyTrigger>(scene))
                .Concat(SceneComponents<PenaltyTriggerDirectional>(scene)).ToArray();
            boundaries = handlers.Concat(handlers.Select(h => h.GetComponent<Polygon2DTriggerSet>())
                .Where(trigger => trigger != null)).Distinct().ToArray();
            boundaryEnabled = boundaries.Select(b => b.enabled).ToArray();
            bodies = SceneComponents<Rigidbody>(scene).Where(component => isGeometry(component)).Select(body => new BodySnapshot(body)).ToArray();
            if (!physicsOnly) minimap = new MinimapSnapshot(minimapManager);
        }

        public static ProofSceneGeometry Apply(PackageTrackData data, Scene scene, bool physicsOnly = false,
            string circuitName = null, string circuitId = null, bool online = false)
        {
            if (!scene.IsValid() || !scene.isLoaded) throw new InvalidOperationException("Proof geometry requires a loaded scene.");
            if (DynamicTrackData.IsInitialized || RaceManager.Instance != null)
                throw new InvalidOperationException("Proof geometry must be applied before race/dynamic-track initialization.");
            var manager = GameStateManager.Instance;
            if (manager == null || manager.ActiveTrackPathIndex != 0)
                throw new InvalidOperationException("The proof adapter supports the selected descriptor's first path only.");
            var descriptor = TrackDescriptors.All.SingleOrDefault(t => t != null && t.name == manager.ActiveTrackDescriptorID);
            if (descriptor == null || descriptor.namedPaths == null || descriptor.namedPaths.Length != 1
                || string.IsNullOrEmpty(descriptor.namedPaths[0].pathID))
                throw new InvalidOperationException("Proof descriptor must define exactly one named path.");
            return BuildScene(data, scene, physicsOnly, circuitName, circuitId, descriptor.namedPaths[0].pathID, online);
        }

        private static ProofSceneGeometry BuildScene(PackageTrackData data, Scene scene, bool physicsOnly,
            string circuitName, string circuitId, string pathId, bool online)
        {
            if (SceneComponents<ProofSceneGeometryLifetime>(scene).Any())
                throw new InvalidOperationException("Proof geometry is already present in this scene.");
            var ribbon = RoadRibbonBuilder.Build(data);
            ValidateRaceMarkers(data, ribbon);
            var routes = SceneComponents<TrackRoutes>(scene).Where(r => r.isActiveAndEnabled).ToArray();
            var minimaps = physicsOnly ? new MinimapManager[0]
                : SceneComponents<MinimapManager>(scene).Where(m => m.isActiveAndEnabled).ToArray();
            if (routes.Length != 1 || (!physicsOnly && (minimaps.Length != 1 || minimaps[0].minimapCamera == null)))
                throw new InvalidOperationException("Expected exactly one active native TrackRoutes and MinimapManager/camera.");
            if (!ReferenceEquals(Singleton<TrackRoutes>.Instance, routes[0]))
                throw new InvalidOperationException("Native TrackRoutes singleton does not refer to this scene's route component.");
            if (routes[0].paths == null || routes[0].paths.Length == 0)
                throw new InvalidOperationException("Native scene has no path/cinematic references to adapt.");
            int groundLayer = LayerMask.NameToLayer("Ground");
            int minimapLayer = LayerMask.NameToLayer("Minimap");
            // Native ExtraPathData still receives a CPU mesh/filter in a headless
            // scene, but it does not need a render-only layer to hold that filter.
            if (physicsOnly && minimapLayer < 0) minimapLayer = 0;
            var config = RacingSystemsConfig.Instance;
            if (groundLayer < 0 || minimapLayer < 0 || (config.wheelRaycastLayerMask.value & (1 << groundLayer)) == 0
                || (config.trackLayerMask.value & (1 << groundLayer)) == 0)
                throw new InvalidOperationException("Native Ground/Minimap layers or ground raycast masks are incompatible.");
            var surface = DrivingSurfaceMaterialDescriptors.All.SingleOrDefault(s => s != null && s.name == data.surfaceId);
            if (surface == null) throw new InvalidOperationException("Installed driving surface was not found: " + data.surfaceId);
            var shader = physicsOnly ? null : Shader.Find("Universal Render Pipeline/Lit");
            if (!physicsOnly && (shader == null || !shader.isSupported))
                throw new InvalidOperationException("The installed Universal Render Pipeline/Lit shader is unavailable or unsupported.");

            var result = new ProofSceneGeometry(scene, routes[0], physicsOnly ? null : minimaps[0], physicsOnly);
            result.HasSharedPitBoxes = CatalogueExperimentPlugin.GetRaceCapacity(circuitId) == ExpansionStartingGrid.Maximum &&
                (GameStateManager.Instance?.ChosenRaceScenario?.numRacersToPadTo > ExpansionStartingGrid.Standard ||
                 (RacingTeamConfigurationManager.IsValid && RacingTeamConfigurationManager.NumPlayingConfigs > ExpansionStartingGrid.Standard));
            // Appearance is selected by stable identity, never by layout or AI settings.
            result.ConfigureRunoff(circuitId);
            try
            {
                result.BuildInactive(data, ribbon, surface, shader, groundLayer, minimapLayer, pathId, circuitName, circuitId, online);
                result.Commit(data, groundLayer);
                return result;
            }
            catch
            {
                result.Rollback();
                throw;
            }
        }

        private void BuildInactive(PackageTrackData data, RoadRibbonMesh ribbon, DrivingSurfaceMaterialDescriptor surface,
            Shader shader, int groundLayer, int minimapLayer, string pathId, string circuitName, string circuitId, bool online)
        {
            Root = new GameObject("CSE Proof Geometry - scene owned");
            Root.SetActive(false);
            SceneManager.MoveGameObjectToScene(Root, scene);
            Root.transform.position = WorldOrigin;
            Root.AddComponent<ProofSceneGeometryLifetime>().Assets = ownedAssets;
            Root.AddComponent<PackageCheckpointRecovery>().Configure(data,WorldOrigin);
            Root.AddComponent<CircuitSectorTiming>().Configure(data,circuitId,circuitName);
            if (data.raceFeatures?.pitLane != null && data.raceFeatures.pitLane.enabled)
                CircuitSectorTiming.AttachPitFeatures(Root, online, physicsOnly);
            if(PenaltyContactRules.UsesGroups(data))Root.AddComponent<PackagePenaltyGroups>().Configure(data,WorldOrigin);
            elevation = RoadElevation.Create(data);
            waterfront = elevation != null && circuitId == "cse.monaco";
            if (elevation != null && data.raceFeatures?.pitLane?.enabled == true)
                pitSurface = PitRoadBuilder.BuildSurface(data.raceFeatures.pitLane, data);
            PrepareSurfaceRendering(data,ribbon);
            RoadMesh = Own(new Mesh { name = "CSE original road ribbon" });
            RoadMesh.vertices = ribbon.Vertices.Select(V).ToArray();
            RoadMesh.triangles = ribbon.Triangles;
            RoadMesh.RecalculateNormals();
            RoadMesh.RecalculateBounds();
            SurfaceMeshChannels(RoadMesh);
            Material material = null;
            if (!physicsOnly)
            {
                material = Own(new Material(shader) { name = "CSE proof road material" });
                if (!material.HasProperty("_BaseColor")) throw new InvalidOperationException("Proof shader has no _BaseColor property.");
                material.SetColor("_BaseColor", new Color(0.25f, 0.28f, 0.32f, 1));
                if (material.HasProperty("_Smoothness")) material.SetFloat("_Smoothness", 0.05f);
                if (material.HasProperty("_Metallic")) material.SetFloat("_Metallic", 0);
            }
            var road = Child("Road - " + data.surfaceId, Root.transform);
            road.layer = groundLayer;
            road.AddComponent<MeshFilter>().sharedMesh = RoadMesh;
            road.AddComponent<MeshRenderer>().sharedMaterial = SurfaceMaterial(data.surfaceId);
            var collider = road.AddComponent<MeshCollider>();
            collider.convex = false;
            collider.sharedMesh = RoadMesh;
            road.AddComponent<DrivingSurfaceMaterialComponent>().surfaceMaterialDescriptor = surface;
            AttachSurfaceImpact(road, data.surfaceId);
            RoadCollider = collider;

            // An original flat grass apron keeps an off-road car on a physical
            // surface during this proof. It is not a finished track boundary.
            var grass = DrivingSurfaceMaterialDescriptors.All.SingleOrDefault(s => s != null && s.name == "drivingsurfacematerial-grass");
            if (grass == null) throw new InvalidOperationException("Installed grass driving surface is unavailable.");
            var bounds = RoadMesh.bounds;
            float minX = bounds.min.x - 30, maxX = bounds.max.x + 30;
            float minZ = bounds.min.z - 30, maxZ = bounds.max.z + 30;
            if (data.features != null)
            {
                minX = data.features.groundBounds.minX; maxX = data.features.groundBounds.maxX;
                minZ = data.features.groundBounds.minZ; maxZ = data.features.groundBounds.maxZ;
            }
            var apronMesh = Own(new Mesh { name = "CSE original flat apron" });
            float groundHeight = KerbRampBuilder.RunoffHeight;
            apronMesh.vertices = new[] { new Vector3(minX, groundHeight, minZ), new Vector3(minX, groundHeight, maxZ),
                new Vector3(maxX, groundHeight, maxZ), new Vector3(maxX, groundHeight, minZ) };
            apronMesh.triangles = new[] { 0, 1, 2, 0, 2, 3 };
            if (elevation != null) RaiseApron(apronMesh);
            apronMesh.RecalculateNormals(); apronMesh.RecalculateBounds();
            SurfaceMeshChannels(apronMesh);
            var grassMaterial = SurfaceMaterial("drivingsurfacematerial-grass");
            var apron = Child("Grass apron - proof only", Root.transform);
            apron.layer = groundLayer;
            apron.AddComponent<MeshFilter>().sharedMesh = apronMesh;
            apron.AddComponent<MeshRenderer>().sharedMaterial = grassMaterial;
            ApronCollider = apron.AddComponent<MeshCollider>();
            ApronCollider.sharedMesh = apronMesh;
            BindRunoff(apron,grass);
            if (!physicsOnly && autumnGroundAppearance) BuildAutumnLeafLitter(data, shader, groundLayer);
            UsesTarmac = data.surfaceId == "drivingsurfacematerial-tarmac";
            if (!physicsOnly && UsesTarmac) BuildSurfaceEffects(shader, groundLayer);

            int wallLayer = LayerMask.NameToLayer("Static Environment");
            if (wallLayer != 11 || (RacingSystemsConfig.Instance.trackLayerMask.value & (1 << wallLayer)) == 0)
                throw new InvalidOperationException("Verified Static Environment collision layer is unavailable.");
            MakeWall("Apron west wall", new Vector3(minX + 0.5f, 1.4f, (minZ + maxZ) / 2), new Vector3(1, 3, maxZ - minZ), material, wallLayer);
            MakeWall("Apron east wall", new Vector3(maxX - 0.5f, 1.4f, (minZ + maxZ) / 2), new Vector3(1, 3, maxZ - minZ), material, wallLayer);
            MakeWall("Apron south wall", new Vector3((minX + maxX) / 2, 1.4f, minZ + 0.5f), new Vector3(maxX - minX, 3, 1), material, wallLayer);
            MakeWall("Apron north wall", new Vector3((minX + maxX) / 2, 1.4f, maxZ - 0.5f), new Vector3(maxX - minX, 3, 1), material, wallLayer);
            if (!physicsOnly) BuildDistantLandscape(minX, maxX, minZ, maxZ, groundLayer, shader, circuitId, data);
            BuildAuthoredFeatures(data, ribbon, shader, groundLayer, wallLayer);
            if (!physicsOnly && !autumnGroundAppearance && UsesTarmac)
                BuildVergeDetails(data, shader, groundLayer);
            if (!physicsOnly && data.visualScenery != null) BuildVisualScenery(data.visualScenery, shader, wallLayer, groundLayer, circuitId, data.playerCameraYaw);
            if (!physicsOnly) ExteriorScenery.Attach(circuitId, data, Root.transform, wallLayer, shader, asset => Own(asset));
            if (!physicsOnly) BuildBrakeMarkers(data, shader, wallLayer);
            if (!physicsOnly) BuildStartLightGantry(data, circuitName, shader, wallLayer);
            if (!physicsOnly) BuildRacePositionPylon(data, ribbon, shader, wallLayer);

            var map = Child("Custom minimap geometry", Root.transform);
            map.layer = minimapLayer;
            var filter = map.AddComponent<MeshFilter>();
            filter.sharedMesh = RoadMesh;
            // The installed HUD uses a Sprite, not an actively rendered minimap camera.
            // Keep a real custom MeshFilter as native ExtraPathData expects, without
            // a duplicate coplanar road renderer in the main camera.
            if (!physicsOnly)
            {
                float halfSize = Mathf.Max(RoadMesh.bounds.extents.x, RoadMesh.bounds.extents.z) + data.roadWidth;
                MinimapSprite = MakeMinimapSprite(ribbon, RoadMesh.bounds.center, halfSize, ownedAssets);
                minimap.Prepare(WorldOrigin + RoadMesh.bounds.center, halfSize);
            }

            var grid = Child("Custom starting grid", Root.transform).AddComponent<VehicleMarkerList>();
            var starts = CatalogueExperimentPlugin.GetRaceStarts(circuitId, data);
            if (!physicsOnly && starts.Length == ExpansionStartingGrid.Maximum)
            {
                var paint = data.features.objects.First(p => p.kind == "native-grid-slot");
                int painted = data.features.objects.Count(p => p.kind == "native-grid-slot");
                for (int i = painted; i < starts.Length; i++)
                {
                    var pose = starts[i];
                    var p = V(pose.position) + Quaternion.Euler(0, pose.yaw, 0) * Vector3.forward * ExpansionStartingGrid.PaintCenterAheadOfCar;
                    BuildNativeProp(new PrimitivePlacement { id = "expansion-grid-" + (i + 1), kind = paint.kind,
                        size = paint.size, color = paint.color, yaw = pose.yaw, position = new Point3(p.x, paint.position.y, p.z) }, wallLayer);
                }
            }
            grid.markers = starts.Select((spawn, index) =>
            {
                var marker = Child("Grid " + index, grid.transform).transform;
                marker.localPosition = Graded(spawn.position);
                marker.localRotation = Quaternion.Euler(0, spawn.yaw, 0);
                return marker;
            }).ToArray();
            var reset = Child("Custom lap restart", Root.transform).transform;
            var restart = data.features == null ? data.spawns[0] : data.features.lapRestart;
            reset.localPosition = Graded(restart.position);
            reset.localRotation = Quaternion.Euler(0, restart.yaw, 0);
            var cumulative = new float[data.centreline.Length + 1];
            for (int i = 1; i <= data.centreline.Length; i++)
            {
                var a = WorldOrigin + V(data.centreline[i - 1]);
                var b = WorldOrigin + V(data.centreline[i % data.centreline.Length]);
                cumulative[i] = cumulative[i - 1] + Vector2.Distance(new Vector2(a.x, a.z), new Vector2(b.x, b.z));
            }
            PathLength = cumulative[cumulative.Length - 1];
            preparedPoints = data.centreline.Select((p, i) => new TrackRoutes.ControlPointWithID { id = i + 1, localPosition = Graded(p) }).ToArray();
            var checkpointSegments = PitCheckpointLayout.Build(data, ribbon, out int unresolvedPitCheckpoint);
            if (unresolvedPitCheckpoint >= 0)
                FeatureLog.Source.LogWarning("Could not derive ordered pit coverage at checkpoint " + unresolvedPitCheckpoint + "; using authored checkpoints.");
            checkpointSegments = PitCheckpointLayout.CoverReviewedRaceRunoff(circuitId, data, ribbon, checkpointSegments);
            preparedCheckpoints = checkpointSegments.Select((cp, i) => new TrackRoutes.CheckpointWithID {
                id = i + 1, shape = TrackRoutes.CheckpointShape.Segment2D,
                segmentLocalBegin = new Vector2(cp.begin.x, cp.begin.z), segmentLocalEnd = new Vector2(cp.end.x, cp.end.z)
            }).ToArray();
            var extra = Routes.paths[0].extraPathData;
            extra.vehicleSpawnMarkerList = grid;
            extra.vehicleStopSplineList = null;
            extra.overrideLapRestartMarker = reset;
            extra.minimapMeshFilter = filter;
            extra.playerCameraYaw = data.playerCameraYaw;
            BuildGridOverview(data,starts,cumulative,ref extra);
            preparedPath = new TrackRoutes.Path {
                id = pathId, isClosed = true, isVisible = true,
                pitLane = new TrackRoutes.PathPitLane { mode = TrackRoutes.PathPitLaneMode.Disabled },
                controlPointIDs = Enumerable.Range(1, data.centreline.Length).ToArray(),
                objects = new[] { Root }, checkpointsOverride = new int[0], invalidOverridenCheckpointIds = new List<int>(),
                checkpoints = data.checkpoints.Select((cp, i) => new TrackRoutes.CheckpointIDWithTime {
                    id = i + 1, timeOnLinearSpline = cumulative[cp.pointIndex] / PathLength
                }).ToArray(),
                pitLaneBeginTimeOnLinearSpline = -1, pitLaneEndTimeOnLinearSpline = -1, extraPathData = extra
            };
            BuildRaceFeatures(data, ribbon, groundLayer);
            BuildRoadAppearance(data);
            // Collect receivers only after the pit ribbon and road shoulders exist.
            var lights = Root.GetComponent<CircuitFloodlights>();
            if (lights) BuildFloodlightMap(lights, groundLayer, wallLayer);
            if (physicsOnly)
                foreach (var renderer in Root.GetComponentsInChildren<Renderer>(true)) renderer.enabled = false;
            else
            {
                var placements = data.features?.objects ?? Array.Empty<PrimitivePlacement>();
                var stands = placements.Where(p => IsGrandstandPart(p) || p.kind == "native-grandstand"
                    || p.kind == "native-recovered-grandstand-v2" || p.kind == "native-recovered-whistlevalleygrandstand");
                ambience = TrackAmbience.Build(Root.transform, data, circuitId, stands, SceneComponents<StudioEventEmitter>(scene));
            }
        }

        internal MeshCollider RoadCollider { get; private set; }
        internal bool UsesTarmac { get; private set; }
        private TrackRoutes.ControlPointWithID[] preparedPoints;
        private TrackRoutes.CheckpointWithID[] preparedCheckpoints;
        private TrackRoutes.Path preparedPath;

        private void Commit(PackageTrackData data, int groundLayer)
        {
            committed = true; // Any subsequent failure restores the complete snapshots.
            foreach (var boundary in boundaries) boundary.enabled = false;
            foreach (var renderer in renderers) renderer.enabled = false;
            foreach (var collider in colliders) collider.enabled = false;
            foreach (var terrain in terrains) terrain.enabled = false;
            foreach (var body in bodies) body.Freeze();
            Routes.controlPoints = preparedPoints;
            Routes.nextControlPointID = preparedPoints.Length + 1;
            Routes.checkpoints = preparedCheckpoints;
            Routes.nextCheckpointID = preparedCheckpoints.Length + 1;
            Routes.paths = new[] { preparedPath };
            Routes.pitLaneControlPointIDs = new int[0];
            Routes.pitLaneAiEntryTrigger = null;
            Routes.reversePitLaneAiEntryTrigger = null;
            Routes.pitCrewSpawnMarkerList = null;
            if (minimap != null) minimap.Apply();
            ConfigureGroundPaint();
            ambience?.PauseInherited();
            Root.SetActive(true);
            Physics.SyncTransforms();
            var nativeSpline = Routes.CreateLinearSpline2DForPath(0);
            if (nativeSpline == null || Math.Abs(nativeSpline.CalcTotalArcLength() - PathLength) > 0.01f)
                throw new InvalidOperationException("Native progress spline does not match the prepared proof geometry.");
            foreach (var spawn in data.spawns.Concat(data.features == null ? new Spawn[0] : new[] { data.features.lapRestart }))
            {
                var origin = WorldOrigin + Graded(spawn.position) + Vector3.up * 20;
                RaycastHit hit;
                if (!Physics.Raycast(origin, Vector3.down, out hit, 50, 1 << groundLayer, QueryTriggerInteraction.Ignore)
                    || hit.collider != RoadCollider)
                    throw new InvalidOperationException("Prepared spawn has no unobstructed custom road collider beneath it.");
            }
            var pit = data.raceFeatures == null ? null : data.raceFeatures.pitLane;
            if (pit != null && pit.enabled)
            {
                if (Routes.CreateLinearSpline2DForPitLaneOnPath(0) == null || Routes.CreateCCRSpline2DForPitLaneOnPath(0) == null)
                    throw new InvalidOperationException("Prepared pit lane has no native progress/entry spline.");
                foreach (var stall in pit.stalls)
                {
                    RaycastHit hit;
                    if (!Physics.Raycast(WorldOrigin + Graded(stall.position) + Vector3.up * 10, Vector3.down, out hit, 20,
                        1 << groundLayer, QueryTriggerInteraction.Ignore) || !hit.transform.IsChildOf(Root.transform))
                        throw new InvalidOperationException("Pit stall has no custom ground beneath it.");
                    var mapping=hit.collider.GetComponent<DrivingSurfaceMaterialComponent>();
                    if (mapping==null || mapping.surfaceMaterialDescriptor==null || mapping.surfaceMaterialDescriptor.name!=data.surfaceId)
                        throw new InvalidOperationException("Pit stall is not supported by the authored pit road surface.");
                }
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            if (Root != null && (DynamicTrackData.IsInitialized || RaceManager.Instance != null))
                throw new InvalidOperationException("Proof geometry is in use by a race; leave through the normal menu/scene-unload path.");
            Rollback();
        }

        private void Rollback()
        {
            if (disposed) return;
            disposed = true;
            if (groundPaint != null) groundPaint.Restore();
            if (Root != null) Root.SetActive(false);
            ambience?.RestoreInherited();
            if (committed)
            {
                if (Routes != null) originalRoutes.Restore(Routes);
                if (minimap != null) minimap.Restore();
                for (int i = 0; i < renderers.Length; i++) if (renderers[i] != null) renderers[i].enabled = rendererEnabled[i];
                for (int i = 0; i < colliders.Length; i++) if (colliders[i] != null) colliders[i].enabled = colliderEnabled[i];
                for (int i = 0; i < terrains.Length; i++) if (terrains[i] != null) terrains[i].enabled = terrainEnabled[i];
                foreach (var body in bodies) body.Restore();
                for (int i = boundaries.Length - 1; i >= 0; i--) if (boundaries[i] != null) boundaries[i].enabled = boundaryEnabled[i];
                Physics.SyncTransforms();
            }
            if (Root != null) Object.Destroy(Root);
            // Inactive objects can fail before their lifetime component ever awakens;
            // explicitly release on rollback as well as on ordinary scene unload.
            foreach (var asset in ownedAssets) if (asset != null) Object.Destroy(asset);
            ownedAssets.Clear();
        }

        private T Own<T>(T value) where T : Object { ownedAssets.Add(value); return value; }
        private static GameObject Child(string name, Transform parent)
        {
            var child = new GameObject(name);
            child.transform.SetParent(parent, false);
            return child;
        }
        private void MakeWall(string name, Vector3 position, Vector3 size, Material material, int layer)
        {
            // Unity's built-in cube supplies only primitive mesh/collider geometry.
            var wall = GameObject.CreatePrimitive(PrimitiveType.Cube);
            wall.name = name; wall.transform.SetParent(Root.transform, false);
            if (elevation != null)
            {
                // Extend the invisible perimeter above and below any legal road grade.
                size.y += 304;
            }
            wall.transform.localPosition = position; wall.transform.localScale = size;
            wall.layer = layer; wall.tag = "HardEnvironment";
            wall.GetComponent<MeshRenderer>().sharedMaterial = material;
            // The perimeter still contains cars, but should not appear as a grey wall
            // at the edge of the authored terrain.
            wall.GetComponent<MeshRenderer>().enabled = false;
            ApplyBarrierContact(wall);
        }
        private static T[] SceneComponents<T>(Scene scene) where T : Component
        {
            return scene.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<T>(true)).ToArray();
        }
        private static Vector3 V(Point3 p) { return new Vector3(p.x, p.y, p.z); }

        private static void ValidateRaceMarkers(PackageTrackData data, RoadRibbonMesh ribbon)
        {
            if (data.checkpoints == null || data.checkpoints.Length < 2 || data.checkpoints.Length > 128
                || data.checkpoints[0].pointIndex != 0)
                throw new InvalidOperationException("Proof requires 2-128 checkpoints, start/finish at centreline point zero.");
            int previous = -1;
            foreach (var cp in data.checkpoints)
            {
                if (cp.pointIndex <= previous || cp.pointIndex >= data.centreline.Length || !Finite(cp.begin) || !Finite(cp.end)
                    || Math.Abs(cp.begin.y) > 0.001 || Math.Abs(cp.end.y) > 0.001)
                    throw new InvalidOperationException("Proof checkpoint index/order/flat segment is invalid.");
                var a = V(cp.begin); var b = V(cp.end); var point = V(data.centreline[cp.pointIndex]);
                var segment = b - a;
                if (segment.sqrMagnitude < data.roadWidth * data.roadWidth)
                    throw new InvalidOperationException("Proof checkpoint segment must span at least the road width.");
                float t = Vector3.Dot(point - a, segment) / segment.sqrMagnitude;
                if (t <= 0 || t >= 1 || Vector3.Distance(a + segment * t, point) > 0.05f)
                    throw new InvalidOperationException("Checkpoint must cross its declared centreline point.");
                var before = V(data.centreline[(cp.pointIndex + data.centreline.Length - 1) % data.centreline.Length]);
                var after = V(data.centreline[(cp.pointIndex + 1) % data.centreline.Length]);
                if (Math.Abs(Vector3.Dot(segment.normalized, (after - before).normalized)) > 0.5f)
                    throw new InvalidOperationException("Checkpoint must cross the road rather than run along it.");
                previous = cp.pointIndex;
            }
            if (data.spawns == null || data.spawns.Length < 1 || data.spawns.Length > 12 || !PackageRules.Finite(data.playerCameraYaw))
                throw new InvalidOperationException("Proof spawn count or camera yaw is invalid.");
            foreach (var spawn in data.spawns)
                if (!Finite(spawn.position) || !PackageRules.Finite(spawn.yaw) || spawn.position.y < 0 || spawn.position.y > 5
                    || !InsideRoad(spawn.position.x, spawn.position.z, ribbon))
                    throw new InvalidOperationException("Proof spawn must be finite, above the road footprint, and within 0-5 units of it.");
            if (data.features != null && !InsideRoad(data.features.lapRestart.position.x, data.features.lapRestart.position.z, ribbon))
                throw new InvalidOperationException("Lap restart must be supported by the road footprint.");
        }

        private static bool Finite(Point3 p)
        {
            return PackageRules.Finite(p.x) && PackageRules.Finite(p.y) && PackageRules.Finite(p.z)
                && Math.Abs(p.x) <= 10000 && Math.Abs(p.z) <= 10000 && Math.Abs(p.y) <= 1000;
        }
        private static bool InsideRoad(float x, float z, RoadRibbonMesh ribbon)
        {
            for (int i = 0; i < ribbon.Triangles.Length; i += 3)
            {
                var a = ribbon.Vertices[ribbon.Triangles[i]]; var b = ribbon.Vertices[ribbon.Triangles[i + 1]]; var c = ribbon.Vertices[ribbon.Triangles[i + 2]];
                if (Side(a, b, x, z) <= 0.0001 && Side(b, c, x, z) <= 0.0001 && Side(c, a, x, z) <= 0.0001) return true;
            }
            return false;
        }
        private static double Side(Point3 a, Point3 b, float x, float z) { return (b.x - a.x) * (double)(z - a.z) - (b.z - a.z) * (double)(x - a.x); }
        public static Sprite CreateSelectionPreview(PackageTrackData data, List<Object> assets)
        {
            var texture=new Texture2D(SelectionMapRaster.Size,SelectionMapRaster.Size,TextureFormat.RGBA32,false) {
                name="CSE smooth selection map",filterMode=FilterMode.Bilinear,wrapMode=TextureWrapMode.Clamp };
            assets.Add(texture);texture.LoadRawTextureData(SelectionMapRaster.Render(data));texture.Apply(false,false);
            var sprite=Sprite.Create(texture,new Rect(0,0,texture.width,texture.height),new Vector2(.5f,.5f),100,0,SpriteMeshType.FullRect);
            assets.Add(sprite);return sprite;
        }
        private static Sprite MakeMinimapSprite(RoadRibbonMesh ribbon, Vector3 centre, float halfSize, List<Object> assets)
        {
            const int size = 256;
            byte[] pixels;
            using (var timer = LoadingPhases.Begin("minimap-cpu", detail: "256x256"))
            {
                bool hit;
                pixels = RoadPreviewRaster.Render(ribbon, centre.x, centre.z, halfSize, out hit);
                timer.CacheHit = hit; timer.Complete();
            }
            var texture = new Texture2D(size, size, TextureFormat.RGBA32, false) { name = "CSE own minimap raster" };
            assets.Add(texture);
            texture.LoadRawTextureData(pixels); texture.Apply(false, false);
            var sprite = Sprite.Create(texture, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), 100);
            assets.Add(sprite);
            return sprite;
        }

        private sealed class RouteSnapshot
        {
            private readonly TrackRoutes.ControlPointWithID[] points;
            private readonly TrackRoutes.CheckpointWithID[] checkpoints;
            private readonly TrackRoutes.Path[] paths;
            private readonly int nextPoint, nextCheckpoint;
            private readonly int[] pitPoints;
            private readonly RacerAiPitLaneEntryTrigger pit, reversePit;
            private readonly PitCrewSpawnMarkerList pitMarkers;
            public RouteSnapshot(TrackRoutes r)
            {
                points = r.controlPoints; checkpoints = r.checkpoints; paths = r.paths;
                nextPoint = r.nextControlPointID; nextCheckpoint = r.nextCheckpointID;
                pitPoints = r.pitLaneControlPointIDs; pit = r.pitLaneAiEntryTrigger; reversePit = r.reversePitLaneAiEntryTrigger; pitMarkers = r.pitCrewSpawnMarkerList;
            }
            public void Restore(TrackRoutes r)
            {
                r.controlPoints = points; r.checkpoints = checkpoints; r.paths = paths;
                r.nextControlPointID = nextPoint; r.nextCheckpointID = nextCheckpoint;
                r.pitLaneControlPointIDs = pitPoints; r.pitLaneAiEntryTrigger = pit; r.reversePitLaneAiEntryTrigger = reversePit; r.pitCrewSpawnMarkerList = pitMarkers;
            }
        }

        private sealed class BodySnapshot
        {
            private readonly Rigidbody body;
            private readonly bool kinematic, collisions;
            private readonly Vector3 velocity, angularVelocity;
            public BodySnapshot(Rigidbody body)
            {
                this.body = body; kinematic = body.isKinematic; collisions = body.detectCollisions; velocity = body.velocity; angularVelocity = body.angularVelocity;
            }
            public void Freeze() { body.detectCollisions = false; body.isKinematic = true; }
            public void Restore()
            {
                if (body == null) return;
                body.isKinematic = kinematic; body.detectCollisions = collisions;
                if (!kinematic) { body.velocity = velocity; body.angularVelocity = angularVelocity; }
            }
        }

        private sealed class MinimapSnapshot
        {
            private readonly MinimapManager manager;
            private readonly Camera camera;
            private readonly Vector3 position;
            private readonly Quaternion rotation;
            private readonly float size;
            private readonly FieldInfo transformField, halfSizeField, sizeField;
            private readonly object previousTransform, previousHalfSize, previousSize;
            private Vector3 preparedCentre;
            private float preparedHalfSize;
            public MinimapSnapshot(MinimapManager manager)
            {
                this.manager = manager; camera = manager.minimapCamera;
                position = camera.transform.position; rotation = camera.transform.rotation; size = camera.orthographicSize;
                const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
                transformField = typeof(MinimapManager).GetField("minimapCameraTransform", flags);
                halfSizeField = typeof(MinimapManager).GetField("minimapCamera2dHalfSize", flags);
                sizeField = typeof(MinimapManager).GetField("minimapCamera2dSize", flags);
                if (transformField == null || transformField.FieldType != typeof(Transform) || halfSizeField == null
                    || halfSizeField.FieldType != typeof(float2) || sizeField == null || sizeField.FieldType != typeof(float2))
                    throw new InvalidOperationException("Native minimap cursor mapping fields are incompatible.");
                previousTransform = transformField.GetValue(manager); previousHalfSize = halfSizeField.GetValue(manager); previousSize = sizeField.GetValue(manager);
            }
            public void Prepare(Vector3 centre, float halfSize) { preparedCentre = centre; preparedHalfSize = halfSize; }
            public void Apply()
            {
                camera.transform.position = new Vector3(preparedCentre.x, preparedCentre.y + 1000, preparedCentre.z);
                camera.transform.rotation = Quaternion.Euler(90, 0, 0);
                camera.orthographicSize = preparedHalfSize;
                transformField.SetValue(manager, camera.transform);
                halfSizeField.SetValue(manager, new float2(preparedHalfSize, preparedHalfSize));
                sizeField.SetValue(manager, new float2(preparedHalfSize * 2, preparedHalfSize * 2));
            }
            public void Restore()
            {
                if (camera != null) { camera.transform.position = position; camera.transform.rotation = rotation; camera.orthographicSize = size; }
                if (manager == null) return;
                transformField.SetValue(manager, previousTransform); halfSizeField.SetValue(manager, previousHalfSize); sizeField.SetValue(manager, previousSize);
            }
        }
    }

    /// <summary>Releases only our generated assets when their owning scene disappears.</summary>
    public sealed class ProofSceneGeometryLifetime : MonoBehaviour
    {
        internal Action BeforeRelease;
        internal List<Object> Assets;
        private void OnDestroy()
        {
            if (BeforeRelease != null) BeforeRelease();
            if (Assets == null) return;
            foreach (var asset in Assets) if (asset != null) Object.Destroy(asset);
            Assets.Clear();
        }
    }
}
