using System;
using System.Linq;

namespace CircuitSuperExpand.TrackFormat
{
    public sealed class PitExitPylonPose { public Point3 position; public float yaw; }
    public static class PitExitPylonPlacement
    {
        // Check an 8 m square around the complete pylon, not just its origin.
        // No placement is safer than guessing on a track without a pit exit.
        public static PitExitPylonPose Find(TrackData track,RoadRibbonMesh road)
        {
            var pit=track==null||track.raceFeatures==null?null:track.raceFeatures.pitLane;
            if(pit==null||!pit.enabled||pit.points==null||pit.points.Length<2||track.centreline==null||road==null)return null;
            int exit=pit.exitPointIndex,n=track.centreline.Length;
            if(n<3||exit<0||exit>=n)return null;
            var origin=track.centreline[exit];var before=track.centreline[(exit+n-1)%n];
            double dx=origin.x-before.x,dz=origin.z-before.z,len=Math.Sqrt(dx*dx+dz*dz);
            if(len<.01)return null;
            dx/=len;dz/=len;double sx=dz,sz=-dx;
            double best=0;
            for(int i=pit.points.Length-2;i>=Math.Max(0,pit.points.Length-16);i--)
            {
                double lateral=(pit.points[i].x-origin.x)*sx+(pit.points[i].z-origin.z)*sz;
                if(Math.Abs(lateral)>Math.Abs(best))best=lateral;
            }
            if(Math.Abs(best)<.1)return null;
            double side=best<0?-1:1;sx*=side;sz*=side;
            // The display faces the oncoming traffic and is slightly turned
            // toward the road. Unity's forward axis is local +Z.
            double fx=-dx-sx*.22,fz=-dz-sz*.22;
            double cameraYaw=track.playerCameraYaw*Math.PI/180;
            double cx=-Math.Sin(cameraYaw),cz=-Math.Cos(cameraYaw);
            bool turnForCamera=fx*cx+fz*cz<0;
            if(turnForCamera)
            {
                // A camera-facing display on the camera's side of the road
                // points away from the racers. Place it across the straight
                // so the road, upstream approach and camera share its front.
                if(sx*cx+sz*cz>0){sx=-sx;sz=-sz;}
                fx=-dx-sx;
                fz=-dz-sz;
            }
            float yaw=(float)(Math.Atan2(fx,fz)*180/Math.PI);
            var pitRoad=PitRoadBuilder.Build(pit,track);
            PitExitPylonPose nearest=null;
            double nearestDistance=double.MaxValue;
            foreach(float along in new[]{0f,-5f,5f,-10f,10f})
                for(float distance=track.roadWidth/2+5;distance<=track.roadWidth/2+65;distance+=2)
                {
                    var p=new Point3(origin.x+(float)(sx*distance+dx*along),origin.y,origin.z+(float)(sz*distance+dz*along));
                    // Reserve the complete 3.05 x 1.25 m model plus a margin,
                    // including nearby grandstands, trees and camping props.
                    if(turnForCamera)
                    {
                        if(track.features?.groundBounds!=null&&!track.features.groundBounds.Contains(p,4))continue;
                        if(track.features?.objects?.Any(o=>o!=null&&o.kind!="kerb"
                            &&FeatureRules.InFootprint(p,o.position,o.size.x,o.size.z,o.yaw,2.25f))==true)continue;
                    }
                    if(RaceFeatureRules.OverlapsRoad(road,p,8,8,yaw)||RaceFeatureRules.OverlapsRoad(pitRoad,p,8,8,yaw))continue;
                    var pose=new PitExitPylonPose{position=p,yaw=yaw};
                    if(!turnForCamera)return pose;
                    double proximity=distance+Math.Abs(along)*.5;
                    if(proximity<nearestDistance){nearest=pose;nearestDistance=proximity;}
                }
            return nearest;
        }
    }
}
