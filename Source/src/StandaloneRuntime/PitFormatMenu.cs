using System.Collections.Generic;
using CircuitSuperstars;
using CircuitSuperstars.ScenarioSetupUi;
using FireUI;
using FireUI.Localization;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public sealed partial class StandalonePlugin
    {
        private static FireUIChooser pitFormatChooser;
        private static bool localEnhancedPits, gpEnhancedPits;
        private bool roomEnhancedPits;
        private static RaceScenario localPitScenario;
        private static string loadedPitKey;
        private const string PitHelp = "Original runs jobs together. Enhanced repairs HP first, then follows your D-pad strategy.";

        // Direct local AI races bypass the Free Play format chooser.
        private static readonly bool TestEnhancedPits =
            System.Environment.GetEnvironmentVariable("CSE_TEST_ENHANCED_PITS") == "1" &&
            !string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("CSE_AI_BENCHMARK_REQUEST"));

        internal static bool EnhancedPits
        {
            get
            {
                var state = GameStateManager.Instance;
                var scenario = state?.ChosenRaceScenario;
                var cfg = state?.ActiveRaceConfiguration;
                if (!instance || scenario == null || !cfg.HasValue || cfg.Value.wearMode == AutomobileWearMode.ResetEachLap)
                    return false;
                var c = cfg.Value.wearCoefficients;
                if (c.fuelUse <= 0 && c.tireWear <= 0 && c.vehicleDamage <= 0 && c.environmentDamage <= 0) return false;
                if (EnhancedPitProbe) return true;
                if (IsNativePrivateSetup || instance.onlineAttached || IsPrivateLiveServer)
                    return instance.roomEnhancedPits && scenario.id.front == instance.roomDayFront && scenario.id.back == instance.roomDayBack;
                if (TestEnhancedPits && context?.mode == "local" && context.profileId == "ai-benchmark")
                    return true;
                return localPitScenario != null && scenario.id.front == localPitScenario.id.front && scenario.id.back == localPitScenario.id.back;
            }
        }

        private static void InstallPitStrategy(Harmony harmony)
        {
            PitService.Install(harmony);
            if (Application.isBatchMode || IsPrivateLiveServer || context.privateHeadlessClient || workerPrefs != null) return;
            InstallPitMenus(harmony);
        }

        private static void InstallPitMenus(Harmony harmony)
        {
            PitControls.Install(harmony);
            var designer = typeof(NormalRaceScenarioDesigner);
            void After(System.Type type, string method, string hook) =>
                harmony.Patch(AccessTools.Method(type, method), postfix: new HarmonyMethod(typeof(StandalonePlugin), hook));
            After(designer, "BindChoosers", nameof(BindPitFormat));
            After(designer, "CreateRaceScenario", nameof(CapturePitFormat));
            After(designer, "SaveLatestPreset", nameof(SavePitPreset));
            After(designer, "OnPlayerActivateOverwritePresetButton", nameof(SavePitPreset));
            After(designer, "OnPlayerActivateSaveAsNewPresetButton", nameof(SavePitPreset));
            After(typeof(GrandPrixDifficultyButtonList), "OnPreTransitionIn", nameof(GrandPrixPitFormat));
            After(typeof(GrandPrixRaceScenarioDesigner), "MakeScenarioFromParameters", nameof(CaptureGrandPrixFormat));
        }

        private static string PitKey(string file) =>
            "CSE.Pits.1." + LocalPlayerManager.ProfileContextPlayer?.PlatformUserId + "." + (file ?? "latest");

        // Store the additional rule alongside each native preset without modifying its encrypted payload.
        private static void SavePitPreset(System.Reflection.MethodBase __originalMethod, string ___configurationFileName,
            List<KeyValuePair<string, NormalRaceScenarioDesigner.NamedConfiguration>> ___namedConfigurationsByFileName)
        {
            var profile = LocalPlayerManager.ProfileContextPlayer;
            if (profile == null || profile.IsGuest || !pitFormatChooser || ___namedConfigurationsByFileName == null ||
                ___namedConfigurationsByFileName.Count == 0) return;
            string key = __originalMethod.Name == "SaveLatestPreset" ? "latest" :
                __originalMethod.Name == "OnPlayerActivateSaveAsNewPresetButton" ?
                ___namedConfigurationsByFileName[___namedConfigurationsByFileName.Count - 1].Key : ___configurationFileName;
            PlayerPrefs.SetInt(PitKey(key), localEnhancedPits ? 1 : 0);
            PlayerPrefs.Save();
        }

        private static void BindPitFormat(NormalRaceScenarioDesigner __instance, string ___configurationFileName)
        {
            var template = __instance.fuelConsumptionRateChooser;
            if (!template) return;
            string key = PitKey(___configurationFileName);
            var parent = template.transform.parent;
            bool created = !parent.Find("CSE Pit Stop Format");
            if (created || key != loadedPitKey)
            {
                loadedPitKey = key;
                localEnhancedPits = PlayerPrefs.GetInt(key, 0) == 1;
            }
            pitFormatChooser = SteeringFeature.Row(template, template.transform.GetSiblingIndex() + 1, "Pit Stop Format", PitHelp);
            BindFormat(pitFormatChooser, localEnhancedPits, i => localEnhancedPits = i == 1);
            if (created)
            {
                var page = (RectTransform)parent.parent;
                MenuRows.Attach(parent, page);
                LayoutRebuilder.ForceRebuildLayoutImmediate(page);
            }
        }

        private static void BindFormat(FireUIChooser row, bool enhanced, System.Action<int> change)
        {
            row.loops = true;
            row.SetChoices(2, enhanced ? 1 : 0, i => change(i), i => LocText.NonLocalized(i == 1 ? "Enhanced" : "Original"));
            row.GetComponentInParent<FireUISelector>()?.RequestRebuildNeighbourLookup();
        }

        private static void CapturePitFormat(RaceScenario __result)
        {
            if (!instance.onlineAttached && !IsNativePrivateSetup)
                localPitScenario = localEnhancedPits ? __result : null;
        }

        private static void GrandPrixPitFormat(GrandPrixDifficultyButtonList __instance)
        {
            var template = DayTemplate()?.fuelConsumptionRateChooser;
            var cells = __instance.GetComponentsInChildren<GrandPrixDifficultyButton>();
            if (!template || cells.Length == 0) return;
            var parent = cells[0].transform.parent;
            const string name = "CSE GP Pit Format";
            var found = parent.Find(name);
            if (!found)
            {
                var copy = Instantiate(template, parent, false);
                copy.name = name;
                MenuRows.RestoreStates(copy.transform);
                foreach (var loc in copy.GetComponentsInChildren<I2.Loc.Localize>(true)) loc.enabled = false;
                copy.labelDisplay.SetText("Pit Stop Format");
                copy.PollForChoices = null;
                copy.PollForLabelAt = null;
                copy.IsAvailableSelf = true;
                copy.gameObject.SetActive(true);
                MenuRows.Attach(parent);
                found = copy.transform;
            }
            string key = PitKey("grand-prix");
            gpEnhancedPits = PlayerPrefs.GetInt(key, 0) == 1;
            BindFormat(found.GetComponent<FireUIChooser>(), gpEnhancedPits, i => {
                gpEnhancedPits = i == 1;
                PlayerPrefs.SetInt(key, i);
                PlayerPrefs.Save();
            });
        }

        private static void CaptureGrandPrixFormat(RaceScenario __result) =>
            localPitScenario = gpEnhancedPits ? __result : null;
    }
}
