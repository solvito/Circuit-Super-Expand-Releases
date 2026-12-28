using CircuitSuperstars;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal static class PitStandingsBadge
    {
        internal static void Attach(HUDDisplayConnector hud)
        {
            if (hud == null) return;
            ReplaceIcon(hud.leaderStandingsEntry);
            ReplaceIcon(hud.coreStandingsEntry0);
            ReplaceIcon(hud.coreStandingsEntry1);
            ReplaceIcon(hud.coreStandingsEntry2);
            if (hud.fullStandingsEntries == null) return;
            foreach (var entry in hud.fullStandingsEntries)
                ReplaceIcon(entry);
        }

        internal static void ReplaceIcon(HUDStandingEntry entry)
        {
            if (entry == null || entry.pitIcon == null || entry.nameUpdatableText == null) return;
            var panel = entry.pitIcon;
            if (panel.transform.Find("Pitting indicator")) return;
            var background = panel.GetComponent<Image>();
            var name = entry.nameUpdatableText.textDisplay;
            if (background == null || name == null) return;

            // The native panel already tracks the row's racer, including changes in race order.
            background.sprite = null;
            background.color = new Color32(255, 209, 106, 255);
            background.raycastTarget = false;

            var child = new GameObject("Pitting indicator", typeof(RectTransform));
            child.layer = panel.gameObject.layer;
            var rect = (RectTransform)child.transform;
            rect.SetParent(panel.transform, false);
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = rect.offsetMax = Vector2.zero;

            var text = child.AddComponent<TextMeshProUGUI>();
            text.font = name.font;
            text.fontSharedMaterial = name.fontSharedMaterial;
            text.fontStyle = FontStyles.Bold;
            text.fontSize = 19f;
            text.color = Color.black;
            text.alignment = TextAlignmentOptions.Center;
            text.raycastTarget = false;
            text.text = "P";
        }

        [HarmonyPatch(typeof(HUDStandingEntry), nameof(HUDStandingEntry.UsingPitlane), MethodType.Setter)]
        internal static class FinishPriorityPatch
        {
            private static void Prefix(HUDStandingEntry __instance, ref bool value)
            {
                // Pit and finish use the same slot. Keep the finish flag visible when a racer finishes via the pits.
                if (__instance.FinishedRace) value = false;
            }
        }
    }
}
