using System;
using System.Globalization;
using BepInEx.Logging;
using CircuitSuperstars;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // Read-only proof telemetry, called only for the guarded package session.
    // No input, physics, progress, lap-clock or transform state is written.
    internal sealed class ProofProgressObserver
    {
        private float nextPoll;
        private float nextPose;
        private RaceManager observedRace;
        private string previousProgress;
        private bool failed;

        public void Poll(string trackId, ManualLogSource log)
        {
            if (failed || Time.unscaledTime < nextPoll) return;
            nextPoll = Time.unscaledTime + 0.2f;
            var race = RaceManager.Instance;
            var progress = RacerProgressManager.Instance;
            if (race == null || progress == null || race.RacerData == null || progress.racingTeamIds.Count != 1
                || progress.lastCheckpoints.Count != 1 || progress.lapAdjustedCheckpoints.Count != 1
                || progress.timesOnProgressPath.Count != 1) return;
            try
            {
                if (!ReferenceEquals(observedRace, race))
                {
                    observedRace = race;
                    previousProgress = null;
                    log.LogInfo("Proof race instance observed: track=" + trackId + "; scene=" + race.gameObject.scene.handle);
                }
                var team = progress.racingTeamIds[0];
                RacerLapDatum lap;
                if (!race.RacerData.LapData.TryGetValue(team, out lap)) return;
                string state = "stage=" + race.LocalStageId + "; checkpoint=" + progress.lastCheckpoints[0]
                    + "; adjusted=" + progress.lapAdjustedCheckpoints[0] + "; lap=" + lap.currentLapNumber
                    + "; recorded laps=" + race.RacerData.AllLapTimes.Count
                    + "; last lap=" + F(lap.lastLapTime) + "; finished=" + race.RacerData.IsFinished(team);
                if (state != previousProgress)
                {
                    log.LogInfo("Proof progress: " + state);
                    previousProgress = state;
                }
                if (Time.unscaledTime < nextPose) return;
                nextPose = Time.unscaledTime + .25f;
                var racer = race.RacerData.RacerIDs[team];
                AutomobilePipeline car;
                if (!racer.TryGetComponent<AutomobilePipeline>(out car) || car == null) return;
                var position = car.cachedTransform.position;
                var velocity = car.cachedRigidbody.velocity;
                var input = car.playerInput;
                string surface = "none", collider = "none";
                RaycastHit hit;
                if (Physics.Raycast(position + Vector3.up * 2, Vector3.down, out hit, 10,
                    RacingSystemsConfig.Instance.wheelRaycastLayerMask, QueryTriggerInteraction.Ignore))
                {
                    collider = hit.collider.name;
                    var mapping = hit.collider.GetComponent<DrivingSurfaceMaterialComponent>();
                    surface = mapping != null && mapping.surfaceMaterialDescriptor != null ? mapping.surfaceMaterialDescriptor.name : "unmapped";
                }
                log.LogInfo("Proof pose: xyz=" + F(position.x) + "," + F(position.y) + "," + F(position.z)
                    + "; yaw=" + F(car.cachedTransform.eulerAngles.y)
                    + "; route time=" + F(progress.timesOnProgressPath[0].time)
                    + "; velocity=" + F(velocity.x) + "," + F(velocity.y) + "," + F(velocity.z)
                    + "; throttle=" + F(input.Throttle) + "; brake=" + F(input.Brake) + "; steer=" + F(input.Steer)
                    + "; respawn=" + input.Respawn
                    + "; reset-prompt=" + (RespawnManagerServer.Instance != null && RespawnManagerServer.Instance.ShouldPromptRespawnFor(team))
                    + "; center-ray surface=" + surface + "; center-ray collider=" + collider
                    + "; realtime=" + F(Time.realtimeSinceStartup));
            }
            catch (Exception error)
            {
                failed = true;
                log.LogWarning("Read-only proof telemetry disabled after error: " + error.Message);
            }
        }

        private static string F(float value) { return value >= float.MaxValue / 2 ? "unset" : value.ToString("0.###", CultureInfo.InvariantCulture); }
    }
}
