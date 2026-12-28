using System;
using System.Collections.Generic;

namespace CircuitSuperExpand.TrackFormat
{
    [Serializable] public sealed class RectXZ
    {
        public float minX, minZ, maxX, maxZ;
        public bool Contains(Point3 p, float inset = 0)
        { return p.x >= minX + inset && p.x <= maxX - inset && p.z >= minZ + inset && p.z <= maxZ - inset; }
    }
    public enum PropPhysics { Default, None, Solid, Movable }

    [Serializable] public sealed class PrimitivePlacement
    {
        public string id, kind;
        public Point3 position, size, color;
        public float yaw;
        public PropPhysics physics;
        public bool customPaint;
        // Four normalized XZ corners, counterclockwise; optional mitered barrier.
        public Point3[] barrierProfile;
        public KerbProfile kerbProfile;
    }
    [Serializable] public sealed class KerbProfile
    {
        public bool enabled;
        public float startHeight=1,endHeight=1;
        // Optional convex, counterclockwise footprint within the original box.
        // Kept separately from the taper so trimming a join preserves its grade.
        public Point3[] outline;
        // Triples (x coefficient, z coefficient, intercept) in local box
        // coordinates. The lowest plane is the normalized top surface.
        public float[] roofPlanes;
    }
    [Serializable] public sealed class SurfacePatch
    {
        public string id, surfaceId;
        public Point3 position;
        public float width, length, yaw;
    }
    [Serializable] public sealed class CameraPositionBounds
    {
        public bool enabled;
        public Point3 min, max;
    }
    [Serializable] public sealed class TrackFeatures
    {
        public RectXZ groundBounds, recoveryBounds;
        public Spawn lapRestart;
        public PrimitivePlacement[] objects;
        public SurfacePatch[] surfacePatches;
        public CameraPositionBounds cameraPositionBounds;
        public BarrierBoundary[] recoveryLoops;
        // Zero means the native default for older assets.
        public float drivingCameraDistanceScale;
        public RoadAppearance roadAppearance;
        public BrakeMarker[] brakeMarkers;
    }
    [Serializable] public sealed class RoadAppearance
    { public bool enabled; public float edgeLineWidth=.18f,shoulderWidth=1.1f; }
    [Serializable] public sealed class BarrierBoundary { public Point3[] points; }

    public static class BarrierGeometry
    {
        public static bool UsesExtendedFeatures(TrackData data)
        {
            var f=data==null?null:data.features;
            if(f==null)return false;
            if(f.drivingCameraDistanceScale!=0 || (f.recoveryLoops!=null && f.recoveryLoops.Length>0))return true;
            if(f.objects!=null)foreach(var o in f.objects)if(o!=null&&o.barrierProfile!=null&&o.barrierProfile.Length>0)return true;
            return false;
        }
        public static Point3[] Footprint(PrimitivePlacement o)
        {
            var profile=o.barrierProfile;
            if(KerbRampBuilder.HasOutline(o))profile=o.kerbProfile.outline;
            if(profile==null||profile.Length<3)profile=new[]{new Point3(-.5f,0,-.5f),new Point3(.5f,0,-.5f),new Point3(.5f,0,.5f),new Point3(-.5f,0,.5f)};
            var result=new Point3[profile.Length];double a=o.yaw*Math.PI/180,c=Math.Cos(a),s=Math.Sin(a);
            for(int i=0;i<profile.Length;i++){double x=profile[i].x*o.size.x,z=profile[i].z*o.size.z;result[i]=new Point3(o.position.x+(float)(c*x+s*z),0,o.position.z+(float)(-s*x+c*z));}
            return result;
        }
        // Even/odd containment supports the outside ring and all infield holes.
        public static bool Contains(BarrierBoundary[] loops,Point3 p)
        {
            if(loops==null||loops.Length==0)return true;
            bool inside=false;
            foreach(var loop in loops)
            {
                var v=loop.points;
                for(int i=0,j=v.Length-1;i<v.Length;j=i++)
                    if((v[i].z>p.z)!=(v[j].z>p.z) && p.x<(v[j].x-v[i].x)*(double)(p.z-v[i].z)/(v[j].z-v[i].z)+v[i].x)inside=!inside;
            }
            return inside;
        }
        public static void Validate(TrackData data,List<string> errors)
        {
            var f=data.features;
            if(f.drivingCameraDistanceScale!=0&&(!PackageRules.Finite(f.drivingCameraDistanceScale)||f.drivingCameraDistanceScale<.5f||f.drivingCameraDistanceScale>1.5f))errors.Add("Driving camera distance scale must be 0 (native default) or 0.5–1.5.");
            foreach(var o in f.objects??new PrimitivePlacement[0])
            {
                if(o==null||o.barrierProfile==null||o.barrierProfile.Length==0)continue;
                if(o.kind!="barrier"||o.barrierProfile.Length!=4){errors.Add("Miter profiles require four barrier corners.");continue;}
                var v=o.barrierProfile;bool valid=true;
                for(int i=0;i<4;i++)
                {
                    var a=v[i];var b=v[(i+1)%4];var c=v[(i+2)%4];
                    if(!FeatureRules.Point(a)||Math.Abs(a.y)>.0001f||Math.Abs(a.x)>2||Math.Abs(a.z)>2||(b.x-a.x)*(c.z-b.z)-(b.z-a.z)*(c.x-b.x)<=.000001f)valid=false;
                }
                if(!valid)errors.Add("Barrier miter profile must be finite, convex and counterclockwise: "+o.id);
                if(f.groundBounds!=null)foreach(var p in Footprint(o))if(!f.groundBounds.Contains(p))errors.Add("Mitered barrier leaves the ground: "+o.id);
            }
            var loops=f.recoveryLoops;if(loops==null||loops.Length==0)return;
            bool ok=loops.Length<=32;
            foreach(var loop in loops)
            {
                if(loop==null||loop.points==null||loop.points.Length<3||loop.points.Length>4096){ok=false;continue;}
                foreach(var p in loop.points)if(!FeatureRules.Point(p)||Math.Abs(p.y)>.0001f||f.recoveryBounds==null||!f.recoveryBounds.Contains(p))ok=false;
            }
            if(!ok){errors.Add("Recovery loops require valid flat polygons inside recovery bounds.");return;}
            foreach(var p in data.centreline??new Point3[0])if(!Contains(loops,p)){errors.Add("Recovery loops must include the whole racing route.");break;}
            foreach(var s in data.spawns??new Spawn[0])if(!Contains(loops,s.position))errors.Add("Recovery loops exclude a grid marker.");
            if(data.raceFeatures!=null&&data.raceFeatures.pitLane!=null&&data.raceFeatures.pitLane.enabled)
                foreach(var p in data.raceFeatures.pitLane.points??new Point3[0])if(!Contains(loops,p)){errors.Add("Recovery loops exclude the pit lane.");break;}
        }
    }

    // Reusable boundary processing. Never treats collider/layer changes as exits.
    public sealed class RecoveryAreaState
    {
        private bool seenInside, notified;
        public bool Observe(RectXZ bounds, Point3 localPosition, bool racing)
        { return Observe(bounds.Contains(localPosition),racing); }
        public bool Observe(bool inside, bool racing)
        {
            if (!racing) { seenInside = false; notified = false; return false; }
            if (inside) { seenInside = true; notified = false; return false; }
            if (!seenInside || notified) return false;
            notified = true; return true;
        }
    }

    public static class FeatureRules
    {
        // Named adapters use visuals from the locally installed, pinned game.
        // Packages carry placements only; no recovered meshes or materials.
        public static bool IsDecoration(string kind)
        { return kind == "tree-pine" || kind == "tree-birch" || kind == "spectator" || kind == "limit-post" || NativePropCatalog.Find(kind)!=null; }
        public static bool HasDecorations(TrackData data)
        {
            if (data == null || data.features == null || data.features.objects == null) return false;
            foreach (var item in data.features.objects) if (item != null && IsDecoration(item.kind)) return true;
            return false;
        }
        // Installed bundle SHA256 1862f633...68273. IDs only, no proprietary settings/assets.
        public static readonly string[] SurfaceIds = {
            "drivingsurfacematerial-tarmac", "drivingsurfacematerial-dusty-tarmac",
            "drivingsurfacematerial-dirt", "drivingsurfacematerial-dirt-loose",
            "drivingsurfacematerial-grass", "drivingsurfacematerial-gravel",
            "drivingsurfacematerial-mud", "drivingsurfacematerial-snow", "drivingsurfacematerial-ice"
        };
        public static bool KnownSurface(string id) { return Array.IndexOf(SurfaceIds, id) >= 0; }
        public static bool Point(Point3 p) { return Number(p.x) && Number(p.y) && Number(p.z); }
        private static bool Number(float v) { return PackageRules.Finite(v) && Math.Abs(v) <= 10000; }
        public static bool Rect(RectXZ r)
        { return r != null && Number(r.minX) && Number(r.minZ) && Number(r.maxX) && Number(r.maxZ)
            && r.maxX - r.minX >= 10 && r.maxZ - r.minZ >= 10 && r.maxX - r.minX <= 2000 && r.maxZ - r.minZ <= 2000; }

        public static void Validate(TrackData data, List<string> errors)
        {
            var f = data.features;
            if (f == null) { errors.Add("Schema 2 features are missing."); return; }
            BarrierGeometry.Validate(data,errors);
            BrakeMarkerRules.Validate(data,errors);
            var appearance=f.roadAppearance;
            if(appearance!=null&&appearance.enabled&&(!PackageRules.Finite(appearance.edgeLineWidth)||appearance.edgeLineWidth<.05f||appearance.edgeLineWidth>.5f||!PackageRules.Finite(appearance.shoulderWidth)||appearance.shoulderWidth<.25f||appearance.shoulderWidth>3))errors.Add("Road edge lines require width 0.05–0.5 and dirt shoulders width 0.25–3.");
            bool bounds = Rect(f.groundBounds) && Rect(f.recoveryBounds);
            if (!bounds) errors.Add("Ground and allowed recovery rectangles need finite dimensions of 10–2000 units.");
            else
            {
                if (!f.groundBounds.Contains(new Point3(f.recoveryBounds.minX, 0, f.recoveryBounds.minZ), 2)
                    || !f.groundBounds.Contains(new Point3(f.recoveryBounds.maxX, 0, f.recoveryBounds.maxZ), 2))
                    errors.Add("Recovery rectangle must sit at least two units inside the ground rectangle.");
                if (data.centreline != null) foreach (var p in data.centreline)
                    if (!f.recoveryBounds.Contains(p, data.roadWidth / 2 + 2)) { errors.Add("Road and supported spline recovery must fit inside the allowed rectangle with a two-unit margin."); break; }
                if (data.spawns != null) foreach (var s in data.spawns)
                    if (!f.recoveryBounds.Contains(s.position, 2)) errors.Add("Grid marker lies outside the allowed recovery area.");
            }
            if (!Point(f.lapRestart.position) || f.lapRestart.position.y < 0 || f.lapRestart.position.y > 5 || !Number(f.lapRestart.yaw)
                || (bounds && !f.recoveryBounds.Contains(f.lapRestart.position, 2))) errors.Add("Invalid lap-restart pose.");
            var ids = new HashSet<string>();
            if (f.objects == null || f.objects.Length > 4096) errors.Add("Declare 0–4096 primitive objects.");
            else foreach (var o in f.objects)
            {
                if (o == null) { errors.Add("Null primitive object."); continue; }
                Identity(o.id, ids, errors);
                if (o.kind != "barrier" && o.kind != "kerb" && o.kind != "scenery-box" && o.kind != "scenery-cylinder" && !IsDecoration(o.kind)) errors.Add("Unknown primitive kind: " + o.kind);
                if (!AllowsPropPhysics(o.kind,o.physics)) errors.Add("Unsupported physics for this object: " + o.id);
                if (o.customPaint && NativePropCatalog.Find(o.kind)?.supportsBodyPaint != true)
                    errors.Add("This object has no customizable body paint: " + o.id);
                if (!Point(o.position) || !Point(o.size) || !Number(o.yaw) || o.size.x < .1f || o.size.y < .02f || o.size.z < .1f
                    || o.size.x > 200 || o.size.y > 50 || o.size.z > 200 || o.position.y < -.1f || o.position.y > 100)
                    errors.Add("Invalid primitive pose/dimensions: " + o.id);
                if (!Point(o.color) || o.color.x < 0 || o.color.x > 1 || o.color.y < 0 || o.color.y > 1 || o.color.z < 0 || o.color.z > 1)
                    errors.Add("Primitive color must be RGB 0–1: " + o.id);
                if (o.kind == "kerb" && (o.size.y > .4f ||
                    Math.Abs(o.position.y - o.size.y / 2 - KerbRampBuilder.BaseHeight(o)) >
                        (KerbRampBuilder.HasRoof(o) ? .0001f : .01f)))
                    errors.Add("Kerb base must match its road or runoff height and be at most 0.4 units thick: " + o.id);
                if (o.kerbProfile?.roofPlanes?.Length > 0 && !KerbRampBuilder.ValidRoof(o))
                    errors.Add("Invalid kerb roof planes: " + o.id);
                var native=NativePropCatalog.Find(o.kind);
                if(o.kerbProfile!=null&&o.kerbProfile.enabled&&(o.kind!="kerb"||!PackageRules.Finite(o.kerbProfile.startHeight)||!PackageRules.Finite(o.kerbProfile.endHeight)||o.kerbProfile.startHeight<0||o.kerbProfile.startHeight>1||o.kerbProfile.endHeight<0||o.kerbProfile.endHeight>1))errors.Add("Kerb taper end heights must be 0–100% of a kerb's height: "+o.id);
                if(o.kerbProfile!=null&&o.kerbProfile.outline!=null&&o.kerbProfile.outline.Length>0&&(o.kind!="kerb"||!KerbRampBuilder.ValidOutline(o.kerbProfile.outline)))errors.Add("Kerb join outline must be convex, counterclockwise and inside its bounds: "+o.id);
                if (IsDecoration(o.kind) && (native==null||native.grounded) && Math.Abs(o.position.y - o.size.y / 2) > .01f && !IsRaisedSpectator(o))
                    errors.Add("Decoration bounds must sit on y=0: " + o.id);
                if(native!=null&&native.roadMarking&&(o.position.y<.01f||o.position.y>.1f||o.size.y>.1f))errors.Add("Road markings must sit 0.01–0.1 above the road: "+o.id);
                if (o.kind == "limit-post" && (o.size.x > 1 || o.size.z > 1 || o.size.y < .5f || o.size.y > 3))
                    errors.Add("Track-limit posts require a narrow, visible footprint: " + o.id);
                if (bounds && !FootprintInside(f.groundBounds, o.position, o.size.x, o.size.z, o.yaw)) errors.Add("Primitive extends outside generated ground: " + o.id);
            }
            if (f.surfacePatches == null || f.surfacePatches.Length > 256) errors.Add("Declare 0–256 surface patches.");
            else foreach (var p in f.surfacePatches)
            {
                if (p == null) { errors.Add("Null surface patch."); continue; }
                Identity(p.id, ids, errors);
                if (!KnownSurface(p.surfaceId)) errors.Add("Unknown patch surface: " + p.id);
                if (!Point(p.position) || Math.Abs(p.position.y) > .0001f || !Number(p.width) || !Number(p.length) || !Number(p.yaw)
                    || p.width < 1 || p.length < 1 || p.width > 200 || p.length > 200) errors.Add("Invalid flat surface patch: " + p.id);
                if (bounds && !FootprintInside(f.groundBounds, p.position, p.width, p.length, p.yaw)) errors.Add("Patch extends outside generated ground: " + p.id);
                foreach (var other in f.surfacePatches)
                    if (other != null && !ReferenceEquals(p, other) && PatchOverlaps(p, other)) { errors.Add("Surface patches overlap: " + p.id); break; }
            }
            var camera = f.cameraPositionBounds;
            if (camera == null) errors.Add("Declare camera-position bounds, with enabled=false when unused.");
            else if (camera.enabled && (!Point(camera.min) || !Point(camera.max) || camera.max.x - camera.min.x < 20
                || camera.max.z - camera.min.z < 20 || camera.max.y - camera.min.y < 50)) errors.Add("Invalid 3D camera-position volume.");
        }

        private static void Identity(string id, HashSet<string> ids, List<string> errors)
        { if (string.IsNullOrWhiteSpace(id) || id.Length > 64 || !ids.Add(id)) errors.Add("Object/patch IDs must be non-empty, unique and at most 64 characters."); }
        public static void ValidateGeometry(TrackData data, RoadRibbonMesh mesh, List<string> errors)
        {
            var f = data.features;
            if(f.roadAppearance!=null&&f.roadAppearance.enabled)
                try{RoadEdgeBuilder.Build(data);}catch(InvalidOperationException e){errors.Add("Road appearance: "+e.Message);}
            foreach (var vertex in mesh.Vertices)
                if (!f.recoveryBounds.Contains(vertex, 2)) { errors.Add("Generated road edge leaves the supported recovery area."); break; }
            var markers = new List<Spawn>(data.spawns) { f.lapRestart };
            foreach (var marker in markers)
            {
                if (!InsideRoad(mesh, marker.position)) errors.Add("Grid/lap-restart marker must be supported by the road footprint.");
                foreach (var o in f.objects)
                    if ((o.kind == "barrier" || o.kind == "kerb" || o.physics == PropPhysics.Solid) && InFootprint(marker.position, o.position, o.size.x, o.size.z, o.yaw, 2))
                        errors.Add("Solid object obstructs a grid/lap-restart marker: " + o.id);
                foreach (var p in f.surfacePatches)
                    if (InFootprint(marker.position, p.position, p.width, p.length, p.yaw, 2)) errors.Add("Surface patch obstructs a grid/lap-restart marker: " + p.id);
            }
            foreach (var o in f.objects)
            {
                float margin = PlacementRoadClearance(o);
                if (margin >= 0 && RaceFeatureRules.OverlapsRoad(mesh, o.position, o.size.x + margin * 2, o.size.z + margin * 2, o.yaw))
                {
                    errors.Add("Keep decorations clear of the road and legal kerb line: " + o.id);
                }
                if (o.kind == "kerb") foreach (var p in f.surfacePatches)
                    if (PatchOverlaps(p, new SurfacePatch { position = o.position, width = o.size.x, length = o.size.z, yaw = o.yaw })) errors.Add("Kerb and surface patch overlap: " + o.id);
            }
        }
        public static PropPhysics DefaultPropPhysics(string kind)
        {
            if (kind == "native-cone") return PropPhysics.Movable;
            return kind == "barrier" || kind == "kerb" || NativePropCatalog.Find(kind)?.solid == true
                ? PropPhysics.Solid : PropPhysics.None;
        }
        public static PropPhysics EffectivePropPhysics(PrimitivePlacement item)
        { return item.physics == PropPhysics.Default ? DefaultPropPhysics(item.kind) : item.physics; }
        public static bool IsRaisedSpectator(PrimitivePlacement item)
        {
            return item!=null && item.physics==PropPhysics.None &&
                item.position.y-item.size.y/2>.01f && NativePropCatalog.Find(item.kind)?.spectator==true;
        }
        public static bool AllowsPropPhysics(string kind, PropPhysics physics)
        {
            if (physics == PropPhysics.Default) return true;
            if (physics == PropPhysics.Movable) return kind == "native-cone";
            if (physics != PropPhysics.None && physics != PropPhysics.Solid) return false;
            var native = NativePropCatalog.Find(kind);
            return native != null ? !native.roadMarking : kind == "scenery-box" || kind == "scenery-cylinder"
                || kind == "tree-pine" || kind == "tree-birch" || kind == "spectator";
        }
        public static float PlacementRoadClearance(PrimitivePlacement item)
        {
            if (item.physics == PropPhysics.Solid && !IsDecoration(item.kind)) return 1;
            return IsDecoration(item.kind) ? DecorationRoadClearance(item.kind) : -1;
        }
        public static float DecorationRoadClearance(string kind)
        {
            var native=NativePropCatalog.Find(kind);
            if(native!=null&&(native.roadMarking||kind=="native-cone"))return -1;
            if(native!=null&&native.solid)return 1;
            return kind=="limit-post"?1:3;
        }
        public static bool InsideRoad(RoadRibbonMesh mesh, Point3 p)
        {
            for (int i = 0; i < mesh.Triangles.Length; i += 3)
            {
                Point3 a = mesh.Vertices[mesh.Triangles[i]], b = mesh.Vertices[mesh.Triangles[i + 1]], c = mesh.Vertices[mesh.Triangles[i + 2]];
                if (Side(a, b, p) <= .0001 && Side(b, c, p) <= .0001 && Side(c, a, p) <= .0001) return true;
            }
            return false;
        }
        private static double Side(Point3 a, Point3 b, Point3 p) { return (b.x - a.x) * (double)(p.z - a.z) - (b.z - a.z) * (double)(p.x - a.x); }
        public static bool FootprintInside(RectXZ bounds, Point3 p, float width, float length, float yaw)
        {
            double a = yaw * Math.PI / 180, c = Math.Cos(a), s = Math.Sin(a);
            double x = Math.Abs(c) * width / 2 + Math.Abs(s) * length / 2;
            double z = Math.Abs(s) * width / 2 + Math.Abs(c) * length / 2;
            return p.x - x >= bounds.minX && p.x + x <= bounds.maxX && p.z - z >= bounds.minZ && p.z + z <= bounds.maxZ;
        }
        public static bool InFootprint(Point3 point, Point3 center, float width, float length, float yaw, float padding = 0)
        {
            double a = yaw * Math.PI / 180, c = Math.Cos(a), s = Math.Sin(a), x = point.x - center.x, z = point.z - center.z;
            return Math.Abs(c * x - s * z) <= width / 2 + padding && Math.Abs(s * x + c * z) <= length / 2 + padding;
        }
        // SAT for oriented rectangle patches; touching edges are permitted.
        public static bool PatchOverlaps(SurfacePatch a, SurfacePatch b)
        {
            double aa = a.yaw * Math.PI / 180, ba = b.yaw * Math.PI / 180;
            double[] axes = { aa, aa + Math.PI / 2, ba, ba + Math.PI / 2 };
            foreach (double angle in axes)
            {
                double x = Math.Cos(angle), z = -Math.Sin(angle);
                double distance = Math.Abs((a.position.x - b.position.x) * x + (a.position.z - b.position.z) * z);
                double ra = Math.Abs(Math.Cos(aa) * x - Math.Sin(aa) * z) * a.width / 2 + Math.Abs(Math.Sin(aa) * x + Math.Cos(aa) * z) * a.length / 2;
                double rb = Math.Abs(Math.Cos(ba) * x - Math.Sin(ba) * z) * b.width / 2 + Math.Abs(Math.Sin(ba) * x + Math.Cos(ba) * z) * b.length / 2;
                if (distance >= ra + rb - .001) return false;
            }
            return true;
        }
    }
}
