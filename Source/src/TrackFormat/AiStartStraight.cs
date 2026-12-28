using System;

namespace CircuitSuperExpand.TrackFormat
{
    // Signed metres from the timing line. No assumption about world yaw,
    // lap number, grid slot or a previously recorded driver's position.
    public sealed class AiStartStraight
    {
        readonly Point3 origin,axis;
        readonly float halfRoad;
        public readonly float Begin,End;
        public bool Valid => Begin<=-30 && End>=18;

        public AiStartStraight(Point3[] road,float width)
        {
            if(road==null || road.Length<4)return;
            origin=road[0];
            float dx=road[1].x-origin.x,dz=road[1].z-origin.z;
            float length=(float)Math.Sqrt(dx*dx+dz*dz);
            if(length<.01f)return;
            axis=new Point3(dx/length,0,dz/length);
            halfRoad=width*.5f;
            Begin=Extent(road,-1);
            End=Extent(road,1);
        }

        float Extent(Point3[] road,int sign)
        {
            float result=0;
            for(int i=1;i<road.Length;i++)
            {
                Point3 p=road[sign>0?i:road.Length-i];
                float station=Station(p);
                if((station-result)*sign<=0 || Math.Abs(Lateral(p))>.85f)break;
                result=station;
            }
            return result;
        }

        public float Station(Point3 p)=>(p.x-origin.x)*axis.x+(p.z-origin.z)*axis.z;
        float Lateral(Point3 p)=>(p.x-origin.x)*axis.z-(p.z-origin.z)*axis.x;
        public Point3 Centre(float s)=>new Point3(origin.x+s*axis.x,0,origin.z+s*axis.z);
        public bool Contains(Point3 p)
        {
            float s=Station(p);
            return Valid && s>=Begin && s<=End && Math.Abs(Lateral(p))<halfRoad;
        }

        // Project each staggered column forward to the timing line, then
        // blend into the authored start path before the first braking zone.
        public bool TryColumnAim(Point3 grid,Point3 aim,Point3 tangent,out Point3 point,out Point3 direction)
        {
            point=aim;direction=tangent;
            float station=Station(aim),span=Math.Min(50,End*.5f);
            if(!Contains(grid) || Station(grid)>0 || Math.Abs(Lateral(grid))>halfRoad-1 ||
                !Contains(aim) || span<25 || station>=span || station<=Station(grid))return false;
            float along=tangent.x*axis.x+tangent.z*axis.z;
            if(along<.9f)return false;
            float t=Math.Max(0,station/span),blend=t*t*(3-2*t);
            float delta=Lateral(aim)-Lateral(grid);
            float offset=Lateral(grid)+blend*delta;
            var centre=Centre(station);
            point=new Point3(centre.x+axis.z*offset,0,centre.z-axis.x*offset);
            // Differentiate the same curve so the steering PID's two inputs agree.
            float slope=blend*(tangent.x*axis.z-tangent.z*axis.x)/along + 6*t*(1-t)*delta/span;
            float length=(float)Math.Sqrt(1+slope*slope);
            direction=new Point3((axis.x+axis.z*slope)/length,0,(axis.z-axis.x*slope)/length);
            return true;
        }

        public bool Accelerate(Point3 p,Point3 motion,float speed,float deceleration)
        {
            if(!Contains(p) || speed<8 || motion.x*axis.x+motion.z*axis.z<.97f)return false;
            // Hand back to the normal controller before turn-in, including
            // short straights where braking can begin before the timing line.
            float reserve=speed*speed/(2*Math.Max(5,Math.Min(18,deceleration)))+speed*.2f;
            return End-Station(p)>reserve;
        }

        public bool TryLine(AiRacePlan plan,Func<Point3,Point3,bool> clear,out Point3 a,out Point3 b)
        {
            a=b=default(Point3);
            if(!Valid)return false;
            // Keep the nearest safe line to the authored route. Check the
            // gates across the entire chord, including the lap seam. Shorten
            // the chord if an endpoint is already in a turn or on a gate.
            for(int trim=0;trim<=20;trim+=10)
            {
                plan.Ahead(Centre(Math.Max(-65,Begin+12)+trim),0,out var entry,out _);
                plan.Ahead(Centre(Math.Min(55,End-8)-trim),0,out var exit,out _);
                if(Station(entry)>-15 || Station(exit)<8)break;
                for(int i=0;i<=3;i++)
                {
                    float scale=1-i*.25f;
                    a=Inset(entry,scale);
                    b=Inset(exit,scale);
                    if(Clear(plan,clear,a,b))return true;
                }
            }
            return false;
        }

        Point3 Inset(Point3 p,float scale)
        {
            var centre=Centre(Station(p));
            return new Point3(centre.x+(p.x-centre.x)*scale,0,centre.z+(p.z-centre.z)*scale);
        }

        bool Clear(AiRacePlan plan,Func<Point3,Point3,bool> clear,Point3 a,Point3 b)
        {
            float span=Station(b)-Station(a);
            if(span<32 || Math.Abs(Lateral(b)-Lateral(a))>span*.1f || !plan.CanStraighten(a,b,125))return false;
            int pieces=(int)Math.Ceiling(span/36);
            var previous=a;
            for(int i=1;i<=pieces;i++)
            {
                float t=i/(float)pieces;
                var next=new Point3(a.x+t*(b.x-a.x),0,a.z+t*(b.z-a.z));
                if(!clear(previous,next))return false;
                previous=next;
            }
            return true;
        }
    }
}
