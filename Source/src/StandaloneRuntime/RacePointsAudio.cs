using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using CircuitSuperstars;
using FMOD.Studio;
using HarmonyLib;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal static class RacePointsAudio
    {
        internal static readonly AccessTools.FieldRef<RaceLeaderboard, List<RaceLeaderboardEntry>> Entries =
            AccessTools.FieldRefAccess<RaceLeaderboard, List<RaceLeaderboardEntry>>("leaderboardEntries");
        private static readonly AccessTools.FieldRef<RaceLeaderboard, EventInstance> Sound =
            AccessTools.FieldRefAccess<RaceLeaderboard, EventInstance>("pointCountSoundInstance");

        private sealed class Playback
        {
            internal IEnumerator Routine;
            internal bool Playing;
        }

        private static readonly ConditionalWeakTable<RaceLeaderboard, Playback> Active =
            new ConditionalWeakTable<RaceLeaderboard, Playback>();

        internal static void Install(Harmony harmony)
        {
            Patch(harmony, "PointCountCoroutine", nameof(ReplacePointCountCoroutine));
            Patch(harmony, nameof(RaceLeaderboard.CloseLeaderboard), nameof(CancelPlayback));
            Patch(harmony, nameof(RaceLeaderboard.DisableEntries), nameof(CancelPlayback));
            Patch(harmony, nameof(RaceLeaderboard.ClearEntries), nameof(CancelPlayback));
            Patch(harmony, "OnDisable", nameof(CancelPlayback));
            var showLoading = AccessTools.DeclaredMethod(typeof(LoadingScreen), nameof(LoadingScreen.ShowThenRun))
                ?? throw new MissingMethodException(typeof(LoadingScreen).FullName, nameof(LoadingScreen.ShowThenRun));
            harmony.Patch(showLoading, prefix: new HarmonyMethod(typeof(RacePointsAudio), nameof(StopBeforeSceneLoad)));
        }

        private static void Patch(Harmony harmony, string method, string prefix)
        {
            var target = AccessTools.DeclaredMethod(typeof(RaceLeaderboard), method)
                ?? throw new MissingMethodException(typeof(RaceLeaderboard).FullName, method);
            harmony.Patch(target, prefix: new HarmonyMethod(typeof(RacePointsAudio), prefix));
        }

        internal static bool ReplacePointCountCoroutine(RaceLeaderboard __instance, ref IEnumerator __result)
        {
            CancelPlayback(__instance);
            var playback = new Playback();
            __result = playback.Routine = PlayDuringPointCount(__instance, playback);
            Active.Add(__instance, playback);
            return false;
        }

        internal static void CancelPlayback(RaceLeaderboard __instance)
        {
            if (__instance == null || !Active.TryGetValue(__instance, out var playback)) return;
            Active.Remove(__instance);
            __instance.StopCoroutine(playback.Routine);
            SetPlaying(__instance, playback, false);
        }

        internal static void StopBeforeSceneLoad()
        {
            var viewport = ViewportManager.Instance;
            if (viewport == null || viewport.raceUI == null) return;
            var raceUI = viewport.raceUI;
            CancelPlayback(raceUI.numLapsPostRaceDisplay);
            CancelPlayback(raceUI.bestLapTimePostRaceDisplay);
            CancelPlayback(raceUI.pointsPostRaceDisplay);
        }

        private static IEnumerator PlayDuringPointCount(RaceLeaderboard leaderboard, Playback playback)
        {
            var entries = Entries(leaderboard);
            var animation = GetAnimationState(entries);
            while (!LoadingScreen.IsActive && animation != RacerTableUtil.TableAnimationState.Finished)
            {
                SetPlaying(leaderboard, playback, animation == RacerTableUtil.TableAnimationState.Running);
                yield return null;
                animation = GetAnimationState(entries);
            }
            SetPlaying(leaderboard, playback, false);
            Active.Remove(leaderboard);
        }

        private static RacerTableUtil.TableAnimationState GetAnimationState(List<RaceLeaderboardEntry> entries)
        {
            var state = RacerTableUtil.TableAnimationState.Finished;
            foreach (var entry in entries)
            {
                if (entry == null || entry.pointsText == null || !entry.pointsText.isActiveAndEnabled) continue;
                if (entry.AnimationState == RacerTableUtil.TableAnimationState.Running)
                    return RacerTableUtil.TableAnimationState.Running;
                if (entry.AnimationState == RacerTableUtil.TableAnimationState.Stopped)
                    state = RacerTableUtil.TableAnimationState.Stopped;
            }
            return state;
        }

        private static void SetPlaying(RaceLeaderboard leaderboard, Playback playback, bool playing)
        {
            if (playback.Playing == playing) return;
            playback.Playing = playing;
            var sound = Sound(leaderboard);
            if (!sound.isValid()) return;
            // The native OnDisable still releases its own FMOD instance.
            if (playing) sound.start();
            else sound.stop(STOP_MODE.IMMEDIATE);
        }
    }
}
