using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CircuitSuperstars;
using CircuitSuperstars.ScenarioSetupUi;
using FireUI;
using FireUI.Localization;
using HarmonyLib;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public sealed partial class StandalonePlugin
    {
        private static readonly string[] TopGearPaths = { "Path-A", "Skateboard", "Autocross", "Dog-Agility", "Ninja-Course" };
        private static readonly TimeTrialPlaybackMode[] LocalTopGearGhosts = { TimeTrialPlaybackMode.None, TimeTrialPlaybackMode.PersonalBest };
        private static TimeTrialConfig.VehicleClassesForRoute[] topGearOptions, topGearBestKeys, originalOfflineOptions, extendedOfflineOptions;
        private bool topGearContentRecorded;

        private static void InstallTopGearOfflinePatches(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(GarageDatabase), "GatherVehicles"),
                postfix: new HarmonyMethod(typeof(StandalonePlugin), nameof(FilterSelectableVehicles)));
            Patch(harmony, typeof(GarageVehicleButtonList), "UpdateDisplay", nameof(HideTopGearGarageButtons));
            Patch(harmony, typeof(OnlineTimeTrialRaceScenarioDesigner), "GetOptions", nameof(LocalTopGearOptions));
            Patch(harmony, typeof(OnlineTimeTrialRaceScenarioDesigner), "get_PlaybackModes", nameof(LocalTopGearPlaybackModes));
            Patch(harmony, typeof(OnlineTimeTrialRaceScenarioDesigner), "DisplayLeaderboards", nameof(DisplayLocalTopGearBest));
            Patch(harmony, typeof(OnlineTimeTrialButtonLock), "IsOnlineTimeTrialAvailable", nameof(LocalTopGearAvailable));
            Patch(harmony, typeof(OnlineConnectivityButtonLock), "CheckAvailability", nameof(LocalTopGearConnectivity));
            // The native database reloads only registered offline options. Register
            // these keys without changing the existing celebrity Time Attack UI.
            harmony.Patch(AccessTools.PropertyGetter(typeof(TimeTrialConfig), "OfflineOptions"),
                postfix: new HarmonyMethod(typeof(StandalonePlugin), nameof(RegisterLocalTopGearBests)));
            Patch(harmony, typeof(TimeTrialConfig), "AnyOfflineOptionMatches", nameof(IsLocalTopGearBest));
            Patch(harmony, typeof(BuiltInTimeTrialRaceScenarioDesigner), "GetOptions", nameof(KeepCelebrityTimeAttackOptions));
            harmony.Patch(AccessTools.Method(typeof(RestrictedDlcButtonRestorer), "UpdateButtonVisibility"),
                postfix: new HarmonyMethod(typeof(StandalonePlugin), nameof(LabelLocalTopGearMenu)));
            var refresh = AccessTools.Method(typeof(LeaderboardConnector), "RefreshDisplay",
                new[] { typeof(string), typeof(LeaderboardConnector.LeaderboardView[]) });
            if (refresh == null) throw new MissingMethodException("LeaderboardConnector.RefreshDisplay");
            harmony.Patch(refresh, prefix: new HarmonyMethod(typeof(StandalonePlugin), nameof(SkipTopGearRemoteLeaderboard)));
        }

        private static void FilterSelectableVehicles(List<VehicleDescriptor> __2)
        {
            __2.RemoveAll(v => DlcInventoryUtil.IsTopGearPaidItemId(v.name));
        }

        private static bool HideTopGearGarageButtons(ref bool ___topGearPaidVisible)
        {
            ___topGearPaidVisible = false;
            return true;
        }

        private static TimeTrialConfig.VehicleClassesForRoute[] GetLocalTopGearOptions()
        {
            if (topGearOptions != null) return topGearOptions;
            var track = TrackDescriptors.All.FirstOrDefault(t => t.name == "trivia-track");
            if (track == null || TopGearPaths.Any(p => track.FindPathIndex(p) < 0))
                throw new InvalidOperationException("The installed Top Gear circuit does not contain all five native layouts.");
            var classes = VehicleClassTagConfig.Instance.vehicleClassTags.ToList();
            string[] legacyClasses = { "vehicletag-top-gear-nugget", "vehicletag-top-gear-pickup" };
            classes.RemoveAll(t => t != null && legacyClasses.Contains(t.name));
            if (classes.Any(t => t == null) || classes.Count == 0)
                throw new InvalidOperationException("The native Top Gear vehicle catalogue is empty.");
            topGearOptions = TopGearPaths.Select(p => new TimeTrialConfig.VehicleClassesForRoute {
                eventName = LocText.NonLocalized("Top Gear: " + track.namedPaths[track.FindPathIndex(p)].displayName.Localize()),
                track = track, pathId = p, vehicleClasses = classes.ToArray()
            }).ToArray();
            // Preserve existing personal bests without offering those classes in the designer.
            var registered = classes.Concat(TagDescriptors.All.Where(t => legacyClasses.Contains(t.name))).ToArray();
            topGearBestKeys = topGearOptions.Select(option => {
                option.vehicleClasses = registered;
                return option;
            }).ToArray();
            return topGearOptions;
        }

        private static bool IsLocalTopGear(OnlineTimeTrialRaceScenarioDesigner designer)
        { return IsVerifiedPrivateRuntime && designer != null && designer.timeTrialType == OnlineTimeTrialType.TopGear; }

        private static void LabelLocalTopGearMenu()
        {
            if (!IsVerifiedPrivateRuntime) return;
            foreach (var gate in Resources.FindObjectsOfTypeAll<AvailableIfTopGearPaidObtained>())
            {
                if (gate.gameObject.name != "Top Gear Time Trials Button") continue;
                var binder = gate.GetComponent<TextBinder>();
                if (binder == null) continue;
                foreach (var component in gate.GetComponents<Behaviour>())
                    if (component.GetType().FullName == "I2.Loc.Localize") component.enabled = false;
                binder.SetText("Top Gear Challenges");
            }
        }

        private static bool LocalTopGearOptions(OnlineTimeTrialRaceScenarioDesigner __instance,
            ref TimeTrialConfig.VehicleClassesForRoute[] __result)
        {
            if (!IsLocalTopGear(__instance)) return true;
            __result = GetLocalTopGearOptions(); return false;
        }

        private static bool LocalTopGearPlaybackModes(OnlineTimeTrialRaceScenarioDesigner __instance,
            ref TimeTrialPlaybackMode[] __result)
        {
            if (!IsLocalTopGear(__instance)) return true;
            __result = LocalTopGearGhosts; return false;
        }

        private static bool LocalTopGearAvailable(OnlineTimeTrialButtonLock __instance, ref LocText reason, ref bool __result)
        {
            if (!IsVerifiedPrivateRuntime || __instance.timeTrialType != OnlineTimeTrialType.TopGear) return true;
            __result = playerJoined && GetLocalTopGearOptions().Length == TopGearPaths.Length;
            reason = __result ? null : LocText.NonLocalized("Join a local driver to play Top Gear challenges.");
            return false;
        }

        private static bool LocalTopGearConnectivity(OnlineConnectivityButtonLock __instance,
            ref LocText unavailableReason, ref IButtonLock.AvailablityResponse __result)
        {
            if (!IsVerifiedPrivateRuntime || __instance.GetComponent<AvailableIfTopGearPaidObtained>() == null) return true;
            unavailableReason = null;
            __result = IButtonLock.AvailablityResponse.Available;
            var tip = __instance.GetComponent<SetTipOnSelected>();
            if (tip != null) tip.TipOverride = LocText.NonLocalized("Local challenges with your personal-best ghosts. Official leaderboards are unavailable offline.");
            return false;
        }

        private static bool SkipTopGearRemoteLeaderboard(LeaderboardConnector __instance)
        {
            if (!IsVerifiedPrivateRuntime) return true;
            return !Resources.FindObjectsOfTypeAll<OnlineTimeTrialRaceScenarioDesigner>()
                .Any(d => IsLocalTopGear(d) && d.leaderboardDisplay == __instance);
        }

        private static bool DisplayLocalTopGearBest(OnlineTimeTrialRaceScenarioDesigner __instance,
            TrackDescriptor track, string pathId, TagDescriptor vehicleClassTag)
        {
            if (!IsLocalTopGear(__instance)) return true;
            if (__instance.leaderboardDisplay == null) return false;
            var rows = new List<LeaderboardEntryDisplayData>();
            var player = LocalPlayerManager.ProfileContextPlayer;
            if (player != null && track != null && vehicleClassTag != null)
            {
                var best = TimeTrialDatabase.FindBestForLocalBuiltIn(player.RacingTeamID, new TimeTrialKey(track, pathId, vehicleClassTag));
                if (best.lapTimeSeconds != TimeFormat.InvalidTime && best.recording != null)
                    rows.Add(new LeaderboardEntryDisplayData { playFabLeaderboardEntry = new PlayFabLeaderboardEntry {
                        displayName = "Personal best", leaderboardPosition = 1,
                        statisticValue = TimeTrialUtil.SecondsToStatistic(best.lapTimeSeconds)
                    }});
            }
            __instance.leaderboardDisplay.DisplayNonDestructive(rows);
            return false;
        }

        private static void RegisterLocalTopGearBests(ref TimeTrialConfig.VehicleClassesForRoute[] __result)
        {
            if (!IsVerifiedPrivateRuntime) return;
            if (originalOfflineOptions == null) originalOfflineOptions = __result ?? new TimeTrialConfig.VehicleClassesForRoute[0];
            if (extendedOfflineOptions == null)
            {
                var routes = originalOfflineOptions.ToList();
                GetLocalTopGearOptions();
                foreach (var option in topGearBestKeys)
                {
                    int index = routes.FindIndex(r => r.track == option.track && r.pathId == option.pathId);
                    if (index < 0) routes.Add(option);
                    else
                    {
                        var existing = routes[index];
                        existing.vehicleClasses = (existing.vehicleClasses ?? new TagDescriptor[0]).Concat(option.vehicleClasses).Distinct().ToArray();
                        routes[index] = existing;
                    }
                }
                extendedOfflineOptions = routes.ToArray();
            }
            __result = extendedOfflineOptions;
        }

        private static bool KeepCelebrityTimeAttackOptions(ref TimeTrialConfig.VehicleClassesForRoute[] __result)
        {
            if (!IsVerifiedPrivateRuntime) return true;
            var registered = TimeTrialConfig.Instance.OfflineOptions;
            __result = originalOfflineOptions; return false;
        }

        private static bool IsLocalTopGearBest(TimeTrialKey timeTrialKey, ref bool __result)
        {
            if (!IsVerifiedPrivateRuntime) return true;
            GetLocalTopGearOptions();
            if (!topGearBestKeys.Any(o => o.Matches(timeTrialKey))) return true;
            __result = true; return false;
        }

        private void RecordTopGearContent()
        {
            if (topGearContentRecorded) return;
            var options = GetLocalTopGearOptions();
            var registry = TimeTrialConfig.Instance.OfflineOptions;
            foreach (var option in options)
                foreach (var tag in option.vehicleClasses)
                    if (!registry.Any(r => r.Matches(new TimeTrialKey(option.track, option.pathId, tag))))
                        throw new InvalidOperationException("A local Top Gear personal-best key is not registered for saving/reloading.");
            WriteAdmissionFile(Path.Combine(evidence, "top-gear-content.json"), new {
                schemaVersion = 1, status = "passed", track = options[0].track.name,
                layouts = options.Select(o => new { o.pathId, name = o.track.namedPaths[o.track.FindPathIndex(o.pathId)].displayName.Localize(),
                    vehicleClasses = o.vehicleClasses.Select(t => t.name).ToArray() }).ToArray(),
                cars = VehicleDescriptors.All.Where(v => v.name == "top-gear-vehicle-nugget" || v.name == "top-gear-vehicle-pickup")
                    .Select(v => new { id = v.name, hasPrefab = v.vehiclePrefab != null }).ToArray(),
                localBestRegistryComplete = true, officialLeaderboardEnabled = false,
                scope = "Native content/catalogue and offline best-key registration. Driving, course completion and ghost reload require separate verification."
            });
            topGearContentRecorded = true;
        }
    }
}
