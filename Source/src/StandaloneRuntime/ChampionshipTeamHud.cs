using System;
using CircuitSuperstars;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public sealed partial class StandalonePlugin
    {
        internal static readonly Color TeammateBlue = new Color32(80, 182, 255, 255);
        private static readonly Action<HUDDisplayConnector, HUDStandingEntry, int, RacingTeamID> BindStanding =
            AccessTools.MethodDelegate<Action<HUDDisplayConnector, HUDStandingEntry, int, RacingTeamID>>(
                AccessTools.Method(typeof(HUDDisplayConnector), "UpdateStandingsEntry"));

        [HarmonyPatch(typeof(HUDDisplayConnector), "Start")]
        private static class TeamHudStart
        {
            private static void Postfix(HUDDisplayConnector __instance)
            {
                if (__instance.model != null)
                {
                    __instance.gameObject.AddComponent<TeamCarLocator>().hud = __instance;
                    EnsureFullFieldRows(__instance, GameStateManager.Instance?.ChosenRaceScenario?.numRacersToPadTo ?? 0);
                }
            }
        }

        [HarmonyPatch(typeof(HUDDisplayConnector), "UpdateCoreStandings")]
        private static class TeamCompactStandings
        {
            private static bool Prefix(HUDDisplayConnector __instance, SyncListRacingTeamID standings, int standing)
            {
                if (activeTeams == null || standings.Count <= 4 || standing < 1 || standing > standings.Count ||
                    !__instance.leaderStandingsEntry || !__instance.coreStandingsEntry0 ||
                    !__instance.coreStandingsEntry1 || !__instance.coreStandingsEntry2) return true;
                int mate = standings.IndexOf(TeammateOf(__instance.model.RacingTeamId)) + 1;
                if (mate == 0) return true;
                for (int slot = 1; slot <= 4; slot++)
                {
                    var row = slot == 1 ? __instance.leaderStandingsEntry : slot == 2 ? __instance.coreStandingsEntry0 :
                        slot == 3 ? __instance.coreStandingsEntry1 : __instance.coreStandingsEntry2;
                    int rank = TeamHudPositions.Compact(slot, standings.Count, standing, mate);
                    if (!row.gameObject.activeSelf) row.gameObject.SetActive(true);
                    BindStanding(__instance, row, rank, standings[rank - 1]);
                }
                return false;
            }
        }

        [HarmonyPatch(typeof(HUDDisplayConnector), "UpdateFullStandings")]
        private static class ExpandedRaceStandings
        {
            private static void Prefix(HUDDisplayConnector __instance, SyncListRacingTeamID standings)
            {
                EnsureFullFieldRows(__instance, standings.Count);
                // Native UpdateFullStandings binds every row, including retirements, pits and highlight changes.
            }
        }

        private static void EnsureFullFieldRows(HUDDisplayConnector hud, int field)
        {
            var entries = hud.fullStandingsEntries;
            if (entries == null || entries.Count == 0 || !hud.fullStandingsRoot) return;
            if (entries.Count < field)
            {
                var prefab = RacingSystemsConfig.Instance.viewportManagerPrefab.GetComponent<ViewportManager>().hudPrefab;
                var templates = prefab.GetComponent<HUDRoot>().hudDisplayConnector.fullStandingsEntries;
                var nativeList = entries[0].transform.parent;
                var first = (RectTransform)templates[0].transform;
                var second = (RectTransform)templates[1].transform;
                float pitch = first.anchoredPosition.y - second.anchoredPosition.y;
                while (entries.Count < field)
                {
                    var entry = Instantiate(templates[entries.Count % templates.Count], nativeList, false);
                    entry.gameObject.SetActive(false);
                    // The shipped HUD disables its layout group after startup. Position added rows
                    // on the same pitch whether the list has already been opened or is still hidden.
                    entry.GetComponent<LayoutElement>().ignoreLayout = true;
                    var rect = (RectTransform)entry.transform;
                    rect.anchorMin = first.anchorMin;
                    rect.anchorMax = first.anchorMax;
                    rect.pivot = first.pivot;
                    rect.sizeDelta = first.rect.size;
                    rect.anchoredPosition = first.anchoredPosition + Vector2.down * (pitch * entries.Count);
                    PitStandingsBadge.ReplaceIcon(entry);
                    entries.Add(entry);
                }
            }
            if (!hud.fullStandingsRoot.TryGetComponent<ExpandedStandingsFit>(out var fit))
                fit = hud.fullStandingsRoot.AddComponent<ExpandedStandingsFit>();
            fit.lastRow = field > 0 ? (RectTransform)entries[field - 1].transform : null;
            fit.gauges = hud.gaugesContainer ? (RectTransform)hud.gaugesContainer.transform : null;
        }

        [HarmonyPatch(typeof(HUDDisplayConnector), "UpdateStandingsEntry")]
        private static class TeamStandingRow
        {
            internal static void Postfix(HUDDisplayConnector __instance, HUDStandingEntry se, RacingTeamID racingTeamID)
            {
                bool teammate = activeTeams != null && racingTeamID != RacingTeamID.Invalid &&
                    TeammateOf(__instance.model.RacingTeamId) == racingTeamID;
                if (!se.TryGetComponent<TeamStandingTint>(out var tint))
                {
                    if (!teammate) return;
                    tint = se.gameObject.AddComponent<TeamStandingTint>();
                    tint.normal = se.nameUpdatableText.textDisplay.color;
                }
                se.nameUpdatableText.textDisplay.color = teammate ? TeammateBlue : tint.normal;
                if (teammate) se.posUpdatableText.textDisplay.color = TeammateBlue;
            }
        }
    }

    internal sealed class TeamStandingTint : MonoBehaviour { internal Color normal; }

    internal sealed class ExpandedStandingsFit : MonoBehaviour
    {
        internal RectTransform lastRow, gauges;
        private RectTransform column, viewport;

        private void OnEnable()
        {
            column = (RectTransform)transform;
            viewport = (RectTransform)column.parent;
            Canvas.willRenderCanvases += Fit;
        }

        private void OnDisable() => Canvas.willRenderCanvases -= Fit;

        private void Fit()
        {
            if (!lastRow || !lastRow.gameObject.activeSelf) return;
            // The column pivots at its native top-left corner inside this player's HUD viewport.
            Vector2 bottomRight = column.InverseTransformPoint(lastRow.TransformPoint(new Vector2(lastRow.rect.xMax, lastRow.rect.yMin)));
            var area = viewport.rect;
            float bottom = area.yMin;
            if (gauges && gauges.gameObject.activeInHierarchy && gauges.rect.height > 0)
            {
                var gaugeTop = viewport.InverseTransformPoint(gauges.TransformPoint(new Vector2(gauges.rect.xMin, gauges.rect.yMax)));
                var gaugeRight = viewport.InverseTransformPoint(gauges.TransformPoint(gauges.rect.max)).x;
                if (gaugeTop.y < column.localPosition.y && gaugeRight > column.localPosition.x &&
                    gaugeTop.x < column.localPosition.x + bottomRight.x)
                    bottom = Mathf.Max(bottom, gaugeTop.y);
            }
            float height = column.localPosition.y - bottom - area.height * .02f;
            float width = area.xMax - column.localPosition.x;
            if (bottomRight.x <= 0 || bottomRight.y >= 0 || width <= 0 || height <= 0) return;
            float scale = Mathf.Min(1f, Mathf.Min(height / -bottomRight.y, width / bottomRight.x));
            var fitted = new Vector3(scale, scale, 1f);
            if (column.localScale != fitted) column.localScale = fitted;
        }
    }

    internal sealed class TeamCarLocator : MonoBehaviour
    {
        private static readonly Vector2 MarkerSize = new Vector2(24, 18);
        internal HUDDisplayConnector hud;
        private Camera view;
        private HUDRoot root;
        private RectTransform marker;
        private void LateUpdate()
        {
            if (!hud || hud.model == null) return;
            var owner = hud.model.RacingTeamId;
            var mate = StandalonePlugin.TeammateOf(owner);
            if (mate == RacingTeamID.Invalid)
            {
                if (marker && marker.gameObject.activeSelf) marker.gameObject.SetActive(false);
                return;
            }
            if ((!view || !root) && Singleton<ViewportManager>.Instance != null &&
                Singleton<ViewportManager>.Instance.TryFindViewport(owner, out var viewport) && viewport.brain)
            {
                view = viewport.brain.OutputCamera;
                root = viewport.hudRoot;
            }
            bool visible = false;
            if (view && view.isActiveAndEnabled && root && root.canvas.enabled && !HideHUDWhenEnabled.ShouldHideHud &&
                RacingTeamIDComponent.AutomobileRegistry.TryGetValue(mate, out var car) &&
                car && car.cachedTransform)
            {
                Vector3 roof = car.cachedTransform.position + Vector3.up * 1.7f;
                Vector3 point = view.WorldToScreenPoint(roof);
                visible = FitsViewport(point, view.pixelRect, root.canvas.scaleFactor);
                if (visible)
                {
                    if (!marker)
                    {
                        marker = (RectTransform)new GameObject("Teammate", typeof(RectTransform), typeof(TeamCarTriangle)).transform;
                        marker.SetParent(root.rootRectTransform, false);
                        marker.pivot = new Vector2(.5f, 0);
                        marker.sizeDelta = MarkerSize;
                    }
                    var camera = root.canvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : root.canvas.worldCamera;
                    if (RectTransformUtility.ScreenPointToWorldPointInRectangle(root.rootRectTransform, point, camera, out var world))
                        marker.position = world;
                    else visible = false;
                }
            }
            if (marker && marker.gameObject.activeSelf != visible) marker.gameObject.SetActive(visible);
        }
        internal static bool FitsViewport(Vector3 point, Rect viewport, float scale)
        {
            float side = MarkerSize.x * scale * .5f;
            return point.z > 0 && point.x - side >= viewport.xMin && point.x + side <= viewport.xMax &&
                point.y >= viewport.yMin && point.y + MarkerSize.y * scale <= viewport.yMax;
        }
        private void OnDisable() { if (marker) marker.gameObject.SetActive(false); }
        private void OnDestroy() { if (marker) Destroy(marker.gameObject); }
    }

    internal sealed class TeamCarTriangle : MaskableGraphic
    {
        protected override void Awake() { base.Awake(); raycastTarget = false; }
        protected override void OnPopulateMesh(VertexHelper mesh)
        {
            mesh.Clear();
            var r = rectTransform.rect;
            void Triangle(float inset, Color32 tint)
            {
                int first = mesh.currentVertCount;
                mesh.AddVert(new Vector3(r.xMin + inset, r.yMax - inset), tint, Vector2.zero);
                mesh.AddVert(new Vector3(r.xMax - inset, r.yMax - inset), tint, Vector2.zero);
                mesh.AddVert(new Vector3(r.center.x, r.yMin + inset), tint, Vector2.zero);
                mesh.AddTriangle(first, first + 1, first + 2);
            }
            Triangle(0, new Color32(12, 34, 64, 255));
            Triangle(2.5f, StandalonePlugin.TeammateBlue);
        }
    }
}
