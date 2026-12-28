using System;
using System.Collections.Generic;
using System.Linq;
using CircuitSuperstars;
using FireUI;
using FireUI.Localization;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public sealed partial class StandalonePlugin
    {
        private string onlineSelectedTrackId, onlineJoinCode = "";
        private string onlineLanAddress = "", onlineHostPort = "39777";
        private bool onlineSteamInviteOpen, onlineSteamInvitePending;
        private int onlineSteamFirstRow, onlineInviteReturn;
        private JArray onlineSteamFriends;
        private bool onlineClearFocus, onlineTextFocused;
        private bool onlineConfirmLeave, onlineOwnsPresentation, onlinePreviousCursor;
        private CursorLockMode onlinePreviousLock;
        private CanvasGroup onlineNativeGroup;
        private bool onlineAddedGroup, onlinePreviousRaycasts, onlinePreviousInteractable;
        private float onlinePreviousAlpha;
        private int onlineSelection;
        private bool onlineSubmit;
        private double onlineCopiedUntil;
        private Font onlineFont;
        private Vector2 onlineDriverScroll;
        private Vector2 onlinePreviousPointer = new Vector2(-10000, -10000);
        private bool onlinePointerMoved;
        private GUIStyle onlineHeadingStyle, onlineBodyStyle, onlineMutedStyle;
        private GUIStyle onlineButtonStyle, onlineSelectedStyle, onlineCodeStyle;
        private GUIStyle onlineCompactButtonStyle, onlineCompactSelectedStyle;
        private readonly List<Texture2D> onlineOwnedTextures = new List<Texture2D>();

        private static bool PrivateOnlineMenuEnabled
        { get { return context != null && context.privateOnlineMenu && !Application.isBatchMode && instance != null; } }

        private static bool IsNativeOnlineEntry(ButtonLockContainer container)
        {
            // Pinned main-menu scene: label Online, GameObject MultiplayerButton.
            // Do not change availability/permissions on other game buttons.
            return PrivateOnlineMenuEnabled && container != null
                && container.gameObject.name == "MultiplayerButton"
                && container.GetComponent<OnlineMultiplayerButtonLock>() != null;
        }

        private static void InstallPrivateOnlineMenuPatches(Harmony harmony)
        {
            Patch(harmony, typeof(ButtonLockContainer), "CheckIsAvailable", nameof(PrivateOnlineEntryAvailable));
            Patch(harmony, typeof(ButtonLockContainer), "Button_OnPlayerActivateButtonStackOperation", nameof(ActivatePrivateOnlineEntry));
            Patch(harmony, typeof(FrontEndNavigator), "NavigateToOnlineMultiplayer", nameof(NavigatePrivateOnline));
            // Native Quit/return-to-main-menu does not pass through our room
            // Leave button. Observe it without replacing native race cleanup.
            Patch(harmony, typeof(RaceManager), "ClientQuitRace", nameof(ObserveNativePrivateExit));
            Patch(harmony, typeof(GameStateManager), "FlowToFrontEndOffline", nameof(ObserveNativePrivateExit));
            FireUIRootInputReceiver.IgnoreInputPredicates.Add(() => instance != null && instance.ShouldDrawPrivateOnlineMenu());
        }

        private static bool PrivateOnlineEntryAvailable(ButtonLockContainer __instance, ref LocText unavailableReason, ref bool __result)
        {
            if (!IsNativeOnlineEntry(__instance)) return true;
            unavailableReason = null;
            var tip = __instance.GetComponent<SetTipOnSelected>();
            if (tip != null) tip.TipOverride = LocText.NonLocalized("Browse public rooms, host a race or join with a code. Press F8 for Online.");
            __result = true;
            return false;
        }

        private static bool ActivatePrivateOnlineEntry(ButtonLockContainer __instance, ref FireUIStackOperation stackOperation)
        {
            if (!IsNativeOnlineEntry(__instance)) return true;
            // Native FireUIButton prepares a push of OnlineButtons(Explained),
            // then invokes this mutable-stack-operation event. Consume that
            // exact entry before any official lobby or matchmaking screen opens.
            stackOperation = FireUIStackOperation.None();
            instance.OpenOnlineMenu();
            return false;
        }

        private static bool NavigatePrivateOnline()
        {
            if (!PrivateOnlineMenuEnabled) return true;
            instance.OpenOnlineMenu();
            return false;
        }

        private bool ShouldDrawPrivateOnlineMenu()
        {
            if (!PrivateOnlineMenuEnabled || !OnlineMenuVisible || PrivateNativeDesignerVisible) return false;
            var state = GameStateManager.Instance;
            return state != null && !state.IsTransitioning
                && (state.GameState == GameState.FrontEndOffline || state.GameState == GameState.FrontEndDesignRaceScenario);
        }


        // Keep the native animated backdrop, car and driver. Only suppress the UI
        // canvas while this view owns input; restore it for native race setup.
        private void LateUpdate()
        {
            UpdateMenuCursor();
            UpdateVehicleLights();
            UpdateHornReleases();
            if (TelemetryEnabled) PrivateMantraGuestTrace.CapturePresentation();
            bool visible = ShouldDrawPrivateOnlineMenu();
            if (visible) ReleaseRacerNameMenu();
            if (visible && !onlineOwnsPresentation)
            {
                onlineOpenedFrame = Time.frameCount;
                onlineReady = false;
                onlinePreviousCursor = Cursor.visible;
                onlinePreviousLock = Cursor.lockState;
                var root = GameObject.Find("Main Menu UI Root");
                if (root != null)
                {
                    onlineNativeGroup = root.GetComponent<CanvasGroup>();
                    onlineAddedGroup = onlineNativeGroup == null;
                    if (onlineAddedGroup) onlineNativeGroup = root.AddComponent<CanvasGroup>();
                    onlinePreviousAlpha = onlineNativeGroup.alpha;
                    onlinePreviousRaycasts = onlineNativeGroup.blocksRaycasts;
                    onlinePreviousInteractable = onlineNativeGroup.interactable;
                }
                onlineOwnsPresentation = true;
            }
            if (visible)
            {
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
                if (onlineNativeGroup != null)
                {
                    onlineNativeGroup.alpha = 0;
                    onlineNativeGroup.blocksRaycasts = false;
                    onlineNativeGroup.interactable = false;
                }
                if (!TeamOwnsMenuInput && Application.isFocused && !OnlineBusy && !keyGridOpen && onlineReady && Time.frameCount != onlineOpenedFrame && Time.frameCount != closeMenuFrame)
                {
                    var player = MenuPlayer;
                    bool text = onlineTextFocused && !onlineClearFocus;
                    // When typing a room code, letters bound to menu actions must
                    // remain text. Explicit navigation keys still work.
                    if (text && player?.controllers.GetLastActiveController()?.type != Rewired.ControllerType.Joystick)
                        player = null;
                    if (Input.GetKeyDown(KeyCode.Escape) || player?.GetButtonDown("UICancel") == true || Input.GetMouseButtonDown(1)) OnlineBack();
                    else if (Input.GetKeyDown(KeyCode.Tab)) MoveOnlineSelection(Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift) ? -1 : 1, tab:true);
                    else if (Input.GetKeyDown(KeyCode.UpArrow) || player?.GetButtonDown("UIVertical") == true) MoveOnlineSelection(-1);
                    else if (Input.GetKeyDown(KeyCode.DownArrow) || player?.GetNegativeButtonDown("UIVertical") == true) MoveOnlineSelection(1);
                    else if (text && (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter))) MoveOnlineSelection(1);
                    else if ((!text && Input.GetKeyDown(KeyCode.RightArrow)) || (player?.GetButtonDown("UIHorizontal") == true && !Input.GetKey(KeyCode.RightArrow))) OnlineHorizontal(1);
                    else if ((!text && Input.GetKeyDown(KeyCode.LeftArrow)) || (player?.GetNegativeButtonDown("UIHorizontal") == true && !Input.GetKey(KeyCode.LeftArrow))) OnlineHorizontal(-1);
                    else if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter) || player?.GetButtonDown("UISubmit") == true) onlineSubmit = true;
                }
            }
            else
            {
                ReleaseOnlinePresentation();
                UpdateRacerNameCursor();
            }
        }

        private void ReleaseOnlinePresentation()
        {
            if (!onlineOwnsPresentation) return;
            if (onlineNativeGroup != null)
            {
                onlineNativeGroup.alpha = onlinePreviousAlpha;
                onlineNativeGroup.blocksRaycasts = onlinePreviousRaycasts;
                onlineNativeGroup.interactable = onlinePreviousInteractable;
                if (onlineAddedGroup) Destroy(onlineNativeGroup);
            }
            onlineNativeGroup = null;
            Cursor.lockState = onlinePreviousLock;
            Cursor.visible = onlinePreviousCursor;
            onlineOwnsPresentation = false;
            onlineReady = keyGridOpen = onlineTextFocused = false;
            onlineClearFocus = true;
            onlineSubmit = false;
        }

        private void OnDisable() { ReleaseDaylight(); ReleaseOnlinePresentation(); ReleaseRacerNameMenu(); }

        private bool OnlineRoomActive()
        {
            string state = (string)OnlineStatus?["state"];
            string role = (string)OnlineStatus?["role"];
            return (role == "host" || role == "join") && state != "idle" && state != "closed" && state != "failed";
        }

        private void OnlineBack()
        {
            if (OnlineBusy) return;
            HoldMenuClose();
            if (onlineConfirmLeave) onlineConfirmLeave = false;
            else if (onlineSteamInviteOpen)
            {
                onlineSteamInviteOpen = false;
                onlineSelection = onlineInviteReturn;
                onlineClearFocus = true;
                return;
            }
            else if (seasonPicker || seasonLoaded)
            {
                if (seasonLoaded) privateLobbyDirty=true;
                seasonPicker=seasonLoaded=false;
                seasonBoard=null;
                OnlineError=null;
            }
            else if (onlinePage != OnlinePage.Home && !OnlineRoomActive()) OpenOnlinePage(OnlinePage.Home);
            else CloseOnlineMenu();
            onlineSelection = 0;
            onlineClearFocus=true;
        }

        private bool onlineReady;
        private int onlineOpenedFrame;
        private void OnlineField(Rect rect, string name, ref string value, int limit, int index, bool multiline = false)
        {
            RegisterStop(index);
            bool click = Event.current.type == EventType.MouseDown && rect.Contains(Event.current.mousePosition);
            if (click && GUI.enabled)
            {
                onlineSelection = index;
                if (Event.current.clickCount > 1) { OpenKeyGrid(name,value,limit); Event.current.Use(); }
            }
            if (index == onlineSelection && GUI.enabled)
            {
                FillOnline(new Rect(rect.x,rect.yMax,rect.width,3), RoomAccent);
                if (onlineSubmit)
                {
                    onlineSubmit = false;
                    OpenKeyGrid(name, value, limit);
                }
            }
            GUI.SetNextControlName(name);
            value = multiline ? GUI.TextArea(rect,value,limit,onlineCodeStyle) : GUI.TextField(rect,value,limit,onlineCodeStyle);
            if (index == onlineSelection && onlineMoveFrame == Time.frameCount && Event.current.type == EventType.Repaint)
                GUI.FocusControl(name);
        }

        private bool DrawPrivateOnlineMenu()
        {
            if (difficultyCapture != 0 && (!difficultyDrag || !Application.isFocused || !Input.GetMouseButton(0)
                || Event.current.rawType == EventType.MouseUp || !ShouldDrawPrivateOnlineMenu()
                || onlineConfirmLeave || onlineSteamInviteOpen || OnlineBusy))
                EndDifficultyDrag();
            var manager = GameStateManager.Instance;
            if (PrivateOnlineMenuEnabled && manager != null && !manager.IsTransitioning
                && (manager.GameState == GameState.FrontEndOffline || manager.GameState == GameState.FrontEndDesignRaceScenario)
                && Event.current.type == EventType.KeyDown && Event.current.keyCode == KeyCode.F8)
            { OpenOnlineMenu(); Event.current.Use(); }
            if (!ShouldDrawPrivateOnlineMenu()) return false;
            PrepareOnlineStyles();
            var previousMatrix = GUI.matrix;
            var previousSkin = GUI.skin;
            var previousColor = GUI.color;
            var previousBackground = GUI.backgroundColor;
            var previousContent = GUI.contentColor;
            int previousDepth = GUI.depth;
            bool previousEnabled = GUI.enabled;
            try
            {
                GUI.depth = -100;
                GUI.skin = menuSkin;
                GUI.color = GUI.backgroundColor = GUI.contentColor = Color.white;
                float scale = Mathf.Min(Screen.width / 1280f, Screen.height / 720f);
                float width = Screen.width / scale, height = Screen.height / scale;
                GUI.matrix = Matrix4x4.TRS(new Vector3((width - 1280) * scale / 2, (height - 720) * scale / 2, 0),
                    Quaternion.identity, new Vector3(scale, scale, 1));
                // Native scene graphics remain visible behind this translucent view.
                FillOnline(new Rect(-width, -height, width * 3, height * 3), new Color(.025f, .025f, .10f, .12f));
                bool active = OnlineRoomActive();
                var e = Event.current;
                onlinePointerMoved = e.mousePosition != onlinePreviousPointer;
                onlinePreviousPointer = e.mousePosition;
                if (keyGridOpen) { DrawKeyGrid(); return true; }
                if (onlineClearFocus) { GUI.FocusControl(null); onlineClearFocus = false; }
                onlineTextFocused = (GUI.GetNameOfFocusedControl() ?? "").StartsWith("CSE private ", StringComparison.Ordinal);
                if (e.type == EventType.KeyDown && (e.keyCode == KeyCode.Escape || e.keyCode == KeyCode.Tab ||
                    e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter ||
                    e.keyCode == KeyCode.UpArrow || e.keyCode == KeyCode.DownArrow ||
                    (!onlineTextFocused && (e.keyCode == KeyCode.LeftArrow || e.keyCode == KeyCode.RightArrow)))) e.Use();
                onlineRebuilding = e.type == EventType.Repaint;
                if (onlineRebuilding) onlineStops.Clear();
                if (e.type == EventType.ScrollWheel && onlineReady && !OnlineBusy && !onlineTextFocused &&
                    (!active || onlineConfirmLeave) && !onlineSteamInviteOpen && e.delta.y != 0)
                {
                    MoveOnlineSelection(e.delta.y > 0 ? 1 : -1);
                    e.Use();
                }
                onlineTip = null;
                GUI.enabled = !OnlineBusy;
                // Only the front page owns focus, wheel input and the help strip.
                if (onlineConfirmLeave) DrawOnlineLeaveConfirmation();
                else if (onlineSteamInviteOpen && active) DrawSteamFriendInvite();
                else if (active)
                {
                    DrawOnlineHeading(true);
                    DrawOnlineRoom((string)OnlineStatus?["state"], (string)OnlineStatus?["role"]);
                    if (onlineTip == null && (string)OnlineStatus?["role"]=="host")
                        onlineTip = OnlineNetworkNotice();
                }
                else if (onlinePage==OnlinePage.SteamInvite) DrawAcceptedSteamInvite();
                else if (onlinePage==OnlinePage.Code) DrawOnlineJoin();
                else DrawOnlinePages();
                GUI.enabled = true;
                string error = OnlineError ?? (active ? (string)OnlineStatus?["error"] :
                    onlinePage==OnlinePage.Rooms ? onlineBrowserError : null);
                string busy = onlineLifecycle.Closing ? "Leaving the room and stopping its server…" :
                    onlineSteamInviteOpen ? (onlineSteamFriends==null ? "Checking Steam…" : "Sending invitation…") :
                    "Connecting. Please wait…";
                DrawMenuFooter(error ?? (OnlineBusy ? busy : onlineTip), !string.IsNullOrEmpty(error),
                    onlineSteamInviteOpen && onlineSelection < (onlineSteamFriends?.Count ?? 0) ? "Invite" : "Confirm");
                if (onlineRebuilding)
                {
                    onlineReady = onlineStops.Ready;
                    onlineSelection = onlineStops.Restore(onlineSelection);
                }
            }
            finally
            {
                onlineRebuilding = false; onlineScrollPanel = 0; onlineSubmit = false; privateLobbyDirection = 0;
                GUI.skin = previousSkin;
                GUI.matrix = previousMatrix; GUI.color = previousColor; GUI.depth = previousDepth;
                GUI.backgroundColor = previousBackground; GUI.enabled = previousEnabled;
                GUI.contentColor = previousContent;
            }
            return true;
        }

        private string OnlineNetworkNotice()
        {
            var plan = OnlineStatus?["networkPlan"] as JObject;
            if (plan==null) return "Preparing the room…";
            bool steam=(string)plan["mode"]=="steam";
            if ((string)OnlineStatus["visibility"]=="public")
            {
                if ((bool?)OnlineStatus["listed"]!=true)
                    return "Your public room is hidden while connecting or full.";
                return steam ? "Listed on Steam. Drivers with matching files can join without an invitation."
                             : "Listed on Local LAN. Drivers on this network can join without an invitation.";
            }
            return steam ? "Unlisted on Steam. Share your room code or invite a Steam friend."
                         : "Unlisted on Local LAN. Share your room code with drivers on this network.";
        }

        private void DrawAcceptedSteamInvite()
        {
            OnlinePanel(new Rect(290,187,700,258));
            PanelTitle(new Rect(308,199,664,42),"Steam invitation");
            RoomLine(new Rect(310,251,660,44),"Join the invited Steam room?",20,Color.white,center:true);
            if (OnlineButton(new Rect(310,315,660,46),"Join race",0)) OnlineJoin(pendingSteamJoin);
            if (OnlineButton(new Rect(310,365,660,46),"Back",1)) OnlineBack();
            onlineTip = "You need the same Expand version and circuits as the host.";
        }

        private void DrawOnlineJoin()
        {
            OnlinePanel(new Rect(274,110,732,418));
            PanelTitle(new Rect(294,122,692,44),"Join with code");
            RoomLine(new Rect(308,175,664,38),"Invitation code",19,Color.white);
            const int maxInvitationLength = 9000; // scripts/private_room_codes.py
            OnlineField(new Rect(294,216,692,126), "CSE private invitation", ref onlineJoinCode, maxInvitationLength, 3, true);
            if (string.IsNullOrEmpty(onlineJoinCode) && GUI.GetNameOfFocusedControl() != "CSE private invitation")
                GUI.Label(new Rect(308,222,660,32),"Paste invitation here…",onlineMutedStyle);
            if (OnlineButton(new Rect(294,359,692,44),"Paste from clipboard",0))
            {
                onlineJoinCode = (GUIUtility.systemCopyBuffer ?? "").Trim();
                if (onlineJoinCode.Length > maxInvitationLength) { onlineJoinCode = ""; OnlineError = "This invitation is too long. Ask your host to copy it again."; }
                onlineSelection = string.IsNullOrWhiteSpace(onlineJoinCode) ? 0 : 1; onlineClearFocus = true;
            }
            bool enabled = GUI.enabled;
            GUI.enabled = enabled && !string.IsNullOrWhiteSpace(onlineJoinCode);
            if (OnlineButton(new Rect(294,407,692,44),"Join race",1)) OnlineJoin(onlineJoinCode.Trim());
            GUI.enabled = enabled;
            if (OnlineButton(new Rect(294,455,692,44),"Back",2)) OnlineBack();
            onlineTip = "Paste the code shared by the host or double-click the field to open the keyboard.";
        }

        private void DrawOnlineRoom(string state, string role)
        {
            if(!onlineAttached)
            {
                OnlinePanel(new Rect(180,205,920,250));
                PanelTitle(new Rect(200,222,880,44),role=="host"?"Opening your room…":"Joining the host…");
                string detail=state=="firewall"?"Waiting for Windows firewall permission on the host PC.":
                    state=="starting"?"Starting the race server…":(string)OnlineStatus?["preparationDetail"]??"Checking the Expand version and installed circuits…";
                GUI.Label(new Rect(214,282,852,80),detail,onlineBodyStyle);
                if(OnlineButton(new Rect(200,380,880,48),"Cancel",0))OnlineBack();
                return;
            }
            if (roomAuthenticator?.Watch != null)
            {
                var watch = roomAuthenticator.Watch;
                watch.Draw(onlineBodyStyle.font);
                if (OnlineButton(new Rect(64,555,230,50),"Previous car",0)) watch.Cycle(-1);
                if (OnlineButton(new Rect(306,555,230,50),"Next car",1)) watch.Cycle(1);
                if (OnlineButton(new Rect(548,555,245,50),watch.Overview ? "Follow car" : "Track map",2)) watch.ToggleView();
                if (OnlineButton(new Rect(980,555,236,50),"Leave room",3))
                { onlineConfirmLeave = true; onlineSelection = 0; }
                onlineTip = roomAuthenticator.WaitingForTeamSetup ?
                    "No team seat available yet. Use left or right to switch cars." :
                    watch.Returning ? "AI is driving your car. Watch for the takeover countdown or the next grid." :
                    "Switch cars with left or right. Watch for a takeover countdown or the next grid.";
                return;
            }
            if(context.privateNativeSetup){DrawPrivateUnifiedLobby(state,role);return;}
            var players = OnlineStatus?["players"] as JArray ?? new JArray();
            RoomLine(new Rect(92,132,488,40),"Drivers   "+players.Count+" / 2",18,Color.white);
            OnlinePanel(new Rect(64, 200, 590, 350));
            PanelTitle(new Rect(84,210,550,40),"Drivers");
            onlineDriverScroll = GUI.BeginScrollView(new Rect(84, 264, 550, 266), onlineDriverScroll,
                new Rect(0, 0, 520, Mathf.Max(266, players.Count * 52)));
            for (int i = 0; i < players.Count; i++)
            {
                // Status contains opaque player IDs, never display these as names.
                bool self = false;
                if (onlineAttached)
                {
                    var team = LocalPlayerManager.States[0].RacingTeamID.value;
                    self = (string)players[i] == PrivatePlayerId.Encode(team.front, team.back);
                }
                string name = self ? context.displayName + " (You)" : "Driver " + (i + 1);
                FillOnline(new Rect(0, i * 52, 516, 44), new Color(1, 1, 1, .09f));
                RoomLine(new Rect(12,i*52+4,232,36),name,19,Color.white);
                RoomLine(new Rect(248,i*52+4,255,36),
                    (string)OnlineStatus?["driverVersions"]?[(string)players[i]]??"Checking…",16,RoomAccent);
            }
            if (players.Count == 0) GUI.Label(new Rect(12, 8, 480, 60), "Connecting to the room…", onlineMutedStyle);
            GUI.EndScrollView();
            OnlinePanel(new Rect(674, 200, 542, 200));
            PanelTitle(new Rect(696,210,498,40),role == "host" ? "Invite friends" : "Room status");
            GUI.Label(new Rect(696, 258, 490, 42), role == "host" ? "Share your invitation to join this room." : "The host will open race setup.", onlineBodyStyle);
            bool enabled = GUI.enabled;
            if (role == "host")
            {
                GUI.enabled = enabled && !string.IsNullOrEmpty(OnlineInvitation);
                if (OnlineButton(new Rect(696, 306, 498, 44), clock.Elapsed.TotalSeconds < onlineCopiedUntil ? "Invitation copied" : "Copy invitation", 0))
                { OnlineCopyInvitation(); onlineCopiedUntil = clock.Elapsed.TotalSeconds + 2; }
            }
            GUI.enabled = enabled;
            string progress = state == "preparing" ? ((string)OnlineStatus?["preparationDetail"] ?? "Preparing server files…")
                : state == "firewall" ? "Checking Windows firewall access…"
                : state == "starting" ? "Starting the private server…"
                : state == "ready" ? "Room connected" : state == "waiting" ? "Connecting your player to the server…" : "Connecting…";
            GUI.Label(new Rect(696, 354, 490, 46), progress, onlineMutedStyle);
            OnlinePanel(new Rect(674, 416, 542, 134));
            PanelTitle(new Rect(696,422,498,40),"Race setup");
            if (role == "host")
            {
                GUI.enabled = enabled && ((bool?)OnlineStatus?["canStartRace"] ?? false);
                if (OnlineButton(new Rect(696, 478, 498, 48), "Race setup", 1)) OnlineStartRace();
            }
            else GUI.Label(new Rect(696, 470, 490, 70), "Waiting for the host. Car selection and Ready follow race setup.", onlineBodyStyle);
            GUI.enabled = enabled;
            if (OnlineButton(new Rect(64, 564, 240, 44), "Leave room", role == "host" ? 2 : 0))
            { onlineConfirmLeave = true; onlineSelection = 0; }
            onlineTip = OnlineNetworkNotice();
        }

        private void DrawOnlineLeaveConfirmation()
        {
            GUI.enabled = !OnlineBusy;
            FillOnline(new Rect(-1280,-720,3840,2160),MenuPalette.Shade);
            OnlinePanel(new Rect(330,198,620,244));
            PanelTitle(new Rect(350,208,580,44),"Leave this room?");
            onlineTip = "Choose Stay in room to return to the lobby.";
            RoomLine(new Rect(350,266,580,36),(string)OnlineStatus?["role"] == "host" ?
                "Leaving closes the room for all drivers." : "You will disconnect from this room.",18,Color.white,center:true);
            if (OnlineButton(new Rect(350,316,580,46),"Stay in room",0,true)) OnlineBack();
            if (OnlineButton(new Rect(350,366,580,46),"Leave room",1,true))
            { onlineConfirmLeave = false; onlineSelection = 0; OnlineLeaveRoom(); }
        }

        private void OpenSteamFriendInvite()
        {
            if (!onlineSteamInviteOpen) onlineInviteReturn = onlineSelection;
            onlineSteamInviteOpen=true;
            onlineSteamInvitePending=false;
            onlineSteamFriends=null;
            onlineSteamFirstRow=0;
            onlineSelection=0;
            OnlineError=null;
            QueueOnline("steam-friends",new JObject());
        }

        private void DrawSteamFriendInvite()
        {
            const int visible = MenuFocus.InviteRows, rowHeight = 40;
            int count = onlineSteamFriends?.Count ?? 0;
            GUI.enabled = !OnlineBusy;
            float height = 134 + Mathf.Clamp(count,2,visible)*rowHeight;
            float top = 319 - height*.5f;
            OnlinePanel(new Rect(280,top,720,height));
            PanelTitle(new Rect(300,top+8,680,42),"Invite a Steam friend");
            if (count == 0)
            {
                string message = onlineSteamFriends != null ? "No Steam friends online." :
                    OnlineBusy ? "Checking Steam…" : "Could not load friends.";
                RoomLine(new Rect(300,top+60,680,72),message,19,Color.white,center:true);
            }
            else
            {
                RoomLine(new Rect(842,top+8,128,42),count+" online",16,MenuPalette.Muted,right:true);
                var list = new Rect(300,top+60,680,Mathf.Min(count,visible) * rowHeight);
                if (count > visible)
                {
                    if (onlineMoveFrame == Time.frameCount)
                        onlineSteamFirstRow = MenuFocus.InviteTop(onlineSteamFirstRow,onlineSelection,count);

                    var e = Event.current;
                    if (GUI.enabled && e.type == EventType.ScrollWheel && list.Contains(e.mousePosition) && e.delta.y != 0)
                    {
                        if (GUIUtility.hotControl == 0)
                        {
                            int step = Mathf.CeilToInt(Mathf.Abs(e.delta.y));
                            onlineSteamFirstRow = Mathf.Clamp(onlineSteamFirstRow + (e.delta.y>0 ? step : -step),0,count-visible);
                        }
                        e.Use();
                    }
                    onlineSteamFirstRow = Mathf.RoundToInt(GUI.VerticalScrollbar(
                        new Rect(list.xMax-14,list.y,14,list.height),onlineSteamFirstRow,visible,0,count));
                    // Keep Enter/A on a visible friend after wheel or scrollbar movement.
                    if (onlineSelection < count)
                        onlineSelection = Mathf.Clamp(onlineSelection, onlineSteamFirstRow, onlineSteamFirstRow+visible-1);
                }

                for (int i = 0; i < count; i++)
                {
                    int row = i - onlineSteamFirstRow;
                    if (row < 0 || row >= visible)
                    {
                        RegisterStop(i); // Arrow and controller navigation can reach the next page.
                        continue;
                    }
                    var rect = new Rect(list.x,list.y + row*rowHeight,count > visible ? list.width-24 : list.width,rowHeight-3);
                    var friend = onlineSteamFriends[i];
                    if (OnlineButton(rect,(string)friend["name"],i,modal:true))
                    {
                        OnlineError = null;
                        onlineSteamInvitePending = false;
                        QueueOnline("steam-invite",new JObject { ["steamId"]=(string)friend["steamId"] });
                    }
                }
            }

            GUI.enabled = !OnlineBusy;
            float actions = top + height - 56;
            FillOnline(new Rect(300,actions-10,680,1.5f),MenuPalette.Rule);
            if (OnlineButton(new Rect(300,actions,190,42),"Refresh",count,true)) OpenSteamFriendInvite();
            if (OnlineButton(new Rect(790,actions,190,42),"Back",count+1,true)) OnlineBack();
            bool? sent = (bool?)OnlineStatus?["steamInviteResult"];
            onlineTip = count == 0 ? "Refresh to check who’s online." : !onlineSteamInvitePending ?
                "Select a friend to send an invitation." : sent == true ? "Invitation sent." :
                sent == false ? "Friend unavailable. Refresh the list." : "Sending invitation…";
        }

        private bool OnlineButton(Rect rect, string text, int index, bool modal = false, bool compact = false, bool choice = false)
        {
            bool enabled = GUI.enabled;
            GUI.enabled = enabled && !keyGridOpen && ((!onlineConfirmLeave && !onlineSteamInviteOpen) || modal);
            RegisterStop(index, choice);
            if (GUI.enabled && !difficultyDrag && PointerInsideOnlinePanel() && onlineMoveFrame != Time.frameCount && !onlineSubmit && privateLobbyDirection == 0 &&
                (onlinePointerMoved || Event.current.type == EventType.MouseDown) && rect.Contains(Event.current.mousePosition))
            {
                onlineSelection = index;
                if (onlineTextFocused) onlineClearFocus = true;
            }
            bool selected = GUI.enabled && index == onlineSelection;
            if (selected) RevealOnlineRow(rect);
            var style = selected ? (compact ? onlineCompactSelectedStyle : onlineSelectedStyle)
                : (compact ? onlineCompactButtonStyle : onlineButtonStyle);
            int size = compact ? 17 : 19;
            style.fontSize = size;
            var content = new GUIContent(text ?? "");
            float width = style.CalcSize(content).x;
            if (width > rect.width) style.fontSize = Mathf.Max(12,Mathf.FloorToInt(size*(rect.width-style.padding.horizontal) /
                (width-style.padding.horizontal)));
            bool pressed = GUI.Button(rect,content,style);
            bool submit = selected && onlineSubmit;
            if (pressed || submit) { onlineSubmit = false; onlineClearFocus = true; }
            GUI.enabled = enabled;
            return pressed || submit;
        }

        private static void FillOnline(Rect rect, Color color)
        {
            var old = GUI.color; GUI.color = color; GUI.DrawTexture(rect, Texture2D.whiteTexture); GUI.color = old;
        }

        private Texture2D OwnOnlineTexture(int width, int height)
        {
            // GUIStyle backgrounds are native references that scene unused-asset
            // cleanup does not reliably retain. This persistent view owns them.
            var texture = new Texture2D(width,height) { name="CSE private Online menu texture",
                hideFlags=HideFlags.HideAndDontSave };
            onlineOwnedTextures.Add(texture); return texture;
        }
        private void ReleaseOnlineTextures()
        {
            foreach(var texture in onlineOwnedTextures) if(texture!=null) Destroy(texture);
            onlineOwnedTextures.Clear();
            if (menuSkin) Destroy(menuSkin);
            menuSkin = null;
        }
        private void OnDestroy()
        { ReleaseHorns(); ReleaseOnlinePresentation(); ReleaseOnlineTextures(); if (menuFallback) Destroy(menuFallback); }
    }
}
