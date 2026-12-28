using System;
using System.Collections.Generic;

namespace CircuitSuperExpand.TrackFormat
{
    [Serializable] public sealed class PitLane
    {
        public bool enabled;
        public float width = 8;
        // Open centreline, including the road joins. The adapter supplies spline handles.
        public Point3[] points;
        public Spawn[] stalls;
        public int entryPointIndex, exitPointIndex;
    }
    [Serializable] public sealed class CutZone
    {
        public string id;
        public Point3 position;
        public float width, length, yaw;
        public float slowdownSeconds = 2, lapTimePenalty = 2;
    }
    [Serializable] public sealed class TrackRaceFeatures
    {
        public PitLane pitLane;
        public CutZone[] cutZones;
    }

    public static class RaceFeatureRules
    {
        public static float Length(Point3[] points, bool closed)
        {
            float total = 0;
            for (int i = 0; i < points.Length - (closed ? 0 : 1); i++) total += Distance(points[i], points[(i + 1) % points.Length]);
            return total;
        }
        public static float Distance(Point3 a, Point3 b)
        { double x = a.x - b.x, z = a.z - b.z; return (float)Math.Sqrt(x * x + z * z); }
        public static float DistanceToLane(Point3 p, Point3[] points)
        {
            float best = float.MaxValue;
            for (int i = 1; i < points.Length; i++)
            {
                var a = points[i - 1]; var b = points[i];
                float x = b.x - a.x, z = b.z - a.z, denominator = x * x + z * z;
                float t = denominator > 0 ? Math.Max(0, Math.Min(1, ((p.x - a.x) * x + (p.z - a.z) * z) / denominator)) : 0;
                best = Math.Min(best, Distance(p, new Point3(a.x + x * t, 0, a.z + z * t)));
            }
            return best;
        }
        public static void Validate(TrackData data, RoadRibbonMesh road, List<string> errors)
        {
            var f = data.raceFeatures;
            if (f == null) { errors.Add("Schema 4 race features are missing."); return; }
            var zones = f.cutZones;
            if (zones == null || zones.Length > 128) errors.Add("Declare 0–128 corner-cut zones.");
            else
            {
                var ids = new HashSet<string>();
                foreach (var z in zones)
                {
                    if (z == null || string.IsNullOrWhiteSpace(z.id) || z.id.Length > 64 || !ids.Add(z.id)) { errors.Add("Corner-cut zones require unique IDs."); continue; }
                    if (!Flat(z.position) || !Dimension(z.width, 1, 100) || !Dimension(z.length, 1, 100) || !PackageRules.Finite(z.yaw)
                        || !Dimension(z.slowdownSeconds, .1f, 20) || !Dimension(z.lapTimePenalty, .1f, 60)) { errors.Add("Invalid corner-cut zone: " + z.id); continue; }
                    if (!FeatureRules.FootprintInside(data.features.recoveryBounds, z.position, z.width, z.length, z.yaw)) errors.Add("Corner-cut zone leaves recovery bounds: " + z.id);
                    // Check the entire convex trigger against every road triangle, with a car-width margin.
                    if (OverlapsRoad(road, z.position, z.width + 2, z.length + 2, z.yaw)) errors.Add("Corner-cut zone must clear the racing surface by one unit: " + z.id);
                }
            }
            var pit = f.pitLane;
            if (pit == null || !pit.enabled) return;
            if (!Dimension(pit.width, 6, 20) || pit.points == null || pit.points.Length < 4 || pit.points.Length > 128)
            { errors.Add("Pit lane needs 4–128 points and width 6–20."); return; }
            int n = data.centreline.Length;
            if (pit.entryPointIndex < 0 || pit.entryPointIndex >= n || pit.exitPointIndex < 0 || pit.exitPointIndex >= n || pit.entryPointIndex == pit.exitPointIndex)
                errors.Add("Pit entry/exit must be distinct centreline indices.");
            else if (Distance(pit.points[0], data.centreline[pit.entryPointIndex]) > .1f || Distance(pit.points[pit.points.Length - 1], data.centreline[pit.exitPointIndex]) > .1f)
                errors.Add("Pit lane endpoints must join the selected road points.");
            for (int i = 0; i < pit.points.Length; i++)
            {
                if (!Flat(pit.points[i]) || !data.features.recoveryBounds.Contains(pit.points[i], pit.width / 2 + 1)) errors.Add("Pit lane leaves supported recovery area.");
                if (i > 0 && Distance(pit.points[i - 1], pit.points[i]) < 1) errors.Add("Degenerate pit lane segment.");
            }
            if (pit.stalls == null || pit.stalls.Length != 12) { errors.Add("An enabled pit lane requires exactly 12 pit stalls."); return; }
            for (int i = 0; i < pit.stalls.Length; i++)
            {
                var s = pit.stalls[i];
                if (!Flat(s.position) || !PackageRules.Finite(s.yaw) || DistanceToLane(s.position, pit.points) > pit.width / 2 - 2)
                    errors.Add("Pit stall must be supported by the pit road: " + i);
                if (FeatureRules.InsideRoad(road, s.position)) errors.Add("Pit stalls must be separate from the racing surface.");
                for (int j = 0; j < i; j++) if (Distance(s.position, pit.stalls[j].position) < 7) errors.Add("Pit stalls need at least seven units of separation.");
                foreach (var o in data.features.objects)
                    if ((o.kind == "barrier" || o.kind == "kerb" || o.physics == PropPhysics.Solid) && FeatureRules.InFootprint(s.position, o.position, o.size.x, o.size.z, o.yaw, 3)) errors.Add("Solid object obstructs pit stall: " + i);
                if (zones != null) foreach (var z in zones) if (z != null && FeatureRules.InFootprint(s.position, z.position, z.width, z.length, z.yaw, 3)) errors.Add("Corner-cut zone obstructs pit stall: " + i);
            }
            if(errors.Count==0)
            {
                var pitRoad=PitRoadBuilder.Build(pit,data);
                foreach(var item in data.features.objects)
                {
                    float margin=FeatureRules.PlacementRoadClearance(item);
                    if(margin>=0&&OverlapsRoad(pitRoad,item.position,item.size.x+margin*2,item.size.z+margin*2,item.yaw))
                        errors.Add("Decoration obstructs the pit route: "+item.id);
                }
            }
        }
        private static bool Flat(Point3 p) { return FeatureRules.Point(p) && Math.Abs(p.y) < .001f; }
        private static bool Dimension(float v, float min, float max) { return PackageRules.Finite(v) && v >= min && v <= max; }
        public static bool OverlapsRoad(RoadRibbonMesh road, Point3 p, float width, float length, float yaw)
        {
            double a = yaw * Math.PI / 180, c = Math.Cos(a), s = Math.Sin(a);
            for (int i = 0; i < road.Triangles.Length; i += 3)
            {
                var t = new Point3[3];
                for (int j = 0; j < 3; j++) { var v = road.Vertices[road.Triangles[i + j]]; double x = v.x - p.x, z = v.z - p.z; t[j] = new Point3((float)(c*x-s*z),0,(float)(s*x+c*z)); }
                if (Separates(t, 1, 0, width, length) || Separates(t, 0, 1, width, length)) continue;
                bool separate = false;
                for (int j = 0; j < 3; j++) { var u=t[j]; var v=t[(j+1)%3]; if (Separates(t, -(v.z-u.z), v.x-u.x, width, length)) { separate=true; break; } }
                if (!separate) return true;
            }
            return false;
        }
        private static bool Separates(Point3[] t, double x, double z, float w, float l)
        {
            double lo=double.MaxValue, hi=double.MinValue;
            foreach (var v in t) { double p=v.x*x+v.z*z; lo=Math.Min(lo,p); hi=Math.Max(hi,p); }
            double radius=Math.Abs(x)*w/2+Math.Abs(z)*l/2;
            return lo >= radius-.0001 || hi <= -radius+.0001;
        }
    }
}
