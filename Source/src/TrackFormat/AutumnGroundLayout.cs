using System;
using System.Collections.Generic;
using System.Linq;

namespace CircuitSuperExpand.TrackFormat
{
    // Deterministic presentation data. It never contributes to surface,
    // collision, recovery, or the package's driving-layout identity.
    public static class AutumnGroundLayout
    {
        public struct Leaf
        {
            public float x,z,length,width,yaw;
            public int palette;
        }

        public const int PatchLimit=36;
        public const int LeavesPerPatch=28;

        public static bool UsesStyle(string trackId)
        {
            return trackId=="cse.hockenheim" || trackId=="cse.nurburgring-gp" || trackId=="cse.buenos-aires";
        }

        public static Leaf[] Build(TrackData data)
        {
            if (data.features?.objects==null || data.features.groundBounds==null) return new Leaf[0];
            var road=data.centreline.Concat(new[]{data.centreline[0]}).ToArray();
            var pit=data.raceFeatures?.pitLane;
            var bounds=data.features.groundBounds;
            float roadClearance=data.roadWidth*.5f+2.1f;
            float pitClearance=pit!=null&&pit.enabled?pit.width*.75f+2.1f:0;
            var trees=data.features.objects
                .Where(item=>item!=null && item.kind!=null && item.kind.Contains("-autumn-no-collider-"))
                .Select(item=>new {item.position, distance=RaceFeatureRules.DistanceToLane(item.position,road)})
                .Where(item=>item.distance<=roadClearance+31)
                .OrderBy(item=>item.distance).ToArray();
            var patches=new List<Point3>();
            foreach (var tree in trees)
            {
                if (patches.Count>=PatchLimit) break;
                if (patches.Any(p=>DistanceSquared(p.x,p.z,tree.position.x,tree.position.z)<15*15)) continue;
                patches.Add(tree.position);
            }

            var random=new Random(60943);
            var leaves=new List<Leaf>(PatchLimit*LeavesPerPatch);
            foreach (var patch in patches)
            {
                // Irregular pockets beneath selected trees. The radial sampling
                // is denser near the trunk and fades out through the verge.
                float radius=4.2f+(float)random.NextDouble()*2.8f;
                int target=leaves.Count+LeavesPerPatch;
                for (int attempt=0;attempt<LeavesPerPatch*3 && leaves.Count<target;attempt++)
                {
                    double heading=random.NextDouble()*2*Math.PI;
                    float spread=(float)Math.Pow(random.NextDouble(),.72)*radius;
                    float x=patch.x+spread*(float)Math.Cos(heading);
                    float z=patch.z+spread*(float)Math.Sin(heading);
                    if (x<bounds.minX+.4f || x>bounds.maxX-.4f || z<bounds.minZ+.4f || z>bounds.maxZ-.4f) continue;
                    var point=new Point3(x,0,z);
                    if (RaceFeatureRules.DistanceToLane(point,road)<roadClearance ||
                        (pitClearance>0 && RaceFeatureRules.DistanceToLane(point,pit.points)<pitClearance)) continue;
                    if (leaves.Any(leaf=>DistanceSquared(leaf.x,leaf.z,x,z)<.36f*.36f)) continue;
                    float length=.23f+(float)random.NextDouble()*.25f;
                    leaves.Add(new Leaf {x=x,z=z,length=length,width=length*(.40f+(float)random.NextDouble()*.30f),
                        yaw=(float)(random.NextDouble()*2*Math.PI),palette=random.Next(5)});
                }
            }
            return leaves.ToArray();
        }

        private static float DistanceSquared(float ax,float az,float bx,float bz)
        {float x=ax-bx,z=az-bz;return x*x+z*z;}
    }
}
