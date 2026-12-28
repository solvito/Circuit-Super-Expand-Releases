#if NET8_0_OR_GREATER
#nullable disable
#endif
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using CircuitSuperExpand.TrackFormat;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // The tool and game compile this same reader. Never accept a sidecar supplied
    // with a track or by a peer. Only the verified runtime's own resource is used.
    internal sealed class CompiledCircuit
    {
        internal const string Resource = "CircuitSuperExpand.ValidatedCircuits.bin";
        internal static string Contract => "CSE1/" + typeof(PackageRules).Module.ModuleVersionId.ToString("N")
            + "/" + typeof(JsonConvert).Module.ModuleVersionId.ToString("N");
        private static readonly Lazy<Dictionary<string, CompiledCircuit>> Catalogue =
            new Lazy<Dictionary<string, CompiledCircuit>>(() =>
            {
                using (var stream = typeof(CompiledCircuit).Assembly.GetManifestResourceStream(Resource))
                    return ReadIndex(stream);
            });
        private readonly string manifest, content;
        internal readonly Lazy<RoadEdgeDetails> Edges;
        private CompiledCircuit(string manifest, string content, byte[] geometry)
        {
            this.manifest = manifest;
            this.content = content;
            if (geometry.Length > 0)
                Edges = new Lazy<RoadEdgeDetails>(() => Decode(geometry));
        }

        internal static CompiledCircuit Find(string id, string manifest, string content)
        {
            CompiledCircuit item;
            return Catalogue.Value.TryGetValue(id, out item) && item.Matches(manifest, content) ? item : null;
        }

        internal bool Matches(string manifestHash, string contentHash) =>
            manifest == manifestHash && content == contentHash;

        internal static T Parse<T>(byte[] bytes)
        {
            var settings = new JsonSerializerSettings {
                TypeNameHandling = TypeNameHandling.None, MetadataPropertyHandling = MetadataPropertyHandling.Ignore,
                MissingMemberHandling = MissingMemberHandling.Error, MaxDepth = 16, DateParseHandling = DateParseHandling.None
            };
            using (var reader = new JsonTextReader(new StringReader(new UTF8Encoding(false, true).GetString(bytes)))
                { MaxDepth = 16, DateParseHandling = DateParseHandling.None })
            {
                var token = JToken.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
                if (reader.Read()) throw new InvalidDataException("Trailing JSON content is not supported.");
                return token.ToObject<T>(JsonSerializer.Create(settings));
            }
        }

        internal static Dictionary<string, CompiledCircuit> ReadIndex(Stream stream)
        {
            var rows = new Dictionary<string, CompiledCircuit>(StringComparer.Ordinal);
            if (stream == null) return rows;
            using (var reader = new BinaryReader(stream, Encoding.UTF8, true))
            {
                if (reader.ReadString() != Contract) return rows;
                int count = Count(reader, 64);
                for (int i = 0; i < count; i++)
                {
                    string id = reader.ReadString(), manifest = reader.ReadString(), content = reader.ReadString();
                    int size = Count(reader, 16 * 1024 * 1024);
                    var bytes = reader.ReadBytes(size);
                    if (bytes.Length != size) throw new EndOfStreamException();
                    rows.Add(id, new CompiledCircuit(manifest, content, bytes));
                }
                if (stream.ReadByte() != -1) throw new InvalidDataException("Unexpected circuit index data.");
            }
            return rows;
        }

        private static int Count(BinaryReader reader, int limit)
        {
            int count = reader.ReadInt32();
            if (count < 0 || count > limit) throw new InvalidDataException("Invalid compiled circuit size.");
            return count;
        }

        // Managed arrays only. Decode on the first visible load. No scene, material,
        // collider, mutable wear map or vehicle state is shared between races.
        private static RoadEdgeDetails Decode(byte[] bytes)
        {
            using (var stream = new DeflateStream(new MemoryStream(bytes, false), CompressionMode.Decompress))
            using (var reader = new BinaryReader(new BufferedStream(stream, 32768)))
            {
                var loops = new Point3[Count(reader, 10000)][];
                for (int i = 0; i < loops.Length; i++) loops[i] = Points(reader);
                var result = new RoadEdgeDetails { loops = loops, lines = Mesh(reader), shoulders = Mesh(reader) };
                if (reader.BaseStream.ReadByte() != -1) throw new InvalidDataException("Invalid road detail data.");
                return result;
            }
        }

        private static Point3[] Points(BinaryReader reader)
        {
            var points = new Point3[Count(reader, 1000000)];
            for (int i = 0; i < points.Length; i++)
                points[i] = new Point3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            return points;
        }

        private static RoadDetailMesh Mesh(BinaryReader reader)
        {
            var vertices = Points(reader);
            var indices = new int[Count(reader, 3000000)];
            if (indices.Length % 3 != 0) throw new InvalidDataException("Invalid compiled triangles.");
            for (int i = 0; i < indices.Length; i++)
            {
                indices[i] = reader.ReadInt32();
                if ((uint)indices[i] >= vertices.Length) throw new InvalidDataException("Invalid compiled mesh index.");
            }
            return new RoadDetailMesh { vertices = vertices, triangles = indices };
        }
    }
}
