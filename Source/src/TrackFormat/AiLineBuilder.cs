using System;
using System.Collections.Generic;

namespace CircuitSuperExpand.TrackFormat
{
    /// <summary>Own, reusable line processing. Does not change road or race data.</summary>
    public static class AiLineBuilder
    {
        public const int MaximumPoints = 512;
        public const int RacingMaximumPoints = 4096;
        public const string Algorithm = "densified-centreline-v1";
        public static bool StraightCorridor(RoadRibbonMesh road,Point3 begin,Point3 end,float radius,float margin=.4f)
        {
            if(!FeatureRules.Point(begin)||!FeatureRules.Point(end))return false;
            double length=Math.Sqrt(AiSpeedProfile.DistanceSquared(begin,end));
            if(road==null||!PackageRules.Finite(radius)||!PackageRules.Finite(margin)||radius<=0||margin<0||length<8||length>45)return false;
            int count=(int)Math.Ceiling(length/.75);
            for(int i=0;i<=count;i++)
            {
                float t=i/(float)count;var point=new Point3(begin.x+(end.x-begin.x)*t,0,begin.z+(end.z-begin.z)*t);
                if(RoadEdgeClearance(road,point)<radius+margin)return false;
            }
            return true;
        }
        public static bool StraightBodyCorridor(RoadRibbonMesh road,Point3 begin,Point3 end,float halfWidth,float halfLength,float margin=.4f)
        {
            if(road==null||!FeatureRules.Point(begin)||!FeatureRules.Point(end)||!PackageRules.Finite(halfWidth)||!PackageRules.Finite(halfLength)
                ||halfWidth<=0||halfLength<=0||!PackageRules.Finite(margin)||margin<0)return false;
            float length=(float)Math.Sqrt(AiSpeedProfile.DistanceSquared(begin,end));if(length<8||length>45)return false;
            if(halfWidth>10||halfLength>20)throw new ArgumentException("Footprint clearance needs bounded dimensions and a unit forward axis.");
            var forward=new Point3((end.x-begin.x)/length,0,(end.z-begin.z)/length);int count=(int)Math.Ceiling(length/.75);
            // A clear enclosing disk proves every perimeter sample is clear.
            // Avoid repeatedly scanning the entire road for each body point
            // on wide corridors; retain the exact footprint test near edges.
            double enclosingRadius=Math.Sqrt(halfWidth*(double)halfWidth+halfLength*(double)halfLength)*1.0001+.0001;
            for(int i=0;i<=count;i++)
            {
                float t=i/(float)count;var point=new Point3(begin.x+(end.x-begin.x)*t,0,begin.z+(end.z-begin.z)*t);
                if(RoadEdgeClearance(road,point)>=enclosingRadius+margin)continue;
                if(FootprintClearance(road,point,forward,halfWidth,halfLength)<margin)return false;
            }
            return true;
        }

        public static Point3[] Offset(Point3[] points,float offset)
        {
            if(points==null||points.Length<4||!PackageRules.Finite(offset))throw new ArgumentException("Invalid AI offset route.");
            var result=new Point3[points.Length];
            for(int i=0;i<points.Length;i++)
            {
                var a=points[(i+points.Length-1)%points.Length];var b=points[i];var c=points[(i+1)%points.Length];
                double ux=b.x-(double)a.x,uz=b.z-(double)a.z,vx=c.x-(double)b.x,vz=c.z-(double)b.z;
                double ul=Math.Sqrt(ux*ux+uz*uz),vl=Math.Sqrt(vx*vx+vz*vz);
                if(ul<.1||vl<.1)throw new ArgumentException("Degenerate AI offset route.");
                ux/=ul;uz/=ul;vx/=vl;vz/=vl;
                double nx=uz+vz,nz=-ux-vx,den=nx*uz-nz*ux;
                if(den<.05)throw new ArgumentException("AI offset route reverses direction.");
                result[i]=new Point3((float)(b.x+nx*offset/den),0,(float)(b.z+nz*offset/den));
            }
            return result;
        }

        // Retain every authored corner and travel direction. Splitting each edge
        // independently avoids cutting a corner during uniform-distance sampling.
        public static Point3[] Densify(TrackData track, float maximumSpacing)
        {
            if (!PackageRules.Finite(maximumSpacing) || maximumSpacing < 1 || maximumSpacing > 8)
                throw new ArgumentException("AI line spacing must be finite and within 1..8 units.");
            RoadRibbonBuilder.Build(track); // Same supported flat/simple geometry constraints.
            return Densify(track.centreline,maximumSpacing);
        }

        public static Point3[] Densify(Point3[] points,float maximumSpacing)
        {return Densify(points,maximumSpacing,MaximumPoints);}

        public static Point3[] Densify(Point3[] points,float maximumSpacing,int maximumPoints)
        {
            if(points==null || points.Length<4 || points.Length>(maximumPoints==MaximumPoints?512:2048)
                || (maximumPoints!=MaximumPoints&&maximumPoints!=RacingMaximumPoints) || !PackageRules.Finite(maximumSpacing) || maximumSpacing<1 || maximumSpacing>8)
                throw new ArgumentException("Invalid bounded AI polyline/spacing.");
            var result = new List<Point3>();
            for (int i = 0; i < points.Length; i++)
            {
                Point3 a = points[i], b = points[(i + 1) % points.Length];
                if(!FeatureRules.Point(a) || Math.Abs(a.y)>.001f || !FeatureRules.Point(b) || AiSpeedProfile.DistanceSquared(a,b)<.01)
                    throw new ArgumentException("Invalid or degenerate flat AI edge.");
                double dx = b.x - (double)a.x, dz = b.z - (double)a.z;
                int pieces = (int)Math.Ceiling(Math.Sqrt(dx * dx + dz * dz) / maximumSpacing);
                if (pieces > maximumPoints - result.Count)
                    throw new ArgumentException("Generated AI line exceeds "+maximumPoints+" points; increase spacing or simplify the AI line.");
                for (int j = 0; j < pieces; j++)
                {
                    double t = j / (double)pieces;
                    result.Add(new Point3((float)(a.x + dx * t), 0, (float)(a.z + dz * t)));
                }
            }
            return result.ToArray();
        }

        // Sample the perimeter of a tangent-aligned body, including its centre.
        // This is useful when a circumscribed disk rejects a long, narrow car
        // on a straight passing lane. It does not certify tracking error.
        public static double FootprintClearance(RoadRibbonMesh mesh,Point3 position,Point3 forward,float halfWidth,float halfLength)
        {
            double norm=forward.x*(double)forward.x+forward.z*(double)forward.z;
            if(!PackageRules.Finite(halfWidth)||!PackageRules.Finite(halfLength)||halfWidth<=0||halfLength<=0
                ||halfWidth>10||halfLength>20||double.IsNaN(norm)||Math.Abs(norm-1)>.01)
                throw new ArgumentException("Footprint clearance needs bounded dimensions and a unit forward axis.");
            double minimum=RoadEdgeClearance(mesh,position);
            int along=(int)Math.Ceiling(halfLength*4),across=(int)Math.Ceiling(halfWidth*4);
            for(int a=0;a<=along;a++)for(int side=-1;side<=1;side+=2)
            {
                float z=-halfLength+2*halfLength*a/along,x=side*halfWidth;
                minimum=Math.Min(minimum,RoadEdgeClearance(mesh,new Point3(position.x+forward.x*z+forward.z*x,0,position.z+forward.z*z-forward.x*x)));
            }
            for(int a=0;a<=across;a++)for(int end=-1;end<=1;end+=2)
            {
                float x=-halfWidth+2*halfWidth*a/across,z=end*halfLength;
                minimum=Math.Min(minimum,RoadEdgeClearance(mesh,new Point3(position.x+forward.x*z+forward.z*x,0,position.z+forward.z*z-forward.x*x)));
            }
            return minimum;
        }

        // A signed distance to the actual ribbon's two boundary loops. The
        // finite sampling performed by an adapter is not a continuous guarantee.
        public static double RoadEdgeClearance(RoadRibbonMesh mesh, Point3 point)
        {
            if (mesh == null || !PackageRules.Finite(point.x) || !PackageRules.Finite(point.z))
                throw new ArgumentException("AI line clearance requires finite point coordinates and a road mesh.");
            double minimum = double.MaxValue;
            for (int i = 0; i < mesh.Vertices.Length; i++)
            {
                Point3 a = mesh.Vertices[i], b = mesh.Vertices[(i + 2) % mesh.Vertices.Length];
                double dx = b.x - (double)a.x, dz = b.z - (double)a.z;
                double t = Math.Max(0, Math.Min(1, ((point.x - a.x) * dx + (point.z - a.z) * dz) / (dx * dx + dz * dz)));
                double x = point.x - (a.x + t * dx), z = point.z - (a.z + t * dz);
                minimum = Math.Min(minimum, Math.Sqrt(x * x + z * z));
            }
            return FeatureRules.InsideRoad(mesh, point) ? minimum : -minimum;
        }
    }
}
