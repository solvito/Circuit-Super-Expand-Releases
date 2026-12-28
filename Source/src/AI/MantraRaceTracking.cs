using CircuitSuperstars;
using CircuitSuperstars.NetworkPhysics;
using HarmonyLib;
using Mirror;
using System;
using System.Collections.Generic;
using UnityEngine;

namespace CircuitSuperExpand.AI
{
    public sealed partial class NativeCircuitAiPlugin
    {
        // The native target and PID modules both consume these lists later in the same step.
        // A dedicated server can simulate several steps before the next rendered transform.
        [HarmonyPatch(typeof(RacerAiManager), "CalcVehicleVelocitiesForAllAi")]
        private static class DedicatedPlanningPose
        {
            private static void Postfix(RacerAiManager __instance, List<RacerAiManager.Vehicle3DVectors> ___allVehicle3DVectors,
                List<RacerAiManager.Vehicle2DVectors> ___allVehicle2DVectors, List<RacerAiManager.VehicleVelocity> ___allVehicleVelocities)
            {
                if (instance == null || !NetworkServer.active || NetworkClient.active) return;
                for (int i = 0; i < __instance.GetNumAi(); i++)
                {
                    var car = Find(__instance, i);
                    if (car == null || !car.DedicatedPose) continue;
                    var body = car.Car.cachedRigidbody;
                    var rotation = body.rotation;
                    var position = body.position;
                    var forward = rotation * Vector3.forward;
                    var right = rotation * Vector3.right;
                    ___allVehicle3DVectors[i] = new RacerAiManager.Vehicle3DVectors {
                        position = position, forward = forward, right = right, up = rotation * Vector3.up };
                    ___allVehicle2DVectors[i] = new RacerAiManager.Vehicle2DVectors {
                        position = new Vector2(position.x, position.z), forward = new Vector2(forward.x, forward.z).normalized,
                        right = new Vector2(right.x, right.z).normalized };

                    // Keep the native inverse-transform scaling for local speed. Express velocity
                    // in the body's current orientation before applying that transform.
                    var transform = car.Car.cachedTransform;
                    var velocity = ___allVehicleVelocities[i];
                    var localVelocity = transform.InverseTransformVector(transform.rotation * (Quaternion.Inverse(rotation) * velocity.velocity));
                    velocity.speed = localVelocity.magnitude;
                    velocity.forwardSpeed = localVelocity.z;
                    ___allVehicleVelocities[i] = velocity;
                }
            }
        }

        private uint localTraceTick, traceSegmentStart;
        private int tracedMantras;
        private string traceScenarioId;
        private ulong traceScenarioFront, traceScenarioBack;
        private string ScenarioId(RaceScenario scenario)
        {
            if (scenario == null) return null;
            var id = scenario.id;
            if (traceScenarioId == null || traceScenarioFront != id.front || traceScenarioBack != id.back)
            {
                traceScenarioFront = id.front;
                traceScenarioBack = id.back;
                traceScenarioId = id.front.ToString("x16") + id.back.ToString("x16");
            }
            return traceScenarioId;
        }
        [HarmonyPatch(typeof(PhysicsServer), "BeginNetworkedPhysics")]
        private static class MantraTraceSegment
        {
            private static void Postfix(PhysicsServer __instance)
            {
                if (instance != null && !NetworkClient.active) instance.traceSegmentStart = __instance.LastSimulatedTickNumber;
            }
        }

        [HarmonyPatch(typeof(CSup_PostPhysicsUpdate), "ExecuteInternal")]
        private static class MantraPostPhysicsTrace
        {
            private static void Postfix()
            {
                if (instance == null || instance.tracedMantras == 0 || !NetworkServer.active) return;
                var race = RaceManager.Instance;
                var manager = RacerAiManager.Instance;
                var progress = RacerProgressManager.Instance;
                if (manager == null || progress == null || race == null || race.RacerData == null ||
                    (race.LocalStageId != RaceStageID.Racing && race.LocalStageId != RaceStageID.RaceFinalizing)) return;
                // On the pinned server this hook runs inside SimulateFrame, before the caller commits
                // its consecutive tick number. Local Free Race uses an independent step sequence.
                uint tick;
                if (NetworkClient.active) tick = ++instance.localTraceTick;
                else
                {
                    if (PhysicsServer.Instance == null || CSup_PhysicsAutoExecute.Enabled) return;
                    tick = PhysicsServer.Instance.LastSimulatedTickNumber + 1;
                }
                var state = GameStateManager.Instance;
                if (state == null) return;
                var scenarioId = instance.ScenarioId(state.ChosenRaceScenario);
                int eventIndex = state.IndexInRaceScenario;
                for (int i = 0; i < manager.GetNumAi(); i++)
                {
                    var car = Find(manager, i);
                    if (car == null || !car.TraceMantra || car.TraceFailed) continue;
                    try { car.CaptureTick(race, manager, progress, i, tick, scenarioId, eventIndex); }
                    catch (Exception error)
                    {
                        car.TraceFailed = true;
                        instance.Logger.LogWarning("Mantra tick trace stopped for car " + car.Car.netId + ". " + error.Message);
                    }
                }
            }
        }

        private struct MantraTick
        {
            public string kind { get { return "mantra-tick"; } }
            public uint tick, segmentStartTick, netId;
            public int eventIndex, lap, checkpoint, lane, corner, contacts, recoveries;
            public float progress, x, z, vx, vz, forwardX, forwardZ, targetX, targetZ;
            public float station, lateral, steer, throttle, brake, targetSpeed, planningPoseDelta, lastLapTime, routeLength, planX, planZ;
            public float? entryStation, apexStation, exitStation;
            public string route, routeSha256, planSha256, stage, scenarioId;
            public bool defending, ghosted, nudge, cornerContact, traffic;
        }

        private sealed partial class CircuitCar
        {
            internal readonly bool DedicatedPose, TraceMantra;
            internal bool TraceFailed;
            internal float TraceStation, TraceLateral, TracePlanningDelta, TracePlanLength;
            internal Vector3 TracePlanPosition;
            internal string TracePlanSha;
            internal Vector3 PlanningPosition { get { return DedicatedPose ? Car.cachedRigidbody.position : Car.cachedTransform.position; } }

            internal void CaptureTick(RaceManager race, RacerAiManager manager, RacerProgressManager progress, int index, uint tick,
                string scenarioId, int eventIndex)
            {
                var team = manager.GetId(index);
                int pi = progress.racingTeamIds.IndexOf(team);
                if (pi < 0 || pi >= progress.lastCheckpoints.Count || pi >= progress.timesOnProgressPath.Count ||
                    !race.RacerData.LapData.TryGetValue(team, out var lap)) return;
                var body = Car.cachedRigidbody;
                var position = body.position;
                var forward = body.rotation * Vector3.forward;
                var velocity = body.velocity;
                var target = manager.GetDriveTarget(index);
                var spline = manager.GetDrivingSpline(index);
                var active = MantraSoloActive ? MantraSoloLine : (Traffic.defending ? DefensiveLines : TrafficLines)[Traffic.lane + 1];
                var mode = manager.GetMode(index);
                string route = PitExitLineActive || mode == RacerAiMode.ExitPit ? "pit-exit" : mode == RacerAiMode.Pit ? "pit" :
                    StartLineActive ? "start" : MantraSoloActive ? "solo" : Traffic.lane == 0 ? "main" : Traffic.defending ? "defending" : "passing";
                var actualLine = mode == RacerAiMode.Race && !StartLineActive && !PitExitLineActive && active != null &&
                    ReferenceEquals(spline, active.Spline) ? active.Sha256 : null;
                var inputs = Car.playerInput;
                telemetry.TryWrite(new MantraTick {
                    tick = tick, segmentStartTick = DedicatedPose ? instance.traceSegmentStart : 0,
                    netId = Car.netId, scenarioId = scenarioId, eventIndex = eventIndex,
                    lap = lap.currentLapNumber, lastLapTime = lap.lastLapTime, checkpoint = progress.lastCheckpoints[pi],
                    stage = race.LocalStageId == RaceStageID.Racing ? "Racing" : "RaceFinalizing",
                    progress = progress.timesOnProgressPath[pi].time, station = TraceStation, lateral = TraceLateral,
                    planX = TracePlanPosition.x, planZ = TracePlanPosition.z, routeLength = TracePlanLength, planSha256 = TracePlanSha,
                    entryStation = DrivingCorner.id >= 0 ? (float?)DrivingCorner.entryStation : null,
                    apexStation = DrivingCorner.id >= 0 ? (float?)DrivingCorner.apexStation : null,
                    exitStation = DrivingCorner.id >= 0 ? (float?)DrivingCorner.exitStation : null,
                    x = position.x, z = position.z, vx = velocity.x, vz = velocity.z, forwardX = forward.x, forwardZ = forward.z,
                    targetX = target.targetSteerPosition.x, targetZ = target.targetSteerPosition.y,
                    targetSpeed = Control.targetSpeed, steer = inputs.Steer, brake = inputs.Brake, throttle = inputs.Throttle,
                    route = route, routeSha256 = actualLine, lane = Traffic.lane, defending = Traffic.defending,
                    corner = DrivingCorner.id, nudge = Traffic.nudge, cornerContact = Traffic.cornerContact,
                    traffic = Traffic.lane != 0 || Traffic.lead >= 0 || Traffic.defending || Traffic.reverse || Traffic.nudge ||
                        Traffic.pushTraffic || Traffic.holdGridLane || Traffic.cornerTraffic || Traffic.cornerFollowing ||
                        Traffic.cornerContact || Traffic.blockedByDefender || QueueManoeuvre || ContactMonitor.CarContactActive,
                    contacts = contacts, recoveries = recoveries, ghosted = Car.gameObject.layer == RacingSystemsConfig.Instance.ghostingLayer,
                    planningPoseDelta = TracePlanningDelta
                });
            }
        }
    }
}
