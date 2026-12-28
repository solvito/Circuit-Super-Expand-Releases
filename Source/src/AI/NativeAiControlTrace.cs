using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using BepInEx;
using CircuitSuperExpand.RuntimeIntegration;
using CircuitSuperstars;
using HarmonyLib;
using Newtonsoft.Json;
using UnityEngine;

namespace CircuitSuperExpand.AI
{
    // Read-only observations. Serialization and file I/O run in Update/teardown,
    // never in the native calculation, radar, manager or consumed-input hooks.
    internal sealed class NativeAiControlTrace : IDisposable
    {
        internal struct Record
        {
            public string kind,team;
            public long sequence,controlSequence;
            public int stage,lap,moduleToken,carInstance;
            public float realtime,gameTime,physicsTime,dt,timeScale;
            public bool finished,isHuman,isStop,overridePids,applicationFocused;
            public float x,y,z,vx,vy,vz,forwardX,forwardZ;
            public float targetX,targetZ,targetForwardX,targetForwardZ;
            public float debugTargetX,debugTargetZ,debugAngleX,debugAngleZ;
            public float previousError,error,kP,kD,pTerm,dTerm,predictedClamped;
            public float steer,throttle,brake,maximumSpeed,nativeTargetSpeed;
            public bool reversingBefore,reversingAfter,parkedBefore,parkedAfter;
            public float reverseSignBefore,reverseSignAfter,blockedBefore,blockedAfter,reverseBlockedBefore,reverseBlockedAfter;
            public int radarCalls,blockedCalls;
            public float radarSteerOffset,radarThrottleOffset;
            public bool blockedResult,serverOverrideBefore,serverOverrideAfter,fullyServerControlled;
            public int aiMode,steerData,throttleData,brakeData;
        }
        internal sealed class Invocation
        {
            internal AutomobilePipeline Car;
            internal NativeAiKnowledgeCar Knowledge;
            internal string Team;
            internal int CarInstance,ModuleToken;
            internal object Module;
            internal bool Armed;
            internal long LastControlSequence;
            internal Record Value;
        }

        private static readonly Type PidType=typeof(RacerAiManager).Assembly.GetType("CircuitSuperstars.PidAiControlModule",true);
        private readonly FieldInfo pid=Field("steerRacePID",null),lastError;
        private readonly FieldInfo reversing=Field("reversing",typeof(bool)),reverseSign=Field("reversingSign",typeof(float));
        private readonly FieldInfo parked=Field("parkedPoorly",typeof(bool)),blocked=Field("blockedTimer",typeof(float)),reverseBlocked=Field("reverseBlockedTimer",typeof(float));
        private readonly FieldInfo debugTarget=Field("debugSteerTarget",typeof(Vector2)),debugAngle=Field("debugSteerAngle",typeof(Vector2));
        private readonly FieldInfo nativeTarget=Field("lastFrameTargetSpeed",typeof(float));
        private readonly Dictionary<AutomobilePipeline,Invocation> cars=new Dictionary<AutomobilePipeline,Invocation>();
        private readonly Dictionary<AutomobilePlayerInput,Invocation> players=new Dictionary<AutomobilePlayerInput,Invocation>();
        private readonly ControlTraceBuffer<Record> queue=new ControlTraceBuffer<Record>(4096);
        private readonly RaceManager race;
        private readonly string path;
        private readonly object header;
        private readonly int[] gcBefore;
        private readonly long heapBefore;
        private Invocation active;
        private StreamWriter writer;
        private long sequence,completedSequence,hookCalls,hookTicks,hookMaxTicks,controlBegins,controlEnds,controlAborts,playerBegins,playerEnds,playerAborts;
        private int nextModuleToken;
        private float flushAt;
        private long fileBytes,fileLimitDropped;
        private long drainCalls,drainTicks,drainMaxTicks,flushCalls,flushTicks,flushMaxTicks;
        private const long MaximumFileBytes=128L*1024*1024;
        private bool managerActive,closed;

        internal NativeAiControlTrace(string runId,ValidatedTrackPackage package,NativeAiKnowledgeCar[] ai,AutomobilePipeline[] humans)
        {
            race=RaceManager.Instance;
            lastError=AccessTools.Field(pid.FieldType,"lastError");
            if(lastError==null || lastError.FieldType!=typeof(float)) throw new InvalidOperationException("Native steering PID error field differs.");
            foreach(var k in ai) Add(k.Car,k);
            foreach(var car in humans) Add(car,null);
            path=Path.Combine(Paths.GameRootPath,"BepInEx","ai-control-trace",runId+".jsonl");
            gcBefore=new[]{GC.CollectionCount(0),GC.CollectionCount(1),GC.CollectionCount(2)};
            heapBefore=GC.GetTotalMemory(false);
            header=new {kind="control-trace-registration",schemaVersion=2,utc=DateTime.UtcNow,runId,
                runtimeVersion=RuntimeBuild.Version,track=package.Manifest.trackId,contentSha256=package.Manifest.contentSha256,
                gameBuild=package.Manifest.gameBuild,gameAssemblySha256=package.Manifest.gameAssemblySha256,
                capacity=queue.Capacity,drainMaximumPerUpdate=512,maximumFileBytes=MaximumFileBytes,
                stageValues=Enum.GetValues(typeof(RaceStageID)).Cast<RaceStageID>().ToDictionary(s=>((int)s).ToString(),s=>s.ToString()),
                cars=cars.Values.Select(s=>new {team=s.Team,carInstance=s.CarInstance,isHuman=s.Knowledge==null,
                    ownedControlInstance=s.Knowledge==null ? 0 : s.Knowledge.Control.GetInstanceID()}).ToArray(),
                limits=new[]{"Observation only; no gain/control/physics/progress writes.",
                    "Sequence counts manager calls. Consumed input must also match physicsTime; stale/duplicate observations are not silently paired.",
                    "Zero fields may be inapplicable to a record kind. Actual module error comes from native state after its one normal steering calculation.",
                    "P/D reconstruction is diagnostic; radar/noise/reverse/blocked/parking can affect final controls.",
                    "Reflection boxes native value fields. GC/heap deltas cover whole recorder lifetime including native game and serialization; not isolated hook allocation.",
                    "Hook elapsed timing includes instrumentation overhead; no zero-cost claim.",
                    "Update drain elapsed includes initialization,serialization,writes and periodic flush. Flush timing is nested within drain;do not add it twice.",
                    "Focus is Unity Application.isFocused at each observation,not an OS input-source attribution."}};
        }
        private void Add(AutomobilePipeline car,NativeAiKnowledgeCar knowledge)
        {
            if(car==null || car.playerInput==null) throw new InvalidOperationException("Missing trace car/input.");
            var s=new Invocation {Car=car,Knowledge=knowledge,Team=car.cachedRacingTeamIDComponent.RacingTeamId.ToString(),CarInstance=car.GetInstanceID()};
            cars.Add(car,s); players.Add(car.playerInput,s);
        }
        private static FieldInfo Field(string name,Type expected)
        {
            var f=AccessTools.Field(PidType,name);
            if(f==null || expected!=null && f.FieldType!=expected) throw new InvalidOperationException("Native trace field differs: "+name);
            return f;
        }
        private float Error(object module) {return (float)lastError.GetValue(pid.GetValue(module));}
        private static bool Finite(float x) {return !float.IsNaN(x) && !float.IsInfinity(x);}
        private void Cost(long start)
        {long elapsed=Stopwatch.GetTimestamp()-start;hookCalls++;hookTicks+=elapsed;if(elapsed>hookMaxTicks) hookMaxTicks=elapsed;}
        private Record Snapshot(Invocation s,string kind)
        {
            var p=s.Car.cachedRigidbody.position;var v=s.Car.cachedRigidbody.velocity;
            var team=s.Car.cachedRacingTeamIDComponent.RacingTeamId;
            return new Record {kind=kind,team=s.Team,carInstance=s.CarInstance,isHuman=s.Knowledge==null,
                sequence=sequence,controlSequence=s.LastControlSequence,moduleToken=s.ModuleToken,
                realtime=Time.realtimeSinceStartup,gameTime=Time.time,physicsTime=Time.fixedTime,
                timeScale=Time.timeScale,applicationFocused=Application.isFocused,
                stage=(int)race.LocalStageId,lap=race.RacerData.LapData[team].currentLapNumber,finished=race.RacerData.IsFinished(team),
                x=p.x,y=p.y,z=p.z,vx=v.x,vy=v.y,vz=v.z};
        }
        internal Invocation Begin(object module,NativeAiKnowledgeCar knowledge,RacerAiManager manager,int index,float dt)
        {
            long start=Stopwatch.GetTimestamp();
            try
            {
                if(closed || !managerActive || active!=null || !Finite(dt) || dt<=0) throw new InvalidOperationException("Trace calculation sequence/timestep differs.");
                Invocation s;
                if(!cars.TryGetValue(knowledge.Car,out s) || !ReferenceEquals(s.Knowledge,knowledge)) throw new InvalidOperationException("Trace owned car differs.");
                if(!ReferenceEquals(s.Module,module)) {s.Module=module;s.ModuleToken=++nextModuleToken;}
                var target=manager.GetDriveTarget(index);var vectors=manager.GetAutomobileVectors2d(index);
                var gains=target.isStop ? s.Car.aiSettings.steerParkPIDProperties : knowledge.Control.overridePIDs ? knowledge.Control.steerOverridePID : s.Car.aiSettings.steerRacePIDProperties;
                var r=Snapshot(s,"control");r.dt=dt;r.isStop=target.isStop;r.overridePids=knowledge.Control.overridePIDs;
                r.previousError=Error(module);r.kP=gains.kP;r.kD=gains.kD;
                r.forwardX=vectors.forward.x;r.forwardZ=vectors.forward.y;
                r.targetX=target.targetSteerPosition.x;r.targetZ=target.targetSteerPosition.y;
                r.targetForwardX=target.targetSteerForward.x;r.targetForwardZ=target.targetSteerForward.y;
                r.reversingBefore=(bool)reversing.GetValue(module);r.reverseSignBefore=(float)reverseSign.GetValue(module);
                r.parkedBefore=(bool)parked.GetValue(module);r.blockedBefore=(float)blocked.GetValue(module);r.reverseBlockedBefore=(float)reverseBlocked.GetValue(module);
                r.maximumSpeed=knowledge.Control.targetSpeed;s.Value=r;s.Armed=true;active=s;controlBegins++;return s;
            }
            finally {Cost(start);}
        }
        internal void End(object module,Invocation s,RacerAiManager.ControlValues controls)
        {
            long start=Stopwatch.GetTimestamp();
            try
            {
                if(!ReferenceEquals(active,s) || !s.Armed || !ReferenceEquals(s.Module,module)) throw new InvalidOperationException("Unmatched native control postfix.");
                var r=s.Value;r.error=Error(module);
                if(!Finite(r.error) || !Finite(r.previousError) || !Finite(r.kP) || !Finite(r.kD)) throw new InvalidOperationException("Nonfinite native PID observation.");
                r.pTerm=r.error*r.kP;r.dTerm=(r.error-r.previousError)/r.dt*r.kD;r.predictedClamped=Mathf.Clamp(r.pTerm+r.dTerm,-1,1);
                r.steer=controls.steer;r.throttle=controls.throttle;r.brake=controls.brake;
                r.reversingAfter=(bool)reversing.GetValue(module);r.reverseSignAfter=(float)reverseSign.GetValue(module);
                r.parkedAfter=(bool)parked.GetValue(module);r.blockedAfter=(float)blocked.GetValue(module);r.reverseBlockedAfter=(float)reverseBlocked.GetValue(module);
                var target=(Vector2)debugTarget.GetValue(module);var angle=(Vector2)debugAngle.GetValue(module);
                r.debugTargetX=target.x;r.debugTargetZ=target.y;r.debugAngleX=angle.x;r.debugAngleZ=angle.y;
                r.nativeTargetSpeed=(float)nativeTarget.GetValue(module);r.controlSequence=sequence;
                queue.TryAdd(r);s.LastControlSequence=sequence;controlEnds++;
            }
            finally {s.Armed=false;if(ReferenceEquals(active,s)) active=null;Cost(start);}
        }
        internal void Abort(Invocation s)
        {
            if(s==null || !s.Armed) return;
            s.Armed=false;if(ReferenceEquals(active,s)) active=null;controlAborts++;
        }
        internal void Radar(object module,float throttleOffset,float steerOffset)
        {
            if(active==null || !ReferenceEquals(active.Module,module)) return;
            long start=Stopwatch.GetTimestamp();
            try {active.Value.radarCalls++;active.Value.radarThrottleOffset=throttleOffset;active.Value.radarSteerOffset=steerOffset;}
            finally {Cost(start);}
        }
        internal void Blocked(object module,bool result)
        {
            if(active==null || !ReferenceEquals(active.Module,module)) return;
            long start=Stopwatch.GetTimestamp();
            try {active.Value.blockedCalls++;active.Value.blockedResult=result;}
            finally {Cost(start);}
        }
        internal void BeginManager()
        {
            long start=Stopwatch.GetTimestamp();
            try
            {
                if(closed || managerActive || active!=null) throw new InvalidOperationException("Nested/closed trace manager sequence.");
                sequence++;managerActive=true;
            }
            finally {Cost(start);}
        }
        internal void EndManager(RacerAiManager manager)
        {
            long start=Stopwatch.GetTimestamp();
            try
            {
                if(!managerActive || active!=null) throw new InvalidOperationException("Incomplete control invocation at manager end.");
                foreach(var s in cars.Values)
                {
                    if(s.Knowledge==null || s.Car==null) continue;
                    int index=manager.IndexOfAi(s.Knowledge.Team);if(index<0) throw new InvalidOperationException("Owned AI missing at trace manager end.");
                    var r=Snapshot(s,"manager");var controls=manager.GetControlValues(index);var input=s.Car.aiInput.Inputs;
                    r.steer=controls.steer;r.throttle=controls.throttle;r.brake=controls.brake;
                    r.steerData=input.steer.data;r.throttleData=input.throttle.data;r.brakeData=input.brake.data;
                    r.aiMode=(int)s.Car.aiInput.mode;queue.TryAdd(r);
                }
                completedSequence=sequence;
            }
            finally {managerActive=false;Cost(start);}
        }
        internal bool PlayerBegin(AutomobilePlayerInput input)
        {
            Invocation s;
            if(closed || race==null || !players.TryGetValue(input,out s) || s.Car==null) return false;
            long start=Stopwatch.GetTimestamp();
            try {playerBegins++;return input.ServerInputOverride.HasValue;}
            finally {Cost(start);}
        }
        internal void PlayerEnd(AutomobilePlayerInput player,AutomobileAIInput aiInput,bool serverBefore,bool fullyControlled)
        {
            Invocation s;if(closed || race==null || !players.TryGetValue(player,out s) || s.Car==null) return;
            long start=Stopwatch.GetTimestamp();
            try
            {
                if(!ReferenceEquals(s.Car.aiInput,aiInput)) throw new InvalidOperationException("Consumed input component differs from traced car.");
                var r=Snapshot(s,s.Knowledge==null ? "human-input" : "consumed");var input=player.GetActiveInputs();
                r.sequence=completedSequence;r.steer=player.Steer;r.throttle=player.Throttle;r.brake=player.Brake;
                r.steerData=input.steer.data;r.throttleData=input.throttle.data;r.brakeData=input.brake.data;
                r.serverOverrideBefore=serverBefore;r.serverOverrideAfter=player.ServerInputOverride.HasValue;
                r.fullyServerControlled=fullyControlled;r.aiMode=(int)aiInput.mode;queue.TryAdd(r);playerEnds++;
            }
            finally {Cost(start);}
        }
        internal void PlayerAbort(AutomobilePlayerInput player)
        {if(players.ContainsKey(player)) playerAborts++;}
        private void EnsureWriter()
        {
            if(writer!=null) return;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            writer=new StreamWriter(new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.Read),new UTF8Encoding(false),65536);
            string line=JsonConvert.SerializeObject(header);writer.WriteLine(line);fileBytes=Encoding.UTF8.GetByteCount(line)+Environment.NewLine.Length;
        }
        private void Write(Record record)
        {
            string line=JsonConvert.SerializeObject(record);
            int bytes=Encoding.UTF8.GetByteCount(line)+Environment.NewLine.Length;
            if(fileBytes+bytes>MaximumFileBytes-16384) {fileLimitDropped++;return;}
            writer.WriteLine(line);fileBytes+=bytes;
        }
        internal void Drain()
        {
            if(closed) return;
            long start=Stopwatch.GetTimestamp();
            try
            {
                EnsureWriter();Record r;
                for(int i=0;i<512 && queue.TryTake(out r);i++) Write(r);
                if(Time.unscaledTime>=flushAt) {FlushMeasured();flushAt=Time.unscaledTime+1;}
            }
            finally
            {
                long elapsed=Stopwatch.GetTimestamp()-start;drainCalls++;drainTicks+=elapsed;
                if(elapsed>drainMaxTicks) drainMaxTicks=elapsed;
            }
        }
        private void FlushMeasured()
        {
            long start=Stopwatch.GetTimestamp();
            try {writer.Flush();}
            finally
            {
                long elapsed=Stopwatch.GetTimestamp()-start;flushCalls++;flushTicks+=elapsed;
                if(elapsed>flushMaxTicks) flushMaxTicks=elapsed;
            }
        }
        public void Dispose()
        {
            if(closed) return;
            long teardownStart=Stopwatch.GetTimestamp(),beforeRemoved=queue.Removed;
            EnsureWriter();Record r;
            while(queue.TryTake(out r)) Write(r);
            FlushMeasured();
            long teardownTicks=Stopwatch.GetTimestamp()-teardownStart;
            writer.WriteLine(JsonConvert.SerializeObject(new {kind="control-trace-summary",utc=DateTime.UtcNow,
                queue.Capacity,queue.HighWater,queue.Added,queue.Removed,queue.Dropped,remaining=queue.Count,
                managerSequences=sequence,completedManagerSequences=completedSequence,managerActive,fileLimitDropped,maximumFileBytes=MaximumFileBytes,
                controlBegins,controlEnds,controlAborts,playerBegins,playerEnds,playerAborts,armed=active!=null,
                hookCalls,hookMeanMs=hookCalls==0 ? 0 : hookTicks*1000.0/Stopwatch.Frequency/hookCalls,
                hookMaxMs=hookMaxTicks*1000.0/Stopwatch.Frequency,
                drainCalls,drainMeanMs=drainCalls==0 ? 0 : drainTicks*1000.0/Stopwatch.Frequency/drainCalls,
                drainMaxMs=drainMaxTicks*1000.0/Stopwatch.Frequency,
                flushCalls,flushMeanMs=flushCalls==0 ? 0 : flushTicks*1000.0/Stopwatch.Frequency/flushCalls,
                flushMaxMs=flushMaxTicks*1000.0/Stopwatch.Frequency,
                teardownDrainRows=queue.Removed-beforeRemoved,teardownDrainMs=teardownTicks*1000.0/Stopwatch.Frequency,
                timingLimit="Elapsed includes scheduling. Flush is nested in drain/teardown. Summary serialization/final close,Harmony dispatch and native bodies are not isolated here.",
                gcCollections=new[]{GC.CollectionCount(0)-gcBefore[0],GC.CollectionCount(1)-gcBefore[1],GC.CollectionCount(2)-gcBefore[2]},
                heapDelta=GC.GetTotalMemory(false)-heapBefore,
                allocationLimit="GC/heap cover whole lifetime,not isolated hook allocation;reflection boxes native structs."}));
            writer.Dispose();writer=null;closed=true;
        }
    }
}
