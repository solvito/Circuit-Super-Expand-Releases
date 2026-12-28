using System;
using CircuitSuperExpand.TrackFormat;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // A scene-local snapshot indexed by the native LAST CORRECT checkpoint.
    // Never choose a destination from current position or a skipped future gate.
    internal sealed class CheckpointRecoveryRoute
    {
        private readonly Spawn[] poses;
        private readonly float[] times;
        private readonly Spawn initial;
        internal int Count {get{return poses.Length;}}
        internal CheckpointRecoveryRoute(TrackData data)
        {
            if(data==null||data.centreline==null||data.checkpoints==null||data.spawns==null||data.spawns.Length==0)throw new ArgumentException("Recovery requires a validated circuit.");
            initial=data.features==null?data.spawns[0]:data.features.lapRestart;
            poses=new Spawn[data.checkpoints.Length];times=new float[poses.Length];
            var p=data.centreline;var lengths=new float[p.Length+1];
            for(int i=1;i<=p.Length;i++)lengths[i]=lengths[i-1]+RaceFeatureRules.Distance(p[i-1],p[i%p.Length]);
            for(int i=0;i<poses.Length;i++)
            {
                int at=data.checkpoints[i].pointIndex;var before=p[(at+p.Length-1)%p.Length];var after=p[(at+1)%p.Length];
                float dx=after.x-before.x,dz=after.z-before.z;
                if(dx*dx+dz*dz<.000001f){dx=after.x-p[at].x;dz=after.z-p[at].z;}
                poses[i]=new Spawn {position=p[at],yaw=(float)(Math.Atan2(dx,dz)*180/Math.PI)};
                times[i]=lengths[at]/lengths[p.Length];
            }
        }
        internal bool TryGet(int checkpointIndex,out Spawn pose)
        {
            if(checkpointIndex==-1){pose=initial;return true;}
            if(checkpointIndex<0||checkpointIndex>=poses.Length){pose=default(Spawn);return false;}
            pose=poses[checkpointIndex];return true;
        }
        internal float TimeAt(int checkpointIndex){return checkpointIndex<0?0:times[checkpointIndex];}
        internal static bool TryPitTime(float checkpointTime,float begin,float end,out float time)
        {
            time=checkpointTime;
            if(!PackageRules.Finite(time)||!PackageRules.Finite(begin)||!PackageRules.Finite(end)||time<0||time>1)return false;
            if(end<begin)end+=1;
            if(time<begin)time+=1;
            return time>=begin&&time<=end;
        }
    }
}
