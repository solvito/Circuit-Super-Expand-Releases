using System;
using System.IO;
using System.Linq;
using CircuitSuperstars;
using Newtonsoft.Json;
using UnityEngine;
using Timer=System.Diagnostics.Stopwatch;

namespace CircuitSuperExpand.AI
{
    internal enum AiWorkStage { Traffic,ControlPreparation,ControlTotal,HumanPace,ForwardSweep,AiSamples,HumanRecording,Pylon,Contacts,Benchmark,Serialization,StraightCorridor,TrafficSnapshot,TrafficDecisions,HumanLapFinish }

    // Opt-in aggregate timing. Hot paths use timestamps, fixed arrays and value
    // scopes only. Serialize once after the race; never emit per-decision logs.
    internal static class AiRuntimeProfile
    {
        private static readonly bool Enabled=Environment.GetEnvironmentVariable("CSE_PROFILE_AI")=="1"
            &&Environment.GetEnvironmentVariable("CSE_TELEMETRY_DISABLED")!="1";
        private sealed class Cost {internal long calls,ticks,maximum;}
        private static readonly int stageCount=Enum.GetValues(typeof(AiWorkStage)).Length;
        private static readonly Cost[] costs=Enumerable.Range(0,stageCount).Select(i=>new Cost()).ToArray();
        private static readonly long[] frameTicks=new long[stageCount];
        private static readonly int[] frameCalls=new int[stageCount];
        private static readonly Frame[] largestWork=new Frame[16],longestIntervals=new Frame[16];
        private static int frame=-1,frames,maxCars,frameGc;
        private static long frameStart,firstStamp,lastStamp,totalWork;
        private static float frameSeconds,frameGameTime;
        private struct Frame
        {
            public int frame,gcCollections,controlCalls,trafficCalls;
            public float realtime,gameTime;
            public double observedIntervalMs,profiledWorkMs,trafficMs,controlMs,controlPreparationMs,humanPaceMs,
                forwardSweepMs,aiSampleMs,humanRecordingMs,pylonMs,contactMs,benchmarkMs,straightCorridorMs,trafficSnapshotMs,trafficDecisionsMs,humanLapFinishMs;
        }
        internal struct Scope:IDisposable
        {
            private readonly AiWorkStage stage;
            private readonly long start;
            internal Scope(AiWorkStage kind,long stamp){stage=kind;start=stamp;}
            public void Dispose(){End(stage,start);}
        }
        internal static Scope Measure(AiWorkStage stage){return new Scope(stage,Begin());}
        internal static long Begin()
        {
            if(!Enabled)return 0;
            var race=RaceManager.Instance;
            if(race==null||(race.LocalStageId!=RaceStageID.Racing&&race.LocalStageId!=RaceStageID.RaceFinalizing))return 0;
            long now=Timer.GetTimestamp();RollFrame(now);return now;
        }
        internal static void End(AiWorkStage stage,long start)
        {
            if(start==0)return;
            long elapsed=Math.Max(0,Timer.GetTimestamp()-start);int i=(int)stage;
            var cost=costs[i];cost.calls++;cost.ticks+=elapsed;cost.maximum=Math.Max(cost.maximum,elapsed);
            frameTicks[i]+=elapsed;frameCalls[i]++;
        }
        internal static void ObserveFrame(int cars)
        {if(!Enabled)return;maxCars=Math.Max(maxCars,cars);Begin();}
        private static double Ms(long ticks){return ticks*1000.0/Timer.Frequency;}
        private static void RollFrame(long now)
        {
            if(frame==Time.frameCount)return;
            if(frame>=0)FinishFrame(now);
            frame=Time.frameCount;frameStart=now;frameSeconds=Time.realtimeSinceStartup;frameGameTime=Time.time;
            frameGc=GC.CollectionCount(0);if(firstStamp==0)firstStamp=now;
            Array.Clear(frameTicks,0,frameTicks.Length);Array.Clear(frameCalls,0,frameCalls.Length);
        }
        private static void FinishFrame(long now)
        {
            // Preparation, learned pace, sweeps and serialization are nested
            // diagnostic stages. Exclude them from the combined work total.
            long work=frameTicks[(int)AiWorkStage.Traffic]+frameTicks[(int)AiWorkStage.ControlTotal]
                +frameTicks[(int)AiWorkStage.AiSamples]+frameTicks[(int)AiWorkStage.HumanRecording]
                +frameTicks[(int)AiWorkStage.Pylon]+frameTicks[(int)AiWorkStage.Contacts]+frameTicks[(int)AiWorkStage.Benchmark];
            var sample=new Frame{frame=frame,realtime=frameSeconds,gameTime=frameGameTime,
                observedIntervalMs=Ms(now-frameStart),profiledWorkMs=Ms(work),gcCollections=GC.CollectionCount(0)-frameGc,
                controlCalls=frameCalls[(int)AiWorkStage.ControlTotal],trafficCalls=frameCalls[(int)AiWorkStage.Traffic],
                trafficMs=Ms(frameTicks[0]),controlPreparationMs=Ms(frameTicks[1]),controlMs=Ms(frameTicks[2]),
                humanPaceMs=Ms(frameTicks[3]),forwardSweepMs=Ms(frameTicks[4]),aiSampleMs=Ms(frameTicks[5]),
                humanRecordingMs=Ms(frameTicks[6]),pylonMs=Ms(frameTicks[7]),contactMs=Ms(frameTicks[8]),benchmarkMs=Ms(frameTicks[9]),straightCorridorMs=Ms(frameTicks[11]),
                trafficSnapshotMs=Ms(frameTicks[12]),trafficDecisionsMs=Ms(frameTicks[13]),humanLapFinishMs=Ms(frameTicks[14])};
            Keep(largestWork,sample,true);Keep(longestIntervals,sample,false);
            frames++;totalWork+=work;lastStamp=now;
        }
        private static void Keep(Frame[] rows,Frame value,bool byWork)
        {
            double score=byWork?value.profiledWorkMs:value.observedIntervalMs;
            for(int i=0;i<rows.Length;i++)
                if(score>(byWork?rows[i].profiledWorkMs:rows[i].observedIntervalMs))
                {for(int j=rows.Length-1;j>i;j--)rows[j]=rows[j-1];rows[i]=value;break;}
        }
        internal static void Save(string directory)
        {
            if(!Enabled)return;
            if(frame>=0){FinishFrame(Timer.GetTimestamp());frame=-1;}
            var report=new{schemaVersion=1,maxCars,frames,elapsedSeconds=(lastStamp-firstStamp)/(double)Timer.Frequency,
                averageProfiledWorkMs=frames==0?0:Ms(totalWork)/frames,
                stages=costs.Select((c,i)=>new{stage=((AiWorkStage)i).ToString(),calls=c.calls,totalMs=Ms(c.ticks),
                    meanMs=c.calls==0?0:Ms(c.ticks)/c.calls,maxMs=Ms(c.maximum)}).ToArray(),
                largestWorkFrames=largestWork.Where(f=>f.observedIntervalMs>0).ToArray(),
                longestObservedFrames=longestIntervals.Where(f=>f.observedIntervalMs>0).ToArray(),
                scope="Aggregate main-thread timing during racing only. ControlTotal includes native PID and our hooks. Nested stages must not be added twice. Frame intervals are between first owned observations, not GPU/presentation timings. GC counts indicate coincidence, not attribution. Fixed arrays on hot paths; one final serialization."};
            File.WriteAllText(Path.Combine(directory,"ai-performance.json"),JsonConvert.SerializeObject(report,Formatting.Indented));
        }
    }
}
