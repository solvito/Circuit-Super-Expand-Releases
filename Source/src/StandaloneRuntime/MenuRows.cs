using FireUI;
using UnityEngine;
using UnityEngine.UI;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal sealed class MenuChoiceVisibility : MonoBehaviour
    {
        private CanvasGroup root, normal, selected, normalValue, selectedValue;
        private FireUIChooser chooser;

        private void CacheGroups()
        {
            chooser = GetComponent<FireUIChooser>();
            root = GetComponent<CanvasGroup>();
            normal = transform.Find("Available-NotSelected")?.GetComponent<CanvasGroup>();
            selected = transform.Find("Available-Selected")?.GetComponent<CanvasGroup>();
            normalValue = normal ? normal.transform.Find("OptionLabel")?.GetComponent<CanvasGroup>() : null;
            selectedValue = selected ? selected.transform.Find("OptionLabel")?.GetComponent<CanvasGroup>() : null;
        }

        private void OnEnable() => RefreshVisibility();
        private void LateUpdate() => RefreshVisibility();

        internal void RefreshVisibility()
        {
            if (!chooser) CacheGroups();
            if (!chooser || !chooser.IsAvailable) return;
            // A cloned chooser can inherit a partially faded root or value even
            // when its normal state is fully opaque. Leave page fades alone.
            Show(root);
            bool focused = chooser.IsSelected;
            var state = focused ? selected : normal;
            if (!state) return;
            var other = focused ? normal : selected;
            if (other && other.gameObject.activeSelf) other.gameObject.SetActive(false);
            if (!state.gameObject.activeSelf) state.gameObject.SetActive(true);
            Show(state);
            Show(focused ? selectedValue : normalValue);
        }

        private static void Show(CanvasGroup group)
        {
            if (group && group.alpha != 1f) group.alpha = 1f;
        }
    }

    // Keep the native selector and its direct children intact. The selector
    // remains responsible for focus, including keyboard, pad and wheel input.
    internal sealed class MenuRows : MonoBehaviour
    {
        private RectTransform list, page, canvas;
        private FireUISelector selector;
        private VerticalLayoutGroup layout;
        private RectMask2D clip;
        private int originalTop, originalBottom, overflow, offset;
        private readonly Vector3[] corners = new Vector3[4];

        internal static void RestoreStates(Transform row)
        {
            if (!row.GetComponent<MenuChoiceVisibility>()) row.gameObject.AddComponent<MenuChoiceVisibility>();
        }

        internal static void Attach(Transform parent, RectTransform page = null)
        {
            if (!(parent is RectTransform rect) || parent.GetComponent<MenuRows>()) return;
            var selector = parent.GetComponent<FireUISelector>();
            var layout = parent.GetComponent<VerticalLayoutGroup>();
            if (!selector || !layout || parent.GetComponentInParent<ScrollRect>()) return;
            var view = parent.gameObject.AddComponent<MenuRows>();
            view.list = rect;
            view.page = page;
            view.selector = selector;
            view.layout = layout;
            view.originalTop = layout.padding.top;
            view.originalBottom = layout.padding.bottom;
            // Keep the full Free Play list on a standard canvas by tightening
            // only row padding. Leave text, separator heights and icons intact.
            if (page)
                foreach (Transform child in parent)
                {
                    var item = child.GetComponent<LayoutElement>();
                    if (!item || item.minHeight <= 34 || (!child.GetComponent<FireUIChooser>() && !child.GetComponent<FireUIButton>())) continue;
                    item.minHeight = 34;
                    if (item.preferredHeight > 34) item.preferredHeight = 34;
                }
        }

        private void LateUpdate() => Refresh();

        internal void Refresh()
        {
            if (!layout || !layout.isActiveAndEnabled || !selector) return;
            if (!canvas)
            {
                var owner = GetComponentInParent<Canvas>();
                if (!owner) return;
                canvas = (RectTransform)owner.rootCanvas.transform;
            }
            var area = canvas.rect;
            if (area.height <= 0 || list.rect.height <= 0 || list.lossyScale.y <= .001f) return;
            // Leave room for the player strip, help text and fixed input legend.
            float top = area.yMax - 16;
            float bottom = area.yMin + 164;
            Fit(top, bottom);
        }

        internal void Fit(float top, float bottom)
        {
            if (page)
            {
                // Free Play grows around its centre as rows are inserted.
                // Align the whole panel once, including its heading and dividers.
                float y = canvas.InverseTransformPoint(page.TransformPoint(page.rect.center)).y;
                float shift = (top + bottom) * .5f - y;
                if (Mathf.Abs(shift) > .1f)
                    page.anchoredPosition += Vector2.up * (shift * canvas.lossyScale.y / page.parent.lossyScale.y);
            }
            float scale = canvas.lossyScale.y / list.lossyScale.y;
            float height = (top - bottom) * scale;
            if (page)
                height -= page.rect.height * page.lossyScale.y / list.lossyScale.y - list.rect.height;
            else
            {
                list.GetWorldCorners(corners);
                height = Mathf.Min(height, (canvas.InverseTransformPoint(corners[1]).y - bottom) * scale);
            }
            if (height < 80) return;
            int excess = Mathf.Max(0, Mathf.CeilToInt(layout.preferredHeight + overflow - height - .01f));
            int next = Mathf.Clamp(offset, 0, excess);
            if (excess > 0 && selector.SelectedElement is Component focus &&
                focus.transform is RectTransform row && row.parent == list)
            {
                row.GetWorldCorners(corners);
                float first = list.rect.yMax - list.InverseTransformPoint(corners[1]).y + offset;
                float last = list.rect.yMax - list.InverseTransformPoint(corners[0]).y + offset;
                // Include a little of the adjacent row as a cue to keep moving.
                next = Mathf.Clamp(next, Mathf.CeilToInt(last + 8 - height), Mathf.FloorToInt(first - 8));
                next = Mathf.Clamp(next, 0, excess);
            }
            if (overflow == excess && next == offset) return;
            overflow = excess;
            offset = next;
            // Negative padding moves the rows inside the native layout while
            // keeping the visible height and the selector's hit area constant.
            layout.padding.top = originalTop - offset;
            layout.padding.bottom = originalBottom - (overflow - offset);
            if (overflow > 0 && !clip) clip = list.gameObject.AddComponent<RectMask2D>();
            if (clip) clip.enabled = overflow > 0;
            LayoutRebuilder.ForceRebuildLayoutImmediate(page ? page : list);
        }
    }
}
