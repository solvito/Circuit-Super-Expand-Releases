using CircuitSuperstars;
using HarmonyLib;

namespace CircuitSuperExpand.StandaloneRuntime
{
    [HarmonyPatch(typeof(RaceOpener), nameof(RaceOpener.SpawnVehicles),
        new[] { typeof(StartPositionMode), typeof(StartOrderMode), typeof(RacerData) })]
    internal static class TournamentGridOrder
    {
        private static void Prefix(ref StartOrderMode startOrderMode)
        {
            var state = GameStateManager.Instance;
            if (state == null) return;

            // The authoritative opener consumes the mode here, including when
            // resuming a saved tournament. Keep the scenario and its checksum intact.
            startOrderMode = Resolve(startOrderMode, state.ChosenRaceScenario,
                state.IndexInRaceScenario, state.RaceScenarioResult);
        }

        internal static StartOrderMode Resolve(StartOrderMode configuredOrder, RaceScenario scenario,
            int eventIndex, RaceScenarioResult result)
        {
            var events = scenario?.raceConfigurations;
            if (events == null || eventIndex <= 0 || eventIndex >= events.Length
                || !scenario.IsTournament() || events[eventIndex].standingComparison != StandingComparisonType.NumLaps
                || scenario.IsQualifier(eventIndex - 1) || !(result?.pointsByRacingTeamID?.Length > 0))
                return configuredOrder;

            return StartOrderMode.ByRaceScenarioPointsReversed;
        }
    }
}
