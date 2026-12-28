using System.Linq;
using CircuitSuperExpand.AI;
using CircuitSuperstars;
using FireUI;
using FireUI.Localization;
using UnityEngine;
using UnityEngine.UI;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public sealed partial class StandalonePlugin
    {
        private static readonly string DifficultyTierHint = "Custom tracks use " +
            string.Join("  ·  ", CircuitDifficulty.Anchors.Select((point,i) => point + " " + CircuitDifficulty.Names[i])) +
            ". Values outside this range use the nearest tier.";
        private static bool IsExpansionTrack(string id) =>
            id != null && id.StartsWith("cse.", System.StringComparison.Ordinal);

        // Local Free Race uses FireUI. The strip is purely visual and leaves the
        // chooser, its arrows, focus, navigation and native range callbacks intact.
        private sealed class LocalDifficultyRail
        {
            internal readonly FireUIChooser Owner;
            private readonly RectTransform strip;
            private readonly Image track, thumb;
            private readonly Image[] markers;

            private static Image Bar(Transform parent, float fraction, float width, float height)
            {
                var bar = new GameObject("Difficulty", typeof(RectTransform), typeof(Image)).GetComponent<Image>();
                bar.raycastTarget = false;
                var rect = bar.rectTransform;
                rect.SetParent(parent,false);
                rect.anchorMin = rect.anchorMax = new Vector2(fraction,.5f);
                rect.sizeDelta = new Vector2(width,height);
                rect.anchoredPosition = Vector2.zero;
                return bar;
            }

            internal LocalDifficultyRail(FireUIChooser chooser)
            {
                Owner = chooser;
                // The native value column has a 60-unit inset at each end for arrows.
                track = Bar(chooser.transform,0,0,2);
                track.gameObject.AddComponent<LayoutElement>().ignoreLayout = true;
                strip = track.rectTransform;
                strip.anchorMin = new Vector2(.5f,0);
                strip.anchorMax = new Vector2(1,0);
                strip.offsetMin = new Vector2(60,3);
                strip.offsetMax = new Vector2(-60,5);
                markers = new Image[CircuitDifficulty.Anchors.Length];
                for (int i = 0; i < markers.Length; i++)
                    markers[i] = Bar(strip, CircuitDifficulty.Anchors[i] / (float)MenuFocus.DifficultyMaximum, 1.5f, 5);
                thumb = Bar(strip,0,9,7);
                var tip = chooser.GetComponent<SetTipOnSelected>() ?? chooser.gameObject.AddComponent<SetTipOnSelected>();
                tip.TipOverride = LocText.NonLocalized(DifficultyTierHint);
            }

            internal void Refresh(bool custom)
            {
                bool show = custom && Owner.IsAvailableSelf && Owner.NumChoices == MenuFocus.DifficultyMaximum + 1 &&
                    strip.rect.width >= 120 && ((RectTransform)Owner.transform).rect.height >= 30;
                if (track.gameObject.activeSelf != show) track.gameObject.SetActive(show);
                if (!show) return;
                var ink = Owner.IsSelected ? MenuPalette.Ink : Color.white;
                track.color = new Color(ink.r,ink.g,ink.b,.45f);
                foreach (var marker in markers) marker.color = ink;
                thumb.color = ink;
                var position = new Vector2(Owner.ChoiceIndex / (float)MenuFocus.DifficultyMaximum,.5f);
                if (thumb.rectTransform.anchorMin != position)
                    thumb.rectTransform.anchorMin = thumb.rectTransform.anchorMax = position;
            }

            internal bool Move(Vector2 point, bool starting)
            {
                if (!Owner || !Owner.isActiveAndEnabled || !Owner.IsAvailable || !Owner.IsSelected ||
                    !strip.gameObject.activeInHierarchy || !VisibleDayRow(Owner.transform)) return false;
                var canvas = Owner.GetComponentInParent<Canvas>();
                if (!canvas) return false;
                var camera = canvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : canvas.worldCamera;
                if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(strip,point,camera,out var local)) return false;
                var rect = strip.rect;
                if (starting && (local.x < rect.xMin || local.x > rect.xMax)) return false;
                Owner.OverrideChoice(MenuFocus.DifficultyPoint(local.x,rect.xMin,rect.xMax));
                return true;
            }
        }

        private LocalDifficultyRail minimumRail, maximumRail, activeRail;
        private FireUIRootInputReceiver railInput;

        private void RefreshLocalDifficulty()
        {
            bool local = AtLocalTeamSetup && !TeamOwnsMenuInput && teamDesigner.configuration.customAiDifficulty.isActive;
            if (!local || !Input.GetMouseButton(0)) activeRail = null;
            if (local)
            {
                var min = teamDesigner.minAiDifficultyChooser;
                var max = teamDesigner.maxAiDifficultyChooser;
                if (min && minimumRail?.Owner != min) minimumRail = new LocalDifficultyRail(min);
                if (max && maximumRail?.Owner != max) maximumRail = new LocalDifficultyRail(max);
            }
            if (minimumRail?.Owner) minimumRail.Refresh(local);
            if (maximumRail?.Owner) maximumRail.Refresh(local);
        }

        private bool BeginDifficultyDrag(FireUIRootInputReceiver root, FireUIChooser chooser, Vector2 point)
        {
            if (!AtLocalTeamSetup || TeamOwnsMenuInput || !teamDesigner.configuration.customAiDifficulty.isActive) return false;
            var row = minimumRail?.Owner == chooser ? minimumRail : maximumRail?.Owner == chooser ? maximumRail : null;
            if (row == null || !row.Move(point,true)) return false;
            activeRail = row;
            railInput = root;
            return true;
        }

        private bool ContinueDifficultyDrag(FireUIRootInputReceiver root, Vector2 point)
        {
            if (activeRail == null || railInput != root) return false;
            if (!Input.GetMouseButtonDown(0) && Input.GetMouseButton(0) && AtLocalTeamSetup && !TeamOwnsMenuInput &&
                teamDesigner.configuration.customAiDifficulty.isActive && activeRail.Move(point,false)) return true;
            activeRail = null;
            return false;
        }

        private FireUIChooser difficultyDrag;
        private int difficultyCapture;

        private void EndDifficultyDrag()
        {
            if (difficultyCapture != 0 && GUIUtility.hotControl == difficultyCapture)
                GUIUtility.hotControl = 0;
            difficultyDrag = null;
            difficultyCapture = 0;
        }

        private void DrawDifficultySlider(int top, string label, FireUIChooser chooser, bool custom)
        {
            // A future native chooser with another domain retains its ordinary arrows.
            var rect = new Rect(0, top, 382, MenuFocus.DifficultyRowHeight - 6);
            if (!chooser || chooser.NumChoices != MenuFocus.DifficultyMaximum + 1)
            {
                DrawLobbyChoice(rect, label, chooser);
                return;
            }
            int index = privateLobbyDrawIndex++;
            int id = GUIUtility.GetControlID(FocusType.Passive);
            bool enabled = GUI.enabled;
            GUI.enabled = enabled && chooser.IsAvailableSelf;
            var e = Event.current;
            float left = rect.x + 17, right = rect.xMax - 17, y = top + 41;
            // Capture the entire row so the thumb remains easy to acquire. Dragging
            // beyond either end still adjusts the original row, even over its sibling.
            if (GUI.enabled && e.type == EventType.MouseDown && e.button == 0 &&
                GUIUtility.hotControl == 0 && PointerInsideOnlinePanel() && rect.Contains(e.mousePosition))
            {
                difficultyDrag = chooser;
                difficultyCapture = GUIUtility.hotControl = id;
            }
            if (GUI.enabled && difficultyDrag == chooser && GUIUtility.hotControl == difficultyCapture &&
                (e.type == EventType.MouseDrag || e.type == EventType.MouseDown))
            {
                onlineSelection = index;
                onlineMoveFrame = Time.frameCount;
                int next = MenuFocus.DifficultyPoint(e.mousePosition.x, left, right);
                if (next != chooser.ChoiceIndex)
                {
                    chooser.OverrideChoice(next);
                    privateLobbyDirty = true;
                }
                e.Use();
            }

            bool increment = OnlineButton(rect, "", index, compact:true, choice:true);
            bool selected = GUI.enabled && onlineSelection == index;
            if (selected)
            {
                int delta = privateLobbyDirection != 0 ? privateLobbyDirection : increment ? 1 : 0;
                privateLobbyDirection = 0;
                int next = Mathf.Clamp(chooser.ChoiceIndex + delta, 0, MenuFocus.DifficultyMaximum);
                if (next != chooser.ChoiceIndex)
                {
                    chooser.OverrideChoice(next);
                    privateLobbyDirty = true;
                }
                onlineTip = custom ? DifficultyTierHint : "Drag or use left and right to set the native AI difficulty.";
            }
            int value = chooser.ChoiceIndex;
            Color ink = selected ? MenuPalette.Ink : Color.white;
            Color accent = selected ? MenuPalette.Ink : RoomAccent;
            RoomLine(new Rect(9,top,136,27),label,17,ink);
            RoomLine(new Rect(145,top,228,27),(custom ? CircuitDifficulty.Label(value) + "   " : "") + value + "%",17,ink,true,right:true);
            float x = left + (right-left) * value / MenuFocus.DifficultyMaximum;
            FillOnline(new Rect(left,y-2,right-left,4),new Color(ink.r,ink.g,ink.b,.3f));
            FillOnline(new Rect(left,y-2,x-left,4),accent);
            if (custom)
                foreach (int anchor in CircuitDifficulty.Anchors)
                {
                    float marker = left + (right-left) * anchor / MenuFocus.DifficultyMaximum;
                    FillOnline(new Rect(marker-1,y-6,2,12),ink);
                }
            FillOnline(new Rect(x-5,y-9,10,18),accent);
            GUI.enabled = enabled;
        }
    }
}
