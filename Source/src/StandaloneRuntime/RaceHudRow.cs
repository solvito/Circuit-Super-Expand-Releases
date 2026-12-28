using CircuitSuperstars;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.UI.ProceduralImage;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal static class RaceHudRow
    {
        [HarmonyPatch(typeof(ViewportManager), nameof(ViewportManager.TryEnableViewport))]
        internal static class ViewportPatch
        {
            private static void Postfix(ViewportManager __instance, bool __result, RacingTeamID racingTeamID,
                Rigidbody targetRigidbody)
            {
                if (!__result || targetRigidbody == null
                    || !__instance.TryFindViewport(racingTeamID, out var viewport)
                    || viewport.localPlayerState == null || viewport.hudRoot == null || viewport.hudModel == null)
                    return;

                var hud = viewport.hudRoot.hudDisplayConnector;
                UltrawideRaceHud.Attach(viewport.hudRoot, __instance);
                RaceSpeedHud.Attach(hud, viewport.hudModel, targetRigidbody);
                PitLaneTimerHud.Attach(hud, viewport.hudModel, targetRigidbody);
                PitStrategyHud.Attach(hud, viewport.hudModel, viewport.hudRoot.rootRectTransform);
                if (hud) PauseDrivingBindings.AddRecoveryHint(hud.respawnPromptInputIcon);
                PitStandingsBadge.Attach(hud);
            }
        }

        internal static GameObject Create(HUDDisplayConnector hud, string panelName, string labelName,
            float width, int rowIndex, out TextMeshProUGUI label, out ProceduralImage plate)
        {
            label = null;
            plate = null;
            if (hud == null || hud.currentLapTimerDisplay == null) return null;
            var timer = hud.currentLapTimerDisplay.textDisplay;
            if (timer == null || !(timer.transform.parent is RectTransform timerRow)) return null;
            var nativePlate = timerRow.GetComponent<ProceduralImage>();
            var nativeCorners = timerRow.GetComponent<UniformModifier>();
            var canvas = timer.GetComponentInParent<Canvas>();
            if (nativePlate == null || nativeCorners == null || canvas == null) return null;

            var panel = new GameObject(panelName, typeof(RectTransform));
            panel.SetActive(false);
            panel.layer = timerRow.gameObject.layer;
            var rect = (RectTransform)panel.transform;
            rect.SetParent(canvas.transform, false);
            rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0.5f, 0f);
            // Leave room for the Online reservation notice at the bottom of the canvas.
            float rowHeight = timerRow.rect.height;
            rect.anchoredPosition = new Vector2(0f, 94f + rowIndex * (rowHeight + 6f));
            rect.sizeDelta = new Vector2(width, rowHeight);

            plate = panel.AddComponent<ProceduralImage>();
            var corners = panel.AddComponent<UniformModifier>();
            plate.color = nativePlate.color;
            plate.raycastTarget = false;
            corners.Radius = nativeCorners.Radius;

            var text = new GameObject(labelName, typeof(RectTransform));
            text.layer = timer.gameObject.layer;
            var textRect = (RectTransform)text.transform;
            textRect.SetParent(rect, false);
            textRect.anchorMin = Vector2.zero;
            textRect.anchorMax = Vector2.one;
            textRect.offsetMin = textRect.offsetMax = Vector2.zero;

            label = text.AddComponent<TextMeshProUGUI>();
            label.font = timer.font;
            label.fontSharedMaterial = timer.fontSharedMaterial;
            label.fontStyle = timer.fontStyle;
            label.fontSize = timer.fontSize;
            label.characterSpacing = timer.characterSpacing;
            label.color = timer.color;
            label.alignment = TextAlignmentOptions.Center;
            label.raycastTarget = false;
            return panel;
        }
    }
}
