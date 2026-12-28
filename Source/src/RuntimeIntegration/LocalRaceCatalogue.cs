using System;
using System.Collections.Generic;
using System.Linq;
using CircuitSuperstars;
using CircuitSuperstars.ScenarioSetupUi;
using CircuitSuperExpand.TrackFormat;
using HarmonyLib;
using Mirror;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    public sealed partial class CatalogueExperimentPlugin
    {
        private readonly Dictionary<NormalRaceScenarioDesigner, TrackDescriptor[]> localDesignerTracks
            = new Dictionary<NormalRaceScenarioDesigner, TrackDescriptor[]>();

        private static bool IsVerifiedLocalCircuitSession()
        {
            var state = GameStateManager.Instance;
            var connection = ClientConnectionManager.Instance;
            if (state == null || connection == null || connection.ConnectionState != ClientConnectionState.LocalHost
                || !NetworkServer.active || !NetworkClient.active || !NetworkClient.isLocalClient
                || HasRemoteConnection() || NetworkServer.connections.Count != 1 || !IsIsolatedOfflineTest())
                return false;

            // The native local host registers each joined driver under one
            // Mirror connection. Practice still uses a solo human roster.
            int players = ConnectedClient.CalcTotalNumPlayers();
            if (instance != null && instance.IsExpansionGrandPrix(state.ChosenRaceScenario))
                return players >= 1 && players <= LocalPlayerManager.MaxNumPlayers;
            if (state.RaceScenarioDesignerType == RaceScenarioDesignerType.Practice) return players == 1;
            return state.RaceScenarioDesignerType == RaceScenarioDesignerType.Normal
                && players >= 1 && players <= LocalPlayerManager.MaxNumPlayers;
        }

        internal static bool TryGetLocalPackage(string id, out ValidatedTrackPackage value)
        {
            value = null;
            return instance != null && instance.compatible && instance.enabledPackage.Value
                && instance.privateTrackId == null && instance.IsEnabled && IsVerifiedLocalCircuitSession()
                && instance.packages.TryGetValue(id, out value);
        }

        private bool IsLocalRaceCircuit(string id)
        {
            ValidatedTrackPackage track;
            return packages.TryGetValue(id, out track) && track.Data.spawns.Length >= 2
                && (showDevelopmentCircuits.Value || !CircuitSuperExpand.AI.NativeCircuitAiPlugin.IsDevelopmentCircuit(id));
        }

        private static bool LocalDesignerIsOpen()
        {
            return PracticePanelIsOpen() || UnityEngine.Object.FindObjectsOfType<NormalRaceScenarioDesigner>()
                .Any(designer => designer.isActiveAndEnabled);
        }

        private void ValidateLocalRaceScenario(RaceScenario scenario)
        {
            if (!compatible || !IsEnabled || !IsVerifiedLocalCircuitSession())
                throw new InvalidOperationException("Custom races require the verified standalone local host.");
            if (scenario.trackPathIndices == null || scenario.raceConfigurations == null
                || scenario.trackDescriptorIDs.Length != scenario.trackPathIndices.Length
                || scenario.trackDescriptorIDs.Length != scenario.raceConfigurations.Length)
                throw new InvalidOperationException("The native event list has inconsistent tracks or configurations.");
            ValidateExpansionField(scenario);
            if (scenario.statsAndRewardsMode == RaceScenarioStatsAndRewardsMode.GrandPrix)
                ValidateGrandPrix(scenario);
            int playing = RacingTeamConfigurationManager.IsValid ? RacingTeamConfigurationManager.NumPlayingConfigs : 0;
            int racers = Math.Max(playing, Math.Max(ConnectedClient.CalcTotalNumPlayers(), scenario.numRacersToPadTo));
            for (int i = 0; i < scenario.trackDescriptorIDs.Length; i++)
            {
                string id = scenario.trackDescriptorIDs[i];
                if (id == null || !id.StartsWith("cse.", StringComparison.Ordinal)) continue;
                ValidatedTrackPackage track;
                if (!packages.TryGetValue(id, out track) || !aliases.ContainsKey(id)
                    || scenario.trackPathIndices[i] != 0)
                    throw new InvalidOperationException("A selected custom circuit is no longer available: " + id);
                if (GameStateManager.Instance.RaceScenarioDesignerType == RaceScenarioDesignerType.Normal && !IsLocalRaceCircuit(id))
                    throw new InvalidOperationException("This circuit is not available for Free Race: " + id);
                int capacity = LargeField(scenario) ? GetRaceCapacity(id) : track.Data.spawns.Length;
                if (racers > capacity)
                    throw new InvalidOperationException("Reduce the race grid to " + capacity + " racers for " + track.Manifest.displayName + ".");
            }
            // Keep the native scenario, qualifiers, AI choices, scoring and wear
            // unchanged. TrackBootstrapper chooses the package for each event.
        }

        [HarmonyPatch(typeof(NormalRaceScenarioDesigner), "OnEnable")]
        private static class LocalRaceDesignerPatch
        {
            private static void Prefix(NormalRaceScenarioDesigner __instance)
            {
                var plugin = instance;
                if (plugin == null || plugin.privateTrackId != null || !plugin.compatible
                    || (!plugin.IsEnabled && !fieldPatchesReady) || !IsVerifiedLocalCircuitSession()) return;
                // The outgoing standalone connection panel clears its profile
                // scope. Native preset loading dereferences it in OnEnable.
                if (LocalPlayerManager.ProfileContextPlayer == null)
                {
                    var owner = LocalPlayerManager.States.FirstOrDefault(player => player?.Mode == LocalPlayerMode.Joined);
                    if (owner != null) LocalPlayerManager.SetProfileContextPlayer(owner.PlayerIndex + 1);
                }
                // Stock-only installations also need the native list before BindChoosers
                // so field capacity and path filtering include all original race layouts.
                if (plugin.IsEnabled) plugin.RegisterForLocalSession();
                if (!plugin.localDesignerTracks.ContainsKey(__instance))
                    plugin.localDesignerTracks.Add(__instance, __instance.availableTracks);
                var nativeTracks = __instance.availableTracks;
                if (nativeTracks == null || nativeTracks.Length == 0)
                    TrackDescriptors.VisibleByContext.TryGetValue(TrackPathVisiblityContext.FreePlay, out nativeTracks);
                __instance.availableTracks = plugin.aliases.Where(p => plugin.IsLocalRaceCircuit(p.Key))
                    .OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Value)
                    .Concat(nativeTracks ?? Array.Empty<TrackDescriptor>())
                    .Where(t => t != null).Distinct().ToArray();
            }
        }

        [HarmonyPatch(typeof(NormalRaceScenarioDesigner), "OnDisable")]
        private static class LocalRaceDesignerRestorePatch
        {
            private static void Postfix(NormalRaceScenarioDesigner __instance)
            {
                TrackDescriptor[] original;
                if (instance == null || !instance.localDesignerTracks.TryGetValue(__instance, out original)) return;
                __instance.availableTracks = original;
                instance.localDesignerTracks.Remove(__instance);
            }
        }
    }
}
