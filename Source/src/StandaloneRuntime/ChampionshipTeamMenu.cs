using System;
using System.Collections.Generic;
using System.Linq;
using CircuitSuperstars;
using CircuitSuperstars.ScenarioSetupUi;
using HarmonyLib;
using FireUI;
using UnityEngine.UI;
using Mirror;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public sealed partial class StandalonePlugin
    {
        private bool teamMenuOpen, teamPickingHuman, teamViewDirty;
        private int selectedTeam, driverPicker = -1, driverPage, guestDriverIndex;
        private string teamMenuError;
        private double nextTeamMembershipCheck, teamRequestUntil;
        private int connectedTeamDrivers;
        private TeamAiChoice[] menuAi = Array.Empty<TeamAiChoice>();
        private static Func<string,int> TeamTrackCapacity;
        private TeamOptionsPanel teamPanel;
        private int teamBackFrame = -1;
        private Rewired.Player teamBackPlayer;
        private bool TeamOwnsMenuInput
        {
            get
            {
                if (teamMenuOpen || dayPanel!=null) return true;
                if (teamBackFrame < 0) return false;
                // FireUI polls held buttons. Resuming mid-press would create a new Back in race setup.
                if (Time.frameCount == teamBackFrame || Input.GetKey(KeyCode.Escape) ||
                    Input.GetKey(KeyCode.Backspace) || teamBackPlayer?.GetButton("UICancel") == true) return true;
                teamBackFrame = -1;
                teamBackPlayer = null;
                return false;
            }
        }
        private FireUIButton teamOptionsButton;
        private TMPro.TMP_Text[] teamValues;

        // Each FireUI state has its own text colour and visibility, including
        // the pressed overlay. Keep the original button as the only input target.
        private static TMPro.TMP_Text[] AddSettingValues(FireUIButton button)
        {
            var captions = button.labelDisplayBinder.targets;
            var values = new TMPro.TMP_Text[captions.Length];
            for (int i = 0; i < captions.Length; i++)
            {
                var caption = captions[i];
                var value = values[i] = Instantiate(caption, caption.transform.parent, false);
                value.name = "Setting value";
                value.raycastTarget = false;
                value.alignment = TMPro.TextAlignmentOptions.Midline;
                // Match the Racers and Free Practice Layout value columns.
                var rect = value.rectTransform;
                rect.anchorMin = new Vector2(.5f, 0);
                rect.anchorMax = Vector2.one;
                rect.pivot = new Vector2(.5f, .5f);
                rect.offsetMin = new Vector2(60, 0);
                rect.offsetMax = new Vector2(-60, 0);
                caption.rectTransform.anchorMax = new Vector2(.5f, 1);
            }
            return values;
        }

        private void RefreshTeamValues()
        {
            string teams = RaceSetupSummary.Teams(teamDraft);
            if (teamValues != null) foreach (var value in teamValues) if (value) value.text = teams;
        }
        private static readonly Action<FireUISelector, IFireUIElement> SelectNativeRow =
            AccessTools.MethodDelegate<Action<FireUISelector, IFireUIElement>>(AccessTools.Method(typeof(FireUISelector), "NavigationSelectElement"));
        private CanvasGroup coveredSettings;
        private float previousSettingsAlpha;
        private bool previousTeamCursor;
        private CursorLockMode previousTeamLock;
        private bool TeamHost => !onlineAttached || IsPrivateNativeHost;
        private bool AtLocalTeamSetup => !onlineAttached && teamDesigner && teamDesigner.isActiveAndEnabled &&
            (GameStateManager.Instance?.GameState == GameState.FrontEndDesignRaceScenario ||
             GameStateManager.Instance?.GameState == GameState.FrontEndOffline);
        private int TeamLimit() => teamDesigner?.availableTracks?.Any(t => t && TeamTrackCapacity?.Invoke(t.name) >= 24) == true ? 12 : 6;

        private void EnsureTeamOptionsRow(NormalRaceScenarioDesigner designer)
        {
            var racers = designer.numRacersToPadToChooser;
            if (teamOptionsButton && teamOptionsButton.transform.parent == racers.transform.parent)
            {
                RefreshTeamValues();
                RefreshDayValues();
                return;
            }
            var button = Instantiate(designer.overwritePresetButton, racers.transform.parent, false);
            button.name = "Team Options";
            button.IsAvailableSelf = true;
            button.ownsObjectToPush = false;
            button.SetObjectToPush(null);
            button.activationEvent = FireUI.InputEventType.Enter;
            foreach (var loc in button.GetComponentsInChildren<I2.Loc.Localize>(true)) loc.enabled = false;
            button.labelDisplayBinder.SetText("Team Options");
            foreach (var text in button.GetComponentsInChildren<TMPro.TMP_Text>(true))
                text.alignment = TMPro.TextAlignmentOptions.MidlineLeft;
            var layout = button.GetComponent<LayoutElement>();
            layout.minHeight = racers.GetComponent<LayoutElement>().minHeight;
            layout.preferredHeight = layout.minHeight;
            var settingsPage = (RectTransform)racers.transform.parent.parent;
            settingsPage.anchoredPosition -= Vector2.up * (layout.minHeight * .5f);
            button.transform.SetSiblingIndex(racers.transform.GetSiblingIndex() + 1);
            button.OnPlayerActivateButtonStackOperation += ActivateTeamOptions;
            var tip = button.GetComponent<SetTipOnSelected>() ?? button.gameObject.AddComponent<SetTipOnSelected>();
            tip.TipOverride = FireUI.Localization.LocText.NonLocalized("Choose teams, teammates and colours.");
            button.gameObject.SetActive(true);
            teamOptionsButton = button;
            teamValues = AddSettingValues(button);
            if(dayMenuInstalled) AddDayRow(designer,button,showValue:true);
            RefreshTeamValues();
            LayoutRebuilder.ForceRebuildLayoutImmediate((RectTransform)racers.transform.parent.parent);
            racers.GetComponentInParent<FireUISelector>()?.RequestRebuildNeighbourLookup();
        }

        private void ActivateTeamOptions(FireUIButton button, int player, ref FireUIStackOperation operation)
        {
            operation = FireUIStackOperation.None();
            if (!teamMenuOpen) OpenTeamSetup(player);
        }

        private void OpenTeamSetup(int player = 1)
        {
            if (teamMenuOpen || (TeamHost && (teamDesigner == null || TeamTrackCapacity == null))) return;
            var source = teamDesigner ? teamDesigner : FrontEndNavigator.Instance?.designNormalRaceScenario?.GetComponentInChildren<NormalRaceScenarioDesigner>(true);
            if (!source) return;
            teamPanel = new TeamOptionsPanel(source, AtLocalTeamSetup, player);
            teamMenuOpen = true; driverPicker = -1; teamRequestUntil = 0;
            selectedTeam = 0;
            if (TeamHost)
            {
                var config = teamDesigner.configuration;
                var vehicles = string.IsNullOrEmpty(config.vehicleClassTagId) ? TagPattern.Empty : TagPattern.Require(config.vehicleClassTagId);
                menuAi = TeamAiPool(SupportedCars(vehicles), config.aiDifficultyTagPattern);
            }
            else RefreshGuestAi();
            var roster = TeamHost ? teamDraft : guestTeams;
            var local = LocalPlayerManager.States.FirstOrDefault(s => s != null && s.Mode == LocalPlayerMode.Joined);
            if (roster != null && local != null)
                selectedTeam = Math.Max(0, roster.Find("H" + TeamId(local.RacingTeamID))) / 2;
            if (!onlineAttached)
            {
                var page = source.numRacersToPadToChooser.transform.parent.parent;
                coveredSettings = page.GetComponent<CanvasGroup>();
                if (coveredSettings) { previousSettingsAlpha = coveredSettings.alpha; coveredSettings.alpha = 0; }
            }
            previousTeamCursor = Cursor.visible; previousTeamLock = Cursor.lockState;
            Cursor.lockState = CursorLockMode.None; Cursor.visible = true;
            RenderTeamOptions();
        }

        private void ReleaseTeamPanel()
        {
            if (editingTeam >= 0) { editingTeam = -1; keyGridOpen = false; }
            teamMenuOpen = false; driverPicker = -1;
            if (teamPanel == null) return;
            teamPanel.Close();
            teamPanel = null;
            if (coveredSettings) { coveredSettings.alpha = previousSettingsAlpha; coveredSettings = null; }
            Cursor.lockState = previousTeamLock; Cursor.visible = previousTeamCursor;
        }

        private void RefreshGuestAi()
        {
            if (privateLobbyGuestScenario != null)
                menuAi = TeamAiPool(privateLobbyGuestScenario.vehicleTagPattern, privateLobbyGuestScenario.aiTagPattern);
            teamViewDirty = true;
        }
        private void ChangeTeams()
        {
            BindTeamCount();
            privateLobbyDirty = true; teamViewDirty = true; teamMenuError = null;
        }
        private void SelectTeam(int team)
        { selectedTeam = team; driverPicker = -1; driverPage = 0; teamViewDirty = true; }

        private void CloseTeamSetup()
        {
            if (TeamHost && teamDraft != null)
            {
                try { teamDraft.Preview("").Validate(teamDraft.count * 2, TeamHumans(), menuAi.Select(p => p.Id).ToArray(), true); }
                catch (Exception ex) { teamMenuError = ex.Message; teamViewDirty = true; return; }
            }
            ReleaseTeamPanel();
            if (TeamHost && teamDesigner) AccessTools.Method(typeof(NormalRaceScenarioDesigner),"BindChoosers").Invoke(teamDesigner,null);
            if (teamOptionsButton)
            {
                teamOptionsButton.labelDisplayBinder.SetText("Team Options");
                teamOptionsButton.GetComponent<SetTipOnSelected>().TipOverride =
                    FireUI.Localization.LocText.NonLocalized("Choose teams, teammates and colours.");
            }
            teamMenuError = null;
        }

        private void TeamMenuInput()
        {
            if (teamDraft != null && TeamHost && (AtLocalTeamSetup || (privateLobbyEditing && StablePrivateLiveRoom())) &&
                clock.Elapsed.TotalSeconds >= nextTeamMembershipCheck)
            {
                nextTeamMembershipCheck = clock.Elapsed.TotalSeconds + .5;
                var humans = TeamHumans();
                if (connectedTeamDrivers != humans.Length) teamViewDirty = true;
                connectedTeamDrivers = humans.Length;
                if (teamDraft.UpdateLobbyMembers(humans, onlineAttached)) { privateLobbyDirty = true; teamViewDirty = true; }
            }
            if (onlineAttached && TeamHost && privateLobbyEditing) ApplyPreferredTeam(teamDraft);
            if (!teamMenuOpen)
            {
                if (teamPanel != null) ReleaseTeamPanel();
                if (Input.GetMouseButtonDown(0) && AtLocalTeamSetup && teamOptionsButton &&
                    teamOptionsButton.isActiveAndEnabled && teamOptionsButton.IsAvailable && !teamDesigner.innerStack.IsTransitioning &&
                    teamDesigner.innerStack.StackView.LastOrDefault() is MonoBehaviour page && teamOptionsButton.transform.IsChildOf(page.transform) &&
                    RectTransformUtility.RectangleContainsScreenPoint((RectTransform)teamOptionsButton.transform, Input.mousePosition))
                {
                    var selector = teamOptionsButton.GetComponentInParent<FireUISelector>();
                    if (selector && selector.SelectedElement != null && !ReferenceEquals(selector.SelectedElement, teamOptionsButton))
                        SelectNativeRow(selector, teamOptionsButton);
                    teamOptionsButton.TryConsumeInput(new InputEvent { type = FireUI.InputEventType.Enter, subtype = InputEventSubtype.Begin, playerNumber = 1 }, out _);
                }
                return;
            }
            if (!AtLocalTeamSetup && !(onlineAttached && ShouldDrawPrivateOnlineMenu())) { ReleaseTeamPanel(); return; }
            if (teamRequestUntil > 0 && clock.Elapsed.TotalSeconds >= teamRequestUntil)
            {
                teamRequestUntil = 0; teamViewDirty = true;
                teamMenuError = "The room did not confirm that change. Check the seat and try again.";
            }
            if (editingTeam >= 0) return;
            if (teamViewDirty) RenderTeamOptions();
            teamPanel.HandleInput(HandleTeamBack);
        }

        private void HandleTeamBack(Rewired.Player player)
        {
            if (driverPicker >= 0) { BackToTeam(); return; }
            teamBackPlayer = player;
            teamBackFrame = Time.frameCount;
            CloseTeamSetup();
        }

        private void ResizeTeams(int count)
        {
            if(count<1 || count>TeamLimit())return;
            var humans=TeamHumans();
            if(humans.Length>2*count){teamMenuError="The connected drivers need more than "+(count*2)+" seats.";return;}
            int old=teamDraft.count;
            if(count<old)
                for(int i=count*2;i<old*2;i++)teamDraft.SetDriver(i,null);
            teamDraft.count=count;
            teamDraft.UpdateLobbyMembers(humans, onlineAttached);
            SelectTeam(Math.Min(selectedTeam,count-1)); ChangeTeams();
        }

        private string DriverLabel(string key)
        {
            if(string.IsNullOrEmpty(key))return "Auto-pick AI";
            if(key==ChampionshipTeams.OpenHuman)return "Open · Human driver";
            if(key.StartsWith("A",StringComparison.Ordinal))
            {
                var d=RacingTeamDescriptors.All.FirstOrDefault(s=>s.name==key.Substring(1));
                return "AI · "+(d!=null?AiTeamLabel(d, TeamHost ? teamDraft : guestTeams, menuAi):"Unavailable");
            }
            if(PrivatePlayerId.TryDecode(key.Substring(1),out ulong a,out ulong b) &&
                RacingTeamConfigurationManager.TryGetPlayingConfig(new RacingTeamID(a,b),out var config))
                return "Human · "+config.racerName.Localize();
            return "Human · Disconnected";
        }
        private void RenderTeamOptions()
        {
            teamViewDirty = false;
            var grid = TeamHost ? teamDraft : guestTeams;
            string help = teamMenuError;
            teamPanel.Begin(driverPicker < 0 ? "TEAM OPTIONS" : "CHOOSE TEAMMATE");
            if (grid == null)
            {
                teamPanel.Add("Team racing", "Off", TeamHost ? (Action<int>)(step => {
                    var humans = TeamHumans();
                    int minimum = onlineAttached ? Math.Max(2, humans.Length) : (humans.Length + 1) / 2;
                    teamDraft = ChampionshipTeams.Create(Mathf.Clamp(Math.Max(minimum, teamDesigner.configuration.numRacersToPadTo / 2), 1, TeamLimit()));
                    teamDraft.UpdateLobbyMembers(humans, onlineAttached);
                    if (onlineAttached) ApplyPreferredTeam(teamDraft);
                    ChangeTeams();
                }) : null);
                help = help ?? (TeamHost ? "Enable team racing to share points and a pit box with a teammate." : "The host can enable team racing in this room.");
            }
            else
            {
                selectedTeam = Mathf.Clamp(selectedTeam, 0, grid.count - 1);
                if (driverPicker >= grid.count * 2) driverPicker = -1;
                var locals = LocalTeamDrivers();
                string acting = locals.Length == 0 ? null : locals[guestDriverIndex % locals.Length];
                string captain = grid.Captain(selectedTeam);
                bool editKit = !onlineAttached || grid.CanEditKit(selectedTeam, TeamHost, locals.Select(id => "H" + id));
                if (driverPicker >= 0 && !TeamHost && (!editKit || captain == null ||
                    grid.Driver(driverPicker)?.StartsWith("H") == true)) driverPicker = -1;
                if (driverPicker >= 0) DrawSeatChoices(grid, captain);
                else
                {
                    if (TeamHost) teamPanel.Add("Team racing", "On", step => {
                        preferenceTeam = -1; teamDraft = null; preparedTeams = null; privateLobbyDirty = true; CloseTeamSetup();
                    });
                    teamPanel.Add("Team count", grid.count + " teams / " + grid.count * 2 + " cars",
                        TeamHost ? (Action<int>)(step => { ResizeTeams(grid.count + step); teamViewDirty = true; }) : null, TeamHost);
                    var team = grid.teams[selectedTeam];
                    teamPanel.Add("Team " + (selectedTeam + 1) + "  ·  Pit " + (selectedTeam + 1), team.name,
                        step => SelectTeam((selectedTeam + step + grid.count) % grid.count), true);
                    teamPanel.Add("Team name", editKit ? "Rename…" : "Captain only", editKit ? (Action<int>)(step => {
                        editingTeam = selectedTeam;
                        editingCaptain = captain;
                        teamNameError = null;
                        teamPanel.Root.SetActive(false);
                    }) : null);
                    teamPanel.Add("Team colour", kitNames[team.colour], editKit ? (Action<int>)(step => {
                        if (TeamHost) { team.colour = (team.colour + step + kitNames.Length) % kitNames.Length; ChangeTeams(); }
                        else SendTeamChoice(2, selectedTeam * 2, captain.Substring(1));
                    }) : null, editKit && TeamHost);
                    if (!TeamHost && locals.Length > 1)
                        teamPanel.Add("Local driver", DriverLabel("H" + acting), step => {
                            guestDriverIndex = (guestDriverIndex + locals.Length + step) % locals.Length; teamViewDirty = true;
                        }, true);
                    for (int j = 0; j < 2; j++)
                    {
                        int seat = selectedTeam * 2 + j;
                        string member = grid.Driver(seat);
                        teamPanel.Add("Car #" + (seat + 1) + (member != null && member == captain ? "  ·  Captain" : ""), DriverLabel(member),
                            TeamHost ? (Action<int>)(step => PickSeat(seat, member)) : null);
                        if (!TeamHost && acting != null && member?.StartsWith("H") != true)
                        {
                            teamPanel.Add("Join car #" + (seat + 1), "Take seat", step => SendTeamChoice(0, seat, acting));
                            if (editKit && captain != null) teamPanel.Add("Choose teammate", "Car #" + (seat + 1), step => PickSeat(seat, member));
                        }
                    }
                }
                help = help ?? grid.StartIssue(connectedTeamDrivers);
            }
            teamPanel.Add(driverPicker >= 0 ? "Back to team" : "Done", "", step => {
                if (driverPicker >= 0) BackToTeam(); else CloseTeamSetup();
            });
            teamPanel.End(help);
        }

        private void PickSeat(int seat, string member)
        {
            driverPicker = seat; driverPage = 0; teamPickingHuman = TeamHost && member?.StartsWith("H") == true;
            teamPanel.First(); teamViewDirty = true;
        }
        private void BackToTeam() { driverPicker = -1; teamPanel.First(); teamViewDirty = true; }

        private void DrawSeatChoices(ChampionshipTeams grid, string captain)
        {
            int seat = driverPicker;
            string member = grid.Driver(seat);
            bool human = member?.StartsWith("H") == true;
            teamPanel.Add("Car #" + (seat + 1), DriverLabel(member), null);
            if (TeamHost)
                teamPanel.Add("Driver list", teamPickingHuman ? "Human drivers" : "AI drivers",
                    step => { teamPickingHuman = !teamPickingHuman; driverPage = 0; teamViewDirty = true; }, true);
            Action<string, int> assign = (id, action) => {
                if (TeamHost)
                {
                    if (id == null || id == ChampionshipTeams.OpenHuman) grid.SetDriver(seat, id);
                    else { if (member == ChampionshipTeams.OpenHuman) grid.SetDriver(seat, null); grid.Assign(seat, id); }
                    ChangeTeams();
                }
                else SendTeamChoice(action, seat, captain.Substring(1), action == 5 ? id : null);
                BackToTeam();
            };
            teamPanel.Add("Reserve for a friend", "Human seat", human ? null : (Action<int>)(step => assign(ChampionshipTeams.OpenHuman, 4)));
            teamPanel.Add("Auto-pick teammate", "AI driver", human ? null : (Action<int>)(step => assign(null, 3)));
            var ids = teamPickingHuman ? TeamHumans() : menuAi.Select(p => p.Id)
                .Where(id => TeamHost || grid.Find(id) < 0 || member == id).ToArray();
            const int pageSize = 6;
            int pages = Math.Max(1, (ids.Length + pageSize - 1) / pageSize);
            driverPage = Math.Min(driverPage, pages - 1);
            for (int i = driverPage * pageSize; i < Math.Min(ids.Length, (driverPage + 1) * pageSize); i++)
            {
                string id = ids[i]; int assigned = grid.Find(id);
                teamPanel.Add(DriverLabel(id), assigned >= 0 ? "Team " + (assigned / 2 + 1) : "",
                    human && !teamPickingHuman ? null : (Action<int>)(step => assign(id, 5)));
            }
            if (pages > 1) teamPanel.Add("Page", (driverPage + 1) + " / " + pages, step => {
                driverPage = (driverPage + step + pages) % pages; teamViewDirty = true;
            }, true);
        }

        private int preferenceTeam = -1;
        private string preferenceOriginal;

        // Apply once per captaincy. A simultaneous guest edit can supersede a draft
        // revision, so retry on the next confirmed view only while the name is unchanged.
        private void ApplyPreferredTeam(ChampionshipTeams grid)
        {
            if (preferredTeamName.Length == 0) return;
            var player = LocalPlayerManager.States[0];
            string driver = player == null ? null : "H" + TeamId(player.RacingTeamID);
            int seat = grid == null || driver == null ? -1 : grid.Find(driver);
            if (seat < 0 || grid.Captain(seat / 2) != driver) { preferenceTeam = -1; return; }
            int team = seat / 2;
            if (team != preferenceTeam)
            {
                preferenceTeam = team;
                preferenceOriginal = grid.teams[team].name;
            }
            if (preferenceOriginal == null) return;
            string name = grid.PreferredName(team, preferredTeamName);
            if (grid.teams[team].name != preferenceOriginal || grid.teams[team].name == name)
            {
                preferenceOriginal = null;
                return;
            }
            if (TeamHost)
            {
                if (grid.Rename(team, name, true, new[] { driver }))
                {
                    preferenceOriginal = null;
                    privateLobbyDirty = teamViewDirty = true;
                }
            }
            else SendTeamChoice(6, seat, driver.Substring(1), name, true);
        }

        private const string TeamNameField = "CSE team name";
        private int editingTeam = -1;
        private string editingCaptain, teamNameError;

        private static string[] LocalTeamDrivers() => LocalPlayerManager.States
            .Where(s => s != null && s.Mode == LocalPlayerMode.Joined)
            .Select(s => TeamId(s.RacingTeamID)).ToArray();

        private void DrawTeamNameEditor()
        {
            var grid = TeamHost ? teamDraft : guestTeams;
            if (grid == null || editingTeam >= grid.count || grid.Captain(editingTeam) != editingCaptain ||
                (onlineAttached && !grid.CanEditKit(editingTeam, TeamHost, LocalTeamDrivers().Select(id => "H" + id))))
            {
                teamMenuError = "The roster changed. Select your team again.";
                keyGridOpen = false;
            }
            else
            {
                if (!keyGridOpen) OpenKeyGrid(TeamNameField, grid.teams[editingTeam].name, ChampionshipTeams.NameLimit);
                DrawNameKeyboard(null);
            }
            if (keyGridOpen) return;
            editingTeam = -1;
            teamPanel.Root.SetActive(true);
            teamViewDirty = true;
        }

        private bool SaveTeamName()
        {
            var grid = TeamHost ? teamDraft : guestTeams;
            string name = keyDraft.Trim();
            teamNameError = grid.NameError(editingTeam, name);
            if (teamNameError != null) return false;
            if (grid.teams[editingTeam].name == name) return true;
            if (!TeamHost) SendTeamChoice(6, editingTeam * 2, editingCaptain.Substring(1), name);
            else
            {
                var owners = onlineAttached ? LocalTeamDrivers().Select(id => "H" + id) : new[] { editingCaptain };
                if (!grid.Rename(editingTeam, name, true, owners)) return false;
                ChangeTeams();
            }
            return true;
        }

        private void SendTeamChoice(int action,int seat,string driver,string value=null,bool automatic=false)
        {
            NetworkClient.Send(new PrivateTeamChoice{primary=TeamId(LocalPlayerManager.States[0].RacingTeamID),driver=driver,
                room=liveConfiguration.roomId,revision=privateLobbyViewSequence,seat=seat,action=action,value=value});
            if (automatic) return;
            teamMenuError="Requested. The confirmed roster appears here.";
            teamRequestUntil=clock.Elapsed.TotalSeconds+5; teamViewDirty=true;
        }
    }
}
