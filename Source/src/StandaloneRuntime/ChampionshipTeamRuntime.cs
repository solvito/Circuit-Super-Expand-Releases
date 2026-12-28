using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CircuitSuperstars;
using CircuitSuperstars.ScenarioSetupUi;
using FireUI;
using FireUI.Localization;
using HarmonyLib;
using Mirror;
using Newtonsoft.Json;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public sealed partial class StandalonePlugin
    {
        private static NormalRaceScenarioDesigner teamDesigner;
        private static ChampionshipTeams teamDraft, preparedTeams, activeTeams;
        private static bool buildingTeamPreview;
        private static readonly Dictionary<RacingTeamID, int> teamSeats = new Dictionary<RacingTeamID, int>();
        private static RacingTeamID[] driversBySeat = Array.Empty<RacingTeamID>();
        internal static RacingTeamID TeammateOf(RacingTeamID driver)
        {
            return teamSeats.TryGetValue(driver, out int seat) ? driversBySeat[seat ^ 1] : RacingTeamID.Invalid;
        }
        private static readonly Dictionary<RacingTeamID, string> teamSkills = new Dictionary<RacingTeamID, string>();
        private static readonly Dictionary<RacingTeamConfigurationComponent,RacingTeamConfiguration> personalKits =
            new Dictionary<RacingTeamConfigurationComponent,RacingTeamConfiguration>();
        private static readonly string[] kitNames = { "Crimson", "Cobalt", "Amber", "Emerald", "Violet", "Coral", "Ice blue", "Gold", "Teal", "Indigo", "Ivory", "Graphite" };
        private static readonly string[] kitColours = { "#DA334C", "#315ED2", "#F18225", "#168456", "#9558C7", "#F66D72", "#65BFDD", "#E4BF36", "#198A91", "#535781", "#E8DFCF", "#475364" };
        private static string TeamId(RacingTeamID id) => PrivatePlayerId.Encode(id.value.front, id.value.back);
        private static string ScenarioKey(RaceScenario s) => PrivatePlayerId.Encode(s.id.front, s.id.back);
        private static string[] TeamHumans() => ConnectedClient.Registry.Values.SelectMany(c => c.playerRacingTeamIDs)
            .Select(id => "H" + TeamId(id)).Distinct().OrderBy(id => id, StringComparer.Ordinal).ToArray();

        private sealed class TeamAiChoice
        {
            internal RacingTeamDescriptor driver;
            internal RacingTeamDescriptor.TeamVehicle vehicle;
            internal RacerAIDescriptor skill;
            internal string Id => "A" + driver.name;
        }

        private static TeamAiChoice[] TeamAiPool(TagPattern vehicles, TagPattern difficulty)
        {
            RacingTeamDescriptors.FindAllTeamsMatching(vehicles, difficulty, out var matching, out var choices);
            var pool = matching.Select((d,i) => {
                var v = d.EnabledTeamVehicles[choices[i][0]];
                return new TeamAiChoice { driver=d, vehicle=v, skill=v.aiDescriptor };
            }).ToList();
            if (pool.Count == 0) return pool.ToArray();
            // A large grid may need additional identities carrying a skill from the requested difficulty.
            int skills = pool.Count;
            var used = new HashSet<RacingTeamID>(pool.Select(p => p.driver.racingTeamID));
            RacingTeamDescriptors.FindAllTeamsMatching(vehicles, TagPattern.Empty, out var extra, out var available);
            for (int i = 0; i < extra.Count; i++)
                if (used.Add(extra[i].racingTeamID))
                    pool.Add(new TeamAiChoice {driver=extra[i], vehicle=extra[i].EnabledTeamVehicles[available[i][0]], skill=pool[(pool.Count-skills)%skills].skill});
            var humans = new HashSet<string>(TeamHumans());
            return pool.Where(p => !humans.Contains("H"+TeamId(p.driver.racingTeamID))).ToArray();
        }

        private static void InstallChampionshipTeams(Harmony harmony)
        {
            foreach (var patch in new[] { typeof(TeamDesignerBind), typeof(TeamScenarioBuild), typeof(TeamScenarioChosen),
                typeof(TeamPadding), typeof(TeamVehicleSkill), typeof(TeamPlayingKits), typeof(TeamRaceKits), typeof(TeamStartGuard),
                typeof(TeamScoreRound),typeof(TeamPodiumExit), typeof(TeamHudStart), typeof(TeamCompactStandings),
                typeof(ExpandedRaceStandings), typeof(TeamStandingRow), typeof(TeamPointsPresentation), typeof(NativeResultsTableLayout) })
                harmony.CreateClassProcessor(patch).Patch();
            FireUIRootInputReceiver.IgnoreInputPredicates.Add(() => instance != null && instance.TeamOwnsMenuInput);
        }

        // The catalogue plugin loads after the standalone platform and installs its pit hooks.
        public static void ConnectChampionshipGrid(Func<string,int> capacity,Action<Func<bool>,Func<RacingTeamID,int>> connect)
        {
            TeamTrackCapacity=capacity;
            connect(()=>activeTeams!=null,id=>teamSeats.TryGetValue(id,out int seat)?seat:-1);
        }

        [HarmonyPatch(typeof(NormalRaceScenarioDesigner), "BindChoosers")]
        private static class TeamDesignerBind
        {
            [HarmonyPriority(Priority.Last)]
            [HarmonyAfter("local.circuitsuperexpand.catalogueexperiment")]
            private static void Postfix(NormalRaceScenarioDesigner __instance)
            {
                BindOnlineCars(__instance);
                if(TeamTrackCapacity==null)return;
                if (teamDesigner != __instance) { teamDraft = null; teamDesigner = __instance; }
                instance.EnsureTeamOptionsRow(__instance);
                BindTeamCount();
            }
        }

        private static void BindTeamCount()
        {
            if (teamDraft == null || teamDesigner == null) return;
            int cars = teamDraft.count * 2;
            teamDesigner.configuration.numRacersToPadTo = cars;
            teamDesigner.numRacersToPadToChooser.SetChoices(1, 0, i => { },
                i => LocText.NonLocalized(teamDraft.count + " teams / " + cars + " cars"));
        }

        private static ChampionshipTeams ResolveTeamDraft(RaceScenario scenario)
        {
            var pool = TeamAiPool(scenario.vehicleTagPattern,scenario.aiTagPattern);
            return teamDraft.Lock(ScenarioKey(scenario),TeamHumans(),pool.Select(p=>p.Id).ToArray(),instance.onlineAttached);
        }

        [HarmonyPatch(typeof(NormalRaceScenarioDesigner), nameof(NormalRaceScenarioDesigner.CreateRaceScenario))]
        private static class TeamScenarioBuild
        {
            [HarmonyPriority(Priority.Last)]
            private static void Postfix(NormalRaceScenarioDesigner __instance, RaceScenario __result)
            {
                if (__result == null) return;
                if (NeedsSupportedCars(OnlineDesigner(__instance), __result.aiTeamIDs?.Length > 0 ? int.MaxValue : __result.numRacersToPadTo,
                    ConnectedClient.CalcTotalNumPlayers(), __result.trackDescriptorIDs))
                    __result.vehicleTagPattern = SupportedCars(__result.vehicleTagPattern);
                if (teamDraft == null || teamDesigner != __instance) return;
                if (__result.numRacersToPadTo != 2*teamDraft.count) throw new InvalidOperationException("The team grid changed. Check the team count.");
                __result.maximumRacerCount = __result.numRacersToPadTo;
                if (__result.raceScoringTables == null || __result.raceScoringTables.Length == 0)
                    __result.raceScoringTables = Enumerable.Range(0,__result.raceConfigurations.Length).Select(i =>
                        (__result.IsQualifier(i) ? __instance.qualifierScoringDescriptor : __instance.raceScoringDescriptor).raceScoringTable).ToArray();
                preparedTeams = buildingTeamPreview ? teamDraft.Preview(ScenarioKey(__result)) : ResolveTeamDraft(__result);
            }
        }

        [HarmonyPatch(typeof(NormalRaceScenarioDesigner), "OnPlayerActivateFinalTrackSelectionAdvanceButton")]
        private static class TeamStartGuard
        {
            [HarmonyPriority(Priority.First)]
            private static bool Prefix(NormalRaceScenarioDesigner __instance)
            {
                if (!AllowCircuitClass(__instance)) return false;
                if (teamDraft == null || __instance != teamDesigner) return true;
                try { __instance.CreateRaceScenario(); return true; }
                catch (Exception e)
                {
                    instance.teamMenuError = e.GetBaseException().Message;
                    __instance.innerStack.TryPopElement();
                    if (instance.teamOptionsButton)
                    {
                        instance.teamOptionsButton.GetComponent<SetTipOnSelected>().TipOverride =
                            LocText.NonLocalized(instance.teamMenuError);
                        instance.teamOptionsButton.labelDisplayBinder.SetText("Team Options  ·  Check seats");
                    }
                    return false;
                }
            }
        }

        private static string TeamSavePath(string key) => Path.Combine(context.profileDirectory, "championship-teams", key+".json");
        private static void ActivateTeams(ChampionshipTeams plan)
        {
            RestorePersonalKits();
            teamSeats.Clear(); teamSkills.Clear(); activeTeams = plan;
            driversBySeat = plan == null ? Array.Empty<RacingTeamID>() : new RacingTeamID[plan.count * 2];
            teamScores=plan==null?null:new TeamScorebook{scenario=plan.scenario};
            if (plan == null) return;
            var ai = RacingTeamDescriptors.All.ToDictionary(d => "A"+d.name);
            for (int i=0;i<plan.count*2;i++)
            {
                string member=plan.Driver(i);
                if (ai.TryGetValue(member,out var descriptor)) teamSeats.Add(descriptor.racingTeamID,i);
                else if (member.StartsWith("H",StringComparison.Ordinal) && PrivatePlayerId.TryDecode(member.Substring(1),out ulong a,out ulong b))
                    teamSeats.Add(new RacingTeamID(a,b),i);
                else throw new InvalidOperationException("Unknown driver in team roster.");
            }
            foreach (var entry in teamSeats) driversBySeat[entry.Value] = entry.Key;
        }

        private static float teamNoticeUntil;
        private static string teamNotice;
        private static void DrawTeamSaveNotice()
        {
            if (teamNoticeUntil > Time.realtimeSinceStartup && !Application.isBatchMode)
                GUI.Box(new Rect(8, 8, Screen.width - 16, 48),teamNotice);
        }

        [HarmonyPatch(typeof(RaceScenarioState),nameof(RaceScenarioState.SetRaceScenario))]
        private static class TeamScenarioChosen
        {
            private static void Prefix(RaceScenario scenario)
            {
                if (scenario?.vehicleTagPattern.disallowedTags?.Contains(UnsupportedCarTag) == true) RegisterCarMarker();
            }

            private static void Postfix(RaceScenario scenario)
            {
                string key = scenario == null ? null : ScenarioKey(scenario);
                var plan = key != null && preparedTeams?.scenario == key ? preparedTeams : null;
                if (key != null && context.mode=="local" && !instance.onlineAttached)
                {
                    string path=TeamSavePath(key);
                    bool fresh=plan!=null;
                    try
                    {
                        if (!fresh) NoLinks(path);
                        if (plan == null && File.Exists(path))
                        {
                            if (new FileInfo(path).Length > 32768) throw new InvalidDataException("Oversized team roster.");
                            plan=TeamSidecar.Roster(File.ReadAllText(path),key);
                        }
                        if (plan != null) ValidateLockedTeams(scenario,plan);
                        ActivateTeams(plan);
                    }
                    catch (Exception error)
                    {
                        ActivateTeams(null);
                        teamNotice="Team roster unavailable. Driver results are still available.\nCheck championship-teams in your profile before resuming.";
                        teamNoticeUntil=Time.realtimeSinceStartup+12f;
                        instance.Logger.LogWarning("Team roster unavailable, preserving existing files. " + error.Message);
                        return;
                    }
                    if (fresh && !File.Exists(path))
                    {
                        try
                        {
                            NoLinks(path);
                            Directory.CreateDirectory(Path.GetDirectoryName(path));
                            WriteAdmissionText(path,JsonConvert.SerializeObject(plan));
                        }
                        catch (Exception error)
                        {
                            teamNotice="Team roster could not be saved. Teams are active for this session only.";
                            teamNoticeUntil=Time.realtimeSinceStartup+12f;
                            instance.Logger.LogWarning("Team roster could not be saved. " + error.Message);
                        }
                    }
                    // Old .scores.json files are deliberately left untouched. A
                    // native checkpoint is authoritative even after an interrupted save.
                    return;
                }
                if (plan != null)
                {
                    if (plan.scenario!=key) throw new InvalidOperationException("Saved teams belong to a different championship.");
                    ValidateLockedTeams(scenario,plan);
                }
                ActivateTeams(plan);
            }
        }

        private static void ValidateLockedTeams(RaceScenario scenario, ChampionshipTeams plan,bool draft=false)
        {
            if (plan.scenario!=ScenarioKey(scenario) || scenario.maximumRacerCount!=scenario.numRacersToPadTo)
                throw new InvalidOperationException("The championship roster does not match the event.");
            var humans = !draft && IsPrivateLiveServer && instance.seasonRoster != null
                ? instance.seasonRoster.Select(id=>"H"+id).ToArray() : TeamHumans();
            plan.Validate(scenario.numRacersToPadTo,humans,TeamAiPool(scenario.vehicleTagPattern,scenario.aiTagPattern).Select(p=>p.Id).ToArray(),draft);
        }

        [HarmonyPatch(typeof(GameStateManager),"ServerCreatePaddingAiTeams")]
        private static class TeamPadding
        {
            private static bool Prefix(GameStateManager __instance)
            {
                if (activeTeams == null) return true;
                var scenario=__instance.ChosenRaceScenario;
                var pool=TeamAiPool(scenario.vehicleTagPattern,scenario.aiTagPattern).ToDictionary(p=>p.Id);
                foreach (var team in activeTeams.teams)
                    foreach (string id in team.drivers)
                        if (pool.TryGetValue(id,out var p))
                        {
                            var v=p.vehicle;
                            RacingTeamConfigurationManager.ServerAddPaddingConfig(p.driver.racingTeamID,
                                RacingTeamConfiguration.MakeForAI(p.driver,v.vehicle,p.driver.GetLiveryForVehicle(v),p.skill));
                            teamSkills[p.driver.racingTeamID]=p.skill.name;
                        }
                return false;
            }
        }

        [HarmonyPatch(typeof(RacingTeamConfigurationManager),nameof(RacingTeamConfigurationManager.ServerUpdatePaddingAiVehicleChoice))]
        private static class TeamVehicleSkill
        {
            private static void Prefix(RacingTeamID racingTeamId,ref string aiDescriptorId)
            { if(teamSkills.TryGetValue(racingTeamId,out var skill))aiDescriptorId=skill; }
        }

        [HarmonyPatch(typeof(GameStateManager),"ServerMovePaddingConfigsToPlaying")]
        private static class TeamPlayingKits { private static void Postfix() => ApplyTeamKits(); }
        [HarmonyPatch(typeof(RaceOpener),nameof(RaceOpener.SpawnVehicles),new[]{typeof(StartPositionMode),typeof(StartOrderMode),typeof(RacerData)})]
        private static class TeamRaceKits { private static void Prefix() => ApplyTeamKits(); }
        [HarmonyPatch(typeof(GameStateManager),"FinishPodium")]
        private static class TeamPodiumExit { private static void Postfix() => RestorePersonalKits(); }

        private static void RestorePersonalKits()
        {
            foreach (var entry in personalKits)
            {
                if (!NetworkServer.active || entry.Key == null) continue;
                var config = entry.Key.racingTeamConfiguration;
                config.vehicleLivery.palette = entry.Value.vehicleLivery.palette;
                config.vehicleLivery.symbolIndex = entry.Value.vehicleLivery.symbolIndex;
                config.driverSkinLivery.palette = entry.Value.driverSkinLivery.palette;
                entry.Key.NetworkracingTeamConfiguration = config;
            }
            personalKits.Clear();
        }

        private static void ApplyTeamKits()
        {
            if (activeTeams == null || !NetworkServer.active || ConfigurationManager()==null) return;
            foreach(var entry in PlayingConfigNetIds(ConfigurationManager()))
            {
                if(!teamSeats.TryGetValue(entry.Key,out var seat) || !NetworkIdentity.spawned.TryGetValue(entry.Value,out var net) ||
                   !net.TryGetComponent<RacingTeamConfigurationComponent>(out var component)) continue;
                var team=activeTeams.teams[seat/2];
                var config=component.racingTeamConfiguration;
                if (!config.isAITeam && !personalKits.ContainsKey(component)) personalKits.Add(component,config);
                var palette = TeamPalette(team);
                config.vehicleLivery.palette=palette;
                config.vehicleLivery.symbolIndex=seat+1;
                config.driverSkinLivery.palette=new DriverSkinPalette{color1=palette.primaryColor,color2=palette.secondaryColor,color3=palette.tertiaryColor};
                if(config.isAITeam)
                {
                    var driver=RacingTeamDescriptors.FindByRacingTeamId(entry.Key);
                    if(driver != null)config.racerName=LocText.NonLocalized(AiTeamLabel(driver, activeTeams));
                }
                component.NetworkracingTeamConfiguration=config;
            }
        }
        private static VehiclePalette TeamPalette(ChampionshipTeam team)
        {
            ColorUtility.TryParseHtmlString(kitColours[team.colour], out var primary);
            return new VehiclePalette(primary, team.colour == 10 ? Color.black : Color.white, primary, Color.black);
        }
        // Resolve seated drivers first so even a reserve chosen deep in the picker
        // gets a custom name. Stable ordering keeps hosts, guests and saved rounds aligned.
        private static string AiTeamLabel(RacingTeamDescriptor driver, ChampionshipTeams grid, TeamAiChoice[] choices = null)
        {
            IEnumerable<string> ids = grid.teams.Take(grid.count).SelectMany(t => t.drivers)
                .Where(id => id != null && id.StartsWith("A", StringComparison.Ordinal))
                .OrderBy(id => id, StringComparer.Ordinal);
            if (choices != null) ids = ids.Concat(choices.Select(c => c.Id));
            var available = new List<string>(CustomAiNames);
            string target = "A" + driver.name;
            foreach (string id in ids.Distinct(StringComparer.Ordinal))
            {
                if (available.Count == 0) break;
                uint hash = 2166136261;
                foreach (char c in id) hash = unchecked((hash ^ c) * 16777619);
                int index = (int)(hash % (uint)available.Count);
                if (id == target) return available[index];
                available.RemoveAt(index);
            }
            return driver.driverName.Localize();
        }
    }
}
