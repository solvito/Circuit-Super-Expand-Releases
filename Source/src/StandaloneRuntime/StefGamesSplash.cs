using System;
using System.IO;
using System.Runtime.InteropServices;
using CircuitSuperstars;
using FMOD;
using FMODUnity;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public sealed partial class StandalonePlugin
    {
        private static bool EditorGridLaunch => context?.mode=="local" && (context.profileId=="ai-benchmark"||context.sharedAiBenchmark)
            && Environment.GetEnvironmentVariable("CSE_EDITOR_GRID_LAUNCH")=="1";

        private static System.Collections.IEnumerator EnterEditorTestFrontEnd()
        {
            yield return null;
            GameStateManager.Instance.FlowToFrontEndOffline();
        }

        // The studio card can fade before the announcer finishes.
        internal static void FinishStartupVoice(Channel playback, Sound clip)
        {
            instance.StartCoroutine(ReleaseAfterPlayback(playback, clip));
        }

        private static System.Collections.IEnumerator ReleaseAfterPlayback(Channel playback, Sound clip)
        {
            try
            {
                bool playing;
                while (playback.isPlaying(out playing) == RESULT.OK && playing)
                    yield return null;
            }
            finally { clip.release(); }
        }

        private static bool InstallStefGamesSplash(SplashScreenManager __instance,ref System.Collections.IEnumerator __result)
        {
            if(EditorGridLaunch){__result=EnterEditorTestFrontEnd();return false;}
            // Change the contents of the native studio card before its timeline starts.
            foreach (var sceneRoot in __instance.gameObject.scene.GetRootGameObjects())
            {
                var card = sceneRoot.transform.Find("OFGRoot");
                if (card == null) continue;
                try
                {
                    var logo = card.Find("OFGLogo").GetComponent<Image>();
                    var credit = card.Find("OFGText").GetComponent<TextMeshProUGUI>();
                    var splash = card.gameObject.AddComponent<StefGamesSplash>();
                    splash.Initialize(logo, credit, !context.aiBenchmarkMuted, message => instance.Logger.LogWarning(message));
                    instance.Logger.LogInfo("Stef Games studio card installed in the native startup timeline.");
                }
                catch (Exception error) { instance.Logger.LogWarning("Stef Games studio card unavailable: " + error.Message); }
                return true;
            }
            instance.Logger.LogWarning("Stef Games studio card could not find the native studio card.");
            return true;
        }
    }

    internal sealed class StefGamesSplash : MonoBehaviour
    {
        private Texture2D artwork;
        private Sprite sprite;
        private byte[] voice;
        private Sound sound;
        private Channel channel;
        private Action<string> warn;

        internal void Initialize(Image logo, TextMeshProUGUI credit, bool playVoice, Action<string> logWarning)
        {
            warn = logWarning;
            if (playVoice) voice = ReadAsset("wav");
            artwork = new Texture2D(2, 2);
            if (!ImageConversion.LoadImage(artwork, ReadAsset("png"), true))
                throw new InvalidDataException("Invalid startup artwork.");
            sprite = Sprite.Create(artwork, new Rect(0, 0, artwork.width, artwork.height),
                new Vector2(.5f, .5f), 100, 0, SpriteMeshType.FullRect);
            logo.sprite = sprite;
            logo.preserveAspect = true;
            Stretch(logo.rectTransform, new Vector2(0, .09f), Vector2.one);

            Stretch(credit.rectTransform, new Vector2(.05f, 0), new Vector2(.95f, .09f));
            credit.enableAutoSizing = true;
            credit.fontSizeMin = 9;
            credit.fontSizeMax = 17;
        }

        private static void Stretch(RectTransform rect, Vector2 min, Vector2 max)
        {
            rect.anchorMin = min;
            rect.anchorMax = max;
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;
        }

        private static byte[] ReadAsset(string extension)
        {
            using (var stream = typeof(StefGamesSplash).Assembly.GetManifestResourceStream(
                "CircuitSuperExpand.Startup.StefGames." + extension))
            using (var buffer = new MemoryStream())
            {
                if (stream == null) throw new InvalidDataException("Missing startup " + extension + " resource.");
                stream.CopyTo(buffer);
                return buffer.ToArray();
            }
        }

        private void OnEnable()
        {
            if (voice == null) return;
            try
            {
                var system = RuntimeManager.CoreSystem;
                var info = new CREATESOUNDEXINFO
                {
                    cbsize = Marshal.SizeOf(typeof(CREATESOUNDEXINFO)),
                    length = (uint)voice.Length
                };
                Check(system.createSound(voice, MODE.OPENMEMORY | MODE._2D | MODE.LOOP_OFF, ref info, out sound));
                Check(system.playSound(sound, default(ChannelGroup), true, out channel));
                // The raw Core channel bypasses the Studio mix, so apply the startup master gain here.
                Check(channel.setVolume(.5f));
                Check(channel.setPaused(false));
                StandalonePlugin.FinishStartupVoice(channel, sound);
                channel = default(Channel);
                sound = default(Sound);
            }
            catch (Exception error)
            {
                warn("Stef Games startup voice unavailable: " + error.Message);
                OnDisable();
            }
            finally { voice = null; }
        }

        private static void Check(RESULT result)
        {
            if (result != RESULT.OK) throw new InvalidOperationException(result.ToString());
        }

        private void OnDisable()
        {
            if (channel.hasHandle()) channel.stop();
            if (sound.hasHandle()) sound.release();
            channel = default(Channel);
            sound = default(Sound);
        }

        private void OnDestroy()
        {
            Destroy(sprite);
            Destroy(artwork);
        }
    }
}
