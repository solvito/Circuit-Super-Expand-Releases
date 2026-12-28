using System.Collections.Generic;
using CircuitSuperstars;
using FireUI;
using FireUI.Localization;
using Rewired;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace CircuitSuperExpand.StandaloneRuntime
{
    // These shortcuts are read directly, so FireUI cannot find them by action name.
    internal static class PauseDrivingBindings
    {
        private const string CameraCaption = "Change View Camera (tap)";

        internal static void Attach(GameObject pause)
        {
            var panel = pause.transform.Find("PausePanelRoot/ControlsPanel");
            if (!panel || panel.Find(CameraCaption)) return;
            var template = panel.Find("Toggle Player Names");
            var source = template?.GetComponentInChildren<FireUIInputIcon>(true);
            var label = template?.Find("Text")?.GetComponent<TMP_Text>();
            if (!source || !source.textDisplay || !label) return;

            // Preserve the gap below Resume/Restart/Settings/Quit. The stock
            // content fitter would otherwise grow upwards into the menu.
            var rect = (RectTransform)panel;
            rect.anchoredPosition += Vector2.up * (rect.rect.height * (1 - rect.pivot.y));
            rect.pivot = new Vector2(rect.pivot.x, 1);

            var camera = Row(panel, label, CameraCaption, out var cameraText);
            var pad = Keycap(source, camera);
            var key = Keycap(source, camera);
            var strategy = Row(panel, label, "Pit strategy", out var strategyText);
            var strategyKey = Keycap(source, strategy);
            strategy.gameObject.SetActive(StandalonePlugin.EnhancedPits);
            var recovery = panel.Find("Respawn");
            bool added = !recovery;
            if (added) recovery = Row(panel, label, "Respawn");
            var recoverKey = Keycap(source, recovery);
            recoverKey.SetText("Hold View / Back");
            recovery.gameObject.SetActive(true);
            camera.gameObject.SetActive(true);
            // Show the same racing layout on controller and keyboard pause.
            var lamps = Row(panel, label, "Headlights On/Off", out var lampsText);
            lamps.name = "Toggle Headlights";
            Keycap(source, lamps).SetText("B / Y flash");
            var lampKey = Keycap(source, lamps);
            var horn = Row(panel, label, "Horn", out var hornText);
            Keycap(source, horn).SetText("A / X tap");
            var hornKey = Keycap(source, horn);
            lamps.gameObject.AddComponent<AccessoryKeys>().Bind(new[] { key, lampKey, hornKey, strategyKey },
                new[] { cameraText, lampsText, hornText, strategyText });
            lamps.gameObject.SetActive(true);
            horn.gameObject.SetActive(true);
            var precision = Row(panel, label, "Precision Steering");
            Keycap(source, precision).SetText("Shift");
            var steer = panel.Find("Steer")?.GetComponentInChildren<FireUIInputIcon>(true);
            var left = steer ? Keycap(source, steer.instantiationParent) : null;
            var right = steer ? Keycap(source, steer.instantiationParent) : null;
            if (left) { left.SetText("A"); left.gameObject.SetActive(false); }
            if (right) { right.SetText("D"); right.gameObject.SetActive(false); }

            // The native icon refreshes on pause, re-entry from Settings and
            // device changes. No polling or extra work on driving frames.
            source.OnIconUpdated += _ =>
            {
                var player = source.RewiredPlayerOverride ?? ReInput.players.GetPlayer("Player 1");
                if (player == null) return;
                var controls = player.controllers;
                string button = null;
                foreach (var joystick in controls.Joysticks)
                {
                    var binding = DrivingCameraFeature.CameraButton(joystick);
                    if (binding == null) continue;
                    button = binding.source?.target?.descriptiveName;
                    if (string.IsNullOrWhiteSpace(button) || button == "Back" || button == "Back Button" || button.Length > 12)
                        button = "View / Back";
                    break;
                }
                if (button != null) pad.SetText(button);
                pad.gameObject.SetActive(button != null);
                recoverKey.gameObject.SetActive(button != null);
                if (added) recovery.gameObject.SetActive(button != null);

                bool keyboard = controls.hasKeyboard && controls.joystickCount == 0 &&
                    SteeringFeature.Settings?.Progressive == true;
                bool a = false, d = false;
                if (keyboard && player == ControllerAssignments.RewiredPlayers[0])
                {
                    var maps = new List<ActionElementMap>();
                    controls.maps.GetElementMapsWithAction(ControllerType.Keyboard, "Steer", true, maps);
                    foreach (var map in maps)
                    {
                        if (!map.enabled || map.hasModifiers) continue;
                        if (map.keyCode == KeyCode.LeftArrow && map.axisContribution == Pole.Negative)
                            a |= SteeringFeature.FreeKey(map.controllerMap, KeyCode.A);
                        if (map.keyCode == KeyCode.RightArrow && map.axisContribution == Pole.Positive)
                            d |= SteeringFeature.FreeKey(map.controllerMap, KeyCode.D);
                    }
                }
                if (left) left.gameObject.SetActive(a);
                if (right) right.gameObject.SetActive(d);
                precision.gameObject.SetActive(keyboard);
                LayoutRebuilder.MarkLayoutForRebuild(rect);
            };
        }

        internal static void AddRecoveryHint(FireUIInputIcon source)
        {
            if (!source || !source.textDisplay || !source.instantiationParent ||
                source.instantiationParent.Find("View hold")) return;
            var hint = Keycap(source, source.instantiationParent);
            hint.name = "View hold";
            hint.SetText("View / Back");
            void Refresh(int count)
            {
                var player = source.RewiredPlayerOverride ?? ReInput.players.GetPlayer("Player 1");
                bool visible = false;
                if (player != null)
                    foreach (var joystick in player.controllers.Joysticks)
                        visible |= DrivingCameraFeature.CameraButton(joystick) != null;
                hint.gameObject.SetActive(visible);
            }
            source.OnIconUpdated += Refresh;
            Refresh(0);
        }

        private static Transform Row(Transform panel, TMP_Text template, string caption)
            => Row(panel, template, caption, out _);

        private static Transform Row(Transform panel, TMP_Text template, string caption, out TMP_Text label)
        {
            var row = new GameObject(caption, typeof(RectTransform), typeof(HorizontalLayoutGroup));
            row.transform.SetParent(panel, false);
            var layout = row.GetComponent<HorizontalLayoutGroup>();
            layout.spacing = 10;
            layout.childAlignment = TextAnchor.MiddleLeft;
            layout.childForceExpandWidth = layout.childForceExpandHeight = false;
            layout.childControlWidth = layout.childControlHeight = true;
            label = Object.Instantiate(template, row.transform, false);
            foreach (var loc in label.GetComponents<I2.Loc.Localize>()) loc.enabled = false;
            label.text = caption;
            label.raycastTarget = false;
            row.SetActive(false);
            return row.transform;
        }

        private static TextBinder Keycap(FireUIInputIcon source, Transform parent)
        {
            var cap = Object.Instantiate(source.textDisplay, parent, false);
            cap.transform.SetSiblingIndex(Mathf.Max(0, parent.childCount - 2));
            cap.gameObject.SetActive(true);
            return cap;
        }
    }
}
