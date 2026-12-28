using System;
using System.Collections.Generic;

namespace CircuitSuperExpand.TrackFormat
{
    // Solid sides of the open pit road. Only its two joins with the racing road stay open.
    public static class PitEnclosureBuilder
    {
        public const float Height = 2.5f, Thickness = .8f, EdgeClearance = .75f;
        public static PrimitivePlacement[] Build(PitLane pit, RoadRibbonMesh road)
        {
            if(pit==null || !pit.enabled) return new PrimitivePlacement[0];
            if(pit.points==null || pit.points.Length<4) throw new InvalidOperationException("A pit enclosure needs an open pit road.");
            var result=new List<PrimitivePlacement>();int count=pit.points.Length;
            float offset=pit.width/2+EdgeClearance+Thickness/2;
            for(int side=-1;side<=1;side+=2)
            {
                var edge=new Point3[count];
                for(int i=0;i<count;i++)
                {
                    var before=Direction(pit.points[Math.Max(0,i-1)],pit.points[i==0?1:i]);
                    var after=Direction(pit.points[i==count-1?i-1:i],pit.points[Math.Min(count-1,i+1)]);
                    float nx=before.z+after.z,nz=-before.x-after.x;
                    float length=(float)Math.Sqrt(nx*nx+nz*nz);nx/=length;nz/=length;
                    float denominator=nx*after.z-nz*after.x;
                    if(denominator<.5f) throw new InvalidOperationException("Pit enclosure corner is too tight.");
                    edge[i]=new Point3(pit.points[i].x+side*nx*offset/denominator,0,pit.points[i].z+side*nz*offset/denominator);
                }
                for(int i=1;i<count;i++)
                {
                    var a=edge[i-1];var b=edge[i];
                    if(i==1) a=Trim(a,b,road);
                    if(i==count-1) b=Trim(b,a,road);
                    float length=RaceFeatureRules.Distance(a,b);
                    if(length<1) throw new InvalidOperationException("Pit enclosure has no clearance beside the road join.");
                    var center=new Point3((a.x+b.x)/2,Height/2,(a.z+b.z)/2);
                    float yaw=(float)(Math.Atan2(b.x-a.x,b.z-a.z)*180/Math.PI);
                    if(RaceFeatureRules.OverlapsRoad(road,center,Thickness+.6f,length+.4f,yaw))
                        throw new InvalidOperationException("Pit enclosure would obstruct the racing surface; move the pit road.");
                    result.Add(new PrimitivePlacement {id="pit-enclosure-"+(side<0?"track":"outer")+"-"+i,kind="barrier",position=center,
                        size=new Point3(Thickness,Height,length+.4f),yaw=yaw,color=new Point3(.72f,.74f,.7f)});
                }
            }
            return result.ToArray();
        }
        private static Point3 Direction(Point3 a,Point3 b)
        {
            float distance=RaceFeatureRules.Distance(a,b);
            if(distance<.1f) throw new InvalidOperationException("Degenerate pit enclosure segment.");
            return new Point3((b.x-a.x)/distance,0,(b.z-a.z)/distance);
        }
        private static Point3 Trim(Point3 join,Point3 inside,RoadRibbonMesh road)
        {
            if(!Touches(join,road)) return join;
            if(Touches(inside,road)) throw new InvalidOperationException("Pit enclosure never clears the main road.");
            float lo=0,hi=1;
            for(int i=0;i<24;i++) {float t=(lo+hi)/2;var p=Lerp(join,inside,t);if(Touches(p,road))lo=t;else hi=t;}
            return Lerp(join,inside,hi);
        }
        private static bool Touches(Point3 p,RoadRibbonMesh road)
        {return RaceFeatureRules.OverlapsRoad(road,p,Thickness+2,Thickness+2,0);}
        private static Point3 Lerp(Point3 a,Point3 b,float t)
        {return new Point3(a.x+(b.x-a.x)*t,0,a.z+(b.z-a.z)*t);}
    }
}
