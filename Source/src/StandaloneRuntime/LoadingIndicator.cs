using System;
using System.Collections.Generic;
using System.Diagnostics;
using CircuitSuperstars;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Sprites;
using Image = UnityEngine.UI.Image;

namespace CircuitSuperExpand.StandaloneRuntime
{
    // Continue the shipped piston animation when scene preparation blocks Unity's player loop.
    internal sealed class LoadingIndicator : MonoBehaviour
    {
        private const int FrameSize = 160;
        private const int SamplesPerSecond = 30;
        private const float BoundsPadding = .2f;
        private readonly Vector3[] corners = new Vector3[4];
        private Animator fadeAnimator, pistonAnimator;
        private CanvasGroup background, animationGroup;
        private RectTransform animationBounds;
        private LoadingIndicatorWindow window;
        private double cycleSeconds;

        internal static void Install(Harmony harmony)
        {
            harmony.Patch(AccessTools.DeclaredMethod(typeof(LoadingScreen), "Awake"),
                postfix: new HarmonyMethod(typeof(LoadingIndicator), nameof(Attach)));
        }

        private static void Attach(LoadingScreen __instance)
        {
            var fade = __instance.animatorController;
            var bounds = fade != null ? fade.transform.Find("LoadingAnimations") as RectTransform : null;
            var piston = bounds != null ? bounds.GetComponentInChildren<Animator>() : null;
            if (piston == null) return;

            var indicator = __instance.gameObject.AddComponent<LoadingIndicator>();
            indicator.fadeAnimator = fade;
            indicator.pistonAnimator = piston;
            indicator.animationBounds = bounds;
            indicator.background = fade.GetComponent<CanvasGroup>();
            indicator.animationGroup = bounds.GetComponent<CanvasGroup>();
        }

        private void Start()
        {
            if (background == null || animationGroup == null) return;
            try
            {
                var clips = pistonAnimator.runtimeAnimatorController.animationClips;
                if (clips.Length != 1 || !clips[0].isLooping || !(clips[0].length > 0)) return;
                cycleSeconds = clips[0].length;
                window = new LoadingIndicatorWindow(CaptureFrames(animationBounds, clips[0]), FrameSize);
            }
            catch (Exception error)
            {
                UnityEngine.Debug.LogWarning("Could not prepare the loading animation fallback: " + error.Message);
            }
        }

        private void LateUpdate()
        {
            if (window == null) return;
            if (window.Error != null)
            {
                UnityEngine.Debug.LogWarning("The loading animation fallback is unavailable: " + window.Error);
                window.Dispose();
                window = null;
                return;
            }
            var gameWindow = LoadingIndicatorWindow.GetActiveWindow();
            if (gameWindow == IntPtr.Zero || Screen.fullScreenMode == FullScreenMode.ExclusiveFullScreen
                || !fadeAnimator.GetBool("Enabled") || background.alpha < .98f || animationGroup.alpha < .05f)
            {
                window.Clear();
                return;
            }

            animationBounds.GetWorldCorners(corners);
            var min = RectTransformUtility.WorldToScreenPoint(null, corners[0]);
            var max = RectTransformUtility.WorldToScreenPoint(null, corners[2]);
            var padding = (max - min) * BoundsPadding;
            min -= padding;
            max += padding;
            var state = pistonAnimator.GetCurrentAnimatorStateInfo(0);
            double speed = pistonAnimator.speed * state.speed * state.speedMultiplier;
            if (!(speed > 0) || float.IsNaN(state.normalizedTime))
            {
                window.Clear();
                return;
            }
            window.Observe(new LoadingIndicatorWindow.Frame(gameWindow, min.x / Screen.width, 1 - max.y / Screen.height,
                (max.x - min.x) / Screen.width, (max.y - min.y) / Screen.height,
                Stopwatch.GetTimestamp(), state.normalizedTime, speed / cycleSeconds));
        }

        private void OnDisable() { window?.Clear(); }
        private void OnDestroy() { window?.Dispose(); }

        private static int[][] CaptureFrames(RectTransform original, AnimationClip clip)
        {
            // Sample the actual clip without changing the native loading canvas.
            var clone = Instantiate(original);
            var images = clone.GetComponentsInChildren<Image>();
            try
            {
                var animator = clone.GetComponentInChildren<Animator>();
                animator.enabled = false;
                var textures = new Dictionary<Sprite, SpritePixels>();
                var sprites = new SpritePixels[images.Length];
                for (int i = 0; i < images.Length; i++)
                {
                    var sprite = images[i].sprite;
                    if (!textures.TryGetValue(sprite, out var pixels))
                        textures.Add(sprite, pixels = ReadSprite(sprite));
                    sprites[i] = pixels;
                }

                int count = Mathf.Clamp(Mathf.CeilToInt(clip.length * SamplesPerSecond), 2, 120);
                var frames = new int[count][];
                var worldCorners = new Vector3[4];
                var bounds = clone.rect;
                var padding = bounds.size * BoundsPadding;
                bounds.min -= padding;
                bounds.max += padding;
                bool animated = false;
                for (int sample = 0; sample < count; sample++)
                {
                    clip.SampleAnimation(animator.gameObject, clip.length * sample / count);
                    var frame = new int[FrameSize * FrameSize];
                    for (int i = 0; i < images.Length; i++)
                    {
                        images[i].rectTransform.GetWorldCorners(worldCorners);
                        // Unity lists corners bottom-left, top-left, top-right, bottom-right.
                        var topLeft = FramePoint(clone, bounds, worldCorners[1]);
                        var topRight = FramePoint(clone, bounds, worldCorners[2]);
                        var bottomLeft = FramePoint(clone, bounds, worldCorners[0]);
                        Composite(frame, sprites[i], topLeft, topRight - topLeft, bottomLeft - topLeft);
                    }
                    if (!animated && sample > 0)
                        for (int pixel = 0; pixel < frame.Length; pixel++)
                            if (frame[pixel] != frames[0][pixel]) { animated = true; break; }
                    frames[sample] = frame;
                }
                if (!animated) throw new InvalidOperationException("The piston clip produced no visible motion.");
                return frames;
            }
            finally { Destroy(clone.gameObject); }
        }

        private static Vector2 FramePoint(RectTransform root, Rect bounds, Vector3 world)
        {
            var point = root.InverseTransformPoint(world);
            return new Vector2((point.x - bounds.xMin) * FrameSize / bounds.width,
                (bounds.yMax - point.y) * FrameSize / bounds.height);
        }

        private sealed class SpritePixels
        {
            internal Color32[] Colors;
            internal int Width, Height;
            internal Vector4 Padding;
        }

        private static SpritePixels ReadSprite(Sprite sprite)
        {
            var texture = sprite.texture;
            var uv = DataUtility.GetOuterUV(sprite);
            var uvSize = new Vector2(uv.z - uv.x, uv.w - uv.y);
            int width = Mathf.RoundToInt(uvSize.x * texture.width), height = Mathf.RoundToInt(uvSize.y * texture.height);
            var previous = RenderTexture.active;
            var target = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32);
            Texture2D pixels = null;
            try
            {
                Graphics.Blit(texture, target, uvSize, new Vector2(uv.x, uv.y));
                RenderTexture.active = target;
                pixels = new Texture2D(width, height, TextureFormat.RGBA32, false);
                pixels.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                // Use the same transparent inset as the native Unity Image.
                var padding = DataUtility.GetPadding(sprite);
                var size = sprite.rect.size;
                return new SpritePixels
                {
                    Colors = pixels.GetPixels32(), Width = width, Height = height,
                    Padding = new Vector4(padding.x / size.x, padding.y / size.y, padding.z / size.x, padding.w / size.y)
                };
            }
            finally
            {
                if (pixels != null) Destroy(pixels);
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(target);
            }
        }

        private static void Composite(int[] frame, SpritePixels sprite, Vector2 topLeft, Vector2 across, Vector2 down)
        {
            var padding = sprite.Padding;
            topLeft += across * padding.x + down * padding.w;
            across *= 1 - padding.x - padding.z;
            down *= 1 - padding.y - padding.w;
            float area = across.x * down.y - across.y * down.x;
            if (Mathf.Abs(area) < .01f) return;
            for (int y = 0; y < FrameSize; y++)
            for (int x = 0; x < FrameSize; x++)
            {
                float dx = x + .5f - topLeft.x, dy = y + .5f - topLeft.y;
                float u = (dx * down.y - dy * down.x) / area;
                float v = (dy * across.x - dx * across.y) / area;
                if (u < 0 || u >= 1 || v < 0 || v >= 1) continue;
                int sx = (int)(u * sprite.Width), sy = sprite.Height - 1 - (int)(v * sprite.Height);
                var color = sprite.Colors[sy * sprite.Width + sx];
                if (color.a == 0) continue;
                int index = y * FrameSize + x;
                int previous = frame[index], alpha = color.a, remainder = 255 - alpha;
                int red = (color.r * alpha + ((previous >> 16) & 255) * remainder) / 255;
                int green = (color.g * alpha + ((previous >> 8) & 255) * remainder) / 255;
                int blue = (color.b * alpha + (previous & 255) * remainder) / 255;
                frame[index] = red << 16 | green << 8 | blue;
            }
        }
    }
}
