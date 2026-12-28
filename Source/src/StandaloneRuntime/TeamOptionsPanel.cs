using System;
using System.Collections.Generic;
using System.Linq;
using CircuitSuperstars;
using CircuitSuperstars.ScenarioSetupUi;
using FireUI;
using FireUI.Localization;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace CircuitSuperExpand.StandaloneRuntime
{
    // Reuse the shipped Free Race panel, TMP labels, arrows and selection states.
    // A separate canvas also works in private rooms while the native settings canvas is hidden.
    internal sealed class TeamOptionsPanel
    {
        private const float RowHeight = 40;
        private readonly RectTransform panel, rowSource;
        private readonly TMP_Text heading, notice;
        private readonly List<Row> rows = new List<Row>();
        private int count, focus;
        private Vector2 lastPointer;
        private readonly int openedFrame;
        private readonly Rewired.Player inputPlayer;
        private readonly FireUILegendIndicator[] settingsLegends;
        private readonly SetTipOnSelected tip;
        internal readonly GameObject Root;

        private sealed class Row
        {
            internal RectTransform rect;
            internal GameObject[] states;
            internal TMP_Text[] labels, values;
            internal Transform left, right;
            internal Action<int> action;
            internal bool cycles;
        }

        internal TeamOptionsPanel(NormalRaceScenarioDesigner designer, bool useSettingsCanvas, int player, bool daylight=false)
        {
            rowSource = (RectTransform)designer.numRacersToPadToChooser.transform;
            var sourcePanel = rowSource.parent.parent;
            Root = new GameObject(daylight?"Time of Day":"Championship team options", typeof(RectTransform));
            inputPlayer = LocalPlayerManager.GetStateForPlayerNumber(Mathf.Clamp(player, 1, LocalPlayerManager.States.Length))?.RewiredPlayer;
            if (useSettingsCanvas)
            {
                var rect = (RectTransform)Root.transform;
                rect.SetParent(sourcePanel.parent, false);
                rect.anchorMin = Vector2.zero; rect.anchorMax = Vector2.one;
                rect.offsetMin = rect.offsetMax = Vector2.zero;
                settingsLegends = designer.GetComponentsInChildren<FireUILegendIndicator>()
                    .Where(l => l.enabled && l.namedInputs != null).ToArray();
                var available = settingsLegends.SelectMany(l => l.namedInputs)
                    .Where(n => n.input == InputEventType.Enter || n.input == InputEventType.Back).ToArray();
                foreach (var legend in settingsLegends) legend.enabled = false;
                Root.AddComponent<FireUILegendIndicator>().namedInputs = available;
                tip = Root.AddComponent<SetTipOnSelected>();
                tip.TipOverride = LocText.NonLocalized(daylight?"Choose the start time and how daylight changes.":"Select a team or car to change its settings.");
                TipWidget.PushTip(tip);
            }
            else
            {
                var canvas = Root.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.sortingOrder = 2000;
                var scaler = Root.AddComponent<CanvasScaler>();
                scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                scaler.referenceResolution = new Vector2(1600, 900);
                scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.Expand;
                var shade = Rect("Dim background", Root.transform);
                shade.anchorMin = Vector2.zero; shade.anchorMax = Vector2.one;
                shade.offsetMin = shade.offsetMax = Vector2.zero;
                var image = shade.gameObject.AddComponent<Image>();
                image.color = MenuPalette.Shade;
                image.raycastTarget = false;
            }
            panel = Rect("Team settings", Root.transform);
            panel.anchorMin = panel.anchorMax = new Vector2(.5f, .5f);
            var back = (RectTransform)Object.Instantiate(sourcePanel.Find("Translucent Background"), panel, false);
            back.anchorMin = Vector2.zero; back.anchorMax = Vector2.one;
            back.offsetMin = back.offsetMax = Vector2.zero;
            back.gameObject.SetActive(true);
            heading = CopyTitle(sourcePanel);
            Place(heading.rectTransform, 16, 46);
            var divider = (RectTransform)Object.Instantiate(sourcePanel.Find("Divider"), panel, false);
            Place(divider, 66, 2);
            notice = CopyTitle(sourcePanel);
            notice.enableAutoSizing = true;
            notice.fontSizeMax = heading.fontSize * .74f;
            notice.fontSizeMin = 16;
            notice.fontStyle = FontStyles.Normal;
            lastPointer = Input.mousePosition;
            openedFrame = Time.frameCount;
        }

        internal void Close()
        {
            if (tip) TipWidget.RemoveTip(tip);
            if (settingsLegends != null)
                foreach (var legend in settingsLegends) if (legend) legend.enabled = true;
            if (Root) { Root.SetActive(false); Object.Destroy(Root); }
        }

        private TMP_Text CopyTitle(Transform source)
        {
            var copy = Object.Instantiate(source.Find("Title"), panel, false);
            foreach (var loc in copy.GetComponentsInChildren<I2.Loc.Localize>(true)) loc.enabled = false;
            copy.gameObject.SetActive(true);
            return copy.GetComponent<TMP_Text>();
        }

        private static RectTransform Rect(string name, Transform parent)
        {
            var rect = (RectTransform)new GameObject(name, typeof(RectTransform)).transform;
            rect.SetParent(parent, false);
            return rect;
        }

        private static void Place(RectTransform rect, float top, float height)
        {
            rect.anchorMin = new Vector2(0, 1); rect.anchorMax = Vector2.one;
            rect.pivot = new Vector2(.5f, 1);
            rect.offsetMin = new Vector2(16, -top - height);
            rect.offsetMax = new Vector2(-16, -top);
        }

        private Row MakeRow()
        {
            var row = new Row { rect = Rect("Team option", panel), states = new GameObject[3],
                labels = new TMP_Text[3], values = new TMP_Text[3] };
            string[] names = { "Available-NotSelected", "Available-Selected", "Unavailable-NotSelected" };
            for (int i = 0; i < names.Length; i++)
            {
                var visual = (RectTransform)Object.Instantiate(rowSource.Find(names[i]), row.rect, false);
                visual.anchorMin = Vector2.zero; visual.anchorMax = Vector2.one;
                visual.offsetMin = visual.offsetMax = Vector2.zero;
                visual.localScale = Vector3.one;
                foreach (var group in visual.GetComponentsInChildren<CanvasGroup>(true)) group.alpha = 1;
                row.states[i] = visual.gameObject;
                row.labels[i] = visual.Find("Label").GetComponent<TMP_Text>();
                row.values[i] = visual.Find("OptionLabel").GetComponentInChildren<TMP_Text>(true);
                // Player and team names are text, including angle brackets.
                row.labels[i].richText = row.values[i].richText = false;
                if (i == 1) { row.left = visual.Find("Left Arrow"); row.right = visual.Find("Right Arrow"); }
            }
            return row;
        }

        internal void Begin(string title) { heading.text = title; count = 0; }
        internal void Add(string label, string value, Action<int> action, bool cycles = false)
        {
            if (rows.Count == count) rows.Add(MakeRow());
            var row = rows[count];
            Place(row.rect, 78 + count * RowHeight, RowHeight);
            row.rect.gameObject.SetActive(true);
            row.action = action; row.cycles = cycles;
            for (int i = 0; i < row.states.Length; i++)
            {
                row.labels[i].text = label; row.values[i].text = value;
            }
            row.left.gameObject.SetActive(cycles); row.right.gameObject.SetActive(cycles);
            count++;
        }

        internal void End(string message)
        {
            for (int i = count; i < rows.Count; i++) rows[i].rect.gameObject.SetActive(false);
            bool hasNotice = !string.IsNullOrEmpty(message);
            float bottom = 84 + count * RowHeight;
            notice.gameObject.SetActive(hasNotice);
            notice.text = message ?? "";
            Place(notice.rectTransform, bottom, 48);
            panel.sizeDelta = new Vector2(1170, bottom + (hasNotice ? 64 : 16));
            focus = Mathf.Clamp(focus, 0, count - 1);
            if (count > 0 && rows[focus].action == null) Move(1);
            PaintFocus();
        }
        internal void First() { focus = 0; }
        internal void ActivateFocused(int step) { rows[focus].action?.Invoke(step); }
        private void PaintFocus()
        {
            for (int i = 0; i < count; i++)
            {
                var row = rows[i];
                int state = row.action == null ? 2 : i == focus ? 1 : 0;
                for (int j = 0; j < row.states.Length; j++) row.states[j].SetActive(j == state);
            }
        }
        private void Move(int direction)
        {
            for (int i = 0; i < count; i++)
            {
                focus = (focus + direction + count) % count;
                if (rows[focus].action != null) break;
            }
            PaintFocus();
        }

        internal void HandleInput(Action<Rewired.Player> back)
        {
            if (count == 0 || openedFrame == Time.frameCount) return;
            var pad = inputPlayer ?? (Rewired.ReInput.isReady ? Rewired.ReInput.players.GetPlayer(0) : null);
            bool joystick = pad != null;
            if (!Application.isFocused) return;
            if (Input.GetMouseButtonDown(1) || Input.GetKeyDown(KeyCode.Escape) || Input.GetKeyDown(KeyCode.Backspace) || (pad?.GetButtonDown("UICancel") == true)) { back(pad); return; }
            if (Input.GetKeyDown(KeyCode.UpArrow) || (joystick && pad.GetButtonDown("UIVertical"))) Move(-1);
            if (Input.GetKeyDown(KeyCode.DownArrow) || (joystick && pad.GetNegativeButtonDown("UIVertical"))) Move(1);
            if (Input.mouseScrollDelta.y != 0) Move(Input.mouseScrollDelta.y > 0 ? -1 : 1);
            if (Input.GetKeyDown(KeyCode.Tab)) Move(Input.GetKey(KeyCode.LeftShift) ? -1 : 1);
            var row = rows[focus];
            if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter) || (joystick && pad.GetButtonDown("UISubmit")))
            { ActivateFocused(1); return; }
            if (row.cycles)
            {
                if (Input.GetKeyDown(KeyCode.LeftArrow) || (joystick && pad.GetNegativeButtonDown("UIHorizontal"))) { row.action(-1); return; }
                if (Input.GetKeyDown(KeyCode.RightArrow) || (joystick && pad.GetButtonDown("UIHorizontal"))) { row.action(1); return; }
            }
            else if (Input.GetKeyDown(KeyCode.LeftArrow) || (joystick && pad.GetNegativeButtonDown("UIHorizontal"))) Move(-1);
            else if (Input.GetKeyDown(KeyCode.RightArrow) || (joystick && pad.GetButtonDown("UIHorizontal"))) Move(1);
            Vector2 pointer = Input.mousePosition;
            bool click = Input.GetMouseButtonDown(0);
            if (!click && pointer == lastPointer) return;
            lastPointer = pointer;
            for (int i = 0; i < count; i++)
            {
                row = rows[i];
                if (row.action == null || !RectTransformUtility.RectangleContainsScreenPoint(row.rect, pointer)) continue;
                focus = i; PaintFocus();
                if (click) row.action(row.cycles && RectTransformUtility.RectangleContainsScreenPoint((RectTransform)row.left, pointer) ? -1 : 1);
                return;
            }
        }
    }
}
