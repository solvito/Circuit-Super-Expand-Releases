using CircuitSuperstars;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace CircuitSuperExpand.RuntimeIntegration
{
    internal sealed partial class SectorTimingHud
    {
        private readonly HUDTimerDisplay[] nativeTimers = new HUDTimerDisplay[7];
        private readonly Image[] plates = new Image[7];
        private readonly Color[] normalPlates = new Color[7], normalTimes = new Color[7], normalLabels = new Color[7];
        private readonly SectorTimingHighlight[] shownHighlights = new SectorTimingHighlight[7];
        private readonly bool[] highlightInitialized = new bool[7];
        private readonly int[] timeStamps = { -1, -1, -1, -1, -1, -1, -1 };

        private static void Attach(CircuitSectorTiming owner, HUDRoot root, HUDModel model)
        {
            var hud = root.hudDisplayConnector;
            var timer = hud == null ? null : hud.currentLapTimerDisplay;
            var sourceRow = timer?.textDisplay?.transform.parent as RectTransform;
            var table = sourceRow?.parent as RectTransform;
            var bestRow = hud?.bestLapTimerDisplay?.textDisplay?.transform.parent;
            var difference = hud?.lapTimeDifferenceNotification?.transform as RectTransform;
            if (table == null || bestRow == null || bestRow.parent != table || difference == null
                || difference.parent != table || root.rootRectTransform == null || table.Find("Circuit Sector Timing") != null) return;

            var panel = new GameObject("Circuit Sector Timing", typeof(RectTransform), typeof(Canvas), typeof(CanvasGroup));
            panel.SetActive(false);
            panel.layer = timer.gameObject.layer;
            var rect = (RectTransform)panel.transform;
            rect.SetParent(table, false);
            float width = sourceRow.rect.width, height = sourceRow.rect.height;
            float pitch = height + 4f;
            Place(rect, 0, 0, width, 8 * pitch - 4f);
            var view = panel.AddComponent<SectorTimingHud>();
            view.timing = owner; view.model = model; view.hud = hud;
            view.table = table; view.viewport = root.rootRectTransform;
            view.tableWidth = width; view.tableHeight = 9 * pitch - 4f;
            view.visibility = panel.GetComponent<CanvasGroup>();
            view.visibility.blocksRaycasts = view.visibility.interactable = false;
            TextMeshProUGUI nativeLabel = timer.textDisplay;
            foreach (var label in sourceRow.GetComponentsInChildren<TextMeshProUGUI>(true))
                if (label != timer.textDisplay) { nativeLabel = label; break; }

            // Each row is the original native timing plate and timer. There are
            // no delta columns or extra notification objects beside the times.
            // The native live LAP clock occupies slot zero.
            int[] slots = { 1, 2, 3, 4, 6, 7, 5 };
            string[] captions = { "S1", "S2", "S3", "LAST LAP", "ALL TIME BEST", "RIVALS", "SESSION BEST" };
            for (int row = 0; row < slots.Length; row++)
            {
                float y = slots[row] * pitch;
                var nativeRow = Object.Instantiate(sourceRow.gameObject, rect, false);
                nativeRow.name = "Native sector timing row " + row;
                Place((RectTransform)nativeRow.transform, 0, y, width, height);
                var display = nativeRow.GetComponentInChildren<HUDTimerDisplay>(true);
                view.nativeTimers[row] = display;
                display.GetComponent<CanvasGroup>().alpha = timer.tb.DefaultAlpha;
                foreach (var label in nativeRow.GetComponentsInChildren<TextMeshProUGUI>(true))
                    if (label != display.textDisplay) label.gameObject.SetActive(false);

                display.UpdateTime(TimeFormat.EmptyMinutesSecondsMilliseconds);
                string caption = captions[row];
                view.labels[row] = view.Text(nativeLabel, caption, (RectTransform)nativeRow.transform,
                    0, 0, width * .61f, height, TextAlignmentOptions.Left);
                view.plates[row] = nativeRow.GetComponent<Image>();
                view.normalPlates[row] = view.plates[row].color;
                view.normalTimes[row] = display.textDisplay.color;
                view.normalLabels[row] = view.labels[row].color;
            }
            foreach (var graphic in panel.GetComponentsInChildren<Graphic>(true)) graphic.raycastTarget = false;
            bestRow.gameObject.SetActive(false);
            Place(sourceRow, 0, 0, width, height);
            Place(difference, 0, 8 * pitch, width, height);
            // FireUI restores the cached position when the notification replays.
            // Inactive, uninitialized panels capture this position on first layout.
            var deltaPanel = difference.GetComponent<TUIBase>();
            if (deltaPanel != null && deltaPanel.IsInitialized)
                ((FireUI.IStripLayoutGroupsAware)deltaPanel).OnLayoutGroupsStripped();
            table.pivot = Vector2.one;
            view.FitTable();
            panel.SetActive(true);
        }

        private TextMeshProUGUI Text(TextMeshProUGUI template, string text, RectTransform parent,
            float x, float y, float width, float height, TextAlignmentOptions alignment)
        {
            // Cloning preserves the complete native TMP style, including settings
            // which would be lost by manually assigning only font and size.
            var label = Object.Instantiate(template, parent, false);
            label.name = text;
            var timer = label.GetComponent<HUDTimerDisplay>();
            if (timer != null)
            {
                timer.enabled = false;
                label.GetComponent<CanvasGroup>().alpha = template.GetComponent<TUIBase>().DefaultAlpha;
            }
            foreach (var behaviour in label.GetComponents<MonoBehaviour>())
                if (behaviour != label && behaviour.GetType().FullName == "I2.Loc.Localize")
                {
                    // The native label's translated "Lap:" term must not overwrite
                    // our S1/S2/S3 captions when the cloned object first awakens.
                    behaviour.GetType().GetField("LocalizeOnAwake")?.SetValue(behaviour, false);
                    behaviour.enabled = false;
                }
            Place((RectTransform)label.transform, x, y, width, height);
            label.alignment = alignment; label.richText = false; label.raycastTarget = false;
            label.SetText(text);
            return label;
        }

        private static void Place(RectTransform rect, float x, float y, float width, float height)
        {
            rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0, 1);
            rect.localScale = Vector3.one;
            rect.anchoredPosition = new Vector2(x, -y); rect.sizeDelta = new Vector2(width, height);
        }
        private void FitTable()
        {
            // Measure in viewport units before applying table scale. On a small
            // viewport keep all rows, including the native delta, above the map.
            var origin = viewport.InverseTransformPoint(table.position);
            float bottom = viewport.rect.yMin;
            var map = ViewportManager.Instance?.minimapImage;
            if (map != null && map.gameObject.activeInHierarchy)
            {
                map.GetWorldCorners(corners);
                var leftTop = viewport.InverseTransformPoint(corners[1]);
                var rightBottom = viewport.InverseTransformPoint(corners[3]);
                if (leftTop.x < origin.x && rightBottom.x > origin.x - tableWidth && leftTop.y < origin.y)
                    bottom = Mathf.Max(bottom, leftTop.y);
            }
            float scale = (float)SectorTimingLayout.Fit(origin.x - viewport.rect.xMin,
                origin.y - bottom, tableWidth, tableHeight);
            var desired = Vector3.one * scale;
            if (table.localScale != desired) table.localScale = desired;
        }
        private static void Set(TextMeshProUGUI label, string text) { if (label.text != text) label.SetText(text); }
        private void SetTime(int row, double seconds, bool completed, int stamp)
        {
            double rounded = System.Math.Round(seconds, 3);
            if (rounded == displayedTimes[row] && (!completed || stamp == timeStamps[row])) return;
            displayedTimes[row] = rounded;
            string value = TimeFormat.MinutesSecondsMilliseconds(seconds < 0 ? TimeFormat.InvalidTime : (float)seconds);
            if (completed && stamp != timeStamps[row]) { timeStamps[row] = stamp; nativeTimers[row].MarkTime(value); }
            else nativeTimers[row].UpdateTime(value);
        }
        private void SetHighlight(int row, SectorTimingHighlight highlight)
        {
            if (highlightInitialized[row] && shownHighlights[row] == highlight) return;
            highlightInitialized[row] = true; shownHighlights[row] = highlight;
            var plate = normalPlates[row];
            var timeInk = normalTimes[row];
            var labelInk = normalLabels[row];
            if (highlight != SectorTimingHighlight.Neutral)
            {
                var colour = highlight == SectorTimingHighlight.Purple ? hud.bestColor
                    : highlight == SectorTimingHighlight.Green ? hud.positiveColor : Color.yellow;
                // Retain the original plate/text alpha. Only the result RGB changes.
                if (row == 3)
                {
                    // Only the completed lap digits carry the lap result.
                    timeInk.r = colour.r; timeInk.g = colour.g; timeInk.b = colour.b;
                }
                else
                {
                    plate.r = colour.r; plate.g = colour.g; plate.b = colour.b;
                }
                if (highlight == SectorTimingHighlight.Yellow)
                {
                    timeInk.r = timeInk.g = timeInk.b = 0;
                    labelInk.r = labelInk.g = labelInk.b = 0;
                }
            }
            plates[row].color = plate;
            nativeTimers[row].textDisplay.color = timeInk;
            labels[row].color = labelInk;
        }
    }
}
