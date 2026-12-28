using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CircuitSuperExpand.RuntimeIntegration;
using CircuitSuperExpand.TrackFormat;
using CircuitSuperstars;
using CircuitSuperstars.ScenarioSetupUi;
using FireCore;
using FireUI.Localization;
using Mirror;
using Newtonsoft.Json;
using HarmonyLib;
using UnityEngine;

namespace CircuitSuperExpand.AI
{
    public sealed partial class NativeCircuitAiPlugin
    {
        private sealed class Benchmark
        {
            public string track,vehicle="rally-vost",requestId;
            public int aiCount=2,laps=3,level=4,timeoutSeconds=600;
            public int gridPath=0;
            public bool gridPitPair=false, gridPlayerRace=false;
            public bool gridStartOnly;
            public bool OriginalGridCheck => freeRace && OriginalRaceGrid.Supports(track, gridPath);
            public bool trafficTest,freeRace,stationaryHuman,aiOnlyEvidence,followAi,editorPlayerRace,samplePhysicsTicks;
            public bool editorDrafting;
            public bool mantraPlayerTest;
            public bool soloPitService;
            public float? soloTyreHealth;
            public float? aiPitTestStartingFuel;
            public float? aiStintStartingFuel;
            public bool ShouldSerializeeditorGhost() => false;
            public EditorLapGhost editorGhost;
            public string trackContentSha256;
            public AiRaceSettings racing;
            public Newtonsoft.Json.Linq.JObject raceSetup;
            public string humanReferenceSha256;
            public string learnedRouteReferenceSha256;
            public string benchmarkLineSha256;
            public string geometrySourceVehicle,geometrySourceHandling;
            public bool revalidateRouteReference;
            public float[] mantraMotionSteeringWindow;
            public string mantraSoloLineSha256;
            public float[] mantraSoloWindow;
            public float[] mantraSoloEntry;
            public float[][] mantraSoloSegments;
            public int? mantraSoloRetrySection;
            public float[] mantraPaceWindow;
            public float[] mantraCurvatureWindow;
            public float[][] mantraBrakingForecast;
            public bool AuditDriving=>aiOnlyEvidence||humanReferenceSha256!=null&&!stationaryHuman;
        }
        private Benchmark benchmark;
        private float benchmarkStarted,benchmarkRaceAt,benchmarkDoneAt;
        private bool DirectEditorTest => benchmark!=null && (benchmark.followAi||benchmark.editorPlayerRace);
        private bool SevenLapEditorRace => DirectEditorTest && benchmark.laps==7;
        private bool editorHostPrepared,editorGridSignalled;

        // The native host registers players before dispatching its first flow node.
        // At that point the editor already supplied the settings the Practice panel would collect.
        [HarmonyPatch(typeof(GameStateManager),"FlowToDesignRaceScenario")]
        private static class EditorTestSetupPatch
        {
            private static bool Prefix(GameStateManager __instance,RaceScenarioDesignerType designerType)
            {
                if(instance==null || !instance.DirectEditorTest || instance.benchmarkChosen ||
                    designerType!=RaceScenarioDesignerType.Practice || !NetworkServer.active || !NetworkClient.isLocalClient)return true;
                AccessTools.PropertySetter(typeof(GameStateManager),"RaceScenarioDesignerType").Invoke(__instance,new object[]{designerType});
                CatalogueExperimentPlugin.PrepareEditorTestCatalogue();
                instance.editorHostPrepared=true;
                return false;
            }
        }

        private bool benchmarkHosted,benchmarkChosen,benchmarkReady,benchmarkCompleted;
        private bool mantraPlayerTestReady;
        private const float MantraPlayerFinishGraceSeconds=15;
        private RaceManager mantraAiFinishRace;
        private float? mantraAiFinishedAt;
        private float benchmarkVehicleChosenAt;
        private string benchmarkOutput;
        private string benchmarkRouteLapPath;
        private string benchmarkLinePath;
        private string benchmarkSoloLinePath;
        private MantraSoloSection[] mantraSoloSections;
        private sealed class MantraSoloSection
        {
            internal readonly float Start,End,MinimumSpeed,MaximumLateral,Horizon,Sweep;
            internal MantraSoloSection(float start,float end,float[] entry)
            {
                if(!PackageRules.Finite(start)||!PackageRules.Finite(end)||start<=0||end>=1||end<=start||end-start>.20f)
                    throw new InvalidOperationException("Mantra solo intervals must be normalized and at most 0.20 of the lap.");
                Start=start;End=end;
                if(entry==null)
                {MinimumSpeed=28;MaximumLateral=.75f;Horizon=4.5f;return;}
                if(entry.Length!=4||entry.Any(value=>!PackageRules.Finite(value))
                    ||entry[0]<18||entry[0]>45||entry[1]<.25f||entry[1]>1.75f
                    ||entry[2]<4.5f||entry[2]>12||entry[3]<4||entry[3]>8)
                    throw new InvalidOperationException("Mantra solo entry calibration is outside the supported stock benchmark bounds.");
                MinimumSpeed=entry[0];MaximumLateral=entry[1];Horizon=entry[2];Sweep=entry[3];
            }
        }
        private bool benchmarkStintSeeded;
        private bool benchmarkMuteRequired;
        private bool benchmarkExecutionReady;
        private bool benchmarkDriverProtected;
        private float benchmarkDeadline,benchmarkProtectionStarted;
        private int benchmarkPriorVSync,benchmarkPriorFrameRate;
        internal const string EditorBenchmarkInstance="live-player-b2df1d40c8fe403e";
        private RaceManager pitTestRace;
        private readonly HashSet<AutomobilePipeline> pitTestPending = new HashSet<AutomobilePipeline>();

        [HarmonyPatch(typeof(RacerAiModeSystem), "CalcModeForRaceModeAI")]
        private static class PitTestEntryPatch
        {
            private static void Postfix(RacerAiManager aiManager, RacerAiPitLaneEntryTrigger pitLaneEntryTrigger,
                int i, ref RacerAiMode __result)
            {
                var test = instance;
                var race = RaceManager.Instance;
                if (test == null || race == null || race != test.pitTestRace || race.LocalStageId != RaceStageID.Racing
                    || __result != RacerAiMode.Race || pitLaneEntryTrigger == null) return;

                var car = aiManager.GetAutomobile(i);
                var team = aiManager.GetId(i);
                if (!test.pitTestPending.Contains(car) || aiManager.GetPitInfo(i).pitCrew == null
                    || !pitLaneEntryTrigger.IdsInTrigger.Contains(team) || !CanChoosePitApproach(team)) return;
                // The native AI normally needs a completed lap to estimate fuel use.
                // Commit once at the real fork and let the native pit driver handle the visit.
                test.pitTestPending.Remove(car);
                __result = RacerAiMode.Pit;
                test.Logger.LogInfo("Pit test: AI " + team + " committed to the pit approach, fuel=" + car.condition.Fuel);
            }
        }
        [HarmonyPatch(typeof(LapRaceEndCondition),"TryBeginRaceFinalizing")]
        private static class BenchmarkFinishGatePatch
        {
            private static bool Prefix(ref bool __result)
            {
                // A faster human must not truncate the requested AI laps. Hold
                // only the test's finalization transition; native checkpoints,
                // lap timers, finish flags and player inputs remain untouched.
                if(instance==null||instance.benchmark==null)return true;
                if(!instance.benchmark.mantraPlayerTest&&instance.benchmark.AuditDriving&&instance.humanLearning?.ProtectBenchmarkDriver==true)
                {__result=false;return false;}
                if(instance.benchmarkCompleted)return true;
                var race=RaceManager.Instance;if(race==null||race.RacerData==null)return true;
                if((instance.benchmark.mantraPlayerTest||instance.benchmark.editorPlayerRace)&&!PlayerFinishedBenchmark(race))
                {__result=false;return false;}
                var active=instance.cars.Values.Where(c=>c.Car!=null).ToArray();
                if(active.Length==instance.benchmark.aiCount&&active.All(c=>race.RacerData.IsFinished(c.Car.cachedRacingTeamIDComponent.RacingTeamId)))return true;
                __result=false;return false;
            }
        }
        private static bool PlayerFinishedBenchmark(RaceManager race)
        {
            return LocalPlayerManager.States?.Length>0&&LocalPlayerManager.States[0]!=null
                &&race.RacerData.IsFinished(LocalPlayerManager.States[0].RacingTeamID);
        }
        private void ReadBenchmarkRequest()
        {
            string request=Environment.GetEnvironmentVariable("CSE_AI_BENCHMARK_REQUEST");
            if(string.IsNullOrEmpty(request))return;
            string contextPath=Environment.GetEnvironmentVariable("CSE_STANDALONE_CONTEXT");
            if(string.IsNullOrEmpty(contextPath))throw new InvalidOperationException("AI benchmark requires the standalone launcher.");
            var context=Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(contextPath));
            if((string)context["mode"]!="local"||!((string)context["profileId"]??"").StartsWith("ai-benchmark",StringComparison.Ordinal))
                throw new InvalidOperationException("AI benchmark requires a separate ai-benchmark profile in local mode.");
            benchmarkMuteRequired = (bool?)context["aiBenchmarkMuted"] == true;
            benchmark=JsonConvert.DeserializeObject<Benchmark>(File.ReadAllText(request));
            if(benchmark==null||benchmark.track==null||(!benchmark.track.StartsWith("cse.")&&!benchmark.OriginalGridCheck)
                ||(benchmark.gridPitPair&&(!benchmark.OriginalGridCheck||benchmark.track=="dirt-oval-track"||benchmark.aiCount!=23||benchmark.laps<2))
                ||(!benchmark.OriginalGridCheck&&benchmark.gridPath!=0)
                ||(benchmark.gridStartOnly&&(!benchmark.OriginalGridCheck||!benchmarkMuteRequired||benchmark.gridPitPair))
                ||(benchmark.gridPlayerRace&&(!benchmark.OriginalGridCheck||benchmarkMuteRequired||benchmark.gridPitPair
                    ||(bool?)context["aiBenchmarkWindowed"]!=true||benchmark.followAi||benchmark.editorPlayerRace||benchmark.aiOnlyEvidence))
                ||(benchmark.OriginalGridCheck&&(!benchmarkMuteRequired&&!benchmark.gridPlayerRace||benchmark.aiCount<1||benchmark.stationaryHuman||benchmark.trafficTest))
                ||benchmark.aiCount<0||benchmark.aiCount>=ExpansionStartingGrid.Maximum
                ||benchmark.laps<1||benchmark.laps>20||benchmark.level<0||benchmark.level>4||benchmark.timeoutSeconds<30||benchmark.timeoutSeconds>3600)
                throw new InvalidOperationException("Invalid bounded AI benchmark request.");
            if(benchmark.mantraPlayerTest&&(benchmarkMuteRequired||(bool?)context["aiBenchmarkWindowed"]!=true
                ||!benchmark.samplePhysicsTicks||!benchmark.aiOnlyEvidence||benchmark.level!=4||benchmark.aiCount<1
                ||benchmark.vehicle!="80s-gp-generic"||benchmark.racing?.forceAssistMultiplier!=1
                ||benchmark.mantraSoloLineSha256==null||benchmark.freeRace||benchmark.followAi||benchmark.trafficTest||benchmark.stationaryHuman))
                throw new InvalidOperationException("Mantra player test requires a visible, stock, audited Superstar race with normal controls.");
            if(benchmark.samplePhysicsTicks&&(!benchmark.aiOnlyEvidence||!(benchmarkMuteRequired||benchmark.mantraPlayerTest)||benchmark.vehicle!="80s-gp-generic"))
                throw new InvalidOperationException("Physics-rate samples require a muted AI-only Mantra benchmark or an explicit Mantra player test.");
            var motionWindow=benchmark.mantraMotionSteeringWindow;
            if(motionWindow!=null&&(!benchmark.samplePhysicsTicks||benchmark.benchmarkLineSha256==null
                ||motionWindow.Length!=2||!PackageRules.Finite(motionWindow[0])||!PackageRules.Finite(motionWindow[1])
                ||motionWindow[0]<0||motionWindow[1]>1||motionWindow[1]<=motionWindow[0]||motionWindow[1]-motionWindow[0]>.1f))
                throw new InvalidOperationException("Mantra motion steering requires a fitted line and a short physics-sampled interval.");
            ReadMantraSoloSections(request);
            var paceWindow=benchmark.mantraPaceWindow;
            if(paceWindow!=null&&(!benchmark.samplePhysicsTicks||benchmark.benchmarkLineSha256==null||!benchmark.revalidateRouteReference
                ||motionWindow!=null||mantraSoloSections!=null||paceWindow.Length!=2||!PackageRules.Finite(paceWindow[0])||!PackageRules.Finite(paceWindow[1])
                ||paceWindow[0]<=0||paceWindow[1]>=1||paceWindow[1]<=paceWindow[0]||paceWindow[1]-paceWindow[0]>.05f))
                throw new InvalidOperationException("Mantra pace correction requires its own audited fitted-line benchmark and a short course interval.");
            var curvatureWindow=benchmark.mantraCurvatureWindow;
            if(curvatureWindow!=null&&(!benchmark.samplePhysicsTicks||benchmark.benchmarkLineSha256==null||!benchmark.revalidateRouteReference
                ||motionWindow!=null||mantraSoloSections!=null||paceWindow!=null||curvatureWindow.Length!=2
                ||!PackageRules.Finite(curvatureWindow[0])||!PackageRules.Finite(curvatureWindow[1])
                ||curvatureWindow[0]<=0||curvatureWindow[1]>=1||curvatureWindow[1]<=curvatureWindow[0]
                ||curvatureWindow[1]-curvatureWindow[0]>.075f||benchmark.racing?.forceAssistMultiplier!=1))
                throw new InvalidOperationException("Mantra curvature steering requires a separate stock fitted-line benchmark interval.");
            ValidateMantraForecastRequest();
            if(benchmark.aiCount==0&&(benchmark.freeRace||benchmark.followAi||benchmark.trafficTest||benchmark.stationaryHuman
                ||benchmark.aiOnlyEvidence||benchmark.racing!=null
                ||benchmark.raceSetup!=null||benchmark.humanReferenceSha256!=null||benchmark.learnedRouteReferenceSha256!=null))
                throw new InvalidOperationException("Solo Practice requires normal human controls and its own race setup.");
            if(benchmark.soloTyreHealth.HasValue && (benchmark.aiCount!=0 || benchmark.soloPitService ||
                !(benchmark.soloTyreHealth.Value>=0f && benchmark.soloTyreHealth.Value<=1f)))
                throw new InvalidOperationException("Tyre-only practice requires a solo car and health in [0,1].");
            if(benchmark.soloPitService&&benchmark.aiCount!=0)
                throw new InvalidOperationException("Solo pit service requires a solo Practice request.");
            if(benchmark.aiPitTestStartingFuel.HasValue)
            {
                float fuel=benchmark.aiPitTestStartingFuel.Value;
                if(float.IsNaN(fuel)||fuel<=0||fuel>=1||benchmark.aiCount<1||benchmark.laps<2||benchmark.freeRace
                    ||benchmark.trafficTest||benchmark.stationaryHuman||benchmark.aiOnlyEvidence||benchmark.followAi
                    ||benchmark.raceSetup!=null||benchmark.racing!=null)
                    throw new InvalidOperationException("The AI pit test requires a partial tank, normal controls and a multi-lap Practice field.");
            }
            if(benchmark.racing!=null)AiRaceSettings.Validate(benchmark.racing);
            var blendRegions=benchmark.racing?.cornerSpeedPlanBlendRegions;
            if(blendRegions?.Length>0&&(!benchmark.samplePhysicsTicks||benchmark.level!=4
                ||benchmark.racing.forceAssistMultiplier!=1||mantraSoloSections==null
                ||blendRegions.Any(region=>!mantraSoloSections.Any(section=>region.start>=section.Start&&region.end<=section.End))))
                throw new InvalidOperationException("Regional corner speed blend requires an audited stock Mantra solo section.");
            var sharedProvider=WindowsTestGuard.VerifiedStandaloneProvider;
            bool sharedWorker=sharedProvider!=null&&(bool?)sharedProvider.GetProperty("IsSharedAiBenchmark")?.GetValue(null,null)==true;
            if(sharedWorker&&((string)sharedProvider.GetProperty("SharedAiTrackId").GetValue(null,null)!=benchmark.track
                ||(string)sharedProvider.GetProperty("SharedAiSnapshotContentSha256").GetValue(null,null)!=benchmark.trackContentSha256))
                throw new InvalidOperationException("Shared AI worker request differs from its verified snapshot.");
            if(DirectEditorTest&&((string)context["instanceId"]!=EditorBenchmarkInstance&&!sharedWorker||benchmark.aiCount<1||benchmark.followAi&&benchmark.editorPlayerRace
                ||(benchmark.laps!=3&&!(SevenLapEditorRace&&benchmark.editorDrafting))||benchmark.aiPitTestStartingFuel.HasValue
                ||benchmark.level!=4||benchmark.stationaryHuman||benchmark.freeRace||benchmark.trafficTest||benchmark.aiOnlyEvidence
                ||benchmark.racing!=null||benchmark.raceSetup!=null||benchmark.humanReferenceSha256!=null||benchmark.learnedRouteReferenceSha256!=null
                ||benchmark.trackContentSha256==null||benchmark.trackContentSha256.Length!=64||!benchmark.trackContentSha256.All(Uri.IsHexDigit)))
                throw new InvalidOperationException("Editor tests require an isolated snapshot, Superstar rivals and either three laps or seven laps with drafting.");
            if(benchmark.racing?.useConquestHumanPaceGuide==true&&
                (!benchmark.aiOnlyEvidence||benchmark.vehicle!="prototype-conquest"
                 ||benchmark.geometrySourceVehicle!=benchmark.vehicle||benchmark.learnedRouteReferenceSha256==null
                 ||benchmark.racing.forceAssistMultiplier!=1||benchmark.racing.useQualifiedPaceFallbacks))
                throw new InvalidOperationException("Conquest pace guidance requires a frozen genuine Conquest lap, unit force and explicit audited evidence.");
            if(benchmark.aiOnlyEvidence&&(benchmark.stationaryHuman||!TelemetryEnabled
                ||benchmark.humanReferenceSha256!=null
                ||(benchmark.racing!=null&&(benchmark.racing.forceAssistMultiplier!=1
                    ||benchmark.racing.learnedFullThrottleSmoothing!=0
                        &&(benchmark.learnedRouteReferenceSha256==null||benchmark.geometrySourceVehicle!=benchmark.vehicle
                            ||benchmark.revalidateRouteReference)))))
                throw new InvalidOperationException("AI-only evidence requires recording, normal controls, unit force and independent pace.");
            if(benchmark.aiStintStartingFuel.HasValue)
            {
                float fuel=benchmark.aiStintStartingFuel.Value;
                if(float.IsNaN(fuel)||fuel<.75f||fuel>1f||benchmark.aiCount!=1||benchmark.laps<3||benchmark.freeRace
                    ||!benchmark.aiOnlyEvidence||benchmark.raceSetup==null||benchmark.aiPitTestStartingFuel.HasValue
                    ||!((string)context["instanceId"]??"").StartsWith("live-player-",StringComparison.Ordinal))
                    throw new InvalidOperationException("A starting-fuel diagnostic requires an isolated one-rival wear benchmark.");
            }
            if(benchmark.raceSetup!=null)
            {
                if(benchmark.freeRace)throw new InvalidOperationException("Explicit matched setup requires the Practice benchmark.");
                var setup=benchmark.raceSetup;
                var fuelLoadModel=setup[FuelLoadPerformance.SetupField];
                string requestedFuelModel=fuelLoadModel?.Type==Newtonsoft.Json.Linq.JTokenType.String?(string)fuelLoadModel:null;
                if(!setup.Properties().Select(p=>p.Name).Where(n=>n!=FuelLoadPerformance.SetupField).OrderBy(n=>n)
                        .SequenceEqual(new[]{"geometricSlipStreamCoefficient","standingsSlipStreamCoefficient","wearCoefficients","wearMode"})
                    ||fuelLoadModel!=null&&requestedFuelModel!=FuelLoadPerformance.SetupModel&&requestedFuelModel!=FuelLoadPerformance.NativeBenchmarkModel
                    ||setup["wearMode"].Type!=Newtonsoft.Json.Linq.JTokenType.Integer||!Enum.IsDefined(new RaceConfiguration().wearMode.GetType(),(int)setup["wearMode"]))
                    throw new InvalidOperationException("Invalid matched benchmark setup fields/wear mode.");
                if(requestedFuelModel==FuelLoadPerformance.NativeBenchmarkModel
                    &&!((string)context["instanceId"]??"").StartsWith("live-player-",StringComparison.Ordinal))
                    throw new InvalidOperationException("The original fuel model requires an isolated local benchmark instance.");
                var coefficients=setup["wearCoefficients"] as Newtonsoft.Json.Linq.JObject;
                if(coefficients==null||!coefficients.Properties().Select(p=>p.Name).OrderBy(n=>n).SequenceEqual(new[]{"environmentDamage","fuelUse","tireWear","vehicleDamage"}))
                    throw new InvalidOperationException("Invalid matched benchmark wear coefficients.");
                foreach(var token in coefficients.Properties().Select(p=>p.Value).Concat(new[]{setup["geometricSlipStreamCoefficient"],setup["standingsSlipStreamCoefficient"]}))
                    if((token.Type!=Newtonsoft.Json.Linq.JTokenType.Float&&token.Type!=Newtonsoft.Json.Linq.JTokenType.Integer)
                        ||double.IsNaN((double)token)||double.IsInfinity((double)token)||(double)token<0||(double)token>10)
                        throw new InvalidOperationException("Invalid matched benchmark coefficient value.");
                if(benchmark.aiStintStartingFuel.HasValue&&((int)setup["wearMode"]!=(int)AutomobileWearMode.Normal
                    ||(double)coefficients["fuelUse"]<=0||(double)coefficients["tireWear"]<=0||requestedFuelModel!=FuelLoadPerformance.SetupModel))
                    throw new InvalidOperationException("The starting-fuel diagnostic requires the recorded native wear and fuel-load setup.");
                if(fuelLoadModel!=null&&(double)coefficients["fuelUse"]<=0)
                    throw new InvalidOperationException("The fuel load model requires fuel use to be enabled.");
            }
            if(benchmark.humanReferenceSha256!=null&&(benchmark.humanReferenceSha256.Length!=64
                ||benchmark.humanReferenceSha256.Any(c=>!Uri.IsHexDigit(c))))
                throw new InvalidOperationException("Invalid human reference SHA256.");
            if(benchmark.learnedRouteReferenceSha256!=null)
            {
                if(benchmark.learnedRouteReferenceSha256.Length!=64||benchmark.learnedRouteReferenceSha256.Any(c=>!Uri.IsHexDigit(c)))
                    throw new InvalidOperationException("Invalid learned route reference SHA256.");
                benchmarkRouteLapPath=Path.Combine(Path.GetDirectoryName(request),"learned-route-reference.json");
                if(benchmark.aiOnlyEvidence&&(string.IsNullOrEmpty(benchmark.geometrySourceVehicle)||string.IsNullOrEmpty(benchmark.geometrySourceHandling)))
                    throw new InvalidOperationException("Independent route geometry requires its recorded source vehicle and handling.");
            }
            if(benchmark.revalidateRouteReference&&(!benchmark.aiOnlyEvidence||benchmarkRouteLapPath==null
                ||benchmark.geometrySourceVehicle!=benchmark.vehicle||benchmark.racing?.useConquestHumanPaceGuide==true))
                throw new InvalidOperationException("Older route revalidation requires same-car AI-only geometry without pace guidance.");
            if(benchmark.benchmarkLineSha256!=null)
            {
                if(!benchmark.aiOnlyEvidence||benchmarkRouteLapPath==null
                    ||benchmark.geometrySourceVehicle!=benchmark.vehicle||benchmark.racing==null
                    ||benchmark.benchmarkLineSha256.Length!=64||!benchmark.benchmarkLineSha256.All(Uri.IsHexDigit))
                    throw new InvalidOperationException("Fitted geometry requires an audited benchmark and a qualified source lap for the same car.");
                benchmarkLinePath=Path.Combine(Path.GetDirectoryName(request),"benchmark-line.json");
            }
            Guid requestGuid;
            if(benchmark.requestId!=null&&!Guid.TryParseExact(benchmark.requestId,"N",out requestGuid))
                throw new InvalidOperationException("Invalid AI benchmark request identity.");
            benchmarkOutput=(string)context["evidenceDirectory"];
            benchmarkStarted=Time.realtimeSinceStartup;
            benchmarkDeadline=benchmarkStarted+benchmark.timeoutSeconds;
            FireUI.FireUIRootInputReceiver.IgnoreInputPredicates.Add(IgnoreBenchmarkMenuInput);
        }
        private void ValidateMantraForecastRequest()
        {
            var windows=benchmark.mantraBrakingForecast;
            if(windows==null)return;
            if(!benchmark.samplePhysicsTicks||benchmark.benchmarkLineSha256==null||!benchmark.revalidateRouteReference
                ||benchmark.racing?.forceAssistMultiplier!=1||benchmark.mantraMotionSteeringWindow!=null
                ||benchmark.mantraCurvatureWindow!=null||benchmark.mantraPaceWindow!=null||windows.Length<1||windows.Length>4)
                throw new InvalidOperationException("Mantra forecast testing requires audited stock geometry and bounded physics-sampled intervals.");
            float previousEnd=0,deceleration=0;
            foreach(var window in windows)
            {
                if(window?.Length!=3||window.Any(v=>!PackageRules.Finite(v))||window[0]<=0||window[1]>=1
                    ||window[1]<=window[0]||window[1]-window[0]>.12f||window[0]<previousEnd
                    ||window[2]<10||window[2]>22||deceleration!=0&&window[2]!=deceleration)
                    throw new InvalidOperationException("Forecast intervals must be ordered, disjoint and use one supported deceleration.");
                previousEnd=window[1];deceleration=window[2];
            }
        }
        private void ReadMantraSoloSections(string requestPath)
        {
            var single=benchmark.mantraSoloWindow;
            var entry=benchmark.mantraSoloEntry;
            var combined=benchmark.mantraSoloSegments;
            var hash=benchmark.mantraSoloLineSha256;
            if(benchmark.mantraSoloRetrySection.HasValue&&(combined==null||benchmark.mantraSoloRetrySection.Value<0
                ||benchmark.mantraSoloRetrySection.Value>=combined.Length))
                throw new InvalidOperationException("Mantra solo retry must identify a calibrated combined-line interval.");
            if(single==null&&entry==null&&combined==null&&hash==null)return;
            if(!benchmark.samplePhysicsTicks||benchmark.benchmarkLineSha256==null||!benchmark.revalidateRouteReference
                ||benchmark.mantraMotionSteeringWindow!=null||hash?.Length!=64||!hash.All(Uri.IsHexDigit)
                ||(single==null)==(combined==null)||entry!=null&&single==null)
                throw new InvalidOperationException("Mantra solo routing requires audited geometry and bounded physics-sampled intervals.");
            if((entry!=null||combined!=null)&&benchmark.racing?.forceAssistMultiplier!=1)
                throw new InvalidOperationException("Calibrated Mantra solo routing requires stock force.");
            if(single!=null)
            {
                if(single.Length!=2)throw new InvalidOperationException("A single Mantra solo interval requires both endpoints.");
                mantraSoloSections=new[]{new MantraSoloSection(single[0],single[1],entry)};
            }
            else
            {
                if(combined.Length<1||combined.Length>4)
                    throw new InvalidOperationException("A combined Mantra line requires one to four audited intervals.");
                mantraSoloSections=new MantraSoloSection[combined.Length];
                float previousEnd=0;
                for(int i=0;i<combined.Length;i++)
                {
                    var arguments=combined[i];
                    if(arguments?.Length!=6||arguments[0]<previousEnd)
                        throw new InvalidOperationException("Combined Mantra intervals must be ordered, disjoint and fully calibrated.");
                    var section=new MantraSoloSection(arguments[0],arguments[1],arguments.Skip(2).ToArray());
                    mantraSoloSections[i]=section;
                    previousEnd=section.End;
                }
            }
            benchmarkSoloLinePath=Path.Combine(Path.GetDirectoryName(requestPath),"mantra-solo-line.json");
        }
        private TrackData ReadBenchmarkLine(ValidatedTrackPackage package,TrackData authored,HumanCornerPace reference,AiRaceSettings settings,
            string path,string expectedHash)
        {
            var file=new FileInfo(path);
            if(!file.Exists||file.Length>1024*1024)throw new InvalidOperationException("Fitted benchmark line is missing or too large.");
            byte[] bytes=File.ReadAllBytes(path);
            using(var sha=System.Security.Cryptography.SHA256.Create())
                if(!string.Equals(BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-",""),expectedHash,StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Fitted benchmark line bytes differ from the request.");
            var line=Newtonsoft.Json.Linq.JObject.Parse(System.Text.Encoding.UTF8.GetString(bytes));
            if(reference==null||(string)line["track"]!=package.Manifest.trackId||(string)line["vehicle"]!=benchmark.vehicle
                ||(string)line["trackLayoutSha256"]!=package.LayoutSha256||(string)line["trackContentSha256"]!=package.Manifest.contentSha256
                ||(string)line["humanLapSha256"]!=reference.Sha256||GameStateManager.Instance.ActiveTrackPathIndex!=0)
                throw new InvalidOperationException("Fitted benchmark line source identity does not match the active race.");
            var knowledge=new AiTrackKnowledge{maximumSpacing=(float)line["maximumSpacing"],
                knots=line["knots"].ToObject<AiKnot[]>(),racing=settings};
            var candidate=authored.WithAi(knowledge);
            var errors=new List<string>();
            AiKnowledgeRules.Validate(candidate,RoadRibbonBuilder.Build(authored),errors);
            if(errors.Count>0)throw new InvalidOperationException(string.Join("; ",errors));
            return candidate;
        }
        private System.Collections.IEnumerator SignalRenderedEditorGrid()
        {
            // The next update follows presentation of this frame and also runs in a hidden window.
            yield return null;
            File.WriteAllText(Path.Combine(benchmarkOutput,"editor-grid-ready.json"),
                JsonConvert.SerializeObject(new{benchmark.requestId,benchmark.track,benchmark.vehicle,stage=RaceManager.Instance.LocalStageId.ToString()}));
        }

        private static bool IgnoreBenchmarkMenuInput()
        {return instance!=null&&instance.benchmark!=null&&!instance.benchmarkReady;}
        private void UpdateBenchmark()
        {
            if(benchmark==null)return;
            try
            {
                bool protectDriver=benchmark.AuditDriving&&humanLearning?.ProtectBenchmarkDriver==true;
                if(protectDriver!=benchmarkDriverProtected)
                {
                    if(protectDriver)benchmarkProtectionStarted=Time.realtimeSinceStartup;
                    else benchmarkDeadline+=Time.realtimeSinceStartup-benchmarkProtectionStarted;
                    benchmarkDriverProtected=protectDriver;
                    File.WriteAllText(Path.Combine(benchmarkOutput,"benchmark-human-driving.json"),
                        JsonConvert.SerializeObject(new{requestId=benchmark.requestId,active=protectDriver,utc=DateTime.UtcNow}));
                }
                if(benchmarkCompleted)
                {if(!protectDriver&&Time.realtimeSinceStartup-benchmarkDoneAt>3)Application.Quit(0);return;}
                if(!protectDriver&&(!benchmark.mantraPlayerTest||!mantraPlayerTestReady)&&Time.realtimeSinceStartup>benchmarkDeadline)
                    throw new TimeoutException("AI race did not complete within its declared wall-time bound.");
                if(!WindowsTestGuard.IsVerifiedOfflineTest||!AppBoot.IsBootComplete)return;
                if(!benchmarkExecutionReady)
                {
                    if (benchmarkMuteRequired)
                    {
                        var provider = WindowsTestGuard.VerifiedStandaloneProvider;
                        var audioCheck = provider.GetMethod("IsBenchmarkAudioVerified");
                        var windowCheck = provider.GetMethod("IsBenchmarkWindowNonActivating");
                        if (audioCheck == null || windowCheck == null)
                            throw new InvalidOperationException("This runtime cannot verify benchmark mute and background launch.");
                        if (!(bool)audioCheck.Invoke(null, null) || !(bool)windowCheck.Invoke(null, null)) return;
                    }
                    // Keep unattended rendering from throttling the native
                    // simulation when the desktop/game is in the background.
                    // No physics step, time scale or stored AppSettings change.
                    benchmarkPriorVSync=QualitySettings.vSyncCount;benchmarkPriorFrameRate=Application.targetFrameRate;
                    QualitySettings.vSyncCount=0;Application.targetFrameRate=165;Application.runInBackground=true;
                    benchmarkExecutionReady=true;
                    Logger.LogInfo("AI benchmark rendering: target 165 FPS, run in background; native launch settings select 165 Hz and music off; native physics/time scale unchanged.");
                }
                // Native scene/video setup can reapply the saved VSync value
                // after boot. Keep the explicit benchmark render policy across
                // those transitions without changing physics or saved settings.
                if(QualitySettings.vSyncCount!=0)QualitySettings.vSyncCount=0;
                if(Application.targetFrameRate!=165)Application.targetFrameRate=165;
                if(!Application.runInBackground)Application.runInBackground=true;
                var state=GameStateManager.Instance;var connection=ClientConnectionManager.Instance;
                if(state==null||connection==null||state.IsTransitioning||!state.IsGameStateValid)return;
                if(!benchmarkHosted)
                {
                    if(state.GameState!=GameState.FrontEndOffline||connection.ConnectionState!=ClientConnectionState.Disconnected)return;
                    GameFlow flow;
                    if (benchmark.freeRace)
                    {
                        var resolve=WindowsTestGuard.VerifiedStandaloneProvider.GetMethod("ResolveNativeTournamentFlow");
                        if(resolve==null)throw new MissingMethodException("Standalone runtime has no native tournament flow.");
                        object[] arguments={0};flow=(GameFlow)resolve.Invoke(null,arguments);
                    }
                    else flow=new GameFlow{repeats=false,nodes=new List<GameFlowNode>{GameFlowNode.DesignRaceScenario(RaceScenarioDesignerType.Practice)}};
                    if(DirectEditorTest || benchmark.OriginalGridCheck)
                    {
                        var driver=LocalPlayerManager.States[0];
                        if(driver.Mode!=LocalPlayerMode.Joined)return;
                        connection.CreateLocalHost(flow,new Dictionary<RacingTeamID,ClientConnectionManager.LocalPlayerOptions>{
                            {driver.RacingTeamID,new ClientConnectionManager.LocalPlayerOptions{vehicleDescriptorId=benchmark.vehicle,vehicleLivery=VehicleLivery.Invalid}}});
                    }
                    else connection.CreateLocalHost(flow);
                    benchmarkHosted=true;return;
                }
                if(!benchmarkChosen&&(editorHostPrepared||state.GameState==GameState.FrontEndDesignRaceScenario))
                {
                    if(benchmark.freeRace)
                    {
                        if(PrepareFreeRaceBenchmark(state))benchmarkChosen=true;
                        return;
                    }
                    if(!editorHostPrepared)
                    {
                        var designer=UnityEngine.Object.FindObjectOfType<PracticeRaceScenarioDesigner>();
                        if(designer==null||!designer.isActiveAndEnabled)return;
                    }
                    if(!TrackDescriptors.All.Any(t=>t.name==benchmark.track))return;
                    ValidatedTrackPackage package;
                    if(!CatalogueExperimentPlugin.TryGetOfflinePackage(benchmark.track,out package))return;
                    if((benchmark.followAi||benchmark.editorPlayerRace)&&package.Manifest.contentSha256!=benchmark.trackContentSha256)
                        throw new InvalidOperationException("The installed circuit differs from the editor test snapshot.");
                    bool pitService=benchmark.soloPitService||benchmark.aiPitTestStartingFuel.HasValue;
                    if((pitService||SevenLapEditorRace)&&package.Data.raceFeatures?.pitLane?.enabled!=true)
                        throw new InvalidOperationException("The selected circuit has no enabled pit lane.");
                    if(CatalogueExperimentPlugin.GetRaceCapacity(benchmark.track)<benchmark.aiCount+1)throw new InvalidOperationException("Benchmark exceeds authored grid capacity.");
                    var vehicle=VehicleDescriptors.All.Single(v=>v.name==benchmark.vehicle);
                    var classTag=vehicle.tags.Single(t=>t.name.StartsWith("class-",StringComparison.Ordinal));
                    bool solo=benchmark.aiCount==0;
                    var scenario=new RaceScenario{id=FireGuid.NewGuid(),displayName=LocText.NonLocalized(solo?"Solo Practice":"Circuit AI benchmark"),
                        trackDescriptorIDs=new[]{benchmark.track},trackPathIndices=new[]{0},
                        vehicleTagPattern=new TagPattern(new[]{classTag},new TagDescriptor[0]),aiTagPattern=DifficultyPattern(benchmark.level),
                        numRacersToPadTo=benchmark.aiCount+1,maximumRacerCount=benchmark.aiCount+1,aiCopiesHumanVehicleChoice=true,allowRestarts=!benchmark.followAi&&!benchmark.editorPlayerRace&&!benchmark.aiStintStartingFuel.HasValue,
                        statsAndRewardsMode=RaceScenarioStatsAndRewardsMode.None,recordingMode=RaceScenarioRecordingMode.RecordEachRace,
                        raceConfigurations=new[]{new RaceConfiguration{eventName=LocText.NonLocalized(solo?"Solo Practice":"AI calibration"),
                            startConfiguration=new RaceStartConfiguration(StartOrderMode.ByLobbyOrder,StartPositionMode.StartingGrid,StartTimingMode.StationaryCountdown),
                            raceEndConditionConfig=new RaceEndConditionConfig{type=RaceEndConditionType.LapRace,parameter=benchmark.laps},
                            standingComparison=StandingComparisonType.NumLaps,respawnMode=RespawnMode.LapRestart,penaltyMode=PenaltyMode.SpeedLimiter,
                            proximityGhostingMode=ProximityGhostingMode.None,wearMode=AutomobileWearMode.Normal}}};
                    if(SevenLapEditorRace)
                        scenario.raceConfigurations[0].wearCoefficients=new AutomobileWearCoefficients {
                            tireWear=1.5f,fuelUse=1.5f,vehicleDamage=1f,environmentDamage=1f};
                    else if(pitService)scenario.raceConfigurations[0].wearCoefficients=AutomobileWearCoefficients.One;
                    else HotlapConditions.Apply(ref scenario.raceConfigurations[0]);
                    if(benchmark.soloTyreHealth.HasValue)
                        scenario.raceConfigurations[0].wearCoefficients=new AutomobileWearCoefficients { tireWear=1f };
                    if(benchmark.followAi||benchmark.editorPlayerRace)
                        scenario.raceConfigurations[0].geometricSlipStreamCoefficient=benchmark.editorDrafting?1f:0f;
                    if(benchmark.raceSetup!=null)
                    {
                        var setup=benchmark.raceSetup.ToObject<RaceConfiguration>();
                        // Reproduce fuel-enabled laps recorded before the standalone torque correction.
                        FuelLoadPerformance.UseNativeBenchmarkModel=
                            (string)benchmark.raceSetup[FuelLoadPerformance.SetupField]==FuelLoadPerformance.NativeBenchmarkModel;
                        scenario.raceConfigurations[0].wearMode=setup.wearMode;
                        scenario.raceConfigurations[0].wearCoefficients=setup.wearCoefficients;
                        scenario.raceConfigurations[0].geometricSlipStreamCoefficient=setup.geometricSlipStreamCoefficient;
                        scenario.raceConfigurations[0].standingsSlipStreamCoefficient=setup.standingsSlipStreamCoefficient;
                    }
                    if(editorHostPrepared)
                    {
                        var team=LocalPlayerManager.States[0].RacingTeamID;
                        if(!RacingTeamConfigurationManager.TryGetPlayingConfig(team,out var config))return;
                        if(config.vehicleDescriptorID!=benchmark.vehicle)
                            throw new InvalidOperationException("The local host did not equip the editor test vehicle.");
                        state.ChooseRaceScenario(scenario,"Editor test");
                        // FinishVehicleSelect normally promotes the AI grid and copies the driver's vehicle.
                        AccessTools.Method(typeof(GameStateManager),"ServerMovePaddingConfigsToPlaying").Invoke(state,null);
                        benchmarkChosen=benchmarkReady=true;
                        Logger.LogInfo("Direct editor test: starting "+benchmark.track+" with "+benchmark.vehicle+" and "+benchmark.aiCount+" AI.");
                        GameFlowManager.SetGameFlow(new GameFlow{repeats=false,nodes=new List<GameFlowNode>{GameFlowNode.Race()}},0);
                        return;
                    }
                    GameFlowManager.SetGameFlow(new GameFlow{repeats=false,nodes=new List<GameFlowNode>{
                        GameFlowNode.SetRaceScenario(scenario),GameFlowNode.VehicleSelect(0,0),GameFlowNode.Race(),GameFlowNode.DesignRaceScenario(RaceScenarioDesignerType.Practice)}},0);
                    benchmarkChosen=true;return;
                }
                if(benchmarkChosen&&!benchmarkReady&&state.GameState==GameState.FrontEndVehicleSelect&&NetworkClient.ready)
                {
                    var panel=UnityEngine.Object.FindObjectOfType<VehicleSelectPanel>();if(panel==null||!panel.isActiveAndEnabled)return;
                    var team=LocalPlayerManager.States[0].RacingTeamID;
                    if(benchmarkVehicleChosenAt==0)
                    {RacingTeamConfigurationManager.ClientSetVehicleDescriptorId(team,CalcChecksum.ForString(benchmark.vehicle));benchmarkVehicleChosenAt=Time.realtimeSinceStartup;return;}
                    if(Time.realtimeSinceStartup-benchmarkVehicleChosenAt<1)return;
                    ConnectedClient.FindLocalClient().ClientReadyForRace(0,true);GameFlowManager.ForceFinishCurrentTimer();benchmarkReady=true;
                }
                var race=RaceManager.Instance;
                if(benchmark.OriginalGridCheck)
                {
                    if(benchmark.gridPlayerRace)
                    {
                        // Native Free Race owns player input, results, restarts and exit.
                        if(benchmarkReady)
                        {
                            Logger.LogInfo("Interactive original circuit Free Race ready. Handing over to the player.");
                            benchmark=null;
                        }
                        return;
                    }
                    if(benchmarkReady && state.GameState==GameState.FrontEndOffline)
                        throw new InvalidOperationException("original circuit returned to the menu before finishing the race.");
                    if(race!=null && benchmarkReady) CheckOriginalGrid(race);
                    return;
                }
                if(benchmark.aiStintStartingFuel.HasValue&&!benchmarkStintSeeded&&race!=null&&cars.Count==benchmark.aiCount)
                {
                    if(race.LocalStageId==RaceStageID.Racing)
                        throw new InvalidOperationException("The starting-fuel diagnostic missed the pre-green window.");
                    if(race.LocalStageId==RaceStageID.Countdown&&cars.Values.All(car=>car.Car.condition.isServer))
                    {
                        var car=cars.Values.Single();
                        float fuelBefore=car.Car.condition.Fuel;
                        car.Car.condition.Fuel=benchmark.aiStintStartingFuel.Value;
                        benchmarkStintSeeded=true;
                        File.WriteAllText(Path.Combine(benchmarkOutput,"starting-fuel.json"),JsonConvert.SerializeObject(new {
                            team=car.Car.cachedRacingTeamIDComponent.RacingTeamId.ToString(),requested=benchmark.aiStintStartingFuel,
                            fuelBefore,fuel=car.Car.condition.Fuel,tire=car.Car.condition.TireHealth,body=car.Car.condition.BodyHealth,stage=race.LocalStageId.ToString()}));
                    }
                }
                if(benchmark.aiCount==0||benchmark.aiPitTestStartingFuel.HasValue)
                {
                    CompleteInteractivePracticeSetup(state,race);
                    return;
                }
                if(race!=null&&benchmarkRaceAt>0&&race.LocalStageId==RaceStageID.PostRace)
                    throw new InvalidOperationException("Native race ended before every requested AI completed its laps; retained telemetry contains the partial result.");
                if(race==null||race.RacerData==null||cars.Count<benchmark.aiCount)return;
                if(benchmarkRaceAt==0)benchmarkRaceAt=Time.realtimeSinceStartup;
                var active=cars.Values.Where(c=>c.Car!=null).ToArray();
                if(benchmark.mantraPlayerTest&&!mantraPlayerTestReady&&race.LocalStageId==RaceStageID.Racing
                    &&active.Length==benchmark.aiCount&&active.All(c=>c.MantraSoloLine!=null))
                {
                    File.WriteAllText(Path.Combine(benchmarkOutput,"mantra-player-test-ready.json"),JsonConvert.SerializeObject(new {
                        requestId=benchmark.requestId,track=benchmark.track,vehicle=benchmark.vehicle,aiCount=active.Length,
                        benchmark.laps,normalControls=true,telemetryEnabled=TelemetryEnabled,
                        playerFinishGraceSeconds=MantraPlayerFinishGraceSeconds,utc=DateTime.UtcNow
                    }));
                    mantraPlayerTestReady=true;
                }
                if(benchmark.followAi)UpdateBenchmarkCamera(race,active);
                if(DirectEditorTest && !editorGridSignalled && (race.LocalStageId==RaceStageID.Countdown || race.LocalStageId==RaceStageID.Racing)
                    && (!benchmark.followAi || spectatorViews.Count==System.Math.Min(4,benchmark.aiCount)))
                {
                    editorGridSignalled=true;
                    StartCoroutine(SignalRenderedEditorGrid());
                }
                if(benchmark.editorGhost!=null && (benchmark.editorPlayerRace || spectatorViews.Count>0))
                    UpdateEditorGhost(race,benchmark.editorPlayerRace?active.FirstOrDefault():spectatorViews[0].Racer);
                if(benchmark.trafficTest&&active.Any(c=>(c.TrafficLaneMask&5)==0))
                    throw new InvalidOperationException("Traffic test requires a native-validated passing route for every requested vehicle.");
                bool finished=active.Length==benchmark.aiCount&&active.All(c=>race.RacerData.IsFinished(c.Car.cachedRacingTeamIDComponent.RacingTeamId));
                bool? playerFinished=benchmark.editorPlayerRace?(bool?)PlayerFinishedBenchmark(race):null;
                float? secondsSinceAiFinish=null;
                bool playerGraceExpired=false;
                if(benchmark.mantraPlayerTest)
                {
                    if(!ReferenceEquals(race,mantraAiFinishRace)||!finished)
                    {
                        mantraAiFinishRace=race;
                        mantraAiFinishedAt=null;
                    }
                    if(finished)
                    {
                        float now=Time.realtimeSinceStartup;
                        if(!mantraAiFinishedAt.HasValue)mantraAiFinishedAt=now;
                        float elapsed=now-mantraAiFinishedAt.Value;
                        secondsSinceAiFinish=elapsed;
                        playerFinished=PlayerFinishedBenchmark(race);
                        playerGraceExpired=playerFinished==false&&elapsed>=MantraPlayerFinishGraceSeconds;
                    }
                }
                if(finished&&(benchmark.mantraPlayerTest?playerFinished==true||playerGraceExpired:benchmark.editorPlayerRace?playerFinished==true:!protectDriver))
                {
                    if(benchmark.followAi)
                    {
                        if(spectatorViews.Count!=System.Math.Min(4,benchmark.aiCount) || spectatorViews.Any(v=>v.Frames==0))
                            throw new InvalidOperationException("One or more spectator views never displayed their selected AI car.");
                        foreach(var view in spectatorViews)
                        {
                            var team=view.Racer.Car.cachedRacingTeamIDComponent.RacingTeamId;
                            if(race.RacerData.AllLapTimes.Count(lap=>lap.racingTeamID==team)!=benchmark.laps)
                                throw new InvalidOperationException("A spectator car did not record all "+benchmark.laps+" native laps.");
                        }
                    }
                    foreach(var car in active)car.Sample();
                    WriteBenchmark("completed",null,playerFinished,secondsSinceAiFinish);
                    benchmarkCompleted=true;benchmarkDoneAt=Time.realtimeSinceStartup;
                    // Keep the completed race alive until Application.Quit.
                    // Aborting RaceFinalizing tears down native HUD providers
                    // before their next Update and is not a valid test teardown.
                    if(playerGraceExpired)Application.Quit(0);
                }
            }
            catch(Exception error)
            {WriteBenchmark("failed",error.ToString());benchmark=null;Logger.LogError(error);Application.Quit(2);}
        }

        private void CompleteInteractivePracticeSetup(GameStateManager state,RaceManager race)
        {
            if(race==null||race.RacerData==null||!state.ActiveRaceConfiguration.HasValue
                ||(race.LocalStageId!=RaceStageID.RaceOpening&&race.LocalStageId!=RaceStageID.Countdown&&race.LocalStageId!=RaceStageID.Racing))return;
            var team=LocalPlayerManager.States[0].RacingTeamID;
            var car=UnityEngine.Object.FindObjectsOfType<AutomobilePipeline>().SingleOrDefault(
                vehicle=>vehicle.cachedRacingTeamIDComponent!=null&&vehicle.cachedRacingTeamIDComponent.RacingTeamId.Equals(team));
            if(car==null)return;
            var vehicleName=car.GetComponent<VehicleDescriptorComponent>().VehicleDescriptor.name;
            var configuration=state.ActiveRaceConfiguration.Value;
            var startFuel=benchmark.aiPitTestStartingFuel;
            bool pitService=benchmark.soloPitService||startFuel.HasValue;
            var expectedWear=pitService?AutomobileWearCoefficients.One:AutomobileWearCoefficients.Zero;
            if(benchmark.soloTyreHealth.HasValue)expectedWear=new AutomobileWearCoefficients { tireWear=1f };
            if(cars.Count<benchmark.aiCount)return;
            if(vehicleName!=benchmark.vehicle||cars.Count!=benchmark.aiCount||configuration.wearMode!=AutomobileWearMode.Normal
                ||configuration.wearCoefficients!=expectedWear
                ||configuration.raceEndConditionConfig.type!=RaceEndConditionType.LapRace
                ||configuration.raceEndConditionConfig.parameter!=benchmark.laps)
                throw new InvalidOperationException("The native Practice car, laps, or wear settings differ from the request.");
            var pits=PitManager.Instance;
            bool pitCrewReady=pits!=null&&pits.PitCrewsByRacingTeamID.TryGetValue(team,out var crew)&&crew!=null;
            if(pitService&&!pitCrewReady)return;
            if(benchmark.soloTyreHealth.HasValue)
            {
                if(race.LocalStageId==RaceStageID.Racing)
                    throw new InvalidOperationException("Missed pre-start tyre setup.");
                if(race.LocalStageId!=RaceStageID.Countdown || !car.condition.isServer)return;
                car.condition.TireHealth=benchmark.soloTyreHealth.Value;
                if(Mathf.Abs(car.condition.TireHealth-benchmark.soloTyreHealth.Value)>.0001f)
                    throw new InvalidOperationException("Tyre health was not applied.");
            }
            if(startFuel.HasValue)
            {
                if(cars.Keys.Any(ai=>!ai.condition.isServer||!pits.PitCrewsByRacingTeamID.TryGetValue(
                    ai.cachedRacingTeamIDComponent.RacingTeamId,out var aiCrew)||aiCrew==null))return;
                if(cars.Keys.Any(ai=>ai.GetComponent<VehicleDescriptorComponent>().VehicleDescriptor.name!=benchmark.vehicle))
                    throw new InvalidOperationException("The AI pit test did not spawn the selected vehicle for every rival.");
                pitTestRace=race;
                pitTestPending.Clear();
                foreach(var ai in cars.Keys)
                {
                    ai.condition.Fuel=startFuel.Value;
                    pitTestPending.Add(ai);
                }
            }
            File.WriteAllText(Path.Combine(benchmarkOutput,"practice-start.json"),JsonConvert.SerializeObject(new {
                status="ready",requestId=benchmark.requestId,track=benchmark.track,vehicle=vehicleName,laps=benchmark.laps,
                wear=configuration.wearCoefficients,aiCount=benchmark.aiCount,pitCrewReady,telemetryEnabled=TelemetryEnabled,
                humanStartingTyre=car.condition.TireHealth,bodyHealth=car.condition.BodyHealth,startStage=race.LocalStageId.ToString(),
                humanStartingFuel=car.condition.Fuel,aiStartingFuel=cars.Keys.Select(ai=>ai.condition.Fuel).ToArray()
            },Formatting.Indented));
            // The native race owns the finish and post-race screens from here.
            benchmark=null;
        }

        private void WriteBenchmark(string status,string error,bool? playerFinished=null,float? secondsSinceAiFinish=null)
        {
            FlushAiTelemetry();
            var race=RaceManager.Instance;var progress=RacerProgressManager.Instance;
            var result=new{status,error,request=benchmark,runtimeVersion=RuntimeBuild.Version,utc=DateTime.UtcNow,telemetryEnabled=TelemetryEnabled,
                activePositionPylonUpdaters=UnityEngine.Object.FindObjectsOfType<PackageRacePositionPylon>().Count(p=>p.enabled),
                humanInput=benchmark.stationaryHuman?"explicit stationary-human obstacle test":"normal player controls enabled",
                ghost=benchmark.editorGhost==null?null:new{ghostLaps,ghostFrames,ghostMeshes,ghostLayer,ghostDeltaFrames,subTickFrames=ghostSubTickFrames+(ghostMotion?.SubTickFrames??0),ghostStatus,benchmark.editorGhost.sha256,benchmark.editorGhost.seconds},
                camera=benchmark.followAi?new{team=spectatorViews.FirstOrDefault()?.Team,observedFrames=spectatorViews.FirstOrDefault()?.Frames??0,
                    views=spectatorViews.Select(v=>new{team=v.Team,name=v.Name,observedFrames=v.Frames,
                        rect=new[]{v.Output.rect.x,v.Output.rect.y,v.Output.rect.width,v.Output.rect.height}}).ToArray()}:null,
                benchmarkHumanInputSeconds=benchmark.AuditDriving?humanLearning?.BenchmarkInputSeconds:null,
                playerLaps=benchmark.editorPlayerRace && race?.RacerData!=null && LocalPlayerManager.States?.Length>0 && LocalPlayerManager.States[0]!=null
                    ?race.RacerData.AllLapTimes.Where(l=>l.racingTeamID==LocalPlayerManager.States[0].RacingTeamID).Select(l=>new{lap=l.lap,seconds=l.lapTime,penalty=l.timePenalty}).ToArray():null,
                playerFinish=playerFinished.HasValue?new{
                    finished=playerFinished.Value,graceExpired=!playerFinished.Value,
                    graceSeconds=MantraPlayerFinishGraceSeconds,secondsSinceAiFinish
                }:null,
                tyreMarks=PackageTyreMarks.BenchmarkSummary(),
                execution=new{priorVSync=benchmarkPriorVSync,priorFrameRate=benchmarkPriorFrameRate,
                    vSync=QualitySettings.vSyncCount,targetFrameRate=Application.targetFrameRate,runInBackground=Application.runInBackground,
                    timeScale=Time.timeScale,fixedDeltaTime=Time.fixedDeltaTime,renderedFrames=Time.frameCount},
                wallSeconds=Time.realtimeSinceStartup-benchmarkStarted,raceWallSeconds=benchmarkRaceAt==0?0:Time.realtimeSinceStartup-benchmarkRaceAt,
                stage=race==null?null:race.LocalStageId.ToString(),
                cars=cars.Values.Where(c=>c.Car!=null).Select(c=>{var team=c.Car.cachedRacingTeamIDComponent.RacingTeamId;int i=progress==null?-1:progress.racingTeamIds.IndexOf(team);return new{
                    team=team.ToString(),vehicle=c.Car.GetComponent<VehicleDescriptorComponent>().VehicleDescriptor.name,
                    humanReferenceSha256=c.HumanReference==null?null:c.HumanReference.Sha256,
                    recordedBaseSeconds=c.RecordedBaseSeconds,
                    manualPointCount=c.ManualPointCount,manualLineRejection=c.ManualLineRejection,
                    humanMainLineSha256=c.LearnedMainLine==null?null:c.LearnedMainLine.Sha256,
                    finished=race!=null&&race.RacerData.IsFinished(team),checkpoint=i<0?-1:progress.lastCheckpoints[i],
                    laps=race==null?null:race.RacerData.AllLapTimes.Where(l=>l.racingTeamID==team).Select(l=>new{lap=l.lap,seconds=l.lapTime,penalty=l.timePenalty}).ToArray(),
                    force=c.Car.aiInput.ForceMultiplier,estimatedLapSeconds=c.Plan.EstimatedLapSeconds};}).ToArray(),
                limitation="Native AI-driven laps; human inputs are neutralized only for an explicit stationaryHuman request. Contacts are reported separately; human-limit pace and Internet behavior need separate calibration."};
            File.WriteAllText(Path.Combine(benchmarkOutput,"ai-benchmark.json"),JsonConvert.SerializeObject(result,Formatting.Indented));
            if(status=="completed"&&Environment.GetEnvironmentVariable("CSE_CAPTURE_BENCHMARK_TYRE_MARKS")=="1")
            {
                try { PackageTyreMarks.CaptureBenchmarkTexture(Path.Combine(benchmarkOutput,"tyre-mark-texture.png")); }
                catch(Exception captureError) { Logger.LogWarning("Tyre-mark capture failed: "+captureError.Message); }
            }
            try{AiRuntimeProfile.Save(benchmarkOutput);}catch(Exception profileError){Logger.LogWarning("AI timing report failed: "+profileError.Message);}
        }

        private bool PrepareFreeRaceBenchmark(GameStateManager state)
        {
            var designer=UnityEngine.Object.FindObjectOfType<NormalRaceScenarioDesigner>();
            if(designer==null||!designer.isActiveAndEnabled)return false;
            var loading=AccessTools.Field(typeof(NormalRaceScenarioDesigner),"isLoading");
            if((bool)loading.GetValue(designer))return false;
            var track=designer.availableTracks.SingleOrDefault(t=>t!=null&&t.name==benchmark.track);
            if(track==null)throw new InvalidOperationException("The exported circuit is missing from native Free Race selection.");
            if(!designer.availableTracks.Any(t=>t!=null&&!t.name.StartsWith("cse.",StringComparison.Ordinal)))
                throw new InvalidOperationException("Native stock circuits must remain available alongside custom Free Race circuits.");
            ValidatedTrackPackage package;
            if(!benchmark.OriginalGridCheck&&!CatalogueExperimentPlugin.TryGetLocalPackage(benchmark.track,out package))return false;
            if(CatalogueExperimentPlugin.GetRaceCapacity(benchmark.track)<benchmark.aiCount+1)throw new InvalidOperationException("Free Race benchmark exceeds grid capacity.");
            var vehicle=VehicleDescriptors.All.Single(v=>v.name==benchmark.vehicle);
            var config=NormalRaceScenarioConfiguration.Defaults;
            config.numRaces=1;config.numRacersToPadTo=benchmark.aiCount+1;
            config.vehicleClassTagId=vehicle.tags.Single(t=>t.name.StartsWith("class-",StringComparison.Ordinal)).name;
            config.aiDifficultyTagPattern=DifficultyPattern(benchmark.level);
            config.aiCopiesHumanVehicleChoice=true;config.qualifierMode=QualifierMode.NoQualifiers;
            config.raceEndInfo=new EndInfo{mode=EndMode.Laps,laps=benchmark.laps};
            config.wearCoefficients=benchmark.OriginalGridCheck?AutomobileWearCoefficients.One:AutomobileWearCoefficients.Zero;
            config.raceGhostingMode=ProximityGhostingMode.None;
            designer.configuration=config;
            AccessTools.Method(typeof(NormalRaceScenarioDesigner),"CreateAndBindTrackChoosers").Invoke(designer,null);
            var panels=(TrackAndRouteSelectionPanel[])AccessTools.Field(typeof(NormalRaceScenarioDesigner),"trackAndRouteSelectionPanels").GetValue(designer);
            panels[0].SetAvailableTracks(TrackPathVisiblityContext.FreePlay,designer.availableTracks,track,benchmark.gridPath);
            if (benchmark.OriginalGridCheck)
            {
                // Use the native designer result and the car already selected on the
                // local host. The hidden test desktop cannot drive a vehicle picker.
                var driver=LocalPlayerManager.States[0].RacingTeamID;
                if (!RacingTeamConfigurationManager.TryGetPlayingConfig(driver,out var playing)) return false;
                if (playing.vehicleDescriptorID!=benchmark.vehicle)
                    throw new InvalidOperationException("The local host did not equip the original grid test car.");
                state.ChooseRaceScenario(designer.CreateRaceScenario(),"Original grid test");
                AccessTools.Method(typeof(GameStateManager),"ServerMovePaddingConfigsToPlaying").Invoke(state,null);
                benchmarkReady=true;
                GameFlowManager.SetGameFlow(new GameFlow{repeats=false,nodes=new List<GameFlowNode>{GameFlowNode.Race()}},0);
            }
            else AccessTools.Method(typeof(NormalRaceScenarioDesigner),"OnPlayerActivateFinalTrackSelectionAdvanceButton")
                .Invoke(designer,new object[]{panels[0].advanceButton,1});
            var scenario=state.ChosenRaceScenario;
            string scenarioJson=JsonUtility.ToJson(scenario);
            File.WriteAllText(Path.Combine(benchmarkOutput,"free-race-designer.json"),JsonConvert.SerializeObject(new {
                source="native NormalRaceScenarioDesigner.CreateRaceScenario",
                tracks=designer.availableTracks.Where(t=>t!=null).Select(t=>t.name).ToArray(),
                scenario=Newtonsoft.Json.Linq.JObject.Parse(scenarioJson),scenarioUnchanged=true
            },Formatting.Indented));
            // Continue the real Free Play tournament at its native car-selection
            // node, without replacing the event list, scoring or race flow.
            return true;
        }
    }
}
