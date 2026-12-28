using CircuitSuperstars;
using TMPro;
using UnityEngine;
using UnityEngine.UI.ProceduralImage;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal sealed class RaceSpeedHud : MonoBehaviour
    {
        private const float KilometresPerHourPerMetrePerSecond = 3.6f;
        private Rigidbody car;
        private HUDModel model;
        private TextMeshProUGUI label;
        private ProceduralImage plate;
        private int displayedSpeed = -1;

        internal static void Attach(HUDDisplayConnector hud, HUDModel model, Rigidbody car)
        {
            var panel = RaceHudRow.Create(hud, "Car Speed", "Speed in km/h", 168f, 0,
                out var label, out var plate);
            if (panel == null) return;
            var speedHud = panel.AddComponent<RaceSpeedHud>();
            speedHud.car = car;
            speedHud.model = model;
            speedHud.label = label;
            speedHud.plate = plate;
            panel.SetActive(true);
        }

        private void LateUpdate()
        {
            bool visible = car != null && !model.IsFinished.Value;
            if (label.enabled != visible)
            {
                label.enabled = visible;
                plate.enabled = visible;
            }
            if (!visible) return;

            int speed = Mathf.RoundToInt(car.velocity.magnitude * KilometresPerHourPerMetrePerSecond);
            if (speed == displayedSpeed) return;
            displayedSpeed = speed;
            label.SetText("{0:0} KM/H", speed);
        }
    }
}
