using CircuitSuperstars;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal sealed class UltrawideRaceHud : MonoBehaviour
    {
        private RectTransform viewport, info, map;

        internal static void Attach(HUDRoot hud, ViewportManager manager)
        {
            var viewport = hud.rootRectTransform;
            if (viewport == null || hud.GetComponent<UltrawideRaceHud>() != null) return;
            // This native group contains all race readouts. The screen fade and
            // world-projected driver names are its siblings and need the full viewport.
            var info = viewport.Find("Info HUD") as RectTransform;
            if (info == null) return;
            var layout = hud.gameObject.AddComponent<UltrawideRaceHud>();
            layout.viewport = viewport;
            layout.info = info;
            layout.map = manager.minimapRoot;
            layout.LateUpdate();
        }

        private void LateUpdate()
        {
            bool singleView = viewport.anchorMin == Vector2.zero && viewport.anchorMax == Vector2.one;
            int width = Screen.width, height = Screen.height;
            float inset = singleView && height > 0 && width >= 3f * height
                ? (1f - (3440f / 1440f) * height / width) * .5f : 0f;

            var left = new Vector2(inset, 0f);
            var right = new Vector2(1f - inset, 1f);
            if (info.anchorMin != left) info.anchorMin = left;
            if (info.anchorMax != right) info.anchorMax = right;

            // The single-view minimap is a separate bottom-right point anchor.
            // Native layout owns its different anchors and visibility in split screen.
            if (!singleView || map == null) return;
            var mapCorner = new Vector2(right.x, 0f);
            if (map.anchorMin != mapCorner) map.anchorMin = mapCorner;
            if (map.anchorMax != mapCorner) map.anchorMax = mapCorner;
        }
    }
}
