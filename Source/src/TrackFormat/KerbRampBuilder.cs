using System;
using System.Collections.Generic;

namespace CircuitSuperExpand.TrackFormat
{
    // Normalized local coordinates, shared by the editor, renderer and physics.
    public static class KerbRampBuilder
    {
        public const float RunoffHeight = -.1f;
        public static bool HasRoof(PrimitivePlacement p) => p?.kind == "kerb" && p.kerbProfile?.roofPlanes?.Length > 0;
        public static float BaseHeight(PrimitivePlacement p) => HasRoof(p) ? RunoffHeight : 0f;
        public static bool HasRoofs(TrackData data) =>
            data?.features?.objects != null && Array.Exists(data.features.objects, HasRoof);
        public static bool HasSinglePlaneRoofs(TrackData data) =>
            data?.features?.objects != null && Array.Exists(data.features.objects,
                p => HasRoof(p) && p.kerbProfile.roofPlanes.Length == 3);

        internal static bool RoofDipsBelow(PrimitivePlacement p, float elevation)
        {
            if (!HasRoof(p)) return false;
            var profile = p.kerbProfile;
            double threshold = (elevation - BaseHeight(p)) / p.size.y;
            for (int i = 0; i < profile.roofPlanes.Length; i += 3)
                foreach (var point in profile.outline)
                    if (Height(profile.roofPlanes, i, point) < threshold) return true;
            return false;
        }

        public static bool ValidRoof(PrimitivePlacement p)
        {
            if (!HasRoof(p) || !ValidOutline(p.kerbProfile.outline)) return false;
            var planes = p.kerbProfile.roofPlanes;
            if (planes.Length < 3 || planes.Length > 12 || planes.Length % 3 != 0) return false;
            foreach (float value in planes)
                if (!PackageRules.Finite(value) || Math.Abs(value) > 100) return false;
            for (int i = 0; i < planes.Length; i += 3)
            {
                foreach (var point in p.kerbProfile.outline)
                    if (Height(planes, i, point) < -.0001f) return false;
                foreach (var point in RoofFace(p.kerbProfile.outline, planes, i))
                    if (Height(planes, i, point) > 1.0001f) return false;
            }
            return true;
        }

        private static double Height(float[] planes, int i, Point3 p) =>
            (double)planes[i] * p.x + (double)planes[i + 1] * p.z + planes[i + 2];

        private static List<Point3> RoofFace(Point3[] outline, float[] planes, int index)
        {
            var face = new List<Point3>(outline);
            for (int i = 0; i < planes.Length && face.Count >= 3; i += 3)
            {
                if (i == index) continue;
                // If two planes coincide, keep the first face only.
                if (planes[i] == planes[index] && planes[i + 1] == planes[index + 1] &&
                    planes[i + 2] == planes[index + 2])
                {
                    if (i < index) face.Clear();
                    continue;
                }
                var clipped = new List<Point3>(face.Count + 1);
                for (int j = 0; j < face.Count; ++j)
                {
                    var a = face[j];
                    var b = face[(j + 1) % face.Count];
                    double da = Height(planes, index, a) - Height(planes, i, a);
                    double db = Height(planes, index, b) - Height(planes, i, b);
                    if (da <= 0) clipped.Add(a);
                    if (da * db >= 0) continue;
                    double t = da / (da - db);
                    clipped.Add(P((float)(a.x + (b.x - a.x) * t), 0,
                                  (float)(a.z + (b.z - a.z) * t)));
                }
                face = clipped;
            }
            return face;
        }

        private static RoadDetailMesh BuildRoof(KerbProfile profile)
        {
            var vertices = new List<Point3>();
            var triangles = new List<int>();
            for (int i = 0; i < profile.roofPlanes.Length; i += 3)
            {
                var face = RoofFace(profile.outline, profile.roofPlanes, i);
                if (face.Count < 3) continue;
                int first = vertices.Count;
                foreach (var point in face)
                {
                    var height = Math.Max(0, Math.Min(1, Height(profile.roofPlanes, i, point)));
                    vertices.Add(P(point.x, (float)height - .5f, point.z));
                }
                // The apron supports the underside. Top-only triangles keep
                // vertical faces out of the joins between painted blocks.
                for (int j = 1; j < face.Count - 1; ++j)
                    Triangle(vertices, triangles, first, first + j + 1, first + j);
            }
            return new RoadDetailMesh { vertices = vertices.ToArray(), triangles = triangles.ToArray() };
        }

        public static bool HasOutline(PrimitivePlacement p){return p!=null&&p.kind=="kerb"&&p.kerbProfile!=null&&p.kerbProfile.outline!=null&&p.kerbProfile.outline.Length>0;}
        public static bool Enabled(PrimitivePlacement p){return p!=null&&p.kind=="kerb"&&p.kerbProfile!=null&&(p.kerbProfile.enabled||HasOutline(p));}
        public static bool HasOutlines(TrackData data)
        {if(data==null||data.features==null||data.features.objects==null)return false;foreach(var p in data.features.objects)if(HasOutline(p))return true;return false;}
        public static bool ValidOutline(Point3[] outline)
        {
            if(outline==null||outline.Length<3||outline.Length>8)return false;
            for(int i=0;i<outline.Length;i++)
            {
                var a=outline[i];var b=outline[(i+1)%outline.Length];var c=outline[(i+2)%outline.Length];
                if(!FeatureRules.Point(a)||Math.Abs(a.y)>.000001f||Math.Abs(a.x)>.500001f||Math.Abs(a.z)>.500001f||(b.x-a.x)*(c.z-b.z)-(b.z-a.z)*(c.x-b.x)<=.0000001f)return false;
                foreach(var q in outline)if((b.x-a.x)*(q.z-a.z)-(b.z-a.z)*(q.x-a.x)<-.0000001f)return false;
            }
            return true;
        }
        public static bool HasRamps(TrackData data)
        {if(data==null||data.features==null||data.features.objects==null)return false;foreach(var p in data.features.objects)if(Enabled(p))return true;return false;}
        public static RoadDetailMesh Build(PrimitivePlacement p)
        {
            if(!Enabled(p))return null;
            if (HasRoof(p))
            {
                if (!ValidRoof(p)) throw new InvalidOperationException("Invalid kerb roof planes.");
                return BuildRoof(p.kerbProfile);
            }
            float start=p.kerbProfile.enabled?p.kerbProfile.startHeight:1,end=p.kerbProfile.enabled?p.kerbProfile.endHeight:1;
            if(!PackageRules.Finite(start)||!PackageRules.Finite(end)||start<0||start>1||end<0||end>1)throw new InvalidOperationException("Invalid kerb ramp end heights.");
            var outline=HasOutline(p)?p.kerbProfile.outline:new[]{P(-.5f,0,-.5f),P(.5f,0,-.5f),P(.5f,0,.5f),P(-.5f,0,.5f)};
            if(!ValidOutline(outline))throw new InvalidOperationException("Invalid kerb join outline.");
            var low=new Point3[outline.Length];var high=new Point3[outline.Length];
            for(int i=0;i<outline.Length;i++){var q=outline[i];low[i]=P(q.x,-.5f,q.z);high[i]=P(q.x,-.5f+start+(end-start)*(q.z+.5f),q.z);}
            var vertices=new List<Point3>();var triangles=new List<int>();
            Action<Point3,Point3,Point3,Point3> face=(a,b,c,d)=>{
                int n=vertices.Count;vertices.AddRange(new[]{a,b,c,d});Triangle(vertices,triangles,n,n+1,n+2);Triangle(vertices,triangles,n,n+2,n+3);
            };
            // Degenerate wedge-cap triangles are omitted; the leading edge can
            // therefore meet y=0 exactly, without a thin vertical collision lip.
            int bottom=vertices.Count;vertices.AddRange(low);
            int top=vertices.Count;vertices.AddRange(high);
            for(int i=1;i<outline.Length-1;i++)
            {
                if(start>0||end>0)Triangle(vertices,triangles,bottom,bottom+i,bottom+i+1);
                Triangle(vertices,triangles,top,top+i+1,top+i);
            }
            for(int i=0;i<outline.Length;i++){int j=(i+1)%outline.Length;face(low[j],low[i],high[i],high[j]);}
            return new RoadDetailMesh {vertices=vertices.ToArray(),triangles=triangles.ToArray()};
        }
        private static void Triangle(List<Point3> v,List<int> t,int a,int b,int c)
        {
            var u=P(v[b].x-v[a].x,v[b].y-v[a].y,v[b].z-v[a].z);var w=P(v[c].x-v[a].x,v[c].y-v[a].y,v[c].z-v[a].z);
            double x=u.y*w.z-u.z*w.y,y=u.z*w.x-u.x*w.z,z=u.x*w.y-u.y*w.x;
            if(x*x+y*y+z*z<1e-12)return;t.Add(a);t.Add(b);t.Add(c);
        }
        private static Point3 P(float x,float y,float z){return new Point3(x,y,z);}
    }
}
