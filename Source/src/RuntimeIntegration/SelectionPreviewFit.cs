using System.Collections.Generic;
using CircuitSuperstars;
using UnityEngine;
using UnityEngine.UI;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // The native Image preserves aspect against its own rectangle. Some of
    // that rectangle can be outside a parent mask or the visible canvas.
    internal sealed class SelectionPreviewFit : BaseMeshEffect
    {
        private readonly Vector3[] corners = new Vector3[4];
        private const float SlideSeconds = 3f;
        private readonly List<Object> timedAssets = new List<Object>(2);
        private Rect lastBounds;
        private RectTransform caption;
        private Image inset;
        private Image panel;
        private TrackDescriptor track;
        private Sprite[] frames;
        private Sprite photo;
        private int minute;
        private bool thumbnail;
        private float elapsed;

        internal void Bind(TrackDescriptor descriptor, bool isThumbnail, RectTransform footer)
        {
            panel = (Image)graphic;
            caption = footer;
            thumbnail = isThumbnail;
            var path = descriptor.namedPaths[0];
            if (track != descriptor || frames != path.showcaseImages)
            {
                ReleasePhoto();
                track = descriptor;
                frames = path.showcaseImages;
                elapsed = 0;
            }
            if (frames != null && frames.Length > 1 && !inset)
            {
                // Position against the visible frame even when the native image
                // extends far outside its mask (vehicle selection and Grand Prix).
                var child = new GameObject("Circuit outline", typeof(RectTransform), typeof(Image));
                child.layer = gameObject.layer;
                child.transform.SetParent(transform, false);
                inset = child.GetComponent<Image>();
                inset.raycastTarget = false;
                inset.preserveAspect = true;
                inset.rectTransform.anchorMin = inset.rectTransform.anchorMax = panel.rectTransform.pivot;
                inset.rectTransform.pivot = new Vector2(1, 0);
                var edge = child.AddComponent<Outline>();
                edge.effectColor = new Color(.015f, .03f, .085f, .75f);
                edge.effectDistance = new Vector2(1.25f, -1.25f);
            }
            if (inset) inset.sprite = path.minimapImage;
            if (isActiveAndEnabled) Refresh(0);
        }

        protected override void OnEnable()
        {
            base.OnEnable();
            elapsed = 0;
            if (panel && track) Refresh(0);
        }

        private void ReleasePhoto()
        {
            foreach (var asset in timedAssets) if (asset) Destroy(asset);
            timedAssets.Clear();
            photo = null;
        }

        protected override void OnDisable()
        {
            if (inset) inset.enabled = false;
            if (panel && frames != null && frames.Length > 1 &&
                ((photo && panel.overrideSprite == photo) || panel.overrideSprite == frames[1]))
                Show(frames[0]);
            ReleasePhoto();
            base.OnDisable();
        }

        internal void Detach()
        {
            enabled = false;
            if (inset) Destroy(inset.gameObject);
        }

        private void Show(Sprite sprite)
        {
            if (thumbnail) panel.sprite = sprite;
            else panel.overrideSprite = sprite;
        }

        private void LateUpdate() => Refresh(Time.deltaTime);

        private void Refresh(float delta)
        {
            if (!track || !panel || frames == null || frames.Length == 0) return;
            int selected = SelectionShowcase.Minute;
            if (frames.Length > 1 && (!photo || minute != selected))
            {
                ReleasePhoto();
                minute = selected;
                photo = SelectionShowcase.TimedPhoto(track.name, minute, timedAssets) ?? frames[0];
                elapsed = 0;
            }
            // A setup menu can cover the active selector by fading its CanvasGroup
            // without disabling the Image. Reopen on the new lighting choice.
            elapsed = panel.canvas && panel.canvasRenderer.GetInheritedAlpha() <= .001f
                ? 0 : (elapsed + delta) % (2 * SlideSeconds);
            bool scenic = photo && elapsed < SlideSeconds;
            var current = scenic ? photo : frames[frames.Length - 1];
            if (panel.overrideSprite != current) Show(current);
            var bounds = VisibleBounds();
            if (bounds != lastBounds) panel.SetVerticesDirty();
            if (!inset) return;
            float side = Mathf.Min(.30f * bounds.width, .43f * bounds.height);
            inset.enabled = scenic && side > 0 && panel.enabled;
            if (!inset.enabled) return;
            float margin = side / 16f;
            inset.rectTransform.sizeDelta = new Vector2(side, side);
            inset.rectTransform.anchoredPosition = new Vector2(bounds.xMax - margin, bounds.yMin + margin);
        }

        public override void ModifyMesh(VertexHelper vertices)
        {
            if (!IsActive() || vertices.currentVertCount == 0) return;
            lastBounds = VisibleBounds();
            if (lastBounds.width <= 0f || lastBounds.height <= 0f)
            {
                vertices.Clear();
                return;
            }

            // All selection sprites are full rectangles. Crop the photo's UVs to
            // fill the panel. Keep every pixel of the named card inside the mask.
            bool scenic = photo && panel.overrideSprite == photo;
            var bounds = lastBounds;
            if (!scenic)
            {
                float insetSize = Mathf.Min(10f, Mathf.Min(bounds.width, bounds.height) * .04f);
                bounds.min += Vector2.one * insetSize;
                bounds.max -= Vector2.one * insetSize;
            }
            var source = panel.overrideSprite;
            if (!source) return;
            var size = source.rect.size;
            float sx = bounds.width / size.x, sy = bounds.height / size.y;
            var scaled = size * (scenic ? Mathf.Max(sx, sy) : Mathf.Min(sx, sy));
            var drawn = scenic ? bounds.size : scaled;
            var vertex = new UIVertex();
            for (int i = 0; i < vertices.currentVertCount; i++)
            {
                vertices.PopulateUIVertex(ref vertex, i);
                var offset = Vector2.Scale((Vector2)vertex.uv0 - Vector2.one * .5f, drawn);
                var position = bounds.center + offset;
                vertex.position = new Vector3(position.x, position.y, vertex.position.z);
                if (scenic) vertex.uv0 = new Vector2(.5f + offset.x / scaled.x, .5f + offset.y / scaled.y);
                vertices.SetUIVertex(vertex, i);
            }
        }

        private Rect VisibleBounds()
        {
            var image = (Image)graphic;
            var rect = image.rectTransform;
            var visible = image.GetPixelAdjustedRect();
            var canvas = image.canvas;
            if (canvas == null || canvas.renderMode == RenderMode.WorldSpace) return visible;

            var root = canvas.rootCanvas;
            var camera = root.renderMode == RenderMode.ScreenSpaceOverlay ? null : root.worldCamera;
            var viewport = Intersect(root.pixelRect, Screen.safeArea);
            if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(rect, viewport.min, camera, out var bottomLeft)
                || !RectTransformUtility.ScreenPointToLocalPointInRectangle(rect, viewport.max, camera, out var topRight))
                return visible;
            visible = Intersect(visible, Rect.MinMaxRect(bottomLeft.x, bottomLeft.y, topRight.x, topRight.y));

            for (var parent = rect.parent; parent != null; parent = parent.parent)
            {
                var mask = parent.GetComponent<Mask>();
                var rectMask = parent.GetComponent<RectMask2D>();
                bool stencil = mask != null && mask.isActiveAndEnabled && mask.graphic != null && mask.graphic.isActiveAndEnabled;
                bool rectangular = rectMask != null && rectMask.isActiveAndEnabled;
                if (!stencil && !rectangular) continue;

                var maskRect = (RectTransform)parent;
                maskRect.GetWorldCorners(corners);
                var min = rect.InverseTransformPoint(corners[0]);
                var max = rect.InverseTransformPoint(corners[2]);
                if (rectangular)
                {
                    var padding = rectMask.padding;
                    var padded = maskRect.rect;
                    min = rect.InverseTransformPoint(maskRect.TransformPoint(padded.xMin + padding.x, padded.yMin + padding.y, 0));
                    max = rect.InverseTransformPoint(maskRect.TransformPoint(padded.xMax - padding.z, padded.yMax - padding.w, 0));
                }
                visible = Intersect(visible, Rect.MinMaxRect(min.x, min.y, max.x, max.y));
            }

            if (caption && caption.gameObject.activeInHierarchy)
            {
                caption.GetWorldCorners(corners);
                var bottom = rect.InverseTransformPoint(corners[0]);
                var top = rect.InverseTransformPoint(corners[2]);
                if (bottom.y <= visible.yMin && top.y > visible.yMin && top.y < visible.yMax)
                    visible.yMin = top.y;
            }
            return visible;
        }

        private static Rect Intersect(Rect a, Rect b)
        {
            float left = Mathf.Max(a.xMin, b.xMin);
            float bottom = Mathf.Max(a.yMin, b.yMin);
            return Rect.MinMaxRect(left, bottom, Mathf.Max(left, Mathf.Min(a.xMax, b.xMax)),
                Mathf.Max(bottom, Mathf.Min(a.yMax, b.yMax)));
        }
    }
}
