using System;
using System.Runtime.CompilerServices;
using CircuitSuperstars;
using CircuitSuperstars.TrackData;
using HarmonyLib;
using Mirror;
using UnityEngine;
using FMODUnity;

namespace CircuitSuperExpand.StandaloneRuntime
{
    // One stop per physical entrant, even when a team shares a stall. No state
    // is indexed by bay number or carried to a replacement car in the next race.
    internal sealed partial class PitService
    {
        private static readonly ConditionalWeakTable<AutomobilePipeline, PitService> Stops =
            new ConditionalWeakTable<AutomobilePipeline, PitService>();
        internal static PitService For(AutomobilePipeline car) => Stops.GetOrCreateValue(car);

        private int clientLaneAreas, finishedWheels;
        private float wheelAdjustment;
        private PitStage presented;
        private PitMember worker;
        private float delay, lastStep = -1;
        private FMOD.Studio.EventInstance pump;
        private PitCrew activeCrew;
        private static Func<PitCrew, Vector3, float, bool> occupiesBox;

        private static bool InsideBox(PitCrew crew, AutomobilePipeline car)
        {
            // Reuse the circuit adapter's painted rectangle and Online margin.
            // Standalone loads that module at runtime, after plugin discovery.
            if (occupiesBox == null)
            {
                var area = Type.GetType("CircuitSuperExpand.RuntimeIntegration.PackagePitServiceArea, CircuitSuperExpand.RuntimeIntegration", true);
                occupiesBox = (Func<PitCrew, Vector3, float, bool>)Delegate.CreateDelegate(
                    typeof(Func<PitCrew, Vector3, float, bool>), AccessTools.Method(area, "OccupiesBox"));
            }
            var position = car.cachedRigidbody.position;
            return occupiesBox(crew, position, (position.XZ() - crew.transform.position.XZ()).sqrMagnitude);
        }

        internal static void Install(Harmony harmony)
        {
            void Hook(string method, string hook, bool before = false)
            {
                var patch = new HarmonyMethod(typeof(PitService), hook);
                harmony.Patch(AccessTools.Method(typeof(PitCrew), method),
                    prefix: before ? patch : null, postfix: before ? null : patch);
            }
            Hook("OnPitLaneEnter", nameof(Enter));
            Hook("OnPitLaneExit", nameof(Leave), true);
            Hook("MoveToAttendPositions", nameof(Begin), true);
            Hook("AttendVehicle", nameof(Observe));
            Hook("MoveToStandByPositions", nameof(Interrupt), true);
            Hook("ReturnToIdle", nameof(Interrupt), true);
            Hook("OnDestroy", nameof(Shutdown), true);
            harmony.Patch(AccessTools.Method(typeof(RacerAiModeSystem), "CalcModeForPitModeAI"),
                postfix: new HarmonyMethod(typeof(PitService), nameof(ReleaseAi)) { priority = Priority.Last });
        }

        private static float LapsToFinish(RacingTeamID team)
        {
            var race = RaceManager.Instance;
            if (!race || race.RacerData == null || !race.RacerData.LapData.TryGetValue(team, out var lap)) return -1;
            int completed = Math.Max(0, lap.currentLapNumber - 1);
            float fraction = Mathf.Clamp01(TrackProgress(team, false));
            if (race.RacerData.FinalLapNumbers.TryGetValue(team, out var final) && final > 0 && final < int.MaxValue)
                return Math.Max(0, final - completed - fraction);
            if (race.EndCondition is LapRaceEndCondition fixedLaps)
                return Math.Max(0, fixedLaps.TotalLaps - completed - fraction);
            if (race.EndCondition is TimedEndCondition timed)
                return PitForecast.TimedLaps(timed.DurationSeconds - race.TimeSinceRaceStart,
                    lap.bestLapTime > 0 ? lap.bestLapTime : lap.lastLapTime, fraction);
            return -1;
        }

        private static float TrackProgress(RacingTeamID team, bool total)
        {
            float fraction = -1;
            var progress = RacerProgressManager.Instance;
            var gates = DynamicTrackData.IsInitialized ? DynamicTrackData.Checkpoints : null;
            int i = progress ? progress.racingTeamIds.IndexOf(team) : -1;
            if (i >= 0 && i < progress.lapAdjustedCheckpoints.Count && i < progress.timesOnProgressPath.Count &&
                gates != null && gates.Length > 0 && progress.lapAdjustedCheckpoints[i] >= 0)
            {
                int index = progress.lapAdjustedCheckpoints[i] % gates.Length;
                var last = gates[index];
                var next = gates[(index + 1) % gates.Length];
                if (last && next && gates[0])
                    fraction = DayPlan.Laps(total ? progress.lapAdjustedCheckpoints[i] : index, gates.Length, gates[0].TimeOnProgressPath,
                        last.TimeOnProgressPath, next.TimeOnProgressPath, progress.timesOnProgressPath[i].clampedTime);
            }
            return fraction;
        }

        private readonly PitConsumption consumption = new PitConsumption();

        internal PitForecast PlayerRange(AutomobilePipeline car, bool inLane)
        {
            float progress = inLane || Locked ? -1 : TrackProgress(car.RacingTeamId, true);
            float burn = consumption.Sample(progress, car.condition.Fuel);
            if (burn <= 0 && RacerConditionTracker.TryFindConditionData(car, out var data))
                burn = data.fuel.averageUsedPerLap;
            return new PitForecast(-1, burn);
        }

        private static PitPlan Resolve(AutomobilePipeline car, PitPlan request)
        {
            var cfg = GameStateManager.Instance.ActiveRaceConfiguration.Value.wearCoefficients;
            if (!RacingTeamConfigurationManager.TryGetPlayingConfig(car.RacingTeamId, out var config) || !config.isAITeam)
                return PitPlan.Player(request.FuelFirst).Available(cfg.fuelUse > 0, cfg.tireWear > 0);

            var condition = car.condition;
            bool known = RacerConditionTracker.TryFindConditionData(car, out var data);
            float burn = known && cfg.fuelUse > 0 ? data.fuel.averageUsedPerLap : 0;
            float wear = known && cfg.tireWear > 0 ? data.tireHealth.averageUsedPerLap : 0;
            var forecast = new PitForecast(LapsToFinish(car.RacingTeamId), burn);
            return PitPlan.RecommendAi(condition.Fuel, condition.TireHealth, forecast, wear)
                .Available(cfg.fuelUse > 0, cfg.tireWear > 0);
        }

        private static void Enter(AutomobilePipeline otherAutomobile)
        {
            // Client trigger events can run ahead of the replicated lane count.
            if (!NetworkServer.active && otherAutomobile && StandalonePlugin.EnhancedPits)
                For(otherAutomobile).clientLaneAreas++;
        }

        private static bool Leave(PitCrew __instance, AutomobilePipeline otherAutomobile)
        {
            var car = otherAutomobile;
            if (!car || !StandalonePlugin.EnhancedPits) return true;
            var stop = For(car);
            // Keep the crew registered across overlapping zones even before
            // the first stop. Only the authoritative final exit clears a plan.
            if (!NetworkServer.active)
            {
                if (stop.clientLaneAreas > 0 && --stop.clientLaneAreas > 0) return false;
                stop.StopWork(__instance);
                return true;
            }
            if (PitManager.Instance && PitManager.Instance.IsRacerInPitLane(car.RacingTeamId)) return false;
            stop.Reset();
            StandalonePlugin.PublishStop(car, stop);
            return true;
        }

        internal void Reset(uint? next = null)
        {
            if (activeCrew) StopWork(activeCrew);
            ClearVisit(next);
            finishedWheels = 0;
            lastStep = -1;
        }

        // Native AttendVehicle still decides box geometry, speed, reaction delay,
        // departure input and car registration. Replace only dispatch of the jobs.
        private static bool Begin(PitCrew __instance)
        {
            if (!StandalonePlugin.EnhancedPits) return true;
            var car = __instance.automobile;
            var stop = For(car);
            if (!stop.Locked) stop.Commit(Resolve(car, stop.Request), car.condition.Fuel);
            __instance.PitcrewState = PitCrew.PitCrewState.attending;
            __instance.StopAllCoroutines();
            __instance.SetPitmembersActive(true);
            stop.activeCrew = __instance;
            foreach (var member in __instance.pitMembers) member.SurroundCar(true);
            if (car.condition.isServer) stop.SelectStage(car);
            stop.Present(__instance);
            return false;
        }

        private void SelectStage(AutomobilePipeline car)
        {
            var c = car.condition;
            if (SelectStage(c.BodyHealth, c.TireHealth, c.Fuel)) StandalonePlugin.PublishStop(car, this);
        }

        private static int WheelBit(PitMember member)
        {
            int index = (int)member.pitJob - (int)PitMember.PitJob.wheelFL;
            return index >= 0 && index < 4 ? 1 << index : 0;
        }

        private void RecordWheels(PitCrew crew)
        {
            if (presented != PitStage.Tyres || !crew.automobile || !crew.automobile.condition.isServer) return;
            var c = crew.automobile.condition;
            foreach (var member in crew.pitMembers)
            {
                if (member.AnimationState != PitMember.PitMemberAnimationState.TireChangeDone) continue;
                int bit = WheelBit(member);
                if (bit == 0 || (finishedWheels & bit) != 0) continue;
                finishedWheels |= bit;
                if (finishedWheels == 15) c.TireHealth = 1;
                else if (wheelAdjustment > 0) c.TireHealth += wheelAdjustment;
            }
        }

        private void Present(PitCrew crew)
        {
            if (presented == Stage) return;
            EndStage(crew);
            presented = Stage;
            if (Stage == PitStage.Tyres)
            {
                // Each native changer credits 1/4 of the missing health at
                // dispatch. On a restart divide that deficit among just the
                // unfinished wheels. Never send a changer to a finished corner.
                int count = 0;
                foreach (var member in crew.pitMembers)
                {
                    if (member.pitJob == PitMember.PitJob.gasoline || member.pitJob == PitMember.PitJob.damage) continue;
                    int bit = WheelBit(member);
                    if ((finishedWheels & bit) != 0) continue;
                    if (bit != 0) count++;
                    member.Attend();
                }
                wheelAdjustment = count > 0 && count < 4 ?
                    (1 - crew.automobile.condition.TireHealth) * (1f / count - .25f) : 0;
            }
            else if (Stage == PitStage.Fuel || Stage == PitStage.Repair)
            {
                worker = Array.Find(crew.pitMembers, m => m.pitJob == PitMember.PitJob.gasoline);
                if (!worker) worker = Array.Find(crew.pitMembers, m => m.pitJob == PitMember.PitJob.damage);
                if (!worker) throw new InvalidOperationException("No pit service operator in the assigned crew.");
                worker.StopAllCoroutines();
                worker.SetDestination(worker.attendTransform, true);
                delay = PitPlan.Setup;
            }
        }

        private static void Observe(PitCrew __instance)
        {
            var car = __instance.automobile;
            if (!car || !Stops.TryGetValue(car, out var stop) || stop.activeCrew != __instance) return;
            // Native attendance has an outer grace band. Do not continue work
            // there, or leave the crew marked attending after a drive-off.
            if (__instance.PitcrewState == PitCrew.PitCrewState.attending &&
                (PitMember.IsAutomobileReceivingInput(car.playerInput) ||
                 Mathf.Abs(car.AverageWheelForwardSpeed) >= __instance.vehicleStopSpeed ||
                 !InsideBox(__instance, car)))
                __instance.PitcrewState = PitCrew.PitCrewState.surround;
            if (__instance.PitcrewState != PitCrew.PitCrewState.attending)
            {
                stop.StopWork(__instance);
                return;
            }

            // Multiple colliders may observe the same crew in one physics tick.
            if (stop.lastStep != Time.fixedTime)
            {
                stop.lastStep = Time.fixedTime;
                stop.Tick(__instance, car, Time.fixedDeltaTime);
            }
            __instance.pitcrewGizmo.State = stop.Stage == PitStage.Ready ?
                PitcrewGizmo.GizmoState.complete : PitcrewGizmo.GizmoState.attending;
        }

        private void Tick(PitCrew crew, AutomobilePipeline car, float dt)
        {
            var c = car.condition;
            Present(crew);
            if (Stage == PitStage.Ready) return;
            if (worker && !worker.movingToDestination)
            {
                if (delay == PitPlan.Setup)
                {
                    worker.AnimationState = PitMember.PitMemberAnimationState.FuelHigh;
                    if (Stage == PitStage.Fuel && !Application.isBatchMode)
                    {
                        pump = RuntimeManager.CreateInstance(worker.refuelEvent);
                        pump.set3DAttributes(worker.transform.position.To3DAttributes());
                        pump.start();
                    }
                }
                float work = Math.Max(0, dt - delay);
                delay = Math.Max(0, delay - dt);
                if (c.isServer && work > 0)
                {
                    float duration = worker.taskDuration > PitPlan.Setup ? worker.taskDuration : PitPlan.Duration;
                    if (Stage == PitStage.Repair) c.BodyHealth = Advance(c.BodyHealth, work, duration);
                    else if (Stage == PitStage.Fuel) c.Fuel = Advance(c.Fuel, work, duration);
                }
            }
            if (c.isServer)
            {
                RecordWheels(crew);
                SelectStage(car);
                Present(crew);
            }
        }

        private void StopPump()
        {
            if (!pump.isValid()) return;
            pump.stop(FMOD.Studio.STOP_MODE.IMMEDIATE);
            pump.release();
            pump = default;
        }

        private void EndStage(PitCrew crew)
        {
            StopPump();
            if (worker)
            {
                if (presented == PitStage.Fuel && !worker.movingToDestination && !Application.isBatchMode)
                    worker.PlayFuelOut();
                worker.SurroundCar(false);
                worker = null;
            }
            if (presented == PitStage.Tyres)
            {
                foreach (var member in crew.pitMembers)
                {
                    if (member.pitJob == PitMember.PitJob.gasoline || member.pitJob == PitMember.PitJob.damage) continue;
                    member.ToggleTireOn();
                    member.SurroundCar(false);
                }
                crew.StopAllCoroutines();
                if (crew.automobile) crew.QuickDropCar();
            }
            presented = PitStage.Waiting;
        }

        private void StopWork(PitCrew crew)
        {
            if (activeCrew != crew) return;
            RecordWheels(crew);
            EndStage(crew);
            activeCrew = null;
            if (crew.automobile && crew.automobile.condition.isServer && Stage != PitStage.Ready)
            {
                var c = crew.automobile.condition;
                SelectStage(c.BodyHealth, c.TireHealth, c.Fuel);
                PauseWork();
                StandalonePlugin.PublishStop(crew.automobile, this);
            }
        }

        private static void Interrupt(PitCrew __instance)
        {
            if (__instance.automobile && Stops.TryGetValue(__instance.automobile, out var stop))
                stop.StopWork(__instance);
        }

        private static void Shutdown(PitCrew __instance)
        {
            if (__instance.automobile && Stops.TryGetValue(__instance.automobile, out var stop)) stop.StopPump();
        }

        // Stock AI waits for full tyres and a near-full tank. Those thresholds
        // would strand a car which deliberately skipped one of the two jobs.
        private static void ReleaseAi(RacerAiManager aiManager, PitManager pitManager, int i, ref RacerAiMode __result)
        {
            if (!NetworkServer.active || !StandalonePlugin.EnhancedPits ||
                !pitManager.IsRacerInPitLane(aiManager.GetId(i)) || !aiManager.GetPitInfo(i).pitCrew) return;
            var car = aiManager.GetAutomobile(i);
            if (!car) return;
            var stop = For(car);
            var c = car.condition;
            // A no-work preview may release an AI, but never commits its plan.
            bool done = stop.Locked ? stop.Stage == PitStage.Ready :
                Resolve(car, stop.Request).FirstStage(c.BodyHealth, c.TireHealth, c.Fuel) == PitStage.Ready;
            __result = done ? RacerAiMode.ExitPit : RacerAiMode.Pit;
        }
    }
}
