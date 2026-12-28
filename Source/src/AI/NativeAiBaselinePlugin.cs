using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using CircuitSuperExpand.RuntimeIntegration;
using CircuitSuperExpand.TrackFormat;
using CircuitSuperstars;
using CircuitSuperstars.ScenarioSetupUi;
using CircuitSuperstars.TrackData;
using HarmonyLib;
using Newtonsoft.Json;
using UnityEngine;

namespace CircuitSuperExpand.AI
{
    // Reuses the shipped controller/input/physics. This is a measured cruise
    // baseline, not our competitive AI. No transform, velocity or progress writes.
    [BepInPlugin(Id, "Circuit Super Expand Native AI Baseline", RuntimeBuild.Version)]
    [BepInDependency(CatalogueExperimentPlugin.PluginId)]
    public sealed class NativeAiBaselinePlugin : BaseUnityPlugin
    {
        public const string Id = "local.circuitsuperexpand.nativeaibaseline";
        private static NativeAiBaselinePlugin instance;
        private ConfigEntry<bool> enabledTest;
        private ConfigEntry<string> trackId, teamDescriptorId, vehicleDescriptorId;
        private string vehicleClassTag;
        private ConfigEntry<int> lapCount;
        private Harmony harmony;
        private FieldInfo controlModulesField, targetSpeedField, moduleDescriptorField;
        private RaceScenario preparedScenario;
        private readonly Dictionary<RacingTeamID,NativeAiObservation> observations=new Dictionary<RacingTeamID,NativeAiObservation>();
        private float nextPairs;
        private bool failed;
        private Exception pendingRefusal;
        private string pendingRefusalStage;
        internal long CpuTicks,CpuMaxTicks,CpuCalls;
        private ConfigEntry<int> aiCount;
        private ConfigEntry<bool> useGeneratedLine, useTrackKnowledge;
        private ConfigEntry<bool> observeControl;
        private NativeAiControlTrace controlTrace;
        private readonly Dictionary<AutomobilePipeline,NativeAiKnowledgeCar> knowledgeCars=new Dictionary<AutomobilePipeline,NativeAiKnowledgeCar>();
        private ConfigEntry<float> lineSpacing;
        private NativeAiLine generatedLine;
        private RaceManager lineRace;
        private readonly HashSet<AutomobilePipeline> lineCars = new HashSet<AutomobilePipeline>();

        private void Awake()
        {
            enabledTest = Config.Bind("Experiment", "Enabled", false,
                "Offline custom-package native cruise-AI test only. Disabled by default. Restart required.");
            trackId = Config.Bind("Experiment", "TrackId", "cse.ai-baseline-oval", "Exact custom package ID; at least two authored grid positions required.");
            teamDescriptorId = Config.Bind("Experiment", "TeamDescriptorId", "", "Exact native racing-team asset ID, or deterministic first compatible single-vehicle team. Logged before use.");
            vehicleDescriptorId = Config.Bind("Experiment", "VehicleDescriptorId", "rally-vost",
                "Exact verified native vehicle: rally-vost, sprint-car-tubular, stock-car or superlights-feather. Each uses its own normal prefab/physics and the common native cruise profile. Restart required.");
            aiCount=Config.Bind("Experiment","AiCount",1,"Genuine native AI cars (1..3), plus one human. Requires enough authored grid poses. Restart required.");
            lapCount = Config.Bind("Experiment", "Laps", 20, "Native lap-race length (1 to 100). No lap/progress manipulation.");
            useGeneratedLine = Config.Bind("DrivingLine", "UseGeneratedLine", false,
                "Use our bounded densified centreline for this exact custom AI experiment. Road/checkpoints/controller unchanged. Restart required.");
            useTrackKnowledge=Config.Bind("DrivingLine","UseTrackKnowledge",false,"Use schema-3 authored AI line/caps with owned per-car native descriptors. Requires UseGeneratedLine=true; restart required.");
            lineSpacing = Config.Bind("DrivingLine", "MaximumSpacing", 4f, "Generated AI line maximum chord spacing, 1..8 units. Runtime validates the actual native curve and solid vehicle clearance.");
            observeControl=Config.Bind("ControlObservation","ObserveControlCalculations",false,
                "Read-only bounded native PID/manager/consumed/human input trace. Owned schema-3 offline test only; unchanged gains. Restart required.");
            if (!enabledTest.Value) { Logger.LogInfo("Native AI baseline disabled. No AI patches installed."); return; }
            instance = this;
            if (lapCount.Value < 1 || lapCount.Value > 100 || aiCount.Value < 1 || aiCount.Value > 3) { failed=true; Logger.LogError("AI baseline lap count must be 1..100 and AiCount1..3; selection blocked."); return; }
            // Exact class tags/one-vehicle uniqueness verified against this build.
            // Arbitrary IDs are not resolved by guessing names or asset paths.
            switch(vehicleDescriptorId.Value)
            {
                case "rally-vost": vehicleClassTag="class-rally"; break;
                case "sprint-car-tubular": vehicleClassTag="class-sprint-car"; break;
                case "stock-car": vehicleClassTag="class-stock-car"; break;
                case "superlights-feather": vehicleClassTag="class-superlights"; break;
                default: failed=true; Logger.LogError("Unsupported AI vehicle ID; choose one of the four documented verified vehicles. Selection blocked."); return;
            }
            harmony = new Harmony(Id);
            try
            {
                controlModulesField=AccessTools.Field(typeof(RacerAiManager),"allControlModules");
                var nativePid=typeof(RacerAiManager).Assembly.GetType("CircuitSuperstars.PidAiControlModule",true);
                targetSpeedField=AccessTools.Field(nativePid,"lastFrameTargetSpeed");
                moduleDescriptorField=AccessTools.Field(nativePid,"moduleDescriptor");
                if(controlModulesField==null || !typeof(IList).IsAssignableFrom(controlModulesField.FieldType)
                    || targetSpeedField==null || targetSpeedField.FieldType!=typeof(float)
                    || moduleDescriptorField==null || moduleDescriptorField.FieldType!=typeof(PidAiControlModuleDescriptor) || !moduleDescriptorField.IsInitOnly)
                    throw new InvalidOperationException("Native read-only target-speed fields differ from inspected build.");
                harmony.CreateClassProcessor(typeof(SpawnPatch)).Patch();
                harmony.CreateClassProcessor(typeof(CpuPatch)).Patch();
                harmony.CreateClassProcessor(typeof(RecoveryPatch)).Patch();
                harmony.CreateClassProcessor(typeof(CheckpointPatch)).Patch();
                harmony.CreateClassProcessor(typeof(GhostPatch)).Patch();
                if (useGeneratedLine.Value) harmony.CreateClassProcessor(typeof(DrivingLinePatch)).Patch();
                if(useTrackKnowledge.Value)
                {
                    if(!useGeneratedLine.Value) throw new InvalidOperationException("Authored AI knowledge requires the generated-line adapter enabled.");
                    harmony.CreateClassProcessor(typeof(KnowledgeControlPatch)).Patch();
                }
                if(observeControl.Value)
                {
                    if(!useTrackKnowledge.Value) throw new InvalidOperationException("Control observation requires the owned authored profile adapter.");
                    harmony.CreateClassProcessor(typeof(TraceRadarPatch)).Patch();
                    harmony.CreateClassProcessor(typeof(TraceBlockedPatch)).Patch();
                    harmony.CreateClassProcessor(typeof(TracePlayerPatch)).Patch();
                }
                Logger.LogWarning("Opt-in native cruise baseline armed for " + trackId.Value + "; custom offline session gate required.");
            }
            catch (Exception error) { failed = true; harmony.UnpatchSelf(); Logger.LogError("AI baseline patches refused: " + error); }
        }

        internal static void PrepareScenario(RaceScenario scenario, ValidatedTrackPackage selected)
        {
            var p = instance;
            if (p == null || p.failed || !p.enabledTest.Value || selected.Manifest.trackId != p.trackId.Value) return;
            ValidatedTrackPackage verified;
            if (!CatalogueExperimentPlugin.TryGetOfflinePackage(p.trackId.Value, out verified)) return;
            try
            {
                if(p.useTrackKnowledge.Value != (verified.Data.ai!=null))
                    throw new InvalidDataException("Schema-3 AI packages require UseTrackKnowledge=true; the flag also requires authored AI metadata.");
                if (verified.Data.spawns.Length < p.aiCount.Value+1) throw new InvalidDataException("Native AI test needs one valid authored grid pose per human/AI car.");
                // Native availability filtering includes vehicle tags and DLC visibility.
                // One compatible choice prevents a random vehicle in the first baseline.
                var vehiclePattern = TagPattern.Require(p.vehicleClassTag);
                var candidates=RacingTeamDescriptors.All.OrderBy(t=>t.name,StringComparer.Ordinal).ToList();
                if(p.teamDescriptorId.Value.Length!=0)
                {
                    var first=candidates.Single(t=>t.name==p.teamDescriptorId.Value);
                    candidates.Remove(first); candidates.Insert(0,first);
                }
                var chosen=new List<RacingTeamDescriptor>();
                foreach(var candidate in candidates)
                {
                    var indices=new int[64];
                    int count=candidate.IndicesOfVehiclesMatching(vehiclePattern,TagPattern.Empty,indices);
                    if(count!=1 || candidate.EnabledTeamVehicles[indices[0]].vehicle.name!=p.vehicleDescriptorId.Value
                        || chosen.Any(t=>t.racingTeamID==candidate.racingTeamID)) continue;
                    chosen.Add(candidate); if(chosen.Count==p.aiCount.Value) break;
                }
                if(chosen.Count!=p.aiCount.Value || (p.teamDescriptorId.Value.Length!=0 && chosen[0].name!=p.teamDescriptorId.Value))
                    throw new InvalidDataException("Insufficient distinct compatible native teams for "+p.vehicleDescriptorId.Value+" or invalid explicit first team.");
                var configuration = scenario.raceConfigurations[0];
                configuration.standingComparison = StandingComparisonType.NumLaps;
                configuration.raceEndConditionConfig = new RaceEndConditionConfig { type = RaceEndConditionType.LapRace, parameter = p.lapCount.Value };
                scenario.aiTeamIDs = chosen.Select(t=>t.name).ToArray();
                scenario.vehicleTagPattern = vehiclePattern;
                scenario.numRacersToPadTo = 0;
                scenario.maximumRacerCount = p.aiCount.Value+1;
                scenario.customAiDifficulty = new RaceScenario.CustomAiDifficulty { isActive = true, minDifficulty = 1, maxDifficulty = 1 };
                scenario.raceConfigurations[0] = configuration;
                p.preparedScenario = scenario;
                p.Logger.LogInfo("Native AI scenario prepared: track=" + p.trackId.Value + "; native teams=" + string.Join(",",scenario.aiTeamIDs)
                    + "; vehicle="+p.vehicleDescriptorId.Value+"; real AI teams="+p.aiCount.Value+"; human connections=1; native laps=" + p.lapCount.Value + "; difficulty=1; padding=0");
            }
            catch (Exception error) { p.Refuse("scenario setup", error); }
        }

        internal static bool IsSelected(string selectedTrackId)
        { return instance != null && instance.enabledTest.Value && instance.trackId.Value == selectedTrackId; }

        internal static void AdvancePreparedScenario(PracticeRaceScenarioDesigner designer)
        {
            var p = instance;
            if (p == null || p.failed) return;
            try
            {
                // Native OnAdvance calls these same three operations. Construct
                // and validate FIRST so a refusal cannot fall through and choose
                // a human-only or partially prepared scenario.
                var method = AccessTools.Method(typeof(PracticeRaceScenarioDesigner), "CreateRaceScenario", Type.EmptyTypes);
                var scenario = method == null ? null : method.Invoke(designer, null) as RaceScenario;
                if (p.failed || scenario == null || !ReferenceEquals(p.preparedScenario, scenario))
                    throw new InvalidOperationException("Native AI scenario preparation did not succeed; selection blocked.");
                TransitionToGameModeOnMainMenuLoad.EnqueuedTransition = TransitionToGameModeOnMainMenuLoad.TransitionTarget.Practice;
                GameStateManager.Instance.ChooseRaceScenario(scenario, "Practice");
                GameFlowManager.AdvanceFlow();
            }
            catch (Exception error) { p.Refuse("selection before scenario choice", error); }
        }

        internal bool LiveGate()
        {
            ValidatedTrackPackage value;
            var manager = GameStateManager.Instance;
            return !failed && enabledTest.Value && manager != null && manager.ChosenRaceScenario != null
                && manager.ChosenRaceScenario.trackDescriptorIDs != null
                && manager.ChosenRaceScenario.trackDescriptorIDs.Length == 1
                && manager.ChosenRaceScenario.trackDescriptorIDs[0] == trackId.Value
                && CatalogueExperimentPlugin.TryGetOfflinePackage(trackId.Value, out value);
        }

        internal static string LayoutCaption(string id)
        { return IsSelected(id) ? instance.aiCount.Value+" AI / "+instance.lapCount.Value+" laps" : null; }

        private void Register(RacerData data,Dictionary<RacingTeamID,int> gridIndices)
        {
            if(!LiveGate()) return;
            try
            {
                var configs=RacingTeamConfigurationManager.GatherPlayingConfigsById();
                if(configs==null || configs.Count!=aiCount.Value+1 || configs.Count(c=>c.Value.isAITeam)!=aiCount.Value || data.NumRacers!=aiCount.Value+1)
                    throw new InvalidDataException("Expected one human plus exactly the configured genuine AI teams.");
                var descriptor=RacerAIDescriptors.Relaxed.Single(d=>d.name=="racerai-relaxed");
                var control=descriptor.controlModuleDescriptor as PidAiControlModuleDescriptor;
                if(descriptor.difficultyValueHigh!=1 || descriptor.difficultyValueLow!=1 || control==null || !control.overrideTargetSpeed || !control.overridePIDs
                    || control.targetSpeed!=15 || control.throttleLowTargetSpeed!=5 || control.targetSpeedDifficultyModifier!=1 || control.steeringNoiseAmplitude!=0 || control.throttleNoiseAmplitude!=0)
                    throw new InvalidDataException("Installed relaxed descriptor differs from inspected baseline.");
                ValidatedTrackPackage package; Vector3 origin;
                if(DynamicTrackData.RelaxedAISpline==null || !CatalogueExperimentPlugin.TryGetOfflinePackage(trackId.Value,out package)
                    || !CatalogueExperimentPlugin.TryGetOfflinePackageOrigin(trackId.Value,out origin))
                    throw new InvalidDataException("Custom relaxed route/geometry unavailable.");
                if(!ReleaseKnowledge()) throw new InvalidOperationException("Previous owned profile still bound during new registration.");
                if(controlTrace!=null) {controlTrace.Dispose();controlTrace=null;}
                observations.Clear(); lineCars.Clear(); lineRace=RaceManager.Instance;
                generatedLine=useGeneratedLine.Value ? new NativeAiLine(package.Data,origin,lineSpacing.Value,useTrackKnowledge.Value) : null;
                CpuTicks=CpuMaxTicks=CpuCalls=0; nextPairs=0;
                string runId=DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffZ")+"-"+Guid.NewGuid().ToString("N").Substring(0,8);
                var humanCars=new List<AutomobilePipeline>();
                foreach(var entry in configs)
                {
                    AutomobilePipeline car;
                    if(!data.RacerIDs[entry.Key].TryGetComponent<AutomobilePipeline>(out car) || car==null)
                        throw new InvalidDataException("Native automobile did not spawn for "+entry.Key);
                    var spawnedDescriptor=car.GetComponent<VehicleDescriptorComponent>();
                    if(spawnedDescriptor==null || spawnedDescriptor.VehicleDescriptor==null
                        || spawnedDescriptor.VehicleDescriptor.name!=vehicleDescriptorId.Value
                        || entry.Value.vehicleDescriptorID!=vehicleDescriptorId.Value
                        || !spawnedDescriptor.VehicleDescriptor.TagsMatch(descriptor.requiredTags,descriptor.disallowedTags))
                        throw new InvalidDataException("Actual spawned native vehicle/configuration/profile compatibility differs from requested "+vehicleDescriptorId.Value+".");
                    LogInfo("Native grid mapping: team="+entry.Key+"; isAI="+entry.Value.isAITeam+"; index="+gridIndices[entry.Key]+"; xyz="+car.cachedTransform.position);
                    if(!entry.Value.isAITeam) {humanCars.Add(car);continue;}
                    float colliderRadius=generatedLine==null ? 0 : generatedLine.CheckVehicle(car);
                    var drivingSpline=generatedLine==null ? DynamicTrackData.RelaxedAISpline : generatedLine.Spline;
                    if(generatedLine!=null) lineCars.Add(car);
                    NativeAiKnowledgeCar knowledge=null;
                    if(useTrackKnowledge.Value) {knowledge=new NativeAiKnowledgeCar(car,descriptor,package.Data.ai,origin);knowledgeCars.Add(car,knowledge);}
                    car.aiInput.StartAi(car,knowledge==null ? descriptor : knowledge.Descriptor,drivingSpline,false);
                    int index=RacerAiManager.Instance.IndexOfAi(entry.Key);
                    if(index<0 || !ReferenceEquals(RacerAiManager.Instance.GetDrivingSpline(index),drivingSpline)
                        || RacerAiManager.Instance.GetDifficulty(index).dynamicDifficultyStrength!=0 || car.aiInput.mode!=AutomobileAIInput.AIMode.Drive)
                        throw new InvalidDataException("Native AI registration/route/adaptive/Drive checks failed.");
                    observations.Add(entry.Key,new NativeAiObservation(this,entry.Key,car,package,origin,entry.Value.vehicleDescriptorID,
                        descriptor.name,lapCount.Value,gridIndices[entry.Key],runId,drivingSpline,generatedLine,colliderRadius,knowledge));
                }
                if(observeControl.Value) controlTrace=new NativeAiControlTrace(runId,package,knowledgeCars.Values.ToArray(),humanCars.ToArray());
            }
            catch(Exception error) { Refuse("native registration",error); }
        }
        private void Update()
        {
            if(controlTrace!=null)
                try {controlTrace.Drain();} catch(Exception error) {Refuse("control trace drain",error);}
            if(pendingRefusal!=null)
            {
                // Outside native manager iteration: only here remove registrations
                // and transition. PID refusal itself returns zero controls only.
                pendingRefusal=null;
                foreach(var car in observations.Values.Select(o=>o.Car).Concat(knowledgeCars.Keys).Where(c=>c!=null).Distinct().ToArray()) car.aiInput.StopAi();
                if(RaceManager.Instance!=null && GameStateManager.Instance!=null) GameStateManager.Instance.FlowToFrontEndOffline();
                Logger.LogError("Deferred native AI refusal completed outside physics iteration: "+pendingRefusalStage);
                return;
            }
            if(!observations.Values.Any(o=>o.Car!=null))
            {
                if(!ReleaseKnowledge()) return;
                if(controlTrace!=null) {controlTrace.Dispose();controlTrace=null;}
                lineCars.Clear(); generatedLine=null; lineRace=null; return;
            }
            if(failed) return;
            if(!LiveGate()) { Refuse("live session gate",new InvalidOperationException("Offline custom session conditions changed.")); return; }
            foreach(var observation in observations.Values) { observation.Poll(); if(failed) return; }
            if(Time.unscaledTime<nextPairs) return;
            nextPairs=Time.unscaledTime+.5f;
            try
            {
                var data=RaceManager.Instance.RacerData;
                foreach(var observation in observations.Values)
                foreach(var entry in data.RacerIDs)
                {
                    if(entry.Key==observation.Team) continue;
                    AutomobilePipeline other; if(entry.Value.TryGetComponent<AutomobilePipeline>(out other)) observation.Pair(other);
                }
            }
            catch(Exception error) { Refuse("pair observation",error); }
        }
        private bool ReleaseKnowledge()
        {
            if(knowledgeCars.Count==0) return true;
            foreach(var value in knowledgeCars.Values)
                if(value.Car!=null) value.Car.aiInput.StopAi();
            var manager=RacerAiManager.Instance;
            if(manager!=null)
                foreach(var module in (IList)controlModulesField.GetValue(manager))
                    if(module!=null && moduleDescriptorField.DeclaringType.IsInstanceOfType(module)
                        && knowledgeCars.Values.Any(k=>ReferenceEquals(moduleDescriptorField.GetValue(module),k.Control)))
                        return false; // Native teardown may still be completing; never destroy a live binding.
            int released=knowledgeCars.Count;
            foreach(var value in knowledgeCars.Values) value.DestroyOwned();
            knowledgeCars.Clear();Logger.LogInfo("Owned per-car AI descriptors released after native unbind: "+released);return true;
        }
        internal bool ProfileBound(NativeAiKnowledgeCar knowledge,int index)
        {
            if(knowledge==null) return true;
            var manager=RacerAiManager.Instance;var module=((IList)controlModulesField.GetValue(manager))[index];
            return ReferenceEquals(manager.GetAiDescriptor(index),knowledge.Descriptor)
                && ReferenceEquals(moduleDescriptorField.GetValue(module),knowledge.Control);
        }
        internal float NativeTargetSpeed(int index)
        { return (float)targetSpeedField.GetValue(((IList)controlModulesField.GetValue(RacerAiManager.Instance))[index]); }
        internal void LogInfo(string text) { Logger.LogInfo(text); }
        internal void Observe(Action observation)
        { if(failed) return; try { observation(); } catch(Exception error) { Refuse("native event observation",error); } }
        internal void Refuse(string stage,Exception error)
        {
            if(failed) return;
            failed=true; pendingRefusal=error;pendingRefusalStage=stage;
            Logger.LogError("Native AI test refusal queued at "+stage+": "+error);
        }
        private void OnDestroy() { if(harmony!=null) harmony.UnpatchSelf(); try {if(!ReleaseKnowledge()) Logger.LogWarning("Native module still bound at plugin shutdown; owned descriptors retained for native teardown.");if(controlTrace!=null) controlTrace.Dispose();} catch(Exception e) {Logger.LogError("Owned AI descriptor cleanup: "+e.Message);} if(instance==this) instance=null; }
        private void PhysicsObserved(long start)
        {
            if(start==0 || failed) return;
            long ticks=Stopwatch.GetTimestamp()-start; CpuTicks+=ticks; CpuCalls++; if(ticks>CpuMaxTicks) CpuMaxTicks=ticks;
            try { foreach(var o in observations.Values) o.AssertControl();if(controlTrace!=null) controlTrace.EndManager(RacerAiManager.Instance); }
            catch(Exception error) { Refuse("physics control invariant",error); }
        }
        [HarmonyPatch(typeof(RaceOpener),"SpawnVehicles",new[]{typeof(RacerData),typeof(PositionAndRotation[]),typeof(Dictionary<RacingTeamID,int>)})]
        private static class SpawnPatch
        { private static void Postfix(RacerData racerData,Dictionary<RacingTeamID,int> startPositionIndicesById) { if(instance!=null) instance.Register(racerData,startPositionIndicesById); } }
        [HarmonyPatch(typeof(AutomobileAIInput),"StartAi",new[]{typeof(AutomobilePipeline),typeof(RacerAIDescriptor),typeof(CCRSpline2D),typeof(bool)})]
        private static class DrivingLinePatch
        {
            private static bool Prefix(AutomobileAIInput __instance,AutomobilePipeline automobile,ref RacerAIDescriptor aiDescriptor,ref CCRSpline2D path,bool enableAdaptiveDifficulty)
            {
                var p=instance;
                if(p==null || automobile==null || !p.lineCars.Contains(automobile)) return true;
                try
                {
                    NativeAiKnowledgeCar knowledge;p.knowledgeCars.TryGetValue(automobile,out knowledge);
                    if(!p.LiveGate() || p.generatedLine==null || p.lineRace!=RaceManager.Instance
                        || __instance!=automobile.aiInput || aiDescriptor==null || enableAdaptiveDifficulty
                        || (knowledge==null ? aiDescriptor.name!="racerai-relaxed" : !ReferenceEquals(aiDescriptor,knowledge.Original) && !ReferenceEquals(aiDescriptor,knowledge.Descriptor))
                        || (!ReferenceEquals(path,DynamicTrackData.RelaxedAISpline) && !ReferenceEquals(path,p.generatedLine.Spline)))
                        throw new InvalidOperationException("Unexpected native re-registration for the exact generated-line AI car.");
                    // Native finish restarts relaxed AI. Substitute its path argument
                    // while retaining the ordinary StopAi/TryAddRacerAI lifecycle.
                    path=p.generatedLine.Spline;
                    if(knowledge!=null) aiDescriptor=knowledge.Descriptor;
                    p.LogInfo("Generated AI line bound through native StartAi: team="+automobile.cachedRacingTeamIDComponent.RacingTeamId
                        +"; points="+p.generatedLine.PointCount+"; sampled clearance="+p.generatedLine.MinimumClearance+"; SHA256="+p.generatedLine.Sha256);
                    return true;
                }
                catch(Exception error) { p.Refuse("generated-line native binding",error); return false; }
            }
        }
        [HarmonyPatch]
        private static class KnowledgeControlPatch
        {
            private static MethodBase TargetMethod()
            {
                var type=typeof(RacerAiManager).Assembly.GetType("CircuitSuperstars.PidAiControlModule",true);
                var method=AccessTools.Method(type,"CalcControlValues",new[]{typeof(float),typeof(RacerAiManager),typeof(int),typeof(RacerAiManager.ControlValues).MakeByRefType()});
                if(method==null) throw new InvalidOperationException("Native PID control signature differs from inspected build.");
                return method;
            }
            private static bool Prefix(object __instance,float timeStep,RacerAiManager aiManager,int aiIndex,ref RacerAiManager.ControlValues controlValues,out NativeAiControlTrace.Invocation __state)
            {
                __state=null;
                var p=instance;if(p==null) return true;
                try
                {
                    var knowledge=p.knowledgeCars.Values.SingleOrDefault(k=>k.Car!=null && aiManager.IndexOfAi(k.Team)==aiIndex);
                    if(knowledge==null) return true;
                    if(p.failed) {controlValues=default(RacerAiManager.ControlValues);return false;}
                    if(!p.LiveGate() || !ReferenceEquals(aiManager,RacerAiManager.Instance) || !ReferenceEquals(p.moduleDescriptorField.GetValue(__instance),knowledge.Control)
                        || !p.ProfileBound(knowledge,aiIndex)) throw new InvalidOperationException("Owned per-car PID profile binding changed.");
                    knowledge.Apply(aiManager,aiIndex);
                    if(p.controlTrace!=null) __state=p.controlTrace.Begin(__instance,knowledge,aiManager,aiIndex,timeStep);
                    return true;
                }
                catch(Exception error) {p.Refuse("authored speed profile before native PID",error);controlValues=default(RacerAiManager.ControlValues);return false;}
            }
            private static void Postfix(object __instance,RacerAiManager.ControlValues controlValues,NativeAiControlTrace.Invocation __state)
            {
                var p=instance;if(p==null || __state==null) return;
                try {p.controlTrace.End(__instance,__state,controlValues);}
                catch(Exception error) {p.Refuse("control trace postfix",error);}
            }
            private static Exception Finalizer(Exception __exception,NativeAiControlTrace.Invocation __state)
            {if(instance!=null && instance.controlTrace!=null) instance.controlTrace.Abort(__state);return __exception;}
        }
        [HarmonyPatch(typeof(RacerAiManager),"PhysicsUpdate")]
        private static class CpuPatch
        {
            private static void Prefix(out long __state)
            {
                var p=instance;__state=p!=null && p.observations.Values.Any(o=>o.Car!=null) ? Stopwatch.GetTimestamp() : 0;
                if(__state!=0 && !p.failed && p.controlTrace!=null)
                    try {p.controlTrace.BeginManager();} catch(Exception error) {p.Refuse("control trace manager prefix",error);}
            }
            private static void Postfix(long __state) { if(instance!=null) instance.PhysicsObserved(__state); }
        }
        [HarmonyPatch]
        private static class TraceRadarPatch
        {
            private static MethodBase TargetMethod()
            {
                var type=typeof(RacerAiManager).Assembly.GetType("CircuitSuperstars.PidAiControlModule",true);
                var method=AccessTools.Method(type,"Radars",new[]{typeof(int),typeof(RacerAiManager),typeof(Vector2),typeof(Vector2),typeof(float),typeof(Vector2),typeof(Vector2),typeof(float).MakeByRefType(),typeof(float).MakeByRefType()});
                if(method==null || method.ReturnType!=typeof(void)) throw new InvalidOperationException("Native radar trace signature differs.");
                return method;
            }
            private static void Postfix(object __instance,float throttleOffset,float steerOffset)
            {if(instance!=null && instance.controlTrace!=null) instance.controlTrace.Radar(__instance,throttleOffset,steerOffset);}
        }
        [HarmonyPatch]
        private static class TraceBlockedPatch
        {
            private static MethodBase TargetMethod()
            {
                var type=typeof(RacerAiManager).Assembly.GetType("CircuitSuperstars.PidAiControlModule",true);
                var method=AccessTools.Method(type,"BlockedPathRaycast",new[]{typeof(Vector3),typeof(Vector3),typeof(float),typeof(float)});
                if(method==null || method.ReturnType!=typeof(bool)) throw new InvalidOperationException("Native blocked trace signature differs.");
                return method;
            }
            private static void Postfix(object __instance,bool __result)
            {if(instance!=null && instance.controlTrace!=null) instance.controlTrace.Blocked(__instance,__result);}
        }
        [HarmonyPatch(typeof(AutomobilePlayerInput),"AutomobilePhysicsUpdate",new[]{typeof(AutomobileAIInput),typeof(Transform),typeof(bool)})]
        private static class TracePlayerPatch
        {
            private static void Prefix(AutomobilePlayerInput __instance,out bool __state)
            {
                __state=false;var p=instance;if(p==null || p.controlTrace==null) return;
                try {__state=p.controlTrace.PlayerBegin(__instance);}
                catch(Exception error) {p.Refuse("consumed input trace prefix",error);}
            }
            private static void Postfix(AutomobilePlayerInput __instance,AutomobileAIInput aiInput,bool isFullyServerControlled,bool __state)
            {
                var p=instance;if(p==null || p.controlTrace==null) return;
                try {p.controlTrace.PlayerEnd(__instance,aiInput,__state,isFullyServerControlled);}
                catch(Exception error) {p.Refuse("consumed input trace",error);}
            }
            private static Exception Finalizer(Exception __exception,AutomobilePlayerInput __instance)
            {if(__exception!=null && instance!=null && instance.controlTrace!=null) instance.controlTrace.PlayerAbort(__instance);return __exception;}
        }
        [HarmonyPatch(typeof(RespawnManagerServer),"RespawnVehicle")]
        private static class RecoveryPatch
        {
            private static void Prefix(RacingTeamID racingTeamId)
            { NativeAiObservation o; if(instance!=null && instance.observations.TryGetValue(racingTeamId,out o)) instance.Observe(()=>o.Recovery()); }
        }
        [HarmonyPatch(typeof(RacerProgressManager),"ServerOnCheckpointPassed")]
        private static class CheckpointPatch
        {
            private static void Postfix(AutomobilePipeline automobile)
            { NativeAiObservation o; if(instance!=null && automobile!=null && instance.observations.TryGetValue(automobile.cachedRacingTeamIDComponent.RacingTeamId,out o)) instance.Observe(()=>o.Checkpoint(automobile)); }
        }
        [HarmonyPatch(typeof(GhostingManager),"GhostForDuration")]
        private static class GhostPatch
        {
            private static void Prefix(GameObject obj,float durationSeconds)
            {
                if(instance==null || obj==null) return;
                var car=obj.GetComponentInParent<AutomobilePipeline>(); NativeAiObservation o;
                if(car==null) return;
                var team=car.cachedRacingTeamIDComponent.RacingTeamId;
                if(instance.observations.TryGetValue(team,out o)) instance.Observe(()=>o.Ghost(durationSeconds));
                else foreach(var observation in instance.observations.Values) instance.Observe(()=>observation.OtherGhost(team,durationSeconds));
            }
        }
    }
}
