using System;
using CircuitSuperExpand.RuntimeIntegration;
using CircuitSuperstars;
using FireCore;
using UnityEngine;

namespace CircuitSuperExpand.AI
{
    public sealed partial class NativeCircuitAiPlugin
    {
        private sealed class GhostFrame
        {
            public float seconds, routeTime, x, y, z, fx, fz, throttle, brake, steer;
            public Vector3 Position => new Vector3(x, y, z);
        }

        private sealed class EditorLapGhost
        {
            public string track, vehicle, sha256, error;
            public float seconds;
            public bool compatible;
            public GhostFrame[] samples;
        }

        private GameObject ghostRoot;
        private RacerRecording ghostRecording;
        private RacerRecordingPlayer ghostPlayer;
        private GhostLapClock ghostClock;
        private GhostMotion ghostMotion;
        private float ghostElapsed;
        private int ghostSubTickFrames;
        private int ghostLap = -1, ghostLaps, ghostFrames, ghostMeshes, ghostLayer, ghostDeltaFrames;
        private float ghostStart = -1;
        private bool ghostInitialized;
        private string ghostStatus, ghostHud;

        private void CreateEditorGhost(EditorLapGhost replay, RacingTeamID team, Vector3 origin)
        {
            if (!RacingTeamConfigurationManager.TryGetPlayingConfig(team, out var config))
                throw new InvalidOperationException("Missing vehicle configuration");
            var frames = replay.samples;
            ghostClock = new GhostLapClock(replay.seconds);
            // A separate dropped configuration keeps the ghost out of the live racer list.
            var recording = new RacerRecording(RacingTeamID.MakeUnique(), RecordedRacingTeamConfiguration.Make(config),
                -1, RacerRecording.OptionalColumnFlag.None);
            recording.events.Add(new RacerRecordingEvent(RacerRecordingEventType.RecordingStart, 0));
            for (int i = 0; i < frames.Length; ++i)
            {
                var f = frames[i];
                if (f == null || !(f.seconds >= 0) || (i > 0 && f.seconds < frames[i-1].seconds))
                    throw new InvalidOperationException("Invalid recording timestamps");
                uint stamp = i == 0 ? 0 : (uint)Mathf.RoundToInt(f.seconds * 1000);
                if (i > 0 && stamp <= recording.timeStamps[recording.timeStamps.Count-1]) continue;
                var a = frames[Mathf.Max(0, i-1)];
                var b = frames[Mathf.Min(frames.Length-1, i+1)];
                Vector3 velocity = (b.Position - a.Position) / Mathf.Max(.001f, b.seconds - a.seconds);
                Vector3 forward = new Vector3(f.fx, 0, f.fz);
                if (forward.sqrMagnitude < .001f) forward = velocity;
                var rotation = forward.sqrMagnitude > .001f ? Quaternion.LookRotation(forward) : Quaternion.identity;
                var input = new AutomobileInputs();
                input.throttle.AsFloat = f.throttle;
                input.brake.AsFloat = f.brake;
                input.steer.AsFloat = f.steer;
                // The first archive sample often arrives a tick after the start line.
                // Back-project only the missing fraction, keeping all sample times intact.
                if (i == 0 && f.seconds >= .001f && f.seconds <= .1f)
                {
                    recording.timeStamps.Add(0);
                    recording.positions.Add(origin + f.Position - velocity * f.seconds);
                    recording.rotations.Add(rotation);
                    recording.velocities.Add(velocity);
                    recording.angularVelocities.Add(Vector3.zero);
                    recording.inputs.Add(input);
                    stamp = (uint)Mathf.RoundToInt(f.seconds * 1000);
                }
                recording.timeStamps.Add(stamp);
                recording.positions.Add(origin + f.Position);
                recording.rotations.Add(rotation);
                recording.velocities.Add(velocity);
                recording.angularVelocities.Add(Vector3.zero);
                recording.inputs.Add(input);
                ghostClock.Add(f.routeTime, f.seconds);
            }
            if (recording.timeStamps.Count < 2) throw new InvalidOperationException("Incomplete lap");
            ghostRoot = new GameObject("Personal best lap ghost");
            ghostRecording = recording;
            ghostStatus = "Ready";
        }

        private void UpdateEditorGhost(RaceManager race, CircuitCar car)
        {
            var replay = benchmark.editorGhost;
            if (car == null || replay == null) return;
            try
            {
                var team = benchmark.editorPlayerRace ? LocalPlayerManager.States[0].RacingTeamID
                    : car.Car.cachedRacingTeamIDComponent.RacingTeamId;
                if (!ghostInitialized)
                {
                    ghostInitialized = true;
                    ghostStatus = replay.error ?? "No qualified best lap for this circuit and car";
                    if (replay.samples == null || replay.samples.Length < 2 || replay.seconds <= 0 ||
                        replay.track != benchmark.track || replay.vehicle != benchmark.vehicle) return;
                    CreateEditorGhost(replay, team, car.Origin);
                }
                if (!ghostRoot) return;
                if (race.LocalStageId != RaceStageID.Racing || race.RacerData.IsFinished(team) ||
                    !race.RacerData.LapData.TryGetValue(team, out var lap) || lap.currentLapNumber < 1 || lap.lapTimeStart == TimeFormat.InvalidTime || lap.lapTimeStart < 0)
                {
                    StopGhostPlayback();
                    ghostHud = null;
                    return;
                }
                float elapsed = Mathf.Max(0, race.TimeSinceRaceStart - lap.lapTimeStart);
                string comparison = ghostClock.Compare(team, elapsed, benchmark.editorPlayerRace ? "You" : "AI");
                if (comparison != null) ghostDeltaFrames++;
                ghostHud = $"Lap {lap.currentLapNumber}    Best {replay.seconds:0.000} s{(replay.compatible ? "" : " (older layout)")}    " + comparison;
                if (elapsed > replay.seconds)
                {
                    StopGhostPlayback();
                    return;
                }
                if (ghostPlayer == null || ghostLap != lap.currentLapNumber || ghostStart != lap.lapTimeStart)
                {
                    StopGhostPlayback();
                    ghostLap = lap.currentLapNumber;
                    ghostStart = lap.lapTimeStart;
                    ghostLaps++;
                    ghostPlayer = new RacerRecordingPlayer(ghostRecording, ghostRoot.transform, RecordedRacePlaybackMode.Ghosts, false);
                    ghostPlayer.StepForward(0);
                    var vehicle = ghostRoot.GetComponentInChildren<AutomobilePipeline>();
                    if (!vehicle || vehicle.gameObject.layer != RacingSystemsConfig.Instance.ghostingLayer)
                        throw new InvalidOperationException("Native ghost layer unavailable");
                    ghostMotion = new GhostMotion(ghostRecording, vehicle);
                    ghostLayer = vehicle.gameObject.layer;
                    ghostMeshes = vehicle.GetComponentsInChildren<Renderer>().Length;
                }
                ghostElapsed = elapsed;
                ghostPlayer.StepForward(Mathf.RoundToInt(elapsed * 1000));
                ghostFrames++;
            }
            catch (Exception e)
            {
                ReleaseEditorGhost();
                ghostStatus = "Ghost unavailable: " + e.Message;
                ghostHud = null;
                Logger.LogWarning(e);
            }
        }

        private void OnGUI()
        {
            DrawSpectatorNames();
            if (benchmark?.editorGhost == null || benchmarkCompleted || !ghostInitialized || HideHUDWhenEnabled.ShouldHideHud) return;
            var bounds = spectatorViews.Count > 0 ? spectatorViews[0].Output.pixelRect : new Rect(0,0,Screen.width,Screen.height);
            GUI.Label(new Rect(bounds.x + 12, Screen.height - bounds.yMin - 54, bounds.width - 24, 48), ghostHud ?? ghostStatus);
        }

        private void LateUpdate()
        {
            ghostMotion?.Render(ghostElapsed);
        }

        private void StopGhostPlayback()
        {
            if (ghostMotion != null) ghostSubTickFrames += ghostMotion.SubTickFrames;
            ghostMotion = null;
            ghostPlayer?.CancelPlayback();
            ghostPlayer = null;
        }

        private void ReleaseEditorGhost()
        {
            StopGhostPlayback();
            if (ghostRoot) Destroy(ghostRoot);
            ghostRoot = null;
            ghostRecording = null;
        }
    }
}
