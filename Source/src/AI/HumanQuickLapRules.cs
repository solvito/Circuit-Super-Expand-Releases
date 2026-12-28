using System;
using System.Collections.Generic;
using System.Linq;

namespace CircuitSuperExpand.AI
{
    [Serializable] public sealed class HumanDrivingSample
    {
        public float seconds,routeTime,speed,forwardSpeed,throttle,brake,steer;
        public float appliedThrottle,appliedBrake,appliedSteer,fuel,tireHealth,bodyHealth;
        public float[] position,forward;
        public int checkpoint;
        public bool onTrack=true;
    }
    [Serializable] public sealed class HumanDrivingContact
    {
        public float seconds;
        public string kind;
    }
    [Serializable] public sealed class HumanDrivingLap
    {
        public string id,runId,utc,track,vehicle,contentSha256,layoutSha256,handlingSha256,setup,runtimeVersion;
        public int pathIndex,lap;
        public float seconds,penalty;
        public bool complete;
        public string interruption;
        public float[] origin;
        public List<HumanDrivingContact> contacts=new List<HumanDrivingContact>();
        public List<HumanDrivingSample> samples=new List<HumanDrivingSample>();
    }
    public static class HumanQuickLapRules
    {
        public const float QuickLapRatio=1.07f;
        public static bool IsContact(string reason)
        {return reason=="car contact"||reason=="barrier or obstacle contact";}
        public static void RecordIncident(HumanDrivingLap lap,string reason,float seconds)
        {
            if(lap==null)return;
            // Contact is useful racing evidence. Qualify its actual pace and
            // input continuity instead of discarding the lap on collision.
            // In particular, contact must not overwrite an earlier recovery.
            if(IsContact(reason))lap.contacts.Add(new HumanDrivingContact{seconds=seconds,kind=reason});
            else lap.interruption=reason;
        }
        public static string Rejection(HumanDrivingLap lap,HumanDrivingLap best)
        {
            if(lap==null||!lap.complete)return "incomplete lap";
            if(!string.IsNullOrEmpty(lap.interruption)&&!IsContact(lap.interruption))return lap.interruption;
            if(float.IsNaN(lap.seconds)||float.IsInfinity(lap.seconds)||lap.seconds<10||lap.seconds>600)return "invalid lap time";
            if(lap.penalty>0)return "native lap penalty";
            if(lap.samples==null||lap.samples.Count<100)return "insufficient input samples";
            if(lap.samples[0].seconds>.25f||lap.samples[lap.samples.Count-1].seconds<lap.seconds-.3f)return "partial input coverage";
            float stopped=0,slowdown=0,offTrack=0;
            var reference=new Dictionary<int,float>();
            if(best!=null&&best.samples!=null)
                foreach(var s in best.samples)
                {int bin=(int)(s.routeTime*100);float v;reference.TryGetValue(bin,out v);reference[bin]=Math.Max(v,s.speed);}
            for(int i=1;i<lap.samples.Count;i++)
            {
                var s=lap.samples[i];float dt=s.seconds-lap.samples[i-1].seconds;
                if(float.IsNaN(s.speed)||float.IsInfinity(s.speed)||s.speed<0||float.IsNaN(s.routeTime)||float.IsInfinity(s.routeTime)
                    ||s.routeTime<0||s.routeTime>1||float.IsNaN(s.throttle)||s.throttle<0||s.throttle>1
                    ||float.IsNaN(s.brake)||s.brake<0||s.brake>1||float.IsNaN(s.steer)||s.steer< -1||s.steer>1)return "invalid input sample";
                if(float.IsNaN(dt)||float.IsInfinity(dt)||dt<=0||dt>.25f)return "input recording gap";
                stopped=s.speed<2?stopped+dt:0;
                if(stopped>.75f)return "stop or very low speed";
                offTrack=s.onTrack?0:offTrack+dt;
                if(offTrack>.5f)return "sustained off-track running";
                float speed;
                bool slow=reference.TryGetValue((int)(s.routeTime*100),out speed)&&speed>10&&s.speed<speed*.55f;
                slowdown=slow?slowdown+dt:0;
                if(slowdown>1)return "sustained slowdown relative to quick reference";
            }
            if(best!=null&&lap.seconds>best.seconds*QuickLapRatio)return "slower than quick-lap window";
            return null;
        }
    }
}
