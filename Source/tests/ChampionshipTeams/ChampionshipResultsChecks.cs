using System;
using System.Collections;
using System.IO;
using System.Linq;
using CircuitSuperstars;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public sealed partial class StandalonePlugin
    {
        private int resultsStep;
        private double resultsCheckAt;
        private Canvas resultsCanvas;
        private RaceUI resultsUI;
        private HUDDisplayConnector standingsFixture;
        private IEnumerator resultPages, driverResultsPage;
        private RaceLeaderboard teamBoard;
        private RectTransform resultsViewport;
        private static readonly int[] ExpandedFieldSizes = { 12, 16, 20, 24, 8, 16, 24 };

        // Exercise the shipped UI prefabs and the patched post-race entry point without starting a driving session.
        private bool AdvanceChampionshipResultsCheck()
        {
            if (clock.Elapsed.TotalSeconds < resultsCheckAt) return false;
            switch (resultsStep)
            {
                case 0:
                    CheckChampionshipServer();
                    break;
                case 1:
                    var viewport = RacingSystemsConfig.Instance.viewportManagerPrefab.GetComponent<ViewportManager>();
                    resultsCanvas = new GameObject("Race UI checks", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler)).GetComponent<Canvas>();
                    resultsCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
                    resultsCanvas.sortingOrder = 2000;
                    var scaler = resultsCanvas.GetComponent<CanvasScaler>();
                    scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                    var hudScaler = viewport.hudPrefab.GetComponent<CanvasScaler>();
                    scaler.referenceResolution = hudScaler.referenceResolution;
                    scaler.screenMatchMode = hudScaler.screenMatchMode;
                    scaler.matchWidthOrHeight = hudScaler.matchWidthOrHeight;
                    var controls = new GameObject("Probe controls");
                    controls.SetActive(false);
                    controls.transform.SetParent(resultsCanvas.transform, false);
                    standingsFixture = controls.AddComponent<HUDDisplayConnector>();
                    resultsUI = controls.AddComponent<RaceUI>();
                    resultsViewport = (RectTransform)new GameObject("Results viewport", typeof(RectTransform)).transform;
                    resultsViewport.SetParent(resultsCanvas.transform, false);
                    resultsViewport.anchorMin = Vector2.zero;
                    resultsViewport.anchorMax = Vector2.one;
                    resultsViewport.sizeDelta = Vector2.zero;
                    resultsUI.pointsPostRaceDisplay = Instantiate(viewport.raceUI.pointsPostRaceDisplay, resultsViewport, false);
                    CheckFullField(viewport.hudPrefab.GetComponent<HUDRoot>().hudDisplayConnector);
                    resultsCheckAt = clock.Elapsed.TotalSeconds + .8;
                    break;
                case 2:
                    standingsFixture.fullStandingsRoot.SetActive(false);
                    standingsFixture.fullStandingsRoot.SetActive(true);
                    CheckVisibleRanks(24, true);
                    for (int i = 0; i < 24; i++)
                        if (standingsFixture.fullStandingsEntries[i].posUpdatableText.textDisplay.text != (i + 1).ToString())
                            throw new InvalidOperationException("Missing or incorrect position " + (i + 1));
                    if (RenderResultsCheck) CaptureMenu("expanded-standings-24.png", resultsCanvas);
                    standingsFixture.fullStandingsRoot.SetActive(false);
                    resultsCanvas.GetComponent<CanvasScaler>().screenMatchMode = CanvasScaler.ScreenMatchMode.Expand;
                    resultPages = (IEnumerator)AccessTools.Method(typeof(RaceUI), "PointsPostRaceDisplayCoroutine").Invoke(resultsUI, null);
                    if (!resultPages.MoveNext() || !(resultPages.Current is IEnumerator first)) throw new InvalidOperationException("Drivers must be the first championship screen.");
                    driverResultsPage = first;
                    if (!driverResultsPage.MoveNext() || RacePointsAudio.Entries(resultsUI.pointsPostRaceDisplay).Count != 24)
                        throw new InvalidOperationException("Expected the native drivers' points table first.");
                    resultsCheckAt = clock.Elapsed.TotalSeconds + 2.5;
                    break;
                case 3:
                    CheckResultTableFit(resultsUI.pointsPostRaceDisplay, true);
                    if (RenderResultsCheck) CaptureMenu("driver-championship-24.png", resultsCanvas);
                    SkipCurrentWait(driverResultsPage);
                    if (!driverResultsPage.MoveNext() || !(driverResultsPage.Current is TimeSpan)) throw new InvalidOperationException("Missing driver table fade.");
                    resultsCheckAt = clock.Elapsed.TotalSeconds + .5;
                    break;
                case 4:
                    if (driverResultsPage.MoveNext() || !resultPages.MoveNext()) throw new InvalidOperationException("The team championship must follow the driver table.");
                    teamBoard = resultsCanvas.GetComponentsInChildren<RaceLeaderboard>().Single(b => b != resultsUI.pointsPostRaceDisplay);
                    if (resultsUI.pointsPostRaceDisplay.leaderboardRoot.gameObject.activeSelf || !teamBoard.leaderboardRoot.gameObject.activeSelf)
                        throw new InvalidOperationException("The two championship screens overlapped.");
                    resultsCheckAt = clock.Elapsed.TotalSeconds + 2;
                    break;
                case 5:
                    var entries = RacePointsAudio.Entries(teamBoard);
                    if (entries.Any(e => e.AnimationState != RacerTableUtil.TableAnimationState.Finished)) return false;
                    var totals = teamScores.Totals(activeTeams.count);
                    var ordered = Enumerable.Range(0, totals.Length).OrderByDescending(i => totals[i]).ToArray();
                    if (entries.Count != 12 || teamBoard.tableTitleText.text != "Team Championship" ||
                        teamBoard.tableTitleText.font != resultsUI.pointsPostRaceDisplay.tableTitleText.font ||
                        entries.Where((row, i) => row.playerNameText.text != activeTeams.teams[ordered[i]].name ||
                            row.pointsText.counterText.text != totals[ordered[i]].ToString() ||
                            !row.vehicleName.text.Contains("#" + (2 * ordered[i] + 2) + " ") ||
                            row.posText.text != (1 + totals.Count(v => v > totals[ordered[i]])).ToString()).Any())
                        throw new InvalidOperationException("Team names, totals or shared ranks differ from the round ledger.");
                    CheckResultTableFit(teamBoard, false);
                    if (RenderResultsCheck) CaptureMenu("team-championship.png", resultsCanvas);
                    SkipCurrentWait(resultPages);
                    if (!resultPages.MoveNext() || !(resultPages.Current is TimeSpan) || resultPages.MoveNext())
                        throw new InvalidOperationException("The final Continue must return control to the post-race flow.");
                    Destroy(resultsCanvas.gameObject);
                    WriteAdmissionFile(Path.Combine(evidence, "championship-ui-results.json"), new { status = "passed",
                        fields = ExpandedFieldSizes, expandedColumns = 1, clearsVisibleGauges = true, drivers = 24, teams = 12, tiedRanks = true,
                        driverThenTeam = true, independentSkip = true, nativeRows = true, postRaceTableFitsViewport = true });
                    return true;
            }
            resultsStep++;
            return false;
        }

        private bool RenderResultsCheck => SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Null;

        private void CheckResultTableFit(RaceLeaderboard board, bool drivers)
        {
            var table = (RectTransform)board.leaderboardRoot.transform;
            var entries = RacePointsAudio.Entries(board);
            var corners = new Vector3[4];
            void Check(int count, Vector2 size)
            {
                resultsViewport.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal, size.x);
                resultsViewport.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, size.y);
                for (int i = 0; i < entries.Count; i++) entries[i].gameObject.SetActive(i < count);
                LayoutRebuilder.ForceRebuildLayoutImmediate(table);
                Canvas.ForceUpdateCanvases();
                float expected = Mathf.Min(1f, Mathf.Min(size.x * .96f / table.rect.width, size.y * .96f / table.rect.height));
                if (Mathf.Abs(table.parent.localScale.y - expected) > .001f)
                    throw new InvalidOperationException($"Post-race table used {table.parent.localScale.y} scale for {count} rows in {size}; expected {expected}.");
                foreach (var element in new[]{table, board.tableTitleText.rectTransform, (RectTransform)board.entryTitles.transform,
                    (RectTransform)entries[count - 1].transform})
                {
                    element.GetWorldCorners(corners);
                    foreach (var corner in corners)
                    {
                        var p = resultsViewport.InverseTransformPoint(corner);
                        if (Mathf.Abs(p.x) > size.x * .5f + 1 || Mathf.Abs(p.y) > size.y * .5f + 1)
                            throw new InvalidOperationException($"{element.name} clipped with {count} rows in {size} at {p}.");
                    }
                }
            }
            foreach (int count in drivers ? new[]{8, 12, 16, 20, 24} : new[]{6, 12}) Check(count, new Vector2(1920, 1080));
            Check(entries.Count, new Vector2(1280, 720));
            Check(entries.Count, new Vector2(740, 960));
            resultsViewport.sizeDelta = Vector2.zero;
            Canvas.ForceUpdateCanvases();
        }

        private void SkipCurrentWait(IEnumerator page)
        {
            resultsUI.IsSkipRequested = true;
            if (!(page.Current is IEnumerator wait) || wait.MoveNext() || resultsUI.IsSkipRequested)
                throw new InvalidOperationException("The results page did not consume exactly one native skip.");
        }

        private void CheckFullField(HUDDisplayConnector prefab)
        {
            var hud = standingsFixture;
            hud.fullStandingsRoot = Instantiate(prefab.fullStandingsRoot, resultsViewport, false);
            var gauges = (RectTransform)new GameObject("Active lower-left gauges", typeof(RectTransform)).transform;
            gauges.SetParent(resultsViewport, false);
            gauges.anchorMin = gauges.anchorMax = gauges.pivot = Vector2.zero;
            gauges.anchoredPosition = new Vector2(40, 30);
            gauges.sizeDelta = new Vector2(250, 80);
            hud.gaugesContainer = gauges.gameObject;
            hud.fullStandingsEntries = hud.fullStandingsRoot.GetComponentsInChildren<HUDStandingEntry>(true).ToList();
            var ids = driversBySeat.ToArray();
            // Place P1's teammate beyond the original twelve rows.
            var mate = ids[1]; ids[1] = ids[12]; ids[12] = mate;
            hud.model = new HUDModel(ids[0]);
            hud.fullStandingsRoot.SetActive(true);
            var race = new GameObject("Standings classification check").AddComponent<RaceManager>();
            var grid = activeTeams;
            try
            {
                var bind = AccessTools.Method(typeof(HUDDisplayConnector), "UpdateFullStandings");
                foreach (int count in ExpandedFieldSizes)
                {
                    activeTeams = count == 16 ? null : grid;
                    var order = new SyncListRacingTeamID();
                    foreach (var id in ids.Take(count)) order.Add(id);
                    bind.Invoke(hud, new object[] { order });
                    if (hud.fullStandingsEntries.Count(r => r.gameObject.activeSelf) != count)
                        throw new InvalidOperationException("Wrong expanded standings field size for " + count);
                    if (count == 16 && hud.fullStandingsEntries[12].nameUpdatableText.textDisplay.color == TeammateBlue)
                        throw new InvalidOperationException("An individual race inherited a teammate highlight.");
                    foreach (var size in new[]{new Vector2(1920, 1080), new Vector2(1280, 720), new Vector2(740, 960)})
                    {
                        hud.gaugesContainer.SetActive(size.x != 740);
                        resultsViewport.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal, size.x);
                        resultsViewport.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, size.y);
                        CheckVisibleRanks(count, activeTeams != null);
                    }
                }
                resultsViewport.sizeDelta = Vector2.zero;
                hud.gaugesContainer.SetActive(true);
            }
            finally { activeTeams = grid; race.gameObject.SetActive(false); Destroy(race.gameObject); }
        }

        private void CheckVisibleRanks(int count, bool teams)
        {
            var rows = standingsFixture.fullStandingsEntries;
            Canvas.ForceUpdateCanvases();
            var corners = new Vector3[4];
            var area = resultsViewport.rect;
            var bounds = new Rect[count];
            for (int i = 0; i < count; i++)
            {
                ((RectTransform)rows[i].transform).GetWorldCorners(corners);
                for (int j = 0; j < corners.Length; j++) corners[j] = resultsViewport.InverseTransformPoint(corners[j]);
                bounds[i] = Rect.MinMaxRect(corners[0].x, corners[0].y, corners[2].x, corners[2].y);
                if (bounds[i].width <= 0 || bounds[i].height <= 0 || Mathf.Abs(bounds[i].xMin - bounds[0].xMin) > 1 ||
                    (i > 0 && bounds[i].yMax > bounds[i - 1].yMin + .1f) ||
                    bounds[i].xMin < area.xMin - 1 || bounds[i].xMax > area.xMax + 1 ||
                    bounds[i].yMin < area.yMin - 1 || bounds[i].yMax > area.yMax + 1)
                    throw new InvalidOperationException("Expanded standings row clipped or overlapped at P" + (i + 1) + ": " + bounds[i]);
            }
            var root = (RectTransform)standingsFixture.fullStandingsRoot.transform;
            if (Mathf.Abs(bounds[0].xMin - area.xMin - root.anchoredPosition.x) > 1 ||
                (count <= 12 && area.height >= 960 && Mathf.Abs(root.localScale.y - 1f) > .001f))
                throw new InvalidOperationException("Expanded standings lost their native left margin or reduced a field that already fits.");
            var gauges = (RectTransform)standingsFixture.gaugesContainer.transform;
            if (gauges.gameObject.activeSelf && bounds[count - 1].yMin < resultsViewport.InverseTransformPoint(gauges.TransformPoint(gauges.rect.max)).y)
                throw new InvalidOperationException("Expanded standings overlap the lower-left gauges.");
            if (teams && count >= 13 && rows[12].nameUpdatableText.textDisplay.color != TeammateBlue)
                throw new InvalidOperationException("P13 did not receive the teammate highlight.");
        }
    }
}
