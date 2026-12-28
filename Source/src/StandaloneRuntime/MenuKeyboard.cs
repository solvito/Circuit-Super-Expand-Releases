using CircuitSuperstars;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public sealed partial class StandalonePlugin
    {
        private bool keyGridOpen, keyUpper, keyFocus;
        private string keyTarget, keyDraft;
        private int keyLimit, keyIndex, keyFrame;
        private Vector2 keyPointer;
        private const string Symbols = "1234567890qwertyuiopasdfghjkl-zxcvbnm._:/+=@!?#,'~";
        private static readonly string[] Commands = { "Shift", "Space", "Delete", "Clear", "Paste", "Cancel", "Done" };

        private void OpenKeyGrid(string target, string value, int limit)
        {
            keyTarget = target;
            keyDraft = value ?? "";
            keyLimit = limit;
            keyIndex = 56;
            keyFrame = Time.frameCount;
            keyUpper = false;
            keyGridOpen = keyFocus = true;
            keyPointer = Input.mousePosition;
            GUI.FocusControl(null);
        }

        private void PressGridKey(int index, LocalPlayerState player)
        {
            if (index != 56) racerNameError = teamNameError = null;
            if (index < 50) keyDraft += GridLetter(index);
            else switch (index)
            {
                case 50: keyUpper = !keyUpper; break;
                case 51: keyDraft += " "; break;
                case 52:
                    if (keyDraft.Length > 0)
                    {
                        int end = keyDraft.Length - 1;
                        if (end > 0 && char.IsSurrogatePair(keyDraft,end-1)) end--;
                        keyDraft = keyDraft.Substring(0,end);
                    }
                    break;
                case 53: keyDraft = ""; break;
                case 54: keyDraft = (GUIUtility.systemCopyBuffer ?? "").Trim(); break;
                case 55: case 56:
                    if (index == 56)
                    {
                        switch (keyTarget)
                        {
                            case PreferredTeamField:
                                if (!SavePreferredTeam()) return;
                                break;
                            case TeamNameField:
                                if (!SaveTeamName()) return;
                                break;
                            case RacerNameField:
                                racerNameDraft = keyDraft;
                                if (!SaveRacerName(player)) return;
                                break;
                            case "CSE private address": onlineLanAddress = keyDraft; break;
                            case "CSE private port": onlineHostPort = keyDraft; break;
                            default: onlineJoinCode = keyDraft.Trim(); break;
                        }
                    }
                    keyGridOpen = editingRacerName = false;
                    onlineClearFocus = true;
                    GUI.FocusControl(null);
                    HoldMenuClose();
                    return;
            }
            if (keyDraft.Length > keyLimit) keyDraft = keyDraft.Substring(0,keyLimit);
            keyFocus = true;
        }

        private string GridLetter(int index)
        {
            char c = Symbols[index];
            return (keyUpper ? char.ToUpperInvariant(c) : c).ToString();
        }

        private void DrawKeyGrid(LocalPlayerState player = null)
        {
            OnlinePanel(new Rect(210,62,860,526));
            bool team = keyTarget == TeamNameField;
            string title = keyTarget == PreferredTeamField ? "Online team name" : team ? "Rename team " + (editingTeam + 1) : keyTarget == RacerNameField ? "Edit racer name" : keyTarget == "CSE private address" ?
                "LAN address" : keyTarget == "CSE private port" ? "UDP port" : "Invitation code";
            PanelTitle(new Rect(240,78,800,46),title);
            int press = -1;
            bool moved = keyPointer != (Vector2)Input.mousePosition;
            if (Time.frameCount != keyFrame && Application.isFocused)
            {
                keyFrame = Time.frameCount;
                var pad = MenuPlayer;
                bool joystick = pad?.controllers.GetLastActiveController()?.type == Rewired.ControllerType.Joystick;
                if (Input.GetKeyDown(KeyCode.Escape) || Input.GetMouseButtonDown(1) || (joystick && pad.GetButtonDown("UICancel"))) press = 55;
                else if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter) || (joystick && pad.GetButtonDown("UISubmit"))) press = keyIndex;
                else if (Input.GetKeyDown(KeyCode.Tab)) keyIndex = (keyIndex + (Input.GetKey(KeyCode.LeftShift) ? 56 : 1)) % 57;
                else if (Input.GetKeyDown(KeyCode.UpArrow) || (joystick && pad.GetButtonDown("UIVertical"))) keyIndex = MenuFocus.GridMove(keyIndex,0,-1);
                else if (Input.GetKeyDown(KeyCode.DownArrow) || (joystick && pad.GetNegativeButtonDown("UIVertical"))) keyIndex = MenuFocus.GridMove(keyIndex,0,1);
                else if (Input.GetKeyDown(KeyCode.RightArrow) || (joystick && pad.GetButtonDown("UIHorizontal"))) keyIndex = MenuFocus.GridMove(keyIndex,1,0);
                else if (Input.GetKeyDown(KeyCode.LeftArrow) || (joystick && pad.GetNegativeButtonDown("UIHorizontal"))) keyIndex = MenuFocus.GridMove(keyIndex,-1,0);
            }
            var e = Event.current;
            if (e.type == EventType.KeyDown && (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter ||
                e.keyCode == KeyCode.Escape || e.keyCode == KeyCode.Tab || (e.keyCode >= KeyCode.UpArrow && e.keyCode <= KeyCode.LeftArrow))) e.Use();
            GUI.SetNextControlName("CSE keyboard");
            string before = keyDraft;
            keyDraft = GUI.TextField(new Rect(240,145,800,54),keyDraft,keyLimit,onlineCodeStyle);
            if (team && before != keyDraft) teamNameError = null;
            if (player != null && before != keyDraft) racerNameError = null;
            if (keyFocus && e.type == EventType.Repaint) { GUI.FocusControl("CSE keyboard"); keyFocus = false; }
            for (int i = 0; i < 57; i++)
            {
                var rect = i < 50 ? new Rect(240+i%10*80,215+i/10*55,74,49) : new Rect(240+(i-50)*115,500,109,50);
                if ((moved || e.type == EventType.MouseDown) && rect.Contains(e.mousePosition)) keyIndex = i;
                string label = i < 50 ? GridLetter(i) : i == 56 && (team || player != null) ? "Save" : Commands[i-50];
                if (GUI.Button(rect,label,i == keyIndex ? selectedKeyStyle : keyStyle)) press = i;
            }
            keyPointer = Input.mousePosition;
            string message = team ? teamNameError : player != null ? racerNameError : null;
            bool error = message != null;
            DrawMenuFooter(error ? message : keyTarget == PreferredTeamField ? "Clear and save for automatic names. Up to 32 letters, numbers, spaces or hyphens." : team ? "Use up to 32 letters, numbers, spaces or hyphens." : "Type or select keys. Choose Cancel to discard changes.",error);
            if (press >= 0) PressGridKey(press,player);
        }
    }
}
