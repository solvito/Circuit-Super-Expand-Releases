using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using CircuitSuperExpand.TrackFormat;

internal static class LayoutHistoryBuilder
{
    internal static int Generate(string root,string output)
    {
        root=Path.GetFullPath(root);
        var options=new JsonSerializerOptions{IncludeFields=true,MaxDepth=16,
            UnmappedMemberHandling=System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow};
        var rows=new SortedDictionary<string,string>(StringComparer.Ordinal);int rejected=0;
        string[] sources={"build/tracks","build/export-history","build/standalone/revisions","build/standalone/game/BepInEx/plugins/CircuitSuperExpand/tracks"};
        foreach(var relative in sources)
        {
            string directory=Path.Combine(root,relative);if(!Directory.Exists(directory))continue;
            foreach(string path in Directory.EnumerateFiles(directory,"track.json",SearchOption.AllDirectories))
            {
                try
                {
                    var file=new FileInfo(path);if(file.Length>PackageRules.MaxJsonBytes)throw new InvalidDataException();
                    var manifest=JsonSerializer.Deserialize<TrackManifest>(File.ReadAllText(Path.Combine(file.DirectoryName!,"manifest.json")),options)!;
                    byte[] bytes=File.ReadAllBytes(path);string hash=Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                    if(hash!=manifest.contentSha256||!Regex.IsMatch(manifest.trackId??"",@"^cse\.[a-z0-9][a-z0-9.-]*$"))throw new InvalidDataException();
                    var data=JsonSerializer.Deserialize<TrackData>(bytes,options)!;
                    if(data.centreline==null||data.centreline.Length<3||data.roadWidth<=0)throw new InvalidDataException();
                    rows[manifest.trackId+"\t"+hash]=TrackLayoutIdentity.Compute(data);
                }
                catch(Exception error)when(error is IOException or JsonException or ArgumentException or NullReferenceException)
                {rejected++;}
            }
        }
        if(rows.Count==0)throw new InvalidDataException("No verified legacy layouts found.");
        string text="# CSE driving layout 1: track ID, verified content SHA256, layout SHA256\n"+string.Join("\n",rows.Select(r=>r.Key+"\t"+r.Value))+"\n";
        File.WriteAllText(output,text,new System.Text.UTF8Encoding(false));
        Console.WriteLine($"Saved {rows.Count} verified legacy layout identities; skipped {rejected} unsupported/unverified packages.");return 0;
    }
}
