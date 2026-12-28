using System;

namespace CircuitSuperExpand.TrackFormat
{
    // Exact sample coordinates for the asphalt, grass and initial rubber maps.
    // This is a rendering-only distance field. It saturates outside the road.
    public sealed class SurfacePaintRaster
    {
        public const int Resolution = 512;
        private readonly Point3[] centreline;
        private readonly float[] x = new float[Resolution], z = new float[Resolution];
        private readonly float minX, minZ, size, originX, originZ, width;

        public SurfacePaintRaster(TrackData track, float minX, float minZ, float size, float originX, float originZ)
        {
            if (track?.centreline == null || track.centreline.Length < 2 ||
                !PackageRules.Finite(track.roadWidth) || track.roadWidth < 4 || track.roadWidth > 40 ||
                !PackageRules.Finite(size) || size <= 0 || !PackageRules.Finite(minX) || !PackageRules.Finite(minZ) ||
                !PackageRules.Finite(originX) || !PackageRules.Finite(originZ))
                throw new ArgumentException("Invalid road or surface map projection.");
            this.minX = minX;
            this.minZ = minZ;
            this.size = size;
            this.originX = originX;
            this.originZ = originZ;
            width = track.roadWidth;
            centreline = (Point3[])track.centreline.Clone();
            for (int i = 0; i < Resolution; i++)
            {
                // Preserve the original float operation order at nonzero world origins.
                x[i] = minX + (i + .5f) * size / Resolution - originX;
                z[i] = minZ + (i + .5f) * size / Resolution - originZ;
            }
        }

        public float X(int index) => x[index];
        public float Z(int index) => z[index];

        public bool Matches(TrackData track, float minX, float minZ, float size, float originX, float originZ)
        {
            if (track?.centreline == null || track.centreline.Length != centreline.Length ||
                track.roadWidth != width || this.minX != minX || this.minZ != minZ ||
                this.size != size || this.originX != originX || this.originZ != originZ) return false;
            for (int i = 0; i < centreline.Length; ++i)
                if (centreline[i].x != track.centreline[i].x || centreline[i].z != track.centreline[i].z)
                    return false;
            return true;
        }

        public float[] Distances()
        {
            // Edge shading saturates at half road width, initial rubber at 22%.
            // Leave 2 cm outside both thresholds for float rounding at +/-10000 m.
            float radius = width * .5f + .02f;
            var result = new float[Resolution * Resolution];
            for (int i = 0; i < result.Length; ++i) result[i] = radius;
            var segment = new Point3[2];
            for (int i = 0; i < centreline.Length; ++i)
            {
                var a = segment[0] = centreline[i];
                var b = segment[1] = centreline[(i + 1) % centreline.Length];
                Span(x, Math.Min(a.x, b.x) - radius, Math.Max(a.x, b.x) + radius, out int left, out int right);
                Span(z, Math.Min(a.z, b.z) - radius, Math.Max(a.z, b.z) + radius, out int top, out int bottom);
                for (int row = top; row <= bottom; ++row)
                    for (int col = left; col <= right; ++col)
                    {
                        int offset = row * Resolution + col;
                        var point = new Point3(x[col], 0, z[row]);
                        result[offset] = Math.Min(result[offset], RaceFeatureRules.DistanceToLane(point, segment));
                    }
            }
            return result;
        }

        private static void Span(float[] samples, float min, float max, out int first, out int last)
        {
            first = 0;
            last = Resolution - 1;
            while (first <= last && samples[first] < min) ++first;
            while (last >= first && samples[last] > max) --last;
        }
    }
}
