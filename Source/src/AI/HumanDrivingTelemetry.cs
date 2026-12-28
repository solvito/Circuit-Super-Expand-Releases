using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using CircuitSuperExpand.RuntimeIntegration;
using CircuitSuperExpand.TrackFormat;
using CircuitSuperstars;
using Mirror;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace CircuitSuperExpand.AI
{
    // Observes actual local inputs and never drives the human. Qualified laps
    // can supply the user-requested, frozen full-throttle corner reference.
    internal sealed class HumanDrivingTelemetry
    {
        internal static string ActiveHandlingIdentity()
        {
            string file=Environment.GetEnvironmentVariable("CSE_STANDALONE_CONTEXT");
            if(WindowsTestGuard.VerifiedStandaloneEvidenceDirectory==null || string.IsNullOrEmpty(file))return null;
            try { return (string)JObject.Parse(File.ReadAllText(file))["handlingSha256"]??"vanilla"; }
            catch(IOException) { return null; }
            catch(UnauthorizedAccessException) { return null; }
            catch(JsonException) { return null; }
        }
        internal static string SetupKey(RaceConfiguration config)
        {
            var setup = new { config.wearMode, config.wearCoefficients, config.geometricSlipStreamCoefficient, config.standingsSlipStreamCoefficient };
            if (config.wearCoefficients.fuelUse <= 0f || FuelLoadPerformance.UseNativeBenchmarkModel)
                return JsonConvert.SerializeObject(setup);

            // Keep older fuel-enabled laps available for route geometry, while
            // requiring a current-model lap for a matched pace comparison.
            var withFuelLoad = JObject.FromObject(setup);
            withFuelLoad[FuelLoadPerformance.SetupField] = FuelLoadPerformance.SetupModel;
            return withFuelLoad.ToString(Formatting.None);
        }
        internal static SharedVehicleAiPreset LoadSharedVehiclePreset(string vehicle,ValidatedTrackPackage package,bool explicitBenchmark,VehicleAiSetup manual)
        {
            string track=package.Manifest.trackId;
            if(explicitBenchmark||!SharedVehicleAiPreset.Supports(vehicle,track)||!WindowsTestGuard.IsVerifiedOfflineTest)return null;
            var context=JObject.Parse(File.ReadAllText(Environment.GetEnvironmentVariable("CSE_STANDALONE_CONTEXT")));
            return SharedVehicleAiPreset.SelectForRace(vehicle,(string)context["handlingSha256"]??"vanilla",false,track,
                package.Manifest.contentSha256,GameStateManager.Instance.ActiveTrackPathIndex,package.LayoutSha256,manual);
        }
        internal static HumanCornerPace LoadPublishedRoute(ValidatedTrackPackage package,string vehicle)
        {
            if(!WindowsTestGuard.IsVerifiedOfflineTest)return null;
            var context=JObject.Parse(File.ReadAllText(Environment.GetEnvironmentVariable("CSE_STANDALONE_CONTEXT")));
            return PublishedCircuitAiProfile.SelectRoute(package.Manifest.trackId,package.Manifest.contentSha256,
                GameStateManager.Instance.ActiveTrackPathIndex,vehicle,(string)context["handlingSha256"]??"vanilla",package.LayoutSha256);
        }
        internal static PublishedCircuitAiProfile LoadPublishedProfile(ValidatedTrackPackage package,AutomobilePipeline automobile,Action<string> log,bool? useFallbacks=null)
        {
            // The caller has already required server authority, a real AI team
            // and active validated custom geometry. This also covers the private
            // dedicated server, which has no local human recording directory.
            if(!WindowsTestGuard.IsVerifiedOfflineTest)return null;
            var context=JObject.Parse(File.ReadAllText(Environment.GetEnvironmentVariable("CSE_STANDALONE_CONTEXT")));
            var state=GameStateManager.Instance;
            string car=automobile.GetComponent<VehicleDescriptorComponent>().VehicleDescriptor.name;
            var profile=PublishedCircuitAiProfile.SelectForRace(package.Manifest.trackId,package.Manifest.contentSha256,
                state.ActiveTrackPathIndex,car,(string)context["handlingSha256"]??"vanilla",SetupKey(state.ActiveRaceConfiguration.Value),package.LayoutSha256,useFallbacks);
            if(profile!=null)log("Published circuit AI active: "+package.Manifest.trackId+"; vehicle="+car
                +"; tested run="+profile.Provenance.sourceRun+"; learned layout matched="+(profile.Reference!=null)
                +"; matched human pace="+profile.PaceSetupMatched+"; "+profile.Provenance.status);
            else log("No matching published AI setup for "+package.Manifest.trackId+" / "+car+"; using authored circuit settings.");
            return profile;
        }
        internal static HumanCornerPace LoadCornerReference(ValidatedTrackPackage package,AutomobilePipeline automobile,Action<string> log,
            string referenceSha256=null,bool useFallbacks=false,bool editorTest=false,bool useHostRecording=false)
        {
            try
            {
                if(!WindowsTestGuard.IsVerifiedOfflineTest)return null;
                var context=JObject.Parse(File.ReadAllText(Environment.GetEnvironmentVariable("CSE_STANDALONE_CONTEXT")));
                string mode=(string)context["mode"],instance=(string)context["instanceId"];
                bool hostArchive=(mode=="private-server"&&instance=="live-server"&&useHostRecording)
                    ||(mode=="local"&&instance==NativeCircuitAiPlugin.EditorBenchmarkInstance&&editorTest);
                if(mode!="local"&&!hostArchive)return null;
                var state=GameStateManager.Instance;string car=automobile.GetComponent<VehicleDescriptorComponent>().VehicleDescriptor.name;
                string handling=(string)context["handlingSha256"]??"vanilla",setup=SetupKey(state.ActiveRaceConfiguration.Value);
                var archiveOwner=Directory.GetParent((string)context["profileDirectory"]).Parent;
                if(hostArchive&&archiveOwner.Name==instance&&archiveOwner.Parent.Name=="instances")
                    archiveOwner=archiveOwner.Parent.Parent;
                string root=Path.Combine(archiveOwner.FullName,"human-telemetry");
                HumanCornerPace selected=null;var alternatives=new List<HumanCornerPace>();
                foreach(var entry in HumanReferenceArchive.Files(root,state.ActiveTrackDescriptorID,state.ActiveTrackPathIndex,car,package.Manifest.contentSha256,package.LayoutSha256,handling,setup))
                {
                    byte[] bytes=File.ReadAllBytes(entry.Path);
                    var lap=JsonConvert.DeserializeObject<HumanDrivingLap>(Encoding.UTF8.GetString(bytes));
                    if(lap.track!=state.ActiveTrackDescriptorID||lap.pathIndex!=state.ActiveTrackPathIndex||lap.vehicle!=car
                        ||!TrackLayoutIdentity.Compatible(lap.track,package.Manifest.contentSha256,package.LayoutSha256,lap.contentSha256,lap.layoutSha256)||lap.handlingSha256!=handling||lap.setup!=setup
                        ||HumanQuickLapRules.Rejection(lap,null)!=null)continue;
                    string hash;using(var sha=SHA256.Create())hash=BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-","").ToLowerInvariant();
                    // A benchmark may freeze an earlier qualified lap. It
                    // still has to pass every identity and qualification check.
                    bool requested=referenceSha256==null?selected==null:string.Equals(hash,referenceSha256,StringComparison.OrdinalIgnoreCase);
                    if(!requested&&(!useFallbacks||alternatives.Count>=4))continue;
                    var pace=new HumanCornerPace(lap,hash);
                    if(requested)selected=pace;
                    else if(useFallbacks)alternatives.Add(pace);
                    if(selected!=null&&!useFallbacks)return selected;
                }
                if(selected!=null){if(useFallbacks)selected.SetQualifiedFallbacks(alternatives);return selected;}
            }
            catch(Exception error){log("Human corner reference unavailable; retaining circuit plan: "+error.Message);}
            if(referenceSha256!=null)throw new InvalidOperationException("Requested human reference is not a qualified matching lap.");
            return null;
        }
        internal static HumanCornerPace LoadBenchmarkRouteReference(string path,string expectedHash,ValidatedTrackPackage package,AutomobilePipeline automobile)
        {
            var context=JObject.Parse(File.ReadAllText(Environment.GetEnvironmentVariable("CSE_STANDALONE_CONTEXT")));
            string car=automobile.GetComponent<VehicleDescriptorComponent>().VehicleDescriptor.name;
            return ReadBenchmarkGeometry(path,expectedHash,package,car,(string)context["handlingSha256"]??"vanilla",false);
        }
        internal static HumanCornerPace ReadBenchmarkGeometry(string path,string expectedHash,ValidatedTrackPackage package,
            string sourceVehicle,string sourceHandling,bool requireMatchingLayout)
        {
            byte[] bytes=File.ReadAllBytes(path);
            string hash;
            using(var sha=SHA256.Create())hash=BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-","").ToLowerInvariant();
            if(!string.Equals(hash,expectedHash,StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Learned route reference bytes differ from the benchmark request.");
            var lap=JsonConvert.DeserializeObject<HumanDrivingLap>(Encoding.UTF8.GetString(bytes));
            if(lap==null||lap.track!=package.Manifest.trackId||lap.pathIndex!=GameStateManager.Instance.ActiveTrackPathIndex
                ||lap.vehicle!=sourceVehicle||lap.handlingSha256!=sourceHandling
                ||requireMatchingLayout&&!TrackLayoutIdentity.Compatible(lap.track,package.Manifest.contentSha256,package.LayoutSha256,lap.contentSha256,lap.layoutSha256)
                ||HumanQuickLapRules.Rejection(lap,null)!=null)
                throw new InvalidOperationException("Learned route reference must be a qualified lap for this circuit, path, car and handling.");
            // This explicit import supplies geometry only. The caller builds and
            // verifies the current main, passing and defensive routes from it.
            return new HumanCornerPace(lap,hash);
        }
        internal static bool IsConquestPaceGuideCompatible(HumanCornerPace reference,string vehicle)
        {
            if(!WindowsTestGuard.IsVerifiedOfflineTest||reference==null||vehicle!="prototype-conquest"
                ||reference.SourceVehicle!=vehicle)return false;
            var context=JObject.Parse(File.ReadAllText(Environment.GetEnvironmentVariable("CSE_STANDALONE_CONTEXT")));
            return reference.SourceHandling==((string)context["handlingSha256"]??"vanilla");
        }
        private readonly Action<string> log;
        private AutomobilePipeline car;
        private RacingTeamID team;
        private HumanLapContactObserver contacts;
        private HumanDrivingLap lap,best;
        private string root,runId,handling,folder,identity;
        private JArray index;
        private float next,lastRealtime,lastGameTime;
        private bool initialized,failed;
        private readonly LapArchiveQueue archives=new LapArchiveQueue();
        private readonly HumanMotionActivity activity=new HumanMotionActivity();
        private bool? reportedAway;
        private float lastBenchmarkInput=-100,benchmarkInputSeconds;
        internal float BenchmarkInputSeconds=>benchmarkInputSeconds;
        internal bool ProtectBenchmarkDriver
        {
            get
            {
                var race=RaceManager.Instance;
                return benchmarkInputSeconds>=.15f&&Time.unscaledTime-lastBenchmarkInput<30
                    &&(race==null||race.RacerData==null||!race.RacerData.IsFinished(team));
            }
        }
        internal HumanDrivingTelemetry(Action<string> log){this.log=log;}
        internal void FlushArchives(){archives.Dispose();}
        internal void Incident(RacingTeamID id,string reason)
        {
            if(car==null||id!=team||lap==null)return;
            float seconds=lap.samples.Count==0?0:lap.samples[lap.samples.Count-1].seconds+Mathf.Max(0,Time.time-lastGameTime);
            HumanQuickLapRules.RecordIncident(lap,reason,seconds);
        }
        internal void Tick(bool enabled,bool neutralBenchmark,bool observeBenchmark=false)
        {
            if(failed)return;
            try {archives.ObserveCompleted();Capture(enabled,neutralBenchmark,observeBenchmark);}catch(Exception error)
            {failed=true;log("Human telemetry paused after an IO/observation error: "+error.Message);}
        }
        private void Capture(bool enabled,bool neutralBenchmark,bool observeBenchmark)
        {
            if(!enabled||neutralBenchmark||!WindowsTestGuard.IsVerifiedOfflineTest){Clear();return;}
            var connection=ClientConnectionManager.Instance;var race=RaceManager.Instance;var state=GameStateManager.Instance;
            if(connection==null||connection.ConnectionState!=ClientConnectionState.LocalHost||!NetworkServer.active||race==null||race.RacerData==null
                ||state==null||(race.LocalStageId!=RaceStageID.Racing&&race.LocalStageId!=RaceStageID.RaceFinalizing)){Clear();return;}
            if(!initialized)
            {
                var context=JObject.Parse(File.ReadAllText(Environment.GetEnvironmentVariable("CSE_STANDALONE_CONTEXT")));
                var provider=WindowsTestGuard.VerifiedStandaloneProvider;
                string workerArchive=provider==null?null:(string)provider.GetProperty("SharedAiHumanTelemetryDirectory")?.GetValue(null,null);
                root=workerArchive??Path.Combine(Directory.GetParent((string)context["profileDirectory"]).Parent.FullName,"human-telemetry");
                runId=(string)context["runId"];handling=(string)context["handlingSha256"]??"vanilla";initialized=true;
            }
            if(car==null)
            {
                lap=null;
                var configs=RacingTeamConfigurationManager.GatherPlayingConfigsById();
                if(configs.Count(entry=>!entry.Value.isAITeam)!=1)return;
                foreach(var pair in RacingTeamIDComponent.AutomobileRegistry)
                {
                    RacingTeamConfiguration config;var candidate=pair.Value;
                    if(candidate==null||!configs.TryGetValue(pair.Key,out config)||config.isAITeam||candidate.playerInput==null
                        ||candidate.playerInput.CPI==null||candidate.playerInput.CPI.InputSource!=RacerInputSource.LocalPlayer1)continue;
                    car=candidate;team=pair.Key;contacts=car.gameObject.AddComponent<HumanLapContactObserver>();
                    contacts.Incident=reason=>Incident(team,reason);
                    log("Human telemetry active: single player, local driver inputs at 20 Hz; quick laps only. "+root);break;
                }
                if(car==null)return;
            }
            var progress=RacerProgressManager.Instance;int pi=progress==null?-1:progress.racingTeamIds.IndexOf(team);
            RacerLapDatum datum;if(pi<0||!race.RacerData.LapData.TryGetValue(team,out datum))return;
            if(lap==null&&race.RacerData.IsFinished(team))return;
            if(lap==null||lap.lap!=datum.currentLapNumber)
            {
                if(lap!=null)Finish(race);
                if(race.RacerData.IsFinished(team)){lap=null;return;}
                Begin(state,datum);
            }
            if(lap==null)return;
            if(car.aiInput.mode==AutomobileAIInput.AIMode.Drive||car.playerInput.usePIDAISteer||car.playerInput.usePIDAIThrottle
                ||car.playerInput.ServerInputOverride.HasValue)lap.interruption="AI assistance or input override";
            if(Time.timeScale<.99f||Time.timeScale>1.01f)lap.interruption="pause or altered time scale";
            if(PitManager.Instance!=null&&PitManager.Instance.IsRacerInPitLane(team))lap.interruption="pit lap";
            if(Time.unscaledTime<next)return;
            float now=Time.time;
            if(lastRealtime>0&&(Time.unscaledTime-lastRealtime>.25f||Mathf.Abs((Time.unscaledTime-lastRealtime)-(now-lastGameTime))>.15f))lap.interruption="pause or input recording gap";
            lastRealtime=Time.unscaledTime;lastGameTime=now;
            next=next==0?Time.unscaledTime+.05f:Mathf.Max(next+.05f,Time.unscaledTime+.001f);
            if(lap.samples.Count>=12000){lap.interruption="lap exceeds recording bound";return;}
            var input=car.playerInput.PlayerInputs;var p=car.cachedRigidbody.position;var velocity=car.cachedRigidbody.velocity;var f=car.cachedTransform.forward;
            if(observeBenchmark&&lap.interruption!="AI assistance or input override"&&
                (input.throttle.AsFloat>.15f||velocity.sqrMagnitude>1&&
                    (input.brake.AsFloat>.15f||Mathf.Abs(input.steer.AsFloat)>.15f)))
            {
                lastBenchmarkInput=Time.unscaledTime;
                benchmarkInputSeconds+=.05f;
            }
            if(Time.timeScale>=.99f&&Time.timeScale<=1.01f)
            {
                activity.Observe(Time.unscaledTime,p.x,p.z);
                if(reportedAway!=activity.Away)
                {
                    string activityFolder=Path.Combine(root,"activity");Directory.CreateDirectory(activityFolder);
                    Atomic(Path.Combine(activityFolder,runId+".json"),JsonConvert.SerializeObject(new{
                        schemaVersion=1,runId,utc=DateTime.UtcNow.ToString("o"),track=lap.track,
                        state=activity.Away?"away":"active",stationarySeconds=activity.StationarySeconds,
                        thresholdSeconds=30,scope="Observed local-car movement; controls unchanged; not a human pace reference."}));
                    reportedAway=activity.Away;
                    log(activity.Away?"Human car stationary for 30 seconds; away from desk inferred, controls remain enabled.":"Human car activity observed; controls remain enabled.");
                }
                if(activity.Away)lap.interruption="human stationary for at least 30 seconds";
            }
            else {activity.Reset();reportedAway=null;}
            if(car.playerInput.Respawn)lap.interruption="recovery input";
            RaycastHit hit;bool onTrack=true;
            if(Physics.Raycast(p+Vector3.up*2,Vector3.down,out hit,10,RacingSystemsConfig.Instance.wheelRaycastLayerMask,QueryTriggerInteraction.Ignore))
            {
                var surface=hit.collider.GetComponent<DrivingSurfaceMaterialComponent>();
                if(surface!=null&&surface.surfaceMaterialDescriptor!=null&&surface.surfaceMaterialDescriptor.name.IndexOf("grass",StringComparison.OrdinalIgnoreCase)>=0)
                    onTrack=false;
            }
            lap.samples.Add(new HumanDrivingSample{seconds=Mathf.Max(0,race.TimeSinceRaceStart-datum.lapTimeStart),routeTime=progress.timesOnProgressPath[pi].time,
                speed=velocity.magnitude,forwardSpeed=Vector3.Dot(velocity,f),throttle=input.throttle.AsFloat,brake=input.brake.AsFloat,steer=input.steer.AsFloat,
                appliedThrottle=car.playerInput.Throttle,appliedBrake=car.playerInput.Brake,appliedSteer=car.playerInput.Steer,
                position=new[]{p.x,p.y,p.z},forward=new[]{f.x,f.z},checkpoint=progress.lastCheckpoints[pi],
                onTrack=onTrack,
                fuel=car.condition.Fuel,tireHealth=car.condition.TireHealth,bodyHealth=car.condition.BodyHealth});
            if(race.RacerData.IsFinished(team)){Finish(race);lap=null;}
        }
        private void Begin(GameStateManager state,RacerLapDatum datum)
        {
            var descriptor=car.GetComponent<VehicleDescriptorComponent>().VehicleDescriptor;
            ValidatedTrackPackage package;ProofSceneGeometry geometry;
            bool custom=CatalogueExperimentPlugin.TryGetActiveAiGeometry(out package,out geometry);
            string content=custom?package.Manifest.contentSha256:PackageRules.AssemblySha256;
            string layout=custom?package.LayoutSha256:null;
            var config=state.ActiveRaceConfiguration.Value;
            string setup=SetupKey(config);
            string digest=HumanReferenceArchive.Identity(state.ActiveTrackDescriptorID,state.ActiveTrackPathIndex,descriptor.name,layout==null?content:"layout-v1:"+layout,handling,setup);
            if(identity!=digest)
            {
                // Finish writes for the old identity before loading another reference index.
                archives.Flush();
                identity=digest;folder=Path.Combine(root,digest);Directory.CreateDirectory(folder);
                string path=Path.Combine(folder,"index.json");index=File.Exists(path)?(JArray)JObject.Parse(File.ReadAllText(path))["laps"]:new JArray();best=null;
                var row=index.Where(r=>(string)r["status"]=="quick").OrderBy(r=>(float)r["seconds"]).FirstOrDefault();
                if(row!=null)best=JsonConvert.DeserializeObject<HumanDrivingLap>(File.ReadAllText(Path.Combine(folder,(string)row["id"]+".json")));
                // A newer layout-based folder can contain a slower qualified
                // lap than an older byte-keyed folder. Keep the fastest across
                // both so the quick-lap window cannot drift between runs.
                if(custom)
                    foreach(var file in HumanReferenceArchive.Files(root,state.ActiveTrackDescriptorID,state.ActiveTrackPathIndex,descriptor.name,content,layout,handling,setup))
                    {
                        if(best!=null&&file.Seconds>=best.seconds)break;
                        var previous=JsonConvert.DeserializeObject<HumanDrivingLap>(File.ReadAllText(file.Path));
                        if(previous.track==state.ActiveTrackDescriptorID&&previous.pathIndex==state.ActiveTrackPathIndex&&previous.vehicle==descriptor.name
                            &&previous.handlingSha256==handling&&previous.setup==setup&&TrackLayoutIdentity.Compatible(previous.track,content,layout,previous.contentSha256,previous.layoutSha256)
                            &&HumanQuickLapRules.Rejection(previous,null)==null){best=previous;break;}
                    }
            }
            lap=new HumanDrivingLap{id=Guid.NewGuid().ToString("N"),runId=runId,utc=DateTime.UtcNow.ToString("o"),track=state.ActiveTrackDescriptorID,
                pathIndex=state.ActiveTrackPathIndex,vehicle=descriptor.name,contentSha256=content,layoutSha256=layout,handlingSha256=handling,setup=setup,runtimeVersion=RuntimeBuild.Version,
                origin=custom?new[]{geometry.WorldOrigin.x,geometry.WorldOrigin.y,geometry.WorldOrigin.z}:new float[3],
                lap=datum.currentLapNumber,complete=datum.lapTimeStart>=0&&RaceManager.Instance.TimeSinceRaceStart-datum.lapTimeStart<=.25f};
            lastRealtime=0;next=0;
        }
        private void Finish(RaceManager race)
        {
            using(AiRuntimeProfile.Measure(AiWorkStage.HumanLapFinish))FinishCore(race);
        }
        private void FinishCore(RaceManager race)
        {
            var timing=race.RacerData.AllLapTimes.Where(t=>t.racingTeamID==team&&t.lap==lap.lap).ToArray();
            if(timing.Length!=1){lap.complete=false;lap.seconds=0;}else{lap.seconds=timing[0].lapTime;lap.penalty=timing[0].timePenalty;}
            var completedLap = lap;
            lap = null;
            archives.Enqueue(() => ArchiveCompletedLap(completedLap));
        }

        // The ordered archive worker owns the index and best reference between identity changes.
        private void ArchiveCompletedLap(HumanDrivingLap lap)
        {
            string reason=HumanQuickLapRules.Rejection(lap,best);
            if(reason==null)
            {
                Atomic(Path.Combine(folder,lap.id+".json"),JsonConvert.SerializeObject(lap));
                if(best==null||lap.seconds<best.seconds)best=lap;
                index.Add(JObject.FromObject(new{id=lap.id,seconds=lap.seconds,status="quick",runId=runId,contactCount=lap.contacts.Count}));
                foreach(var row in index.Where(r=>(string)r["status"]=="quick"&&(float)r["seconds"]>best.seconds*HumanQuickLapRules.QuickLapRatio))
                {row["status"]="excluded";row["reason"]="quick reference improved";}
                log("Human quick lap retained: "+lap.track+" / "+lap.vehicle+" / "+lap.seconds.ToString("0.000")+" s.");
            }
            else
            {
                // Retain diagnostic inputs separately from the learning index.
                // Rejected laps never become pace references; this lets us
                // inspect the actual reason/segments instead of losing them.
                string excluded=Path.Combine(root,"excluded",runId);
                Directory.CreateDirectory(excluded);
                Atomic(Path.Combine(excluded,lap.id+".json"),JsonConvert.SerializeObject(new{status="excluded",reason,identity,lap}));
            }
            File.AppendAllText(Path.Combine(root,"lap-decisions.jsonl"),JsonConvert.SerializeObject(new{utc=DateTime.UtcNow.ToString("o"),runId,identity,
                lap=lap.lap,lap.seconds,status=reason==null?"quick":"excluded",reason,contactCount=lap.contacts.Count})+Environment.NewLine);
            Atomic(Path.Combine(folder,"index.json"),JsonConvert.SerializeObject(new{schemaVersion=1,identity,lap.track,lap.vehicle,lap.contentSha256,lap.layoutSha256,
                lap.handlingSha256,lap.setup,quickLapRatio=HumanQuickLapRules.QuickLapRatio,bestLapSeconds=best==null?0:best.seconds,laps=index}));
        }
        private static void Atomic(string path,string value)
        {string temporary=path+".tmp";File.WriteAllText(temporary,value);if(File.Exists(path))File.Replace(temporary,path,null);else File.Move(temporary,path);}
        private void Clear()
        {if(contacts!=null)UnityEngine.Object.Destroy(contacts);contacts=null;car=null;lap=null;lastRealtime=0;activity.Reset();reportedAway=null;}
    }
    internal sealed class HumanLapContactObserver : MonoBehaviour
    {
        internal Action<string> Incident;
        private void OnCollisionEnter(Collision collision)
        {
            if(collision.relativeVelocity.magnitude<2)return;
            bool vehicle=collision.collider.GetComponentInParent<AutomobilePipeline>()!=null;
            if(vehicle||collision.contacts.Any(p=>Mathf.Abs(p.normal.y)<.5f))Incident?.Invoke(vehicle?"car contact":"barrier or obstacle contact");
        }
    }
}
