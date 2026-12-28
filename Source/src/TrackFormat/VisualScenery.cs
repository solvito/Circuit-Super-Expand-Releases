using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace CircuitSuperExpand.TrackFormat
{
    [Serializable] public sealed class VisualScenery
    {
        public int formatVersion;
        public string[] concealedBarriers;
        public string[] meshes;
        public VisualSceneryPlacement[] placements;
    }

    [Serializable] public sealed class VisualSceneryPlacement
    {
        public int mesh;
        public Point3 position, rotation, scale;
        // One-based authored stall index. Zero denotes ordinary scenery.
        public int pitStall;
        public Point3 pitNameAnchor;
    }

    public sealed class VisualSceneryMesh
    {
        internal bool hasOpacity;
        public Point3[] vertices, normals;
        public VisualScenerySurface[] surfaces;
    }

    public sealed class VisualScenerySurface
    {
        public Point3 color, emission;
        public float metallic, smoothness;
        public float opacity = 1;
        public int[] triangles;
    }

    // Static visual data only. The circuit hash covers the mesh, materials and transforms.
    public static class VisualSceneryCodec
    {
        public const string RuntimeVersion = "0.29.46";
        public const string GlazedRuntimeVersion = "0.29.47";
        public const int MaxMeshes = 24, MaxPlacements = 128, MaxVertices = 65535, MaxIndices = 300000;
        private const int Magic = 0x31435356; // VSC1
        private const int GlazedMagic = 0x32435356; // VSC2
        private const int MaxEncodedLength = 1000000;

        public static string Encode(VisualSceneryMesh mesh)
        {
            CheckCount(mesh.vertices.Length, MaxVertices);
            CheckCount(mesh.surfaces.Length, 32);
            float magnitude = mesh.vertices.Max(p => Math.Max(Math.Abs(p.x), Math.Max(Math.Abs(p.y), Math.Abs(p.z))));
            if (!PackageRules.Finite(magnitude) || magnitude > 1000) throw new InvalidDataException("Scenery mesh coordinates are out of range.");
            float step = Math.Max(.001f, magnitude / 32766);
            bool hasOpacity = mesh.surfaces.Any(surface => surface.opacity != 1);
            using (var output = new MemoryStream())
            {
                using (var compressed = new DeflateStream(output, CompressionLevel.Optimal, true))
                using (var writer = new BinaryWriter(compressed))
                {
                    writer.Write(hasOpacity ? GlazedMagic : Magic);
                    writer.Write(step);
                    writer.Write(mesh.vertices.Length);
                    writer.Write(mesh.surfaces.Length);
                    for (int i = 0; i < mesh.vertices.Length; i++)
                    {
                        var p = mesh.vertices[i];
                        var n = mesh.normals[i];
                        writer.Write((short)Math.Round(p.x / step));
                        writer.Write((short)Math.Round(p.y / step));
                        writer.Write((short)Math.Round(p.z / step));
                        writer.Write((sbyte)Math.Round(n.x * 127));
                        writer.Write((sbyte)Math.Round(n.y * 127));
                        writer.Write((sbyte)Math.Round(n.z * 127));
                    }
                    int remaining = MaxIndices;
                    foreach (var surface in mesh.surfaces)
                    {
                        WritePoint(writer, surface.color);
                        WritePoint(writer, surface.emission);
                        writer.Write(surface.metallic);
                        writer.Write(surface.smoothness);
                        if (hasOpacity) writer.Write(surface.opacity);
                        CheckCount(surface.triangles.Length, remaining);
                        remaining -= surface.triangles.Length;
                        writer.Write(surface.triangles.Length);
                        foreach (int index in surface.triangles)
                        {
                            if (index < 0 || index >= mesh.vertices.Length) throw new InvalidDataException("Invalid scenery mesh index.");
                            writer.Write((ushort)index);
                        }
                    }
                }
                return Convert.ToBase64String(output.ToArray());
            }
        }

        // Compare validated VSC data, including the material slots. Exporters
        // on different platforms can deflate identical fixtures differently.
        // Package integrity and network agreement still use the original bytes.
        public static bool SameMeshPayload(string a, string b)
        {
            if (a == b) return true;
            using (var left = new BinaryReader(new DeflateStream(new MemoryStream(Convert.FromBase64String(a)), CompressionMode.Decompress)))
            using (var right = new BinaryReader(new DeflateStream(new MemoryStream(Convert.FromBase64String(b)), CompressionMode.Decompress)))
            {
                const int chunk = 4096;
                while (true)
                {
                    var block = left.ReadBytes(chunk);
                    if (!block.SequenceEqual(right.ReadBytes(chunk))) return false;
                    if (block.Length < chunk) return true;
                }
            }
        }

        public static VisualSceneryMesh Decode(string encoded)
        {
            if (string.IsNullOrEmpty(encoded) || encoded.Length > MaxEncodedLength) throw new InvalidDataException("Scenery mesh payload exceeds its size limit.");
            using (var source = new MemoryStream(Convert.FromBase64String(encoded), false))
            using (var compressed = new DeflateStream(source, CompressionMode.Decompress))
            using (var reader = new BinaryReader(compressed))
            {
                int magic = reader.ReadInt32();
                if (magic != Magic && magic != GlazedMagic) throw new InvalidDataException("Unknown scenery mesh format.");
                float step = reader.ReadSingle();
                if (!(step >= .001f && step <= .031f)) throw new InvalidDataException("Invalid scenery mesh scale.");
                int vertexCount = CheckCount(reader.ReadInt32(), MaxVertices);
                int surfaceCount = CheckCount(reader.ReadInt32(), 32);
                var mesh = new VisualSceneryMesh {
                    hasOpacity = magic == GlazedMagic,
                    vertices = new Point3[vertexCount], normals = new Point3[vertexCount], surfaces = new VisualScenerySurface[surfaceCount]
                };
                for (int i = 0; i < vertexCount; i++)
                {
                    mesh.vertices[i] = new Point3(reader.ReadInt16()*step, reader.ReadInt16()*step, reader.ReadInt16()*step);
                    mesh.normals[i] = new Point3(reader.ReadSByte()/127f, reader.ReadSByte()/127f, reader.ReadSByte()/127f);
                }
                int remaining = MaxIndices;
                for (int i = 0; i < surfaceCount; i++)
                {
                    var surface = new VisualScenerySurface {
                        color = ReadPoint(reader), emission = ReadPoint(reader),
                        metallic = reader.ReadSingle(), smoothness = reader.ReadSingle(),
                        opacity = mesh.hasOpacity ? reader.ReadSingle() : 1f
                    };
                    if (!Between(surface.color, 0, 1) || !Between(surface.emission, 0, 32) ||
                        !(surface.metallic >= 0 && surface.metallic <= 1 && surface.smoothness >= 0 && surface.smoothness <= 1) ||
                        !(surface.opacity > 0 && surface.opacity <= 1))
                        throw new InvalidDataException("Invalid scenery material.");
                    int count = CheckCount(reader.ReadInt32(), remaining);
                    if (count % 3 != 0) throw new InvalidDataException("Scenery indices must form triangles.");
                    remaining -= count;
                    surface.triangles = new int[count];
                    for (int j = 0; j < count; j++)
                    {
                        int index = reader.ReadUInt16();
                        if (index >= vertexCount) throw new InvalidDataException("Invalid scenery mesh index.");
                        surface.triangles[j] = index;
                    }
                    mesh.surfaces[i] = surface;
                }
                if (compressed.ReadByte() != -1) throw new InvalidDataException("Unexpected trailing scenery mesh bytes.");
                return mesh;
            }
        }

        public static void Validate(VisualScenery scenery, List<string> errors, PrimitivePlacement[] objects = null, PitLane pit = null)
        {
            if (scenery == null) return;
            try
            {
                if (scenery.meshes == null || scenery.placements == null) throw new InvalidDataException("Incomplete visual scenery.");
                if (scenery.formatVersion != 0 && scenery.formatVersion != 2)
                    throw new InvalidDataException("Unsupported visual scenery format version.");
                var concealed = scenery.concealedBarriers ?? new string[0];
                if (concealed.Length > 128 || concealed.Distinct(StringComparer.Ordinal).Count() != concealed.Length ||
                    (concealed.Length > 0 && (scenery.formatVersion != 2 || objects == null ||
                    concealed.Any(id => !objects.Any(o => o != null && o.kind == "barrier" && o.id == id)))))
                    throw new InvalidDataException("Visual scenery must reference existing barriers.");
                CheckCount(scenery.meshes.Length, MaxMeshes);
                CheckCount(scenery.placements.Length, MaxPlacements);
                var used = new bool[scenery.meshes.Length];
                var signedStalls = new HashSet<int>();
                foreach (var placement in scenery.placements)
                {
                    if (placement == null || placement.mesh < 0 || placement.mesh >= used.Length ||
                        !Between(placement.position, -10000, 10000) || !Between(placement.rotation, -360, 360) ||
                        !Between(placement.scale, .001f, 50))
                        throw new InvalidDataException("Invalid visual scenery placement.");
                    if (placement.pitStall != 0 && (scenery.formatVersion != 2 || pit?.enabled != true ||
                        placement.pitStall < 1 || placement.pitStall > (pit.stalls?.Length ?? 0) ||
                        !Between(placement.pitNameAnchor, -50, 50) || !signedStalls.Add(placement.pitStall)))
                        throw new InvalidDataException("Invalid or duplicate garage name anchor.");
                    used[placement.mesh] = true;
                }
                int vertices = 0, indices = 0;
                for (int i = 0; i < scenery.meshes.Length; i++)
                {
                    if (!used[i]) throw new InvalidDataException("Visual scenery contains an unused mesh.");
                    var mesh = Decode(scenery.meshes[i]);
                    if (mesh.hasOpacity && scenery.formatVersion != 2)
                        throw new InvalidDataException("Glazing requires visual scenery format 2.");
                    vertices += mesh.vertices.Length;
                    indices += mesh.surfaces.Sum(surface => surface.triangles.Length);
                    if (vertices > 200000 || indices > 900000) throw new InvalidDataException("Visual scenery exceeds the circuit mesh budget.");
                }
            }
            catch (Exception error) when (error is IOException || error is InvalidDataException || error is FormatException)
            {
                errors.Add("Visual scenery: " + error.Message);
            }
        }

        private static int CheckCount(int value, int limit)
        {
            if (value < 1 || value > limit) throw new InvalidDataException("Scenery mesh or placement count is out of range.");
            return value;
        }
        private static void WritePoint(BinaryWriter writer, Point3 p)
        { writer.Write(p.x); writer.Write(p.y); writer.Write(p.z); }
        private static Point3 ReadPoint(BinaryReader reader)
        { return new Point3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle()); }
        private static bool Between(Point3 p, float lo, float hi)
        { return p.x >= lo && p.x <= hi && p.y >= lo && p.y <= hi && p.z >= lo && p.z <= hi; }
    }
}
