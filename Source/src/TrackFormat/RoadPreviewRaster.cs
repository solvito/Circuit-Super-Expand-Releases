using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;

namespace CircuitSuperExpand.TrackFormat
{
    /// <summary>Only CPU pixels are shared; callers retain separate texture/sprite ownership.</summary>
    public static class RoadPreviewRaster
    {
        private const int Capacity = 16;
        private static readonly Dictionary<string, byte[]> cache = new Dictionary<string, byte[]>();
        private static readonly Queue<string> order = new Queue<string>();
        public static byte[] Render(RoadRibbonMesh ribbon, float centreX, float centreZ, float halfSize, out bool cacheHit)
        {
            if (!PackageRules.Finite(centreX) || !PackageRules.Finite(centreZ) || !PackageRules.Finite(halfSize) || halfSize <= 0)
                throw new ArgumentException("Raster projection must be finite and positive.");
            const int size = 256;
            string key;
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write("road-raster-exact-v1"); writer.Write(size); writer.Write(centreX); writer.Write(centreZ); writer.Write(halfSize);
                writer.Write(ribbon.Vertices.Length);
                foreach (var p in ribbon.Vertices) { writer.Write(p.x); writer.Write(p.y); writer.Write(p.z); }
                writer.Write(ribbon.Triangles.Length); foreach (int index in ribbon.Triangles) writer.Write(index);
                writer.Flush(); using (var sha = SHA256.Create()) key = Convert.ToBase64String(sha.ComputeHash(stream.ToArray()));
            }
            lock (cache)
            {
                byte[] found; cacheHit = cache.TryGetValue(key, out found);
                if (cacheHit) return (byte[])found.Clone();
            }
            var query = new RoadQuery(ribbon);
            var pixels = new byte[size * size * 4];
            for (int y = 0; y < size; y++) for (int x = 0; x < size; x++)
            {
                float px = centreX + ((x + .5f) / size * 2 - 1) * halfSize;
                float pz = centreZ + ((y + .5f) / size * 2 - 1) * halfSize;
                if (!query.Contains(new Point3(px, 0, pz))) continue;
                int i = (y * size + x) * 4; pixels[i] = 235; pixels[i + 1] = 240; pixels[i + 2] = 245; pixels[i + 3] = 255;
            }
            lock (cache)
            {
                // An overlapping caller may have filled the same entry. Never expose the stored array.
                if (!cache.ContainsKey(key))
                {
                    if (cache.Count == Capacity) cache.Remove(order.Dequeue());
                    cache.Add(key, (byte[])pixels.Clone()); order.Enqueue(key);
                }
            }
            return pixels;
        }
    }
}
