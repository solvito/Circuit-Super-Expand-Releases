using System;
using System.Collections.Generic;

namespace CircuitSuperExpand.TrackFormat
{
    // Geometry-only speed evidence from the actual native spline. The caller
    // owns and caches this immutable result with that same scene-scoped line.
    public sealed class AiNativeCurveEnvelope
    {
        public const float HalfWindowMetres=2;
        private readonly Point3[] sourcePoints;
        private readonly float[] signedCurvature,maximumCurvature;
        public int Count {get{return sourcePoints.Length;}}

        public AiNativeCurveEnvelope(Point3[] knots,IList<Point3> positions,IList<Point3> forwards,int steps)
        {
            if(knots==null||knots.Length<4||knots.Length>AiLineBuilder.RacingMaximumPoints
                ||steps<4||steps>64||positions==null||forwards==null
                ||positions.Count!=knots.Length*(steps+1)||forwards.Count!=positions.Count)
                throw new ArgumentException("Invalid native curve envelope samples.");
            int count=knots.Length*steps;
            sourcePoints=(Point3[])knots.Clone();signedCurvature=new float[knots.Length];maximumCurvature=new float[knots.Length];
            var points=new Point3[count];var distance=new double[count+1];var angle=new double[count+1];
            for(int segment=0;segment<knots.Length;segment++)
            {
                if(!FeatureRules.Point(knots[segment]))throw new ArgumentException("Nonfinite native curve knot.");
                for(int j=0;j<=steps;j++)
                {
                    int input=segment*(steps+1)+j;var point=positions[input];var forward=forwards[input];
                    double norm=forward.x*(double)forward.x+forward.z*(double)forward.z;
                    if(!FeatureRules.Point(point)||!FeatureRules.Point(forward)||norm<.00000001)
                        throw new ArgumentException("Nonfinite or degenerate native curve sample.");
                    if((j==0&&AiSpeedProfile.DistanceSquared(point,knots[segment])>.0001)
                        ||(j==steps&&AiSpeedProfile.DistanceSquared(point,knots[(segment+1)%knots.Length])>.0001))
                        throw new ArgumentException("Native curvature does not belong to the planning knots.");
                    if(j==steps)continue;
                    int i=segment*steps+j;points[i]=point;
                    double heading=Math.Atan2(forward.z,forward.x);
                    angle[i]=i==0?heading:angle[i-1]+Wrap(heading-angle[i-1]);
                }
            }
            for(int i=0;i<count;i++)
            {
                double span=Math.Sqrt(AiSpeedProfile.DistanceSquared(points[i],points[(i+1)%count]));
                if(span<.000001||double.IsNaN(span)||double.IsInfinity(span))
                    throw new ArgumentException("Native curve samples must advance around a finite loop.");
                distance[i+1]=distance[i]+span;
            }
            double length=distance[count];
            angle[count]=angle[count-1]+Wrap(angle[0]-angle[count-1]);
            double turn=angle[count]-angle[0];
            double At(double station)
            {
                double loops=Math.Floor(station/length),local=station-loops*length;
                int lo=0,hi=count;
                while(lo+1<hi){int mid=(lo+hi)/2;if(distance[mid]<=local)lo=mid;else hi=mid;}
                double t=(local-distance[lo])/(distance[lo+1]-distance[lo]);
                return angle[lo]+(angle[lo+1]-angle[lo])*t+loops*turn;
            }
            for(int segment=0;segment<knots.Length;segment++)
            {
                float peak=0;
                double knotStation=distance[segment*steps];
                signedCurvature[segment]=(float)((At(knotStation+HalfWindowMetres)-At(knotStation-HalfWindowMetres))/(2*HalfWindowMetres));
                for(int j=0;j<=steps;j++)
                {
                    double station=distance[segment*steps+j];
                    float curvature=(float)((At(station+HalfWindowMetres)-At(station-HalfWindowMetres))/(2*HalfWindowMetres));
                    if(!PackageRules.Finite(curvature))throw new ArgumentException("Nonfinite native curve curvature.");
                    if(Math.Abs(curvature)>Math.Abs(peak))peak=curvature;
                }
                // Cap both ends of each inter-knot segment. Its interpolated
                // speed must not rise through an apex hidden between knots.
                maximumCurvature[segment]=Math.Max(maximumCurvature[segment],Math.Abs(peak));
                int next=(segment+1)%knots.Length;
                maximumCurvature[next]=Math.Max(maximumCurvature[next],Math.Abs(peak));
            }
        }
        private static double Wrap(double angle)
        {return angle-2*Math.PI*Math.Floor((angle+Math.PI)/(2*Math.PI));}
        internal float[] ForPoints(Point3[] points,out float[] maximum)
        {
            if(points==null||points.Length!=sourcePoints.Length)throw new ArgumentException("Native envelope point count changed.");
            for(int i=0;i<points.Length;i++)
                if(points[i].x!=sourcePoints[i].x||points[i].z!=sourcePoints[i].z)
                    throw new ArgumentException("Native envelope planning geometry changed.");
            maximum=(float[])maximumCurvature.Clone();
            return (float[])signedCurvature.Clone();
        }
    }
}
