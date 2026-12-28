using System;

namespace CircuitSuperExpand.TrackFormat
{
    // Explicit grouping within the existing ID contract. Ordinary IDs remain
    // independent; no new serialized fields or automatic track migrations.
    public static class PenaltyContactRules
    {
        public static bool TryGroup(string id,out string group)
        {
            group=null;if(id==null||!id.StartsWith("penalty-group-",StringComparison.Ordinal))return false;
            int split=id.IndexOf("--",StringComparison.Ordinal);
            if(split<=14||split+2>=id.Length||id.Length>64)return false;
            string member=id.Substring(split+2);
            if(!member.StartsWith("area-",StringComparison.Ordinal)&&!member.StartsWith("post-",StringComparison.Ordinal))return false;
            for(int i=14;i<split;i++){char c=id[i];if(!((c>='a'&&c<='z')||(c>='0'&&c<='9')||c=='-'))return false;}
            group=id.Substring(0,split);return true;
        }
        public static bool UsesGroups(TrackData data)
        {
            string group;if(data==null)return false;
            if(data.raceFeatures!=null&&data.raceFeatures.cutZones!=null)foreach(var z in data.raceFeatures.cutZones)if(z!=null&&TryGroup(z.id,out group))return true;
            if(data.features!=null&&data.features.objects!=null)foreach(var o in data.features.objects)if(o!=null&&o.kind=="limit-post"&&TryGroup(o.id,out group))return true;
            return false;
        }
    }

    // One native award per logical cut excursion. A physics-tick batch takes
    // the explicit strongest area/post values; post-only contact stays 2 s.
    public sealed class PenaltyContactBatch
    {
        public bool Awarded {get;private set;}
        public bool Pending {get;private set;}
        public float Slowdown {get;private set;}
        public float LapPenalty {get;private set;}
        private float cleanSeconds;
        public void Queue(float slowdown,float lapPenalty)
        {
            cleanSeconds=0;if(Awarded)return;
            Slowdown=Math.Max(Slowdown,slowdown);LapPenalty=Math.Max(LapPenalty,lapPenalty);Pending=true;
        }
        public void Applied(bool success)
        {if(!success||!Pending)return;Awarded=true;Pending=false;}
        public void ObserveLegal(bool legalAndClear,float seconds)
        {
            cleanSeconds=legalAndClear?cleanSeconds+Math.Max(0,seconds):0;
            if(cleanSeconds<.25f)return;
            Awarded=false;Pending=false;Slowdown=0;LapPenalty=0;
        }
    }
}
