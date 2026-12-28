using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using BepInEx;
using CircuitSuperExpand.TrackFormat;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    public sealed class ValidatedTrackPackage
    {
        public TrackManifest Manifest { get; private set; }
        public TrackData Data { get; private set; }
        public string LayoutSha256 { get; private set; }
        internal Spawn[] RaceGrid { get; }
        internal readonly TrackValidation Validation;
        internal ValidatedTrackPackage(TrackManifest manifest, TrackData data, TrackValidation validation)
        {
            Manifest = manifest;
            Data = data;
            Validation = validation;
            LayoutSha256 = validation.Layout;
            RaceGrid = validation.CopyGrid();
        }
    }

    // Process-local only. Never reuse mutable gameplay data or a disk receipt.
    internal sealed class TrackValidation
    {
        private readonly string manifestHash, contentHash;
        private readonly Guid validator = typeof(PackageRules).Module.ModuleVersionId;
        private readonly Spawn[] grid;
        internal readonly string Layout;
        internal readonly CompiledCircuit Compiled;
        internal TrackValidation(string manifest, string content, TrackData data, CompiledCircuit compiled = null)
        {
            Compiled = compiled;
            manifestHash = manifest;
            contentHash = content;
            Layout = TrackLayoutIdentity.Compute(data);
            grid = (Spawn[])ExpansionStartingGrid.Resolve(data, RoadRibbonBuilder.Build(data)).Clone();
        }
        internal bool Matches(string manifest, string content) => manifest == manifestHash && content == contentHash
            && validator == typeof(PackageRules).Module.ModuleVersionId;
        internal Spawn[] CopyGrid() => (Spawn[])grid.Clone();
    }

    public static class TrackPackageReader
    {
        private static string SharedSnapshot(out string track,out string content)
        {
            track=content=null;var provider=WindowsTestGuard.VerifiedStandaloneProvider;
            if(provider==null||(bool?)provider.GetProperty("IsSharedAiBenchmark")?.GetValue(null,null)!=true)return null;
            track=(string)provider.GetProperty("SharedAiTrackId").GetValue(null,null);
            content=(string)provider.GetProperty("SharedAiSnapshotContentSha256").GetValue(null,null);
            string directory=(string)provider.GetProperty("SharedAiSnapshotDirectory").GetValue(null,null);
            if(string.IsNullOrEmpty(track)||string.IsNullOrEmpty(content)||string.IsNullOrEmpty(directory))
                throw new InvalidDataException("Shared AI snapshot capability is incomplete.");
            return directory;
        }
        public static string[] InstalledIds()
        {
            string sharedTrack,sharedContent;
            if(SharedSnapshot(out sharedTrack,out sharedContent)!=null)return new[]{sharedTrack};
            string directory = Path.Combine(Paths.PluginPath, "CircuitSuperExpand", "tracks");
            if (!Directory.Exists(directory)) throw new DirectoryNotFoundException("Installed track directory is missing.");
            RefuseLink(directory);
            var folders = Directory.GetDirectories(directory);
            if (folders.Length > 64) throw new InvalidDataException("At most 64 installed track packages are supported.");
            return folders.Select(Path.GetFileName).OrderBy(id => id, StringComparer.Ordinal).ToArray();
        }

        public static ValidatedTrackPackage ReadInstalled(string trackId) => ReadForRoom(trackId, null, null);

        // Only independent package reads run on workers. The caller consumes
        // results in catalogue order and rechecks both hashes before publication.
        internal static ValidatedTrackPackage[] PrepareCatalogue(string[] ids)
        {
            var prepared = new ValidatedTrackPackage[ids.Length];
            if (ids.Length < 2 || Environment.ProcessorCount < 2) return prepared;
            var options = new System.Threading.Tasks.ParallelOptions {
                MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount)
            };
            System.Threading.Tasks.Parallel.For(0, ids.Length, options, i =>
            {
                try { prepared[i] = ReadInstalled(ids[i]); }
                catch (Exception) { /* Retry this entry on the original diagnostic path. */ }
            });
            return prepared;
        }

        internal static ValidatedTrackPackage ReadForRoom(string trackId, TrackValidation previous, ValidatedTrackPackage prepared)
        {
            using (var timer = LoadingPhases.Begin("package-validation", trackId))
            {
                var result = ReadInstalledCore(trackId, previous, prepared);
                timer.CacheHit = ReferenceEquals(result, prepared) || ReferenceEquals(result.Validation, previous)
                    || result.Validation.Compiled != null;
                timer.Content = result.Manifest.contentSha256;
                timer.Complete();
                return result;
            }
        }

        private static ValidatedTrackPackage ReadInstalledCore(string trackId, TrackValidation previous, ValidatedTrackPackage prepared)
        {
            if (trackId == null || !Regex.IsMatch(trackId, @"^cse\.[a-z0-9][a-z0-9.-]{2,63}$"))
                throw new InvalidDataException("Invalid package identifier.");
            string sharedTrack,sharedContent;
            string snapshot=SharedSnapshot(out sharedTrack,out sharedContent);
            if(snapshot!=null&&trackId!=sharedTrack)throw new InvalidDataException("Shared AI worker cannot load another circuit.");
            string directory = snapshot??Path.Combine(Paths.PluginPath, "CircuitSuperExpand", "tracks", trackId);
            if (!Directory.Exists(directory)) throw new DirectoryNotFoundException("Track package directory is missing: " + trackId);
            RefuseLink(directory,snapshot);
            if (Directory.GetFileSystemEntries(directory).Length != 2)
                throw new InvalidDataException("Package must contain exactly manifest.json and track.json.");
            byte[] manifestBytes = ReadLimited(Path.Combine(directory, "manifest.json"));
            string manifestHash = Hash(manifestBytes);
            var manifest = CompiledCircuit.Parse<TrackManifest>(manifestBytes);
            if (manifest == null || manifest.trackId != trackId || manifest.contentFile != "track.json")
                throw new InvalidDataException("Manifest ID/folder mismatch or unsupported content filename.");
            // The final grant check hashes the file as a stream. No second
            // large JSON buffer is needed on the Unity thread.
            string trackPath = Path.Combine(directory, "track.json");
            byte[] bytes = prepared == null ? ReadLimited(trackPath) : null;
            string hash = bytes == null ? HashLimited(trackPath) : Hash(bytes);
            if (hash != manifest.contentSha256) throw new InvalidDataException("Content SHA256 mismatch.");
            if(snapshot!=null&&hash!=sharedContent)throw new InvalidDataException("Shared AI snapshot differs from the process grant.");
            // Only an unpublished, single-use worker result may be handed to
            // the main thread. Both files must still be byte-for-byte current.
            if (prepared != null)
            {
                if (!prepared.Validation.Matches(manifestHash, hash))
                    throw new InvalidDataException("Installed package changed during room preparation.");
                return prepared;
            }
            var data = CompiledCircuit.Parse<TrackData>(bytes);
            if (previous != null && previous.Matches(manifestHash, hash))
                return new ValidatedTrackPackage(manifest, data, previous);
            var compiled = CompiledCircuit.Find(trackId, manifestHash, hash);
            if (compiled == null)
            {
                var errors = PackageRules.Validate(manifest, data);
                if (errors.Count != 0) throw new InvalidDataException(string.Join("; ", errors.ToArray()));
            }
            return new ValidatedTrackPackage(manifest, data, new TrackValidation(manifestHash, hash, data, compiled));
        }

        private static string Hash(byte[] bytes)
        {
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        private static string HashLimited(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Package file must not be a link/reparse point.");
            using (var stream = File.OpenRead(path))
            using (var sha = SHA256.Create())
            {
                long length = stream.Length;
                if (length <= 0 || length > PackageRules.MaxJsonBytes)
                    throw new InvalidDataException("Package JSON size limit exceeded.");
                byte[] digest = sha.ComputeHash(stream);
                if (stream.Position != length || stream.Length != length)
                    throw new InvalidDataException("Package changed while being read.");
                return BitConverter.ToString(digest).Replace("-", "").ToLowerInvariant();
            }
        }

        private static void RefuseLink(string path,string snapshotBoundary=null)
        {
            // Do not let an unpacked package substitute an arbitrary local file.
            var item = new DirectoryInfo(Path.GetFullPath(path));
            // The installed BepInEx plugin directory is the trusted boundary.
            // This player reports an ancestor (Z:\home) as a reparse point.
            // Host deployment/launch guards verify installation ancestors; here
            // check the plugin directory and all package-owned descendants.
            string boundary = Path.GetFullPath(snapshotBoundary??Paths.PluginPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            while (item != null)
            {
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Package path contains a link/reparse point: " + item.FullName);
                if (string.Equals(item.FullName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), boundary, StringComparison.OrdinalIgnoreCase)) return;
                item = item.Parent;
            }
            throw new InvalidDataException("Package path is outside the installed plugin directory.");
        }

        private static byte[] ReadLimited(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Package file must not be a link/reparse point.");
            using (var stream = File.OpenRead(path))
            {
                if (stream.Length <= 0 || stream.Length > PackageRules.MaxJsonBytes)
                    throw new InvalidDataException("Package JSON size limit exceeded.");
                var bytes = new byte[(int)stream.Length]; int read = 0;
                while (read < bytes.Length)
                {
                    int count = stream.Read(bytes, read, bytes.Length - read);
                    if (count == 0) throw new EndOfStreamException();
                    read += count;
                }
                if (stream.ReadByte() != -1) throw new InvalidDataException("Package changed while being read.");
                return bytes;
            }
        }
    }
}
