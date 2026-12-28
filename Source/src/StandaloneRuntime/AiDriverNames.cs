using CircuitSuperstars;
using FireUI.Localization;
using HarmonyLib;
using Mirror;
using System;
using System.Collections.Generic;
using System.Reflection;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public sealed partial class StandalonePlugin
    {
        private static bool aiDifficultySwapsApplied;
        private static bool buildingAiPadding;
        private static readonly AccessTools.FieldRef<RacingTeamConfigurationManager> ConfigurationManager =
            AccessTools.StaticFieldRefAccess<RacingTeamConfigurationManager>(
                AccessTools.Field(typeof(RacingTeamConfigurationManager), "instance"));
        private static readonly AccessTools.FieldRef<RacingTeamConfigurationManager, SyncDictionaryRacingTeamIdByUint> PlayingConfigNetIds =
            AccessTools.FieldRefAccess<RacingTeamConfigurationManager, SyncDictionaryRacingTeamIdByUint>("playingConfigNetIdsById");
        private static readonly System.Random AiNameRandom = new System.Random();
        private static readonly string[] CustomAiNames =
        {
            "Marcos Rojo",
            "Guillote85",
            "Luquitas",
            "Stefito",
            "Leo Messi",
            "Carlos Saul Menem",
            "Perro Sanchez",
            "GianSucio",
            "Frenando Alonso",
            "Franco Chocapinto",
            "Chupajapi Gasly",
            "Maria - Tinder",
            "Chiqui Mafia",
            "Ronald Drump",
            "Yayo",
            "Travesanho Embappe",
            "Carlos Science",
            "Hamiltongo Louguis",
        };

        private static void InstallAiDriverNames(Harmony harmony)
        {
            harmony.Patch(AccessTools.PropertyGetter(typeof(RacingTeamDescriptors), "All"),
                postfix: new HarmonyMethod(typeof(StandalonePlugin), nameof(ApplyAiDifficultySwaps)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(GameStateManager), "ServerCreatePaddingAiTeams"),
                prefix: new HarmonyMethod(typeof(StandalonePlugin), nameof(BeginAiPadding)),
                finalizer: new HarmonyMethod(typeof(StandalonePlugin), nameof(EndAiPadding)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(RacingTeamDescriptors), nameof(RacingTeamDescriptors.FindAllTeamsMatching)),
                postfix: new HarmonyMethod(typeof(StandalonePlugin), nameof(ExcludePlayingTeamsFromPadding)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(GameStateManager), "ServerAddScenarioAiTeams"),
                postfix: new HarmonyMethod(typeof(StandalonePlugin), nameof(NamePlayingAiDrivers)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(RacingTeamConfigurationManager), nameof(RacingTeamConfigurationManager.ServerMovePaddingConfigsToPlaying)),
                postfix: new HarmonyMethod(typeof(StandalonePlugin), nameof(NamePlayingAiDrivers)));
        }

        private static void BeginAiPadding(out bool __state)
        {
            __state = buildingAiPadding;
            buildingAiPadding = true;
        }

        private static void EndAiPadding(bool __state) => buildingAiPadding = __state;

        private static void ExcludePlayingTeamsFromPadding(List<RacingTeamDescriptor> racingTeamDescriptors, List<int[]> allTeamVehicleIndices)
        {
            if (!buildingAiPadding || RacingTeamConfigurationManager.PlayingIds == null) return;

            // A scenario entrant already on the grid cannot also be a reserve.
            var playing = new HashSet<RacingTeamID>(RacingTeamConfigurationManager.PlayingIds);
            for (int i = racingTeamDescriptors.Count - 1; i >= 0; i--)
            {
                if (!playing.Contains(racingTeamDescriptors[i].racingTeamID)) continue;
                racingTeamDescriptors.RemoveAt(i);
                allTeamVehicleIndices.RemoveAt(i);
            }
        }

        private static void NamePlayingAiDrivers()
        {
            if(activeTeams!=null)return;
            var manager = ConfigurationManager();
            if (manager == null) return;

            // The local or dedicated server publishes these configs for its
            // scenario entrants and the reserves that actually make the grid.
            var available = new List<string>(CustomAiNames);
            var unnamed = new List<RacingTeamConfigurationComponent>();
            foreach (var entry in PlayingConfigNetIds(manager))
            {
                if (!NetworkIdentity.spawned.TryGetValue(entry.Value, out var identity) || identity == null
                    || !identity.TryGetComponent<RacingTeamConfigurationComponent>(out var component)
                    || !component.racingTeamConfiguration.isAITeam) continue;

                var current = component.racingTeamConfiguration.racerName;
                if (current != null && !current.IsLocalized && available.Remove(current.NonLocalizedText)) continue;

                unnamed.Add(component);
            }

            foreach (var entrant in unnamed)
            {
                if (available.Count == 0) break;
                int index = AiNameRandom.Next(available.Count);
                string name = available[index];
                available.RemoveAt(index);
                var config = entrant.racingTeamConfiguration;
                config.racerName = LocText.NonLocalized(name);
                entrant.NetworkracingTeamConfiguration = config;
            }
        }

        private static void ApplyAiDifficultySwaps(RacingTeamDescriptor[] __result)
        {
            if (__result == null) return;
            if (!aiDifficultySwapsApplied)
            {
                SwapAiDifficulty(__result, "racingteam-master-mauro-diaz", "racingteam-superstar-gina-de-souza");
                SwapAiDifficulty(__result, "racingteam-master-maya-sofer", "racingteam-superstar-iman-dahmani");
                SwapAiDifficulty(__result, "racingteam-master-fareed-hashim", "racingteam-superstar-kanu-okoye");
                SwapAiDifficulty(__result, "racingteam-master-michael-palazzola", "racingteam-superstar-kenji-sanada");
                SwapAiDifficulty(__result, "racingteam-master-daisuke-shimo", "racingteam-superstar-leela-dayal");
                SwapAiDifficulty(__result, "racingteam-master-jelena-jovanovic", "racingteam-superstar-lia-hastings");
                SwapAiDifficulty(__result, "racingteam-master-priya-haldar", "racingteam-superstar-liu-xiang");
                SwapAiDifficulty(__result, "racingteam-pro-nadia-halep", "racingteam-superstar-renaud-petit");
                SwapAiDifficulty(__result, "racingteam-pro-marta-da-silva", "racingteam-superstar-sarah-grenier");
                SwapAiDifficulty(__result, "racingteam-pro-sabrina-specter", "racingteam-superstar-tane-kokiri");
                aiDifficultySwapsApplied = true;
            }
        }

        private static void SwapAiDifficulty(RacingTeamDescriptor[] teams, string firstId, string secondId)
        {
            var first = Array.Find(teams, t => t != null && t.name == firstId);
            var second = Array.Find(teams, t => t != null && t.name == secondId);
            if (first == null || second == null) throw new InvalidOperationException("Missing AI team for difficulty swap.");
            var firstVehicles = first.EnabledTeamVehicles;
            var secondVehicles = second.EnabledTeamVehicles;
            if (firstVehicles == null || firstVehicles.Length == 0 || secondVehicles == null || secondVehicles.Length == 0)
                throw new InvalidOperationException("Missing AI vehicles for difficulty swap.");
            var firstAi = firstVehicles[0].aiDescriptor;
            var secondAi = secondVehicles[0].aiDescriptor;
            SetTeamAi(first, secondAi);
            SetTeamAi(second, firstAi);
        }

        private static void SetTeamAi(RacingTeamDescriptor team, RacerAIDescriptor ai)
        {
            var field = typeof(RacingTeamDescriptor).GetField("teamVehicles", BindingFlags.Instance | BindingFlags.NonPublic);
            if (field == null || ai == null) throw new InvalidOperationException("Missing AI team data.");
            var stored = (RacingTeamDescriptor.TeamVehicle[])field.GetValue(team);
            SetVehicleAi(stored, ai);
            SetVehicleAi(team.EnabledTeamVehicles, ai);
        }

        private static void SetVehicleAi(RacingTeamDescriptor.TeamVehicle[] vehicles, RacerAIDescriptor ai)
        {
            if (vehicles == null) throw new InvalidOperationException("Missing AI vehicle list.");
            for (int i = 0; i < vehicles.Length; i++)
            {
                var vehicle = vehicles[i];
                vehicle.aiDescriptor = ai;
                vehicles[i] = vehicle;
            }
        }
    }
}
