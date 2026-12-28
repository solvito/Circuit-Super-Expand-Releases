using System;
using System.IO;
using CircuitSuperstars;
using FireUI;
using HarmonyLib;
using TMPro;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public sealed partial class StandalonePlugin
    {
        private const string RacerNameField = "CSE racer name";
        private bool editingRacerName, racerNameOwnsCursor, racerNamePreviousCursor;
        private string racerNameDraft, racerNameError;
        private int closeMenuFrame = -1;
        private CursorLockMode racerNameLock;
        private LocalPlayerJoinWidget racerNameWidget;
        private readonly Vector3[] racerNameCorners = new Vector3[4];

        private static string RacerNamePath => Path.Combine(context.profileDirectory, RacerNamePreference.FileName);

        private const string PreferredTeamField = "CSE preferred team";
        private static string TeamPreferencePath => Path.Combine(context.profileDirectory, "team-name.txt");
        private string preferredTeamName = "";
        private int profileSelection, profileFrame;

        private bool SavePreferredTeam()
        {
            try
            {
                NoLinks(TeamPreferencePath);
                RacerNamePreference.SaveTeam(TeamPreferencePath, keyDraft);
                preferredTeamName = keyDraft.Trim();
                return true;
            }
            catch (ArgumentException ex) { racerNameError = ex.Message; }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            { racerNameError = "Could not save your team name. Please try again."; }
            return false;
        }

        private void LoadRacerName()
        {
            if (context.mode != "local") return;
            try
            {
                NoLinks(TeamPreferencePath);
                preferredTeamName = RacerNamePreference.LoadTeam(TeamPreferencePath);
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is ArgumentException)
            { Logger.LogWarning("Could not load the saved team name. " + error.Message); }
            try
            {
                NoLinks(RacerNamePath);
                context.displayName = RacerNamePreference.Load(RacerNamePath, context.displayName);
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is ArgumentException)
            {
                Logger.LogWarning("Could not load the saved racer name. Using the launch name. " + error.Message);
            }
        }

        private static void InstallRacerNameMenu(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(LocalPlayerJoinWidget), "OnEnable"),
                postfix: new HarmonyMethod(typeof(StandalonePlugin), nameof(LocateRacerNameWidget)));
            FireUIRootInputReceiver.IgnoreInputPredicates.Add(() => instance != null && instance.BlocksRacerNameInput());
        }

        private static void LocateRacerNameWidget(LocalPlayerJoinWidget __instance)
        {
            if (__instance.playerNumber == 1) instance.racerNameWidget = __instance;
        }

        private void HoldMenuClose() => closeMenuFrame = Time.frameCount;

        private bool BlocksRacerNameInput()
        {
            if (editingRacerName) return true;
            if (closeMenuFrame < 0) return false;
            if (closeMenuFrame == Time.frameCount || Input.GetKey(KeyCode.Escape) || Input.GetKey(KeyCode.Return)
                || Input.GetKey(KeyCode.KeypadEnter) || MenuPlayer?.GetButton("UICancel") == true
                || MenuPlayer?.GetButton("UISubmit") == true) return true;
            closeMenuFrame = -1;
            return false;
        }

        private LocalPlayerState GetRacerNameMenuPlayer()
        {
            if (!IsVerifiedPrivateRuntime || context.mode != "local" || Application.isBatchMode
                || OnlineMenuVisible || onlineOwnsPresentation || onlineAttached) return null;
            var state = GameStateManager.Instance;
            if (state == null || state.IsTransitioning || state.GameState != GameState.FrontEndOffline) return null;
            var navigator = FrontEndNavigator.Instance;
            var stack = navigator != null ? navigator.stack : null;
            if (stack == null || stack.IsTransitioning || stack.StackView.Count != 1
                || !(stack.StackView[0] is MonoBehaviour top) || top.GetComponent<PlatformSetAtMainMenuRoot>() == null)
                return null;
            var overlay = stack.GetComponentInParent<FireUIOverlayStack>();
            if (overlay != null && (overlay.IsTransitioning || overlay.StackView.Count != 1)) return null;
            var player = LocalPlayerManager.States[0];
            return player != null && player.Mode == LocalPlayerMode.Joined && player.PlatformUserId == PlatformId ? player : null;
        }

        private void UpdateRacerNameCursor()
        {
            if (GetRacerNameMenuPlayer() == null)
            {
                ReleaseRacerNameMenu();
                return;
            }
            if (!racerNameOwnsCursor)
            {
                racerNamePreviousCursor = Cursor.visible;
                racerNameLock = Cursor.lockState;
                Cursor.lockState = CursorLockMode.None;
                racerNameOwnsCursor = true;
                Cursor.visible = true;
            }
        }

        private void ReleaseRacerNameMenu()
        {
            if (editingRacerName) keyGridOpen = false;
            editingRacerName = false;
            if (!racerNameOwnsCursor) return;
            Cursor.lockState = racerNameLock;
            Cursor.visible = racerNamePreviousCursor;
            racerNameOwnsCursor = false;
        }

        private bool RacerNameClicked(TMP_Text label)
        {
            if (label == null || !label.isActiveAndEnabled) return false;
            // Both name labels in the pinned main menu use a screen-space overlay canvas.
            label.rectTransform.GetWorldCorners(racerNameCorners);
            Vector3 bottomLeft = racerNameCorners[0], topRight = racerNameCorners[2];
            var hitArea = Rect.MinMaxRect(bottomLeft.x, Screen.height - topRight.y, topRight.x, Screen.height - bottomLeft.y);
            if (Event.current.type == EventType.Repaint && hitArea.Contains(Event.current.mousePosition))
                FillOnline(new Rect(hitArea.x, hitArea.yMax - 2, hitArea.width, 2), Color.white);
            return GUI.Button(hitArea, GUIContent.none, GUIStyle.none);
        }

        private bool DrawRacerNameMenu()
        {
            var player = GetRacerNameMenuPlayer();
            if (player == null) return false;
            if (!editingRacerName)
            {
                var badge = racerNameWidget != null ? racerNameWidget.playerNameDisplay : null;
                var garage = GarageDisplay.Instance;
                var card = garage != null ? garage.scoreCard : null;
                var scoreName = card != null && card.canvasGroup != null && card.canvasGroup.alpha > 0
                    ? card.displayNameText : null;
                bool shortcut = AccessoryKeys.ProfileShortcut(MenuPlayer);
                if (!shortcut && !RacerNameClicked(badge) && (scoreName == null || scoreName.text != player.GetDisplayName()
                    || !RacerNameClicked(scoreName))) return false;
                racerNameError = null;
                editingRacerName = true;
                profileSelection = 0;
                profileFrame = Time.frameCount;
            }
            DrawNameKeyboard(player);
            return true;
        }

        private void DrawNameKeyboard(LocalPlayerState player)
        {
            PrepareOnlineStyles();
            var matrix = GUI.matrix;
            int depth = GUI.depth;
            try
            {
                GUI.depth = -100;
                FillOnline(new Rect(0, 0, Screen.width, Screen.height), MenuPalette.Shade);
                float scale = Mathf.Min(Screen.width / 1280f, Screen.height / 720f);
                GUI.matrix = Matrix4x4.TRS(new Vector3((Screen.width - 1280 * scale) / 2,
                    (Screen.height - 720 * scale) / 2, 0), Quaternion.identity, new Vector3(scale, scale, 1));
                if (player != null && !keyGridOpen) DrawProfileChoices(player);
                else DrawKeyGrid(player);
            }
            finally { GUI.matrix = matrix; GUI.depth = depth; }
        }

        private void DrawProfileChoices(LocalPlayerState player)
        {
            OnlinePanel(new Rect(240, 180, 800, 360));
            PanelTitle(new Rect(260, 200, 760, 48), "Driver profile");
            int choice = -1;
            if (profileFrame != Time.frameCount && Application.isFocused)
            {
                profileFrame = Time.frameCount;
                var pad = MenuPlayer;
                if (Input.GetKeyDown(KeyCode.Escape) || Input.GetMouseButtonDown(1) || pad?.GetButtonDown("UICancel") == true) choice = 2;
                else if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter) || pad?.GetButtonDown("UISubmit") == true) choice = profileSelection;
                else if (Input.GetKeyDown(KeyCode.UpArrow) || pad?.GetButtonDown("UIVertical") == true) profileSelection = (profileSelection + 2) % 3;
                else if (Input.GetKeyDown(KeyCode.DownArrow) || Input.GetKeyDown(KeyCode.Tab) || pad?.GetNegativeButtonDown("UIVertical") == true) profileSelection = (profileSelection + 1) % 3;
            }
            string[] labels = { "Racer name   ·   " + player.GetDisplayName(),
                "Team name   ·   " + (preferredTeamName.Length == 0 ? "Automatic" : preferredTeamName), "Back" };
            for (int i = 0; i < labels.Length; i++)
                if (GUI.Button(new Rect(270, 265 + i * 83, 740, 66), labels[i], profileSelection == i ? selectedKeyStyle : keyStyle)) choice = i;
            DrawMenuFooter("Your team name is used when you captain a team online.");
            if (choice == 0) OpenKeyGrid(RacerNameField, player.GetDisplayName(), 64);
            if (choice == 1) OpenKeyGrid(PreferredTeamField, preferredTeamName, ChampionshipTeams.NameLimit);
            if (choice == 2) { editingRacerName = false; HoldMenuClose(); }
        }

        private bool SaveRacerName(LocalPlayerState player)
        {
            string name;
            try { name = RacerNamePreference.Normalize(racerNameDraft); }
            catch (ArgumentException) { racerNameError = RacerNamePreference.InvalidName; return false; }
            if (!PlayFabClientPlayers.playersByPlayFabID.TryGetValue(player.PlayFabID, out var cachedPlayer))
            { racerNameError = "Your local profile is unavailable. Try again after returning to the main menu."; return false; }
            try
            {
                NoLinks(RacerNamePath);
                RacerNamePreference.Save(RacerNamePath, name);
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
            {
                Logger.LogWarning("Could not save the racer name. " + error.Message);
                racerNameError = "Could not save your racer name. Please try again.";
                return false;
            }
            string previousName = player.GetDisplayName();
            context.displayName = cachedPlayer.displayName = name;
            player.SetDisplayName(name);
            var garage = GarageDisplay.Instance;
            if (garage != null)
            {
                var card = garage.scoreCard;
                if (card != null && card.displayNameText != null && card.displayNameText.text == previousName)
                    card.SetDriverInfo(player.RacingTeamID, name, Platforms.Current);
                if (garage.driverNameDisplay != null && garage.driverNameDisplay.text == previousName)
                    garage.driverNameDisplay.text = name;
            }
            return true;
        }
    }
}
