using System;
using System.Globalization;

namespace CircuitSuperExpand.TrackFormat
{
    public static class ExpansionStartingGrid
    {
        public const int Standard = 12;
        public const int MinimumPaintedSlots = 20;
        public const int Maximum = 24;
        public const float PaintCenterAheadOfCar = 1.365f;

        // Existing exports contain two generations of explicitly numbered grid paint.
        // Resolve by slot ID so scenery reordering cannot change the starting order.
        public static Spawn[] Resolve(TrackData data, RoadRibbonMesh ribbon)
        {
            var original = data.spawns;
            if (original.Length != Standard || data.features?.objects == null ||
                data.raceFeatures?.pitLane?.enabled != true || data.raceFeatures.pitLane.stalls?.Length != Standard) return original;
            var slots = new PrimitivePlacement[Maximum];
            int painted = 0;
            foreach (var paint in data.features.objects)
            {
                if (paint?.kind != "native-grid-slot") continue;
                var id = paint.id ?? "";
                int suffix = id.LastIndexOf("-grid-", StringComparison.Ordinal);
                if (suffix < 0 || !int.TryParse(id.Substring(suffix + 6), NumberStyles.None,
                    CultureInfo.InvariantCulture, out int index)) return original;
                if (id.IndexOf("-reserved-grid-", StringComparison.Ordinal) >= 0) index--;
                if (index < 0 || index >= slots.Length || slots[index] != null) return original;
                slots[index] = paint;
                painted++;
            }
            if (painted < MinimumPaintedSlots) return original;
            for (int i = 0; i < painted; i++)
                if (slots[i] == null) return original;
            var road = new RoadQuery(ribbon);
            var starts = new Spawn[Maximum];
            var bodies = new SurfacePatch[Maximum];
            for (int i = 0; i < starts.Length; i++)
            {
                Spawn pose;
                if (i < painted)
                {
                    var paint = slots[i];
                    double yaw = paint.yaw * Math.PI / 180;
                    pose = new Spawn { yaw = paint.yaw, position = new Point3(
                        paint.position.x - (float)Math.Sin(yaw) * PaintCenterAheadOfCar, original[i % Standard].position.y,
                        paint.position.z - (float)Math.Cos(yaw) * PaintCenterAheadOfCar) };
                }
                else pose = NextRow(data.centreline, starts[i - 2]);
                double angle = pose.yaw * Math.PI / 180;
                var forward = new Point3((float)Math.Sin(angle), 0, (float)Math.Cos(angle));
                var center = pose.position;
                if (i < Standard && (SquaredDistance(center, original[i].position) > .0025f
                    || Math.Abs(Math.IEEERemainder(pose.yaw - original[i].yaw, 360)) > 1)) return original;
                if (road.FootprintClearance(center, forward, 1f, 2f) <= 0) return original;
                var body = new SurfacePatch { position = center, yaw = pose.yaw, width = 2, length = 4 };
                if (i >= Standard && Obstructed(data, body)) return original;
                for (int j = 0; j < i; j++)
                    if (SquaredDistance(center, starts[j].position) < 16 ||
                        FeatureRules.PatchOverlaps(body, bodies[j])) return original;
                starts[i] = i < Standard ? original[i] : pose;
                bodies[i] = body;
            }
            return starts;
        }

        private static bool Obstructed(TrackData data, SurfacePatch body)
        {
            bool Overlaps(Point3 position, float width, float length, float yaw)
            {
                if (!FeatureRules.InFootprint(body.position, position, width, length, yaw, 2.24f)) return false;
                return FeatureRules.PatchOverlaps(body, new SurfacePatch { position = position, yaw = yaw, width = width, length = length });
            }
            foreach (var p in data.features.objects)
                if ((p.kind == "barrier" || p.kind == "kerb" || p.physics == PropPhysics.Solid) &&
                    Overlaps(p.position, p.size.x, p.size.z, p.yaw)) return true;
            foreach (var p in data.features.surfacePatches ?? Array.Empty<SurfacePatch>())
                if (Overlaps(p.position, p.width, p.length, p.yaw)) return true;
            foreach (var z in data.raceFeatures.cutZones ?? Array.Empty<CutZone>())
                if (Overlaps(z.position, z.width, z.length, z.yaw)) return true;
            return false;
        }

        // Walk the road backwards so the last two rows also fit a curved grid.
        private static Spawn NextRow(Point3[] road, Spawn previous)
        {
            int segment = 0;
            double best = double.MaxValue, fraction = 0;
            for (int i = 0; i < road.Length; i++)
            {
                double distance = AiSpeedProfile.PointSegmentDistance(previous.position, road[i], road[(i + 1) % road.Length], out double t);
                if (distance < best) { best = distance; fraction = t; segment = i; }
            }
            var a = road[segment];
            var b = road[(segment + 1) % road.Length];
            double length = Math.Sqrt(SquaredDistance(a, b));
            double side = ((previous.position.x - a.x) * (b.z - a.z) - (previous.position.z - a.z) * (b.x - a.x)) / length;
            double travel = fraction * length - 6.5;
            while (travel < 0)
            {
                segment = (segment + road.Length - 1) % road.Length;
                b = a;
                a = road[segment];
                length = Math.Sqrt(SquaredDistance(a, b));
                travel += length;
            }
            double x = (b.x - a.x) / length, z = (b.z - a.z) / length;
            return new Spawn { yaw = (float)(Math.Atan2(x, z) * 180 / Math.PI), position = new Point3(
                (float)(a.x + x * travel + z * side), previous.position.y, (float)(a.z + z * travel - x * side)) };
        }

        private static float SquaredDistance(Point3 a, Point3 b)
        {
            float x = a.x - b.x, z = a.z - b.z;
            return x * x + z * z;
        }

    }
}
