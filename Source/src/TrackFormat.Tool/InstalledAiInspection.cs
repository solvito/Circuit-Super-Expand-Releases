using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using CircuitSuperExpand.TrackFormat;

internal static class InstalledAiInspection
{
    private const string ResourcePrefix = "CircuitSuperExpand.CircuitAi.";
    private sealed record SharedProfile(string vehicle, string presetId, bool routeCandidate,
        bool differentRouteLayout, string? validatedRun, string? previousValidatedRun);

    internal static string Read(string runtimePath,TrackManifest manifest,TrackData data,JsonSerializerOptions options)
    {
        using var stream=File.OpenRead(runtimePath);
        using var pe=new PEReader(stream);
        var metadata=pe.GetMetadataReader();
        var resources=metadata.ManifestResources.Select(metadata.GetManifestResource)
            .Where(resource=>resource.Implementation.IsNil)
            .ToDictionary(resource=>metadata.GetString(resource.Name),StringComparer.Ordinal);
        using var catalogue=ReadCatalogue(pe,resources,"catalogue.json")
            ??throw new InvalidDataException("The installed runtime has no published AI catalogue.");
        string layout=TrackLayoutIdentity.Compute(data);
        var profiles=catalogue.RootElement.GetProperty("profiles").EnumerateArray()
            .Where(entry=>entry.GetProperty("track").GetString()==manifest.trackId&&entry.GetProperty("pathIndex").GetInt32()==0)
            .Select(entry=>new { entry, layoutMatched=manifest.contentSha256==entry.GetProperty("contentSha256").GetString()
                ||TrackLayoutIdentity.Compatible(manifest.trackId,manifest.contentSha256,layout,entry.GetProperty("contentSha256").GetString(),
                    Text(entry,"layoutSha256")) })
            .ToArray();
        using var conquest=ReadCatalogue(pe,resources,"shared-conquest-default.json");
        using var roadRebel=manifest.trackId=="cse.track.20b4c410cb60" || !manifest.trackId.StartsWith("cse.",StringComparison.Ordinal)
            ?null:ReadCatalogue(pe,resources,"shared-road-rebel-default.json");
        var shared=new[]{Shared(conquest),Shared(roadRebel)}.OfType<SharedProfile>().ToArray();
        return JsonSerializer.Serialize(new { manifest.contentSha256,layout,profiles,shared,manual=data.vehicleAi,
            defaults=data.ai?.racing??new AiRaceSettings() },options);

        SharedProfile? Shared(JsonDocument? stored)
        {
            if(stored==null)return null;
            var preset=stored.RootElement;
            var routes=preset.GetProperty("routes").EnumerateArray()
                .Where(route=>Text(route,"track")==manifest.trackId&&route.GetProperty("pathIndex").GetInt32()==0)
                .ToArray();
            JsonElement selected = default;
            foreach (string revision in TrackLayoutIdentity.KerbLineage(manifest.trackId,layout))
            {
                selected=routes.SingleOrDefault(route=>Text(route,"layoutSha256")==revision);
                if(selected.ValueKind!=JsonValueKind.Undefined)break;
            }
            if(selected.ValueKind==JsonValueKind.Undefined)
            {
                var compatible=routes.Where(route=>Text(route,"validatedRun")!=null
                    ?TrackLayoutIdentity.ReviewedAiRouteTransfer(manifest.trackId,layout,Text(route,"layoutSha256"))
                    :TrackLayoutIdentity.CompatibleAiRoute(manifest.trackId,manifest.contentSha256,layout,
                        Text(route,"contentSha256"),Text(route,"layoutSha256"))).Take(2).ToArray();
                if(compatible.Length==1)selected=compatible[0];
            }
            // Inspection reports a candidate. The race still validates it against the native vehicle and scene.
            bool hasRoute=resources.ContainsKey(ResourcePrefix+Text(selected,"referenceSha256")+".json.gz")
                ||resources.ContainsKey(ResourcePrefix+Text(selected,"fittedLineSha256")+".json");
            var latestValidated=routes.LastOrDefault(route=>Text(route,"validatedRun")!=null);
            return new SharedProfile(preset.GetProperty("vehicle").GetString()!,preset.GetProperty("presetId").GetString()!,
                hasRoute,hasRoute&&Text(selected,"layoutSha256")!=layout,
                hasRoute?Text(selected,"validatedRun"):null,hasRoute?null:Text(latestValidated,"validatedRun"));
        }
    }

    private static string? Text(JsonElement value,string name)
        =>value.ValueKind==JsonValueKind.Object&&value.TryGetProperty(name,out var field)?field.GetString():null;

    private static JsonDocument? ReadCatalogue(PEReader pe,Dictionary<string,ManifestResource> resources,string name)
    {
        if(!resources.TryGetValue(ResourcePrefix+name,out var resource))return null;
        var directory=pe.PEHeaders.CorHeader!.ResourcesDirectory;
        int offset=checked((int)resource.Offset);
        if(offset>directory.Size-sizeof(int))
            throw new InvalidDataException("Invalid embedded AI catalogue.");
        var reader=pe.GetSectionData(directory.RelativeVirtualAddress).GetReader(offset,directory.Size-offset);
        int size=reader.ReadInt32();
        if(size<=0||size>reader.RemainingBytes||size>PackageRules.MaxJsonBytes)
            throw new InvalidDataException("Invalid embedded AI catalogue size.");
        return JsonDocument.Parse(reader.ReadBytes(size));
    }
}
