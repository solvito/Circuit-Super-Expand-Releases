using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace CircuitSuperExpand.TrackFormat
{
    // Versioned driving-layout identity, independent of package byte integrity.
    public static class TrackLayoutIdentity
    {
        public static string Compute(TrackData data)
        {
            if(data==null)throw new ArgumentNullException(nameof(data));
            return Hash(w=>{
                w.Write("CSE driving layout 1");w.Write(data.closed);F(w,data.roadWidth);w.Write(data.surfaceId??"");
                Points(w,data.centreline);
                Array(w,data.checkpoints,(a,c)=>{a.Write(c.pointIndex);Point(a,c.begin);Point(a,c.end);});
                Array(w,data.spawns,Spawn);
                var f=data.features;w.Write(f!=null);
                if(f!=null)
                {
                    Rect(w,f.groundBounds);Rect(w,f.recoveryBounds);Spawn(w,f.lapRestart);
                    Sorted(w,f.recoveryLoops,(a,l)=>Points(a,l.points));
                    Sorted(w,(f.objects??new PrimitivePlacement[0]).Where(DrivingObject).ToArray(),(a,o)=>{
                        a.Write(o.kind);Point(a,o.position);Point(a,o.size);F(a,Angle(o.yaw));Points(a,o.barrierProfile);
                        bool ramp=KerbRampBuilder.Enabled(o);a.Write(ramp);
                        if(ramp){F(a,o.kerbProfile.startHeight);F(a,o.kerbProfile.endHeight);Points(a,o.kerbProfile.outline);}
                        if (KerbRampBuilder.HasRoof(o)) Array(a, o.kerbProfile.roofPlanes, F);
                        if(o.kind=="limit-post")Group(a,o.id);
                    });
                    // Surface ordering is significant where patches overlap.
                    Array(w,f.surfacePatches,(a,p)=>{a.Write(p.surfaceId??"");Point(a,p.position);F(a,p.width);F(a,p.length);F(a,Angle(p.yaw));});
                }
                var race=data.raceFeatures;
                Sorted(w,race==null?null:race.cutZones,(a,z)=>{Point(a,z.position);F(a,z.width);F(a,z.length);F(a,Angle(z.yaw));F(a,z.slowdownSeconds);F(a,z.lapTimePenalty);Group(a,z.id);});
                var pit=race==null?null:race.pitLane;bool active=pit!=null&&pit.enabled;w.Write(active);
                if(active){F(w,pit.width);Points(w,pit.points);Array(w,pit.stalls,Spawn);w.Write(pit.entryPointIndex);w.Write(pit.exitPointIndex);}
                if (data.elevation?.Length > 0)
                {
                    w.Write("elevation 1");
                    Array(w,data.elevation,(a,k)=>{F(a,k.fraction);F(a,k.height);});
                }
                // Preserve legacy hashes for untouched cone setups. Once a cone
                // is overridden, record the remaining moving obstacles.
                if (f != null && f.objects != null && f.objects.Any(o => o != null && o.kind == "native-cone" && o.physics == PropPhysics.None))
                {
                    w.Write("cone physics overrides");
                    Sorted(w,f.objects.Where(o=>o!=null&&o.kind=="native-cone"&&FeatureRules.EffectivePropPhysics(o)==PropPhysics.Movable).ToArray(),
                        (a,o)=>{Point(a,o.position);Point(a,o.size);F(a,Angle(o.yaw));});
                }
            });
        }
        private static bool DrivingObject(PrimitivePlacement p)
        {return p!=null&&(p.kind=="limit-post"||FeatureRules.EffectivePropPhysics(p)==PropPhysics.Solid);}
        private static float Angle(float value){value%=360;return value<0?value+360:value;}
        private static void Group(BinaryWriter w,string id){string group;w.Write(PenaltyContactRules.TryGroup(id,out group)?group:"");}
        private static void F(BinaryWriter w,float v){w.Write(v==0?0f:v);}
        private static void Point(BinaryWriter w,Point3 p){F(w,p.x);F(w,p.y);F(w,p.z);}
        private static void Spawn(BinaryWriter w,Spawn p){Point(w,p.position);F(w,Angle(p.yaw));}
        private static void Rect(BinaryWriter w,RectXZ r){w.Write(r!=null);if(r!=null){F(w,r.minX);F(w,r.minZ);F(w,r.maxX);F(w,r.maxZ);}}
        private static void Points(BinaryWriter w,Point3[] p){Array(w,p,Point);}
        private static void Array<T>(BinaryWriter w,T[] values,Action<BinaryWriter,T> write)
        {w.Write(values==null?0:values.Length);if(values!=null)foreach(var v in values)write(w,v);}
        private static void Sorted<T>(BinaryWriter w,T[] values,Action<BinaryWriter,T> write)
        {Array(w,(values??new T[0]).Select(v=>Hash(a=>write(a,v))).OrderBy(v=>v,StringComparer.Ordinal).ToArray(),(a,v)=>a.Write(v));}
        private static string Hash(Action<BinaryWriter> write)
        {using(var s=new MemoryStream())using(var w=new BinaryWriter(s,Encoding.UTF8)){write(w);w.Flush();using(var sha=SHA256.Create())return BitConverter.ToString(sha.ComputeHash(s.ToArray())).Replace("-","").ToLowerInvariant();}}

        // Frozen migration table: each row was derived from hash-verified saved
        // package bytes. Unknown legacy revisions never inherit another layout.
        private static readonly Lazy<string[][]> legacy=new Lazy<string[][]>(()=>{
            using(var s=typeof(TrackLayoutIdentity).Assembly.GetManifestResourceStream("CircuitSuperExpand.LegacyLayouts"))
            {
                if(s==null)return new string[0][];
                using(var r=new StreamReader(s))return r.ReadToEnd().Split('\n').Where(l=>!string.IsNullOrWhiteSpace(l)&&!l.StartsWith("#",StringComparison.Ordinal))
                    .Select(l=>l.TrimEnd('\r').Split('\t')).Where(v=>v.Length==3).ToArray();
            }
        });
        public static string LegacyLayout(string track,string content)
        {return legacy.Value.Where(v=>v[0]==track&&v[1]==content).Select(v=>v[2]).SingleOrDefault();}
        public static string[] LegacyContents(string track,string layout)
        {return legacy.Value.Where(v=>v[0]==track&&LearningLayout(track,v[2])==LearningLayout(track,layout)&&layout!=null).Select(v=>v[1]).ToArray();}
        // Exact reviewed revisions with unchanged racing geometry. This does not
        // ignore collidable scenery generally or change package/layout hashes.
        private static readonly Lazy<string[][]> learningCompatibility=new Lazy<string[][]>(()=>
            ReadCompatibility("CircuitSuperExpand.WallHeightLayouts")
                .Concat(ReadCompatibility("CircuitSuperExpand.SceneryLayouts"))
                .Concat(kerbCompatibility.Value).ToArray());
        private static readonly Lazy<string[][]> kerbCompatibility = new Lazy<string[][]>(() =>
            ReadCompatibility("CircuitSuperExpand.KerbLayouts"));
        private static readonly Lazy<string[][]> routeCompatibility = new Lazy<string[][]>(() =>
            ReadCompatibility("CircuitSuperExpand.RouteLayouts"));
        private static string[][] ReadCompatibility(string resource)
        {
            using(var s=typeof(TrackLayoutIdentity).Assembly.GetManifestResourceStream(resource)) {
                if(s==null)return new string[0][];
                using(var r=new StreamReader(s))return r.ReadToEnd().Split('\n').Where(l=>!string.IsNullOrWhiteSpace(l)&&!l.StartsWith("#",StringComparison.Ordinal))
                    .Select(l=>l.TrimEnd('\r').Split('\t')).Where(v=>v.Length==3).ToArray();
            }
        }
        private static string LearningLayout(string track,string layout)
        {
            if(layout==null)return null;
            var seen=new HashSet<string>();
            while(seen.Add(layout)) {
                var previous=learningCompatibility.Value.Where(v=>v[0]==track&&v[2]==layout).Select(v=>v[1]).SingleOrDefault();
                if(previous==null)return layout;
                layout=previous;
            }
            throw new InvalidDataException("Cyclic learning layout compatibility.");
        }
        public static string[] CompatibleLayouts(string track,string layout)
        {
            if(layout==null)return new string[0];
            string canonical=LearningLayout(track,layout);
            return learningCompatibility.Value.Where(v=>v[0]==track).SelectMany(v=>new[]{v[1],v[2]})
                .Concat(new[]{layout}).Where(v=>LearningLayout(track,v)==canonical).Distinct().ToArray();
        }
        public static string LearningRevision(string track,string content,string layout)
        {return LearningLayout(track,layout??LegacyLayout(track,content))??content;}
        public static bool Compatible(string track,string content,string layout,string oldContent,string oldLayout)
        {return oldLayout!=null?LearningLayout(track,oldLayout)==LearningLayout(track,layout):oldContent==content||LearningLayout(track,LegacyLayout(track,oldContent))==LearningLayout(track,layout)&&layout!=null&&LegacyLayout(track,oldContent)!=null;}

        // A reviewed route transfer carries geometry only. Callers still check
        // all native splines against the current car, gates and scene features.
        public static bool CompatibleAiRoute(string track, string content, string layout, string oldContent, string oldLayout)
        {
            if (Compatible(track, content, layout, oldContent, oldLayout)) return true;
            string source = LearningLayout(track, oldLayout ?? LegacyLayout(track, oldContent));
            var targets = KerbLineage(track, layout).ToArray();
            return source != null && layout != null && routeCompatibility.Value.Any(row => row[0] == track
                && LearningLayout(track, row[1]) == source && targets.Contains(row[2]));
        }
        public static bool ReviewedAiRouteTransfer(string track, string layout, string acceptedLayout)
        {
            var targets = KerbLineage(track, layout).ToArray();
            return routeCompatibility.Value.Any(row => row[0] == track && row[1] == acceptedLayout &&
                targets.Contains(row[2]));
        }

        // Retain the exact predecessor's AI selection across a reviewed kerb
        // revision while passing the current physical layout to route validation.
        public static string KerbBaseline(string track, string layout)
        {
            return kerbCompatibility.Value.Where(row => row[0] == track && row[2] == layout)
                .Select(row => row[1]).SingleOrDefault() ?? layout;
        }

        public static IEnumerable<string> KerbLineage(string track, string layout)
        {
            var seen = new HashSet<string>();
            while (seen.Add(layout))
            {
                yield return layout;
                string predecessor = KerbBaseline(track, layout);
                if (predecessor == layout) yield break;
                layout = predecessor;
            }
            throw new InvalidDataException("Cyclic kerb layout compatibility.");
        }
    }
}
