using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using BepInEx;
using BepInEx.Configuration;
using CircuitSuperExpand.RuntimeIntegration;
using CircuitSuperExpand.TrackFormat;
using CircuitSuperExpand.Diagnostics;
using CircuitSuperstars;
using HarmonyLib;
using Mirror;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Unity.Collections;
using UnityEngine;

namespace CircuitSuperExpand.AI
{
    [BepInPlugin(Id,"Circuit Super Expand Circuit Racing AI",RuntimeBuild.Version)]
    [BepInDependency(CatalogueExperimentPlugin.PluginId)]
    public sealed partial class NativeCircuitAiPlugin : BaseUnityPlugin
    {
        public const string Id="local.circuitsuperexpand.circuitai";
        private static NativeCircuitAiPlugin instance;
        [ThreadStatic] private static CircuitCar plannedSpeedOwner;
        [ThreadStatic] private static CircuitCar controlSpeedOwner;
        private ConfigEntry<bool> collectHumanLaps;
        private static readonly bool TelemetryEnabled=Environment.GetEnvironmentVariable("CSE_TELEMETRY_DISABLED")!="1";
        private HumanDrivingTelemetry humanLearning;
        private readonly Dictionary<AutomobilePipeline,CircuitCar> cars=new Dictionary<AutomobilePipeline,CircuitCar>();
        private ProofSceneGeometry learnedRouteOwner;
        private readonly List<AutomobilePipeline> retiredCars = new List<AutomobilePipeline>(24);
        internal static void ForgetLearnedRoutes(ProofSceneGeometry owner)
        {
            if (instance == null || !ReferenceEquals(instance.learnedRouteOwner, owner)) return;
            instance.learnedRoutes.Clear();
            instance.learnedRouteOwner = null;
        }
        private readonly Dictionary<string,RouteStages<LearnedRouteMain, LearnedRouteAuxiliary>> learnedRoutes = new Dictionary<string,RouteStages<LearnedRouteMain, LearnedRouteAuxiliary>>();
        private sealed class LearnedRouteMain
        {
            internal TrackData Data;
            internal NativeAiLine Main,Solo;
        }
        private sealed class LearnedRouteAuxiliary
        {
            internal NativeAiLine[] Passing, Defensive;
            internal AiPassingPlan Taper;
        }
        private RouteStages<LearnedRouteMain, LearnedRouteAuxiliary> LearnedRoutes(ValidatedTrackPackage package,TrackData authoredData,
            string vehicleKey,AiRaceSettings settings,HumanCornerPace reference,SharedVehicleAiPreset.FittedLinePayload fittedLine,
            SharedVehicleAiPreset.FittedLinePayload soloLine,MantraSoloSection[] soloSections,float blend,out bool cacheHit)
        {
            ValidatedTrackPackage active;ProofSceneGeometry geometry;
            if(!CatalogueExperimentPlugin.TryGetActiveAiGeometry(out active,out geometry)||!ReferenceEquals(active,package))
                throw new InvalidOperationException("Learned routes require the active validated scene.");
            if(!ReferenceEquals(learnedRouteOwner,geometry)){learnedRoutes.Clear();learnedRouteOwner=geometry;}
            string fittedHash=fittedLine?.Sha256??benchmark?.benchmarkLineSha256;
            string soloHash=soloLine?.Sha256??benchmark?.mantraSoloLineSha256;
            string referenceHash=reference?.Sha256??fittedLine?.ReferenceSha256;
            string key=package.Manifest.contentSha256+"|"+vehicleKey+"|"+referenceHash+"|"+fittedHash+"|"+soloHash
                +"|"+JsonConvert.SerializeObject(settings)+"|"+blend.ToString("R",System.Globalization.CultureInfo.InvariantCulture);
            RouteStages<LearnedRouteMain, LearnedRouteAuxiliary> cached;
            bool entryHit=learnedRoutes.TryGetValue(key,out cached);
            // Report a warm bundle only if auxiliaries existed before this car's attempt.
            cacheHit=entryHit&&cached.AuxiliaryIsCreated;
            if(!entryHit)
            {
                // Only scene-scoped geometry is cached. Actual car checks are OUTSIDE both lazies.
                string detail="reference="+referenceHash+";blend="+blend.ToString("R",System.Globalization.CultureInfo.InvariantCulture);
                cached=new RouteStages<LearnedRouteMain, LearnedRouteAuxiliary>(
                    ()=>LoadingPhases.Run("learned-main",package.Manifest.trackId,package.Manifest.contentSha256,detail,()=>
                    {
                        TrackData candidate=fittedLine!=null?ValidatedFittedLine(authoredData,fittedLine,settings)
                            :benchmarkLinePath==null?reference.MainLine(authoredData,settings,blend)
                            :ReadBenchmarkLine(package,authoredData,reference,settings,benchmarkLinePath,benchmark.benchmarkLineSha256);
                        var result=new LearnedRouteMain {
                            Data=candidate,Main=new NativeAiLine(candidate,geometry.WorldOrigin,candidate.ai.maximumSpacing,true)
                        };
                        if(soloLine!=null||benchmarkSoloLinePath!=null)
                        {
                            var solo=soloLine!=null?ValidatedFittedLine(authoredData,soloLine,settings)
                                :ReadBenchmarkLine(package,authoredData,reference,settings,benchmarkSoloLinePath,benchmark.mantraSoloLineSha256);
                            ValidateMantraSoloJoin(authoredData,candidate,solo,settings,soloSections);
                            result.Solo=new NativeAiLine(solo,geometry.WorldOrigin,solo.ai.maximumSpacing,true);
                        }
                        return result;
                    }),
                    main=>LoadingPhases.Run("learned-auxiliary",package.Manifest.trackId,package.Manifest.contentSha256,detail,()=>
                    {
                        var taper=new AiPassingPlan(main.Data);
                        return new LearnedRouteAuxiliary { Taper=taper,
                            Passing=NativePrivateAiRoutes.BuildLearnedTrafficLines(main.Data,geometry.WorldOrigin,settings,main.Main,taper,false),
                            Defensive=NativePrivateAiRoutes.BuildLearnedTrafficLines(main.Data,geometry.WorldOrigin,settings,main.Main,taper,true) };
                    }));
                learnedRoutes.Add(key,cached);
            }
            return cached;
        }
        private static TrackData ValidatedFittedLine(TrackData authored,SharedVehicleAiPreset.FittedLinePayload line,AiRaceSettings settings)
        {
            var candidate=authored.WithAi(line.CreateKnowledge(settings));
            var errors=new List<string>();
            AiKnowledgeRules.Validate(candidate,RoadRibbonBuilder.Build(authored),errors);
            if(errors.Count>0)throw new InvalidOperationException(string.Join("; ",errors));
            return candidate;
        }
        private static void ValidateMantraSoloJoin(TrackData authored,TrackData primary,TrackData solo,AiRaceSettings settings,MantraSoloSection[] sections)
        {
            var original=primary.ai.knots;var candidate=solo.ai.knots;
            var basis=new AiRacePlan(authored,settings,100,4);
            if(original.Length!=candidate.Length||original.Length!=basis.Positions.Length||primary.ai.maximumSpacing!=solo.ai.maximumSpacing)
                throw new InvalidOperationException("Mantra solo routing must preserve the validated knot sequence.");
            bool changed=false;
            for(int i=0;i<original.Length;i++)
            {
                if(original[i].maximumSpeed!=candidate[i].maximumSpeed||original[i].position.y!=candidate[i].position.y)
                    throw new InvalidOperationException("Mantra solo routing may change horizontal path geometry only.");
                if(original[i].position.Equals(candidate[i].position))continue;
                float progress=basis.Distance[i]/basis.Length;
                float dx=original[i].position.x-candidate[i].position.x,dz=original[i].position.z-candidate[i].position.z;
                if(!sections.Any(section=>progress>section.Start+.003f&&progress<section.End-.003f)
                    ||dx*dx+dz*dz>1.25f*1.25f)
                    throw new InvalidOperationException("Mantra solo geometry must join the regular route at both boundaries.");
                changed=true;
            }
            if(!changed)throw new InvalidOperationException("Mantra solo routing needs a distinct alternative.");
        }
        private Harmony harmony;
        private float nextSample;
        private float lastSampledFixedTime=float.NaN;
        private static readonly FieldInfo Difficulties=AccessTools.Field(typeof(RacerAiManager),"allDifficulties");
        private static readonly FieldInfo Forces=AccessTools.Field(typeof(RacerAiManager),"allForceMultipliers");
        private static readonly FieldInfo NativeModules=AccessTools.Field(typeof(RacerAiManager),"allControlModules");
        private static readonly FieldInfo NativeDriveTargets=AccessTools.Field(typeof(RacerAiManager),"allDriveTargets");
        private static readonly Type NativePid=typeof(RacerAiManager).Assembly.GetType("CircuitSuperstars.PidAiControlModule",true);
        private static readonly Type NativePitTarget=typeof(RacerAiManager).Assembly.GetType("CircuitSuperstars.PidAiTargetModule",true);
        private static readonly FieldInfo NativeDescriptor=AccessTools.Field(NativePid,"moduleDescriptor");
        private static readonly FieldInfo NativeTarget=AccessTools.Field(NativePid,"lastFrameTargetSpeed");
        private static readonly FieldInfo BlockedTimer=AccessTools.Field(NativePid,"blockedTimer");
        private static readonly FieldInfo ReverseBlockedTimer=AccessTools.Field(NativePid,"reverseBlockedTimer");
        private static readonly FieldInfo NativeReversing=AccessTools.Field(NativePid,"reversing");

        private void Awake()
        {
            PackageCheckpointRecovery.CommittedApproach = automobile =>
                instance != null && instance.cars.TryGetValue(automobile, out var driver) && driver.PitCommitted
                    ? driver.PitApproach : null;
            instance=this;
            collectHumanLaps=Config.Bind("Telemetry","CollectHumanLaps",true,"Record the local player's single-player inputs; only complete clean quick laps enter the human learning set. Matching full-throttle evidence can inform AI corner pace, without driving the human.");
            if(TelemetryEnabled)humanLearning=new HumanDrivingTelemetry(message=>Logger.LogInfo(message));
            harmony=new Harmony(Id);
            foreach(var patch in new[]{typeof(StartPatch),typeof(DifficultyPatch),typeof(ControlPatch),typeof(RacingRadarPatch),typeof(PitTargetSplinePatch),typeof(PitApproachDecisionPatch),typeof(PitExitDecisionPatch),typeof(WheelGripPatch),typeof(PlannedCornerSpeedPatch),typeof(QueueReversePatch),typeof(StalledAiRecoveryPatch),typeof(RecoveryPatch),typeof(CheckpointPatch),typeof(BenchmarkNeutralInputPatch),typeof(BenchmarkFinishGatePatch),typeof(EditorTestSetupPatch)})
                harmony.CreateClassProcessor(patch).Patch();
            harmony.CreateClassProcessor(typeof(DedicatedPlanningPose)).Patch();
            harmony.CreateClassProcessor(typeof(CommittedPitPatch)).Patch();
            if(TelemetryEnabled)
            {
                harmony.CreateClassProcessor(typeof(MantraPostPhysicsTrace)).Patch();
                harmony.CreateClassProcessor(typeof(MantraTraceSegment)).Patch();
            }
            ReadBenchmarkRequest();
            harmony.CreateClassProcessor(typeof(SmallAngleSteeringPatch)).Patch();
            if(benchmark?.AuditDriving==true)harmony.CreateClassProcessor(typeof(BenchmarkPenaltyPatch)).Patch();
            if(benchmark?.aiPitTestStartingFuel.HasValue==true || benchmark?.gridPitPair==true)harmony.CreateClassProcessor(typeof(PitTestEntryPatch)).Patch();
            Logger.LogInfo("Circuit racing AI ready: native competitive controllers, independent pace plans and read-only telemetry.");
        }
        [HarmonyPatch]
        private static class PitTargetSplinePatch
        {
            private static MethodBase TargetMethod() => AccessTools.Method(NativePitTarget, "ChooseOperation");

            private static void Prefix(RacerAiMode aiMode, ref CCRSpline2D pitLaneSpline)
            {
                if (pitLaneSpline == null || (aiMode != RacerAiMode.Pit && aiMode != RacerAiMode.ExitPit)
                    || !CatalogueExperimentPlugin.TryGetActiveAiGeometry(out _, out var geometry)) return;
                var spline = aiMode == RacerAiMode.Pit ? geometry.PitApproachSpline : geometry.PitExitSpline;
                if (spline != null) pitLaneSpline = spline;
            }
        }

        [HarmonyPatch(typeof(RacerAiModeSystem), "CalcModeForExitPitModeAI")]
        private static class PitExitDecisionPatch
        {
            private static void Postfix(RacerAiManager aiManager, int i, ref RacerAiMode __result)
            {
                if (__result != RacerAiMode.Race || !CatalogueExperimentPlugin.TryGetActiveAiGeometry(out _, out var geometry)
                    || geometry.PitExit == null) return;
                var car = Find(aiManager, i);
                var position = (car == null ? aiManager.GetAutomobile(i).cachedTransform.position : car.PlanningPosition) - geometry.WorldOrigin;
                if (geometry.PitExit.NeedsPitRoute(new Point3(position.x, 0, position.z)))
                    __result = RacerAiMode.ExitPit;
            }
        }

        private static bool CanChoosePitApproach(RacingTeamID team)
        {
            if (!CatalogueExperimentPlugin.TryGetActiveAiGeometry(out _, out var geometry) || geometry.PitApproach == null)
                return true;
            var progress = RacerProgressManager.Instance;
            int index = progress == null ? -1 : progress.racingTeamIds.IndexOf(team);
            return index >= 0 && index < progress.timesOnProgressPath.Count
                && geometry.PitApproach.ContainsTrackProgress(progress.timesOnProgressPath[index].clampedTime);
        }

        [HarmonyPatch(typeof(RacerAiModeSystem), "CalcModeForPitModeAI")]
        private static class CommittedPitPatch
        {
            private static void Postfix(RacerAiManager aiManager, PitManager pitManager, int i, ref RacerAiMode __result)
            {
                if (!NetworkServer.active) return;
                var car = Find(aiManager, i);
                if (car?.PitApproach == null) return;
                if (pitManager.IsRacerInPitLane(aiManager.GetId(i)) || aiManager.GetPitInfo(i).pitCrew == null
                    || __result == RacerAiMode.ExitPit)
                {
                    car.PitReverse = car.PitCommitted = car.PitRepositioned = false;
                    return;
                }
                if (!car.PitCommitted) return;
                var local = car.PlanningPosition - car.Origin;
                var position = new Point3(local.x, 0, local.z);
                if (car.PitRepositioned && !car.PitApproach.NearEntry(position))
                {
                    __result = RacerAiMode.Race;
                    return;
                }
                car.PitRepositioned = false;
                // The native trigger can be lost for a tick when cars make contact.
                var velocity = car.Car.cachedRigidbody.velocity;
                var action = car.Brusso
                    ? car.PitApproach.CommittedEntry(position, car.PitReverse, new Point3(velocity.x, 0, velocity.z))
                    : car.PitApproach.CommittedEntry(position, car.PitReverse);
                car.PitReverse = action == PitAiApproach.EntryAction.Reverse;
                car.PitCommitted = action != PitAiApproach.EntryAction.ContinueRace;
                __result = car.PitCommitted ? RacerAiMode.Pit : RacerAiMode.Race;
            }
        }

        [HarmonyPatch(typeof(RacerAiModeSystem), "CalcModeForRaceModeAI")]
        private static class PitApproachDecisionPatch
        {
            private static void Postfix(RacerAiManager aiManager, PitManager pitManager,
                RacerAiPitLaneEntryTrigger pitLaneEntryTrigger, int i, ref RacerAiMode __result)
            {
                if (__result != RacerAiMode.Pit && __result != RacerAiMode.Race) return;
                var team = aiManager.GetId(i);
                if (CatalogueExperimentPlugin.IsChampionship && NetworkServer.active &&
                    pitLaneEntryTrigger != null && pitLaneEntryTrigger.EnteredTriggerThisTick(team) &&
                    !pitManager.IsRacerInPitLane(team) && aiManager.GetPitInfo(i).pitCrew != null &&
                    RacerConditionTracker.TryFindConditionData(aiManager.GetAutomobile(i), out var data))
                {
                    int seat = CatalogueExperimentPlugin.PitSeat(team, -1);
                    foreach (var entry in pitManager.PitCrewsByRacingTeamID)
                    {
                        if (seat < 0 || entry.Value == null ||
                            CatalogueExperimentPlugin.PitSeat(entry.Key, -1) != (seat ^ 1)) continue;
                        int mate = aiManager.IndexOfAi(entry.Key);
                        bool committed = pitManager.IsRacerInPitLane(entry.Key) ||
                            (mate >= 0 && aiManager.GetMode(mate) == RacerAiMode.Pit);
                        bool stop = RaceBalanceRules.TeamStop(__result == RacerAiMode.Pit,
                            mate < 0 || (seat & 1) == 0, committed, data.numLapsRemaining,
                            data.fuel.amount, data.fuel.averageUsedPerLap,
                            data.tireHealth.amount, data.tireHealth.averageUsedPerLap,
                            data.bodyHealth.amount <= aiManager.GetAiDescriptor(i).minimumHealth);
                        __result = stop ? RacerAiMode.Pit : RacerAiMode.Race;
                        break;
                    }
                }
                if (__result == RacerAiMode.Pit && !pitManager.IsRacerInPitLane(team) && !CanChoosePitApproach(team))
                    __result = RacerAiMode.Race;
                if (!NetworkServer.active) return;
                var car = Find(aiManager, i);
                if (car?.PitApproach == null) return;
                if (car.PitCommitted && !pitManager.IsRacerInPitLane(team) && aiManager.GetPitInfo(i).pitCrew != null)
                {
                    var local = car.PlanningPosition - car.Origin;
                    if (car.PitApproach.NearEntry(new Point3(local.x, 0, local.z)))
                        __result = RacerAiMode.Pit;
                }
                if (__result == RacerAiMode.Pit && !pitManager.IsRacerInPitLane(team))
                    car.PitCommitted = true;
            }
        }

        private static bool AimPitEntry(CircuitCar car, RacingTeamID team, Point3 localPosition,
            Vector2 position, Vector2 heading, float speed, ref RacerAiManager.DriveTarget target)
        {
            var pits = PitManager.Instance;
            if (target.isStop || car.PitApproach == null || pits == null || pits.IsRacerInPitLane(team)
                || !car.PitApproach.TryTurnIn(localPosition, speed, out var point, out var forward, car.BarcelonaEntry))
                return false;

            var steerPosition = new Vector2(point.x + car.Origin.x, point.z + car.Origin.z);
            var steerDelta = steerPosition - position;
            if (!(Vector2.Dot(heading, steerDelta) > 0)) return false;
            target.targetSteerPosition = steerPosition;
            target.targetSteerForward = new Vector2(forward.x, forward.z);
            car.PitEntryGrip = PitAiApproach.TurnInGrip(speed, Vector2.Angle(heading, steerDelta));
            if (car.Brusso && !(car.PitEntryKnots?.Length >= 2) && !car.PitReverse)
                car.PitEntryBrake = car.PitApproach.TurnInBrake(localPosition, speed,
                    car.Settings.lateralAcceleration, car.Settings.brakingDeceleration);
            return true;
        }

        [HarmonyPatch(typeof(WheelSystem), "GripModifiers")]
        private static class WheelGripPatch
        {
            private static readonly AccessTools.FieldRef<AutomobileWheel, int> WheelIndex =
                AccessTools.FieldRefAccess<AutomobileWheel, int>("wheelIndex");

            private static void Postfix(NativeArray<WheelSystem.WheelGripModifiers> ___allGripModifiers,
                NativeArray<WheelSystem.WheelInputs> ___allInputs, NativeArray<int> ___allWheelIDs)
            {
                // Player and AI wheels share the same wear curve, including in solo races.
                for (int n = 0; n < ___allWheelIDs.Length; n++)
                {
                    if (___allWheelIDs[n] == 0) continue;
                    float health = ___allInputs[n].health;
                    if (health >= 1f || WheelSystem.GetRaycastHitReferences(n).collider == null) continue;
                    var modifiers = ___allGripModifiers[n];
                    TyreGrip.Apply(health, ref modifiers.sidewaysGripSurfaceModifier,
                        ref modifiers.steerGripSurfaceModifier, ref modifiers.forwardGripSurfaceModifier);
                    ___allGripModifiers[n] = modifiers;
                }

                var manager = RacerAiManager.Instance;
                var pits = PitManager.Instance;
                if (!NetworkServer.active || instance == null || manager == null || pits == null) return;

                for (int i = 0; i < manager.GetNumAi(); i++)
                {
                    if (manager.GetMode(i) != RacerAiMode.Pit || pits.IsRacerInPitLane(manager.GetId(i))) continue;
                    var car = Find(manager, i);
                    if (car == null || car.PitEntryGrip <= 1 || car.Car.aiInput.Networkmode != AutomobileAIInput.AIMode.Drive) continue;
                    foreach (var wheel in car.Car.wheelsSetup.allWheels)
                    {
                        int index = WheelIndex(wheel);
                        if (index < 0 || index >= ___allGripModifiers.Length) continue;
                        var hit = WheelSystem.GetRaycastHitReferences(index).collider;
                        if (hit == null || !hit.TryGetComponent<DrivingSurfaceMaterialComponent>(out var material)
                            || material.surfaceMaterialDescriptor == null || material.surfaceMaterialDescriptor.name != car.PitEntrySurface) continue;
                        // Native grip modifiers are written afresh for every contact each tick.
                        var grip = ___allGripModifiers[index];
                        grip.sidewaysGripSurfaceModifier *= car.PitEntryGrip;
                        ___allGripModifiers[index] = grip;
                    }
                }
            }
        }

        private void OnApplicationQuit(){CloseAiTelemetry();FlushHumanArchives();}
        private void OnDestroy(){CloseAiTelemetry();ReleaseSpectators();ReleaseEditorGhost();FlushHumanArchives();}
        private void CloseAiTelemetry()
        {
            try { if(!RaceTracePump.CompleteAll(1000)) Logger.LogWarning("AI telemetry still draining at shutdown."); }
            catch(IOException error) { Logger.LogWarning("AI telemetry close failed: "+error.Message); }
        }
        private void FlushAiTelemetry()
        {
            foreach (var car in cars.Values)
            {
                try { car.FlushTelemetry(); }
                catch (IOException error) { Logger.LogWarning("AI telemetry flush failed: "+error.Message); }
            }
        }
        private void FlushHumanArchives()
        {
            try{if(humanLearning!=null)humanLearning.FlushArchives();}
            catch(Exception error){Logger.LogError("Human diagnostic archive flush failed: "+error.Message);}
        }
        internal static bool IsDevelopmentCircuit(string id)
        {return id=="cse.starter-oval"||id.StartsWith("cse.ai-",StringComparison.Ordinal)||id.StartsWith("cse.braking-",StringComparison.Ordinal);}

        internal static TagPattern DifficultyPattern(int level)
        {
            var config=AIDifficultyTagConfig.Instance;
            var names=config.difficultyLevels.Select(v=>v.displayName.NonLocalizedText).ToArray();
            var selected=config.difficultyLevels[AiRacePlan.NativeDifficultyIndex(names,config.customDifficultyLevelIndex,Mathf.Clamp(level,0,4))];
            return new TagPattern(selected.requiredAITags,selected.disallowedAITags);
        }
        private static int NativeLevel(RacerAIDescriptor descriptor,out string source)
        {
            // A team may reuse a higher-rated driver. The race designer's
            // named selection takes precedence on both local and dedicated hosts.
            var scenario=GameStateManager.Instance?.ChosenRaceScenario;
            var config=AIDifficultyTagConfig.Instance;
            if(scenario!=null)
            {
                // Custom uses the same corner plan as Superstar. Its individual
                // straight threshold is bound after native AI registration.
                if(scenario.customAiDifficulty.isActive){source="custom";return AiRacePlan.Superstar;}
                var tags=scenario.aiTagPattern;
                for(int i=0;i<config.difficultyLevels.Length;i++)
                {
                    if(i==config.customDifficultyLevelIndex)continue;
                    var entry=config.difficultyLevels[i];
                    int level=Array.IndexOf(AiRacePlan.LevelNames,entry.displayName.NonLocalizedText);
                    if(level<0)continue;
                    var pattern=new TagPattern(entry.requiredAITags,entry.disallowedAITags);
                    if(AiRacePlan.MatchesDifficulty(tags.requiredTags,tags.disallowedTags,pattern.requiredTags,pattern.disallowedTags))
                    {source="scenario";return level;}
                }
            }
            return DescriptorLevel(descriptor,out source);
        }
        private static int DescriptorLevel(RacerAIDescriptor descriptor,out string source)
        {
            var config=AIDifficultyTagConfig.Instance;int native=config.FindHighestDifficultyIndex(descriptor);
            if(native>=0&&native<config.difficultyLevels.Length&&native!=config.customDifficultyLevelIndex)
            {
                int level=Array.IndexOf(AiRacePlan.LevelNames,config.difficultyLevels[native].displayName.NonLocalizedText);
                if(level>=0){source="driver";return level;}
            }
            source="unresolved";
            instance.Logger.LogWarning("Unresolved AI difficulty for "+descriptor.name+", using Superstar.");
            return AiRacePlan.Superstar;
        }
        private static CircuitCar Find(RacerAiManager manager,int index)
        {
            CircuitCar car;
            return instance!=null&&instance.cars.TryGetValue(manager.GetAutomobile(index),out car)
                &&ReferenceEquals(manager.GetAiDescriptor(index),car.Descriptor)?car:null;
        }
        [HarmonyPatch(typeof(AutomobileAIInput),"StartAi")]
        private static class StartPatch
        {
            private static void Prefix(AutomobileAIInput __instance,AutomobilePipeline automobile,ref RacerAIDescriptor aiDescriptor,ref bool enableAdaptiveDifficulty)
            {
                if(instance==null||!NetworkServer.active||automobile==null||__instance.Networkmode!=AutomobileAIInput.AIMode.Drive
                    ||aiDescriptor==null||!(aiDescriptor.controlModuleDescriptor is PidAiControlModuleDescriptor))return;
                ValidatedTrackPackage package;ProofSceneGeometry geometry;
                if(!CatalogueExperimentPlugin.TryGetActiveAiGeometry(out package,out geometry)||NativeAiBaselinePlugin.IsSelected(package.Manifest.trackId))return;
                var race=RaceManager.Instance;var team=automobile.cachedRacingTeamIDComponent.RacingTeamId;
                if(race!=null&&race.RacerData!=null&&race.RacerData.IsFinished(team))return;
                // The native drive-assist registration belongs to the human, even
                // when a countdown briefly enables its AI input. Only genuine AI teams.
                var configs=RacingTeamConfigurationManager.GatherPlayingConfigsById();
                RacingTeamConfiguration config;
                if(!configs.TryGetValue(team,out config)||!config.isAITeam)return;
                CircuitCar car;
                if(!instance.cars.TryGetValue(automobile,out car))
                {
                    int level=NativeLevel(aiDescriptor,out var levelSource);
                    if(instance.benchmark!=null&&CatalogueExperimentPlugin.TryGetOfflinePackage(package.Manifest.trackId,out _)){level=instance.benchmark.level;levelSource="benchmark";}
                    if(instance.benchmark!=null&&instance.benchmark.trafficTest&&instance.cars.Count==0){level=0;levelSource="traffic-test";}
                    var pace=RivalPace.Assign(configs,team,level,levelSource,instance.benchmark!=null);
                    try {car=new CircuitCar(automobile,aiDescriptor,package,geometry,level,levelSource,pace);}
                    catch(InvalidOperationException error) when(instance.benchmarkLinePath!=null)
                    {
                        instance.WriteBenchmark("failed",error.Message);
                        instance.benchmark=null;
                        instance.Logger.LogError(error);
                        Application.Quit(2);
                        return;
                    }
                    instance.cars.Add(automobile,car);
                }
                aiDescriptor=car.Descriptor;enableAdaptiveDifficulty=false;
            }
            private static void Postfix(AutomobilePipeline automobile)
            {
                if(instance==null||!NetworkServer.active||automobile==null||
                    !instance.cars.TryGetValue(automobile,out var car)||!car.CustomDifficulty)return;
                var manager=RacerAiManager.Instance;
                if(manager==null)return;
                int index=manager.IndexOfAi(automobile.cachedRacingTeamIDComponent.RacingTeamId);
                if(index>=0&&Find(manager,index)==car)car.ApplyCustom(manager.GetDifficulty(index).baseDifficultyRatio);
            }
        }
        [HarmonyPatch(typeof(RacerAiManager),"CalcDifficultiesForAllAi")]
        private static class DifficultyPatch
        {
            private static void Postfix(RacerAiManager __instance)
            {
                if(instance==null||instance.cars.Count==0||!NetworkServer.active)return;
                var difficulties=(List<RacerAiManager.Difficulty>)Difficulties.GetValue(__instance);
                var forces=(List<float>)Forces.GetValue(__instance);
                for(int i=0;i<__instance.GetNumAi();i++)
                {
                    var car=Find(__instance,i);if(car==null)continue;
                    if(car.PitExitKnots?.Length>=2 && PitManager.Instance!=null)
                        car.ObservePitMembership(PitManager.Instance.IsRacerInPitLane(__instance.GetId(i)));
                    var d=difficulties[i];d.difficultyValue=1;d.dynamicDifficultyStrength=0;difficulties[i]=d;forces[i]=1;
                    if(car.Settings.forceAssistMultiplier<=1||!car.HumanPaceActive||car.Traffic.reverse||car.QueueManoeuvre
                        ||__instance.GetMode(i)!=RacerAiMode.Race||car.Car.gameObject.layer==RacingSystemsConfig.Instance.ghostingLayer)continue;
                    var progress=RacerProgressManager.Instance;
                    int pi=progress==null?-1:progress.racingTeamIds.IndexOf(car.Car.cachedRacingTeamIDComponent.RacingTeamId);
                    if(pi<0||__instance.GetAutomobileVelocities(i).forwardSpeed<8)continue;
                    float assist=car.Settings.ForceAssistAt(progress.timesOnProgressPath[pi].time,__instance.GetAutomobileVelocities(i).speed,car.HumanTargetSpeed);
                    if(assist<=1)continue;
                    RaycastHit hit;
                    if(!Physics.Raycast(car.PlanningPosition+Vector3.up*2,Vector3.down,out hit,10,RacingSystemsConfig.Instance.wheelRaycastLayerMask,QueryTriggerInteraction.Ignore))continue;
                    var material=hit.collider.GetComponent<DrivingSurfaceMaterialComponent>();
                    if(material!=null&&material.surfaceMaterialDescriptor!=null&&material.surfaceMaterialDescriptor.name=="drivingsurfacematerial-tarmac")forces[i]=assist;
                }
                using(AiRuntimeProfile.Measure(AiWorkStage.Traffic))instance.UpdateTraffic(__instance);
            }
        }
        [HarmonyPatch]
        private static class ControlPatch
        {
            private struct Invocation {internal CircuitCar Previous,PreviousControl;internal long Start;}
            private static MethodBase TargetMethod(){return AccessTools.Method(NativePid,"CalcControlValues");}
            private static void Prefix(object __instance,RacerAiManager aiManager,int aiIndex,float timeStep,out Invocation __state)
            {
                __state=new Invocation{Previous=plannedSpeedOwner,PreviousControl=controlSpeedOwner};plannedSpeedOwner=null;controlSpeedOwner=null;
                if(!NetworkServer.active)return;
                var car=Find(aiManager,aiIndex);if(car==null)return;
                __state.Start=AiRuntimeProfile.Begin();
                car.UsedPlannedCornerSpeed=false;
                car.GridAcceleration=false;
                car.RoadRebelApproachCoast=false;
                car.ApproachLiftThrottle=1;
                car.ApproachCoastDeceleration=0;
                car.RegionalApproachCoast=false;
                car.SpatialSteeringWeight=0;
                car.SmallAngleSteeringWeight=0;
                car.MantraPaceWeight=car.MantraPaceTargetGain=0;
                car.MantraForecastTargetGain=0;
                car.AppliedCornerSpeedPlanBlend=null;
                car.PitEntryGrip=1f;
                car.PitEntryBrake=0;
                car.PitEntrySegment=-1;
                if(!ReferenceEquals(NativeDescriptor.GetValue(__instance),car.Control))throw new InvalidOperationException("Circuit AI control ownership changed.");
                // This is the earlier per-car pre-PID profile hook, now with a
                // closed-loop braking envelope. Player input, pose and progress
                // remain outside this controller.
                var worldPosition=car.PlanningPosition;
                var p=worldPosition-car.Origin;
                bool defensive=car.Traffic.defending;
                float laneWeight=defensive?1:car.PassingWeight(new Point3(p.x,0,p.z),car.Traffic.lane,15);
                var speedPlan=car.MantraSoloActive?car.MantraSoloPlan
                    :defensive?car.DefensivePlans[car.Traffic.lane+1]??car.Plan
                    :laneWeight<.15f?car.Plan:car.TrafficPlans[car.Traffic.lane+1]??car.Plan;
                var mode=aiManager.GetMode(aiIndex);
                bool racing=mode==RacerAiMode.Race;
                if(mode!=RacerAiMode.Pit)car.EntryPedalsReleased=false;
                bool regionalSteering=car.UseSteeringTuning&&(car.Settings.useRegionalSteeringPreview
                    ||car.Settings.additionalSteeringPreviewRegions?.Length>0||car.Settings.steeringTangentRegions?.Length>0
                    ||car.HasRegionalSteeringDerivative);
                float courseProgress=racing&&(regionalSteering||car.HasRegionalBrakingMargin
                    ||car.Settings.plannedSpeedAlignmentRegions?.Length>0||car.Settings.approachLiftRegions?.Length>0
                    ||car.SpatialSteeringReference!=null||instance.benchmark?.mantraPaceWindow!=null
                    ||car.MantraBrakingPlan!=null)?car.CourseProgress():float.NaN;
                float brakingMargin=car.Settings.BrakingMarginAt(courseProgress);
                var localPosition=new Point3(p.x,0,p.z);
                var velocities=aiManager.GetAutomobileVelocities(aiIndex);float speed=velocities.speed;
                car.ActiveBrakingMargin=brakingMargin;
                var speedProjection=speedPlan.Project(localPosition);
                float planned=speedPlan.Target(speedProjection,brakingMargin);
                car.RoadRebelBrakingPreview=0;
                if(racing&&car.UseRoadRebelAdaptiveSteering&&speed>18&&!car.Traffic.holdGridLane
                    &&!car.QueueManoeuvre&&!car.Traffic.reverse&&!car.ForwardWallBlocked)
                {
                    // Look past the previous corner's exit to find a tight
                    // apex. Move the existing braking envelope slightly earlier.
                    var tight=speedPlan.DescribeTightApproach(localPosition,36,car.CornerReferenceSpeed);
                    car.RoadRebelBrakingPreview=AiRoadRebelSteering.BrakingPreview(tight,speed);
                    if(car.RoadRebelBrakingPreview>0)
                        planned=Mathf.Max(planned-1,Mathf.Min(planned,speedPlan.Target(speedProjection,
                            brakingMargin+car.RoadRebelBrakingPreview)));
                }
                if(racing&&car.MantraBrakingPlan!=null&&!car.MantraSoloActive)
                {
                    car.MantraForecastTargetGain=MantraForecastGain(car,courseProgress,localPosition,brakingMargin,planned,
                        speed,aiManager.GetAutomobileVectors2d(aiIndex).forward,velocities.motionDirection2D);
                    planned+=car.MantraForecastTargetGain;
                }
                if(racing){controlSpeedOwner=car;car.RadarThrottleRequest=0;}
                if(!racing){car.Traffic.reverse=false;car.Traffic.lead=-1;car.Traffic.rearClear=true;}
                float trafficLimit=car.Traffic.speedLimit;
                car.Control.targetSpeed=racing?Mathf.Min(planned,trafficLimit):car.NormalMaximum;
                car.Control.throttleLowTargetSpeed=racing?Mathf.Min(car.NormalMinimum,car.Control.targetSpeed):car.NormalMinimum;
                var mainPlan=car.MantraSoloActive?car.MantraSoloPlan:car.Plan;
                var mainProjection=ReferenceEquals(mainPlan,speedPlan)?speedProjection:mainPlan.Project(localPosition);
                mainPlan.RoadFrame(localPosition,mainProjection,out var forward,out var lateral,out var distance);
                if(car.TraceMantra)
                {
                    if(ReferenceEquals(mainPlan,speedPlan)) { car.TraceStation=distance;car.TraceLateral=lateral; }
                    else speedPlan.RoadFrame(localPosition,speedProjection,out _,out car.TraceLateral,out car.TraceStation);
                    car.TracePlanPosition=worldPosition;
                    car.TracePlanLength=speedPlan.Length;
                    car.TracePlanSha=ReferenceEquals(speedPlan,car.Plan)?car.TrafficLines[1].Sha256:car.MantraSoloActive?car.MantraSoloLine.Sha256
                        :(defensive?car.DefensiveLines:car.TrafficLines)[car.Traffic.lane+1].Sha256;
                    car.TracePlanningDelta=Vector3.Distance(car.Car.cachedRigidbody.position,car.Car.cachedTransform.position);
                }
                car.DrivingCorner=speedPlan.DescribeCorner(speedProjection,Mathf.Max(45,speed*2.5f),car.CornerReferenceSpeed);
                float safe=car.ConservativePlan.Target(new Point3(p.x,0,p.z),brakingMargin);
                if(car.DrivingCorner.id>=0)
                    safe=Mathf.Min(safe,Mathf.Sqrt(car.DrivingCorner.minimumSpeed*car.DrivingCorner.minimumSpeed
                        +2*car.Settings.brakingDeceleration*Mathf.Max(0,car.DrivingCorner.distance-brakingMargin)));
                car.CornerSpeedTarget=Mathf.Min(car.CornerReferenceSpeed,safe);
                car.PushCornerTarget=car.CornerSpeedTarget;
                float spacing=(defensive?AiTrafficPlanner.DefensiveLaneOffset:AiTrafficPlanner.LaneOffset)*car.Settings.trafficLaneScale;
                float desiredOffset=car.Traffic.holdGridLane?car.Traffic.gridLaneOffset:car.Traffic.lane*spacing*laneWeight;
                float laneDelta=desiredOffset-lateral;
                car.TrafficLaneError=laneDelta;
                car.LaneOffset=desiredOffset;
                var heading=aiManager.GetAutomobileVectors2d(aiIndex).forward;
                if(racing&&car.QueueManoeuvre)
                {
                    float alignment=heading.x*forward.x+heading.y*forward.z;
                    float release=car.Settings.ResolvedTrafficAggression*Mathf.Clamp01((alignment-.7f)/.28f);
                    car.Control.targetSpeed=Mathf.Min(Mathf.Lerp(2,12,release),car.Control.targetSpeed);
                    car.Control.throttleLowTargetSpeed=Mathf.Min(car.NormalMinimum,car.Control.targetSpeed);
                }
                bool clearCreep=car.Traffic.parallelCreep&&car.ForwardSweepClearance.HasValue&&car.ForwardSweepClearance.Value>=.5f;
                car.ParallelClear=racing&&car.Traffic.lane!=0&&laneWeight>.95f&&(speed>=4&&car.Traffic.lead<0||clearCreep)&&Mathf.Abs(laneDelta)<.5f
                    &&heading.x*forward.x+heading.y*forward.z>.97f
                    &&(speed<.1f||velocities.motionDirection2D.x*forward.x+velocities.motionDirection2D.y*forward.z>.97f);
                // Once settled on a reserved clear lane, the stock broad cone
                // must not brake for a car on the parallel lane or steer off
                // the validated spline. A settled low-speed passage can use the
                // same correction only while the actual native hull sweep is clear.
                bool raceTraffic=car.Traffic.lead>=0&&speed>=4&&!car.ForwardWallBlocked&&!car.Traffic.blockedByDefender;
                bool cornerContact=racing&&car.Traffic.cornerContact&&!car.ForwardWallBlocked;
                bool nudge=racing&&car.Traffic.nudge;
                car.Control.brakeRadarCloseAngle=car.ParallelClear||nudge||raceTraffic||cornerContact?1:car.NormalBrakeClose;
                car.Control.brakeRadarFarAngle=car.ParallelClear||nudge||raceTraffic||cornerContact?.25f:car.NormalBrakeFar;
                bool onPassingBranch=racing && (car.MarkedPassing||car.UsingCautionRoutes) && car.Traffic.lane!=0
                    && !defensive && !car.Traffic.holdGridLane && laneWeight>.01f && !car.ForwardWallBlocked && !car.QueueManoeuvre;
                car.Control.steerAvoidanceOffset=onPassingBranch||car.ParallelClear||nudge||cornerContact?0:car.NormalAvoidance;
                bool aligning=racing&&(car.QueueManoeuvre||speed<4&&Mathf.Abs(laneDelta)>.5f
                    &&(Mathf.Abs(desiredOffset)>1||TrafficTime<car.TrafficState.nextReverseAt));
                bool clearMainLane=!car.Traffic.holdGridLane&&car.Traffic.lane==0
                    &&!car.Traffic.cornerFollowing&&!car.Traffic.cornerTraffic&&!car.Traffic.defending
                    &&!car.Traffic.blockedByDefender&&!car.Traffic.nudge&&!car.Traffic.pushTraffic
                    &&car.Car.gameObject.layer!=RacingSystemsConfig.Instance.ghostingLayer;
                // Keep native positional pursuit. A qualified learned route
                // may reduce the future-tangent contribution when replay shows
                // early entry cutting followed by a late corrective slowdown.
                float steeringProgress=regionalSteering?courseProgress:float.NaN;
                bool clearTangent=clearMainLane&&!car.Traffic.reverse&&!car.ForwardWallBlocked
                    &&car.ForwardSweepClearance>=ForwardSweepDistance;
                car.Control.steerTangentWeight=aligning?0:car.NormalSteerTangent
                    *(racing&&car.UseSteeringTuning?car.Settings.SteeringTangentAt(steeringProgress,clearTangent):1);
                var targets=(List<RacerAiManager.DriveTarget>)NativeDriveTargets.GetValue(aiManager);
                var target=targets[aiIndex];bool targetChanged=false;
                var position2d=new Vector2(worldPosition.x,worldPosition.z);
                car.StartLineActive=car.PitExitLineActive=false;
                if(racing && !target.isStop && (car.AimPitExit(position2d,speed,ref target) || car.AimRaceStart(position2d,speed,ref target)))
                {
                    car.Control.steerTangentWeight=car.NormalSteerTangent;
                    car.Control.steerAvoidanceOffset=car.NormalAvoidance;
                    car.Control.targetSpeed=planned;
                    targets[aiIndex]=target;
                    return;
                }
                if(mode==RacerAiMode.Pit)
                {
                    var team=aiManager.GetId(aiIndex);
                    targetChanged=AimPitEntry(car,team,new Point3(p.x,0,p.z),position2d,heading,speed,ref target);
                    var pits=PitManager.Instance;
                    if(car.PitEntryKnots?.Length>=2 && pits!=null && !pits.IsRacerInPitLane(team)
                        && car.AimAuthoredEntry(position2d,heading,speed,ref target))targetChanged=true;
                }
                car.YawSteeringCommand=default(AiYawSteeringCommand);
                if(car.YawSteeringEnabled&&racing&&!car.Traffic.holdGridLane&&!aligning
                    &&!car.QueueManoeuvre&&!car.Traffic.reverse&&!car.ForwardWallBlocked&&speed>=8)
                {
                    // Follow the selected validated main/passing/defending
                    // route from the car's current projection. The Conquest's
                    // measured yaw actuator needs a yaw-rate demand rather
                    // than an almost-always-saturated angle PID.
                    Point3 pursuit,unusedForward;
                    speedPlan.Ahead(localPosition,AiYawSteering.Lookahead(speed),out pursuit,out unusedForward,true);
                    var body=car.Car.cachedRigidbody;
                    car.YawSteeringTarget=pursuit;
                    car.YawSteeringCommand=AiYawSteering.Compute(localPosition,new Point3(heading.x,0,heading.y),
                        new Point3(body.velocity.x,0,body.velocity.z),body.angularVelocity.y,pursuit,timeStep,
                        car.Settings.lateralAcceleration,car.YawSteeringState);
                }
                car.SteeringPreviewAdvance=0;
                car.SteeringPreviewTangentBlend=0;
                if(racing&&car.UseSteeringTuning&&!car.Traffic.holdGridLane&&!aligning
                    &&!car.QueueManoeuvre&&!car.Traffic.reverse&&!car.ForwardWallBlocked&&speed>12)
                {
                    // Advance the native target along the same validated route.
                    var nativePoint=new Point3(target.targetSteerPosition.x-car.Origin.x,0,target.targetSteerPosition.y-car.Origin.z);
                    float previewSeconds=car.Settings.SteeringPreviewAt(steeringProgress);
                    car.SteeringPreviewAdvance=Mathf.Min(car.Settings.SteeringPreviewMaximumAt(steeringProgress),speed*previewSeconds);
                    if(car.SilverstonePack && car.Brusso && instance.cars.Count>1 && onPassingBranch && car.Traffic.lane==1)
                    {
                        // The right passing lane merges into the fast right-hander.
                        // See the bend before the merge straightens the steering.
                        float at=car.CourseProgress();
                        if(at>.765f && at<.81f)
                            car.SteeringPreviewAdvance+=Mathf.Min(4,speed*.12f)*Mathf.SmoothStep(0,1,Mathf.Min(at-.765f,.81f-at)/.01f);
                    }
                    float tangentScale=1;
                    if(car.UseRoadRebelAdaptiveSteering)
                    {
                        var motion=velocities.motionDirection2D;
                        float routeAlignment=Mathf.Clamp01((motion.x*forward.x+motion.y*forward.z-.91f)/.08f);
                        float bodyAlignment=Mathf.Clamp01((Vector2.Dot(heading,motion)-.91f)/.08f);
                        float laneAlignment=Mathf.Clamp01(1-Mathf.Abs(laneDelta)/1.25f);
                        // Circuit AI fixes native difficulty at one, which makes
                        // the target module's lookahead modifier neutral.
                        float nativeLookahead=car.Car.aiSettings.steerRaceTargetBehaviour.CalcLookahead(speed,1,1);
                        car.SteeringPreviewAdvance=AiRoadRebelSteering.Preview(car.DrivingCorner,speed,car.CornerReferenceSpeed,
                            car.Settings.lateralAcceleration,nativeLookahead,car.SteeringPreviewAdvance,
                            routeAlignment*bodyAlignment*laneAlignment,out tangentScale);
                    }
                    Point3 preview,previewForward;
                    car.SteeringPreviewTangentBlend=car.Settings.SteeringPreviewTangentBlendAt(steeringProgress);
                    speedPlan.Ahead(nativePoint,car.SteeringPreviewAdvance,out preview,out previewForward,car.SteeringPreviewTangentBlend);
                    target.targetSteerPosition=new Vector2(preview.x+car.Origin.x,preview.z+car.Origin.z);
                    target.targetSteerForward=new Vector2(previewForward.x,previewForward.z);
                    if(tangentScale<1)
                    {
                        // Shortening the target chord can increase steering
                        // when slightly off line. Ease only the portion of the
                        // forward tangent that adds turn-in toward the bend.
                        var chord=target.targetSteerPosition-position2d;
                        var motion=velocities.motionDirection2D;
                        float turnSign=-car.DrivingCorner.insideLane;
                        float tangentAngle=Vector2.SignedAngle(motion,target.targetSteerForward)*turnSign;
                        float chordAngle=Vector2.SignedAngle(motion,chord)*turnSign;
                        car.Control.steerTangentWeight*=AiRoadRebelSteering.TangentScale(tangentScale,tangentAngle,chordAngle);
                    }
                    targetChanged=true;
                }
                car.HumanFullThrottle=false;car.HumanPaceActive=false;car.HumanAction=AiCornerAction.Straight;car.HumanTargetSpeed=0;
                car.HumanApexFloor=false;car.HumanFloorSpeed=0;car.HumanBrakingFloor=0;
                long paceStarted=AiRuntimeProfile.Begin();
                car.PaceReference=car.HumanReference;
                if(racing&&car.PaceReference!=null&&car.Settings.useQualifiedPaceFallbacks)
                {
                    var progress=RacerProgressManager.Instance;int pi=progress.racingTeamIds.IndexOf(car.Car.cachedRacingTeamIDComponent.RacingTeamId);
                    if(pi>=0)car.PaceReference=car.PaceReference.SelectMatchedPaceReference(progress.timesOnProgressPath[pi].time,
                        new Point3(p.x,0,p.z),new Point3(heading.x,0,heading.y),new Point3(velocities.motionDirection2D.x,0,velocities.motionDirection2D.y),
                        car.Car.condition.Fuel,car.Car.condition.TireHealth,car.Car.condition.BodyHealth,car.Settings.brakingDeceleration,
                        car.Settings.humanFullThrottleMatchDistance,car.Settings.useTightOffLineHumanPace&&Mathf.Abs(laneDelta)>=2.5f,car.Settings.humanAccelerationPreviewSeconds,car.Settings.humanLiftBrakeMatchDistance);
                }
                if(racing&&car.PaceReference!=null&&!car.Traffic.holdGridLane&&!car.Traffic.defending&&!car.Traffic.cornerTraffic
                    &&!car.Traffic.blockedByDefender&&!car.Traffic.nudge&&!car.QueueManoeuvre&&!car.Traffic.reverse&&!car.ForwardWallBlocked
                    &&speed>8&&Mathf.Abs(laneDelta)<.75f&&heading.x*forward.x+heading.y*forward.z>.9f
                    &&velocities.motionDirection2D.x*forward.x+velocities.motionDirection2D.y*forward.z>.95f)
                {
                    var progress=RacerProgressManager.Instance;int pi=progress.racingTeamIds.IndexOf(car.Car.cachedRacingTeamIDComponent.RacingTeamId);
                    if(pi>=0&&car.PaceReference.TryCornerEvidence(progress.timesOnProgressPath[pi].time,
                        car.Car.condition.Fuel,car.Car.condition.TireHealth,car.Car.condition.BodyHealth,out var action,out var observed))
                    {car.HumanFloorSpeed=observed*car.Settings.pacePercent[AiRacePlan.Superstar]/100;car.HumanFloorAction=action;}
                }
                if(racing&&car.PaceReference!=null&&!car.Traffic.holdGridLane&&!car.Traffic.defending&&!car.Traffic.cornerTraffic
                    &&car.Traffic.lane==0&&!car.Traffic.blockedByDefender&&!car.QueueManoeuvre&&!car.Traffic.reverse&&!car.ForwardWallBlocked
                    &&speed>8&&Mathf.Abs(laneDelta)<1.25f)
                {
                    var progress=RacerProgressManager.Instance;int pi=progress.racingTeamIds.IndexOf(car.Car.cachedRacingTeamIDComponent.RacingTeamId);
                    var steerPoint=new Point3(target.targetSteerPosition.x-car.Origin.x,0,target.targetSteerPosition.y-car.Origin.z);
                    var throttlePoint=new Point3(target.targetThrottlePosition.x-car.Origin.x,0,target.targetThrottlePosition.y-car.Origin.z);
                    float reference;AiCornerAction action;
                    if(pi>=0&&car.PaceReference.TryPace(progress.timesOnProgressPath[pi].time,localPosition,new Point3(heading.x,0,heading.y),
                        new Point3(velocities.motionDirection2D.x,0,velocities.motionDirection2D.y),
                        steerPoint,new Point3(target.targetSteerForward.x,0,target.targetSteerForward.y),
                        throttlePoint,new Point3(target.targetThrottleForward.x,0,target.targetThrottleForward.y),
                        car.Car.condition.Fuel,car.Car.condition.TireHealth,car.Car.condition.BodyHealth,car.Settings.brakingDeceleration,out action,out reference,
                        car.Settings.humanAccelerationPreviewSeconds))
                    {
                        float cap=Mathf.Min(car.Settings.maximumSpeed,car.PlanningCeiling);
                        if(car.AuthoredCaps!=null)cap=Mathf.Min(cap,Mathf.Min(car.AuthoredCaps.Project(localPosition).maximumSpeed,
                            Mathf.Min(car.AuthoredCaps.Project(steerPoint).maximumSpeed,car.AuthoredCaps.Project(throttlePoint).maximumSpeed)));
                        car.HumanPaceActive=true;car.HumanAction=action;car.HumanFullThrottle=action==AiCornerAction.FullThrottle;
                        // At Superstar, qualified full-throttle evidence should
                        // target the measured pace, not impose a permanent 3%
                        // lift. The reference still includes future braking.
                        car.HumanTargetSpeed=Mathf.Min(reference*(action==AiCornerAction.FullThrottle?1:car.Settings.humanLiftBrakePaceScale),cap);
                        car.Control.targetSpeed=Mathf.Min(trafficLimit,car.HumanTargetSpeed);
                        car.Control.throttleLowTargetSpeed=Mathf.Min(car.NormalMinimum,car.Control.targetSpeed);
                    }
                }
                if(racing&&!car.HumanPaceActive&&car.PaceReference!=null&&!car.Traffic.holdGridLane
                    &&!car.Traffic.blockedByDefender&&!car.Traffic.cornerFollowing&&!car.QueueManoeuvre&&!car.Traffic.reverse&&!car.ForwardWallBlocked
                    &&speed>8)
                {
                    var progress=RacerProgressManager.Instance;int pi=progress.racingTeamIds.IndexOf(car.Car.cachedRacingTeamIDComponent.RacingTeamId);
                    if(pi>=0&&car.PaceReference.TryLocalPace(progress.timesOnProgressPath[pi].time,localPosition,
                        new Point3(heading.x,0,heading.y),new Point3(velocities.motionDirection2D.x,0,velocities.motionDirection2D.y),
                        car.Car.condition.Fuel,car.Car.condition.TireHealth,car.Car.condition.BodyHealth,car.Settings.brakingDeceleration,out var action,out var measured,
                        car.Settings.humanFullThrottleMatchDistance,car.Settings.useTightOffLineHumanPace&&Mathf.Abs(laneDelta)>=2.5f,car.Settings.humanAccelerationPreviewSeconds,car.Settings.humanLiftBrakeMatchDistance)
                        &&(Mathf.Abs(laneDelta)<2.5f||action==AiCornerAction.FullThrottle||car.Settings.useTightOffLineHumanPace))
                    {
                        float cap=Mathf.Min(car.Settings.maximumSpeed,car.PlanningCeiling);
                        if(car.AuthoredCaps!=null)cap=Mathf.Min(cap,Mathf.Min(car.AuthoredCaps.Project(localPosition).maximumSpeed,
                            Mathf.Min(car.AuthoredCaps.Project(new Point3(target.targetSteerPosition.x-car.Origin.x,0,target.targetSteerPosition.y-car.Origin.z)).maximumSpeed,
                                car.AuthoredCaps.Project(new Point3(target.targetThrottlePosition.x-car.Origin.x,0,target.targetThrottlePosition.y-car.Origin.z)).maximumSpeed)));
                        car.HumanTargetSpeed=Mathf.Min(measured*(action==AiCornerAction.FullThrottle?1:car.Settings.humanLiftBrakePaceScale),cap);
                        car.HumanPaceActive=true;car.HumanFullThrottle=action==AiCornerAction.FullThrottle;car.HumanAction=action;
                        car.Control.targetSpeed=Mathf.Min(trafficLimit,car.HumanTargetSpeed);
                        car.Control.throttleLowTargetSpeed=Mathf.Min(car.NormalMinimum,car.Control.targetSpeed);
                    }
                    else if(pi>=0&&Mathf.Abs(laneDelta)<2.5f&&car.PaceReference.TryLocalFullThrottle(progress.timesOnProgressPath[pi].time,new Point3(p.x,0,p.z),
                        new Point3(heading.x,0,heading.y),new Point3(velocities.motionDirection2D.x,0,velocities.motionDirection2D.y),
                        car.Car.condition.Fuel,car.Car.condition.TireHealth,car.Car.condition.BodyHealth,car.Settings.brakingDeceleration,out var reference,car.Settings.humanAccelerationPreviewSeconds))
                    {
                        car.HumanTargetSpeed=Mathf.Min(planned,reference);
                        car.HumanPaceActive=true;car.HumanFullThrottle=true;car.HumanAction=AiCornerAction.FullThrottle;
                        car.Control.targetSpeed=Mathf.Min(trafficLimit,car.HumanTargetSpeed);
                        car.Control.throttleLowTargetSpeed=Mathf.Min(car.NormalMinimum,car.Control.targetSpeed);
                    }
                }
                if(racing&&!car.HumanPaceActive&&car.PaceReference!=null&&car.DrivingCorner.action==AiCornerAction.Brake
                    &&!car.Traffic.holdGridLane&&!car.Traffic.blockedByDefender&&!car.Traffic.cornerFollowing
                    &&!car.QueueManoeuvre&&!car.Traffic.reverse&&!car.ForwardWallBlocked&&speed>8&&Mathf.Abs(laneDelta)<2.5f
                    &&heading.x*velocities.motionDirection2D.x+heading.y*velocities.motionDirection2D.y>.8f
                    &&velocities.motionDirection2D.x*forward.x+velocities.motionDirection2D.y*forward.z>.9f)
                {
                    var progress=RacerProgressManager.Instance;int pi=progress.racingTeamIds.IndexOf(car.Car.cachedRacingTeamIDComponent.RacingTeamId);
                    if(pi>=0&&car.PaceReference.TryBrakingCornerEvidence(progress.timesOnProgressPath[pi].time,
                        car.Car.condition.Fuel,car.Car.condition.TireHealth,car.Car.condition.BodyHealth,out var observed))
                        car.HumanBrakingFloor=AiLongitudinalControl.HumanBrakingCornerFloor(0,car.Control.targetSpeed,
                            car.CornerSpeedTarget,car.DrivingCorner.radius,car.PaceReference.ConservativeCornerAcceleration,
                            observed*car.Settings.pacePercent[AiRacePlan.Superstar]/100);
                }
                AiRuntimeProfile.End(AiWorkStage.HumanPace,paceStarted);
                car.StraightCorridorClear=false;
                if(racing&&!car.HumanPaceActive&&!car.Traffic.holdGridLane&&!car.Traffic.defending&&!car.Traffic.cornerTraffic&&car.Traffic.lane==0
                    &&!car.QueueManoeuvre&&speed>=12&&Mathf.Abs(laneDelta)<.5f
                    &&instance.TryStraightCorridor(car,ref target,position2d,heading,velocities.motionDirection2D))
                {
                    car.StraightCorridorClear=true;
                    // Human quick laps carry speed through these clear bends
                    // with less alternating steering. Retain native positional
                    // pursuit and reduce only its future-tangent contribution.
                    car.Control.steerTangentWeight=car.NormalSteerTangent*.5f;
                    car.Control.targetSpeed=Mathf.Min(trafficLimit,car.CorridorSpeedLimit);
                    if(brakingMargin>car.Settings.brakingMargin||car.RoadRebelBrakingPreview>0
                        ||car.StraightReferenceSpeed>car.CornerReferenceSpeed)
                        car.Control.targetSpeed=Mathf.Min(car.Control.targetSpeed,planned);
                    car.Control.throttleLowTargetSpeed=Mathf.Min(car.NormalMinimum,car.Control.targetSpeed);
                }
                if(racing&&car.Traffic.holdGridLane&&!aligning)
                {
                    float splineOffset=car.Traffic.lane*spacing*laneWeight;
                    target.targetSteerPosition+=new Vector2(forward.z,-forward.x)*(desiredOffset-splineOffset);
                    targetChanged=true;
                }
                if(aligning)
                {
                    // At walking speed the ordinary long lookahead cannot
                    // turn out of a close queue. Aim locally into the reserved
                    // validated lane; the native steering PID still executes.
                    var road=new Vector2(forward.x,forward.z);
                    float approach=speed<4&&car.Traffic.lead>=0?.2f:TrafficTime<car.TrafficState.nextReverseAt?1f:2.5f+speed*.2f;
                    if(car.QueueManoeuvre)approach=Mathf.Max(2.5f,Mathf.Abs(laneDelta)*1.5f);
                    target.targetSteerPosition=position2d
                        +road*approach+new Vector2(road.y,-road.x)*laneDelta;
                    if(car.QueueManoeuvre)
                    {
                        var delta=target.targetSteerPosition-position2d;
                        float turn=Mathf.Clamp(Vector2.SignedAngle(heading,delta),-85,85)*Mathf.Deg2Rad;
                        var direction=new Vector2(heading.x*Mathf.Cos(turn)-heading.y*Mathf.Sin(turn),heading.x*Mathf.Sin(turn)+heading.y*Mathf.Cos(turn));
                        target.targetSteerPosition=position2d+direction*Mathf.Max(.2f,delta.magnitude);
                    }
                    targetChanged=true;
                }
                if(racing && !target.isStop && !aligning && !car.Traffic.reverse && !car.Traffic.holdGridLane &&
                    !car.ForwardWallBlocked && !car.InCautionArea && !car.UsingCautionRoutes && !car.MantraSoloActive &&
                    !car.QueueManoeuvre && !car.Traffic.creep && !car.Traffic.aligning &&
                    car.StartStraight.Contains(localPosition) && !PitManager.Instance.IsRacerInPitLane(aiManager.GetId(aiIndex)))
                {
                    var direction=velocities.motionDirection2D;
                    car.GridAcceleration=car.StartStraight.Accelerate(localPosition,new Point3(direction.x,0,direction.y),
                        speed,car.Settings.brakingDeceleration) && Vector2.Dot(direction,heading)>.94f;
                    if(car.HasGridLine && car.Traffic.lane==0 && !defensive && speed>=8 && !car.Traffic.nudge &&
                        !car.Traffic.pushTraffic && !car.Traffic.cornerContact && car.Traffic.alongsideSteeringOffset==0)
                    {
                        var origin2=new Vector2(car.Origin.x,car.Origin.z);
                        var point=target.targetSteerPosition-origin2;
                        float station=car.StartStraight.Station(new Point3(point.x,0,point.y));
                        float along=station-car.GridStart;
                        float blend=Mathf.SmoothStep(0,1,Mathf.Min(along,car.GridSpan-along)/12);
                        blend*=Mathf.SmoothStep(0,1,(car.StartStraight.Station(localPosition)-car.StartStraight.Begin)/12);
                        if(blend>0)
                        {
                            var goal=origin2+car.GridFrom+car.GridDelta*(along/car.GridSpan);
                            target.targetSteerPosition=Vector2.Lerp(target.targetSteerPosition,goal,blend);
                            target.targetSteerForward=Vector2.Lerp(target.targetSteerForward,car.GridDelta.normalized,blend).normalized;
                            targetChanged=true;
                        }
                    }
                }
                car.AlongsideSteeringOffset=0;
                if(car.Traffic.alongsideSteeringOffset!=0&&!aligning&&!target.isStop&&!car.ForwardWallBlocked&&!car.YawSteeringCommand.active)
                {
                    // Stay within the same clearance budget as the stock avoidance offset.
                    float allowed=Mathf.Abs(car.NormalAvoidance);
                    car.AlongsideSteeringOffset=Mathf.Clamp(car.Traffic.alongsideSteeringOffset,-allowed,allowed);
                    if(car.AlongsideSteeringOffset!=0)
                    {
                        target.targetSteerPosition+=new Vector2(forward.z,-forward.x)*car.AlongsideSteeringOffset;
                        targetChanged=true;
                    }
                }
                if(targetChanged)
                {
                    var steerDelta=target.targetSteerPosition-position2d;var throttleDelta=target.targetThrottlePosition-position2d;
                    target.directionToSteerTarget=steerDelta.normalized;target.distanceToSteerTarget=steerDelta.magnitude;
                    target.directionToThrottleTarget=throttleDelta.normalized;target.distanceToThrottleTarget=throttleDelta.magnitude;
                    targets[aiIndex]=target;
                }
                // The native angle lookahead adds slowdown to the braking
                // envelope. Recover part of it on entry, tapering to the native
                // apex target. Off-line/recovery slowing remains unchanged.
                bool yawPlanAligned=car.YawSteeringCommand.active&&Mathf.Abs(laneDelta)<1.75f
                    &&velocities.motionDirection2D.x*forward.x+velocities.motionDirection2D.y*forward.z>.95f;
                float regionalAlignment=car.Settings.PlannedSpeedAlignmentAt(courseProgress);
                bool preferRegionalAlignment=regionalAlignment>AiRaceSettings.DefaultPlannedSpeedAlignmentTolerance;
                if(racing&&clearMainLane&&car.LearnedMainLine!=null
                    &&!car.QueueManoeuvre&&!car.Traffic.reverse&&!car.ForwardWallBlocked&&!target.isStop&&speed>17)
                {
                    if(car.UseRoadRebelAdaptiveSteering)
                        car.ApproachLiftThrottle=car.Settings.ApproachLiftThrottleAt(courseProgress,speed);
                    else if((car.PublishedFittedMantra||instance.benchmark?.samplePhysicsTicks==true)
                        &&(car.Settings.approachLiftRegions?.Length>0||car.Settings.approachCoastRegions?.Length>0)
                        &&car.ForwardSweepClearance>=ForwardSweepDistance&&Mathf.Abs(laneDelta)<2.5f)
                    {
                        float lift=car.Settings.ApproachLiftThrottleAt(courseProgress,speed);
                        float coast=instance.benchmark?.samplePhysicsTicks==true&&instance.benchmark.vehicle=="80s-gp-generic"
                            ?car.Settings.ApproachCoastDecelerationAt(courseProgress):0;
                        var motion=velocities.motionDirection2D;
                        if((lift<1||coast>0)&&Vector2.Dot(heading,motion)>.90f&&MantraCorridorClear(car,speed,heading,motion,4))
                        {
                            car.ApproachLiftThrottle=lift;
                            car.ApproachCoastDeceleration=coast;
                        }
                    }
                }
                if(racing&&car.UseRoadRebelAdaptiveSteering&&car.Settings.useRoadRebelApproachCoast
                    &&preferRegionalAlignment&&clearMainLane&&car.LearnedMainLine!=null
                    &&!car.QueueManoeuvre&&!car.Traffic.reverse&&!car.ForwardWallBlocked&&!target.isStop
                    &&speed>17&&Mathf.Abs(laneDelta)<3.15f&&car.NativePathRadius>0&&car.TrafficLines[1]!=null
                    &&Vector2.Dot(heading,velocities.motionDirection2D)>.80f
                    &&Vector2.Dot(velocities.motionDirection2D,target.directionToSteerTarget)>.94f)
                {
                    var motion=velocities.motionDirection2D;
                    var ahead=new Point3(p.x+4*motion.x,0,p.z+4*motion.y);
                    double clearance=Math.Min(car.TrafficLines[1].RoadClearanceAt(localPosition),car.TrafficLines[1].RoadClearanceAt(ahead));
                    car.RoadRebelApproachCoast=clearance>=car.NativePathRadius+.5f;
                }
                if(racing&&car.UseRoadRebelAdaptiveSteering&&car.Settings.useRoadRebelSmallAngleSteering
                    &&car.LearnedMainLine!=null&&clearMainLane&&speed>=20&&!aligning&&!car.QueueManoeuvre
                    &&!car.Traffic.reverse&&!car.ForwardWallBlocked&&!target.isStop
                    &&Mathf.Abs(laneDelta)<2.75f&&car.NativePathRadius>0&&car.TrafficLines[1]!=null)
                {
                    float strength=Mathf.Clamp01(3*(1-car.Settings.SteeringTangentAt(steeringProgress)));
                    if(strength>0)
                    {
                        var motion=velocities.motionDirection2D;
                        var ahead=new Point3(p.x+3.5f*motion.x,0,p.z+3.5f*motion.y);
                        double clearance=Math.Min(car.TrafficLines[1].RoadClearanceAt(localPosition),
                            car.TrafficLines[1].RoadClearanceAt(ahead))-car.NativePathRadius;
                        car.SmallAngleSteeringWeight=strength*Mathf.Clamp01((speed-20)/3)
                            *Mathf.Clamp01((2.75f-Mathf.Abs(laneDelta))/1.15f)
                            *Mathf.Clamp01(((float)clearance-.45f)/.65f);
                    }
                }
                if(car.HasRegionalSteeringDerivative)
                {
                    float derivativeScale=racing&&clearMainLane&&speed>=16&&!aligning&&!car.QueueManoeuvre
                        &&!car.Traffic.reverse&&!car.ForwardWallBlocked&&Mathf.Abs(laneDelta)<2.5f
                        ?car.Settings.SteeringDerivativeAt(steeringProgress):1;
                    var gains=car.BaseSteeringPid;
                    gains.kD*=derivativeScale;
                    car.Control.steerOverridePID=gains;
                }
                if(racing&&car.UseRoadRebelAdaptiveSteering&&car.SpatialSteeringReference!=null
                    &&clearMainLane&&!aligning&&!car.QueueManoeuvre&&!car.Traffic.reverse&&!car.ForwardWallBlocked
                    &&speed>=15&&speed<=33&&Mathf.Abs(laneDelta)<2.75f&&car.NativePathRadius>0&&car.TrafficLines[1]!=null)
                {
                    var motion=velocities.motionDirection2D;
                    bool regional=car.Settings.roadRebelSpatialSteeringRegions?.Length>0;
                    float strength=regional?car.Settings.RoadRebelSpatialWeightAt(courseProgress)
                        :speed>=18?.4f*Mathf.Clamp01(3*(1-car.Settings.SteeringTangentAt(steeringProgress))):0;
                    if(strength>0&&Vector2.Dot(heading,motion)>.82f)
                    {
                        var ahead=new Point3(p.x+4*motion.x,0,p.z+4*motion.y);
                        double clearance=Math.Min(car.TrafficLines[1].RoadClearanceAt(localPosition),car.TrafficLines[1].RoadClearanceAt(ahead));
                        float reserve=Mathf.Clamp01(((float)clearance-car.NativePathRadius-.55f)/.75f);
                        if(reserve>0&&car.SpatialSteeringReference.TryRoadRebelHeading(courseProgress,localPosition,
                            new Point3(motion.x,0,motion.y),speed,regional?.72f:.84f,
                            out var desiredYaw,out var desiredAcceleration,out var confidence))
                        {
                            float yaw=car.Car.cachedRigidbody.angularVelocity.y;
                            float slip=Vector2.SignedAngle(heading,motion)*Mathf.Deg2Rad;
                            float correction=Mathf.Clamp(desiredAcceleration+2*(desiredYaw-yaw),-6,6);
                            car.SpatialSteeringCommand=Mathf.Clamp((correction+2.005f*yaw-.439f*speed*slip)/6.294f,-1,1);
                            car.SpatialSteeringWeight=strength*reserve*confidence;
                        }
                    }
                }
                car.RoadRebelYawWeight=0;
                if(racing&&car.UseRoadRebelAdaptiveSteering&&car.Settings.useRoadRebelYawSteering
                    &&car.LearnedMainLine!=null&&clearMainLane&&speed>=16&&!aligning&&!car.QueueManoeuvre
                    &&!car.Traffic.reverse&&!car.ForwardWallBlocked&&car.NativePathRadius>0&&car.TrafficLines[1]!=null)
                {
                    float regionWeight=Mathf.Clamp01(2*(1-car.Settings.SteeringTangentAt(steeringProgress)));
                    var motion=velocities.motionDirection2D;
                    if(regionWeight>0&&Vector2.Dot(heading,motion)>.74f&&Mathf.Abs(laneDelta)<3.25f)
                    {
                        var ahead=new Point3(p.x+3.5f*motion.x,0,p.z+3.5f*motion.y);
                        double clearance=Math.Min(car.TrafficLines[1].RoadClearanceAt(localPosition),
                            car.TrafficLines[1].RoadClearanceAt(ahead))-car.NativePathRadius;
                        car.RoadRebelYawWeight=.55f*regionWeight*Mathf.Clamp01(((float)clearance-.35f)/.70f);
                        if(car.RoadRebelYawWeight>0)
                        {
                            var body=car.Car.cachedRigidbody;
                            speedPlan.Ahead(localPosition,Mathf.Clamp(speed*.53f,9,17),out var pursuit,out var unused,true);
                            car.YawSteeringTarget=pursuit;
                            car.YawSteeringCommand=AiYawSteering.ComputeRoadRebel(localPosition,new Point3(heading.x,0,heading.y),
                                new Point3(body.velocity.x,0,body.velocity.z),body.angularVelocity.y,pursuit,timeStep,car.YawSteeringState);
                        }
                    }
                }
                if(!car.YawSteeringCommand.active)car.YawSteeringState.Reset();
                car.ReleaseSteeringInSlide=racing&&car.UseRoadRebelAdaptiveSteering&&car.Settings.useRoadRebelSlideRelease
                    &&car.LearnedMainLine!=null&&clearMainLane&&speed>=18&&!aligning&&!car.QueueManoeuvre
                    &&!car.Traffic.reverse&&!car.ForwardWallBlocked&&car.Settings.SteeringTangentAt(steeringProgress)<.99f;
                bool regionalPlanAligned=preferRegionalAlignment&&clearMainLane&&speed>=12&&Mathf.Abs(laneDelta)<regionalAlignment
                    &&heading.x*forward.x+heading.y*forward.z>.9f
                    &&velocities.motionDirection2D.x*forward.x+velocities.motionDirection2D.y*forward.z>.9f
                    &&heading.x*velocities.motionDirection2D.x+heading.y*velocities.motionDirection2D.y>.85f
                    &&car.NativePathRadius>0&&car.TrafficLines[1]!=null
                    &&car.TrafficLines[1].RoadClearanceAt(new Point3(p.x,0,p.z))>=car.NativePathRadius+.35f;
                // The Road Rebel can point into a corner while still moving
                // cleanly along the line. Keep the braking envelope through
                // that slide so the native heading cap does not brake twice.
                bool motionAlignedPace=car.UseRoadRebelController&&car.Settings.useRoadRebelMotionAlignedPace
                    &&racing&&car.DrivingCorner.action==AiCornerAction.Brake&&car.LearnedMainLine!=null
                    &&clearMainLane&&!car.QueueManoeuvre&&!car.Traffic.reverse&&!car.ForwardWallBlocked
                    &&speed>=16&&Mathf.Abs(laneDelta)<Mathf.Max(2.25f,regionalAlignment)
                    &&velocities.motionDirection2D.x*forward.x+velocities.motionDirection2D.y*forward.z
                        >(preferRegionalAlignment?.95f:.97f)
                    &&Vector2.Dot(heading,velocities.motionDirection2D)>.72f
                    &&car.NativePathRadius>0&&car.TrafficLines[1]!=null
                    &&car.TrafficLines[1].RoadClearanceAt(localPosition)>=car.NativePathRadius+.45f;
                car.MotionAlignedPace=motionAlignedPace;
                // At a validated regional handoff, hold a portion of the
                // geometric target through the first lateral-error boundary.
                // The native cap resumes progressively toward the edge.
                car.MotionAlignedPaceBlend=0;
                if(!motionAlignedPace&&preferRegionalAlignment&&clearMainLane&&racing
                    &&car.UseRoadRebelController&&car.Settings.useRoadRebelMotionAlignedPace&&car.LearnedMainLine!=null
                    &&car.DrivingCorner.action==AiCornerAction.Brake&&speed>=16
                    &&!car.QueueManoeuvre&&!car.Traffic.reverse&&!car.ForwardWallBlocked
                    &&Mathf.Abs(laneDelta)<(car.Settings.useRoadRebelLocalBrakeBlend?3.8f:3.1f)
                    &&Vector2.Dot(heading,velocities.motionDirection2D)>.78f
                    &&car.NativePathRadius>0&&car.TrafficLines[1]!=null)
                {
                    double clearance=car.TrafficLines[1].RoadClearanceAt(localPosition)-car.NativePathRadius;
                    float reserve=Mathf.Clamp01(((float)clearance-.45f)/.70f);
                    float lateralWeight=Mathf.Clamp01((3.1f-Mathf.Abs(laneDelta))/.8f);
                    float regionWeight=(regionalAlignment-AiRaceSettings.DefaultPlannedSpeedAlignmentTolerance)/.75f;
                    float roadAlignment=velocities.motionDirection2D.x*forward.x+velocities.motionDirection2D.y*forward.z;
                    if(car.Settings.useRoadRebelLocalBrakeBlend)
                    {
                        float targetAlignment=Vector2.Dot(velocities.motionDirection2D,target.directionToSteerTarget);
                        // Stay with the selected drive target through a short slide
                        // only while the moving footprint still has road support.
                        // Check ahead along motion as well as under the car.
                        var motion=velocities.motionDirection2D;
                        var ahead=new Point3(p.x+4*motion.x,0,p.z+4*motion.y);
                        float aheadClearance=(float)car.TrafficLines[1].RoadClearanceAt(ahead)-car.NativePathRadius;
                        float sweepReserve=Mathf.Clamp01((aheadClearance-.40f)/.65f);
                        if(car.Settings.useRoadRebelBodyEnvelopePace&&car.Settings.forceAssistMultiplier==1
                            &&targetAlignment>.93f)
                        {
                            // A sliding car's oriented box can remain supported after
                            // its enclosing disk reaches the edge. Keep a .25 m body reserve.
                            var shape=instance.Shape(car.Car);
                            var bodyForward=new Point3(heading.x,0,heading.y);
                            float bodyClearance=(float)car.TrafficLines[1].RoadFootprintClearanceAt(
                                localPosition,bodyForward,shape.halfWidth,shape.halfLength);
                            float aheadBodyClearance=(float)car.TrafficLines[1].RoadFootprintClearanceAt(
                                ahead,bodyForward,shape.halfWidth,shape.halfLength);
                            reserve=Mathf.Clamp01((bodyClearance-.25f)/.70f);
                            sweepReserve=Mathf.Clamp01((aheadBodyClearance-.25f)/.65f);
                        }
                        float tracking=Mathf.Clamp01((targetAlignment-.93f)/.06f);
                        float chordLaneWeight=Mathf.Clamp01((3.8f-Mathf.Abs(laneDelta))/1.15f);
                        car.MotionAlignedPaceBlend=.95f*Mathf.Min(reserve,sweepReserve)*chordLaneWeight*regionWeight*tracking;
                    }
                    else if(roadAlignment>.9f)
                        car.MotionAlignedPaceBlend=.65f*reserve*lateralWeight*regionWeight;
                }
                if(racing&&!car.QueueManoeuvre&&!car.Traffic.reverse&&!car.ForwardWallBlocked
                    &&(car.HumanPaceActive||car.HumanBrakingFloor>0||yawPlanAligned
                        ||Mathf.Abs(laneDelta)<1.75f&&heading.x*forward.x+heading.y*forward.z>(car.DrivingCorner.action==AiCornerAction.Brake?.85f:.97f)
                        ||regionalPlanAligned||motionAlignedPace||car.MotionAlignedPaceBlend>0))plannedSpeedOwner=car;
                if(plannedSpeedOwner==null&&racing&&clearMainLane&&instance.benchmark?.mantraPaceWindow!=null
                    &&car.DrivingCorner.action==AiCornerAction.Brake&&!car.QueueManoeuvre&&!aligning&&!car.Traffic.reverse
                    &&!car.ForwardWallBlocked&&!target.isStop&&car.ForwardSweepClearance>=ForwardSweepDistance
                    &&Mathf.Abs(laneDelta)<2.8f&&speed>=18&&Vector2.Dot(heading,velocities.motionDirection2D)>.90f
                    &&Vector2.Dot(target.directionToSteerTarget,velocities.motionDirection2D)>.98f)
                    car.MantraPaceWeight=MantraApproachPaceWeight(car,courseProgress,speed,heading,velocities.motionDirection2D);
                AiRuntimeProfile.End(AiWorkStage.ControlPreparation,__state.Start);
            }
            private static float MantraForecastGain(CircuitCar car,float progress,Point3 position,float margin,float planned,
                float speed,Vector2 heading,Vector2 motion)
            {
                foreach(var window in instance.benchmark.mantraBrakingForecast)
                {
                    if(!(progress>window[0]&&progress<window[1]))continue;
                    if(speed<18||car.Traffic.lane!=0||car.Traffic.holdGridLane||car.Traffic.defending
                        ||car.Traffic.reverse||car.Traffic.nudge||car.Traffic.cornerTraffic||car.Traffic.cornerFollowing
                        ||car.Traffic.blockedByDefender||car.Traffic.pushTraffic||car.QueueManoeuvre
                        ||car.ForwardWallBlocked||Vector2.Dot(heading,motion)<.90f
                        ||car.Car.gameObject.layer==RacingSystemsConfig.Instance.ghostingLayer)return 0;
                    float gain=Mathf.Clamp(car.MantraBrakingPlan.Target(position,margin)-planned,0,1.25f);
                    if(gain==0||!MantraCorridorClear(car,speed,heading,motion,4))return 0;
                    float span=Mathf.Min(.004f,(window[1]-window[0])*.25f);
                    float taper=Mathf.Clamp01(Mathf.Min(progress-window[0],window[1]-progress)/span);
                    return gain*taper*taper*(3-2*taper);
                }
                return 0;
            }
            private static float MantraApproachPaceWeight(CircuitCar car,float progress,float speed,Vector2 heading,Vector2 motion)
            {
                var window=instance.benchmark.mantraPaceWindow;
                if(!(progress>window[0]&&progress<window[1])||!MantraCorridorClear(car,speed,heading,motion,6))return 0;
                float taper=Mathf.Clamp01(Mathf.Min(progress-window[0],window[1]-progress)/.003f);
                return taper*taper*(3-2*taper);
            }
            internal static bool MantraCorridorClear(CircuitCar car,float speed,Vector2 heading,Vector2 motion,float reach)
            {
                if(car.LearnedMainLine==null)return false;
                var position=car.PlanningPosition;
                var local=position-car.Origin;
                var shape=instance.Shape(car.Car);
                var body=car.Car.cachedRigidbody;
                int steps=Mathf.CeilToInt(reach/.25f);
                for(int i=0;i<=steps;i++)
                {
                    float distance=i*reach/steps;
                    float yaw=body.angularVelocity.y*distance/speed;
                    float c=Mathf.Cos(yaw),s=Mathf.Sin(yaw);
                    var axis=new Point3(heading.x*c+heading.y*s,0,heading.y*c-heading.x*s);
                    var point=new Point3(local.x+motion.x*distance,0,local.z+motion.y*distance);
                    // Reserve covers the road margin and motion between the sampled boxes.
                    if(car.LearnedMainLine.RoadFootprintClearanceAt(point,axis,shape.halfWidth,shape.halfLength)<.40)return false;
                }
                var direction=new Vector3(motion.x,0,motion.y);
                float radius=Mathf.Sqrt(shape.halfWidth*shape.halfWidth+shape.halfLength*shape.halfLength)+.15f;
                var box=new Vector3(radius,shape.halfHeight+.10f,reach*.5f+radius);
                foreach(var collider in Physics.OverlapBox(position+direction*(reach*.5f),box,Quaternion.LookRotation(direction),~0,QueryTriggerInteraction.Collide))
                {
                    if(collider.attachedRigidbody==body||collider.gameObject.layer==RacingSystemsConfig.Instance.ghostingLayer)continue;
                    if(collider.isTrigger)
                    {
                        if(collider.GetComponent<PenaltyTrigger>()!=null||collider.GetComponentInParent<PitLaneArea>()!=null)return false;
                    }
                    else if(collider.GetComponent<DrivingSurfaceMaterialComponent>()==null)return false;
                }
                return true;
            }
            private static void Finalizer(Invocation __state){plannedSpeedOwner=__state.Previous;controlSpeedOwner=__state.PreviousControl;AiRuntimeProfile.End(AiWorkStage.ControlTotal,__state.Start);}
            private static void Postfix(object __instance,RacerAiManager aiManager,int aiIndex,ref RacerAiManager.ControlValues controlValues)
            {
                var car=Find(aiManager,aiIndex);if(car==null||!NetworkServer.active)return;
                if (aiManager.GetMode(aiIndex)==RacerAiMode.Pit && car.PitReverse)
                {
                    var body = car.Car.cachedRigidbody;
                    var shape = instance.Shape(car.Car);
                    var rear = -(body.rotation * Vector3.forward);
                    bool clear = true;
                    foreach (var obstacle in Physics.OverlapBox(body.position + rear * (shape.halfLength + 1.5f),
                        new Vector3(shape.halfWidth, shape.halfHeight, 1.5f), body.rotation, ~0, QueryTriggerInteraction.Ignore))
                    {
                        if (obstacle.attachedRigidbody == body || obstacle.gameObject.layer == RacingSystemsConfig.Instance.ghostingLayer
                            || obstacle.GetComponent<DrivingSurfaceMaterialComponent>() != null) continue;
                        clear = false;
                        break;
                    }
                    float forward = aiManager.GetAutomobileVelocities(aiIndex).forwardSpeed;
                    float command = (clear ? -3f : 0f) - forward;
                    controlValues.steer = 0;
                    controlValues.throttle = Mathf.Clamp01(command);
                    controlValues.brake = Mathf.Clamp01(-command);
                    return;
                }
                if(car.PitEntryBrake>0 && aiManager.GetMode(aiIndex)==RacerAiMode.Pit
                    && !(bool)NativeReversing.GetValue(__instance) && (float)ReverseBlockedTimer.GetValue(__instance)<=0)
                {
                    controlValues.throttle=0;
                    controlValues.brake=Mathf.Max(controlValues.brake,car.PitEntryBrake);
                    return;
                }
                if(car.PitEntrySegment>=0 && aiManager.GetMode(aiIndex)==RacerAiMode.Pit
                    && !(bool)NativeReversing.GetValue(__instance) && (float)ReverseBlockedTimer.GetValue(__instance)<=0)
                {
                    var action=car.PitEntryKnots[car.PitEntrySegment].waypointAction;
                    var motion=aiManager.GetAutomobileVelocities(aiIndex);
                    // An open-line brake or lift must not hold a queued car on the same
                    // segment forever. Return pedals to the native pit driver until it leaves.
                    if(motion.forwardSpeed<5f && (action==AiWaypointAction.Brake || action==AiWaypointAction.Lift))
                        car.EntryPedalsReleased=true;
                    car.Coasting=false;
                    car.ActiveWaypointAction=car.EntryPedalsReleased?AiWaypointAction.Automatic:action;
                    if(car.EntryPedalsReleased)return;
                    if(action==AiWaypointAction.Accelerate)
                    {controlValues.throttle=1;controlValues.brake=0;}
                    else if(action==AiWaypointAction.Lift || action==AiWaypointAction.Brake)
                    {
                        controlValues.throttle=0;
                        controlValues.brake=action==AiWaypointAction.Brake && motion.forwardSpeed>.3f?1:0;
                        car.Coasting=action==AiWaypointAction.Lift;
                    }
                    return;
                }
                if(aiManager.GetMode(aiIndex)!=RacerAiMode.Race)return;
                ApplyRaceControls(__instance,aiManager,aiIndex,car,ref controlValues);
                if(car.GridAcceleration && !car.StartLineActive && !car.PitExitLineActive &&
                    !(bool)NativeReversing.GetValue(__instance) && (float)ReverseBlockedTimer.GetValue(__instance)<=0)
                {
                    // Override only the live pedals. Preserve the saved waypoint
                    // values and use them normally outside the clear straight.
                    controlValues.throttle=1;
                    controlValues.brake=0;
                    car.Coasting=false;
                    car.ActiveWaypointTargetKmh=0;
                    car.ActiveWaypointAction=AiWaypointAction.Accelerate;
                    // This straight is reused every lap. Let slower rivals lift
                    // once up to speed, retaining the original launch controls.
                    if(!car.ReducedRivalPace)return;
                }
                // Only lift at cruise. Never change PID targets, acceleration
                // out of corners, braking, traffic manoeuvres or recovery.
                if(car.DifficultySpeedLimit.HasValue&&controlValues.throttle>0&&controlValues.brake<=0
                    &&!car.Traffic.reverse&&!car.QueueManoeuvre&&!car.Traffic.nudge&&!car.Traffic.pushTraffic
                    &&!car.StartLineActive&&!car.PitExitLineActive&&!(bool)NativeReversing.GetValue(__instance))
                {
                    var motion=aiManager.GetAutomobileVelocities(aiIndex);
                    float distance=car.DrivingCorner.id<0?float.PositiveInfinity:car.DrivingCorner.distance;
                    if(motion.forwardSpeed>0&&AiRacePlan.ShouldLiftOnStraight(motion.speed,car.DifficultySpeedLimit.Value,
                        controlValues.steer,car.Control.targetSpeed,distance))
                        controlValues.throttle=0;
                }
            }

            private static void ApplyRaceControls(object __instance,RacerAiManager aiManager,int aiIndex,
                CircuitCar car,ref RacerAiManager.ControlValues controlValues)
            {
                car.Coasting=false;
                car.MantraMotionSteeringDelta=0;
                car.MantraCurvatureDelta=car.MantraCurvatureWeight=0;
                car.NativeBrakeCommand=controlValues.brake;
                if((car.StartLineActive || car.PitExitLineActive) && !(bool)NativeReversing.GetValue(__instance) && (float)ReverseBlockedTimer.GetValue(__instance)<=0)
                {
                    car.ActiveWaypointAction=car.OpenKnot.waypointAction;
                    car.ActiveWaypointTargetKmh=car.PitExitLineActive?car.OpenKnot.waypointTargetKmh:0;
                    if(car.ActiveWaypointTargetKmh>0)
                    {
                        ApplyWaypointSpeed(car,car.OpenKnot,aiManager.GetAutomobileVelocities(aiIndex).speed,ref controlValues);
                        return;
                    }
                    switch(car.OpenKnot.waypointAction)
                    {
                        case AiWaypointAction.Accelerate: controlValues.throttle=1;controlValues.brake=0;break;
                        case AiWaypointAction.Brake:
                            controlValues.throttle=0;
                            var motion=aiManager.GetAutomobileVelocities(aiIndex);
                            controlValues.brake=motion.forwardSpeed>.3f?1:0;
                            // The first Zandvoort brake strip assumes an uninterrupted
                            // run. A bumped car may already be below its corner plan.
                            if(car.StartLineActive && car.ZandvoortLaunch && instance.cars.Count>1
                                && motion.forwardSpeed>0 && motion.speed<car.ForecastTrafficLimit)
                            {
                                float release=Mathf.Min(16f,car.Control.targetSpeed);
                                controlValues.brake=Mathf.Min(controlValues.brake,Mathf.Clamp01((motion.speed-release)*.5f));
                                car.Coasting=controlValues.brake==0;
                            }
                            break;
                        case AiWaypointAction.Lift: controlValues.throttle=controlValues.brake=0;car.Coasting=true;break;
                    }
                    return;
                }
                // Back straight at walking speed to create steering room.
                // Arrest reverse motion before the native PID steers forward
                // into the reserved route through collision-checked steps.
                if(car.Traffic.reverse)
                {
                    float backward=-aiManager.GetAutomobileVelocities(aiIndex).forwardSpeed;
                    float command=Mathf.Clamp((2.5f-backward)*.6f,-1,1);
                    controlValues.steer=0;
                    controlValues.brake=Mathf.Max(0,command);controlValues.throttle=Mathf.Max(0,-command);
                }
                else if((TrafficTime<car.TrafficState.nextReverseAt||car.Traffic.lead>=0)&&aiManager.GetAutomobileVelocities(aiIndex).forwardSpeed<-.1f)
                {
                    // Brake means reverse throttle in the native automatic
                    // gearbox. A low corner target must not keep accelerating
                    // backwards after the escape pulse has ended.
                    controlValues.steer=0;controlValues.throttle=1;controlValues.brake=0;
                }
                else if(car.Traffic.nudge)
                {
                    var motion=aiManager.GetAutomobileVelocities(aiIndex);
                    float speed=car.UseMotionSpeedForNudge?AiLongitudinalControl.NudgeSpeed(motion.forwardSpeed,motion.speed):motion.forwardSpeed;
                    float target=speed>=4?car.Control.targetSpeed:Mathf.Min(car.Control.targetSpeed,car.Traffic.speedLimit);
                    // Vehicle avoidance must not cancel arcade pushing. Use
                    // the road/corner envelope instead of the proximity radar;
                    // keep ordinary corner braking and native engine force.
                    if(car.Traffic.pushTraffic)
                    {
                        if(car.DedicatedPose)
                            car.PushCornerTarget=AiLongitudinalControl.OnlinePushSpeedTarget(
                                car.PushCornerTarget,car.DrivingCorner,car.Settings.brakingDeceleration,car.ActiveBrakingMargin);
                        target=Mathf.Min(target,car.PushCornerTarget);
                    }
                    controlValues.throttle=Mathf.Clamp01((target-speed)*.6f);
                    controlValues.brake=speed>target+1?Mathf.Clamp01((speed-target)*.3f):0;
                }
                else if(car.Traffic.speedLimit<.1f&&Mathf.Abs(aiManager.GetAutomobileVelocities(aiIndex).forwardSpeed)<1)
                {
                    float hold=-aiManager.GetAutomobileVelocities(aiIndex).forwardSpeed;
                    controlValues.throttle=Mathf.Clamp01(hold);controlValues.brake=Mathf.Clamp01(-hold);
                }
                else if(car.ForwardWallBlocked&&car.ForwardSweepClearance.HasValue&&aiManager.GetAutomobileVelocities(aiIndex).speed<4)
                {
                    float forward=aiManager.GetAutomobileVelocities(aiIndex).forwardSpeed;
                    float stopping=forward*forward/(2*Mathf.Min(8,car.Settings.brakingDeceleration))+.2f;
                    if(forward>.2f&&stopping>car.ForwardSweepClearance.Value)
                    {controlValues.throttle=0;controlValues.brake=1;}
                }
                // A measured flat-out trajectory needs full acceleration while
                // still below its bounded target. Do not let proportional PID
                // throttle leave a persistent exit-speed deficit. An explicit
                // test setting may release small PID brake pulses below that
                // target; required traffic/recovery interventions still win.
                if(car.HumanPaceActive&&car.HumanFullThrottle
                    &&AiLongitudinalControl.ShouldCommitHumanThrottle(aiManager.GetAutomobileVelocities(aiIndex).speed,
                        Mathf.Min(car.Control.targetSpeed,car.PushCornerTarget),controlValues.brake,
                        car.Traffic.reverse||car.QueueManoeuvre||car.ForwardWallBlocked||car.Traffic.cornerFollowing||car.Traffic.blockedByDefender
                            ||car.Settings.humanFullThrottleBrakeRelease>.01f&&(car.Traffic.nudge||car.Traffic.cornerTraffic),
                        car.Settings.humanFullThrottleBrakeRelease))
                {
                    controlValues.throttle=1;
                    if(car.Settings.humanFullThrottleBrakeRelease>.01f)controlValues.brake=0;
                }
                if(car.RoadRebelApproachCoast&&controlValues.brake>.02f
                    &&!(bool)NativeReversing.GetValue(__instance)&&(float)ReverseBlockedTimer.GetValue(__instance)<=0)
                {
                    // Test retaining the aligned race envelope through small
                    // corner slips without adding another late brake pulse.
                    float speed=aiManager.GetAutomobileVelocities(aiIndex).speed;
                    float planned=car.Control.targetSpeed;
                    if(speed<planned+.25f&&car.PushCornerTarget<planned-1.25f)
                    {
                        controlValues.brake=0;
                        controlValues.throttle=Mathf.Clamp01((planned-speed)*.65f);
                        car.Coasting=controlValues.throttle==0;
                    }
                }
                if(!car.Traffic.nudge&&!car.Traffic.reverse&&controlValues.brake>0)
                {
                    var velocity=aiManager.GetAutomobileVelocities(aiIndex);
                    bool regionalCoast=car.ApproachCoastDeceleration>car.Settings.coastDeceleration
                        &&velocity.speed<=car.Control.targetSpeed+.15f&&controlValues.brake<=.60f
                        &&!(bool)NativeReversing.GetValue(__instance)&&(float)ReverseBlockedTimer.GetValue(__instance)<=0;
                    float coastDeceleration=regionalCoast?car.ApproachCoastDeceleration:car.Settings.coastDeceleration;
                    if(AiLongitudinalControl.ShouldLiftForCorner(velocity.forwardSpeed,
                        car.HumanPaceActive?car.HumanTargetSpeed:Mathf.Min(car.DrivingCorner.id<0?car.CornerReferenceSpeed:car.DrivingCorner.minimumSpeed,car.Control.targetSpeed),
                        car.DrivingCorner.id<0?45:car.DrivingCorner.apexDistance,
                        (car.Traffic.cornerFollowing||car.Traffic.blockedByDefender)&&car.Traffic.speedLimit<velocity.forwardSpeed-1
                            ||car.ForwardWallBlocked&&car.ForwardSweepClearance<1,
                        car.ForwardWallBlocked||Mathf.Abs(car.TrafficLaneError)>1.75f,
                        car.Settings.matchHumanBrakingEnvelope&&car.HumanPaceActive&&!car.HumanFullThrottle,coastDeceleration))
                    {
                        controlValues.throttle=regionalCoast?0:car.Settings.coastThrottle;
                        controlValues.brake=0;
                        car.Coasting=true;
                        car.RegionalApproachCoast=regionalCoast;
                    }
                }
                if(car.ReleaseSteeringInSlide&&controlValues.throttle>.9f&&controlValues.brake<.05f
                    &&Mathf.Abs(controlValues.steer)>.65f&&!(bool)NativeReversing.GetValue(__instance)
                    &&(float)ReverseBlockedTimer.GetValue(__instance)<=0)
                {
                    var motion=aiManager.GetAutomobileVelocities(aiIndex).motionDirection2D;
                    var bodyHeading=aiManager.GetAutomobileVectors2d(aiIndex).forward;
                    var target=aiManager.GetDriveTarget(aiIndex);
                    float adjusted=AiRoadRebelSteering.ReleaseSteeringInSlide(controlValues.steer,
                        Vector2.SignedAngle(bodyHeading,motion),-Vector2.SignedAngle(motion,target.directionToSteerTarget),car.TrafficLaneError);
                    var position=car.PlanningPosition-car.Origin;
                    if(adjusted!=controlValues.steer&&car.NativePathRadius>0&&car.TrafficLines[1]!=null
                        &&car.TrafficLines[1].RoadClearanceAt(new Point3(position.x,0,position.z))>=car.NativePathRadius+.45f
                        &&car.TrafficLines[1].RoadClearanceAt(new Point3(position.x+3*motion.x,0,position.z+3*motion.y))>=car.NativePathRadius+.45f)
                        controlValues.steer=adjusted;
                }
                if(car.ApproachLiftThrottle<controlValues.throttle)
                {
                    controlValues.throttle=car.ApproachLiftThrottle;
                    car.Coasting=controlValues.throttle<.02f&&controlValues.brake<.02f;
                }
                if(car.SpatialSteeringWeight>0&&controlValues.brake<.08f&&controlValues.throttle>.7f
                    &&!(bool)NativeReversing.GetValue(__instance)&&(float)ReverseBlockedTimer.GetValue(__instance)<=0)
                    controlValues.steer+=car.SpatialSteeringWeight*Mathf.Clamp(car.SpatialSteeringCommand-controlValues.steer,-.65f,.65f);
                if(car.YawSteeringCommand.active)
                {
                    // The native obstacle raycast records its result in this
                    // timer. Preserve that recovery steering without repeating
                    // its physics query or overriding a native reverse manoeuvre.
                    if((bool)NativeReversing.GetValue(__instance)||(float)ReverseBlockedTimer.GetValue(__instance)>0)
                    {car.YawSteeringState.Reset(controlValues.steer);car.YawSteeringCommand=default(AiYawSteeringCommand);}
                    else if(car.RoadRebelYawWeight>0)
                    {
                        float difference=car.YawSteeringCommand.steer-controlValues.steer;
                        controlValues.steer+=car.RoadRebelYawWeight*Mathf.Clamp(difference,-.7f,.7f);
                    }
                    else controlValues.steer=car.YawSteeringCommand.steer;
                }
                if(instance.benchmark?.mantraMotionSteeringWindow!=null
                    &&!(bool)NativeReversing.GetValue(__instance)&&(float)ReverseBlockedTimer.GetValue(__instance)<=0)
                    ApplyMantraMotionSteering(car,aiManager,aiIndex,ref controlValues);
                if(car.MantraCurvatureState!=null)
                {
                    if((bool)NativeReversing.GetValue(__instance)||(float)ReverseBlockedTimer.GetValue(__instance)>0
                        ||!ApplyMantraCurvatureSteering(car,aiManager,aiIndex,ref controlValues))
                        car.MantraCurvatureState.Reset();
                }
                car.ActiveWaypointAction=AiWaypointAction.Automatic;
                car.ActiveWaypointTargetKmh=0;
                if(car.HasWaypointCommands && !car.Traffic.reverse && !car.QueueManoeuvre && !car.ForwardWallBlocked &&
                    !car.Traffic.blockedByDefender && !car.Traffic.cornerFollowing && !car.Traffic.nudge &&
                    !(bool)NativeReversing.GetValue(__instance) && (float)ReverseBlockedTimer.GetValue(__instance)<=0 &&
                    aiManager.GetAutomobileVelocities(aiIndex).forwardSpeed>3)
                {
                    var pos=car.PlanningPosition-car.Origin;
                    var sample=car.AuthoredCaps.Project(new Point3(pos.x,0,pos.z));
                    int index=car.PedalIndex(car.ManualSetup.lineKnots,sample.segment,sample.fraction,true,ref car.MainDraftPedal);
                    var knot=car.ManualSetup.lineKnots[index];
                    car.ActiveWaypointAction=knot.waypointAction;
                    // On the marked passing branch the driver's explicit pedal and speed commands
                    // apply to the same section of track as on the main racing line.
                    bool authoredPedals=(car.Traffic.lane==0 || car.MarkedPassing && !car.UsingCautionRoutes && !car.InCautionArea)
                        && !car.Traffic.holdGridLane && !car.Traffic.defending;
                    if(knot.waypointTargetKmh>0 && authoredPedals)
                    {
                        car.ActiveWaypointTargetKmh=knot.waypointTargetKmh;
                        ApplyWaypointSpeed(car,knot,aiManager.GetAutomobileVelocities(aiIndex).speed,ref controlValues);
                        return;
                    }
                    switch(car.ActiveWaypointAction)
                    {
                        case AiWaypointAction.Accelerate:
                            if(authoredPedals || aiManager.GetAutomobileVelocities(aiIndex).speed<Mathf.Min(car.Control.targetSpeed,sample.maximumSpeed))
                            {controlValues.throttle=1;controlValues.brake=0;car.Coasting=false;}
                            break;
                        case AiWaypointAction.Brake:
                            controlValues.throttle=0;controlValues.brake=1;car.Coasting=false;
                            if(car.SilverstonePack && instance.cars.Count>1)
                            {
                                controlValues.brake=AiLongitudinalControl.SilverstonePackBrake(car.Brusso,car.CourseProgress(),
                                    aiManager.GetAutomobileVelocities(aiIndex).speed,car.Control.targetSpeed,sample.maximumSpeed,
                                    Mathf.Min(car.Traffic.speedLimit,car.ForecastTrafficLimit));
                                car.Coasting=controlValues.brake==0;
                            }
                            break;
                        case AiWaypointAction.Lift:
                            controlValues.throttle=0;controlValues.brake=0;car.Coasting=true;
                            break;
                    }
                }
            }

            private static void ApplyWaypointSpeed(CircuitCar car,AiKnot knot,float speed,ref RacerAiManager.ControlValues control)
            {
                float difference=knot.waypointTargetKmh/3.6f-speed;
                bool throttle=knot.waypointAction==AiWaypointAction.Automatic || knot.waypointAction==AiWaypointAction.Accelerate;
                bool brake=knot.waypointAction==AiWaypointAction.Automatic || knot.waypointAction==AiWaypointAction.Brake;
                control.throttle=throttle?Mathf.Clamp01(difference):0;
                control.brake=brake?Mathf.Clamp01(-difference):0;
                car.Coasting=control.throttle==0 && control.brake==0;
            }

            private static bool ApplyMantraCurvatureSteering(CircuitCar car,RacerAiManager manager,int index,
                ref RacerAiManager.ControlValues controls)
            {
                var window=instance.benchmark.mantraCurvatureWindow;
                float progress=car.CourseProgress();
                if(!(progress>window[0]&&progress<window[1])||car.Traffic.lane!=0||car.Traffic.lead>=0
                    ||car.Traffic.defending||car.Traffic.reverse||car.Traffic.nudge||car.Traffic.holdGridLane
                    ||car.Traffic.cornerTraffic||car.Traffic.cornerFollowing||car.Traffic.cornerContact||car.Traffic.blockedByDefender
                    ||car.QueueManoeuvre||car.ForwardWallBlocked||!(car.ForwardSweepClearance>=ForwardSweepDistance)
                    ||car.Car.gameObject.layer==RacingSystemsConfig.Instance.ghostingLayer||Mathf.Abs(car.TrafficLaneError)>2.8f)
                    return false;
                var body=car.Car.cachedRigidbody;
                var velocity=new Vector2(body.velocity.x,body.velocity.z);
                float speed=velocity.magnitude;
                if(speed<18||speed>45)return false;
                var heading=manager.GetAutomobileVectors2d(index).forward;
                var motion=velocity/speed;
                if(Vector2.Dot(heading,motion)<.90f||!MantraCorridorClear(car,speed,heading,motion,4))return false;

                var local=car.PlanningPosition-car.Origin;
                if(!car.MantraCurvatureController.TryStep(car.MantraCurvatureState,new Point3(local.x,0,local.z),
                    new Point3(heading.x,0,heading.y),new Point3(velocity.x,0,velocity.y),
                    body.angularVelocity.y,controls.steer,Time.fixedTime,out var result))return false;
                if(Mathf.Abs(result.LateralError)>2.8f)return false;
                float taper=Mathf.Clamp01(Mathf.Min(progress-window[0],window[1]-progress)/.003f);
                car.MantraCurvatureWeight=taper*taper*(3-2*taper);
                car.MantraCurvatureDelta=car.MantraCurvatureWeight*(result.Steer-controls.steer);
                controls.steer+=car.MantraCurvatureDelta;
                return true;
            }

            private static void ApplyMantraMotionSteering(CircuitCar car,RacerAiManager manager,int index,
                ref RacerAiManager.ControlValues controls)
            {
                if(car.LearnedMainLine==null||car.Traffic.lane!=0||car.Traffic.lead>=0||car.Traffic.defending
                    ||car.Traffic.reverse||car.Traffic.nudge||car.Traffic.cornerTraffic||car.Traffic.cornerFollowing
                    ||car.Traffic.cornerContact||car.Traffic.blockedByDefender||car.Traffic.holdGridLane
                    ||car.QueueManoeuvre||car.ForwardWallBlocked||car.Coasting||car.NativeBrakeCommand>.12f||controls.brake>.12f
                    ||car.Car.gameObject.layer==RacingSystemsConfig.Instance.ghostingLayer
                    ||Mathf.Abs(car.TrafficLaneError)>3.1f||!(car.ForwardSweepClearance>=ForwardSweepDistance))return;
                float progress=car.CourseProgress();
                var window=instance.benchmark.mantraMotionSteeringWindow;
                if(!(progress>window[0]&&progress<window[1]))return;
                float span=Mathf.Min(.002f,(window[1]-window[0])*.25f);
                float taper=Mathf.Clamp01(Mathf.Min(progress-window[0],window[1]-progress)/span);
                taper=taper*taper*(3-2*taper);

                var forward=manager.GetAutomobileVectors2d(index).forward;
                var rigidbody=car.Car.cachedRigidbody;
                var velocity=new Vector2(rigidbody.velocity.x,rigidbody.velocity.z);
                if(velocity.sqrMagnitude<18*18||velocity.sqrMagnitude>43*43)return;
                var motion=velocity.normalized;
                var position=car.PlanningPosition;
                var local=position-car.Origin;
                var shape=instance.Shape(car.Car);
                var bodyForward=new Point3(forward.x,0,forward.y);
                double clearance=double.MaxValue;
                // The half-step reserve covers translation between sampled
                // footprints along the current direction of travel.
                for(int step=0;step<=7;step++)
                {
                    float distance=step*.5f;
                    var point=new Point3(local.x+distance*motion.x,0,local.z+distance*motion.y);
                    clearance=Math.Min(clearance,car.LearnedMainLine.RoadFootprintClearanceAt(
                        point,bodyForward,shape.halfWidth,shape.halfLength)-.25);
                    if(clearance<=.25)return;
                }
                float weight=.25f*taper*Mathf.Clamp01(((float)clearance-.25f)/.75f);
                var target=manager.GetDriveTarget(index);
                var chord=new Point3(target.targetSteerPosition.x-position.x,0,target.targetSteerPosition.y-position.z);
                var tangent=new Point3(target.targetSteerForward.x,0,target.targetSteerForward.y);
                car.MantraMotionSteeringDelta=AiYawSteering.MantraSteeringDelta(bodyForward,new Point3(velocity.x,0,velocity.y),
                    rigidbody.angularVelocity.y,chord,tangent,controls.steer,weight);
                controls.steer+=car.MantraMotionSteeringDelta;
            }
        }
        [HarmonyPatch]
        private static class SmallAngleSteeringPatch
        {
            private static MethodBase TargetMethod()=>AccessTools.Method(NativePid,"ComputeSteer");

            private static void Postfix(float angle,ref float __result)
            {
                var car=controlSpeedOwner;
                if(car!=null&&car.SmallAngleSteeringWeight>0)
                    __result=AiRoadRebelSteering.EaseSmallAngleSteering(__result,angle,car.SmallAngleSteeringWeight);
            }
        }
        [HarmonyPatch]
        private static class PlannedCornerSpeedPatch
        {
            private static MethodBase TargetMethod(){return AccessTools.Method(NativePid,"ComputeTargetSpeed");}
            private static void Postfix(float maximumSpeed,ref float __result)
            {
                if(plannedSpeedOwner==null)
                {
                    // Even outside the learned/planned envelope, pushing must
                    // use this frame's native clear-road target. Retaining the
                    // conservative fallback here added braking solely because
                    // another car was alongside (Watkins turn 10).
                    if(controlSpeedOwner!=null)
                    {
                        var approach=controlSpeedOwner;
                        if(approach.MantraPaceWeight>0)
                        {
                            float ceiling=Mathf.Min(maximumSpeed,approach.Control.targetSpeed);
                            approach.MantraPaceTargetGain=approach.MantraPaceWeight*Mathf.Clamp(ceiling-__result,0,2);
                            __result+=approach.MantraPaceTargetGain;
                        }
                        approach.PushCornerTarget=__result;
                    }
                    return;
                }
                plannedSpeedOwner.AngleCornerTarget=__result;
                plannedSpeedOwner.UsedPlannedCornerSpeed=true;
                var car=plannedSpeedOwner;
                if(car.MotionAlignedPaceBlend>0&&!car.StraightCorridorClear&&!car.HumanPaceActive)
                {
                    __result=AiLongitudinalControl.BlendCornerSpeedTarget(__result,maximumSpeed,car.MotionAlignedPaceBlend);
                    car.PushCornerTarget=__result;
                    return;
                }
                if(car.StraightCorridorClear||car.HumanPaceActive)__result=maximumSpeed;
                else if(car.DrivingCorner.action!=AiCornerAction.Brake)__result=Mathf.Min(maximumSpeed,car.CornerSpeedTarget);
                else
                {
                    float gain=AiLongitudinalControl.CornerEntryGain(car.DrivingCorner.minimumSpeed,car.CornerReferenceSpeed,car.Traffic.cornerTraffic);
                    __result=Mathf.Lerp(__result,AiLongitudinalControl.CornerEntryTarget(maximumSpeed,__result,car.DrivingCorner.distance),gain);
                    if(car.HumanFloorSpeed>0)
                    {
                        float floor=AiLongitudinalControl.HumanCornerFloor(__result,maximumSpeed,car.CornerSpeedTarget,
                            car.DrivingCorner.radius,car.PaceReference.ConservativeCornerAcceleration,car.HumanFloorSpeed);
                        if(floor>__result+.05f)
                        {__result=floor;car.HumanApexFloor=true;car.HumanPaceActive=true;car.HumanAction=car.HumanFloorAction;car.HumanTargetSpeed=floor;}
                    }
                }
                if(car.HumanBrakingFloor>__result)
                {__result=Mathf.Min(maximumSpeed,car.HumanBrakingFloor);car.HumanApexFloor=true;}
                // An opt-in controller experiment gives the selected route's
                // braking envelope one speed authority instead of stacking the
                // native angle slowdown on top. The existing alignment, wall,
                // recovery and traffic gates still decide whether it can run.
                if(!car.HumanPaceActive&&!car.StraightCorridorClear)
                {
                    float blend=car.Settings.cornerSpeedPlanBlend;
                    if(car.MantraSoloActive&&car.Settings.cornerSpeedPlanBlendRegions?.Length>0
                        &&car.Traffic.lane==0&&!car.Traffic.cornerTraffic&&!car.Traffic.cornerFollowing
                        &&!car.Traffic.cornerContact&&!car.Traffic.blockedByDefender&&!car.Traffic.nudge)
                        blend=car.Settings.CornerSpeedPlanBlendAt(car.CourseProgress());
                    car.AppliedCornerSpeedPlanBlend=blend;
                    __result=AiLongitudinalControl.BlendCornerSpeedTarget(__result,maximumSpeed,blend);
                }
                // Capture the same corner target used on an unimpeded road,
                // before native vehicle proximity braking. Merely having a
                // slow car alongside must not introduce a lower pace target.
                car.PushCornerTarget=__result;
            }
        }
        [HarmonyPatch]
        private static class RacingRadarPatch
        {
            private static MethodBase TargetMethod(){return AccessTools.Method(NativePid,"Radars");}
            private static void Postfix(ref float throttleOffset)
            {
                var car=controlSpeedOwner;
                if(car==null)return;
                car.RadarThrottleRequest=throttleOffset;
                throttleOffset=0;
            }
        }

        [HarmonyPatch]
        private static class QueueReversePatch
        {
            private static MethodBase TargetMethod(){return AccessTools.Method(NativePid,"BlockedPathRaycast");}
            private static bool Prefix(object __instance,ref bool __result)
            {
                if(instance==null||!NetworkServer.active)return true;
                var descriptor=NativeDescriptor.GetValue(__instance);
                foreach(var car in instance.cars.Values)
                {
                    if(!ReferenceEquals(descriptor,car.Control))continue;
                    if(car.Traffic.nudge || controlSpeedOwner==car && car.Traffic.lead>=0 && !car.ForwardWallBlocked && !car.Traffic.reverse)
                    {BlockedTimer.SetValue(__instance,0f);ReverseBlockedTimer.SetValue(__instance,0f);__result=false;return false;}
                    if(car.Traffic.reverse)
                    {BlockedTimer.SetValue(__instance,0f);ReverseBlockedTimer.SetValue(__instance,0f);__result=true;return false;}
                    if(car.Traffic.rearClear&&(car.Traffic.lead<0||car.Traffic.speedLimit>car.NormalMinimum+1))return true;
                    BlockedTimer.SetValue(__instance,0f);ReverseBlockedTimer.SetValue(__instance,0f);
                    __result=false;return false;
                }
                return true;
            }
        }
        [HarmonyPatch(typeof(RespawnManagerServer), nameof(RespawnManagerServer.PhysicsUpdate))]
        private static class StalledAiRecoveryPatch
        {
            private static void Prefix(RespawnManagerServer __instance, float deltaTime)
            {
                if (instance == null || instance.cars.Count == 0 || !NetworkServer.active) return;
                var manager = RacerAiManager.Instance;
                var race = RaceManager.Instance;
                var configuration = GameStateManager.Instance?.ActiveRaceConfiguration;
                if (!__instance.IsRacing || manager == null || race?.RacerData == null
                    || (configuration?.respawnMode ?? RespawnMode.Disabled) == RespawnMode.Disabled
                    || (race.LocalStageId != RaceStageID.Racing && race.LocalStageId != RaceStageID.RaceFinalizing))
                {
                    foreach (var car in instance.cars.Values) car.StallWatchdog.Reset();
                    return;
                }

                for (int i = 0; i < manager.GetNumAi(); i++)
                {
                    var car = Find(manager, i);
                    if (car == null) continue;
                    var team = manager.GetId(i);
                    var mode = manager.GetMode(i);
                    var body = car.Car.cachedRigidbody;
                    bool shouldMove = !body.isKinematic && !race.RacerData.IsFinished(team)
                        && (mode == RacerAiMode.Race || mode == RacerAiMode.ExitPit
                            || (mode == RacerAiMode.Pit && !(manager.GetDriveTarget(i).isStop
                                && PitManager.Instance?.IsRacerInPitLane(team) == true)));
                    var velocity = body.velocity;
                    var position = body.position;
                    if (!car.StallWatchdog.Observe(shouldMove, position.x, position.z,
                        velocity.x * velocity.x + velocity.z * velocity.z, deltaTime)) continue;

                    // The native hard-boundary path handles the teleport and ghosting.
                    // The package adapter resolves its destination from the last correct gate.
                    car.RecordStalledRecoveryRequest();
                    instance.Logger.LogInfo("Stalled AI checkpoint recovery: team=" + team + "; seconds=" + car.StallWatchdog.Seconds + "; attempt=" + car.StallWatchdog.Requests);
                    __instance.NotifyOfVehicleInHardBoundary(car.Car);
                }
            }
        }
        [HarmonyPatch(typeof(RespawnManagerServer),"RespawnVehicle")]
        private static class RecoveryPatch
        {
            private static void Prefix(RacingTeamID racingTeamId)
            {if(instance!=null){instance.humanLearning?.Incident(racingTeamId,"checkpoint recovery");foreach(var car in instance.cars.Values)if(car.Car!=null&&car.Car.cachedRacingTeamIDComponent.RacingTeamId==racingTeamId)car.Recovery();}}
        }
        [HarmonyPatch(typeof(AutomobilePlayerInput),"CalcPlayerInputs")]
        private static class BenchmarkNeutralInputPatch
        {
            private static bool Prefix(AutomobileAIInput aiInput,ConnectedPlayerInput cpi,ref AutomobileInputs __result)
            {
                if(instance==null||instance.benchmark==null||!instance.benchmark.stationaryHuman||aiInput==null||aiInput.mode==AutomobileAIInput.AIMode.Drive||cpi==null)return true;
                // Same neutral-player test path as the existing private probe.
                // Genuine AI continues through the native control calculation.
                __result=default(AutomobileInputs);__result.clutch=true;return false;
            }
        }
        [HarmonyPatch(typeof(RacerProgressManager),"ServerOnCheckpointPassed")]
        private static class CheckpointPatch
        {
            private static void Postfix(AutomobilePipeline automobile)
            {CircuitCar car;if(instance!=null&&automobile!=null&&instance.cars.TryGetValue(automobile,out car))car.Checkpoint();}
        }
        [HarmonyPatch(typeof(PenaltyManager),"ApplyPenalty")]
        private static class BenchmarkPenaltyPatch
        {
            private static void Postfix(bool __result,RacingTeamID __0,float __1,float __2,PenaltyManager.PenaltyType __3)
            {
                if(!__result||instance?.benchmark?.AuditDriving!=true)return;
                foreach(var car in instance.cars.Values)
                    if(car.Car!=null&&car.Car.cachedRacingTeamIDComponent.RacingTeamId.Equals(__0))
                        car.Penalty(__1,__2,__3);
            }
        }
        private void Update()
        {
            AiRuntimeProfile.ObserveFrame(cars.Count);
            foreach (var car in cars.Keys) if (car == null) retiredCars.Add(car);
            foreach (var car in retiredCars) { cars[car].Dispose(); cars.Remove(car); }
            retiredCars.Clear();
            foreach (var car in trafficShapes.Keys) if (car == null) retiredCars.Add(car);
            foreach (var car in retiredCars) trafficShapes.Remove(car);
            retiredCars.Clear();
            bool samplePhysicsTicks=benchmark?.samplePhysicsTicks==true;
            if(TelemetryEnabled&&(samplePhysicsTicks?Time.fixedTime!=lastSampledFixedTime:Time.unscaledTime>=nextSample))
            {
                lastSampledFixedTime=Time.fixedTime;
                nextSample=Time.unscaledTime+(benchmark?.AuditDriving==true?.1f:.25f);
                using(AiRuntimeProfile.Measure(AiWorkStage.AiSamples))foreach(var car in cars.Values)car.Sample();
            }
            using(AiRuntimeProfile.Measure(AiWorkStage.Benchmark))UpdateBenchmark();
            if(humanLearning!=null)using(AiRuntimeProfile.Measure(AiWorkStage.HumanRecording))humanLearning.Tick(collectHumanLaps.Value,benchmark!=null&&benchmark.stationaryHuman,benchmark?.AuditDriving==true);
        }
        private sealed partial class CircuitCar
        {
            internal readonly AutomobilePipeline Car;
            internal readonly RacerAIDescriptor Descriptor;
            internal AiStallWatchdog StallWatchdog;
            internal readonly PitAiApproach PitApproach;
            internal readonly bool BarcelonaEntry, SilverstonePack, Brusso, ZandvoortLaunch;
            private Point3 startGrid;
            internal bool PitCommitted, PitReverse, PitRepositioned;
            internal readonly PidAiControlModuleDescriptor Control;
            internal readonly AiRaceSettings Settings;
            internal readonly bool YawSteeringEnabled;
            internal readonly AiYawSteeringState YawSteeringState=new AiYawSteeringState();
            internal AiYawSteeringCommand YawSteeringCommand;
            internal float MantraMotionSteeringDelta;
            internal float MantraPaceWeight,MantraPaceTargetGain;
            internal readonly AiRacePlan MantraBrakingPlan;
            internal float MantraForecastTargetGain;
            internal float? AppliedCornerSpeedPlanBlend;
            internal readonly MantraCurvatureTracking MantraCurvatureController;
            internal readonly MantraCurvatureTracking.State MantraCurvatureState;
            internal float MantraCurvatureDelta,MantraCurvatureWeight;
            internal float SteeringPreviewTangentBlend;
            internal Point3 YawSteeringTarget;
            internal float RoadRebelYawWeight;
            internal float SmallAngleSteeringWeight;
            internal readonly HumanCornerPace SpatialSteeringReference;
            internal float SpatialSteeringWeight,SpatialSteeringCommand;
            internal readonly AiRacePlan Plan;
            internal readonly AiStartStraight StartStraight;
            internal readonly bool HasGridLine;
            internal readonly Vector2 GridFrom,GridDelta;
            internal readonly float GridStart,GridSpan;
            internal bool GridAcceleration;
            internal readonly AiRacePlan ConservativePlan;
            internal readonly AiPassingPlan PassingPlan;
            internal readonly NativeAiLine LearnedMainLine;
            internal readonly VehicleAiSetup ManualSetup;
            internal readonly int ManualPointCount;
            internal readonly bool HasWaypointCommands;
            internal readonly string ManualLineRejection;
            internal AiWaypointAction ActiveWaypointAction;
            internal int ActiveWaypointTargetKmh;
            internal readonly float? RecordedBaseSeconds;
            private readonly bool steerAuthoredRoadRebel;
            private readonly bool benchmarkMantraSteeringDerivative;
            internal readonly bool UseRoadRebelController,UseMotionSpeedForNudge;
            internal readonly bool UseRoadRebelAdaptiveSteering;
            internal bool UseSteeringTuning => steerAuthoredRoadRebel||ManualSetup?.steerWithPreviewOnAuthoredLine==true||LearnedMainLine!=null;
            internal bool HasRegionalBrakingMargin => Settings.brakingMarginRegions?.Length>0;
            internal float CourseProgress()
            {
                var progress=RacerProgressManager.Instance;
                if(progress==null)return float.NaN;
                int index=progress.racingTeamIds.IndexOf(Car.cachedRacingTeamIDComponent.RacingTeamId);
                return index<0?float.NaN:progress.timesOnProgressPath[index].time;
            }
            internal readonly PidAiControlModuleDescriptor.PIDProperties NativeSteeringPid,NativeThrottlePid,BaseSteeringPid;
            internal bool HasRegionalSteeringDerivative=>Settings.steeringDerivativeRegions?.Length>0
                &&(UseRoadRebelController||PublishedFittedMantra||benchmarkMantraSteeringDerivative&&LearnedMainLine!=null);
            internal readonly NativeAiLine[] LearnedTrafficLines,LearnedDefensiveLines;
            internal readonly bool PublishedFittedMantra;
            internal readonly NativeAiLine MantraSoloLine;
            internal readonly MantraSoloSection[] MantraSoloSections;
            internal readonly AiRacePlan MantraSoloPlan;
            internal bool MantraSoloActive,MantraSoloConsidered,MantraSoloRetried;
            internal float? MantraSoloRetryAfter;
            internal int MantraSoloSectionIndex=-1;
            internal string MantraSoloDecision;
            internal float MantraSoloProjectedGap;
            internal readonly float HumanLineBlend;
            internal readonly bool HumanLineCacheHit;
            internal readonly double HumanLinePreparationMilliseconds;
            internal readonly AiSpeedProfile AuthoredCaps;
            internal readonly float CornerReferenceSpeed;
            internal readonly HumanCornerPace HumanReference;
            internal HumanCornerPace PaceReference;
            internal bool HumanFullThrottle;
            internal bool HumanPaceActive;
            internal AiCornerAction HumanAction;
            internal bool HumanApexFloor;
            internal float HumanFloorSpeed;
            internal float HumanBrakingFloor;
            internal AiCornerAction HumanFloorAction;
            internal float HumanTargetSpeed;
            internal AiCornerApproach DrivingCorner;
            internal float CornerSpeedTarget,PushCornerTarget,NextCorridorCheck,CorridorSpeedLimit;
            internal bool StraightCorridorClear,CorridorCached;
            internal Vector2 CorridorEnd;
            internal string CorridorReason="not checked";
            internal readonly Vector3 Origin;
            internal NativeAiLine[] TrafficLines;
            internal AiRacePlan[] TrafficPlans;
            internal NativeAiLine[] DefensiveLines;
            internal AiRacePlan[] DefensivePlans;
            internal readonly float PlanningCeiling,StraightReferenceSpeed,RoadHalfWidth,TrafficCruiseThreshold;
            internal float? DifficultySpeedLimit { get; private set; }
            internal readonly bool ReducedRivalPace;
            internal readonly bool CustomDifficulty;
            private float customPoints,customReduction;
            private Action pendingRegistration;

            internal void ApplyCustom(float baseRatio)
            {
                var range=GameStateManager.Instance.ChosenRaceScenario.customAiDifficulty;
                customPoints=CircuitDifficulty.Points(range.minDifficulty,range.maxDifficulty,baseRatio);
                DifficultySpeedLimit=CircuitDifficulty.StraightLimit(customPoints,StraightReferenceSpeed,
                    AiRacePlan.StraightReductionPercent,out customReduction);
                pendingRegistration?.Invoke();
                pendingRegistration=null;
            }
            internal CircuitCautionMap CautionMap;
            internal NativeAiLine[] CautionLines,UsualLines;
            internal AiRacePlan[] CautionPlans,UsualPlans;
            internal int CautionMask=2,UsualMask;
            internal bool InCautionArea,UsingCautionRoutes;
            internal float ForecastTrafficLimit,RadarThrottleRequest;
            internal void UpdateCautionRoutes(Point3 position)
            {
                InCautionArea=CircuitCautionMap.Contains(package.Data.cautionAreas,CautionMap.Progress(position));
                if(CautionMask==2 || UsingCautionRoutes==InCautionArea || TrafficState.defending || MantraSoloActive)return;
                // Finish a committed pass on its own spline. Both caution branches rejoin the
                // main line before the edge of the zone, including across the finish line.
                if(TrafficState.lane!=0)
                {
                    if(!UsingCautionRoutes || PassingWeight(position,TrafficState.lane,15)>.01f)return;
                    TrafficState.lane=0;TrafficState.passingTarget=-1;
                }
                UsingCautionRoutes=InCautionArea;
                TrafficLines=UsingCautionRoutes?CautionLines:UsualLines;
                TrafficPlans=UsingCautionRoutes?CautionPlans:UsualPlans;
                TrafficLaneMask=UsingCautionRoutes?CautionMask:UsualMask;
            }
            private readonly float DraftPedalAdvanceMetres;
            internal int MainDraftPedal=-1;
            private int startDraftPedal=-1;
            internal int PedalIndex(AiKnot[] knots,int segment,float fraction,bool closed,ref int committed)
            {
                return AiWaypointPedals.Resolve(knots,segment,fraction,closed,DraftPedalAdvanceMetres,
                    DraftPedalAdvanceMetres>0 && InSlipstream(Car),ref committed);
            }
            internal readonly AiKnot[] StartKnots, PitExitKnots, PitEntryKnots;
            internal int PitEntrySegment=-1;
            internal bool EntryPedalsReleased;

            // Reproject after traffic contact. Never wrap the final point back to the racing line.
            internal bool AimAuthoredEntry(Vector2 world,Vector2 heading,float speed,ref RacerAiManager.DriveTarget target)
            {
                var knots=PitEntryKnots;
                if(knots==null || knots.Length<2 || PitReverse || target.isStop)return false;
                var origin=new Vector2(Origin.x,Origin.z);
                var pos=world-origin;
                Vector2 Point(int i)=>new Vector2(knots[i].position.x,knots[i].position.z);
                int best=-1;
                float nearest=25f,along=0;
                Vector2 projection=pos;
                for(int i=0;i<knots.Length-1;i++)
                {
                    var a=Point(i);var edge=Point(i+1)-a;
                    float fraction=Vector2.Dot(pos-a,edge)/Mathf.Max(.0001f,edge.sqrMagnitude);
                    var point=a+edge*Mathf.Clamp01(fraction);
                    float distance=(point-pos).sqrMagnitude;
                    if(distance>=nearest)continue;
                    best=i;nearest=distance;projection=point;along=fraction;
                }
                if(best<0 || best==0 && along<0 || best==knots.Length-2 && along>=1)return false;
                float remaining=Mathf.Clamp(speed*.31f,4,8);
                var aim=projection;
                var axis=heading;
                for(int i=best+1;i<knots.Length;i++)
                {
                    var edge=Point(i)-aim;
                    if(edge.sqrMagnitude<.0001f)continue;
                    axis=edge.normalized;
                    if(edge.magnitude>=remaining){aim+=axis*remaining;break;}
                    remaining-=edge.magnitude;aim=Point(i);
                }
                if(Vector2.Dot(aim-pos,heading)<1)return false;
                PitEntrySegment=best;
                target.targetSteerPosition=aim+origin;
                target.targetSteerForward=axis;
                return true;
            }
            internal bool StartLineActive,StartLineFinished,PitExitLineActive;
            internal int StartSegment=-1,PitExitSegment=-1;
            internal AiKnot OpenKnot;
            private int pitDraftPedal=-1;
            private bool wasInPit, pitExitPending;
            private float pitAcquisitionDeadline;

            internal void ObservePitMembership(bool inPit)
            {
                if(inPit)
                {
                    StartLineFinished=true;
                    pitExitPending=PitExitLineActive=false;
                    PitExitSegment=pitDraftPedal=-1;
                }
                else if(wasInPit)
                {
                    pitExitPending=true;
                    pitAcquisitionDeadline=TrafficTime+12;
                }
                wasInPit=inPit;
            }

            internal bool AimPitExit(Vector2 world,float speed,ref RacerAiManager.DriveTarget target)
            {
                if(!pitExitPending)return false;
                if(ForwardWallBlocked || QueueManoeuvre || Traffic.reverse ||
                    PitExitSegment<0 && TrafficTime>pitAcquisitionDeadline)
                {pitExitPending=false;return false;}
                bool active=AimOpenLine(PitExitKnots,ref PitExitSegment,ref pitDraftPedal,true,world,speed,ref target);
                if(!active && PitExitSegment>=0)pitExitPending=false;
                return PitExitLineActive=active;
            }

            internal bool AimRaceStart(Vector2 world,float speed,ref RacerAiManager.DriveTarget target)
            {
                if(StartKnots==null || StartKnots.Length<2 || StartLineFinished)return false;
                if(RaceManager.Instance==null || RaceManager.Instance.LocalStageId!=RaceStageID.Racing)return false;
                if(ForwardWallBlocked || QueueManoeuvre || Traffic.reverse)
                {StartLineFinished=true;return false;}
                StartLineActive=AimOpenLine(StartKnots,ref StartSegment,ref startDraftPedal,false,world,speed,ref target);
                StartLineFinished=!StartLineActive;
                return StartLineActive;
            }

            private bool AimOpenLine(AiKnot[] knots,ref int segment,ref int draftPedal,bool pitExit,
                Vector2 world,float speed,ref RacerAiManager.DriveTarget target)
            {
                var origin=new Vector2(Origin.x,Origin.z);
                var pos=world-origin;
                Vector2 Point(int index) => new Vector2(knots[index].position.x,knots[index].position.z);
                if(segment<0)
                {
                    if(!pitExit)startGrid=new Point3(pos.x,0,pos.y);
                    // Staggered rows can already be alongside the first few points.
                    float nearest=float.MaxValue;
                    for(int i=0;i<knots.Length-1;i++)
                    {
                        var a=Point(i);var edge=Point(i+1)-a;
                        float t=Mathf.Clamp01(Vector2.Dot(pos-a,edge)/Mathf.Max(.0001f,edge.sqrMagnitude));
                        float d=(pos-a-edge*t).sqrMagnitude;
                        if(d<nearest){nearest=d;segment=i;}
                    }
                    if(pitExit && nearest>Mathf.Pow(Mathf.Max(5,package.Data.roadWidth*.65f),2))
                    {segment=-1;return false;}
                }
                int last=knots.Length-1;
                Vector2 axis,basePoint;
                float segmentFraction;
                while(true)
                {
                    var a=Point(segment);var b=Point(segment+1);
                    axis=(b-a).normalized;
                    float along=Vector2.Dot(pos-a,axis),length=Vector2.Distance(a,b);
                    if(along<length-.35f)
                    {segmentFraction=Mathf.Clamp01(along/length);basePoint=a+axis*Mathf.Clamp(along,0,length);break;}
                    if(++segment==last)return false;
                }
                int pedal=PedalIndex(knots,segment,segmentFraction,false,ref draftPedal);
                OpenKnot=knots[pedal];
                float lookahead=Mathf.Clamp(3+speed*.32f,3,14);
                float preview=lookahead;
                Vector2 aim=basePoint;
                for(int i=segment;i<last;i++)
                {
                    var end=Point(i+1);var edge=end-aim;float length=edge.magnitude;
                    if(length>.001f)axis=edge/length;
                    if(preview<=length){aim+=axis*preview;preview=0;break;}
                    aim=end;preview-=length;
                }
                if(preview>0)
                {
                    Plan.Ahead(knots[last].position,preview,out var join,out var tangent,true);
                    float blend=Mathf.SmoothStep(0,1,preview/lookahead);
                    aim=Vector2.Lerp(aim+axis*preview,new Vector2(join.x,join.z),blend);
                    axis=Vector2.Lerp(axis,new Vector2(tangent.x,tangent.z),blend).normalized;
                }
                if(!pitExit && ZandvoortLaunch && instance.cars.Count>1 &&
                    StartStraight.TryColumnAim(startGrid,new Point3(aim.x,0,aim.y),new Point3(axis.x,0,axis.y),
                        out var gridAim,out var gridAxis))
                {
                    aim=new Vector2(gridAim.x,gridAim.z);
                    axis=new Vector2(gridAxis.x,gridAxis.z);
                }
                var delta=aim-pos;
                target.targetSteerPosition=target.targetThrottlePosition=aim+origin;
                target.targetSteerForward=target.targetThrottleForward=axis;
                target.directionToSteerTarget=target.directionToThrottleTarget=delta.normalized;
                target.distanceToSteerTarget=target.distanceToThrottleTarget=delta.magnitude;
                return true;
            }

            internal bool MarkedPassing;
            internal float PassingWeight(Point3 point,int lane,float lookahead)
            {
                if(!MarkedPassing&&!UsingCautionRoutes)return PassingPlan.Weight(point,lookahead);
                if(lane==0)return Mathf.Max(TrafficLines[0]?.MarkedWeight(point)??0,TrafficLines[2]?.MarkedWeight(point)??0);
                return TrafficLines[lane+1]?.MarkedWeight(point)??0;
            }
            internal int TrafficLaneMask;
            internal int ActiveDefensiveLaneMask;
            internal int DefensiveLaneMask;
            internal int UpcomingInsideLane;
            internal float UpcomingCornerDistance;
            internal float AngleCornerTarget,NativeBrakeCommand,ActiveBrakingMargin;
            internal float AlongsideSteeringOffset;
            internal float PitEntryGrip=1f;
            internal float PitEntryBrake;
            internal string PitEntrySurface => package.Data.surfaceId;
            internal bool UsedPlannedCornerSpeed;
            internal readonly AiTrafficState TrafficState=new AiTrafficState();
            internal AiTrafficDecision Traffic=new AiTrafficDecision{speedLimit=100,lead=-1};
            internal float NormalMinimum,NormalMaximum,NormalSteerTangent,TrafficLaneError,NormalAvoidance,NormalBrakeClose,NormalBrakeFar,LaneOffset,PreferredSpeed,NativePathRadius,SteeringPreviewAdvance;
            internal float RoadRebelBrakingPreview;
            internal bool MotionAlignedPace;
            internal bool ReleaseSteeringInSlide;
            internal bool RoadRebelApproachCoast;
            internal float ApproachLiftThrottle;
            internal float ApproachCoastDeceleration;
            internal bool RegionalApproachCoast;
            internal float MotionAlignedPaceBlend;
            internal bool ParallelClear,QueueManoeuvre;
            internal bool StartCaptured,StartReleased,StartEvading,StartHoldActive,ForwardWallBlocked,Coasting;
            internal float StartLaneOffset,StartRouteDistance,StartGreenAt;
            internal float? ForwardSweepClearance;
            internal readonly CircuitAiContacts ContactMonitor;
            internal int NormalBlockedMask;
            private readonly ValidatedTrackPackage package;
            private readonly RaceTraceWriter<MantraTick> telemetry;
            private static readonly JRaw EmptyLapHistory = new JRaw("[]");
            private readonly List<RacingTeamLapTime> recordedLaps = new List<RacingTeamLapTime>();
            private JRaw lapHistory = EmptyLapHistory;
            private int previousCheckpoint=int.MinValue,contacts,recoveries;
            private int reportedCheckpoint = int.MinValue, reportedLap = int.MinValue;
            internal CircuitCar(AutomobilePipeline car,RacerAIDescriptor original,ValidatedTrackPackage package,ProofSceneGeometry geometry,int level,string levelSource,RivalPace pace)
            {
                using (var preparation = LoadingPhases.Begin("car-preparation", package.Manifest.trackId, package.Manifest.contentSha256, "level="+level+";car="+car.name))
                {
                Car=car;this.package=package;Origin=geometry.WorldOrigin;PitApproach=geometry.PitApproach;
                CustomDifficulty=levelSource=="custom";
                ReducedRivalPace=pace.TierPercent<100f;
                BarcelonaEntry=package.Manifest.trackId=="cse.barcelona";
                SilverstonePack=package.Manifest.trackId=="cse.silverstone";
                DedicatedPose=UsesDedicatedOnlineTraffic;
                var vehicle=car.GetComponent<VehicleDescriptorComponent>().VehicleDescriptor.name;
                Brusso=vehicle=="50s-gt-brusso";
                ZandvoortLaunch=Brusso && package.Manifest.trackId=="cse.zandvoort";
                benchmarkMantraSteeringDerivative=vehicle=="80s-gp-generic"&&instance.benchmark?.aiOnlyEvidence==true
                    &&instance.benchmark.racing?.steeringDerivativeRegions?.Length>0;
                // Keep the measured correction within this vehicle's shared
                // custom-circuit scope, including explicit benchmark settings.
                UseRoadRebelController=vehicle==SharedVehicleAiPreset.RoadRebel
                    &&SharedVehicleAiPreset.Supports(vehicle,package.Manifest.trackId);
                var authoredSetup=VehicleAiSetup.Find(package.Data,vehicle);
                StartKnots=authoredSetup?.raceStartKnots;
                PitExitKnots=authoredSetup?.pitExitKnots;
                PitEntryKnots=authoredSetup?.pitEntryKnots;
                DraftPedalAdvanceMetres=authoredSetup?.draftPedalAdvanceMetres??0;
                ManualSetup=instance.benchmark?.racing==null?VehicleAiSetup.Find(package.Data,vehicle):null;
                bool explicitBenchmark=instance.benchmark?.racing!=null||instance.benchmark?.humanReferenceSha256!=null
                    ||vehicle==SharedVehicleAiPreset.RoadRebel&&instance.benchmarkRouteLapPath!=null;
                bool inheritRoute=ManualSetup?.InheritsAutomaticRoute()==true;
                var automaticPreset=HumanDrivingTelemetry.LoadSharedVehiclePreset(vehicle,package,explicitBenchmark,inheritRoute?null:ManualSetup);
                var shared=inheritRoute?null:automaticPreset;
                UseMotionSpeedForNudge=UseRoadRebelController||vehicle==SharedVehicleAiPreset.Conquest;
                // Explicit Road Rebel trials still use their configured preview if they select the authored line.
                steerAuthoredRoadRebel=UseRoadRebelController&&(automaticPreset!=null||instance.benchmark?.racing!=null);
                // Historical overrides retain the shared racing behavior until edited or explicitly activated.
                if(shared!=null)ManualSetup=null;
                bool usePublished=instance.benchmark==null||instance.benchmark.followAi||instance.benchmark.editorPlayerRace||ManualSetup!=null&&instance.benchmark.humanReferenceSha256==null;
                var published=automaticPreset==null&&usePublished?HumanDrivingTelemetry.LoadPublishedProfile(package,car,
                    message=>instance.Logger.LogInfo(message),ManualSetup?.settings.useQualifiedPaceFallbacks):null;
                Settings=SharedVehicleAiPreset.ResolveSettings(instance.benchmark?.racing,shared,ManualSetup?.settings,published?.Settings,package.Data.ai?.racing);
                if(shared==null&&ManualSetup!=null)instance.Logger.LogInfo("Manual circuit AI active: "+package.Manifest.trackId+" / "+vehicle);
                RoadHalfWidth=package.Data.roadWidth*.5f;
                HumanCornerPace recorded=null;
                HumanReference=instance.benchmark?.aiOnlyEvidence==true?null:LoadingPhases.Run("human-reference",package.Manifest.trackId,package.Manifest.contentSha256,car.name,()=>{
                    if(ManualSetup?.preferManualSetup==true&&ManualSetup.authoredLineOnly&&!ManualSetup.useRecordedLaps
                        &&instance.benchmark?.humanReferenceSha256==null)return null;
                    if(ManualSetup?.useRecordedLaps==true)
                    {
                        recorded=HumanDrivingTelemetry.LoadCornerReference(package,car,message=>instance.Logger.LogInfo(message),
                            instance.benchmark?.humanReferenceSha256,Settings.useQualifiedPaceFallbacks,(instance.benchmark?.followAi==true||instance.benchmark?.editorPlayerRace==true),true);
                        if(recorded!=null)return recorded;
                        instance.Logger.LogInfo("No matching qualified recorded lap for "+vehicle+" on "+package.Manifest.trackId+"; using the usual AI setup.");
                        return automaticPreset!=null?automaticPreset.SelectPaceReference(HumanDrivingTelemetry.SetupKey(GameStateManager.Instance.ActiveRaceConfiguration.Value))
                            :published?.PaceSetupMatched==true?published.Reference:null;
                    }
                    if(automaticPreset!=null)return automaticPreset.SelectPaceReference(HumanDrivingTelemetry.SetupKey(GameStateManager.Instance.ActiveRaceConfiguration.Value));
                    return published!=null?(published.PaceSetupMatched?published.Reference:null):HumanDrivingTelemetry.LoadCornerReference(package,car,
                        message=>instance.Logger.LogInfo(message),instance.benchmark?.humanReferenceSha256,Settings.useQualifiedPaceFallbacks,(instance.benchmark?.followAi==true||instance.benchmark?.editorPlayerRace==true));
                });
                RecordedBaseSeconds=recorded?.LapSeconds;
                PaceReference=HumanReference;
                // A validated trajectory is reusable with different race wear/
                // slipstream settings. Its measured pace is not. Keep these
                // separate rather than losing the learned route in native Race.
                var routePreset=instance.benchmarkRouteLapPath==null&&recorded==null?automaticPreset:null;
                var publishedFit=(ManualSetup==null||inheritRoute)&&recorded==null&&!explicitBenchmark&&instance.benchmarkRouteLapPath==null
                    &&instance.benchmarkLinePath==null?published?.Fitted:null;
                var fittedLine=(recorded==null?automaticPreset?.FittedLine:null)??publishedFit?.Main;
                var soloSections=publishedFit?.Main!=null
                    ?published.Provenance.mantraSoloSegments.Select(section=>new MantraSoloSection(section[0],section[1],section.Skip(2).ToArray())).ToArray()
                    :instance.mantraSoloSections;
                if(routePreset?.FittedLineError!=null)instance.Logger.LogWarning("Published fitted route unavailable: "+routePreset.FittedLineError);
                if(publishedFit?.Error!=null)instance.Logger.LogWarning("Published fitted route unavailable: "+publishedFit.Error);
                var routeReference=recorded??(routePreset!=null
                    ?routePreset.SelectRoute(package.Manifest.trackId,package.Manifest.contentSha256,GameStateManager.Instance.ActiveTrackPathIndex,package.LayoutSha256)
                    :published==null?HumanReference:published.Provenance.HasFittedRoute?publishedFit?.Reference:published.Reference);
                PublishedCircuitAiProfile.Entry geometrySource=null;
                if(shared==null&&instance.benchmark?.aiOnlyEvidence==true&&instance.benchmarkRouteLapPath==null&&ManualSetup==null)
                {
                    geometrySource=PublishedCircuitAiProfile.GeometrySource(package.Manifest.trackId,package.Manifest.contentSha256,
                        package.LayoutSha256,GameStateManager.Instance.ActiveTrackPathIndex,
                        car.GetComponent<VehicleDescriptorComponent>().VehicleDescriptor.name);
                    if(geometrySource!=null)routeReference=PublishedCircuitAiProfile.ReadReference(geometrySource,geometrySource.references[0]);
                }
                if(instance.benchmarkRouteLapPath!=null)
                    routeReference=instance.benchmark.aiOnlyEvidence&&!instance.benchmark.revalidateRouteReference
                        ?HumanDrivingTelemetry.ReadBenchmarkGeometry(instance.benchmarkRouteLapPath,instance.benchmark.learnedRouteReferenceSha256,
                            package,instance.benchmark.geometrySourceVehicle,instance.benchmark.geometrySourceHandling,true)
                        :HumanDrivingTelemetry.LoadBenchmarkRouteReference(instance.benchmarkRouteLapPath,
                            instance.benchmark.learnedRouteReferenceSha256,package,car);
                else if(shared==null&&ManualSetup?.authoredLineOnly==true)
                    routeReference=null;
                else if(shared==null&&recorded==null&&!string.IsNullOrEmpty(ManualSetup?.routeSourceVehicle))
                {
                    routeReference=HumanDrivingTelemetry.LoadPublishedRoute(package,ManualSetup.routeSourceVehicle);
                    if(routeReference==null)instance.Logger.LogWarning("No compatible published route for "+ManualSetup.routeSourceVehicle+"; using the authored route.");
                }
                var authoredData=package.Data;
                NativeAiLine manualLine=null;
                if(ManualSetup?.HasLine==true)
                {
                    try
                    {
                        var line=NativePrivateAiRoutes.ManualLine(package,geometry,ManualSetup);
                        line.CheckVehicle(car);
                        authoredData=line.Track;
                        manualLine=line;
                    }
                    catch(InvalidOperationException error)
                    {ManualLineRejection=error.Message;instance.Logger.LogWarning("Manual line rejected for "+vehicle+"; using the circuit line. "+error.Message);}
                }
                var racingData=authoredData;
                AiPassingPlan learnedPassing=null;
                var linePreparation=System.Diagnostics.Stopwatch.StartNew();
                bool checkCurrentGates=instance.benchmark?.revalidateRouteReference==true
                    ||instance.benchmarkRouteLapPath==null
                    &&(routePreset?.RequiresCurrentRouteValidation==true||published?.RequiresCurrentRouteValidation==true);
                bool hasRouteCandidate=routeReference!=null||fittedLine!=null;
                if(hasRouteCandidate)
                {
                    // A marginal clearance refusal must not discard a third
                    // of the human entry-line fit across the entire circuit.
                    // Every candidate still validates all three route families.
                    var blends=instance.benchmarkLinePath==null&&fittedLine==null
                        ?routePreset?.LearnedLineBlends(Settings)??Settings.LearnedLineBlends():new[]{1f};
                    foreach(float blend in blends)
                    {
                        try
                        {
                            using (var candidateTiming = LoadingPhases.Begin("learned-candidate",package.Manifest.trackId,package.Manifest.contentSha256,"car="+car.name+";reference="+(routeReference?.Sha256??fittedLine?.ReferenceSha256)+";blend="+blend.ToString("R",System.Globalization.CultureInfo.InvariantCulture)))
                            {
                            bool cacheHit;var bundle=instance.LearnedRoutes(package,authoredData,manualLine==null?null:vehicle,Settings,
                                routeReference,fittedLine,publishedFit?.Solo,soloSections,blend,out cacheHit);
                            candidateTiming.CacheHit=cacheHit;
                            var main=bundle.Main;var candidate=main.Data;var route=main.Main;
                            route.CheckVehicle(car);
                            // A rejected main never constructs auxiliaries; another car can still try it.
                            var auxiliary=bundle.Auxiliary;
                            var passing=auxiliary.Passing;var defensive=auxiliary.Defensive;
                            if(checkCurrentGates)route.CheckCheckpointOrder();
                            bool checkFeatures=checkCurrentGates||Settings.learnedLineOffsetRegions?.Length>0||instance.benchmarkLinePath!=null
                                ||fittedLine!=null||routePreset?.RequiresRouteFeatureCheck==true;
                            var halfExtents=Vector3.zero;
                            if(checkFeatures)
                            {
                                var routeShape=instance.Shape(car);
                                halfExtents=new Vector3(routeShape.halfWidth,routeShape.halfHeight,routeShape.halfLength);
                            }
                            if(publishedFit?.Main!=null&&route.FeatureOverlap(halfExtents)!=null)
                                throw new InvalidOperationException("The published main line intersects a native obstacle or slowdown zone.");
                            for(int i=0;i<3;i++)
                            {
                                if(passing[i]==null||defensive[i]==null)throw new InvalidOperationException("Human line must preserve both passing and defensive routes.");
                                passing[i].CheckVehicle(car,i!=1);defensive[i].CheckVehicle(car,i!=1);
                                if(checkCurrentGates){passing[i].CheckCheckpointOrder();defensive[i].CheckCheckpointOrder();}
                                if(checkFeatures&&(passing[i].FeatureOverlap(halfExtents)!=null
                                    ||i!=1&&defensive[i].FeatureOverlap(halfExtents)!=null))
                                    throw new InvalidOperationException("Learned route intersects a native obstacle or slowdown zone.");
                            }
                            if(main.Solo!=null)
                            {
                                main.Solo.CheckVehicle(car);
                                main.Solo.CheckCheckpointOrder();
                                if(main.Solo.FeatureOverlap(halfExtents)!=null)
                                    throw new InvalidOperationException("The solo line intersects a native obstacle or slowdown zone.");
                            }
                            racingData=candidate;LearnedMainLine=route;HumanLineBlend=blend;learnedPassing=auxiliary.Taper;HumanLineCacheHit=cacheHit;
                            MantraSoloLine=main.Solo;
                            MantraSoloSections=soloSections;
                            PublishedFittedMantra=publishedFit?.Main!=null;
                            LearnedTrafficLines=(NativeAiLine[])passing.Clone();LearnedDefensiveLines=(NativeAiLine[])defensive.Clone();
                            candidateTiming.Complete();break;
                            }
                        }
                        catch(ArgumentException error){instance.Logger.LogInfo("Human main line candidate refused: "+error.Message);}
                        catch(InvalidOperationException error){instance.Logger.LogInfo("Human main line clearance refused: "+error.Message);}
                    }
                }
                if(instance.benchmarkLinePath!=null&&LearnedMainLine==null)
                    throw new InvalidOperationException("The explicit fitted benchmark line failed the native route checks.");
                if(publishedFit?.Main!=null&&!PublishedFittedMantra)
                {
                    if(ManualSetup==null)PublishedCircuitAiProfile.ClearFittedRouteSettings(Settings);
                    routeReference=null;
                    instance.Logger.LogWarning("Published Mantra fitted routes failed current native checks; using the circuit line.");
                }
                if(instance.benchmark?.mantraCurvatureWindow!=null)
                {
                    MantraCurvatureController=LearnedMainLine.MantraCurvatureController();
                    MantraCurvatureState=new MantraCurvatureTracking.State();
                }
                if(routePreset!=null&&LearnedMainLine==null)
                {
                    if(ManualSetup==null)Settings=routePreset.SettingsForAuthoredRoute();
                    routeReference=null;
                    HumanReference=null;
                    PaceReference=null;
                    if(hasRouteCandidate)instance.Logger.LogWarning("Shared learned route refused; using the circuit line.");
                }
                if(shared!=null)instance.Logger.LogInfo("Shared vehicle AI active: "+shared.Id
                    +(HumanReference!=null?"; matched human pace.":"; geometry only; no human pace authority."));
                UseRoadRebelAdaptiveSteering=UseRoadRebelController&&Settings.useRoadRebelAdaptiveSteering;
                YawSteeringEnabled=Settings.useYawRateSteering&&vehicle=="prototype-conquest";
                PlanningCeiling=Settings.ResolveVehicleCeiling(Mathf.Clamp(car.aiSettings.targetSpeed,5,100),AiRacePlan.Superstar);
                HumanLinePreparationMilliseconds=linePreparation.Elapsed.TotalMilliseconds;
                if(Settings.useRoadRebelSpatialSteering&&UseRoadRebelAdaptiveSteering&&LearnedMainLine!=null&&Settings.forceAssistMultiplier==1
                    &&(fittedLine!=null||instance.benchmark?.aiOnlyEvidence==true&&instance.benchmark.geometrySourceVehicle==vehicle
                        &&instance.benchmark.revalidateRouteReference==false))
                    SpatialSteeringReference=routeReference;
                if(Settings.useConquestHumanPaceGuide&&LearnedMainLine!=null&&routeReference!=null)
                {
                    if(!HumanDrivingTelemetry.IsConquestPaceGuideCompatible(routeReference,vehicle))
                        throw new InvalidOperationException("Conquest pace guide vehicle/handling identity mismatch.");
                    if(Settings.forceAssistMultiplier!=1||Settings.useQualifiedPaceFallbacks)
                        throw new InvalidOperationException("Conquest pace guide requires native force and a single frozen reference.");
                    // The original lap/setup remains intact. This is explicitly
                    // recorded-condition guidance, not equal-condition certification.
                    HumanReference=routeReference;PaceReference=routeReference;
                }
                string difficultySource;
                using (var trafficPreparation = LoadingPhases.Begin("plans-and-traffic",package.Manifest.trackId,package.Manifest.contentSha256,car.name))
                {
                var nativePlanLine=Settings.useNativeCurveEnvelope
                    ?LearnedMainLine??manualLine??NativePrivateAiRoutes.TrafficLines(package,geometry,Settings)[1]:null;
                Plan=LoadingPhases.Run("main-speed-plan",package.Manifest.trackId,package.Manifest.contentSha256,car.name,()=>nativePlanLine==null
                    ?new AiRacePlan(racingData,Settings,PlanningCeiling,AiRacePlan.Superstar):nativePlanLine.RacePlan(Settings,PlanningCeiling,AiRacePlan.Superstar));PassingPlan=learnedPassing??new AiPassingPlan(racingData);TrafficCruiseThreshold=Plan.Speed.Max()*.85f;
                if(MantraSoloLine!=null)MantraSoloPlan=MantraSoloLine.RacePlan(Settings,PlanningCeiling,AiRacePlan.Superstar);
                if(instance.benchmark?.mantraBrakingForecast!=null)
                {
                    var forecast=JsonConvert.DeserializeObject<AiRaceSettings>(JsonConvert.SerializeObject(Settings));
                    forecast.brakingDeceleration=instance.benchmark.mantraBrakingForecast[0][2];
                    MantraBrakingPlan=nativePlanLine==null?new AiRacePlan(racingData,forecast,PlanningCeiling,AiRacePlan.Superstar)
                        :nativePlanLine.RacePlan(forecast,PlanningCeiling,AiRacePlan.Superstar);
                }
                CornerReferenceSpeed=Mathf.Max(5,Mathf.Min(Settings.maximumSpeed,car.aiSettings.targetSpeed)*Settings.pacePercent[AiRacePlan.Superstar]/100f);
                // Test the stock throttle range inside confirmed straight corridors.
                StraightReferenceSpeed=vehicle=="80s-gp-generic"&&Settings.allowHigherSpeed&&Settings.forceAssistMultiplier==1
                    &&instance.benchmarkMuteRequired&&instance.benchmark?.aiOnlyEvidence==true&&instance.benchmark.samplePhysicsTicks
                    ?Mathf.Min(Settings.maximumSpeed,CornerReferenceSpeed+1.5f):CornerReferenceSpeed;
                ConservativePlan=LoadingPhases.Run("conservative-speed-plan",package.Manifest.trackId,package.Manifest.contentSha256,car.name,()=>nativePlanLine==null
                    ?new AiRacePlan(racingData,Settings,Mathf.Clamp(car.aiSettings.targetSpeed,5,100),AiRacePlan.Superstar,Mathf.Min(1,26/Settings.lateralAcceleration),null,26)
                    :nativePlanLine.RacePlan(Settings,Mathf.Clamp(car.aiSettings.targetSpeed,5,100),AiRacePlan.Superstar,Mathf.Min(1,26/Settings.lateralAcceleration),26));
                AuthoredCaps=authoredData.ai?.racing!=null?new AiSpeedProfile(authoredData.ai):null;
                ManualPointCount=manualLine==null?0:ManualSetup.lineKnots.Length;
                HasWaypointCommands=manualLine!=null && AuthoredCaps!=null && ManualSetup.lineKnots.Any(k=>k.waypointAction!=AiWaypointAction.Automatic || k.waypointTargetKmh>0);
                Control=UnityEngine.Object.Instantiate((PidAiControlModuleDescriptor)original.controlModuleDescriptor);
                Control.name="cse-circuit-control-"+car.GetInstanceID();Control.hideFlags=HideFlags.HideAndDontSave;
                NativeSteeringPid=Control.overridePIDs?Control.steerOverridePID:car.aiSettings.steerRacePIDProperties;
                NativeThrottlePid=Control.overridePIDs?Control.throttleOverridePID:car.aiSettings.throttleRacePIDProperties;
                BaseSteeringPid=new PidAiControlModuleDescriptor.PIDProperties{
                    kP=NativeSteeringPid.kP*Settings.steeringPidScale,kD=NativeSteeringPid.kD*Settings.steeringPidScale};
                if(Settings.steeringPidScale<1||HasRegionalSteeringDerivative)
                {
                    // Only this AI's cloned descriptor changes. Preserve the
                    // selected native throttle PID and all human physics.
                    Control.overridePIDs=true;
                    Control.throttleOverridePID=NativeThrottlePid;
                    Control.steerOverridePID=BaseSteeringPid;
                }
                Control.overrideTargetSpeed=true;Control.targetSpeed=Plan.Speed.Max();
                Control.targetSpeedDifficultyModifier=1;Control.steeringNoiseAmplitude=Control.throttleNoiseAmplitude=0;
                NormalSteerTangent=Control.steerTangentWeight;
                // Grid traffic needs positional steering immediately; the
                // shipped four-second tangent-only start delays lane changes.
                Control.startSmoothingTime=.1f;
                Control.brakeSpeedDiffSensitivity*=Settings.trafficCaution;
                Descriptor=UnityEngine.Object.Instantiate(original);Descriptor.name="cse-circuit-ai-"+car.GetInstanceID();Descriptor.hideFlags=HideFlags.HideAndDontSave;
                Descriptor.controlModuleDescriptor=Control;Descriptor.difficultyValueHigh=Descriptor.difficultyValueLow=1;
                Descriptor.dynamicDifficultyStrength=Descriptor.difficultyRandomFactor=0;
                InitializeTraffic(this,package,manualLine);
                StartStraight=new AiStartStraight(package.Data.centreline,package.Data.roadWidth);
                var gridShape=instance.Shape(car);
                HasGridLine=StartStraight.TryLine(Plan,(a,b)=>TrafficLines[1].StraightCorridor(a,b,gridShape.halfWidth,gridShape.halfLength),
                    out var gridA,out var gridB);
                GridFrom=new Vector2(gridA.x,gridA.z);
                GridDelta=new Vector2(gridB.x-gridA.x,gridB.z-gridA.z);
                GridStart=StartStraight.Station(gridA);
                GridSpan=StartStraight.Station(gridB)-GridStart;
                DifficultySpeedLimit=pace.Limit(StraightReferenceSpeed);
                difficultySource=ReducedRivalPace?"rival-straight":DifficultySpeedLimit.HasValue?"superstar-straight":"unrestricted";
                    trafficPreparation.Complete();
                }
                // Contact geometry also drives racing behaviour; retain it
                // without attaching the separate telemetry callback.
                ContactMonitor=car.gameObject.AddComponent<CircuitAiContacts>();
                if(!TelemetryEnabled){preparation.Complete();return;}
                string evidence=WindowsTestGuard.VerifiedStandaloneEvidenceDirectory;
                string folder=evidence!=null?Path.Combine(evidence,"ai-telemetry"):Path.Combine(Paths.GameRootPath,"BepInEx","ai-telemetry");
                string path=Path.Combine(folder,DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffZ")+"-circuit-"+car.GetInstanceID()+".jsonl");
                telemetry=new RaceTraceWriter<MantraTick>(path);
                TraceMantra=vehicle=="80s-gp-generic";
                ContactMonitor.TrackCarContacts=TraceMantra;
                var raceState=GameStateManager.Instance;
                var scenario=raceState.ChosenRaceScenario;
                var raceConfig=raceState.ActiveRaceConfiguration.Value;
                var grid=TraceMantra?RacingTeamConfigurationManager.GatherPlayingConfigsById():null;
                var footprint=instance.Shape(Car);
                void WriteRegistration() => Write(new{kind="registration",schemaVersion=4,track=package.Manifest.trackId,contentSha256=package.Manifest.contentSha256,layoutSha256=package.LayoutSha256,
                    netId=car.netId, role=DedicatedPose?"dedicated-server":"local",
                    scenarioId=instance.ScenarioId(scenario),
                    eventIndex=raceState.IndexInRaceScenario,pathIndex=raceState.ActiveTrackPathIndex,
                    handlingSha256=TraceMantra?HumanDrivingTelemetry.ActiveHandlingIdentity():null,
                    raceConditions=!TraceMantra?null:new{endType=raceConfig.raceEndConditionConfig.type.ToString(),
                        endParameter=raceConfig.raceEndConditionConfig.parameter,ghosting=raceConfig.proximityGhostingMode.ToString(),
                        caravans=raceConfig.spawnCaravans,grid=grid?.Values.Select(config=>(config.isAITeam?"ai:":"human:")+config.vehicleDescriptorID)
                            .OrderBy(id=>id,StringComparer.Ordinal).ToArray()},
                    mainRouteSha256=TrafficLines[1].Sha256,mainLineSource=LearnedMainLine!=null?"learned":manualLine!=null?"manual":"circuit",
                    manualPointCount=ManualPointCount,manualLineSha256=manualLine?.Sha256,manualLineRejection=ManualLineRejection,
                    sharedVehiclePreset=shared?.Id,sharedVehiclePresetRouteOnly=shared!=null,
                    publishedProfileRun=published?.Provenance.sourceRun,publishedProfileStatus=published?.Provenance.status,
                    publishedPaceSetupMatched=published?.PaceSetupMatched,learnedRouteReferenceSha256=routeReference?.Sha256,
                    publishedSettingsOnly=published!=null&&(published.Reference==null||published.Provenance.HasFittedRoute&&!PublishedFittedMantra),
                    publishedFittedLineSha256=PublishedFittedMantra?fittedLine.Sha256:null,
                    publishedMantraSoloLineSha256=PublishedFittedMantra?publishedFit.Solo.Sha256:null,
                    geometrySourceRun=LearnedMainLine==null?null:geometrySource?.sourceRun??routeReference?.SourceRun,
                    geometrySourceVehicle=LearnedMainLine==null?null:geometrySource?.vehicle??routeReference?.SourceVehicle,
                    geometrySourceHandling=LearnedMainLine==null?null:routeReference?.SourceHandling,
                    planner=AiRacePlan.Algorithm,nativeCurveEnvelope=Plan.UsesNativeCurveEnvelope,brakePolicy="lift-first-apex-forecast-v1",coastDeceleration=Settings.coastDeceleration,
                    nativeSteeringPid=NativeSteeringPid,steeringPid=Control.overridePIDs?Control.steerOverridePID:NativeSteeringPid,
                    regionalSteeringDerivativeEnabled=HasRegionalSteeringDerivative,
                    roadRebelAdaptiveSteering=UseRoadRebelAdaptiveSteering,
                    motionSpeedForNudge=UseMotionSpeedForNudge,
                    nativeThrottlePid=NativeThrottlePid,throttlePid=Control.overridePIDs?Control.throttleOverridePID:NativeThrottlePid,
                    humanPaceGuidanceOnly=Settings.useConquestHumanPaceGuide&&HumanReference!=null,
                    humanGuideSetup=Settings.useConquestHumanPaceGuide?HumanReference?.SourceSetup:null,
                    humanCornerReference=HumanReference==null?null:new{HumanReference.Sha256,HumanReference.LapSeconds,HumanReference.ConservativeCornerAcceleration,policy=Settings.useConquestHumanPaceGuide?"recorded-conditions-conquest-guide":"matched-motion-and-bounded-apex-v3",fullThrottleSections=HumanReference.FullThrottleSections()},
                    humanPaceFallbackReferences=HumanReference==null?null:HumanReference.QualifiedFallbacks.Select(r=>new{r.Sha256,r.LapSeconds}).ToArray(),
                    humanMainLine=LearnedMainLine==null?null:new{LearnedMainLine.Sha256,blend=HumanLineBlend,LearnedMainLine.MinimumClearance,LearnedMainLine.VehicleValidation,routeCacheHit=HumanLineCacheHit,preparationMilliseconds=HumanLinePreparationMilliseconds},
                    mantraSoloLine=MantraSoloLine==null?null:new{MantraSoloLine.Sha256,MantraSoloLine.MinimumClearance,MantraSoloLine.VehicleValidation},
                    runtimeVersion=RuntimeBuild.Version,team=car.cachedRacingTeamIDComponent.RacingTeamId.ToString(),vehicle=car.GetComponent<VehicleDescriptorComponent>().VehicleDescriptor.name,
                    humanLearningSetup=HumanDrivingTelemetry.SetupKey(GameStateManager.Instance.ActiveRaceConfiguration.Value),
                    gameBuild=package.Manifest.gameBuild,gameAssemblySha256=package.Manifest.gameAssemblySha256,
                    checkpointCount=package.Data.checkpoints.Length,
                    vehicleMaximumSpeed=car.aiSettings.targetSpeed,
                    planningVehicleCeiling=PlanningCeiling,
                    passingRouteMask=TrafficLaneMask,passingRouteSha256=TrafficLines.Select(v=>v==null?null:v.Sha256).ToArray(),
                    passingRouteMinimumClearance=TrafficLines.Select(v=>v==null?(double?)null:v.MinimumClearance).ToArray(),
                    passingRouteVehicleValidation=TrafficLines.Select(v=>v==null?null:v.VehicleValidation).ToArray(),
                    passingRouteAlignedFootprintClearance=TrafficLines.Select(v=>v==null?null:v.AlignedFootprintClearance).ToArray(),
                    passingCornerFactor=1f,
                    defensiveRouteMask=DefensiveLaneMask,defensiveRouteSha256=DefensiveLines.Select(v=>v==null?null:v.Sha256).ToArray(),
                    defensiveRouteVehicleValidation=DefensiveLines.Select(v=>v==null?null:v.VehicleValidation).ToArray(),
                    trafficFootprint=new{footprint.halfWidth,footprint.halfLength,observedColliderDiskRadius=NativePathRadius},
                    colliderHeight=footprint.height,
                    nativePenaltyObservation=instance.benchmark?.AuditDriving==true,
                    routeFeatureAudit=instance.benchmark?.AuditDriving==true?new{
                        passing=TrafficLines.Select(v=>v?.FeatureOverlap(new Vector3(footprint.halfWidth,footprint.halfHeight,footprint.halfLength))).ToArray(),
                        defending=DefensiveLines.Select(v=>v?.FeatureOverlap(new Vector3(footprint.halfWidth,footprint.halfHeight,footprint.halfLength))).ToArray()}:null,
                    level=CustomDifficulty?"Custom":AiRacePlan.LevelNames[level],levelSource,pacePercent=100,difficultySpeedLimit=DifficultySpeedLimit,
                    customDifficultyPoints=CustomDifficulty?(float?)customPoints:null,
                    rivalPaceRank=pace.Rank,rivalCount=pace.Count,rivalTierPercent=pace.TierPercent,
                    difficultySource=CustomDifficulty?"custom-straight":difficultySource,
                    straightReductionPercent=CustomDifficulty?customReduction:pace.StraightReduction,nativeDescriptor=original.name,
                    settings=Settings,manualCarSetup=ManualSetup!=null,estimatedLapSeconds=Plan.EstimatedLapSeconds,calibration=Settings.referenceLapSeconds>0?"reference-recorded":"uncalibrated",
                    cornerProfiles=Plan.CornerCatalogue(CornerReferenceSpeed),cornerReferenceSpeed=CornerReferenceSpeed,
                    straightReferenceSpeed=StraightReferenceSpeed,
                    origin=new[]{Origin.x,Origin.y,Origin.z},telemetryPath=path});
                if(CustomDifficulty)pendingRegistration=WriteRegistration;
                else WriteRegistration();
                ContactMonitor.Contact=collision=>{
                    contacts++;var other=collision.collider.GetComponentInParent<AutomobilePipeline>();
                    Write(new{kind="contact",gameTime=Time.time,other=collision.collider.name,
                        otherTeam=other==null?null:other.cachedRacingTeamIDComponent.RacingTeamId.ToString(),relativeSpeed=collision.relativeVelocity.magnitude});};
                if(TraceMantra)instance.tracedMantras++;
                preparation.Complete();
                }
            }
            internal void Sample()
            {
                var race=RaceManager.Instance;
                if(telemetry==null||Car==null||race==null||race.RacerData==null||RacerAiManager.Instance==null)return;
                var team=Car.cachedRacingTeamIDComponent.RacingTeamId;var manager=RacerAiManager.Instance;
                int index=manager.IndexOfAi(team);var progress=RacerProgressManager.Instance;
                int pi=progress==null?-1:progress.racingTeamIds.IndexOf(team);
                RacerLapDatum lap;if(index<0||pi<0||!race.RacerData.LapData.TryGetValue(team,out lap))return;
                var position=PlanningPosition;var velocity=Car.cachedRigidbody.velocity;
                RaycastHit hit;string surface="none";
                if(Physics.Raycast(position+Vector3.up*2,Vector3.down,out hit,10,RacingSystemsConfig.Instance.wheelRaycastLayerMask,QueryTriggerInteraction.Ignore))
                {var mapping=hit.collider.GetComponent<DrivingSurfaceMaterialComponent>();surface=mapping!=null&&mapping.surfaceMaterialDescriptor!=null?mapping.surfaceMaterialDescriptor.name:"unmapped";}
                var target=manager.GetDriveTarget(index);var controls=manager.GetControlValues(index);
                var vectors=manager.GetAutomobileVectors2d(index);
                previousCheckpoint=progress.lastCheckpoints[pi];
                var local=position-Origin;var sample=Plan.Project(new Point3(local.x,0,local.z));
                var modules=(System.Collections.IList)NativeModules.GetValue(manager);
                float nativeTarget=index<modules.Count&&NativePid.IsInstanceOfType(modules[index])?(float)NativeTarget.GetValue(modules[index]):0;
                Write(new{kind="sample",realtime=Time.realtimeSinceStartup,gameTime=Time.time,fixedTime=Time.fixedTime,timeScale=Time.timeScale,
                    stage=race.LocalStageId.ToString(),checkpoint=previousCheckpoint,lap=lap.currentLapNumber,lastLapTime=lap.lastLapTime,
                    mode=manager.GetMode(index).ToString(),
                    finished=race.RacerData.IsFinished(team),nativeLaps=ReadLapHistory(race.RacerData.AllLapTimes,team),
                    position=new[]{position.x,position.y,position.z},velocity=new[]{velocity.x,velocity.y,velocity.z},speed=velocity.magnitude,
                    fuel=Car.condition.Fuel,tireHealth=Car.condition.TireHealth,bodyHealth=Car.condition.BodyHealth,
                    nativeForward=new[]{vectors.forward.x,vectors.forward.y},
                    forwardSpeed=manager.GetAutomobileVelocities(index).forwardSpeed,surface,
                    profileSegment=sample.segment,authoredMaximumSpeed=Control.targetSpeed,nativeRaceTargetSpeed=nativeTarget,
                    routeTime=progress.timesOnProgressPath[pi].time,ghosted=Car.gameObject.layer==RacingSystemsConfig.Instance.ghostingLayer,
                    raceStartActive=StartLineActive,raceStartSegment=StartSegment,cautionArea=InCautionArea,cautionRoutes=UsingCautionRoutes,trafficForecastLimit=ForecastTrafficLimit,radarThrottleRequest=RadarThrottleRequest,trafficLane=Traffic.lane,trafficLaneOffset=LaneOffset,trafficSpeedLimit=Traffic.speedLimit,trafficReverse=Traffic.reverse,trafficCreep=Traffic.creep,parallelCreep=Traffic.parallelCreep,trafficNudge=Traffic.nudge,pushTraffic=Traffic.pushTraffic,alongsideSteeringOffset=AlongsideSteeringOffset,passingRadarReduced=ParallelClear,
                    trafficLateral=Plan.Lateral(new Point3(local.x,0,local.z)),trafficRearClear=Traffic.rearClear,preferredUnimpededSpeed=PreferredSpeed,
                    nativeForwardClearance=ForwardSweepClearance,
                    queueAligning=QueueManoeuvre,startLaneHold=Traffic.holdGridLane,startLaneOffset=StartLaneOffset,coasting=Coasting,
                    defending=Traffic.defending,activeDefensiveLaneMask=ActiveDefensiveLaneMask,blockedByDefender=Traffic.blockedByDefender,cornerInsideLane=UpcomingInsideLane,distanceToCorner=UpcomingCornerDistance,
                    plannedCornerSpeed=UsedPlannedCornerSpeed,originalAngleCornerTarget=AngleCornerTarget,
                    appliedCornerSpeedPlanBlend=AppliedCornerSpeedPlanBlend,
                    roadRebelMotionAlignedPace=MotionAlignedPace,roadRebelMotionAlignedPaceBlend=MotionAlignedPaceBlend,
                    cornerId=DrivingCorner.id,cornerAction=DrivingCorner.action.ToString(),cornerRadius=DrivingCorner.radius,apexDistance=DrivingCorner.apexDistance,nativeBrakeCommand=NativeBrakeCommand,
                    approachCornerDistance=DrivingCorner.id<0?(float?)null:DrivingCorner.distance,
                    approachCornerMinimumSpeed=DrivingCorner.id<0?(float?)null:DrivingCorner.minimumSpeed,
                    conservativeCornerTarget=CornerSpeedTarget,activeBrakingMargin=ActiveBrakingMargin,straightCorridor=StraightCorridorClear,cornerFollowing=Traffic.cornerFollowing,cornerTraffic=Traffic.cornerTraffic,cornerContact=Traffic.cornerContact,
                    humanFullThrottle=HumanFullThrottle,humanPaceActive=HumanPaceActive,humanApexFloor=HumanApexFloor,humanAction=HumanAction.ToString(),humanTargetSpeed=HumanTargetSpeed,humanBrakingFloor=HumanBrakingFloor,
                    humanPaceReferenceSha256=HumanPaceActive&&PaceReference!=null?PaceReference.Sha256:null,
                    straightCorridorReason=CorridorReason,
                    trafficLead=Traffic.lead>=0&&Traffic.lead<manager.GetNumAi()?manager.GetId(Traffic.lead).ToString():null,
                    passingTargetIndex=TrafficState.passingTarget,
                    slipstreamDragMultiplier=Car.slipStream==null?(float?)null:Car.slipStream.SlipStreamDragMultiplier,
                    geometricTowFactor=RaceBalance.TowFactor(Car.slipStream),catchupFactor=RaceBalance.StandingsFactor(Car.slipStream),
                    throttle=Car.playerInput.Throttle,brake=Car.playerInput.Brake,steer=Car.playerInput.Steer,
                    steeringTangentWeight=Control.steerTangentWeight,nativeSteeringTangentWeight=NormalSteerTangent,
                    steeringDerivativeGain=Control.overridePIDs?Control.steerOverridePID.kD:NativeSteeringPid.kD,
                    mantraMotionSteeringDelta=MantraMotionSteeringDelta,
                    mantraPaceWeight=MantraPaceWeight,mantraPaceTargetGain=MantraPaceTargetGain,
                    mantraForecastTargetGain=MantraForecastTargetGain,
                    mantraCurvatureDelta=MantraCurvatureDelta,mantraCurvatureWeight=MantraCurvatureWeight,
                    mantraSoloLineActive=MantraSoloActive,mantraSoloDecision=MantraSoloDecision,
                    mantraSoloSectionIndex=MantraSoloSectionIndex<0?(int?)null:MantraSoloSectionIndex,
                    mantraSoloRetried=MantraSoloRetried,
                    mantraSoloProjectedGap=MantraSoloDecision=="projected-traffic"?(float?)MantraSoloProjectedGap:null,
                    steeringPreviewAdvance=SteeringPreviewAdvance,steeringPreviewTangentBlend=SteeringPreviewTangentBlend,
                    roadRebelBrakingPreview=RoadRebelBrakingPreview,
                    roadRebelSpatialSteeringWeight=SpatialSteeringWeight,roadRebelSpatialSteeringCommand=SpatialSteeringCommand,
                    roadRebelApproachLiftThrottle=ApproachLiftThrottle,approachLiftThrottle=ApproachLiftThrottle,
                    approachCoastDeceleration=ApproachCoastDeceleration,regionalApproachCoast=RegionalApproachCoast,
                    yawSteeringActive=YawSteeringCommand.active,yawSteeringInput=YawSteeringCommand.steer,
                    yawRate=Car.cachedRigidbody.angularVelocity.y,desiredMotionYawRate=YawSteeringCommand.desiredMotionYawRate,
                    desiredBodyYawRate=YawSteeringCommand.desiredBodyYawRate,yawSteeringSlip=YawSteeringCommand.slipAngle,
                    yawSteeringTarget=new[]{YawSteeringTarget.x,YawSteeringTarget.z},
                    pushCornerTarget=PushCornerTarget,
                    gridLineValidated=HasGridLine,gridAcceleration=GridAcceleration,
                    controlThrottle=controls.throttle,controlBrake=controls.brake,controlSteer=controls.steer,
                    waypointTargetKmh=ActiveWaypointTargetKmh>0?(int?)ActiveWaypointTargetKmh:null,
                    pitEntrySegment=PitEntrySegment,pitEntryPedalsReleased=EntryPedalsReleased,
                    pitExitActive=PitExitLineActive,pitExitSegment=PitExitSegment,
                    waypointAction=PitEntrySegment>=0||StartLineActive||PitExitLineActive||HasWaypointCommands?ActiveWaypointAction.ToString():null,
                    throttleTarget=new[]{target.targetThrottlePosition.x,target.targetThrottlePosition.y},
                    steerTarget=new[]{target.targetSteerPosition.x,target.targetSteerPosition.y},
                    steerTargetForward=new[]{target.targetSteerForward.x,target.targetSteerForward.y},
                    forceMultiplier=Car.aiInput.ForceMultiplier,adaptiveStrength=manager.GetDifficulty(index).dynamicDifficultyStrength,
                    contacts,recoveries,pitMembership=PitManager.Instance!=null&&PitManager.Instance.IsRacerInPitLane(team),
                    pitEntryLateralGrip=PitEntryGrip,pitCommitted=PitCommitted,pitReverse=PitReverse});
            }
            private JRaw ReadLapHistory(SyncListRacingTeamLapTime source, RacingTeamID team)
            {
                // Preserve the full native history in each sample. Compare values so a
                // reset or replacement with the same number of laps also refreshes it.
                int count=0;
                bool changed=false;
                for (int i=0;i<source.Count;i++)
                {
                    var time=source[i];
                    if (time.racingTeamID!=team) continue;
                    if (count==recordedLaps.Count)
                    {
                        recordedLaps.Add(time);
                        changed=true;
                    }
                    else
                    {
                        var previous=recordedLaps[count];
                        if (previous.lap!=time.lap || previous.lapTime!=time.lapTime || previous.timePenalty!=time.timePenalty)
                        {
                            recordedLaps[count]=time;
                            changed=true;
                        }
                    }
                    count++;
                }
                if (count<recordedLaps.Count)
                {
                    recordedLaps.RemoveRange(count,recordedLaps.Count-count);
                    changed=true;
                }
                if (changed)
                    lapHistory=count==0 ? EmptyLapHistory : new JRaw(JsonConvert.SerializeObject(
                        recordedLaps.Select(time=>new {lap=time.lap,seconds=time.lapTime,penalty=time.timePenalty})));
                return lapHistory;
            }
            internal void Checkpoint()
            {
                if(telemetry==null||Car==null||RacerProgressManager.Instance==null||RaceManager.Instance==null)return;
                var team=Car.cachedRacingTeamIDComponent.RacingTeamId;var progress=RacerProgressManager.Instance;
                int index=progress.racingTeamIds.IndexOf(team);RacerLapDatum lap;
                if(index<0||!RaceManager.Instance.RacerData.LapData.TryGetValue(team,out lap))return;
                int checkpoint=progress.lastCheckpoints[index];
                if(checkpoint==reportedCheckpoint&&lap.currentLapNumber==reportedLap)return;
                reportedCheckpoint=checkpoint;reportedLap=lap.currentLapNumber;
                Write(new{kind="checkpoint",checkpoint,lap=lap.currentLapNumber,adjusted=progress.lapAdjustedCheckpoints[index],gameTime=Time.time});
            }
            internal void Recovery()
            {
                StallWatchdog.Reset();
                PitReverse=false;
                PitRepositioned=PitCommitted;
                PitEntrySegment=-1;
                EntryPedalsReleased=false;
                YawSteeringState.Reset();YawSteeringCommand=default(AiYawSteeringCommand);
                StartLineFinished=true;pitExitPending=PitExitLineActive=wasInPit=false;PitExitSegment=pitDraftPedal=-1;
                if(telemetry==null)return;recoveries++;Write(new{kind="recovery",gameTime=Time.time});
            }
            internal void RecordStalledRecoveryRequest()
            {Write(new{kind="stuck-recovery-request",gameTime=Time.time,stuckSeconds=StallWatchdog.Seconds,attempt=StallWatchdog.Requests});}
            internal void Penalty(float slowdown,float seconds,PenaltyManager.PenaltyType reason)
            {Write(new{kind="penalty",gameTime=Time.time,slowdown,seconds,reason=reason.ToString()});}
            internal void LaneChanged(int lane){if(telemetry!=null)Write(new{kind="lane-change",gameTime=Time.time,lane});}
            private void Write(object value)
            {
                telemetry?.TryWriteEvent(value);
            }
            internal void FlushTelemetry(){telemetry?.Flush();}
            internal void Dispose()
            {
                if(TraceMantra)instance.tracedMantras--;
                telemetry?.Finish();
                UnityEngine.Object.Destroy(Descriptor);UnityEngine.Object.Destroy(Control);
            }
        }
        internal sealed class CircuitAiContacts : MonoBehaviour
        {
            internal Action<Collision> Contact;
            internal readonly Dictionary<Collider, List<ContactPoint>> Touches = new Dictionary<Collider, List<ContactPoint>>();
            internal bool TrackCarContacts;
            private HashSet<Collider> carContacts;
            internal bool CarContactActive
            {
                get
                {
                    if(carContacts!=null)
                        foreach(var collider in carContacts)
                            if(collider!=null && collider.enabled && collider.gameObject.activeInHierarchy)return true;
                    return false;
                }
            }

            private void OnCollisionEnter(Collision collision)
            {
                using (AiRuntimeProfile.Measure(AiWorkStage.Contacts))
                {
                    if (!isActiveAndEnabled || collision.collider == null) return;
                    RefreshTouches(collision);
                    Contact?.Invoke(collision);
                }
            }
            private void OnCollisionStay(Collision collision)
            {
                using (AiRuntimeProfile.Measure(AiWorkStage.Contacts))
                {
                    if (isActiveAndEnabled && collision.collider != null) RefreshTouches(collision);
                }
            }
            private void OnCollisionExit(Collision collision)
            {
                using (AiRuntimeProfile.Measure(AiWorkStage.Contacts))
                {
                    var collider = collision.collider;
                    if (!ReferenceEquals(collider, null)) { Touches.Remove(collider);carContacts?.Remove(collider); }
                }
            }
            private void OnDisable() { Touches.Clear();carContacts?.Clear(); }

            private void RefreshTouches(Collision collision)
            {
                var collider = collision.collider;
                int count = collision.contactCount;
                if (!Touches.TryGetValue(collider, out var points))
                {
                    if(TrackCarContacts && collider.GetComponentInParent<AutomobilePipeline>()!=null)
                    {
                        if(carContacts==null)carContacts=new HashSet<Collider>();
                        carContacts.Add(collider);
                    }
                    points = new List<ContactPoint>(count);
                    Touches.Add(collider, points);
                }
                points.Clear();
                // Unity's reusable backing array can contain points past contactCount.
                // Copy exactly the valid contacts, without creating collision.contacts.
                for (int i = 0; i < count; i++) points.Add(collision.GetContact(i));
            }
        }
    }
}
