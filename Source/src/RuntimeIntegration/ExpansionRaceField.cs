using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using CircuitSuperExpand.TrackFormat;
using CircuitSuperstars;
using CircuitSuperstars.ScenarioSetupUi;
using CircuitSuperstars.TrackData;
using FireCore;
using FireUI;
using FireUI.Localization;
using HarmonyLib;

namespace CircuitSuperExpand.RuntimeIntegration
{
    public sealed partial class CatalogueExperimentPlugin
    {
        private static readonly int[] fieldChoices = Enumerable.Range(1, ExpansionStartingGrid.Maximum).ToArray();
        private static bool fieldPatchesReady;
        private static Func<bool> championshipActive;
        private static Func<RacingTeamID,int> championshipSeat;

        private static void ConfigureChampionshipTeams(Func<bool> active, Func<RacingTeamID,int> seat)
        { championshipActive = active; championshipSeat = seat; }

        internal static int PitSeat(RacingTeamID driver, int gridIndex) =>
            championshipActive?.Invoke() == true ? championshipSeat(driver) : gridIndex;
        internal static bool IsChampionship => championshipActive?.Invoke() == true;

        private static void InstallExpansionField(Harmony patcher)
        {
            foreach (var patch in new[] { typeof(FieldChooser), typeof(FieldTrackChoices), typeof(FieldScenario),
                typeof(FieldRollingStart), typeof(FieldPitStart), typeof(FieldAiUpdate),
                typeof(FieldPadding), typeof(FieldPaddingVehicle), typeof(OriginalGridBootstrap) })
                patcher.CreateClassProcessor(patch).Patch();
            SharedRacePitBox.Install(patcher);
            var standalone=Type.GetType("CircuitSuperExpand.StandaloneRuntime.StandalonePlugin, CircuitSuperExpand.StandaloneRuntime",false);
            standalone?.GetMethod("ConnectChampionshipGrid")?.Invoke(null,new object[]{
                (Func<string,int>)GetRaceCapacity,(Action<Func<bool>,Func<RacingTeamID,int>>)ConfigureChampionshipTeams});
            fieldPatchesReady = true;
            // Lighting is optional presentation and cannot change grid availability.
            try
            {
                patcher.CreateClassProcessor(typeof(OriginalLightBootstrap)).Patch();
                patcher.CreateClassProcessor(typeof(OriginalCrewLighting)).Patch();
            }
            catch (Exception error) { FeatureLog.Source.LogWarning("Original circuit lighting unavailable: " + error); }
        }

        public static int GetRaceCapacity(string trackId)
        {
            if (fieldPatchesReady && OriginalRaceGrid.Supports(trackId) && WindowsTestGuard.VerifiedStandaloneProvider != null)
                return ExpansionStartingGrid.Maximum;
            if (instance != null && trackId != null && instance.packages.TryGetValue(trackId, out var track))
                return fieldPatchesReady ? track.RaceGrid.Length : track.Data.spawns.Length;
            return ExpansionStartingGrid.Standard;
        }

        internal static Spawn[] GetRaceStarts(string trackId, CircuitSuperExpand.TrackFormat.TrackData data)
        {
            if (trackId != null && GameStateManager.Instance?.ChosenRaceScenario?.numRacersToPadTo > ExpansionStartingGrid.Standard
                && instance.packages.ContainsKey(trackId) && GetRaceCapacity(trackId) == ExpansionStartingGrid.Maximum)
                return instance.packages[trackId].RaceGrid;
            return data.spawns;
        }

        private static bool LargeField(RaceScenario scenario) =>
            scenario != null && scenario.numRacersToPadTo > ExpansionStartingGrid.Standard;

        public static TrackDescriptor[] TracksForField(TrackDescriptor[] tracks, int count)
        {
            if (count <= ExpansionStartingGrid.Standard) return tracks;
            return tracks.Where(t => t != null && GetRaceCapacity(t.name) >= count).ToArray();
        }

        public static void ValidateExpansionField(RaceScenario scenario)
        {
            if (!LargeField(scenario) && scenario.maximumRacerCount <= ExpansionStartingGrid.Standard) return;
            int count = scenario.numRacersToPadTo;
            if (count <= ExpansionStartingGrid.Standard || count > ExpansionStartingGrid.Maximum
                || scenario.maximumRacerCount != count || scenario.trackDescriptorIDs == null
                || scenario.trackDescriptorIDs.Length == 0 || scenario.trackPathIndices == null
                || scenario.trackPathIndices.Length != scenario.trackDescriptorIDs.Length
                || scenario.trackPathIndices.Where((path, i) => path != 0 &&
                    !OriginalRaceGrid.Supports(scenario.trackDescriptorIDs[i], path)).Any()
                || scenario.trackDescriptorIDs.Any(id => GetRaceCapacity(id) < count))
                throw new InvalidOperationException("Every event in a large field needs a circuit and layout with 24 starting positions.");
        }

        [HarmonyPatch(typeof(NormalRaceScenarioDesigner), "BindChoosers")]
        private static class FieldChooser
        {
            private static void Prefix(NormalRaceScenarioDesigner __instance, out int __state)
            {
                __state = __instance.configuration.numRacersToPadTo;
                // Native BindChoosers first builds its own 1-12 list. A saved
                // larger preset must have a valid index for that initial bind.
                if (__state > ExpansionStartingGrid.Standard)
                    __instance.configuration.numRacersToPadTo = ExpansionStartingGrid.Standard;
            }

            private static void Postfix(NormalRaceScenarioDesigner __instance, int __state)
            {
                var tracks = __instance.availableTracks;
                if (!fieldPatchesReady || tracks == null ||
                    !tracks.Any(t => t != null && GetRaceCapacity(t.name) == ExpansionStartingGrid.Maximum)) return;
                var count = System.Math.Max(1, System.Math.Min(__state, ExpansionStartingGrid.Maximum));
                __instance.configuration.numRacersToPadTo = count;
                __instance.numRacersToPadToChooser.SetChoices(count, fieldChoices,
                    n => __instance.configuration.numRacersToPadTo = n,
                    n => n <= ExpansionStartingGrid.Standard ? LocText.ForNumber(n) : LocText.NonLocalized(n + " (Expanded grid)"));
            }
        }

        [HarmonyPatch(typeof(NormalRaceScenarioDesigner), "CreateAndBindTrackChoosers")]
        private static class FieldTrackChoices
        {
            private static void Prefix(NormalRaceScenarioDesigner __instance, out TrackDescriptor[] __state)
            {
                __state = __instance.availableTracks;
                if (__state != null) __instance.availableTracks = TracksForField(__state, __instance.configuration.numRacersToPadTo);
            }
            private static void Finalizer(NormalRaceScenarioDesigner __instance, TrackDescriptor[] __state) =>
                __instance.availableTracks = __state;
        }

        [HarmonyPatch(typeof(NormalRaceScenarioDesigner), nameof(NormalRaceScenarioDesigner.CreateRaceScenario))]
        private static class FieldScenario
        {
            private static void Postfix(RaceScenario __result)
            {
                if (!LargeField(__result)) return;
                __result.maximumRacerCount = __result.numRacersToPadTo;
                ValidateExpansionField(__result);
            }
        }

        // Expanded markers are installed only for an admitted large-field event.
        private static int ActiveStartCount() => fieldPatchesReady && (instance?.constructed != null || OriginalRaceGrid.Active)
            && DynamicTrackData.VehicleSpawnMarkers?.Length == ExpansionStartingGrid.Maximum
            ? ExpansionStartingGrid.Maximum : ExpansionStartingGrid.Standard;
        private static int LastStartIndex() => ActiveStartCount() - 1;
        internal static bool UsesSharedRaceBoxes => fieldPatchesReady &&
            (instance?.constructed?.HasSharedPitBoxes == true || OriginalRaceGrid.Active || championshipActive?.Invoke() == true);

        private static IEnumerable<CodeInstruction> ReplaceStartLimits(IEnumerable<CodeInstruction> original, bool rolling)
        {
            int counts = 0, lastIndices = 0;
            foreach (var code in original)
            {
                if (code.LoadsConstant(12) || (rolling && code.LoadsConstant(11)))
                {
                    bool last = code.LoadsConstant(11);
                    if (last) lastIndices++; else counts++;
                    yield return new CodeInstruction(code) { opcode = OpCodes.Call,
                        operand = AccessTools.Method(typeof(CatalogueExperimentPlugin), last ? nameof(LastStartIndex) : nameof(ActiveStartCount)) };
                }
                else yield return code;
            }
            if (counts != (rolling ? 5 : 2) || lastIndices != (rolling ? 1 : 0))
                throw new InvalidOperationException("The installed game has a different AI or starting grid implementation.");
        }

        [HarmonyPatch(typeof(RacerAiManager), nameof(RacerAiManager.PhysicsUpdate))]
        private static class FieldAiUpdate
        {
            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
                ReplaceStartLimits(instructions, false);
        }

        [HarmonyPatch(typeof(RollingStartOpener), "InstantiateRollingStartMarkers")]
        private static class FieldRollingStart
        {
            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
                ReplaceStartLimits(instructions, true);
        }

        [HarmonyPatch(typeof(PitLaneOpener), nameof(PitLaneOpener.SpawnVehicles))]
        private static class FieldPitStart
        {
            private static bool Prefix(StartOrderMode startOrderMode, RacerData racerData)
            {
                if (ActiveStartCount() == ExpansionStartingGrid.Standard) return true;
                StartingGridOpener.SpawnVehicles(startOrderMode, racerData);
                return false;
            }
        }

        // Extra identities borrow a skill descriptor selected by the native AI filter.
        // Keep the assignment on their event config, including a later matching-car pick.
        private static readonly Dictionary<RacingTeamID, string> extraAiSkills = new Dictionary<RacingTeamID, string>();

        [HarmonyPatch(typeof(GameStateManager), "ServerCreatePaddingAiTeams")]
        private static class FieldPadding
        {
            private static void Prefix() => extraAiSkills.Clear();
            private static void Postfix(GameStateManager __instance)
            {
                if (championshipActive?.Invoke() == true) return;
                var scenario = __instance.ChosenRaceScenario;
                if (!LargeField(scenario)) return;
                ValidateExpansionField(scenario);
                int missing = scenario.numRacersToPadTo - RacingTeamConfigurationManager.PaddingIds.Count;
                if (missing <= 0) return;
                RacingTeamDescriptors.FindAllTeamsMatching(scenario.vehicleTagPattern, scenario.aiTagPattern, out var matching, out var choices);
                var skills = matching.SelectMany((team, i) => choices[i].Select(j => team.EnabledTeamVehicles[j].aiDescriptor))
                    .Where(skill => skill != null).Distinct().ToArray();
                if (skills.Length == 0) throw new InvalidOperationException("No AI drivers match the selected vehicle class and difficulty.");
                var used = new HashSet<RacingTeamID>(RacingTeamConfigurationManager.PaddingIds);
                used.UnionWith(RacingTeamConfigurationManager.PlayingIds);
                RacingTeamDescriptors.FindAllTeamsMatching(scenario.vehicleTagPattern, TagPattern.Empty, out var teams, out var vehicles);
                for (int i = 0; i < teams.Count && missing > 0; i++)
                {
                    var team = teams[i];
                    if (!used.Add(team.racingTeamID)) continue;
                    var vehicle = team.EnabledTeamVehicles[vehicles[i][UnityEngine.Random.Range(0, vehicles[i].Length)]];
                    var skill = skills[UnityEngine.Random.Range(0, skills.Length)];
                    RacingTeamConfigurationManager.ServerAddPaddingConfig(team.racingTeamID,
                        RacingTeamConfiguration.MakeForAI(team, vehicle.vehicle, team.GetLiveryForVehicle(vehicle), skill));
                    extraAiSkills.Add(team.racingTeamID, skill.name);
                    missing--;
                }
                if (RacingTeamConfigurationManager.PaddingIds.Count + RacingTeamConfigurationManager.NumPlayingConfigs < scenario.numRacersToPadTo)
                    throw new InvalidOperationException("The selected vehicle class cannot supply enough unique racers.");
            }
        }

        [HarmonyPatch(typeof(RacingTeamConfigurationManager), nameof(RacingTeamConfigurationManager.ServerUpdatePaddingAiVehicleChoice))]
        private static class FieldPaddingVehicle
        {
            private static void Prefix(RacingTeamID racingTeamId, ref string aiDescriptorId)
            {
                if (championshipActive?.Invoke() != true && extraAiSkills.TryGetValue(racingTeamId, out var skill))
                    aiDescriptorId = skill;
            }
        }
    }
}
