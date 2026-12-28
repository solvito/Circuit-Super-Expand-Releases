using CircuitSuperstars.TrackData;
using System.Collections.Generic;
using CircuitSuperstars;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // Compare clocks at equal course progress, including while the ghost is off camera.
    internal sealed class GhostLapClock
    {
        private readonly List<float> progress = new List<float> { 0 };
        private readonly List<float> times = new List<float> { 0 };
        private readonly float duration;

        internal GhostLapClock(float duration) { this.duration = duration; }

        internal void Add(float position, float seconds)
        {
            if (!(position > progress[progress.Count - 1] && position < 1 && seconds >= times[times.Count - 1]
                && seconds < duration) || (position > .8f && seconds < duration * .1f)) return;
            progress.Add(position);
            times.Add(seconds);
        }

        internal string Compare(RacingTeamID team, float elapsed, string subject)
        {
            var path = RacerProgressManager.Instance;
            int index = path == null ? -1 : path.racingTeamIds.IndexOf(team);
            if (index < 0 || progress.Count < 2) return null;
            float p = path.timesOnProgressPath[index].time;
            if (!(p >= 0 && p <= 1)) return null;
            if (p > .8f && elapsed < duration * .1f) p = 0;
            int hi = progress.BinarySearch(p);
            hi = Mathf.Max(1, hi < 0 ? ~hi : hi);
            bool finish = hi == progress.Count;
            float mix = Mathf.InverseLerp(progress[hi-1], finish ? 1 : progress[hi], p);
            float gap = elapsed - Mathf.Lerp(times[hi-1], finish ? duration : times[hi], mix);
            return $"{subject} {Mathf.Abs(gap):0.00} s {(gap >= 0 ? "behind" : "ahead")}";
        }
    }

    internal sealed class PracticeGhostDelta : MonoBehaviour
    {
        private RacingTeamID team;
        private RecordedRace reference;
        private GhostLapClock clock;
        private float best;
        private AutomobilePipeline ghost;
        private RecordedRacePlayer player;
        private GhostMotion motion;

        private void LateUpdate()
        {
            if (clock == null || !PracticePlaybackManager.TryGetCurrentPlaybackData(team, out var id, out var time)
                || !id.Equals(team) || time != best) return;
            if (!player) player = GetComponentInChildren<RecordedRacePlayer>();
            if (!player || player.IsFinished()) return;
            if (!ghost)
            {
                // Playback replaces the vehicle each lap, even for the same personal best.
                var vehicle = player.GetComponentInChildren<AutomobilePipeline>();
                if (!vehicle || vehicle.gameObject.layer != RacingSystemsConfig.Instance.ghostingLayer) return;
                ghost = vehicle;
                motion = new GhostMotion(reference.racerRecordings[0], vehicle);
            }
            motion.Render(player.MillisecondsSincePlaybackStart * .001f);
        }

        internal void SetRecording(RacingTeamID owner, float seconds, RecordedRace recording)
        {
            if (reference == recording && team.Equals(owner)) return;
            team = owner;
            best = seconds;
            reference = recording;
            ghost = null;
            motion = null;
            clock = null;
            var spline = DynamicTrackData.ProgressSpline;
            if (spline == null || recording == null || recording.racerRecordings.Count != 1) return;
            var racer = recording.racerRecordings[0];
            clock = new GhostLapClock(seconds);
            // Native lap recordings contain world positions and millisecond timestamps.
            uint next = 0;
            for (int i = 0; i < racer.positions.Count && i < racer.timeStamps.Count; ++i)
            {
                uint stamp = racer.timeStamps[i];
                if (stamp < next) continue;
                next = stamp + 50;
                var pos = racer.positions[i];
                spline.CalcClosestTimeTo(new Vector2(pos.x, pos.z), out float p, out _);
                clock.Add(p > 1 ? p - 1 : p, stamp * .001f);
            }
        }

        private void OnGUI()
        {
            if (Event.current.type != EventType.Repaint || clock == null || HideHUDWhenEnabled.ShouldHideHud) return;
            var race = RaceManager.Instance;
            if (!race || race.LocalStageId != RaceStageID.Racing || race.RacerData.IsFinished(team)
                || !PracticePlaybackManager.TryGetCurrentPlaybackData(team, out var id, out var time)
                || !id.Equals(team) || time != best || !race.RacerData.LapData.TryGetValue(team, out var lap)
                || lap.lapTimeStart == TimeFormat.InvalidTime || lap.lapTimeStart < 0) return;
            var delta = clock.Compare(team, Mathf.Max(0, race.TimeSinceRaceStart - lap.lapTimeStart), "You");
            if (delta != null) GUI.Label(new Rect(16, Screen.height - 42, 340, 28), $"Ghost {best:0.000} s    {delta}");
        }
    }
}
