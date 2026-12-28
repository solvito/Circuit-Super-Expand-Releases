using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using CircuitSuperstars;
using FireGameplay;
using HarmonyLib;
using Scenario = CircuitSuperstars.GrandPrixConfig.GrandPrixScenario;
using Notification = CircuitSuperstars.PendingGrandPrixNotifications.PendingNotification;
using Saved = CircuitSuperstars.GrandPrixDatabase.GrandPrixSavedScenario;

namespace CircuitSuperExpand.RuntimeIntegration
{
    public sealed partial class CatalogueExperimentPlugin
    {
        // Only installed for the verified standalone. Keep these independent of
        // circuit availability and isolate changes to the GP screen from scoring.
        private void InstallGrandPrixCorrections()
        {
            foreach (var type in new[] { typeof(OriginalCupRewards), typeof(RefreshCupScores),
                typeof(PreviousCupScore), typeof(CupCheckpoint), typeof(CupResume), typeof(CupQuit),
                typeof(CupRankStart), typeof(CupRankAnimation), typeof(CupPointsText) })
            {
                try { harmony.CreateClassProcessor(type).Patch(); }
                catch (Exception e) { Logger.LogError("Grand Prix correction unavailable: " + type.Name + " " + e); }
            }
        }

        // The native getter caches this filtered array. Both name and GUID lookups
        // now see the same scores even if no expansion circuits are installed.
        [HarmonyPatch(typeof(GrandPrixConfig), "CalcEnabledScenarios")]
        private static class OriginalCupRewards
        {
            private static void Postfix(Scenario[] __result)
            {
                if (__result == null) return;
                for (int i = 0; i < __result.Length; ++i)
                    __result[i].rewards = GrandPrixRewards(__result[i].rewards);
            }
        }

        [HarmonyPatch]
        private static class RefreshCupScores
        {
            private static readonly Type Database = typeof(GrandPrixDatabase).Assembly
                .GetType("CircuitSuperstars.GrandPrixDatabaseV3", true);
            private static readonly MethodInfo Recalculate = Database.GetMethod("RecalculateProgressionPoints");

            private static IEnumerable<MethodBase> TargetMethods()
            {
                yield return Database.GetMethod("Load");
                yield return Database.GetMethod("ReconcileLastSession");
            }

            // V3 loads a cached total. Let the game score each cup once using its
            // best difficulty and actual restart count. Never subtract points at
            // load if some of a player's content is temporarily unavailable.
            private static void Postfix(object __instance, ref int ___progressionPoints, System.Collections.IList ___resultsPerScenario)
            {
                if (___resultsPerScenario == null || ___resultsPerScenario.Count == 0) return;
                int cached = ___progressionPoints;
                try { Recalculate.Invoke(__instance, null); }
                catch (Exception e)
                {
                    ___progressionPoints = cached;
                    FeatureLog.Source.LogWarning("Grand Prix total retained: " + e);
                }
                ___progressionPoints = Math.Max(cached, ___progressionPoints);
            }
        }

        [HarmonyPatch(typeof(GrandPrixDatabase), nameof(GrandPrixDatabase.UpdateFrom),
            typeof(GrandPrixConfig), typeof(RacingTeamID), typeof(string), typeof(int), typeof(int), typeof(int))]
        private static class PreviousCupScore
        {
            private static readonly FieldInfo Pending = typeof(PendingGrandPrixNotifications)
                .GetField("pendingUpdates", BindingFlags.NonPublic | BindingFlags.Static);

            // The game fills in easier levels while iterating. Capture the actual
            // previous best before that loop can substitute a lower-level finish.
            private static void Prefix(RacingTeamID playerTeamId, string scenarioDescriptorId, out int __state)
            {
                __state = -1;
                try
                {
                    var scores = new Dictionary<int, GrandPrixDatabase.GrandPrixResultsByDifficulty>();
                    GrandPrixDatabase.TryGetResultsByDifficulty(playerTeamId, scenarioDescriptorId, scores);
                    __state = scores.Values.Select(s => s.basePointsAwarded + s.cleanStreakPointsAwarded)
                        .DefaultIfEmpty(0).Max();
                }
                catch (Exception e) { FeatureLog.Source.LogWarning("Grand Prix previous score unavailable: " + e); }
            }

            private static void Postfix(RacingTeamID playerTeamId, string scenarioDescriptorId, int __state)
            {
                if (__state >= 0 && Pending?.GetValue(null) is Dictionary<RacingTeamID, Notification> updates
                    && updates.TryGetValue(playerTeamId, out var item) && item.scenarioDescriptorId == scenarioDescriptorId)
                    item.previousPointsForThisEvent = __state;
            }
        }

        [HarmonyPatch(typeof(GrandPrixDatabase), nameof(GrandPrixDatabase.SaveScenarioProgress),
            typeof(GrandPrixConfig), typeof(RacingTeamID), typeof(RaceScenarioResult),
            typeof(int), typeof(string), typeof(int), typeof(int))]
        private static class CupCheckpoint
        {
            // ServerUpdateScenarioResult scores even on quit. It mutates the point
            // rows and filters the racer arrays of prior rounds. Detach these at
            // the GP-only checkpoint boundary. Resume already deserializes a copy.
            private static void Prefix(ref RaceScenarioResult raceScenarioResult)
            {
                var r = raceScenarioResult;
                if (r == null) return;
                raceScenarioResult = new RaceScenarioResult {
                    resultID = r.resultID, raceScenarioID = r.raceScenarioID,
                    pointsByRacingTeamID = CopyPoints(r.pointsByRacingTeamID),
                    previousPointsByRacingTeamID = CopyPoints(r.previousPointsByRacingTeamID),
                    raceResults = r.raceResults?.Select(race => race == null ? null : new RaceResult {
                        timeStamp = race.timeStamp, durationSeconds = race.durationSeconds,
                        racerResults = race.racerResults?.ToArray()
                    }).ToArray()
                };
            }

            private static PointsForRacingTeam[] CopyPoints(PointsForRacingTeam[] points) =>
                points?.Select(row => row == null ? null : new PointsForRacingTeam(row.racingTeamID, row.points)).ToArray();
        }

        [HarmonyPatch(typeof(GrandPrixRaceScenarioDesigner), nameof(GrandPrixRaceScenarioDesigner.StartFlowFromSavedScenario))]
        private static class CupResume
        {
            private static bool Prefix(GrandPrixRaceScenarioDesigner __instance, Saved savedScenario)
            {
                var p = instance;
                var id = __instance.GrandPrixScenario.scenarioId;
                if (p == null || !p.gpCups.TryGetValue(id, out var cup)) return true;
                if (Valid(cup, id, savedScenario, LocalPlayerManager.ProfileContextPlayer.RacingTeamID)) return true;
                p.Logger.LogWarning("Incompatible Grand Prix checkpoint retained for " + cup.Title);
                return false;
            }

            internal static bool Valid(GrandPrixCup cup, FireCore.FireGuid id, Saved save, RacingTeamID player)
            {
                var r = save?.raceScenarioResult;
                var points = r?.pointsByRacingTeamID;
                return r != null && r.raceScenarioID == id
                    && GrandPrixCalendar.CanResume(cup, save.vehicleDescriptorId, save.raceIndex, r.raceResults?.Length ?? -1)
                    && r.raceResults.All(x => x?.racerResults != null)
                    && points?.Length == 12 && points.All(x => x != null)
                    && points.Select(x => x.racingTeamID).Distinct().Count() == points.Length
                    && points.Any(x => x.racingTeamID == player);
            }
        }

        [HarmonyPatch(typeof(RaceManager), nameof(RaceManager.ClientQuitRace))]
        private static class CupQuit
        {
            // RestartRace increments the live counter. If we quit before finishing
            // that session, carry the count into the SAME completed checkpoint.
            // Never pass the unfinished session to the game's save function.
            private static void Prefix(RaceManager __instance)
            {
                try
                {
                    var state = RaceScenarioState.Instance;
                    if (state == null || state.Scenario?.statsAndRewardsMode != RaceScenarioStatsAndRewardsMode.GrandPrix
                        || state.IndexInScenario <= 0 || state.NumRestarted <= 0
                        || __instance.LocalStageId >= RaceStageID.RaceScoring
                        || !Mirror.NetworkServer.active || !Mirror.NetworkClient.isLocalClient || HasRemoteConnection()
                        || ClientConnectionManager.Instance?.ConnectionState != ClientConnectionState.LocalHost
                        || GameStateManager.Instance?.GameState == GameState.Replay || !IsIsolatedOfflineTest()
                        || state.ScenarioResult == null || !state.ScenarioResult.TryGetSoloLocalPlayerInScenario(out var player))
                        return;
                    var id = player.RacingTeamID;
                    var gp = GrandPrixDatabase.GetConfigAndIndexOfDifficulty(state.Scenario);
                    if (gp.difficultyIndex < 0 || gp.scenarioDescriptor == null
                        || !GrandPrixDatabase.TryGetSavedScenarioProgressForDifficulty(id, gp.scenarioDescriptor.name,
                            gp.config.difficultyLevels[gp.difficultyIndex].displayName?.NonLocalizedText, out var save)
                        || !RacingTeamConfigurationManager.TryGetPlayingConfig(id, out var car)
                        || car.vehicleDescriptorID != save.vehicleDescriptorId
                        || !CanUpdate(save, state.ScenarioResult, state.IndexInScenario, state.NumRestarted)) return;
                    GrandPrixDatabase.SaveScenarioProgress(state.Scenario, save.raceIndex, save.raceScenarioResult);
                }
                catch (Exception e) { FeatureLog.Source.LogWarning("Grand Prix quit kept the prior save: " + e); }
            }

            internal static bool CanUpdate(Saved save, RaceScenarioResult live, int current, int restarts) =>
                save?.raceScenarioResult != null && live != null && current > 0 && save.raceIndex == current - 1
                && live.raceResults?.Length == current && save.raceScenarioResult.raceResults?.Length == current
                && save.raceScenarioResult.raceScenarioID == live.raceScenarioID
                && live.resultID != FireCore.FireGuid.Invalid && save.raceScenarioResult.resultID == live.resultID
                && save.numRestarts >= 0 && save.numRestarts < restarts && restarts < int.MaxValue;
        }

        // Preserve labels and exception boundaries. Every edit is local to the
        // specific build's GP result screen. Never patch the shared RankSet.
        private static int FindOne(List<CodeInstruction> code, Func<int, bool> matches) =>
            Enumerable.Range(0, code.Count).Single(matches);

        [HarmonyPatch(typeof(GrandPrixProgressDisplay), "SetUiStartingValues")]
        private static class CupRankStart
        {
            private static void StartingRank(RankSet set, int score, out int rank, out int target,
                out float ratio, out bool first, out bool complete)
            {
                set.CalcProgressHelper(score, out rank, out target, out ratio, out first, out complete);
                // This bar fills toward the rank at the end of the current range.
                target = rank;
                if (complete) ratio = 1f;
            }

            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                var code = instructions.ToList();
                var call = typeof(RankSet).GetMethod(nameof(RankSet.CalcProgressHelper));
                int i = FindOne(code, n => code[n].Calls(call));
                code[i].opcode = OpCodes.Call;
                code[i].operand = typeof(CupRankStart).GetMethod(nameof(StartingRank), BindingFlags.Static | BindingFlags.NonPublic);
                return code;
            }
        }

        [HarmonyPatch(typeof(GrandPrixProgressDisplay), "AddProgressAnimations")]
        private static class CupRankAnimation
        {
            private static List<RankSet.AnimationStep> Steps(RankSet set, int before, int after)
            {
                int end = set.ranks[set.NumRanks - 1].scoreEnd;
                return set.CalculateAnimationSequence(Math.Min(before, end), Math.Min(after, end));
            }

            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                var code = instructions.ToList();
                var steps = typeof(RankSet).GetMethod(nameof(RankSet.CalculateAnimationSequence));
                var count = typeof(RankSet).GetProperty(nameof(RankSet.NumRanks)).GetGetMethod();
                var to = typeof(RankSet.AnimationStep).GetField(nameof(RankSet.AnimationStep.animateTo));
                int call = FindOne(code, i => code[i].Calls(steps));
                int last = FindOne(code, i => i + 3 < code.Count && code[i].Calls(count)
                    && code[i + 1].opcode == OpCodes.Ldc_I4_1 && code[i + 2].opcode == OpCodes.Sub
                    && code[i + 3].opcode == OpCodes.Ceq);
                int fill = FindOne(code, i => i >= 2 && i + 4 < code.Count && code[i].LoadsField(to)
                    && code[i - 2].opcode == OpCodes.Ldloc_2 && code[i - 1].opcode == OpCodes.Ldflda
                    && code[i + 1].opcode == OpCodes.Ldarg_0 && (code[i + 2].operand as FieldInfo)?.Name == "progressBar"
                    && (code[i + 3].operand as MethodInfo)?.Name == "get_fillAmount" && code[i + 4].opcode == OpCodes.Sub);
                code[call].opcode = OpCodes.Call;
                code[call].operand = typeof(CupRankAnimation).GetMethod(nameof(Steps), BindingFlags.Static | BindingFlags.NonPublic);
                // nextRankIndex is one past the completed rank. Stop exactly at
                // NumRanks, before the native callback could index ranks[NumRanks].
                code[last + 1].opcode = OpCodes.Ldc_I4_0;
                // All tweens are scheduled at once. Measure from this step's own
                // starting ratio instead of rereading the initial on-screen fill.
                code[fill + 1].opcode = OpCodes.Ldloc_2;
                code[fill + 2].opcode = OpCodes.Ldflda;
                code[fill + 2].operand = code[fill - 1].operand;
                code[fill + 3].opcode = OpCodes.Ldfld;
                code[fill + 3].operand = typeof(RankSet.AnimationStep).GetField(nameof(RankSet.AnimationStep.animateFrom));
                return code;
            }
        }

        [HarmonyPatch]
        private static class CupPointsText
        {
            private static MethodBase TargetMethod() => typeof(GrandPrixProgressDisplay)
                .GetNestedType("<>c__DisplayClass47_0", BindingFlags.NonPublic)
                .GetMethod("<AddInformationAnimations>b__5", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                var code = instructions.ToList();
                int format = FindOne(code, i => i > 0 && code[i].opcode == OpCodes.Ldstr
                    && (string)code[i].operand == "+{0} XP"
                    && (code[i - 1].operand as FieldInfo)?.Name == "pointsGainedPointsText");
                code[format].operand = "{0:+0;-0;+0} XP";
                return code;
            }
        }
    }
}
