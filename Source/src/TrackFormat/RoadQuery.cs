using System;

namespace CircuitSuperExpand.TrackFormat
{
    /// <summary>An owned immutable snapshot. Leaves use the original road predicates verbatim.</summary>
    public sealed class RoadQuery
    {
        private readonly RoadRibbonMesh mesh;
        private readonly Node edges, triangles;
        private readonly double limit;
        private const double FloatError = 1.1920928955078125e-7; // 2^-23, conservative round-to-nearest bound.
        private sealed class Node
        {
            internal double MinX, MaxX, MinZ, MaxZ;
            internal Node Left, Right;
            internal int[] Items;
        }
        private struct Box
        {
            internal double MinX, MaxX, MinZ, MaxZ;
            internal int Id;
        }

        public RoadQuery(RoadRibbonMesh source)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            mesh = new RoadRibbonMesh((Point3[])source.Vertices.Clone(), (int[])source.Triangles.Clone());
            double maximum = 0;
            foreach (var p in mesh.Vertices)
            {
                if (!PackageRules.Finite(p.x) || !PackageRules.Finite(p.z)) return;
                maximum = Math.Max(maximum, Math.Max(Math.Abs((double)p.x), Math.Abs((double)p.z)));
            }
            // Index error bounds apply only inside this finite domain. Other queries use the oracle.
            limit = maximum + 128;
            if (maximum > 1000000 || mesh.Vertices.Length < 4 || mesh.Triangles.Length % 3 != 0) return;
            var eb = new Box[mesh.Vertices.Length];
            for (int i = 0; i < eb.Length; i++)
            {
                var a = mesh.Vertices[i]; var b = mesh.Vertices[(i + 2) % eb.Length];
                if (a.x == b.x && a.z == b.z) return;
                eb[i] = Bounds(a, b, b, i);
            }
            var tb = new Box[mesh.Triangles.Length / 3];
            for (int i = 0; i < tb.Length; i++)
            {
                int k = i * 3;
                var a = mesh.Vertices[mesh.Triangles[k]]; var b = mesh.Vertices[mesh.Triangles[k + 1]];
                var c = mesh.Vertices[mesh.Triangles[k + 2]];
                var box = Bounds(a, b, c, k);
                double area = -((b.x - (double)a.x) * (c.z - (double)a.z) - (b.z - (double)a.z) * (c.x - (double)a.x));
                if (area > .00000001)
                {
                    double error = .0001 + Math.Max(SideError(a, b), Math.Max(SideError(b, c), SideError(c, a)));
                    // Relaxed barycentric weights are >= -error/area. This bounds the ENTIRE
                    // tolerance-expanded triangle, including acute vertices, not just its edges.
                    double px = 3 * error / area * (box.MaxX - box.MinX);
                    double pz = 3 * error / area * (box.MaxZ - box.MinZ);
                    double outward = .000001 * (1 + maximum);
                    box.MinX -= px + outward; box.MaxX += px + outward;
                    box.MinZ -= pz + outward; box.MaxZ += pz + outward;
                }
                else
                {
                    // Unknown orientation/conditioning: never cull this triangle.
                    box.MinX = box.MinZ = -limit; box.MaxX = box.MaxZ = limit;
                }
                tb[i] = box;
            }
            edges = Build(eb, 0, eb.Length); triangles = Build(tb, 0, tb.Length);
        }

        private double SideError(Point3 a, Point3 b)
        {
            // Side's endpoint and query subtractions happen in FLOAT before double products.
            double dx = b.x - a.x, dz = b.z - a.z;
            double ex = Math.Abs(dx - (b.x - (double)a.x)), ez = Math.Abs(dz - (b.z - (double)a.z));
            double qx = limit + Math.Abs((double)a.x), qz = limit + Math.Abs((double)a.z);
            return Math.Abs(dx) * (FloatError * qz + float.Epsilon) + ex * qz
                + Math.Abs(dz) * (FloatError * qx + float.Epsilon) + ez * qx
                + 1e-12 * (1 + Math.Abs(dx) * qz + Math.Abs(dz) * qx);
        }
        private static Box Bounds(Point3 a, Point3 b, Point3 c, int id)
        {
            return new Box { Id = id, MinX = Math.Min(a.x, Math.Min(b.x, c.x)), MaxX = Math.Max(a.x, Math.Max(b.x, c.x)),
                MinZ = Math.Min(a.z, Math.Min(b.z, c.z)), MaxZ = Math.Max(a.z, Math.Max(b.z, c.z)) };
        }
        private static Node Build(Box[] boxes, int start, int count)
        {
            if (count == 0) return null;
            var n = new Node { MinX = double.MaxValue, MinZ = double.MaxValue, MaxX = double.MinValue, MaxZ = double.MinValue };
            for (int i = start; i < start + count; i++)
            {
                n.MinX = Math.Min(n.MinX, boxes[i].MinX); n.MaxX = Math.Max(n.MaxX, boxes[i].MaxX);
                n.MinZ = Math.Min(n.MinZ, boxes[i].MinZ); n.MaxZ = Math.Max(n.MaxZ, boxes[i].MaxZ);
            }
            if (count <= 8)
            {
                n.Items = new int[count]; for (int i = 0; i < count; i++) n.Items[i] = boxes[start + i].Id;
            }
            else
            {
                bool x = n.MaxX - n.MinX >= n.MaxZ - n.MinZ;
                Array.Sort(boxes, start, count, System.Collections.Generic.Comparer<Box>.Create((a, b) =>
                { int order = (x ? a.MinX + a.MaxX : a.MinZ + a.MaxZ).CompareTo(x ? b.MinX + b.MaxX : b.MinZ + b.MaxZ); return order != 0 ? order : a.Id.CompareTo(b.Id); }));
                int half = count / 2; n.Left = Build(boxes, start, half); n.Right = Build(boxes, start + half, count - half);
            }
            return n;
        }
        private bool Indexed(Point3 p)
        { return edges != null && Math.Abs((double)p.x) <= limit && Math.Abs((double)p.z) <= limit; }

        public bool Contains(Point3 p)
        { return Indexed(p) ? Contains(triangles, p) : FeatureRules.InsideRoad(mesh, p); }
        private bool Contains(Node n, Point3 p)
        {
            if (n == null || p.x < n.MinX || p.x > n.MaxX || p.z < n.MinZ || p.z > n.MaxZ) return false;
            if (n.Items == null) return Contains(n.Left, p) || Contains(n.Right, p);
            foreach (int i in n.Items)
            {
                var a = mesh.Vertices[mesh.Triangles[i]]; var b = mesh.Vertices[mesh.Triangles[i + 1]]; var c = mesh.Vertices[mesh.Triangles[i + 2]];
                if (Side(a, b, p) <= .0001 && Side(b, c, p) <= .0001 && Side(c, a, p) <= .0001) return true;
            }
            return false;
        }
        private static double Side(Point3 a, Point3 b, Point3 p)
        { return (b.x - a.x) * (double)(p.z - a.z) - (b.z - a.z) * (double)(p.x - a.x); }

        public double Clearance(Point3 point)
        {
            if (!Indexed(point)) return AiLineBuilder.RoadEdgeClearance(mesh, point);
            double minimum = double.MaxValue;
            Nearest(edges, point, ref minimum);
            return Contains(point) ? minimum : -minimum;
        }
        private static double Lower(Node n, Point3 p)
        {
            // L-infinity is a lower bound on Euclidean distance. Generous outward slack
            // covers double rounding of endpoint interpolation and bound subtraction in
            // the indexed domain (coordinates <= 1e6 + 128). Ambiguous nodes stay in.
            double slack = .000001 * (1 + Math.Max(Math.Abs(n.MinX), Math.Abs(n.MaxX))
                + Math.Max(Math.Abs(n.MinZ), Math.Abs(n.MaxZ)) + Math.Abs((double)p.x) + Math.Abs((double)p.z));
            return Math.Max(0, Math.Max(Math.Max(n.MinX - p.x, p.x - n.MaxX), Math.Max(n.MinZ - p.z, p.z - n.MaxZ)) - slack);
        }
        private void Nearest(Node n, Point3 point, ref double minimum)
        {
            if (Lower(n, point) > minimum) return;
            if (n.Items == null)
            {
                var first = n.Left; var second = n.Right;
                if (Lower(first, point) > Lower(second, point)) { first = n.Right; second = n.Left; }
                Nearest(first, point, ref minimum); Nearest(second, point, ref minimum); return;
            }
            foreach (int i in n.Items)
            {
                Point3 a = mesh.Vertices[i], b = mesh.Vertices[(i + 2) % mesh.Vertices.Length];
                double dx = b.x - (double)a.x, dz = b.z - (double)a.z;
                double t = Math.Max(0, Math.Min(1, ((point.x - a.x) * dx + (point.z - a.z) * dz) / (dx * dx + dz * dz)));
                double x = point.x - (a.x + t * dx), z = point.z - (a.z + t * dz);
                minimum = Math.Min(minimum, Math.Sqrt(x * x + z * z));
            }
        }

        public double FootprintClearance(Point3 position, Point3 forward, float halfWidth, float halfLength)
        {
            double norm = forward.x * (double)forward.x + forward.z * (double)forward.z;
            if (!PackageRules.Finite(halfWidth) || !PackageRules.Finite(halfLength) || halfWidth <= 0 || halfLength <= 0
                || halfWidth > 10 || halfLength > 20 || double.IsNaN(norm) || Math.Abs(norm - 1) > .01)
                throw new ArgumentException("Footprint clearance needs bounded dimensions and a unit forward axis.");
            double minimum = Clearance(position);
            int along = (int)Math.Ceiling(halfLength * 4), across = (int)Math.Ceiling(halfWidth * 4);
            for (int a = 0; a <= along; a++) for (int side = -1; side <= 1; side += 2)
            {
                float z = -halfLength + 2 * halfLength * a / along, x = side * halfWidth;
                minimum = Math.Min(minimum, Clearance(new Point3(position.x + forward.x * z + forward.z * x, 0, position.z + forward.z * z - forward.x * x)));
            }
            for (int a = 0; a <= across; a++) for (int end = -1; end <= 1; end += 2)
            {
                float x = -halfWidth + 2 * halfWidth * a / across, z = end * halfLength;
                minimum = Math.Min(minimum, Clearance(new Point3(position.x + forward.x * z + forward.z * x, 0, position.z + forward.z * z - forward.x * x)));
            }
            return minimum;
        }
        public bool StraightBodyCorridor(Point3 begin, Point3 end, float halfWidth, float halfLength, float margin = .4f)
        {
            if (!FeatureRules.Point(begin) || !FeatureRules.Point(end) || !PackageRules.Finite(halfWidth) || !PackageRules.Finite(halfLength)
                || halfWidth <= 0 || halfLength <= 0 || !PackageRules.Finite(margin) || margin < 0) return false;
            float length = (float)Math.Sqrt(AiSpeedProfile.DistanceSquared(begin, end)); if (length < 8 || length > 45) return false;
            if (halfWidth > 10 || halfLength > 20) throw new ArgumentException("Footprint clearance needs bounded dimensions and a unit forward axis.");
            var forward = new Point3((end.x - begin.x) / length, 0, (end.z - begin.z) / length); int count = (int)Math.Ceiling(length / .75);
            double enclosingRadius = Math.Sqrt(halfWidth * (double)halfWidth + halfLength * (double)halfLength) * 1.0001 + .0001;
            for (int i = 0; i <= count; i++)
            {
                float t = i / (float)count; var point = new Point3(begin.x + (end.x - begin.x) * t, 0, begin.z + (end.z - begin.z) * t);
                if (Clearance(point) >= enclosingRadius + margin) continue;
                if (FootprintClearance(point, forward, halfWidth, halfLength) < margin) return false;
            }
            return true;
        }
    }
}
