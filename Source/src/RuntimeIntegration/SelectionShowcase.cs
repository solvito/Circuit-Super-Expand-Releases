using System.Collections.Generic;
using System.IO;
using CircuitSuperExpand.TrackFormat;
using Newtonsoft.Json.Linq;
using UnityEngine;
using Object = UnityEngine.Object;

namespace CircuitSuperExpand.RuntimeIntegration
{
    internal static class SelectionShowcase
    {
        private const string ResourcePrefix = "CircuitSuperExpand.Previews.";
        private static JObject maps;
        private static readonly System.Func<int> ReadTime = TimeProvider();

        private static System.Func<int> TimeProvider()
        {
            var getter = WindowsTestGuard.VerifiedStandaloneProvider?.GetProperty("SelectionStartMinute")?.GetGetMethod();
            return getter == null ? null : (System.Func<int>)System.Delegate.CreateDelegate(typeof(System.Func<int>), getter);
        }

        internal static int Minute => ReadTime?.Invoke() ?? -1;

        internal static Sprite TimedPhoto(string id, int minute, List<Object> assets) =>
            minute < 0 ? null : Load(id + "." + minute + ".jpg", assets);

        internal static Sprite[] Create(ValidatedTrackPackage package, Sprite fallback, List<Object> assets)
        {
            string id = package.Manifest.trackId;
            if (maps == null)
            {
                using (var stream = Open("maps.json"))
                {
                    if (stream == null) return new[] { fallback };
                    using (var reader = new StreamReader(stream))
                        maps = JObject.Parse(reader.ReadToEnd());
                }
            }
            var entry = maps[id];
            bool currentRoute = entry != null && (string)entry["routeSha256"] == SelectionMapRaster.RouteSha256(package.Data);
            var map = currentRoute ? Load(id + ".map.png", assets) ?? fallback : fallback;
            var photo = Load(id + ".jpg", assets);
            return photo != null ? new[] { photo, map } : new[] { map };
        }

        private static Stream Open(string name)
        {
            return typeof(SelectionShowcase).Assembly.GetManifestResourceStream(ResourcePrefix + name);
        }

        private static Sprite Load(string name, List<Object> assets)
        {
            using (var stream = Open(name))
            {
                if (stream == null) return null;
                using (var bytes = new MemoryStream())
                {
                    stream.CopyTo(bytes);
                    var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false)
                    {
                        name = "CSE selection preview " + name,
                        filterMode = FilterMode.Bilinear,
                        wrapMode = TextureWrapMode.Clamp
                    };
                    assets.Add(texture);
                    if (!ImageConversion.LoadImage(texture, bytes.ToArray(), true))
                    {
                        FeatureLog.Source.LogWarning("Unreadable circuit preview " + name);
                        return null;
                    }
                    var sprite = Sprite.Create(texture, new Rect(0, 0, texture.width, texture.height),
                        new Vector2(.5f, .5f), 100, 0, SpriteMeshType.FullRect);
                    assets.Add(sprite);
                    return sprite;
                }
            }
        }

    }
}
