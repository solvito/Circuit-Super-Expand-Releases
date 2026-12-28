using CircuitSuperstars;
using HarmonyLib;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    [HarmonyPatch(typeof(RaceLeaderboard), nameof(RaceLeaderboard.OpenLeaderboard))]
    internal static class NativeResultsTableLayout
    {
        private static void Prefix(RaceLeaderboard __instance) => ResultsTableFit.Attach(__instance);
    }

    internal sealed class ResultsTableFit : MonoBehaviour
    {
        private RectTransform frame, table;
        private TUIBase animationBase;

        internal static void Attach(RaceLeaderboard board)
        {
            var table = (RectTransform)board.leaderboardRoot.transform;
            if (table.parent.GetComponent<ResultsTableFit>()) return;

            // The native reveal and points animations own the table transform.
            // Fit its parent so those animations keep their authored position and scale.
            var frame = (RectTransform)new GameObject("Results table fit", typeof(RectTransform)).transform;
            frame.gameObject.layer = table.gameObject.layer;
            frame.SetParent(table.parent, false);
            frame.SetSiblingIndex(table.GetSiblingIndex());
            frame.anchorMin = Vector2.zero;
            frame.anchorMax = Vector2.one;
            frame.offsetMin = frame.offsetMax = Vector2.zero;
            table.SetParent(frame, false);
            frame.gameObject.AddComponent<ResultsTableFit>();
        }

        private void OnEnable()
        {
            frame = (RectTransform)transform;
            var panel = GetComponentInChildren<TUIPanel>(true);
            table = (RectTransform)panel.transform;
            animationBase = panel.tb;
            Canvas.willRenderCanvases += Fit;
        }

        private void OnDisable() => Canvas.willRenderCanvases -= Fit;

        private void Fit()
        {
            if (!table.gameObject.activeInHierarchy || !animationBase.IsInitialized) return;
            Vector2 size = Vector2.Scale(table.rect.size, animationBase.DefaultScale);
            Vector2 available = frame.rect.size * .96f; // Two percent clearance on each edge.
            if (size.x <= 0 || size.y <= 0 || available.x <= 0 || available.y <= 0) return;
            float scale = Mathf.Min(1f, Mathf.Min(available.x / size.x, available.y / size.y));
            // Keep the native offset wherever it fits. Use resting geometry even during a fade.
            Vector2 center = (Vector2)(table.localPosition - table.anchoredPosition3D + animationBase.DefaultAnchoredPos3d)
                + Vector2.Scale(table.rect.center, animationBase.DefaultScale);
            center *= scale;
            Vector2 travel = Vector2.Max(Vector2.zero, (available - size * scale) * .5f);
            Vector2 offset = new Vector2(Mathf.Clamp(center.x, -travel.x, travel.x),
                Mathf.Clamp(center.y, -travel.y, travel.y)) - center;
            var fitted = new Vector3(scale, scale, 1f);
            if (frame.localScale != fitted) frame.localScale = fitted;
            if (frame.anchoredPosition != offset) frame.anchoredPosition = offset;
        }
    }
}
