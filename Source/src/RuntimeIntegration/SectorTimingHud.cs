using CircuitSuperstars;
using HarmonyLib;
using TMPro;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    internal sealed partial class SectorTimingHud : MonoBehaviour
    {
        private CircuitSectorTiming timing;
        private HUDModel model;
        private HUDDisplayConnector hud;
        private CanvasGroup visibility;
        private readonly TextMeshProUGUI[] labels = new TextMeshProUGUI[7];
        private readonly Vector3[] corners = new Vector3[4];
        private RectTransform table, viewport;
        private float tableWidth, tableHeight;
        private float nextRefresh;
        private readonly double[] displayedTimes = { -2, -2, -2, -2, -2, -2, -2 };

        [HarmonyPatch(typeof(ViewportManager), nameof(ViewportManager.TryEnableViewport))]
        internal static class ViewportPatch
        {
            private static void Postfix(ViewportManager __instance, bool __result, RacingTeamID racingTeamID, Rigidbody targetRigidbody)
            {
                if (!__result || !__instance.TryFindViewport(racingTeamID, out var viewport) || viewport.localPlayerState == null
                    || viewport.hudRoot == null || viewport.hudModel == null) return;
                var owner = CircuitSectorTiming.For(targetRigidbody);
                if (owner != null) Attach(owner, viewport.hudRoot, viewport.hudModel);
            }
        }

        private void LateUpdate()
        {
            bool visible = timing != null && model != null && !model.IsFinished.Value && !HideHUDWhenEnabled.ShouldHideHud;
            float alpha = visible ? 1f : 0f;
            if (visibility.alpha != alpha) visibility.alpha = alpha;
            if (!visible || Time.unscaledTime < nextRefresh) return;
            nextRefresh = Time.unscaledTime + .1f;
            FitTable();
            var race = RaceManager.Instance;
            // The HUD model may substitute a saved ghost time in Practice.
            // Read the live field record so SESSION BEST starts fresh each race.
            float best = race?.RacerData?.OverallBestLapTime.Value ?? TimeFormat.InvalidTime;
            double session = best == TimeFormat.InvalidTime || best <= 0 ? -1 : best;
            SetTime(6, session, session > 0, (int)System.Math.Round(session * 1000));
            var comparison = timing.View(model.RacingTeamId);
            var frame = comparison?.Frame;
            if (frame == null) return;
            // Same clock the native HUD uses: local pause and Online clock correction
            // remain native. No network stream is needed for a ticking sector timer.
            double elapsed = race == null ? frame.Elapsed : System.Math.Max(0, race.TimeSinceRaceStart - frame.Start);
            int active = frame.Splits[0] == 0 ? 0 : frame.Splits[1] == 0 ? 1 : 2;
            for (int sector = 0; sector < 3; sector++)
            {
                bool currentComplete = sector < 2 && frame.Splits[sector] > 0;
                bool running = sector == active;
                double seconds = currentComplete ? frame.Splits[sector] - (sector == 0 ? 0 : frame.Splits[sector - 1])
                    : running ? System.Math.Max(0, elapsed - (sector == 0 ? 0 : frame.Splits[sector - 1]))
                    : frame.LastSectors == null ? -1 : frame.LastSectors[sector];
                var highlight = currentComplete && !frame.Invalid ? comparison.CurrentHighlights[sector]
                    : !running && !frame.LastInvalid && frame.LastSectors != null ? comparison.LastHighlights[sector]
                    : SectorTimingHighlight.Neutral;
                int stamp = (currentComplete ? frame.Lap : frame.CompletedLap) * 4 + sector;
                SetTime(sector, seconds, !running && seconds >= 0, stamp);
                SetHighlight(sector, highlight);
            }
            Set(labels[3], frame.LastInvalid ? "INVALID" : "LAST LAP");
            SetTime(3, frame.CompletedLap == 0 ? -1 : frame.LastSeconds, frame.CompletedLap > 0, frame.CompletedLap * 4 + 3);
            SetHighlight(3, comparison.LapHighlight);
            double own = comparison.LatestPersonal?.Seconds ?? -1, rivals = comparison.LatestOthers?.Seconds ?? -1;
            SetTime(4, own, own > 0, (int)System.Math.Round(own * 1000));
            SetTime(5, rivals, rivals > 0, (int)System.Math.Round(rivals * 1000));

        }

    }
}
