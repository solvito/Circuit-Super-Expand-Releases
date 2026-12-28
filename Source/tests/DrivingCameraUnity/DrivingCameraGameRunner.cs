#if CSE_GAME_CAMERA_CHECKS
using System;
using CircuitSuperstars;
using UnityEngine;
using HarmonyLib;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal sealed partial class PitStrategyHud
    {
        internal static void CheckLayout(TMPro.TextMeshProUGUI nativeText)
        {
            var host = new GameObject("Pit HUD layout check", typeof(RectTransform));
            host.SetActive(false);
            try
            {
                var root = (RectTransform)host.transform;
                var hud = host.AddComponent<HUDDisplayConnector>();
                hud.currentLapTimerDisplay = host.AddComponent<HUDTimerDisplay>();
                hud.currentLapTimerDisplay.textDisplay = nativeText;
                var gauges = hud.gaugesContainer = new GameObject("Gauges", typeof(RectTransform));
                gauges.transform.SetParent(root, false);
                Attach(hud, new HUDModel(RacingTeamID.MakeUnique()), root);
                var view = gauges.GetComponent<PitStrategyHud>();
                var rect = view.card;
                var condition = host.AddComponent<AutomobileCondition>();
                var stop = new PitService();
                var forecast = new PitForecast(7, .2f);
                void DrawPlan() => view.Draw(stop, condition, AutomobileWearCoefficients.One, forecast);
                foreach (var size in new[] { new Vector2(1920, 1080), new Vector2(3440, 1440), new Vector2(640, 360) })
                {
                    root.sizeDelta = size;
                    DrawPlan();
                    if (!rect.gameObject.activeSelf || rect.rect.height != 80 || !view.label.text.Contains("TYRES FIRST") ||
                        view.label.text.Contains("FUEL FIRST") || !view.label.text.Contains("EST."))
                        throw new InvalidOperationException("Missing order or live range");
                    stop.TryEdit(PitPlan.Player(true));
                    DrawPlan();
                    if (!view.label.text.Contains("FUEL FIRST") || view.label.text.Contains("TYRES FIRST"))
                        throw new InvalidOperationException("Only the current pit order should appear");
                    view.PositionCard(true);
                    stop.ReceiveStage(PitPlan.Player(true), PitStage.Fuel);
                    DrawPlan();
                    if (!view.label.text.Contains("TANK") || !view.label.text.Contains(forecast.Range(condition.Fuel)))
                        throw new InvalidOperationException("Missing tank range during refuelling");
                    stop.PauseWork();
                    DrawPlan();
                    if (!view.label.text.Contains("LEAVING THE PITS") || view.label.text.Contains("RETURN TO BOX"))
                        throw new InvalidOperationException("Incorrect pit departure message");
                    var centre = root.InverseTransformPoint(rect.TransformPoint(rect.rect.center));
                    if (rect.parent != root || Mathf.Abs(centre.x) > .1f || Mathf.Abs(centre.y - .3f * size.y) > .1f ||
                        rect.rect.height * rect.localScale.y > .4f * size.y || rect.rect.width * rect.localScale.x > size.x ||
                        view.label.fontSizeMax < 23 || view.label.raycastTarget)
                        throw new InvalidOperationException("Pit strategy placement failed at " + size);
                    stop.ClearVisit();
                    view.PositionCard(false);
                    DrawPlan();
                    if (rect.parent != gauges.transform || rect.anchoredPosition != Vector2.up * 8 ||
                        rect.anchorMin != Vector2.up || rect.localScale != Vector3.one || rect.rect.width != 294 ||
                        rect.rect.height != 80 || !view.label.text.Contains("TYRES FIRST"))
                        throw new InvalidOperationException("Pit strategy failed to return to the gauges");
                }
                view.Unregister();
                Debug.Log("Verified pit order, live fuel range and gauge placement in normal, ultrawide and split views.");
            }
            finally { UnityEngine.Object.Destroy(host); }
        }
    }

    public sealed partial class StandalonePlugin
    {
        private bool cameraChecksStarted, cameraCheckMenuRequested;
        private bool cameraRenderPending;
        private static bool IsPreviewCapture
        {
            get { return context.instanceId == "preview-capture" && context.profileId == "circuit-preview"
                && context.mode == "boot-probe" && Application.isBatchMode
                && Environment.GetEnvironmentVariable("CSE_SELECTION_PREVIEW_CAPTURE") == "1"; }
        }

        private static void InstallPreviewCaptureNetworkGuard()
        {
            if (!IsPreviewCapture) return;
            var harmony = new Harmony("local.cse.preview-offline");
            harmony.Patch(AccessTools.PropertyGetter(typeof(AppConnectivity), nameof(AppConnectivity.IsConnectedToInternet)),
                prefix: new HarmonyMethod(typeof(StandalonePlugin), nameof(PreviewOffline)));
            Patch(harmony, typeof(GameStateManager), "CheckTranslucentImageError", nameof(Skip));
            if (AppConnectivity.IsConnectedToInternet)
                throw new InvalidOperationException("Capture must start with the native game offline.");
        }

        private static bool PreviewOffline(ref bool __result)
        {
            __result = false;
            return false;
        }

        private static void CheckPitMenu()
        {
            InstallPitMenus(new Harmony("local.cse.pit-menu-check"));
            var designer = DayTemplate();
            if (!designer) throw new InvalidOperationException("Race designer missing");
            var template = designer.fuelConsumptionRateChooser;
            PitStrategyHud.CheckLayout(template.GetComponentInChildren<TMPro.TextMeshProUGUI>(true));
            var parent = template.transform.parent;
            int initial = parent.childCount;
            BindPitFormat(designer, "pit-menu-check");
            if (!pitFormatChooser || pitFormatChooser.NumChoices != 2 ||
                pitFormatChooser.labelDisplay.Text != "Pit Stop Format" || localEnhancedPits)
                throw new InvalidOperationException("Race format chooser or Original default missing");
            var row = pitFormatChooser.transform;
            var visibility = row.GetComponent<MenuChoiceVisibility>();
            // Reproduce a clone taken during a menu transition. The backing
            // choice can be correct even with invisible label and value.
            foreach (bool focused in new[] { false, true, false })
            {
                pitFormatChooser.IsSelected = focused;
                var state = row.Find(focused ? "Available-Selected" : "Available-NotSelected");
                var value = state.Find("OptionLabel").GetComponent<CanvasGroup>();
                row.GetComponent<CanvasGroup>().alpha = 0;
                state.GetComponent<CanvasGroup>().alpha = .01f;
                value.alpha = 0;
                state.gameObject.SetActive(false);
                visibility.RefreshVisibility();
                if (!state.gameObject.activeSelf || row.GetComponent<CanvasGroup>().alpha != 1f ||
                    state.GetComponent<CanvasGroup>().alpha != 1f || value.alpha != 1f ||
                    state.Find("Label").GetComponent<TMPro.TMP_Text>().text != "Pit Stop Format" ||
                    value.GetComponent<TMPro.TMP_Text>().text != "Original")
                    throw new InvalidOperationException("Pit chooser invisible or missing text, focused=" + focused);
            }
            pitFormatChooser.OverrideChoice(1);
            if (!localEnhancedPits) throw new InvalidOperationException("Enhanced choice did not bind");
            BindPitFormat(designer, "pit-menu-check");
            if (parent.childCount != initial + 1 || pitFormatChooser.ChoiceIndex != 1)
                throw new InvalidOperationException("Rebinding duplicated or reset the pit chooser");
            pitFormatChooser.OverrideChoice(0);
            if (localEnhancedPits) throw new InvalidOperationException("Could not restore Original");
            AccessoryKeys.Load();
            foreach (var driver in ControllerAssignments.RewiredPlayers) PitControls.Reserve(driver);
            PitControls.Restore();
            Debug.Log("Verified native pit format choices, rebind and defaults.");
        }

        private bool RunIsolatedDrivingCameraChecks()
        {
            if (IsPreviewCapture)
            {
                if (!AppBoot.IsBootComplete || !playerJoined) return false;
                if (!cameraChecksStarted)
                {
                    // Let the normal splash-to-front-end single-scene load finish
                    // before attaching the additive circuit capture scene.
                    var state = GameStateManager.Instance;
                    if (state == null || state.IsTransitioning) return true;
                    if (!HasNativeMainMenu()) return true;
                    cameraChecksStarted = true;
                    StartCoroutine(CircuitPreviewCapture.Run());
                }
                return !CircuitPreviewCapture.Finished;
            }
            if (cameraRenderPending) { DrivingCameraRenderChecks.Tick(); return true; }
            if (cameraChecksStarted || !AppBoot.IsBootComplete || !playerJoined) return false;
            if (!Application.isBatchMode || context.instanceId != "camera-check" || context.mode != "boot-probe"
                || context.profileId != "camera-regression" || Environment.GetEnvironmentVariable("CSE_DRIVING_CAMERA_CHECKS") != "1") return false;
            // Wait for the real main-menu scene, rather than testing only a
            // synthetic settings hierarchy. This is an isolated headless test.
            if (GameStateManager.Instance == null || GameStateManager.Instance.IsTransitioning) return true;
            if (!cameraCheckMenuRequested)
            {
                cameraCheckMenuRequested = true;
                Patch(new Harmony("local.cse.camera-check-headless-menu"), typeof(GameStateManager), "CheckTranslucentImageError", nameof(Skip));
                GameStateManager.Instance.FlowToFrontEndOffline();
                return true;
            }
            if (!HasNativeMainMenu()) return true;
            cameraChecksStarted = true;
            if (Environment.GetEnvironmentVariable("CSE_STEERING_CHECKS") == "1")
            {
                try { CheckPitMenu(); DrivingCameraNativeChecks.SteeringMenu(); }
                catch (Exception error) { Debug.LogException(error); Application.Quit(1); }
                return false;
            }
            DrivingCameraNativeChecks.Run();
            if (Environment.GetEnvironmentVariable("CSE_DRIVING_CAMERA_RENDER_CHECK") == "1")
            {
                cameraRenderPending = true;
                DrivingCameraRenderChecks.Begin(() => cameraRenderPending = false);
                return true;
            }
            return false;
        }

        private static bool HasNativeMainMenu()
        {
            foreach (var panel in Resources.FindObjectsOfTypeAll<SettingsPanel>())
                if (panel.gameObject.scene.IsValid() && panel.fullscreenChooser != null) return true;
            return false;
        }
    }
}
#endif
