using System;
using CircuitSuperstars;
using TMPro;
using UnityEngine;
using UnityEngine.UI.ProceduralImage;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal sealed class PitLaneTimerHud : MonoBehaviour
    {
        private readonly PitLaneTiming timing = new PitLaneTiming();
        private Rigidbody car;
        private HUDModel model;
        private PitManager pitManager;
        private TextMeshProUGUI label;
        private ProceduralImage plate;
        private PitLaneTimerState displayedState;
        private int displayedCentiseconds = -1;

        internal static void Attach(HUDDisplayConnector hud, HUDModel model, Rigidbody car)
        {
            var panel = RaceHudRow.Create(hud, "Pit Lane Timer", "Pit lane time in seconds", 250f, 1,
                out var label, out var plate);
            if (panel == null) return;
            label.enabled = plate.enabled = false;

            var timer = panel.AddComponent<PitLaneTimerHud>();
            timer.car = car;
            timer.model = model;
            timer.label = label;
            timer.plate = plate;
            panel.SetActive(true);
        }

        private void LateUpdate()
        {
            var state = GameStateManager.Instance;
            var pits = PitManager.Instance;
            if (car == null || model.IsFinished.Value || state == null || state.IsTransitioning
                || state.GameState != GameState.Racing || pits == null)
            {
                timing.Reset();
                pitManager = null;
            }
            else
            {
                if (pits != pitManager) timing.Reset();
                pitManager = pits;
                // The native lane counter includes service and is replicated to Online clients.
                // Scaled game time keeps the clock frozen through a local pause.
                timing.Observe(Time.timeAsDouble, pits.IsRacerInPitLane(model.RacingTeamId));
            }

            bool visible = timing.State != PitLaneTimerState.Hidden && !HideHUDWhenEnabled.ShouldHideHud;
            if (label.enabled != visible) label.enabled = plate.enabled = visible;
            if (!visible) return;

            int centiseconds = (int)Math.Round(timing.ElapsedSeconds * 100);
            if (displayedState == timing.State && displayedCentiseconds == centiseconds) return;
            displayedState = timing.State;
            displayedCentiseconds = centiseconds;
            string format = timing.State == PitLaneTimerState.Running
                ? "<color=#FFD16A>PIT LANE</color>  {0:0}.{1:00} s"
                : "<color=#87E4A7>PIT TOTAL</color>  {0:0}.{1:00} s";
            label.SetText(format, centiseconds / 100, centiseconds % 100);
        }
    }
}
