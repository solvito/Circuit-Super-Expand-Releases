using System;
using System.Collections;
using System.Linq;
using CircuitSuperstars;
using HarmonyLib;
using TMPro;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public sealed partial class StandalonePlugin
    {
        private static readonly Func<RaceUI, float, Action, IEnumerator> WaitForResults =
            AccessTools.MethodDelegate<Func<RaceUI, float, Action, IEnumerator>>(AccessTools.Method(typeof(RaceUI), "SkippableWaitForSeconds"));
        private static readonly Func<RaceLeaderboard, IEnumerator> CountBoardPoints =
            AccessTools.MethodDelegate<Func<RaceLeaderboard, IEnumerator>>(AccessTools.Method(typeof(RaceLeaderboard), "PointCountCoroutine"));

        [HarmonyPatch(typeof(RaceUI), "PointsPostRaceDisplayCoroutine")]
        private static class TeamPointsPresentation
        {
            private static void Postfix(RaceUI __instance, ref IEnumerator __result)
            {
                var state = RaceScenarioState.Instance;
                if (activeTeams != null && state?.Scenario != null && ScenarioKey(state.Scenario) == activeTeams.scenario)
                    __result = DriversThenTeams(__instance, __result, activeTeams, state.IndexInScenario);
            }
        }

        private static IEnumerator DriversThenTeams(RaceUI ui, IEnumerator drivers, ChampionshipTeams grid, int round)
        {
            // Clone the still-empty driver table before its coroutine creates any animated rows.
            var board = Instantiate(ui.pointsPostRaceDisplay, ui.pointsPostRaceDisplay.transform.parent, false);
            board.name = "Team Championship";
            try
            {
                yield return drivers;
                var state = RaceScenarioState.Instance;
                if (!board || state?.Scenario == null || state.IndexInScenario != round ||
                    ScenarioKey(state.Scenario) != grid.scenario || activeTeams?.scenario != grid.scenario) yield break;
                var scores = TeamResultsForRound(grid, round, state.ScenarioResult);
                if (scores == null) yield break;
                // The native close fades the table but leaves its GameObject active.
                ui.pointsPostRaceDisplay.leaderboardRoot.gameObject.SetActive(false);
                ShowTeamChampionship(board, grid, scores, round);
                ui.IsSkipRequested = false;
                yield return WaitForResults(ui, ui.postRaceTableDisplayTime, null);
                board.CloseLeaderboard();
                yield return TimeSpan.FromSeconds(.25);
            }
            finally { if (board) Destroy(board.gameObject); }
        }

        private static TeamScorebook TeamResultsForRound(ChampionshipTeams grid, int round, RaceScenarioResult result)
        {
            // A private client can receive the native classification ahead of the team ledger.
            // Use those authoritative points for this presentation without recording a second award.
            if (result?.raceResults == null || result.raceResults.Length != round + 1 ||
                PrivatePlayerId.Encode(result.raceScenarioID.front, result.raceScenarioID.back) != grid.scenario) return null;
            // A replacement starts with zero individual points. The team keeps
            // awards earned by its previous driver in the same seat.
            if (context?.privateLive == true && teamScores?.scenario == grid.scenario &&
                teamScores.rounds.Length == round + 1 && teamScores.rounds[round].round == round) return teamScores;
            var before = SeatPoints(result.previousPointsByRacingTeamID, out _);
            var after = SeatPoints(result.pointsByRacingTeamID, out var classified);
            if (teamScores?.scenario == grid.scenario && teamScores.Matches(round,before,after,classified)) return teamScores;
            return TeamScorebook.Checkpoint(grid.scenario,round,before,after,classified);
        }

        private static void ShowTeamChampionship(RaceLeaderboard board, ChampionshipTeams grid, TeamScorebook scores, int round)
        {
            ResultsTableFit.Attach(board);
            board.leaderboardRoot.EnableElement(.25f);
            SetTeamHeader(board.tableTitleText, "Team Championship");
            SetTeamHeader(board.entryTitles.playerNameText, "Team");
            SetTeamHeader(board.entryTitles.vehicleName, "Car points");
            board.entryTitles.platformIcon.gameObject.SetActive(false);
            board.entryTitles.rankObject.SetActive(false);
            var awards = scores.rounds.First(r => r.round == round).seats;
            var before = scores.Totals(grid.count, round - 1);
            var totals = scores.Totals(grid.count, round);
            float delay = board.openDelay + board.entriesDelay * grid.count + board.countPointsDelay;
            var entries = RacePointsAudio.Entries(board);
            foreach (int i in Enumerable.Range(0, grid.count).OrderByDescending(team => totals[team]))
            {
                int rankIndex = totals.Count(points => points > totals[i]);
                var row = Instantiate(board.entryTemplate, board.listParent, false);
                row.UpdateEntry(new RacerTableUtil.TableRowData {
                    displayName = grid.teams[i].name, platform = Platforms.Current, points = totals[i], previousPoints = before[i],
                    standingsIndex = rankIndex, previousStandingsIndex = round == 0 ? (int?)null : before.Count(points => points > before[i])
                }, rankIndex, delay);
                var palette = TeamPalette(grid.teams[i]);
                row.color1.color = palette.primaryColor; row.color2.color = palette.secondaryColor; row.color3.color = palette.tertiaryColor;
                row.platformIcon.gameObject.SetActive(false);
                int firstSeat = 2 * i;
                row.vehicleName.text = string.Format("#{0} {1:+0;-0;0}    #{2} {3:+0;-0;0}",
                    firstSeat + 1, awards[firstSeat], firstSeat + 2, awards[firstSeat + 1]);
                row.entryPanel.EnableElement(board.openDelay + board.entriesDelay * entries.Count);
                entries.Add(row);
            }
            board.StartCoroutine(CountBoardPoints(board));
        }

        private static void SetTeamHeader(TMP_Text label, string text)
        {
            if (label.TryGetComponent<I2.Loc.Localize>(out var localization)) localization.enabled = false;
            label.text = text;
        }
    }
}
