using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // The launch provider validates its own identity and this runtime's bytes in
    // WindowsTestGuard. A selected track grant is separate from offline Practice.
    internal static class PrivateTrackCapability
    {
        // Cache binding only. Every invocation still observes the current room,
        // live authentication and provider identity.
        private sealed class Bindings
        {
            internal readonly Type Provider;
            internal readonly Func<bool> Native, Retain;
            internal readonly Func<string> Selected;
            internal readonly Func<string[]> Ids;
            internal readonly Func<string, string, bool, bool> Check;
            private const BindingFlags Flags = BindingFlags.Static | BindingFlags.Public;
            private Func<T> Getter<T>(string name)
            {
                var method = Provider.GetProperty(name, Flags)?.GetGetMethod();
                return method?.ReturnType == typeof(T) ? (Func<T>)method.CreateDelegate(typeof(Func<T>)) : null;
            }
            internal Bindings(Type provider)
            {
                Provider = provider;
                Native = Getter<bool>("IsNativePrivateSetup");
                Retain = Getter<bool>("PrivateRoomCanRetainTrack");
                Selected = Getter<string>("PrivateTrackId");
                Ids = Getter<string[]>("PrivateTrackIds");
                var method = provider.GetMethod("CanUsePrivateTrack", Flags, null,
                    new[] { typeof(string), typeof(string), typeof(bool) }, null);
                if (method?.ReturnType == typeof(bool))
                    Check = (Func<string,string,bool,bool>)method.CreateDelegate(typeof(Func<string,string,bool,bool>));
            }
        }
        private static Bindings bindings;
        private static Bindings Current
        {
            get
            {
                var provider = WindowsTestGuard.VerifiedStandaloneProvider;
                if (provider == null) return null;
                return bindings?.Provider == provider ? bindings : (bindings = new Bindings(provider));
            }
        }
        internal static bool IsNativeSetup => Current?.Native?.Invoke() == true;

        internal static string[] TrackIds
        {
            get
            {
                var api = Current;
                if (api?.Native?.Invoke() == true && api.Ids != null)
                    return (api.Ids() ?? Array.Empty<string>())
                        .Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).ToArray();
                var selected = SelectedTrackId;
                return selected == null ? new string[0] : new[] { selected };
            }
        }

        internal static string SelectedTrackId => Current?.Selected?.Invoke();

        internal static bool CanUse(ValidatedTrackPackage package, bool requireAdmission)
        {
            return package != null && Current?.Check?.Invoke(package.Manifest.trackId,
                package.Manifest.contentSha256, requireAdmission) == true;
        }

        internal static bool PhysicsOnly
        { get { return Application.isBatchMode && SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null; } }

        internal static bool CanRetainForRoom(ValidatedTrackPackage package)
        {
            return CanUse(package, false) && Current?.Retain?.Invoke() == true;
        }

        internal static void WriteConstruction(ValidatedTrackPackage package, string scene,
            string loadedSceneName, string pathId, float pathLength, bool physicsOnly)
        {
            if (!CanUse(package, true)) throw new InvalidOperationException("Private track admission expired during construction.");
            string directory = WindowsTestGuard.VerifiedStandaloneEvidenceDirectory;
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
                throw new IOException("Verified private-track evidence directory is unavailable.");
            string path = Path.Combine(directory, "private-track-constructed.json");
            for (var current = new DirectoryInfo(Path.GetFullPath(path)); current != null; current = current.Parent)
                if ((Directory.Exists(current.FullName) || File.Exists(current.FullName))
                    && (File.GetAttributes(current.FullName) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Private-track evidence path contains a link.");
            File.WriteAllText(path, JsonConvert.SerializeObject(new {
                pid = Process.GetCurrentProcess().Id,
                trackId = package.Manifest.trackId,
                contentSha256 = package.Manifest.contentSha256,
                scene,
                loadedSceneName,
                pathId,
                pathLength,
                spawns = package.Data.spawns.Length,
                checkpoints = package.Data.checkpoints.Length,
                physicsOnly
            }, Formatting.Indented));
        }
    }
}
