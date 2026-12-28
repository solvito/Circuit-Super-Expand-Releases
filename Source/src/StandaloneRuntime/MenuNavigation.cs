using System.Collections.Generic;
using CircuitSuperstars;
using FireUI;
using FireUI.Localization;
using UnityEngine;
using ActionType = FireUI.InputEventType;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public sealed partial class StandalonePlugin
    {
        // Feed FireUI's existing held/repeat/release state, after its transition,
        // per-player and input ownership checks. Never call a button callback directly.
        private static RaceUI raceView;
        private static void TrackRaceMenu(RaceUI __instance) => raceView = __instance;
        private static bool DrivingView => raceView && raceView.isActiveAndEnabled && raceView.IsSelected
            && GameStateManager.Instance && GameStateManager.Instance.GameState == GameState.Racing;

        private void UpdateMenuCursor()
        {
            if (Application.isBatchMode || context == null || context.privateHeadlessClient || IsPrivateLiveServer
                || workerPrefs != null || !Application.isFocused || !GameStateManager.Instance) return;
            bool visible = seasonPrompt.HasValue || !DrivingView;
            RefreshLocalDifficulty();
            if (visible && Cursor.lockState != CursorLockMode.None) Cursor.lockState = CursorLockMode.None;
            if (Cursor.visible != visible) Cursor.visible = visible;
        }

        private static ActionType pointerAction;
        private static FireUIRootInputReceiver middlePress;
        private static bool middleScrolled;
        private static float pointerAxis;
        private static int pointerFrame = -1;
        private static FireUIRootInputReceiver pointerRoot;
        private static readonly List<FireUISelector> selectors = new List<FireUISelector>();
        private static readonly List<FireUIInputLegendItem> legends = new List<FireUIInputLegendItem>();

        private static bool PointerOver(Component item, Vector2 point)
        {
            if (!(item.transform is RectTransform rect) || !VisibleDayRow(rect)) return false;
            var canvas = rect.GetComponentInParent<Canvas>();
            if (!canvas || !canvas.isActiveAndEnabled) return false;
            var camera = canvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : canvas.worldCamera;
            if (!RectTransformUtility.RectangleContainsScreenPoint(rect, point, camera)) return false;
            var clip = rect.GetComponentInParent<UnityEngine.UI.RectMask2D>();
            return !clip || RectTransformUtility.RectangleContainsScreenPoint(clip.rectTransform, point, camera);
        }

        private static void ReadNativePointer(FireUIRootInputReceiver root)
        {
            pointerRoot = root;
            pointerFrame = Time.frameCount;
            pointerAction = ActionType.None;
            pointerAxis = 0;
            Vector2 point = Input.mousePosition;
            if (Input.GetMouseButtonDown(1)) { pointerAction = DrivingView ? ActionType.Options : ActionType.Back; return; }
            if (instance.ContinueDifficultyDrag(root, point)) return;
            // The wheel also works on screens with no clickable rows (carousels,
            // prompts). A wheel click confirms, holding it while scrolling moves sideways.
            if (Input.GetMouseButtonDown(2)) { middlePress = root; middleScrolled = false; }
            if (Input.GetMouseButtonUp(2) && middlePress == root)
            {
                middlePress = null;
                if (!middleScrolled) pointerAction = ActionType.Enter;
                return;
            }
            float wheel = Input.mouseScrollDelta.y;
            if (wheel != 0)
            {
                if (Input.GetMouseButton(2)) middleScrolled = true;
                pointerAction = Input.GetMouseButton(2) || Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift)
                    ? ActionType.PrimaryHorizontal : ActionType.PrimaryVertical;
                pointerAxis = Mathf.Sign(wheel);
                return;
            }
            if (!Input.GetMouseButtonDown(0)) return;
            root.GetComponentsInChildren(false, legends);
            foreach (var legend in legends)
            {
                if (!legend.isActiveAndEnabled || !PointerOver(legend, point)) continue;
                var icon = legend.GetComponentInChildren<FireUIInputIcon>();
                if (!icon || icon.inputTypes == null || icon.inputTypes.Count != 1) continue;
                pointerAction = icon.inputTypes[0];
                pointerAxis = 1;
                return;
            }
            root.GetComponentsInChildren(false, selectors);
            for (int i = selectors.Count - 1; i >= 0; i--)
            {
                var selector = selectors[i];
                if (!selector.isActiveAndEnabled || !selector.IsSelected || selector.SelectedElement == null) continue;
                foreach (var row in selector.GetComponentsInChildren<MonoBehaviour>())
                {
                    if (!(row is FireUIButton) && !(row is FireUIChooser)) continue;
                    var element = (IFireUIElement)row;
                    if (!row.isActiveAndEnabled || !element.IsAvailable || row.GetComponentInParent<FireUISelector>() != selector
                        || !PointerOver(row, point)) continue;
                    // These two injected rows already handle mouse down in their own Update.
                    if (row == instance.teamOptionsButton || instance.dayButtons.Exists(x => x.button == row)) return;
                    if (!ReferenceEquals(selector.SelectedElement, element)) SelectNativeRow(selector, element);
                    if (row is FireUIChooser chooser && instance.BeginDifficultyDrag(root, chooser, point)) return;
                    if (row is FireUIButton button) pointerAction = button.activationEvent;
                    else
                    {
                        pointerAction = ActionType.PrimaryHorizontal;
                        var rect = (RectTransform)row.transform;
                        var canvas = rect.GetComponentInParent<Canvas>();
                        var camera = canvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : canvas.worldCamera;
                        RectTransformUtility.ScreenPointToLocalPointInRectangle(rect, point, camera, out var local);
                        pointerAxis = local.x < rect.rect.center.x ? -1 : 1;
                    }
                    return;
                }
            }
        }

        private static void NativeMenuAxis(FireUIRootInputReceiver __instance, int playerNumber, ActionType type, ref float newValue)
        {
            if (playerNumber != 1 || !Application.isFocused || instance == null) return;
            if (type == ActionType.PrimaryHorizontal) ReadNativePointer(__instance);
            if (newValue != 0) return;
            if (pointerFrame == Time.frameCount && pointerRoot == __instance && type == pointerAction) newValue = pointerAxis;
            else if (type == ActionType.PrimaryHorizontal)
                newValue = Input.GetKey(KeyCode.LeftArrow) ? -1 : Input.GetKey(KeyCode.RightArrow) ? 1 : 0;
            else if (type == ActionType.PrimaryVertical)
                newValue = Input.GetKey(KeyCode.UpArrow) ? 1 : Input.GetKey(KeyCode.DownArrow) ? -1 : 0;
        }

        private static void NativeMenuButton(FireUIRootInputReceiver __instance, int playerNumber, ActionType type, ref bool newValue)
        {
            if (playerNumber != 1 || !Application.isFocused || instance == null || newValue) return;
            newValue = (pointerFrame == Time.frameCount && pointerRoot == __instance && type == pointerAction)
                || (type == ActionType.Enter && (Input.GetKey(KeyCode.Return) || Input.GetKey(KeyCode.KeypadEnter)))
                || (Input.GetKeyDown(KeyCode.Escape) && type == (DrivingView ? ActionType.Options : ActionType.Back));
        }

        private static Rewired.Player MenuPlayer => Rewired.ReInput.isReady ? Rewired.ReInput.players.GetPlayer("Player 1") : null;

        // Build the focus order from the controls actually drawn, including optional
        // lobby settings. Only a repaint publishes a complete list.
        private readonly MenuFocus onlineStops = new MenuFocus();
        private int onlineMoveFrame = -1;
        private int onlineScrollPanel;
        private bool onlineRebuilding;
        private void RegisterStop(int index, bool choice = false)
        {
            if (!onlineRebuilding || !GUI.enabled || index < 0) return;
            onlineStops.Add(index, choice);
        }

        private bool OnHostPage => onlinePage == OnlinePage.Host && !seasonPicker && !onlineConfirmLeave && !onlineSteamInviteOpen && !OnlineRoomActive();

        private void MoveOnlineSelection(int delta, bool tab = false)
        {
            if (!onlineStops.Ready || OnlineBusy) return;
            onlineSelection = OnHostPage && !tab ? hostOptions.MoveRow(onlineStops, onlineSelection, delta)
                : onlineStops.Move(onlineSelection, delta);
            onlineClearFocus = true;
            onlineMoveFrame = Time.frameCount;
        }

        private void OnlineHorizontal(int delta)
        {
            if (!onlineConfirmLeave && !onlineSteamInviteOpen && roomAuthenticator?.Watch != null)
            {
                roomAuthenticator.Watch.Cycle(delta);
                return;
            }
            if (OnHostPage && onlineSelection <= OnlineHostOptions.PublicRoom)
            {
                onlineSelection = hostOptions.Adjust(onlineSelection, delta);
                onlineMoveFrame = Time.frameCount;
                onlineClearFocus = true;
                OnlineError = null;
            }
            else if (!onlineConfirmLeave && !onlineSteamInviteOpen && onlineStops.AdjustsValue(onlineSelection))
                privateLobbyDirection = delta;
            else MoveOnlineSelection(delta);
        }

        private bool PointerInsideOnlinePanel()
        {
            // BeginScrollView transforms mousePosition even outside its clipping area.
            // onlinePreviousPointer was recorded in menu coordinates before scrolling.
            if (onlineScrollPanel == 1) return new Rect(372,295,366,237).Contains(onlinePreviousPointer);
            if (onlineScrollPanel == 2) return new Rect(792,252,410,280).Contains(onlinePreviousPointer);
            return true;
        }

        private void RevealOnlineRow(Rect rect)
        {
            if (onlineScrollPanel == 0 || onlineMoveFrame != Time.frameCount || !onlineRebuilding) return;
            bool tracks = onlineScrollPanel == 1;
            var scroll = tracks ? privateLobbyTracksScroll : privateLobbySettingsScroll;
            scroll.y = MenuFocus.Reveal(scroll.y, rect.y, rect.yMax, tracks ? 237 : 280);
            if (tracks) privateLobbyTracksScroll = scroll;
            else privateLobbySettingsScroll = scroll;
        }
    }
}
