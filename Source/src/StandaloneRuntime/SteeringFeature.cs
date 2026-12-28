using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using CircuitSuperstars;
using FireUI;
using FireUI.Localization;
using HarmonyLib;
using Rewired;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal static class SteeringFeature
    {
        internal const string Category = "Controller / Keyboard Settings";
        private static ConditionalWeakTable<CarSpaceControl, ProgressiveSteering> drivers =
            new ConditionalWeakTable<CarSpaceControl, ProgressiveSteering>();
        private static Action<string> log;
        private static readonly List<ActionElementMap> keyMaps = new List<ActionElementMap>();
        internal static SteeringSettings Settings { get; private set; }

        internal static void Install(Harmony harmony, string directory, Action<string> logger)
        {
            log = logger;
            Settings = new SteeringSettings(directory);
            try { Settings.Load(); }
            catch (Exception error) { log("Could not load steering settings. " + error.Message); }
            harmony.Patch(AccessTools.Method(typeof(SettingsPanel), "BindControllerExtras"),
                postfix: new HarmonyMethod(typeof(SteeringFeature), nameof(Bind)));
            // Only native local car-relative input reaches this method. AI, network
            // overrides and the separate screen-relative scheme keep their own code.
            harmony.Patch(AccessTools.Method(typeof(CarSpaceControl), nameof(CarSpaceControl.CalculateInputs)),
                postfix: new HarmonyMethod(typeof(SteeringFeature), nameof(Apply)));
        }

        private static void Apply(CarSpaceControl __instance, Player rewiredPlayer, ref AutomobileInputs __result)
        {
            if (!Settings.Progressive || rewiredPlayer == null) return;
            if (!Application.isFocused)
            {
                drivers.Remove(__instance);
                __result.steer.AsFloat = 0;
                return;
            }
            float x = rewiredPlayer.GetAxisRaw("Steer");
            var keyboard = rewiredPlayer.controllers.Keyboard;
            int direction = 0;
            bool precision = false;
            if (keyboard != null && rewiredPlayer.controllers.hasKeyboard)
            {
                // Keep the prototype's A/D alternatives only alongside the default
                // arrows. Local seats can share hardware but have different maps.
                bool left = false, right = false;
                keyMaps.Clear();
                rewiredPlayer.controllers.maps.GetElementMapsWithAction(ControllerType.Keyboard, "Steer", true, keyMaps);
                foreach (var map in keyMaps)
                {
                    if (!map.enabled) continue;
                    bool negative = map.axisContribution == Pole.Negative;
                    if (map.hasModifiers)
                    {
                        var sources = rewiredPlayer.GetCurrentInputSources("Steer");
                        bool matched = false;
                        for (int i = 0; i < sources.Count; i++)
                            if (sources[i].actionElementMap == map) { matched = true; break; }
                        if (!matched) continue;
                    }
                    else if (!keyboard.GetKey(map.keyCode))
                    {
                        if (rewiredPlayer != ControllerAssignments.RewiredPlayers[0]
                            || map.keyCode != (negative ? KeyCode.LeftArrow : KeyCode.RightArrow)) continue;
                        var alternate = negative ? KeyCode.A : KeyCode.D;
                        if (!keyboard.GetKey(alternate) || !FreeKey(map.controllerMap, alternate)) continue;
                    }
                    if (negative) left = true; else right = true;
                }
                direction = (right ? 1 : 0) - (left ? 1 : 0);
                if (left && right) x = 0;
                precision = direction != 0 && (keyboard.GetKey(KeyCode.LeftShift) || keyboard.GetKey(KeyCode.RightShift));
            }
            __result.steer.AsFloat = drivers.GetOrCreateValue(__instance)
                .Step(Settings.Response, direction, precision, x, Time.fixedDeltaTime);
        }

        internal static bool FreeKey(ControllerMap map, KeyCode code)
        {
            var bindings = map.AllMaps;
            for (int i = 0; i < bindings.Count; i++)
                if (bindings[i].enabled && bindings[i].keyCode == code) return false;
            return true;
        }

        private static void Choose(bool progressive, KeyboardResponse response)
        {
            if (Settings.Progressive != progressive || Settings.Response != response)
                drivers = new ConditionalWeakTable<CarSpaceControl, ProgressiveSteering>();
            try { Settings.Select(progressive, response); }
            catch (Exception error) { log("Steering changed for this session only. " + error.Message); }
        }

        internal static void Bind(SettingsPanel __instance)
        {
            var template = __instance.player1ScreenSpaceChooser;
            if (template == null || template.transform.parent == null) return;
            var parent = template.transform.parent;
            foreach (var button in __instance.categoryButtons)
            {
                if (button == null || button.objectToPush == null || button.objectToPush.transform != parent) continue;
                foreach (var text in button.GetComponentsInChildren<TMPro.TMP_Text>(true))
                {
                    text.fontSizeMin = 14;
                    text.enableAutoSizing = true;
                    text.enableWordWrapping = false;
                }
                button.labelDisplayBinder.SetText(Category);
            }
            var mode = Row(template, 0, "Steering",
                "Original uses the game's controls. Progressive uses linear stick steering and gradual keyboard turns. Screen Space keeps its own controls.");
            var keys = Row(template, 1, "Keyboard Response",
                "Aggressive turns fastest. Sport is balanced. Smooth gives finer control. Hold Shift while steering to limit turns to 40%.");
            Action refresh = () => mode.labelDisplay.SetText(Settings.PendingSave ? "Steering (unsaved)" : "Steering");
            keys.SetChoices(3, (int)Settings.Response, i => { Choose(Settings.Progressive, (KeyboardResponse)i); refresh(); },
                i => LocText.NonLocalized(((KeyboardResponse)i).ToString()));
            mode.SetChoices(2, Settings.Progressive ? 1 : 0, i => {
                Choose(i == 1, Settings.Response);
                refresh();
                keys.IsAvailableSelf = Settings.Progressive;
            }, i => LocText.NonLocalized(i == 0 ? "Original" : "Progressive"));
            keys.IsAvailableSelf = Settings.Progressive;
            refresh();
            MenuRows.Attach(parent);
            parent.GetComponent<FireUISelector>()?.RequestRebuildNeighbourLookup();
        }

        internal static FireUIChooser Row(FireUIChooser template, int index, string caption, string help)
        {
            var parent = template.transform.parent;
            string name = "CSE " + caption;
            var existing = parent.Find(name);
            if (existing != null) return existing.GetComponent<FireUIChooser>();
            var row = UnityEngine.Object.Instantiate(template.gameObject, parent, false);
            row.name = name;
            row.transform.SetSiblingIndex(index);
            MenuRows.RestoreStates(row.transform);
            foreach (var localizer in row.GetComponents<I2.Loc.Localize>()) localizer.enabled = false;
            var chooser = row.GetComponent<FireUIChooser>();
            chooser.labelDisplay.SetText(caption);
            chooser.PollForChoices = null;
            chooser.PollForLabelAt = null;
            chooser.IsSelected = false;
            chooser.IsAvailableSelf = true;
            var tip = row.GetComponent<SetTipOnSelected>() ?? row.AddComponent<SetTipOnSelected>();
            tip.TipOverride = LocText.NonLocalized(help);
            row.SetActive(true);
            return chooser;
        }
    }
}
