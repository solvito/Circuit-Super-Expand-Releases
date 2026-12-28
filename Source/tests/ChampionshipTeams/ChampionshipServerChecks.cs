using System;
using System.IO;
using System.Linq;
using CircuitSuperstars;
using CircuitSuperstars.ScenarioSetupUi;
using FireCore;
using FireUI;
using FireUI.Localization;
using HarmonyLib;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    // Executed only by the isolated, socketless server-probe profile.
    public sealed partial class StandalonePlugin
    {
        private void CheckChampionshipServer()
        {
            const int teams = 12;
            const int cars = teams * 2;
            var scoring = new RaceScoringTable { pointsPerPlacement = new[] { 10, 6, 4, 2, 1 }, pointsForBestLapTime = 1 };
            var race = new RaceConfiguration { eventName = RaceConfigurationLoc.Instance.lapRaceEventName,
                raceEndConditionConfig = new RaceEndConditionConfig(RaceEndConditionType.LapRace, 3) };
            var scenario = new RaceScenario {
                id = FireGuid.NewGuid(), displayName = LocText.NonLocalized("Drivers' Championship"),
                trackDescriptorIDs = new[] { "cse.monza", "cse.monza" }, trackPathIndices = new[] { 0, 0 },
                raceConfigurations = new[] { race, race }, raceScoringTables = new[] { scoring, scoring },
                numRacersToPadTo = cars, maximumRacerCount = cars, vehicleTagPattern = TagPattern.Empty, aiTagPattern = TagPattern.Empty
            };
            var draft = ChampionshipTeams.Create(teams);
            var pool = TeamAiPool(scenario.vehicleTagPattern, scenario.aiTagPattern);
            localDay = new DaySettings { mode=DayMode.Accelerated, start=480, speed=60 };
            var solo = ReadTeamScenario(PackTeamScenario(scenario), out var empty, out var plain, out var firstDay);
            if (empty!=null || plain!=JsonUtility.ToJson(scenario) || solo.Checksum!=scenario.Checksum ||
                firstDay.mode!=DayMode.Accelerated || firstDay.start!=480 || firstDay.speed!=60)
                throw new InvalidOperationException("Daylight changed the non-team race setup.");
            preparedTeams = draft.Lock(ScenarioKey(scenario), TeamHumans(), pool.Select(p => p.Id).ToArray());
            var decoded = ReadTeamScenario(PackTeamScenario(scenario), out var roster, out var native, out var day);
            if (day.mode!=firstDay.mode || day.start!=firstDay.start || day.speed!=firstDay.speed)
                throw new InvalidOperationException("Daylight changed with team selection.");
            if (native != JsonUtility.ToJson(scenario) || decoded.Checksum != scenario.Checksum ||
                !roster.teams.SelectMany(t => t.drivers).SequenceEqual(preparedTeams.teams.SelectMany(t => t.drivers)))
                throw new InvalidOperationException("The lobby round-trip changed the roster or native scenario.");
            GameStateManager.Instance.ChooseRaceScenario(scenario, "Team regression");
            if (teamSeats.Count != cars || RacingTeamConfigurationManager.PaddingIds.Count != cars)
                throw new InvalidOperationException("The native game did not create 24 distinct selected drivers.");
            // This dedicated probe has zero connected humans. Promote its AI entrants into
            // the same playing-config collection that the native vehicle-select step uses.
            RacingTeamConfigurationManager.ServerMovePaddingConfigsToPlaying(cars);
            ApplyTeamKits();
            var ids = teamSeats.OrderBy(pair => pair.Value).Select(pair => pair.Key).ToArray();
            var module = Type.GetType("CircuitSuperExpand.RuntimeIntegration.CatalogueExperimentPlugin, CircuitSuperExpand.RuntimeIntegration", true);
            var pitSeat = AccessTools.Method(module, "PitSeat");
            for (int i = 0; i < cars; i++)
            {
                ColorUtility.TryParseHtmlString(kitColours[roster.teams[i / 2].colour], out var primary);
                if (TeammateOf(ids[i]) != ids[i ^ 1] || !RacingTeamConfigurationManager.TryGetPlayingConfig(ids[i], out var config) ||
                    config.vehicleLivery.symbolIndex != i + 1 || (Color)config.vehicleLivery.palette.primaryColor != primary ||
                    (Color)config.driverSkinLivery.palette.color1 != primary ||
                    (int)pitSeat.Invoke(null, new object[] { ids[i], cars - 1 - i }) != i)
                    throw new InvalidOperationException("Team kit or reverse-grid pit assignment failed for seat " + (i + 1));
            }
            CheckTeamStandingColours(ids);
            var scorer = AccessTools.Method(typeof(RaceManager), "ServerUpdateScenarioResult");
            RaceScenarioResult previous = new RaceScenarioResult(scenario.id);
            for (int round = 0; round < 2; round++)
            {
                var order = round == 0 ? ids : ids.Reverse().ToArray();
                var finish = new RaceResult { racerResults = order.Select((id, place) => new RacerResult {
                    racingTeamID = id, bestLapTimeIndex = 0, lapTimes = new[] { 30f + place }
                }).ToArray() };
                previous = (RaceScenarioResult)scorer.Invoke(null, new object[] { previous, round, ids, scenario.raceScoringTables, finish });
                var expected = new int[teams];
                foreach (var row in previous.pointsByRacingTeamID) expected[teamSeats[row.racingTeamID] / 2] += row.points;
                if (teamScores.rounds.Length != round + 1 || !expected.SequenceEqual(teamScores.Totals(teams)))
                    throw new InvalidOperationException("Team points differ from the classified native driver points.");
            }
            RaceScenarioState.Instance.SetIndexInScenario(1);
            RaceScenarioState.Instance.SetResult(previous);
            var recorded = teamScores;
            try
            {
                teamScores = new TeamScorebook { scenario = recorded.scenario, rounds = recorded.rounds.Take(1).ToArray() };
                var received = TeamResultsForRound(activeTeams, 1, previous);
                if (teamScores.rounds.Length != 1 || !received.Totals(teams).SequenceEqual(recorded.Totals(teams)) ||
                    !received.rounds.Last().seats.SequenceEqual(recorded.rounds.Last().seats))
                    throw new InvalidOperationException("A late team message changed the displayed awards or recorded them twice.");
            }
            finally { teamScores = recorded; }
            CheckGridHandoff(scenario, previous, ids);
            WriteAdmissionFile(Path.Combine(evidence, "championship-team-checks.json"), new {
                status = "passed", teams, cars, distinctNativeEntrants = ids.Length, rounds = teamScores.rounds,
                totals = teamScores.Totals(teams), coverage = "grid handoff, AI cover, restored input and car, lobby round-trip, native AI entries, teammate lookup, P13 row colours and reuse, suits, numbers, reversed grid pit seats, native awards and fastest lap"
            });
        }

        private void CheckGridHandoff(RaceScenario scenario, RaceScenarioResult results, RacingTeamID[] ids)
        {
            var hooks = new Harmony("local.circuitsuperexpand.grid-probe");
            var id = ids[0]; // Last classified in the reversed second event.
            var saved = RacingTeamConfigurationManager.GatherPlayingConfigsById()[id];
            var last = results.raceResults[1];
            var newcomer = PrivateRoomRoster.Single(PrivatePlayerId.Encode(13, 71));
            var returning = PrivateRoomRoster.Single(TeamId(id));
            var member = activeTeams.Driver(0);
            try
            {
                InstallServerEntryPatches(hooks);
                var entry = PlanGridEntry(scenario, last, out var grid, new[] { newcomer });
                if (entry.DropPadding != 1 || grid[0] != id)
                    throw new InvalidOperationException("Late entrant did not get last classified AI.");
                // Use a real native config and an artificial input ID. No socket
                // or client is created by this isolated server profile.
                activeTeams.SetDriver(0, "H" + TeamId(id));
                var driver = saved;
                driver.isAITeam = false;
                driver.cpiID = new ConnectedPlayerInputID(101);
                RacingTeamConfigurationManager.ServerDropPlayingConfig(id);
                RacingTeamConfigurationManager.ServerAddPlayingConfig(id, driver);
                if (!BeginDriverCover(GameStateManager.Instance, id))
                    throw new InvalidOperationException("Could not reserve disconnected driver.");
                DropUnlessCovered(id);
                if (!RacingTeamConfigurationManager.TryGetPlayingConfig(id, out var ai) ||
                    !ai.isAITeam || ai.cpiID.value != 0 || string.IsNullOrEmpty(ai.aiDescriptorID))
                    throw new InvalidOperationException("Disconnected driver did not get AI cover.");
                var plan = PlanGridEntry(scenario, last, out grid, new[] { newcomer, returning });
                if (plan.Returns.Single() != returning.Primary || plan.DropPadding != 1 ||
                    grid.Contains(id) || grid[0] != ids[1] || plan.Drivers != 2)
                    throw new InvalidOperationException("Reserved driver was displaced on a full grid.");
                ReserveGridCar(id, returning.Primary);
                var replacement = new RacingTeamConfiguration { cpiID = new ConnectedPlayerInputID(202) };
                RacingTeamConfigurationManager.ServerAddPlayingConfig(id, replacement);
                if (!RacingTeamConfigurationManager.TryGetPlayingConfig(id, out var restored) || restored.isAITeam ||
                    restored.cpiID.value != 202 || restored.vehicleDescriptorID != saved.vehicleDescriptorID ||
                    restored.vehicleLivery.symbolIndex != saved.vehicleLivery.symbolIndex || coveredDrivers.Count != 0 ||
                    RacingTeamConfigurationManager.NumPlayingConfigs != ids.Length)
                    throw new InvalidOperationException("Driver did not reclaim the original car with the new input.");
            }
            finally
            {
                hooks.UnpatchSelf();
                coveredDrivers.Clear();
                pendingGrid.Clear();
                activeTeams.SetDriver(0, member);
                RacingTeamConfigurationManager.ServerDropPlayingConfig(id);
                RacingTeamConfigurationManager.ServerAddPlayingConfig(id, saved);
            }
        }

        private static void CheckTeamStandingColours(RacingTeamID[] seats)
        {
            var fixture = new GameObject("Team standings check");
            fixture.SetActive(false);
            try
            {
                var hud = fixture.AddComponent<HUDDisplayConnector>();
                hud.model = new HUDModel(seats[0]);
                var row = fixture.AddComponent<HUDStandingEntry>();
                TUIUpdatableText Label(string name)
                {
                    var child = new GameObject(name, typeof(RectTransform));
                    child.transform.SetParent(fixture.transform, false);
                    var text = child.AddComponent<TUIUpdatableText>();
                    text.textDisplay = child.AddComponent<TMPro.TextMeshProUGUI>();
                    return text;
                }
                row.nameUpdatableText = Label("Driver");
                row.posUpdatableText = Label("Position");
                row.nameUpdatableText.textDisplay.color = Color.white;
                row.posUpdatableText.textDisplay.text = "13";
                TeamStandingRow.Postfix(hud, row, seats[1]);
                if (row.posUpdatableText.textDisplay.text != "13" || row.posUpdatableText.textDisplay.color != TeammateBlue ||
                    row.nameUpdatableText.textDisplay.color != TeammateBlue)
                    throw new InvalidOperationException("The teammate's P13 position and name must be blue.");
                row.posUpdatableText.textDisplay.color = Color.black; // Native player-highlight text on row reuse.
                TeamStandingRow.Postfix(hud, row, seats[0]);
                if (row.nameUpdatableText.textDisplay.color != Color.white || row.posUpdatableText.textDisplay.color != Color.black)
                    throw new InvalidOperationException("Reusing the teammate row must restore the driver's own highlight.");
            }
            finally { Destroy(fixture); }
        }

        private int teamCheckStage, teamCheckFrame;
        private double teamSelectionSettledAt;
        private IFireUIElement teamCheckSettingsPage;
        private static int probeBackStart, probeCancelId;
        private static bool ProbeBackHeld => Time.frameCount >= probeBackStart && Time.frameCount < probeBackStart + 12;
        private const string BackProbeId = "local.circuitsuperexpand.tests.teamback";
        // Feed the same mapped action to the overlay (by name) and native FireUI (by ID).
        private static bool ProbeCancelDown(string __0, ref bool __result)
        {
            if (__0 != "UICancel") return true;
            __result = Time.frameCount == probeBackStart;
            return false;
        }
        private static bool ProbeCancelHeld(string __0, ref bool __result)
        {
            if (__0 != "UICancel") return true;
            __result = ProbeBackHeld;
            return false;
        }
        private static bool ProbeNativeCancelHeld(int __0, ref bool __result)
        {
            if (__0 != probeCancelId) return true;
            __result = ProbeBackHeld;
            return false;
        }
        private static void StartTeamBackProbe()
        {
            var harmony = new Harmony(BackProbeId);
            probeCancelId = Rewired.ReInput.mapping.GetActionId("UICancel");
            void Feed(string name, Type argument, string prefix) => harmony.Patch(
                AccessTools.Method(typeof(Rewired.Player), name, new[] { argument }),
                prefix: new HarmonyMethod(typeof(StandalonePlugin), prefix));
            Feed("GetButtonDown", typeof(string), nameof(ProbeCancelDown));
            Feed("GetButton", typeof(string), nameof(ProbeCancelHeld));
            Feed("GetButton", typeof(int), nameof(ProbeNativeCancelHeld));
            probeBackStart = Time.frameCount + 1;
        }

        private bool AdvanceChampionshipSettingsCheck()
        {
            bool render = SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Null;
            var nav = FrontEndNavigator.Instance;
            if (nav == null || Time.frameCount < teamCheckFrame) return false;
            switch (teamCheckStage)
            {
                case 0:
                    // Headless startup normally skips interactive rows. Test
                    // the same populated selector the player actually opens.
                    var menuChecks = new Harmony("local.cse.race-settings-check");
                    InstallPitMenus(menuChecks);
                    InstallDaylightMenu(menuChecks);
                    LocalPlayerManager.OnSetProfileContextPlayer += KeepProbePlayer;
                    LocalPlayerManager.SetProfileContextPlayer(1);
                    nav.NavigateToDesignNormalRaceScenario(true);
                    break;
                case 1:
                    if (!teamDesigner || !teamDesigner.isActiveAndEnabled || !teamOptionsButton ||
                        !teamOptionsButton.gameObject.activeInHierarchy || teamDesigner.innerStack.IsTransitioning || nav.stack.IsTransitioning)
                    {
                        if (clock.Elapsed.TotalSeconds - readyAt > 20)
                            throw new InvalidOperationException($"Free Race failed to open. Designer {teamDesigner}, row {teamOptionsButton}, top element {nav.stack.StackView.LastOrDefault()}.");
                        return false;
                    }
                    LocalPlayerManager.OnSetProfileContextPlayer -= KeepProbePlayer;
                    // Wait for native reveal and the first navigation rebuild
                    // before walking the selector, just as on the player screen.
                    teamSelectionSettledAt = clock.Elapsed.TotalSeconds + .5;
                    break;
                case 2:
                    if (clock.Elapsed.TotalSeconds < teamSelectionSettledAt) return false;
                    if (render) CaptureMenu("race-settings.png");
                    CheckTeamEntry();
                    CheckRaceMenuRows();
                    teamCheckSettingsPage = teamDesigner.innerStack.StackView.Last();
                    teamOptionsButton.TryConsumeInput(new InputEvent { type = InputEventType.Enter, subtype = InputEventSubtype.Begin, playerNumber = 1 }, out _);
                    if (!teamMenuOpen || teamDraft != null) throw new InvalidOperationException("Opening Team Options must preserve individual racing.");
                    teamPanel.ActivateFocused(1);
                    if (teamDraft == null) throw new InvalidOperationException("Team racing could not be enabled from the native panel.");
                    RenderTeamOptions();
                    break;
                case 3:
                    var labels = teamPanel.Root.GetComponentsInChildren<TMPro.TMP_Text>();
                    var nativeFont = teamDesigner.numRacersToPadToChooser.transform.Find("Available-NotSelected/Label").GetComponent<TMPro.TMP_Text>().font;
                    if (!labels.Any(t => t.text == "Team count" && t.font == nativeFont) ||
                        !labels.Any(t => t.text.StartsWith("Car #2", StringComparison.Ordinal) && t.font == nativeFont))
                        throw new InvalidOperationException("The team editor did not display both seats using the race settings typography.");
                    if (render) CaptureMenu("team-options.png");
                    WriteAdmissionFile(Path.Combine(evidence, "team-ui-checks.json"), new { status = "passed",
                        settingsRow = teamOptionsButton.name, directlyBelowRacers = true, nativeSelector = true,
                        nativeFont = nativeFont.name, entryCount = labels.Length });
                    PickSeat(1, teamDraft.Driver(1));
                    StartTeamBackProbe();
                    break;
                case 4:
                    if (!teamMenuOpen || driverPicker >= 0 || !ProbeBackHeld)
                        throw new InvalidOperationException("Back from the driver picker must return to the team list.");
                    break;
                case 5:
                    probeBackStart = Time.frameCount + 1;
                    break;
                case 6:
                    if (teamMenuOpen || !ProbeBackHeld || !TeamOwnsMenuInput)
                        throw new InvalidOperationException("The team screen must consume Back until the button is released.");
                    break;
                case 7:
                    new Harmony(BackProbeId).UnpatchSelf();
                    var selector = teamOptionsButton.GetComponentInParent<FireUISelector>();
                    if (TeamOwnsMenuInput || teamDraft == null || !teamOptionsButton.gameObject.activeInHierarchy ||
                        !ReferenceEquals(teamDesigner.innerStack.StackView.LastOrDefault(), teamCheckSettingsPage) ||
                        !ReferenceEquals(selector.SelectedElement, teamOptionsButton))
                        throw new InvalidOperationException("After Back is released, race settings must have focus on Team Options and retain the roster.");
                    WriteAdmissionFile(Path.Combine(evidence, "team-back-check.json"), new { status = "passed",
                        seatPickerReturnedToTeams = true, heldBackConsumed = true, focusedRaceSetting = teamOptionsButton.name });
                    teamDraft = null;
                    nav.NavigateToTopLevel();
                    break;
                default:
                    return !nav.stack.IsTransitioning;
            }
            teamCheckStage++;
            Logger.LogInfo("Team settings check completed step " + teamCheckStage);
            teamCheckFrame = Time.frameCount + 8;
            return false;
        }

        // The probe opens the designer without creating a native local tournament flow.
        // Supply its joined player while the outgoing top-level menu clears its profile scope.
        private static void KeepProbePlayer(LocalPlayerState player)
        {
            if (player == null) LocalPlayerManager.SetProfileContextPlayer(1);
        }

        private void CaptureMenu(string fileName, Canvas only = null)
        {
            var overlays = FindObjectsOfType<Canvas>().Where(c => c.isRootCanvas && c.renderMode == RenderMode.ScreenSpaceOverlay && (!only || c == only)).ToArray();
            var layers = overlays.SelectMany(c => c.GetComponentsInChildren<Transform>(true))
                .Distinct().ToDictionary(t => t, t => t.gameObject.layer);
            var camera = new GameObject("Team menu capture").AddComponent<Camera>();
            var target = RenderTexture.GetTemporary(1280, 720, 24);
            var image = new Texture2D(1280, 720, TextureFormat.RGB24, false);
            var previous = RenderTexture.active;
            try
            {
                camera.enabled = false;
                camera.clearFlags = CameraClearFlags.SolidColor;
                camera.backgroundColor = new Color(.09f, .12f, .21f);
                camera.cullingMask = 0;
                camera.targetTexture = target;
                camera.Render();
                foreach (var backdrop in Camera.allCameras.OrderBy(c => c.depth))
                {
                    if (backdrop.targetTexture) continue;
                    try { backdrop.targetTexture = target; backdrop.Render(); }
                    finally { backdrop.targetTexture = null; }
                }
                foreach (var canvas in overlays)
                {
                    canvas.renderMode = RenderMode.ScreenSpaceCamera;
                    canvas.worldCamera = camera;
                    canvas.planeDistance = 2;
                }
                foreach (var element in layers.Keys) element.gameObject.layer = 5;
                camera.cullingMask = 1 << 5;
                camera.clearFlags = CameraClearFlags.Depth;
                Canvas.ForceUpdateCanvases();
                camera.Render();
                RenderTexture.active = target;
                image.ReadPixels(new Rect(0, 0, 1280, 720), 0, 0);
                image.Apply();
                File.WriteAllBytes(Path.Combine(evidence, fileName), image.EncodeToPNG());
            }
            finally
            {
                foreach (var canvas in overlays) { canvas.worldCamera = null; canvas.renderMode = RenderMode.ScreenSpaceOverlay; }
                foreach (var entry in layers) entry.Key.gameObject.layer = entry.Value;
                RenderTexture.active = previous;
                camera.targetTexture = null;
                RenderTexture.ReleaseTemporary(target);
                Destroy(image);
                Destroy(camera.gameObject);
            }
        }

        private void CheckRaceMenuRows()
        {
            var list = (RectTransform)pitFormatChooser.transform.parent;
            var selector = list.GetComponent<FireUISelector>();
            var rows = list.GetComponent<MenuRows>();
            if (!rows || teamDesigner.caravansChooser.gameObject.activeInHierarchy ||
                !pitFormatChooser.gameObject.activeInHierarchy || !pitFormatChooser.IsAvailable)
                throw new InvalidOperationException("Unexpected visible Free Play settings.");
            var texts = pitFormatChooser.GetComponentsInChildren<TMPro.TMP_Text>();
            if (!texts.Any(t => t.text == "Pit Stop Format") || !texts.Any(t => t.text == "Original" || t.text == "Enhanced") ||
                texts.Any(t => t.canvasRenderer.GetInheritedAlpha() < .9f))
                throw new InvalidOperationException("Pit choice must be visible before the player highlights it.");
            SelectNativeRow(selector, teamDesigner.fuelConsumptionRateChooser);
            if (!selector.TryNavigateDown() || !ReferenceEquals(selector.SelectedElement, pitFormatChooser))
                throw new InvalidOperationException("Pit format must be reachable directly after fuel.");
            int initial = pitFormatChooser.ChoiceIndex;
            pitFormatChooser.TryConsumeInput(new InputEvent { type = InputEventType.PrimaryHorizontal,
                subtype = InputEventSubtype.Begin, inputValue = 1, playerNumber = 1 }, out _);
            if (pitFormatChooser.ChoiceIndex == initial || localEnhancedPits != (initial == 0))
                throw new InvalidOperationException("Changing pit format did not change the selected rules.");
            pitFormatChooser.OverrideChoice(initial);

            // Force overflow even on a tall monitor, then reveal both ends.
            void Reveal(FireUIChooser item)
            {
                SelectNativeRow(selector, item);
                rows.Fit(360, -210);
                var corners = new Vector3[4];
                ((RectTransform)item.transform).GetWorldCorners(corners);
                if (list.InverseTransformPoint(corners[0]).y < list.rect.yMin - .5f ||
                    list.InverseTransformPoint(corners[2]).y > list.rect.yMax + .5f)
                    throw new InvalidOperationException("Race setting outside the visible list: " + item.name);
            }
            Reveal(teamDesigner.environmentDamageMultiplierChooser);
            Reveal(teamDesigner.presetChooser);
            SelectNativeRow(selector, teamOptionsButton);
            rows.Refresh();
            Debug.Log("Free Play settings verified: pit format visible and selectable, obsolete row hidden, both scroll limits reached.");
        }

        private void CheckTeamEntry()
        {
            var racers = teamDesigner.numRacersToPadToChooser;
            EnsureTeamOptionsRow(teamDesigner);
            var parent = racers.transform.parent;
            var selector = parent.GetComponent<FireUISelector>();
            var navigation = selector.NeighbourLookup;
            if (teamMenuOpen || teamOptionsButton.transform.GetSiblingIndex() != racers.transform.GetSiblingIndex() + 1 ||
                parent.GetComponentsInChildren<FireUIButton>(true).Count(b => b.name == "Team Options") != 1 ||
                !navigation.TryFindElementWithNeighbours(racers, out var fromRacers) || !ReferenceEquals(fromRacers.down, teamOptionsButton) ||
                !navigation.TryFindElementWithNeighbours(teamOptionsButton, out var fromTeams) ||
                !(fromTeams.down is FireUIButton daylight) || daylight.name != "Time of Day" ||
                !navigation.TryFindElementWithNeighbours(daylight, out var fromDay) || !ReferenceEquals(fromDay.down, teamDesigner.aiDifficultyTagChooser))
                throw new InvalidOperationException("The settings order must be Racers, Team Options, Time of Day, AI Difficulty.");
            for (int i = 0; i < parent.childCount && !ReferenceEquals(selector.SelectedElement, teamOptionsButton); i++)
                if (!selector.TryNavigateDown()) break;
            if (!ReferenceEquals(selector.SelectedElement, teamOptionsButton) || !teamOptionsButton.IsAvailable)
                throw new InvalidOperationException($"Team Options did not receive focus (on {(selector.SelectedElement as Component)?.name}, available={teamOptionsButton.IsAvailable}).");
            var rect = new Rect(0, 360, 640, 360);
            if (!TeamCarLocator.FitsViewport(new Vector3(300, 500, 1), rect, 1) ||
                TeamCarLocator.FitsViewport(new Vector3(300, 500, -1), rect, 1) ||
                TeamCarLocator.FitsViewport(new Vector3(300, 716, 1), rect, 1) ||
                TeamCarLocator.FitsViewport(new Vector3(638, 500, 1), rect, 1))
                throw new InvalidOperationException("The blue car marker must stay inside its owner's viewport.");
        }
    }
}
