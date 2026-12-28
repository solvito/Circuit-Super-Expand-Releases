using System;
using System.Linq;
using System.Collections.Generic;
using CircuitSuperExpand.TrackFormat;
using CircuitSuperstars;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    public sealed partial class ProofSceneGeometry
    {
        private RoadQuery sceneryRoad, sceneryPit;
        internal GameObject KerbRoot { get; private set; }
        private RoadRibbonMesh pitSurface;
        private SurfacePatch[] sceneryPatches;
        private const float PatchThickness = .02f;
        private const float PatchCenterLift = .02f;

        // Authored scenery uses y=0 as its support plane. Keep offsets above
        // that plane (seating tiers, roofs, signs) relative to the local surface.
        private Vector3 SceneryPosition(Point3 position)
        {
            float height = sceneryRoad.Contains(position) || sceneryPit?.Contains(position) == true
                ? 0 : KerbRampBuilder.RunoffHeight;
            foreach (var patch in sceneryPatches)
                if (FeatureRules.InFootprint(position, patch.position, patch.width, patch.length, patch.yaw))
                    height = Math.Max(height, patch.position.y + PatchCenterLift + PatchThickness / 2);
            return V(position) + Vector3.up * (height + GroundAltitude(position.x,position.z));
        }

        private Vector3 FeaturePosition(PrimitivePlacement placement)
        {
            if (placement.kind == "barrier" || placement.kind == "kerb"
                || NativePropCatalog.Find(placement.kind)?.roadMarking == true)
                return Graded(placement.position);
            return SceneryPosition(placement.position);
        }

        private void BuildAuthoredFeatures(TrackData data, RoadRibbonMesh road, Shader shader, int groundLayer, int wallLayer)
        {
            // All roles use one physical construction path. A headless role
            // skips presentation inside the builders, never collision content.
            sceneryRoad = new RoadQuery(road);
            var pit = data.raceFeatures?.pitLane;
            pitSurface = pitSurface ?? (pit?.enabled == true ? PitRoadBuilder.BuildSurface(pit, data) : null);
            sceneryPit = pitSurface == null ? null : new RoadQuery(pitSurface);
            sceneryPatches = data.features?.surfacePatches ?? Array.Empty<SurfacePatch>();
            slowdownBoundaryLayout = SlowdownBoundaryMarkers.Build(data);
            BuildFeatures(data.features, shader, groundLayer, wallLayer, data.visualScenery?.concealedBarriers);
            if (!physicsOnly)
                PaintSlowdownEdges(shader, groundLayer);
            BuildSlowdownBoundaryVisuals(wallLayer);
        }

        private void BuildFeatures(TrackFeatures features, Shader shader, int groundLayer, int wallLayer, string[] concealedBarriers)
        {
            if (features == null) return; // Explicit legacy schema-1 route.
            int raceLayer = LayerMask.NameToLayer("RaceSystems"), playerLayer = LayerMask.NameToLayer("Player");
            if (raceLayer != 16 || playerLayer != 9 || Physics.GetIgnoreLayerCollision(raceLayer, playerLayer))
                throw new InvalidOperationException("Native RaceSystems/Player trigger collision configuration is incompatible.");
            var allowed = Child("Authored allowed recovery area", Root.transform);
            allowed.layer = raceLayer;
            var r = features.recoveryBounds;
            // Native exclusive trigger exits can also occur when the vehicle's
            // collider/layer is changed at countdown or recovery. Those are not
            // physical boundary crossings. Verify actual XZ position, then use
            // the same native recovery notification without moving the vehicle.
            var recovery = allowed.AddComponent<PackageRecoveryArea>();
            recovery.Bounds = r; recovery.Origin = WorldOrigin; recovery.Loops=features.recoveryLoops;
            if(!physicsOnly&&features.drivingCameraDistanceScale!=0&&features.drivingCameraDistanceScale!=1)
                allowed.AddComponent<PackageDrivingCamera>().Scale=features.drivingCameraDistanceScale;
            if(!physicsOnly)BuildGrandstands(features.objects,shader,wallLayer);
            GameObject kerbs = null;
            foreach (var placement in features.objects)
            {
                if(IsGrandstandPart(placement))continue;
                if(NativePropCatalog.Find(placement.kind)!=null){BuildNativeProp(placement,wallLayer);continue;}
                if(placement.physics==PropPhysics.Solid)
                {
                    var colliderRoot=Child(placement.id+" - solid footprint",Root.transform);
                    colliderRoot.transform.localPosition=FeaturePosition(placement);
                    colliderRoot.transform.localRotation=Quaternion.Euler(0,placement.yaw,0);
                    AddPropCollider(colliderRoot,placement,wallLayer);
                }
                if (FeatureRules.IsDecoration(placement.kind))
                {
                    if(!physicsOnly)BuildDecoration(placement, wallLayer);
                    else if(placement.kind=="limit-post")BuildLimitPostTrigger(placement);
                    continue;
                }
                var primitive = Primitive(placement.kind == "scenery-cylinder" ? PrimitiveType.Cylinder : PrimitiveType.Cube,
                    placement.id + " - " + placement.kind, FeaturePosition(placement), V(placement.size), placement.yaw,
                    placement.kind == "kerb" ? groundLayer : wallLayer, shader,
                    new Color(placement.color.x, placement.color.y, placement.color.z, 1));
                // Unity cylinder height is 2; package size is its full dimensions.
                if (placement.kind == "scenery-cylinder") primitive.transform.localScale = new Vector3(placement.size.x, placement.size.y / 2, placement.size.z);
                if (placement.kind == "kerb")
                {
                    if (kerbs == null)
                    {
                        kerbs = Child("Authored kerb surfaces", Root.transform);
                        KerbRoot = kerbs;
                        AttachStaticImpact(kerbs, KerbImpact);
                    }
                    primitive.transform.SetParent(kerbs.transform, false);
                    primitive.AddComponent<DrivingSurfaceMaterialComponent>().surfaceMaterialDescriptor = Surface("drivingsurfacematerial-tarmac");
                    if(elevation != null || KerbRampBuilder.Enabled(placement))BuildRampedKerb(primitive,placement);
                }
                else if (placement.kind == "barrier")
                {
                    primitive.tag = "HardEnvironment";
                    if(elevation != null || (placement.barrierProfile!=null && placement.barrierProfile.Length==4)) BuildMiteredBarrier(primitive,placement);
                    ApplyBarrierContact(primitive);
                    if (!physicsOnly && concealedBarriers != null && Array.IndexOf(concealedBarriers, placement.id) >= 0)
                        primitive.GetComponent<Renderer>().enabled = false;
                }
                else { var collider = primitive.GetComponent<Collider>(); collider.enabled = false; UnityEngine.Object.Destroy(collider); }
            }
            foreach (var patch in features.surfacePatches)
            {
                // A 3cm raised original box gives wheel rays an unambiguous hit.
                var obj = Primitive(PrimitiveType.Cube, patch.id + " - " + patch.surfaceId,
                    V(patch.position) + Vector3.up * PatchCenterLift, new Vector3(patch.width, PatchThickness, patch.length), patch.yaw,
                    groundLayer, shader, SurfaceColor(patch.surfaceId));
                obj.AddComponent<DrivingSurfaceMaterialComponent>().surfaceMaterialDescriptor = Surface(patch.surfaceId);
                AttachSurfaceImpact(obj, patch.surfaceId);
                ApplySurfaceMaterial(obj,patch.surfaceId);
            }
            if (features.cameraPositionBounds.enabled)
            {
                var bounds = features.cameraPositionBounds;
                var helper = Child("Camera-position bounding volume", Root.transform);
                helper.layer = 2; // Built-in Ignore Raycast; trigger, no recovery handler.
                var box = helper.AddComponent<BoxCollider>(); box.isTrigger = true;
                box.center = (V(bounds.min) + V(bounds.max)) / 2; box.size = V(bounds.max) - V(bounds.min);
                var adapter = helper.AddComponent<PackageCameraBounds>(); adapter.Volume = box;
            }
        }
        private GameObject Primitive(PrimitiveType type, string name, Vector3 position, Vector3 size, float yaw, int layer, Shader shader, Color color)
        {
            // Headless and interactive peers share the complete feature builder.
            // Only the primitive's render material differs by role.
            if(physicsOnly)return PhysicsOnlyPrimitive(type,name,position,size,yaw,layer);
            var obj = GameObject.CreatePrimitive(type); obj.name = name; obj.transform.SetParent(Root.transform, false);
            obj.transform.localPosition = position; obj.transform.localScale = size; obj.transform.localRotation = Quaternion.Euler(0, yaw, 0); obj.layer = layer;
            var material = Own(new Material(shader) { name = "CSE primitive material" });
            material.SetColor("_BaseColor", color); if (material.HasProperty("_Smoothness")) material.SetFloat("_Smoothness", .05f);
            if(material.HasProperty("_BaseMap")) {material.SetTexture("_BaseMap",SurfaceMaterial("drivingsurfacematerial-tarmac").GetTexture("_MainTexture"));material.SetTextureScale("_BaseMap",new Vector2(2,2));}
            obj.GetComponent<Renderer>().sharedMaterial = material;
            return obj;
        }
        private static DrivingSurfaceMaterialDescriptor Surface(string id)
        {
            var result = DrivingSurfaceMaterialDescriptors.All.SingleOrDefault(s => s != null && s.name == id);
            if (result == null) throw new InvalidOperationException("Installed driving surface not loaded: " + id);
            return result;
        }
        private static Color SurfaceColor(string id)
        {
            if (id.EndsWith("snow") || id.EndsWith("ice")) return new Color(.7f, .85f, .9f);
            if (id.EndsWith("grass")) return new Color(.16f, .28f, .12f);
            if (id.EndsWith("tarmac")) return new Color(.22f, .24f, .27f);
            return new Color(.5f, .36f, .2f);
        }
    }

}
