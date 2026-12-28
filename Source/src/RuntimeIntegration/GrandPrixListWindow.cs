using CircuitSuperstars;
using FireUI;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace CircuitSuperExpand.RuntimeIntegration
{
    public sealed partial class CatalogueExperimentPlugin
    {
        [HarmonyPatch(typeof(GrandPrixRaceScenarioButtonList), "OnPreTransitionIn")]
        private static class GrandPrixList
        {
            private static void Prefix(ref string ___lastLanguage)
            {
                if (instance != null && instance.gpReady) ___lastLanguage = null;
            }

            private static void Postfix(GrandPrixRaceScenarioButtonList __instance)
            {
                var p = instance;
                if (p == null || !p.gpReady || p.gpCups.Count == 0 || p.privateTrackId != null) return;
                var layout = __instance.displayConnectorLayoutGroup as VerticalLayoutGroup;
                var selector = __instance.GetComponent<FireUISelector>();
                if (!layout || !selector) return;
                var window = layout.GetComponent<GrandPrixListWindow>();
                if (!window) window = layout.gameObject.AddComponent<GrandPrixListWindow>();
                window.Bind(layout, selector, p.ClearGrandPrixImages);
            }
        }

        // The stock language-only cache retains the previous cup's locks and save icons.
        [HarmonyPatch(typeof(GrandPrixDifficultyButtonList), "OnPreTransitionIn")]
        private static class GrandPrixDifficulties
        {
            private static void Prefix(ref string ___lastLanguage)
            {
                if (instance != null && instance.gpReady && instance.gpCups.Count != 0) ___lastLanguage = null;
            }
        }
    }

    // The original list sizes itself to its direct children. Keep them all available
    // to FireUI navigation and move padding within the height of the original panel.
    internal sealed class GrandPrixListWindow : MonoBehaviour
    {
        private const int Rows = 17;
        private VerticalLayoutGroup layout;
        private FireUISelector selector;
        private System.Action release;
        private int top, bottom, first, step, extra;

        internal void Bind(VerticalLayoutGroup group, FireUISelector owner, System.Action releaseImages)
        {
            if (!layout)
            {
                layout = group;
                selector = owner;
                top = group.padding.top;
                bottom = group.padding.bottom;
                release = releaseImages;
            }
            extra = Mathf.Max(0, transform.childCount - Rows);
            // Keep keyboard/controller scroll distances equal to actual row spacing.
            if (extra > 0) group.childForceExpandHeight = false;
            var row = (RectTransform)transform.GetChild(0);
            step = Mathf.RoundToInt(row.sizeDelta.y + group.spacing);
            if (!GetComponent<RectMask2D>()) gameObject.AddComponent<RectMask2D>();
            Position(Mathf.Clamp(first, 0, extra));
        }

        private void LateUpdate()
        {
            if (!layout || !selector || !(selector.SelectedElement is Component focus) || !focus) return;
            var row = focus.transform;
            while (row && row.parent != transform) row = row.parent;
            if (!row) return;
            int index = row.GetSiblingIndex();
            // Keep one additional row visible in the direction of travel.
            int next = Mathf.Clamp(Mathf.Clamp(first, index - Rows + 2, index - 1), 0, extra);
            if (next != first) Position(next);
        }

        private void Position(int start)
        {
            first = start;
            layout.padding.top = top - first * step;
            layout.padding.bottom = bottom - (extra - first) * step;
            LayoutRebuilder.ForceRebuildLayoutImmediate((RectTransform)transform);
        }

        private void OnDestroy() => release?.Invoke();
    }
}
