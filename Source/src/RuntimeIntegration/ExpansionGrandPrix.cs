using System;
using System.Collections.Generic;
using System.Linq;
using CircuitSuperstars;
using FireCore;
using FireUI.Localization;
using HarmonyLib;
using UnityEngine;
using Object = UnityEngine.Object;
using Scenario = CircuitSuperstars.GrandPrixConfig.GrandPrixScenario;

namespace CircuitSuperExpand.RuntimeIntegration
{
    public sealed partial class CatalogueExperimentPlugin
    {
        private readonly Dictionary<string, TrackDescriptor> gpTracks = new Dictionary<string, TrackDescriptor>();
        private readonly Dictionary<FireGuid, GrandPrixCup> gpCups = new Dictionary<FireGuid, GrandPrixCup>();
        private static readonly Dictionary<string, Scenario> gpUnavailable = new Dictionary<string, Scenario>();
        private readonly List<Object> gpAssets = new List<Object>();
        private readonly List<Object> gpImages = new List<Object>();
        private Scenario[] gpOriginal, gpEnabled;
        private bool gpReady, gpHistoryReady;

        private void InstallGrandPrixHistory()
        {
            try
            {
                harmony.CreateClassProcessor(typeof(GrandPrixHistory)).Patch();
                gpHistoryReady = true;
            }
            catch (Exception e) { Logger.LogError("Expansion Grand Prix history unavailable: " + e); }
            InstallGrandPrixCorrections();
        }

        private void InstallGrandPrix()
        {
            if (!gpHistoryReady) return;
            try
            {
                // Expose cups only after every dependency has been patched.
                foreach (var type in new[] { typeof(GrandPrixTrackLookup), typeof(GrandPrixPreview),
                    typeof(GrandPrixHost), typeof(GrandPrixList), typeof(GrandPrixDifficulties),
                    typeof(GrandPrixScenarios) })
                    harmony.CreateClassProcessor(type).Patch();
                gpReady = true;
            }
            catch (Exception e) { Logger.LogError("Expansion Grand Prix unavailable: " + e); }
        }

        [HarmonyPatch(typeof(GrandPrixConfig), nameof(GrandPrixConfig.EnabledScenarios), MethodType.Getter)]
        private static class GrandPrixScenarios
        {
            private static void Postfix(GrandPrixConfig __instance, ref Scenario[] __result)
            {
                var p = instance;
                if (p == null || !p.gpReady || !p.compatible || p.privateTrackId != null || !p.enabledPackage.Value
                    || __result == null || __result.Length == 0) return;
                if (!ReferenceEquals(p.gpOriginal, __result))
                {
                    try { p.BuildGrandPrix(__instance, __result); }
                    catch (Exception e)
                    {
                        p.gpReady = false;
                        p.Logger.LogError("Keeping the original Grand Prix list: " + e);
                        return;
                    }
                }
                __result = p.gpEnabled;
            }
        }

        private void BuildGrandPrix(GrandPrixConfig config, Scenario[] original)
        {
            ClearGrandPrix();
            var enabled = original.ToList();
            var vehicles = VehicleDescriptors.All;
            var purchasable = vehicles.SelectMany(v => v.tags ?? Array.Empty<TagDescriptor>())
                .FirstOrDefault(t => t != null && t.name == "inventory-purchasable");
            foreach (var cup in GrandPrixCalendar.Cups(packages))
            {
                var id = FireGuid.FromSystemGuid(cup.Id);
                var source = original.FirstOrDefault(s => s.scenario != null && s.scenario.name == cup.Template);
                if (source.scenario == null || original.Any(s => s.scenarioId == id || s.scenario.name == cup.Name))
                {
                    Logger.LogWarning("Skipping " + cup.Title + " due to missing template or duplicate identity.");
                    continue;
                }
                try
                {
                    if (!GrandPrixCalendar.Available(cup, packages))
                    {
                        Logger.LogInfo("Grand Prix awaiting circuits or authored AI: " + cup.Title);
                        continue;
                    }
                    var entry = CreateGrandPrix(source, cup);
                    var d = entry.scenario;
                    gpAssets.Add(d);
                    // Four stock classes also admit a second, untrained model. The same tag
                    // pattern is used by vehicle selection, padding and the resumed AI roster.
                    if (purchasable != null)
                        d.disallowedVehicleTags = (d.disallowedVehicleTags ?? Array.Empty<TagDescriptor>())
                            .Concat(new[] { purchasable }).Distinct().ToArray();
                    int count = cup.Tracks.Length * 2;
                    d.raceConfigurations = d.raceConfigurations.Take(count).ToArray();
                    d.raceScoringDescriptors = d.raceScoringDescriptors.Take(count).ToArray();
                    d.tracksAndPathIndices = Enumerable.Range(0, count).Select(i => new TrackDescriptorWithPathIndex {
                        trackDescriptor = GrandPrixTrack(cup.Tracks[i / 2]), pathIndex = 0
                    }).ToArray();
                    var scenario = d.ToRaceScenario();
                    if (scenario.statsAndRewardsMode != RaceScenarioStatsAndRewardsMode.GrandPrix
                        || scenario.numRacersToPadTo != 12 || scenario.maximumRacerCount != 12
                        || !scenario.allowRestarts || scenario.aiTeamIDs?.Length > 0
                        || entry.rewards?.Length != config.difficultyLevels.Length
                        || (entry.unlockRequirements?.Length > 0 && entry.unlockRequirements.Length != config.difficultyLevels.Length)
                        || !vehicles.Where(v => v.TagsMatch(scenario.vehicleTagPattern)).Select(v => v.name)
                            .SequenceEqual(new[] { cup.Vehicle }) || !MatchesCalendar(scenario, cup))
                        throw new InvalidOperationException("Native template or eligible car differs from the supported build.");
                    gpCups.Add(id, cup);
                    enabled.Add(entry);
                }
                catch (Exception e) { Logger.LogError("Skipping " + cup.Title + ": " + e); }
            }
            gpOriginal = original;
            gpEnabled = enabled.ToArray();
            Logger.LogInfo("Grand Prix added " + gpCups.Count + " cups, " + gpCups.Values.Sum(c => c.Tracks.Length)
                + " races. Piccino circuits awaiting authored lines: " + string.Join(", ", gpCups.Values
                    .Where(c => c.Vehicle == GrandPrixCalendar.Piccino).SelectMany(c => c.Tracks)
                    .Where(id => !GrandPrixCalendar.HasAuthoredLine(GrandPrixCalendar.Piccino, packages[id].Data))));
        }

        private static Scenario CreateGrandPrix(Scenario source, GrandPrixCup cup)
        {
            // Scenario is a struct. Keep the art and gates, but give the new cup its own
            // descriptor and save identity. A victory must never grant the stock cup achievement.
            source.scenarioId = FireGuid.FromSystemGuid(cup.Id);
            var d = Object.Instantiate(source.scenario);
            d.hideFlags = HideFlags.HideAndDontSave;
            d.name = cup.Name;
            d.displayName = LocText.NonLocalized(cup.Title);
            d.scenarioWinAchievement = null;
            source.scenario = d;
            source.rewards = GrandPrixRewards(source.rewards);
            return source;
        }

        private static GrandPrixConfig.GpDifficultyReward[] GrandPrixRewards(GrandPrixConfig.GpDifficultyReward[] original)
        {
            // Build 14824651 awards 230 for third but 240 for fourth on Pro. Match
            // the other four levels' 70% without modifying a serialized reward array.
            if (original == null) return null;
            var copy = (GrandPrixConfig.GpDifficultyReward[])original.Clone();
            if (copy.Length == 5) copy[2].progressPoints = GrandPrixCalendar.ProAwards(copy[2].progressPoints);
            return copy;
        }

        // GrandPrixDatabaseV3 recomputes total points from descriptor names, including
        // completed cups whose circuit was later removed. Keep those rewards resolvable.
        [HarmonyPatch(typeof(GrandPrixConfig), nameof(GrandPrixConfig.TryFindScenarioData),
            new[] { typeof(string), typeof(Scenario) }, new[] { ArgumentType.Normal, ArgumentType.Out })]
        private static class GrandPrixHistory
        {
            private static void Postfix(GrandPrixConfig __instance, string scenarioName, ref Scenario scenarioData, ref bool __result)
            {
                if (__result || scenarioName == null || !scenarioName.StartsWith("cse-gp-v1-", StringComparison.Ordinal)) return;
                if (!gpUnavailable.TryGetValue(scenarioName, out var history))
                {
                    var cup = GrandPrixCalendar.Cups().FirstOrDefault(c => c.Name == scenarioName);
                    if (cup == null) return;
                    var source = __instance.EnabledScenarios.FirstOrDefault(s => s.scenario != null && s.scenario.name == cup.Template);
                    if (source.scenario == null) return;
                    history = CreateGrandPrix(source, cup);
                    history.scenario.tracksAndPathIndices = Array.Empty<TrackDescriptorWithPathIndex>();
                    history.scenario.raceConfigurations = Array.Empty<RaceConfigurationDescriptor>();
                    history.scenario.raceScoringDescriptors = Array.Empty<RaceScoringDescriptor>();
                    gpUnavailable.Add(scenarioName, history);
                }
                scenarioData = history;
                __result = true;
            }
        }

        private static bool MatchesCalendar(RaceScenario scenario, GrandPrixCup cup)
        {
            int count = cup.Tracks.Length * 2;
            if (scenario.raceConfigurations?.Length != count || scenario.raceScoringTables?.Length != count
                || scenario.trackDescriptorIDs?.Length != count || scenario.trackPathIndices?.Length != count)
                return false;
            for (int i = 0; i < count; ++i)
                if (scenario.trackDescriptorIDs[i] != cup.Tracks[i / 2] || scenario.trackPathIndices[i] != 0
                    || scenario.IsQualifier(i) != (i % 2 == 0)) return false;
            return true;
        }

        private bool IsExpansionGrandPrix(RaceScenario scenario) =>
            gpReady && privateTrackId == null && scenario?.statsAndRewardsMode == RaceScenarioStatsAndRewardsMode.GrandPrix
                && gpCups.ContainsKey(scenario.id);

        // The native GP flow sets a scenario directly, without visiting a Practice or
        // Free Play designer. This runs on new games and resumes, before vehicle selection.
        [HarmonyPatch(typeof(RaceScenarioState), nameof(RaceScenarioState.SetRaceScenario))]
        private static class GrandPrixHost
        {
            private static void Postfix(RaceScenario scenario)
            {
                var p = instance;
                if (p != null && p.IsExpansionGrandPrix(scenario) && IsVerifiedLocalCircuitSession())
                    p.RegisterForLocalSession();
            }
        }

        private void ValidateGrandPrix(RaceScenario scenario)
        {
            if (!IsExpansionGrandPrix(scenario)) throw new InvalidOperationException("Unknown custom Grand Prix.");
            var cup = gpCups[scenario.id];
            if (!MatchesCalendar(scenario, cup) || !GrandPrixCalendar.Available(cup, packages)
                || scenario.maximumRacerCount != 12 || (scenario.numRacersToPadTo != 0 && scenario.numRacersToPadTo != 12)
                || !VehicleDescriptors.All.Where(v => v.TagsMatch(scenario.vehicleTagPattern)).Select(v => v.name)
                    .SequenceEqual(new[] { cup.Vehicle }))
                throw new InvalidOperationException("The Grand Prix field or calendar has changed: " + cup.Title);
            if (aliases.Count == 0) RegisterForLocalSession();
        }

        // These descriptors never enter the playable catalogue. The disconnected
        // designer needs names, routes and images before a verified host exists.
        private TrackDescriptor GrandPrixTrack(string id)
        {
            if (gpTracks.TryGetValue(id, out var found)) return found;
            var track = ScriptableObject.CreateInstance<TrackDescriptor>();
            gpAssets.Add(track);
            track.hideFlags = HideFlags.HideAndDontSave;
            track.name = id;
            track.displayName = LocText.NonLocalized(packages[id].Manifest.displayName);
            track.namedPaths = new[] { new TrackDescriptor.NamedPath {
                displayName = LocText.NonLocalized("Grand Prix"), pathID = "Path-A",
                pathLength = PackagePathLength(packages[id].Data), hasPitLane = true, isPathClosed = true
            } };
            gpTracks.Add(id, track);
            return track;
        }

        private void EnsureGrandPrixImages(string id)
        {
            var track = gpTracks[id];
            if (track.namedPaths[0].minimapImage != null) return;
            try
            {
                var map = ProofSceneGeometry.CreateSelectionPreview(packages[id].Data, gpImages);
                track.namedPaths[0].minimapImage = map;
                track.namedPaths[0].showcaseImages = new[] { map };
                track.namedPaths[0].showcaseImages = SelectionShowcase.Create(packages[id], map, gpImages);
            }
            catch (Exception e) { Logger.LogWarning("Grand Prix image unavailable for " + id + ": " + e.Message); }
        }

        [ThreadStatic] private static TrackDescriptor[] gpPreview;

        [HarmonyPatch(typeof(GrandPrixRaceScenarioDesigner), nameof(GrandPrixRaceScenarioDesigner.SetScenario))]
        private static class GrandPrixPreview
        {
            private static void Prefix(Scenario grandPrixScenario, out TrackDescriptor[] __state)
            {
                __state = gpPreview;
                var p = instance;
                if (p == null || !p.gpReady || p.privateTrackId != null ||
                    !p.gpCups.TryGetValue(grandPrixScenario.scenarioId, out var cup)) return;
                foreach (string id in cup.Tracks) p.EnsureGrandPrixImages(id);
                gpPreview = cup.Tracks.Select(id => p.gpTracks[id]).ToArray();
            }

            private static void Finalizer(TrackDescriptor[] __state) { gpPreview = __state; }
        }

        // Both the native screenshot cycler and the list of rounds resolve by name
        // synchronously inside SetScenario. Leave the actual caches untouched.
        [HarmonyPatch(typeof(TrackDescriptors), nameof(TrackDescriptors.All), MethodType.Getter)]
        private static class GrandPrixTrackLookup
        {
            private static void Postfix(ref TrackDescriptor[] __result)
            {
                if (gpPreview != null) __result = gpPreview.Concat(__result).ToArray();
            }
        }

        private bool IsSelectionPreview(TrackDescriptor track) => track != null && (selectionPreviews.ContainsKey(track)
            || (gpTracks.TryGetValue(track.name, out var preview) && track == preview));

        private void ClearGrandPrixImages()
        {
            foreach (var t in gpTracks.Values)
            {
                t.namedPaths[0].minimapImage = null;
                t.namedPaths[0].showcaseImages = null;
            }
            foreach (var asset in gpImages) if (asset != null) Object.Destroy(asset);
            gpImages.Clear();
        }

        private void ClearGrandPrix()
        {
            ClearGrandPrixImages();
            foreach (var asset in gpAssets) if (asset != null) Object.Destroy(asset);
            gpAssets.Clear();
            gpTracks.Clear();
            gpCups.Clear();
            foreach (var entry in gpUnavailable.Values) if (entry.scenario != null) Object.Destroy(entry.scenario);
            gpUnavailable.Clear();
            gpEnabled = gpOriginal = null;
        }
    }
}
