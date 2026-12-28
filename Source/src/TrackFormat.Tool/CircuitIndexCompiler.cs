using System.IO.Compression;
using System.Security.Cryptography;
using CircuitSuperExpand.RuntimeIntegration;
using CircuitSuperExpand.TrackFormat;

internal static class CircuitIndexCompiler
{
    public static int Compile(string output, string[] directories)
    {
        if (directories.Length > 64) throw new InvalidDataException("Too many circuits.");
        var buffer = new MemoryStream();
        using var index = new BinaryWriter(buffer, System.Text.Encoding.UTF8, true);
        index.Write(CompiledCircuit.Contract);
        index.Write(directories.Length);
        var originals = new Dictionary<string, (string manifest, string content, RoadEdgeDetails? edges)>();
        foreach (string path in directories.OrderBy(Path.GetFileName, StringComparer.Ordinal))
        {
            var directory = new DirectoryInfo(path);
            for (DirectoryInfo? p = directory; p != null; p = p.Parent)
                if ((p.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Linked circuit directory.");
            if (directory.GetFileSystemInfos().Length != 2) throw new InvalidDataException("Unexpected package files.");
            byte[] manifest = Read(directory, "manifest.json"), track = Read(directory, "track.json");
            var header = CompiledCircuit.Parse<TrackManifest>(manifest);
            string manifestHash = Digest(manifest), content = Digest(track);
            if (header == null || header.trackId != directory.Name || header.contentSha256 != content)
                throw new InvalidDataException("Circuit identity or SHA256 mismatch: " + directory.Name);
            var data = CompiledCircuit.Parse<TrackData>(track);
            var errors = PackageRules.Validate(header, data);
            if (errors.Count != 0) throw new InvalidDataException(directory.Name + ": " + string.Join("; ", errors));
            ExpansionStartingGrid.Resolve(data, RoadRibbonBuilder.Build(data));
            var edges = RoadEdgeBuilder.Build(data);
            originals.Add(header.trackId, (manifestHash, content, edges));
            index.Write(header.trackId);
            index.Write(manifestHash);
            index.Write(content);
            byte[] geometry = edges == null ? Array.Empty<byte>() : Encode(edges);
            index.Write(geometry.Length);
            index.Write(geometry);
            Console.WriteLine($"Validated {header.trackId} {content} ({geometry.Length} bytes of road detail)");
        }
        index.Flush();
        buffer.Position = 0;
        var decoded = CompiledCircuit.ReadIndex(buffer);
        foreach (var (id, original) in originals)
        {
            if (!decoded.TryGetValue(id, out var entry) || !entry.Matches(original.manifest, original.content)
                || !EncodeOrEmpty(entry.Edges?.Value).SequenceEqual(EncodeOrEmpty(original.edges)))
                throw new InvalidDataException("Compiled geometry did not round-trip: " + id);
        }
        File.WriteAllBytes(output, buffer.ToArray());
        return 0;
    }

    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static byte[] Read(DirectoryInfo directory, string file)
    {
        var info = new FileInfo(Path.Combine(directory.FullName, file));
        if (!info.Exists || info.Length <= 0 || info.Length > PackageRules.MaxJsonBytes ||
            (info.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Invalid " + file);
        var bytes = File.ReadAllBytes(info.FullName);
        if (bytes.Length != info.Length) throw new InvalidDataException("Changed " + file);
        return bytes;
    }

    private static byte[] EncodeOrEmpty(RoadEdgeDetails? edges) =>
        edges == null ? Array.Empty<byte>() : Encode(edges);
    private static byte[] Encode(RoadEdgeDetails edges)
    {
        using var output = new MemoryStream();
        using (var compressed = new DeflateStream(output, CompressionLevel.Fastest, true))
        using (var writer = new BinaryWriter(new BufferedStream(compressed, 32768)))
        {
            void Points(Point3[] points)
            {
                writer.Write(points.Length);
                foreach (var p in points) { writer.Write(p.x); writer.Write(p.y); writer.Write(p.z); }
            }
            writer.Write(edges.loops.Length);
            foreach (var loop in edges.loops) Points(loop);
            foreach (var mesh in new[] { edges.lines, edges.shoulders })
            {
                Points(mesh.vertices);
                writer.Write(mesh.triangles.Length);
                foreach (int i in mesh.triangles) writer.Write(i);
            }
        }
        return output.ToArray();
    }
}
