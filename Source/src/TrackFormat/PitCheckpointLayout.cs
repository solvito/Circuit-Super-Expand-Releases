using System;
using System.Collections.Generic;
using System.Linq;

namespace CircuitSuperExpand.TrackFormat
{
    public static class PitCheckpointLayout
    {
        private const float EdgeMargin = .25f;

        public static Checkpoint[] Build(TrackData track, RoadRibbonMesh mainRoad, out int unresolved)
        {
            unresolved = -1;
            var pit = track.raceFeatures?.pitLane;
            if (pit == null || !pit.enabled) return track.checkpoints;

            var gates = (Checkpoint[])track.checkpoints.Clone();
            var pitRoad = PitRoadBuilder.Build(pit, track);
            int count = track.centreline.Length;
            int span = (pit.exitPointIndex - pit.entryPointIndex + count) % count;
            var ordered = Enumerable.Range(0, gates.Length)
                .Select(i => new { index = i, distance = (gates[i].pointIndex - pit.entryPointIndex + count) % count })
                .Where(gate => gate.distance <= span).OrderBy(gate => gate.distance).ToArray();

            var paths = PitPaths(pit, pitRoad);
            var stations = paths.Select(Distances).ToArray();
            var last = new float[paths.Length];
            var next = new float[paths.Length];
            int previous = -1;
            foreach (var entry in ordered)
            {
                var gate = gates[entry.index];
                float spacing = previous < 0 ? 0 : Math.Min(3, .5f * RaceFeatureRules.Distance(
                    track.centreline[gate.pointIndex], track.centreline[gates[previous].pointIndex]));
                if (!TryOrderGate(track, mainRoad, pitRoad, gate, paths, stations, last, next, spacing, previous >= 0, out gates[entry.index]))
                {
                    unresolved = entry.index;
                    return track.checkpoints;
                }
                Array.Copy(next, last, next.Length);
                previous = entry.index;
            }
            return gates;
        }

        // Each reviewed path crossed beyond a native timing box. The expected
        // endpoints bind the correction to the gate that was actually reviewed.
        private static readonly (string track, int pointIndex, Point3 begin, Point3 end,
            float extendBegin, float extendEnd)[] ReviewedRunoff =
        {
            ("cse.interlagos", 243, new Point3(-75.76733f, 0, -69.77398f), new Point3(-75.32438f, 0, -51.779434f), 0, 2.63f),
            ("cse.phillip-island", 185, new Point3(-53.451477f, 0, 79.14718f), new Point3(-48.667862f, 0, 96.4999f), 0, 6.65f),
            ("cse.road-america", 215, new Point3(90.45727f, 0, -63.99723f), new Point3(107.812645f, 0, -68.7712f), 0, 2.58f),
            ("cse.silverstone", 151, new Point3(29.034565f, 0, 144.69472f), new Point3(30.123177f, 0, 162.66176f), 2.29f, 0),
            ("cse.starter-oval", 16, new Point3(-53, 0, 0), new Point3(-67, 0, 0), 0, 11.25f),
            ("cse.track.20b4c410cb60", 49, new Point3(-84.20398f, 0, -108.08322f), new Point3(-81.903435f, 0, -81.65316f), 0, 19.19f),
            ("cse.track.20b4c410cb60", 85, new Point3(-183.72185f, 0, -10.525535f), new Point3(-151.92148f, 0, -8.136277f), 0, 10.63f),
            ("cse.track.33e6f63aeff7", 0, new Point3(49.989f, 0, 0), new Point3(67.989f, 0, 0), 10.5f, 17.44f),
            ("cse.track.33e6f63aeff7", 77, new Point3(-51, 0, 0), new Point3(-69, 0, 0), 0, 11.25f),
            ("cse.watkins-glen", 145, new Point3(127.17664f, 0, -154.28082f), new Point3(112.12896f, 0, -144.4032f), 0, 3.25f),
            ("cse.watkins-glen", 237, new Point3(66.65139f, 0, -212.23882f), new Point3(75.60348f, 0, -196.62279f), 0, 3.34f)
        };

        public static Checkpoint[] CoverReviewedRaceRunoff(string trackId, TrackData track, RoadRibbonMesh mainRoad,
            Checkpoint[] gates)
        {
            var covered = gates;
            var pit = track.raceFeatures?.pitLane;
            RoadRibbonMesh pitRoad = null;
            foreach (var review in ReviewedRunoff)
            {
                if (review.track != trackId) continue;
                int index = Array.FindIndex(gates, candidate => candidate.pointIndex == review.pointIndex);
                if (index < 0) continue;
                var gate = gates[index];
                if (RaceFeatureRules.Distance(gate.begin, review.begin) > .002f
                    || RaceFeatureRules.Distance(gate.end, review.end) > .002f)
                    continue;

                var direction = Unit(Subtract(gate.end, gate.begin));
                var reverse = At(default, direction, -1);
                if (CanExtend(gate.begin, reverse, review.extendBegin))
                    gate.begin = At(gate.begin, reverse, review.extendBegin);
                if (CanExtend(gate.end, direction, review.extendEnd))
                    gate.end = At(gate.end, direction, review.extendEnd);
                if (gate.Equals(gates[index])) continue;
                if (ReferenceEquals(covered, gates)) covered = (Checkpoint[])gates.Clone();
                covered[index] = gate;
            }
            // The Silverstone 3.5s cut passes between two converging gates.
            // Pivot both about their timing points to meet the inside wall in
            // race order. Extending the original lines would cross them.
            if (trackId == "cse.silverstone")
            {
                int entry = Array.FindIndex(gates, g => g.pointIndex == 94);
                int exit = entry + 1;
                if (entry >= 0 && exit < gates.Length && gates[exit].pointIndex == 118
                    && Matches(gates[entry], 74.34262f, 108.928055f, 66.86977f, 92.55257f)
                    && Matches(gates[exit], 78.45556f, 108.809555f, 95.3773f, 114.94591f))
                {
                    if (ReferenceEquals(covered, gates)) covered = (Checkpoint[])gates.Clone();
                    Pivot(entry, new Point3(69, 0, 118.35f), 11.8f);
                    Pivot(exit, new Point3(71.65f, 0, 117.5f), 10.7f);
                }
            }

            bool Matches(Checkpoint gate, float x1, float z1, float x2, float z2) =>
                RaceFeatureRules.Distance(gate.begin, new Point3(x1, 0, z1)) <= .002f
                && RaceFeatureRules.Distance(gate.end, new Point3(x2, 0, z2)) <= .002f;

            void Pivot(int index, Point3 insideWall, float outsideDistance)
            {
                var centre = track.centreline[gates[index].pointIndex];
                covered[index].begin = insideWall;
                covered[index].end = At(centre, Unit(Subtract(centre, insideWall)), outsideDistance);
            }

            return covered;

            bool CanExtend(Point3 origin, Point3 direction, float extension)
            {
                if (extension <= 0 || IntersectsRoad(mainRoad)) return false;
                if (pitRoad == null && pit != null && pit.enabled) pitRoad = PitRoadBuilder.Build(pit, track);
                return pitRoad == null || !IntersectsRoad(pitRoad);

                bool IntersectsRoad(RoadRibbonMesh road) => Sections(road, origin, direction)
                    .Any(section => section.end > .001f && section.begin < extension);
            }
        }

        // Bake wall coverage into the exported checkpoint segments so the layout
        // hash describes the same triggers that the game constructs.
        public static Checkpoint[] CoverEnclosedPitRunoff(TrackData track)
        {
            var pit = track.raceFeatures?.pitLane;
            var features = track.features;
            if (pit == null || !pit.enabled || features?.recoveryLoops == null || features.recoveryLoops.Length == 0)
                return track.checkpoints;

            var walls = (features.objects ?? new PrimitivePlacement[0]).Where(o => o.kind == "barrier")
                .Select(BarrierGeometry.Footprint).ToArray();
            if (walls.Length == 0) return track.checkpoints;

            var mainRoad = RoadRibbonBuilder.Build(track);
            var gates = Build(track, mainRoad, out int unresolved);
            if (unresolved >= 0) return track.checkpoints;
            var boundaries = walls.Concat(features.recoveryLoops.Select(loop => loop.points)).ToArray();
            var stations = Distances(pit.points);
            var paths = PitPaths(pit, PitRoadBuilder.Build(pit, track));
            int count = track.centreline.Length;
            int span = (pit.exitPointIndex - pit.entryPointIndex + count) % count;
            var pitGates = Enumerable.Range(0, gates.Length)
                .Select(i => new { index = i, distance = (gates[i].pointIndex - pit.entryPointIndex + count) % count })
                .Where(gate => gate.distance <= span).OrderBy(gate => gate.distance).ToArray();
            if (pitGates.Length == 0) return track.checkpoints;

            bool changed = false;
            foreach (var gate in pitGates) Extend(gate.index, true);

            // Include neighbouring checkpoints at the joins. On courses with
            // sparse timing gates, the next corner can be well past the merge.
            int approach = (pitGates[0].index + gates.Length - 1) % gates.Length;
            int departure = (pitGates[pitGates.Length - 1].index + 1) % gates.Length;
            if (AlongMain(gates[approach].pointIndex, pit.entryPointIndex) <= 3 * track.roadWidth) Extend(approach, false);
            if (AlongMain(pit.exitPointIndex, gates[departure].pointIndex) <= 3 * track.roadWidth) Extend(departure, false);
            return changed ? gates : track.checkpoints;

            float AlongMain(int start, int end)
            {
                float length = 0;
                for (int i = start; i != end; i = (i + 1) % count)
                    length += RaceFeatureRules.Distance(track.centreline[i], track.centreline[(i + 1) % count]);
                return length;
            }

            void Extend(int gateIndex, bool crossesPit)
            {
                var gate = gates[gateIndex];
                var origin = gate.begin;
                var delta = Subtract(gate.end, origin);
                float length = (float)Math.Sqrt(Dot(delta, delta));
                var across = At(default, delta, 1 / length);
                float mainAt = Dot(Subtract(track.centreline[gate.pointIndex], origin), across);
                float low = mainAt, high = mainAt;
                if (crossesPit && Crossing(pit.points, stations, origin, across, 0, length, out _, out float pitAt))
                {
                    low = Math.Min(mainAt, pitAt);
                    high = Math.Max(mainAt, pitAt);
                }

                float inner = float.NegativeInfinity, outer = float.PositiveInfinity;
                foreach (var boundary in boundaries)
                    for (int i = 0; i < boundary.Length; i++)
                    {
                        var a = Subtract(boundary[i], origin);
                        var b = Subtract(boundary[(i + 1) % boundary.Length], origin);
                        if (!Fraction(Cross(across, a), Cross(across, b), out float fraction)) continue;
                        float at = Dot(At(a, Subtract(b, a), fraction), across);
                        if (at < low) inner = Math.Max(inner, at);
                        if (at > high) outer = Math.Min(outer, at);
                    }

                float begin = inner > float.NegativeInfinity ? Math.Min(0, inner - EdgeMargin) : 0;
                float end = outer < float.PositiveInfinity ? Math.Max(length, outer + EdgeMargin) : length;
                if (begin >= -.001f && end <= length + .001f) return;

                // Stop at the verge of a second road leg, even if the enclosing
                // wall is farther away. A pit gate cannot credit that other leg.
                foreach (var section in Sections(mainRoad, origin, across))
                {
                    if (section.end < low) begin = Math.Max(begin, Math.Min(0, section.end + EdgeMargin));
                    if (section.begin > high) end = Math.Min(end, Math.Max(length, section.begin - EdgeMargin));
                }
                // A long pit exit can bend back across this timing plane. Keep
                // the extension on the first arm of every sampled pit line.
                foreach (var path in paths)
                    for (int i = 1; i < path.Length; i++)
                    {
                        var a = Subtract(path[i - 1], origin);
                        var b = Subtract(path[i], origin);
                        if (!Fraction(Cross(across, a), Cross(across, b), out float fraction)) continue;
                        float at = Dot(At(a, Subtract(b, a), fraction), across);
                        if (at < -.001f) begin = Math.Max(begin, Math.Min(0, at + EdgeMargin));
                        if (at > length + .001f) end = Math.Min(end, Math.Max(length, at - EdgeMargin));
                    }
                if (begin < -.001f && !CrossesUnrelatedRoad(track, gate.pointIndex, origin, across, begin, 0))
                {
                    gate.begin = At(origin, across, begin);
                    changed = true;
                }
                if (end > length + .001f && !CrossesUnrelatedRoad(track, gate.pointIndex, origin, across, length, end))
                {
                    gate.end = At(origin, across, end);
                    changed = true;
                }
                gates[gateIndex] = gate;
            }
        }

        private static Point3[][] PitPaths(PitLane pit, RoadRibbonMesh pitRoad) =>
            new[] { 0f, -.5f, .5f, -.95f, .95f }.Select(offset => pit.points.Select((point, i) =>
                i == 0 || i == pit.points.Length - 1 ? point : At(point,
                    Subtract(pitRoad.Vertices[2 * i + (offset < 0 ? 1 : 0)], point), Math.Abs(offset))).ToArray()).ToArray();

        private static bool TryOrderGate(TrackData track, RoadRibbonMesh mainRoad, RoadRibbonMesh pitRoad, Checkpoint authored,
            Point3[][] paths, float[][] stations, float[] last, float[] next, float spacing, bool hasPrevious, out Checkpoint gate)
        {
            var across = Unit(Subtract(authored.end, authored.begin));
            int index = authored.pointIndex, count = track.centreline.Length;
            var tangent = Unit(Subtract(track.centreline[(index + 1) % count], track.centreline[(index + count - 1) % count]));
            // Keep the authored plane when possible. If the pit branch crosses
            // adjacent planes in the wrong order, try the smallest rotation
            // about the main-road checkpoint, across the full pit width.
            for (int turn = 0; turn <= 60; turn++)
            {
                float angle = ((turn + 1) / 2) * (turn % 2 == 0 ? 1 : -1) * (float)Math.PI / 180;
                float sin = (float)Math.Sin(angle), cos = (float)Math.Cos(angle);
                var direction = new Point3(across.x * cos - across.z * sin, 0, across.z * cos + across.x * sin);
                if (Math.Abs(Dot(tangent, direction)) > .5001f) continue;
                var center = turn == 0 ? authored.begin : track.centreline[index];
                if (!Crossing(paths[0], stations[0], center, direction, float.NegativeInfinity, float.PositiveInfinity, out _, out float at)
                    || !Section(pitRoad, center, direction, at, out float pitMin, out float pitMax)) continue;
                float minimum = 0, maximum = Dot(Subtract(authored.end, authored.begin), direction);
                if (turn > 0)
                {
                    if (!Section(mainRoad, center, direction, 0, out minimum, out maximum)) continue;
                    minimum -= 1;
                    maximum += 1;
                }
                // Cover only the connected pit asphalt section at the crossing.
                // Keep any authored runoff and leave unrelated sections alone.
                if (pitMin < minimum - .001f) minimum = pitMin - EdgeMargin;
                if (pitMax > maximum + .001f) maximum = pitMax + EdgeMargin;
                bool ordered = true;
                for (int lane = 0; lane < paths.Length && ordered; lane++)
                    ordered = Crossing(paths[lane], stations[lane], center, direction, minimum, maximum, out next[lane], out _)
                        && (!hasPrevious || next[lane] > last[lane] + spacing);
                if (!ordered) continue;
                if ((turn != 0 || minimum != 0 || maximum != Dot(Subtract(authored.end, authored.begin), direction))
                    && CrossesUnrelatedRoad(track, index, center, direction, minimum, maximum)) continue;
                gate = authored;
                if (turn != 0 || minimum != 0) gate.begin = At(center, direction, minimum);
                if (turn != 0 || maximum != Dot(Subtract(authored.end, authored.begin), direction)) gate.end = At(center, direction, maximum);
                return true;
            }
            gate = authored;
            return false;
        }

        private static bool CrossesUnrelatedRoad(TrackData track, int checkpoint, Point3 origin, Point3 direction,
            float minimum, float maximum)
        {
            var points = track.centreline;
            for (int i = 0; i < points.Length; i++)
            {
                int next = (i + 1) % points.Length;
                if (i == checkpoint || next == checkpoint) continue;
                var a = Subtract(points[i], origin);
                var b = Subtract(points[next], origin);
                if (!Fraction(Cross(direction, a), Cross(direction, b), out float fraction)) continue;
                float at = Dot(At(a, Subtract(b, a), fraction), direction);
                if (at >= minimum && at <= maximum) return true;
            }
            return false;
        }

        private static float[] Distances(Point3[] points)
        {
            var stations = new float[points.Length];
            for (int i = 1; i < points.Length; i++)
                stations[i] = stations[i - 1] + RaceFeatureRules.Distance(points[i - 1], points[i]);
            return stations;
        }

        private static bool Crossing(Point3[] points, float[] stations, Point3 origin, Point3 direction,
            float minimum, float maximum, out float station, out float at)
        {
            station = float.NaN;
            at = 0;
            for (int i = 1; i < points.Length; i++)
            {
                var a = Subtract(points[i - 1], origin);
                var b = Subtract(points[i], origin);
                if (!Fraction(Cross(direction, a), Cross(direction, b), out float fraction)) continue;
                float across = Dot(At(a, Subtract(b, a), fraction), direction);
                if (across < minimum - .001f || across > maximum + .001f) continue;
                float distance = stations[i - 1] + fraction * (stations[i] - stations[i - 1]);
                if (!float.IsNaN(station) && Math.Abs(distance - station) > .001f) return false;
                station = distance;
                at = across;
            }
            return !float.IsNaN(station);
        }

        private static bool Section(RoadRibbonMesh mesh, Point3 origin, Point3 direction, float at, out float minimum, out float maximum)
        {
            const float tolerance = .001f;
            foreach (var section in Sections(mesh, origin, direction))
                if (at >= section.begin - tolerance && at <= section.end + tolerance)
                {
                    minimum = section.begin;
                    maximum = section.end;
                    return true;
                }
            minimum = maximum = 0;
            return false;
        }

        private static IEnumerable<(float begin, float end)> Sections(RoadRibbonMesh mesh, Point3 origin, Point3 direction)
        {
            const float tolerance = .001f;
            var pieces = new List<(float begin, float end)>();
            for (int i = 0; i < mesh.Triangles.Length; i += 3)
            {
                float first = float.PositiveInfinity, last = float.NegativeInfinity;
                for (int edge = 0; edge < 3; edge++)
                {
                    var a = Subtract(mesh.Vertices[mesh.Triangles[i + edge]], origin);
                    var b = Subtract(mesh.Vertices[mesh.Triangles[i + (edge + 1) % 3]], origin);
                    float da = Cross(direction, a), db = Cross(direction, b);
                    if (!Fraction(da, db, out float fraction)) continue;
                    float distance = Dot(At(a, Subtract(b, a), fraction), direction);
                    first = Math.Min(first, distance);
                    last = Math.Max(last, distance);
                }
                if (last >= first) pieces.Add((first, last));
            }
            pieces.Sort((a, b) => a.begin.CompareTo(b.begin));
            float minimum = float.PositiveInfinity;
            float maximum = float.NegativeInfinity;
            foreach (var piece in pieces)
            {
                if (piece.begin > maximum + tolerance)
                {
                    if (minimum <= maximum) yield return (minimum, maximum);
                    minimum = piece.begin;
                    maximum = piece.end;
                }
                else maximum = Math.Max(maximum, piece.end);
            }
            if (minimum <= maximum) yield return (minimum, maximum);
        }

        private static bool Fraction(float a, float b, out float fraction)
        {
            fraction = 0;
            if (Math.Abs(a - b) < .000001f) return false;
            float t = a / (a - b);
            if (t < -.00001f || t > 1.00001f) return false;
            fraction = Math.Max(0, Math.Min(1, t));
            return true;
        }

        private static Point3 Subtract(Point3 a, Point3 b) => new Point3(a.x - b.x, 0, a.z - b.z);
        private static Point3 At(Point3 point, Point3 direction, float distance) =>
            new Point3(point.x + direction.x * distance, 0, point.z + direction.z * distance);
        private static float Cross(Point3 a, Point3 b) => a.x * b.z - a.z * b.x;
        private static float Dot(Point3 a, Point3 b) => a.x * b.x + a.z * b.z;
        private static Point3 Unit(Point3 p) => At(default, p, 1 / (float)Math.Sqrt(Dot(p, p)));
    }
}
