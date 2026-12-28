using System;
using System.Linq;
using CircuitSuperstars;
using CircuitSuperstars.NetworkPhysics;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public sealed partial class StandalonePlugin
    {
        private static bool PrivatePitProbeEnabled { get { return context != null && context.privateLiveTest
            && Environment.GetEnvironmentVariable("CSE_PRIVATE_PIT_PROBE") == "1"; } }
        private static bool EnhancedPitProbe => PrivatePitProbeEnabled &&
            Environment.GetEnvironmentVariable("CSE_ENHANCED_PIT_PROBE") == "1";
        private static bool PartialPitProbe => EnhancedPitProbe &&
            Environment.GetEnvironmentVariable("CSE_PARTIAL_PIT_PROBE") == "1";
        private static bool ResumePitProbe => EnhancedPitProbe &&
            Environment.GetEnvironmentVariable("CSE_RESUME_PIT_PROBE") == "1";
        private Vector3 probeExit;
        private float departureFuel;
        private AutomobilePipeline secondProbeCar;
        private string firstSteps = "", secondSteps = "";
        private bool overlappingSteps;
        private float StartFuel(AutomobilePipeline car) => EnhancedPitProbe && !PartialPitProbe && car == pitProbeCar ? .30f : .25f;
        private void ObserveProbeCar(AutomobilePipeline car, ref string steps)
        {
            var stage = PitService.For(car).Stage;
            if (stage != PitStage.Waiting && !steps.EndsWith(stage.ToString())) steps += stage.ToString();
            var c = car.condition;
            if (c.BodyHealth < 1 && (c.Fuel > StartFuel(car) + .001f || c.TireHealth > .251f)) overlappingSteps = true;
            if (PartialPitProbe) return;
            if (car == pitProbeCar && c.Fuel > .301f && c.TireHealth < .995f) overlappingSteps = true;
            if (car == secondProbeCar && c.TireHealth > .251f && c.Fuel < .999f) overlappingSteps = true;
        }
        private void PlaceProbeCar(AutomobilePipeline car, PitCrew crew, bool fuelFirst, float offset = 0)
        {
            if (EnhancedPitProbe)
                PitService.For(car).TryEdit(PitPlan.Player(PartialPitProbe || offset != 0 || fuelFirst));
            car.condition.Fuel = StartFuel(car); car.condition.BodyHealth = .25f; car.condition.TireHealth = .25f;
            MoveProbeCar(car, crew, offset);
        }
        private static void MoveProbeCar(AutomobilePipeline car, PitCrew crew, float offset)
        {
            car.cachedRigidbody.position = crew.transform.position + Vector3.up * .2f + crew.transform.forward * offset;
            car.cachedRigidbody.rotation = crew.transform.rotation;
            car.cachedRigidbody.velocity = Vector3.zero;
            car.cachedRigidbody.angularVelocity = Vector3.zero;
            PhysicsServer.Instance.ServerOnTeleportRigidbody(car.netId);
        }
        private int resumeStep;
        private float laneOffset, pausedRepair;
        private bool resetAfterExit;
        private void CheckResume(PitManager pits)
        {
            var car = pitProbeCar;
            var crew = pits.PitCrewsByRacingTeamID[car.RacingTeamId];
            var stop = PitService.For(car);
            bool inLane = pits.IsRacerInPitLane(car.RacingTeamId);
            if (resumeStep == 0 && inLane && !stop.Locked && stop.Request.FuelFirst &&
                stop.TryEdit(PitPlan.Player(false)))
            {
                MoveProbeCar(car, crew, 0);
                resumeStep++;
            }
            else if (resumeStep == 1 && stop.Stage == PitStage.Repair && car.condition.BodyHealth > .32f)
            {
                pausedRepair = car.condition.BodyHealth;
                MoveProbeCar(car, crew, laneOffset * 1.5f);
                resumeStep++;
            }
            else if (resumeStep == 2 && inLane && stop.Stage == PitStage.Waiting && stop.Locked &&
                Math.Abs(car.condition.BodyHealth - pausedRepair) < .015f)
            {
                MoveProbeCar(car, crew, 0);
                resumeStep++;
            }
            else if (resumeStep == 3 && stop.Stage == PitStage.Fuel && car.condition.Fuel > .34f && car.condition.Fuel < .44f)
            {
                departureFuel = car.condition.Fuel;
                MoveProbeCar(car, crew, laneOffset);
                resumeStep++;
            }
            else if (resumeStep == 4 && inLane && stop.Stage == PitStage.Waiting &&
                stop.LockedPlan.AddPercent == 100 && stop.LockedPlan.Change && !stop.TryEdit(default) &&
                Math.Abs(car.condition.Fuel - departureFuel) < .015f)
            {
                MoveProbeCar(car, crew, 0);
                resumeStep++;
            }
            else if (resumeStep == 5 && inLane && stop.Stage == PitStage.Ready && stop.Locked)
            {
                car.cachedRigidbody.position = probeExit;
                PhysicsServer.Instance.ServerOnTeleportRigidbody(car.netId);
                resumeStep++;
            }
            else if (resumeStep == 6 && !inLane && !stop.Locked && !stop.Request.Specified)
                resetAfterExit = true;
        }
        private double pitProbeStart = -1;
        private AutomobilePipeline pitProbeCar;
        private bool pitProbeDone;
        private void UpdatePrivatePitProbe(PitManager pits)
        {
            if (!PrivatePitProbeEnabled || !IsPrivateLiveServer || pitProbeDone
                || RaceManager.Instance == null || RaceManager.Instance.LocalStageId != RaceStageID.Racing) return;
            if (pitProbeStart < 0)
            {
                var entry = pits.PitCrewsByRacingTeamID.FirstOrDefault();
                if (entry.Value == null || !RacingTeamIDComponent.AutomobileRegistry.TryGetValue(entry.Key, out pitProbeCar)) return;
                if (EnhancedPitProbe)
                {
                    var other = pits.PitCrewsByRacingTeamID.Skip(1).FirstOrDefault();
                    if (!other.Value || !RacingTeamIDComponent.AutomobileRegistry.TryGetValue(other.Key, out secondProbeCar)) return;
                    PlaceProbeCar(secondProbeCar, other.Value, true);
                    if (ResumePitProbe)
                    {
                        var box = entry.Value.transform;
                        float side = Vector3.Dot(other.Value.transform.position - box.position, box.forward) > 0 ? -1 : 1;
                        laneOffset = side * (entry.Value.minimumDistance + 1.75f);
                    }
                }
                probeExit = pitProbeCar.cachedRigidbody.position;
                PlaceProbeCar(pitProbeCar, entry.Value, false, laneOffset);
                pitProbeStart = clock.Elapsed.TotalSeconds;
            }
            if (EnhancedPitProbe)
            {
                ObserveProbeCar(pitProbeCar, ref firstSteps);
                ObserveProbeCar(secondProbeCar, ref secondSteps);
                if (ResumePitProbe) CheckResume(pits);
                if (PartialPitProbe && departureFuel == 0 && pitProbeCar.condition.Fuel > .38f)
                {
                    departureFuel = pitProbeCar.condition.Fuel;
                    pitProbeCar.cachedRigidbody.position = probeExit;
                    PhysicsServer.Instance.ServerOnTeleportRigidbody(pitProbeCar.netId);
                }
                if (clock.Elapsed.TotalSeconds - pitProbeStart < (ResumePitProbe ? 31 : 25)) return;
                pitProbeDone = true;
                var first = pitProbeCar.condition;
                var second = secondProbeCar.condition;
                if (PartialPitProbe)
                {
                    WriteAdmissionFile(SessionFile("-pit-probe-result.json"), new {
                        firstSteps, secondSteps, overlappingSteps, departureFuel,
                        first = new { first.Fuel, first.BodyHealth, first.TireHealth },
                        second = new { second.Fuel, second.BodyHealth, second.TireHealth },
                        passed = !overlappingSteps && firstSteps == "RepairFuel" && secondSteps == "RepairFuelTyresReady"
                            && first.BodyHealth == 1 && second.BodyHealth == 1 && Math.Abs(first.TireHealth-.25f) < .001f
                            && second.TireHealth == 1 && second.Fuel > .999f && departureFuel > .38f
                            && departureFuel < .95f && Math.Abs(first.Fuel-departureFuel) < .015f
                    });
                    return;
                }
                WriteAdmissionFile(SessionFile("-pit-probe-result.json"), new {
                    firstSteps, secondSteps, overlappingSteps, resumeStep, resetAfterExit, pausedRepair, departureFuel,
                    first = new { first.Fuel, first.BodyHealth, first.TireHealth },
                    second = new { second.Fuel, second.BodyHealth, second.TireHealth },
                    passed = !overlappingSteps && (!ResumePitProbe || resetAfterExit)
                        && firstSteps == "RepairTyresFuelReady" && secondSteps == "RepairFuelTyresReady"
                        && first.BodyHealth == 1 && second.BodyHealth == 1 && first.TireHealth == 1 && second.TireHealth == 1
                        && first.Fuel > .999f && second.Fuel <= 1 && second.Fuel > .999f
                });
                return;
            }
            if (clock.Elapsed.TotalSeconds - pitProbeStart < 25) return;
            pitProbeDone = true;
            WriteAdmissionFile(SessionFile("-pit-probe-result.json"), new {
                fuel = pitProbeCar.condition.Fuel, body = pitProbeCar.condition.BodyHealth, tyres = pitProbeCar.condition.TireHealth,
                passed = pitProbeCar.condition.Fuel > .9f && pitProbeCar.condition.BodyHealth > .9f && pitProbeCar.condition.TireHealth > .9f,
                scope = "Isolated server-owned pit teleport, initial condition .25 each, 25 seconds native service"
            });
        }
    }
}
