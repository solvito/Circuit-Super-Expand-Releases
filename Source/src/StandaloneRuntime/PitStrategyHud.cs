using System.Collections.Generic;
using CircuitSuperstars;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.UI.ProceduralImage;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal sealed partial class PitStrategyHud : MonoBehaviour
    {
        private static readonly Dictionary<RacingTeamID, PitStrategyHud> ByDriver =
            new Dictionary<RacingTeamID, PitStrategyHud>();
        private HUDModel model;
        private RectTransform card, viewport;
        private TextMeshProUGUI label;
        private bool inLane;
        private bool leftHeld;
        private float nextDraw;
        private const string Gold = "<color=#FFD16A>";
        private const string Green = "<color=#88ECC1>";
        private const string Dim = "<color=#BBCCDD>";
        private const string End = "</color>";

        internal static void Attach(HUDDisplayConnector hud, HUDModel model, RectTransform viewport)
        {
            if (!hud || !hud.gaugesContainer || !hud.currentLapTimerDisplay) return;
            var gauges = hud.gaugesContainer;
            var view = gauges.GetComponent<PitStrategyHud>() ?? gauges.AddComponent<PitStrategyHud>();
            if (view.model != null) view.Unregister();
            view.model = model;
            view.viewport = viewport;
            ByDriver[model.RacingTeamId] = view;
            if (view.card) return;
            var root = new GameObject("Next pit stop", typeof(RectTransform), typeof(LayoutElement));
            root.layer = gauges.layer;
            root.SetActive(false);
            root.GetComponent<LayoutElement>().ignoreLayout = true;
            view.card = (RectTransform)root.transform;
            view.card.SetParent(gauges.transform, false);
            view.card.anchorMin = view.card.anchorMax = Vector2.up;
            view.card.pivot = Vector2.zero;
            view.card.anchoredPosition = Vector2.up * 8;
            var plate = root.AddComponent<ProceduralImage>();
            root.AddComponent<UniformModifier>().Radius = 6f;
            plate.raycastTarget = false;
            plate.color = new Color(.035f, .055f, .09f, .91f);
            var text = new GameObject("Strategy", typeof(RectTransform));
            text.layer = root.layer;
            text.transform.SetParent(view.card, false);
            var t = view.label = text.AddComponent<TextMeshProUGUI>();
            var native = hud.currentLapTimerDisplay.textDisplay;
            t.font = native.font;
            t.fontSharedMaterial = native.fontSharedMaterial;
            t.fontSize = 18;
            t.enableAutoSizing = true;
            t.fontSizeMin = 13;
            t.fontSizeMax = 18;
            t.richText = true;
            t.enableWordWrapping = false;
            t.alignment = TextAlignmentOptions.MidlineLeft;
            t.raycastTarget = false;
            t.rectTransform.anchorMin = Vector2.zero;
            t.rectTransform.anchorMax = Vector2.one;
            t.rectTransform.offsetMin = new Vector2(12, 3);
            t.rectTransform.offsetMax = new Vector2(-12, -3);
        }

        private void OnDisable()
        {
            if (card) card.gameObject.SetActive(false);
        }

        private void OnDestroy()
        {
            Unregister();
            if (card && card.parent != transform) Destroy(card.gameObject);
        }

        private void PositionCard(bool lane)
        {
            // The native HUD root represents this driver's portion of the screen.
            // Keep the large panel independent of the bottom gauge layout.
            var parent = lane && viewport ? viewport : transform;
            if (inLane == lane && card.parent == parent) return;
            inLane = lane;
            card.SetParent(parent, false);
            card.anchorMin = card.anchorMax = lane && viewport ? new Vector2(.5f, .8f) : Vector2.up;
            card.pivot = lane && viewport ? new Vector2(.5f, .5f) : Vector2.zero;
            card.anchoredPosition = lane && viewport ? Vector2.zero : Vector2.up * 8;
            label.fontSizeMin = lane ? 16 : 13;
            label.fontSizeMax = lane ? 23 : 18;
            nextDraw = 0;
        }

        private void SizeCard(float height)
        {
            card.sizeDelta = inLane ? new Vector2(390, height * 1.3f) : new Vector2(294, height);
            // Preserve clearance from the top of short split-screen viewports.
            float scale = inLane && viewport && viewport.rect.height > 0 ?
                Mathf.Min(1, Mathf.Min(viewport.rect.height / 480f, viewport.rect.width / 410f)) : 1;
            card.localScale = Vector3.one * scale;
        }

        private void Unregister()
        {
            if (model != null && ByDriver.TryGetValue(model.RacingTeamId, out var view) && view == this)
                ByDriver.Remove(model.RacingTeamId);
        }

        internal static void InputFor(RacingTeamID id, bool left)
        {
            if (ByDriver.TryGetValue(id, out var view) && view && view.isActiveAndEnabled)
                view.Navigate(left);
        }

        private bool Car(out AutomobilePipeline car)
        {
            car = null;
            var pits = PitManager.Instance;
            return model != null && !model.IsFinished.Value && pits &&
                pits.PitCrewsByRacingTeamID.TryGetValue(model.RacingTeamId, out var crew) && crew &&
                RacingTeamIDComponent.AutomobileRegistry.TryGetValue(model.RacingTeamId, out car) && car && car.condition;
        }

        private void Navigate(bool left)
        {
            if (leftHeld == left) return;
            leftHeld = left;
            if (!left || !Car(out var car)) return;
            var rules = GameStateManager.Instance.ActiveRaceConfiguration.Value.wearCoefficients;
            if (rules.tireWear <= 0 || rules.fuelUse <= 0) return;
            var stop = PitService.For(car);
            var plan = PitPlan.Player(!stop.Request.FuelFirst);
            if (stop.TryEdit(plan))
            {
                nextDraw = 0;
                StandalonePlugin.SendPitSelection(car, plan);
            }
        }

        private void LateUpdate()
        {
            if (!card) return;
            if (!StandalonePlugin.EnhancedPits || HideHUDWhenEnabled.ShouldHideHud || !Car(out var car))
            {
                if (card.gameObject.activeSelf) card.gameObject.SetActive(false);
                return;
            }
            PositionCard(PitManager.Instance.IsRacerInPitLane(model.RacingTeamId));
            if (Time.unscaledTime < nextDraw && card.gameObject.activeSelf) return;
            nextDraw = Time.unscaledTime + .12f;
            var stop = PitService.For(car);
            var rules = GameStateManager.Instance.ActiveRaceConfiguration.Value.wearCoefficients;
            Draw(stop, car.condition, rules, rules.fuelUse > 0 ? stop.PlayerRange(car, inLane) : default);
        }

        private void Draw(PitService stop, AutomobileCondition c, AutomobileWearCoefficients rules, PitForecast forecast)
        {
            bool tyres = rules.tireWear > 0, fuel = rules.fuelUse > 0;
            string value;
            float height = 34;
            if (!stop.Locked)
            {
                if (tyres && fuel)
                {
                    value = Gold + "‹  " + (stop.Request.FuelFirst ? "FUEL FIRST" : "TYRES FIRST") + End;
                }
                else value = Gold + (tyres ? "REPAIR > TYRES" : fuel ? "REPAIR > FUEL" : "REPAIR") + End;
            }
            else if (stop.Stage == PitStage.Ready) value = Green + "READY   •   GO" + End;
            else if (stop.Stage == PitStage.Fuel)
                value = Gold + "TANK   " + Mathf.RoundToInt(c.Fuel * 100) + "%" + End;
            else
            {
                string stage = stop.Stage == PitStage.Repair ? "REPAIR   " + c.BodyHealth.ToString("P0") :
                    stop.Stage == PitStage.Tyres ? "CHANGING TYRES" : "LEAVING THE PITS";
                value = Gold + stage + End;
            }
            if (fuel)
            {
                if (stop.Stage != PitStage.Fuel)
                    value += "\nTANK   " + Mathf.RoundToInt(c.Fuel * 100) + "%";
                value += "\n" + Dim + forecast.Range(c.Fuel) + End;
                height = stop.Stage == PitStage.Fuel ? 56 : 80;
            }
            SizeCard(height);
            if (label.text != value) label.text = value;
            if (!card.gameObject.activeSelf) card.gameObject.SetActive(true);
        }
    }
}
