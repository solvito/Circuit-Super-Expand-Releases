using System.Security.Cryptography;
using System.Text.Json;
using CircuitSuperExpand.TrackFormat;
using CircuitSuperExpand.RuntimeIntegration;

try
{
    if(args.Length==3&&args[0]=="layout-history")return LayoutHistoryBuilder.Generate(args[1],args[2]);
    if(args.Length>=3 && args[0]=="compile-circuits")return CircuitIndexCompiler.Compile(args[1],args[2..]);
    bool inspectAi=args.Length==3&&args[0]=="inspect-ai";
    int requestedCars = 0;
    if (!inspectAi && ((args.Length != 2 && args.Length != 3) || args[0] != "validate" ||
        (args.Length == 3 && (!int.TryParse(args[2], out requestedCars) || requestedCars < 1 || requestedCars > ExpansionStartingGrid.Maximum))))
        throw new ArgumentException("Usage: CircuitSuperExpand.TrackFormat.Tool validate <package-directory> [cars-on-grid] | inspect-ai <package-directory> <runtime-dll>");
    string directory = Path.GetFullPath(args[1]);
    var options = new JsonSerializerOptions { IncludeFields = true, MaxDepth = 16,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow };
    byte[] manifestBytes = Read("manifest.json");
    var manifest = JsonSerializer.Deserialize<TrackManifest>(manifestBytes, options)
        ?? throw new InvalidDataException("Missing manifest.");
    if (manifest.contentFile != "track.json") throw new InvalidDataException("Content filename must be track.json.");
    byte[] bytes = Read("track.json");
    if (Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() != manifest.contentSha256)
        throw new InvalidDataException("Content SHA256 mismatch.");
    // Preserve the CLI's strict syntax/unknown-field checks. Use the game's
    // reader for all geometry so floating-point conversion and duplicates agree.
    JsonSerializer.Deserialize<TrackData>(bytes, options);
    manifest = CompiledCircuit.Parse<TrackManifest>(manifestBytes);
    var data = CompiledCircuit.Parse<TrackData>(bytes);
    var errors = PackageRules.Validate(manifest, data);
    if (errors.Count != 0) throw new InvalidDataException(string.Join("; ", errors));
    if(inspectAi)
    {
        Console.WriteLine(InstalledAiInspection.Read(args[2],manifest,data,options));
        return 0;
    }
    var mesh = RoadRibbonBuilder.Build(data);
    int raceCapacity = ExpansionStartingGrid.Resolve(data, mesh).Length;
    if (requestedCars > raceCapacity)
        throw new InvalidDataException($"{manifest.displayName} supports {raceCapacity} cars on the grid. Requested {requestedCars}.");
    Console.WriteLine($"PASS {manifest.trackId}; build={manifest.gameBuild}; vertices={mesh.Vertices.Length}; triangles={mesh.Triangles.Length / 3}; raceCapacity={raceCapacity}; SHA256={manifest.contentSha256}");
    return 0;

    byte[] Read(string name)
    {
        var file = new FileInfo(Path.Combine(directory, name));
        if (!file.Exists || file.Length <= 0 || file.Length > PackageRules.MaxJsonBytes)
            throw new InvalidDataException($"Missing or oversized {name}.");
        for (DirectoryInfo? parent = file.Directory; parent != null; parent = parent.Parent)
            if ((parent.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Package path must not contain links/reparse points.");
        if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Package file must not be a link/reparse point.");
        byte[] result = File.ReadAllBytes(file.FullName);
        if (result.Length != file.Length || result.Length > PackageRules.MaxJsonBytes)
            throw new InvalidDataException("Package changed while being read.");
        return result;
    }
}
catch (Exception error) when (error is InvalidDataException or IOException or ArgumentException or JsonException or Newtonsoft.Json.JsonException or UnauthorizedAccessException or BadImageFormatException)
{
    Console.Error.WriteLine("Package rejected: " + error.Message);
    return 1;
}
