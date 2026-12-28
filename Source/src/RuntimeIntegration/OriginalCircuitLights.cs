using System;
using System.Collections.Generic;
using System.Linq;
using CircuitSuperstars;
using CircuitSuperstars.TrackData;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // Original circuits keep their own scenery, route, ground and lighting rig.
    // Wait until native path selection has activated the right barriers and pit lane.
    [HarmonyPatch(typeof(DynamicTrackData), nameof(DynamicTrackData.Initialize))]
    internal static class OriginalLightBootstrap
    {
        private static void Postfix(int pathIndex)
        {
            var game = GameStateManager.Instance;
            if (PrivateTrackCapability.PhysicsOnly || WindowsTestGuard.VerifiedStandaloneProvider == null ||
                game == null || !OriginalRaceGrid.Supports(game.ActiveTrackDescriptorID, pathIndex)) return;
            try { OriginalCircuitLights.Install(game.ActiveTrackDescriptorID, pathIndex); }
            catch (Exception e) { FeatureLog.Source.LogWarning("Original circuit lights unavailable: " + e); }
        }
    }

    [HarmonyPatch(typeof(PitCrew), "Start")]
    internal static class OriginalCrewLighting
    {
        private static void Prefix(PitCrew __instance) => OriginalCircuitLights.RegisterCrew(__instance);
    }

    internal sealed class OriginalCircuitLights : MonoBehaviour
    {
        private sealed class Fixture
        {
            internal CircuitFloodlights.Model model;
            internal Mesh mesh;
            internal Material[] paints;
            internal float radius;
        }
        private readonly List<UnityEngine.Object> assets = new List<UnityEngine.Object>();
        private readonly List<Vector2> mounts = new List<Vector2>();
        private readonly Dictionary<string, Fixture> fixtures = new Dictionary<string, Fixture>();
        private static readonly int[] sides = { 1, -1 };
        private Vector2[] route, lane, boxes, grid;
        private Vector2[][] pitAreas;
        private float pitClearance = float.PositiveInfinity;
        private int ground, walls, layout;
        private string circuit;
        private CircuitFloodlights lights;
        private Shader shader;
        private static OriginalCircuitLights active;

        internal static void RegisterCrew(PitCrew crew)
        {
            if (active && active.gameObject.scene == crew.gameObject.scene) active.lights.RegisterCrew(crew);
        }

        internal static void Install(string id, int index)
        {
            var scene = DynamicTrackData.VehicleSpawnMarkers[0].gameObject.scene;
            if (active && active.gameObject.scene == scene && active.circuit == id && active.layout == index) return;
            if (active) { active.gameObject.SetActive(false); Destroy(active.gameObject); }
            var root = new GameObject("CSE race lighting");
            SceneManager.MoveGameObjectToScene(root, scene);
            var owner = root.AddComponent<OriginalCircuitLights>();
            owner.circuit = id;
            owner.layout = index;
            try
            {
                owner.Build();
                active = owner;
            }
            catch { root.SetActive(false); Destroy(root); throw; }
        }

        private static Vector2 XZ(Vector3 p) => new Vector2(p.x, p.z);
        private static Vector3 World(Vector2 p, float y) => new Vector3(p.x, y, p.y);
        // A sloping kerb can receive light even when it cannot support a lamp.
        private float Elevation(float x, float z) => GroundHeight(x, z, .65f);
        private float LightHeight(float x, float z) => GroundHeight(x, z, 0);
        private float GroundHeight(float x, float z, float minNormal)
        {
            if (Physics.Raycast(new Vector3(x, 150, z), Vector3.down, out var hit, 300, 1 << ground,
                QueryTriggerInteraction.Ignore) && hit.normal.y > minNormal) return hit.point.y;
            return float.NaN;
        }

        private void Build()
        {
            ground = LayerMask.NameToLayer("Ground");
            walls = LayerMask.NameToLayer("Static Environment");
            shader = Shader.Find("Universal Render Pipeline/Lit");
            lights = gameObject.AddComponent<CircuitFloodlights>();
            route = DynamicTrackData.ProgressSpline.pointPositions;
            var pits = DynamicTrackData.PitLaneData;
            lane = pits?.PitLaneProgressSpline.pointPositions ?? Array.Empty<Vector2>();
            boxes = pits?.PitCrewSpawnMarkers.Select(m => XZ(m.position)).ToArray() ?? Array.Empty<Vector2>();
            grid = DynamicTrackData.VehicleSpawnMarkers.Select(t => XZ(t.position)).ToArray();
            // These are the native speed-limiter and pit-area triggers in world XZ.
            // They include the entry, exit and apron between individual crew markers.
            pitAreas = gameObject.scene.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<PitLaneArea>())
                .SelectMany(area => area.GetComponentsInChildren<Polygon2DComponent>())
                .Select(p => p.polygon.points).Where(p => p != null && p.Length >= 3).ToArray();
            if (boxes.Length > 0 && pitAreas.Length == 0)
                throw new InvalidOperationException("No native pit exclusion polygons.");
            Physics.SyncTransforms();
            sites=new OriginalLampSites(gameObject.scene,circuit,layout,ground,walls);
            var samples=new List<Probe>();
            // Fixtures face down their local -Z axis. Line the back of the stalls
            // first, before trying either side of the track for the taller banks.
            for (int i = 0; i < boxes.Length; i++)
            {
                Vector2 along = (boxes[Math.Min(i+1, boxes.Length-1)] - boxes[Math.Max(i-1, 0)]).normalized;
                Vector2 side = new Vector2(-along.y, along.x);
                if (DistanceTo(lane, boxes[i]+side) < DistanceTo(lane, boxes[i]-side)) side = -side;
                TryMount(boxes[i], side, true, false);
            }
            int pitCount = mounts.Count;
            float length = 0;
            for (int i = 1; i < route.Length; i++) length += Vector2.Distance(route[i-1],route[i]);
            int count = Mathf.Max(1, Mathf.CeilToInt(length / 13f));
            float step = length / count, next = step * .5f;
            int number = 0;
            for (int i = 1; i < route.Length; i++)
            {
                Vector2 segment = route[i] - route[i-1];
                float size = segment.magnitude;
                Vector2 tangent = segment.normalized;
                for (; next < size; next += step)
                {
                    var target = route[i-1] + next * tangent;
                    var side = new Vector2(-tangent.y, tangent.x);
                    if ((number++ & 1) != 0) side = -side;
                    // Leave room for the front row of the grandstand and the camera
                    // looking across the start. Shift along the verge at tight corners.
                    bool onGrid = grid.Any(p => (p-target).sqrMagnitude < 100);
                    bool tower = number % 4 == 0 || onGrid;
                    TryMount(target,side,false,tower,onGrid);
                    samples.Add(new Probe {point=target,side=side,grid=onGrid});
                }
                next -= size;
            }
            CheckCoverage(samples);
            if (sites.posts.Count>0)
                gameObject.AddComponent<OriginalPostLighting>().Register(sites.posts,lights,assets.Add);
            sites=null;
            evidence.Clear();
            if (mounts.Count == pitCount) throw new InvalidOperationException("No clear trackside lamp positions.");
            var min = new Vector2(mounts.Min(p=>p.x), mounts.Min(p=>p.y)) - Vector2.one * 55;
            var span = new Vector2(mounts.Max(p=>p.x), mounts.Max(p=>p.y)) - min + Vector2.one * 55;
            lights.OriginalRoad=route;
            lights.BuildField(ground, walls, min, Mathf.Max(span.x,span.y), assets.Add, LightHeight);
            FeatureLog.Source.LogInfo($"Original lights {circuit}/{layout}: track={mounts.Count-pitCount}/{count}, pits={pitCount}/{boxes.Length}, scene={gameObject.scene.name}, pit polygons={pitAreas.Length}, minimum fixture clearance={pitClearance:F2}, placement=survey-v3");
        }

        internal static float DistanceTo(Vector2[] path, Vector2 point) => DistanceTo(path,point,out _);

        private static float DistanceTo(Vector2[] path, Vector2 point, out Vector2 nearest)
        {
            nearest=point;
            float best = float.MaxValue;
            for (int i = 1; i < path.Length; i++)
            {
                Vector2 v = path[i] - path[i-1], p = point - path[i-1];
                float t = Mathf.Clamp01(Vector2.Dot(p, v) / Mathf.Max(.001f, v.sqrMagnitude));
                float dist=(p-t*v).sqrMagnitude;
                if (dist<best) { best=dist; nearest=path[i-1]+t*v; }
            }
            return Mathf.Sqrt(best);
        }

        // Signed-distance test against each closed, possibly concave polygon.
        // Reject the complete horizontal outline of the housing and foot, even
        // if the centre is on the safe side of the paint. Never add colliders.
        private float PitClearance(Vector2 point, float radius)
        {
            float nearest = float.PositiveInfinity;
            foreach (var area in pitAreas)
            {
                bool inside = false;
                Vector2 a = area[area.Length - 1];
                foreach (var b in area)
                {
                    var edge = b-a;
                    var offset = point-a;
                    if ((a.y > point.y) != (b.y > point.y) && offset.x < edge.x * offset.y / edge.y)
                        inside = !inside;
                    float t = Mathf.Clamp01(Vector2.Dot(offset,edge) / Mathf.Max(.000001f,edge.sqrMagnitude));
                    nearest = Mathf.Min(nearest, (offset - t*edge).sqrMagnitude);
                    a = b;
                }
                if (inside) return -radius;
            }
            return Mathf.Sqrt(nearest) - radius;
        }

        private static readonly int[] shifts = {0, 4, -4, 8, -8, 12, -12};
        private OriginalLampSites sites;
        private readonly List<object> evidence = new List<object>();
        private readonly bool audit = Environment.GetEnvironmentVariable("CSE_TEST_FULL_NIGHT") == "1";
        private struct Probe
        {
            internal Vector2 point, side;
            internal bool grid;
        }

        private bool TryMount(Vector2 target, Vector2 side, bool pit, bool stadium, bool onGrid = false, bool compact = false)
        {
            float baseY = Elevation(target.x,target.y);
            if (float.IsNaN(baseY)) return false;
            var aim=World(target,baseY);
            var along=new Vector2(-side.y,side.x);
            // Prefer the short throw. A longer setback is useful only if the
            // full base, housing and central beam are all clear at that site.
            int start=compact ? 9 : pit ? 5 : onGrid ? 16 : 13;
            int limit=compact ? 18 : pit ? 38 : 46;
            for (int band=start;band<=limit;band+=5)
            foreach (int shift in shifts)
            {
                if (pit && Math.Abs(shift)>8) break;
                if (!compact && Math.Abs(shift)>4 && band<20) break;
                for (int offset=band;offset<band+5 && offset<=limit;offset++)
                foreach (int sign in sides)
                {
                    if (pit && sign<0) continue;
                    var point=target+side*(sign*offset)+along*shift;
                    if (Place(point,aim,pit,compact,stadium,offset)) return true;
                }
            }
            if (!pit && !compact) return TryMount(target,side,false,false,onGrid,true);
            return false;
        }

        private bool Place(Vector2 point,Vector3 aim,bool pit,bool compact,bool stadium,float offset,bool highMast=false)
        {
            var target=XZ(aim);
            float baseY=aim.y;
            if (TooClose(mounts,point,compact?5:7) || TooClose(grid,point,pit?7:compact?6.5f:12) ||
                DistanceTo(lane,point)<7 || DistanceTo(boxes,point)<(pit?4:7)) return false;
            float road=DistanceTo(route,point,out var nearest);
            float minimum=compact?8.75f:12.5f;
            if (road<minimum || !sites.ClearOfRoutes(point,minimum)) return false;
            bool low=pit && offset<=9;
            bool tall=!compact && (stadium || offset>=15);
            var fixture=GetFixture(low ? "04_Pit" : tall ? "02_Stadium" : "01_Twin");
            float width=highMast?.56f:compact?.46f:1f;
            float margin=PitClearance(point,width*fixture.radius);
            if (margin<.6f) return false;
            float y=Elevation(point.x,point.y);
            if (float.IsNaN(y) || Mathf.Abs(y-baseY)>(low?1.6f:6f)) return false;
            var position=World(point,y);
            var rotation=Quaternion.LookRotation(World(point-target,0));
            float scale=highMast?Mathf.Clamp(offset/16f,1.4f,2f):tall?Mathf.Clamp(offset/18f,1,1.85f):1;
            var bounds=fixture.mesh.bounds;
            bounds.size=Vector3.Scale(bounds.size,new Vector3(width,1,width));
            var local=bounds.center;
            bounds.center=new Vector3(local.x*width,local.y,local.z*width);
            if (!sites.Clear(position,rotation,bounds,scale,aim,nearest,pit,compact)) return false;
            // A single ray can land on a cliff lip. Check the outside
            // feet before committing a broad lattice tower.
            if (tall)
            {
                var foot=rotation*Vector3.right*1.25f;
                if (!Supported(position+foot,y) || !Supported(position-foot,y)) return false;
            }
            Add(fixture,position,rotation,scale,aim,width);
            pitClearance=Mathf.Min(pitClearance,margin);
            mounts.Add(point);
            if (audit) evidence.Add(new {x=point.x,y,z=point.y,pit,road,scale,width,
                type=fixture.model.name,tx=target.x,tz=target.y});
            return true;
        }

        private bool Supported(Vector3 foot,float y)
        {
            float hit=Elevation(foot.x,foot.z);
            return !float.IsNaN(hit) && Mathf.Abs(hit-y)<.45f;
        }

        private static bool TooClose(IList<Vector2> points,Vector2 point,float clearance)
        {
            for (int i=0;i<points.Count;i++)
                if ((points[i]-point).sqrMagnitude<clearance*clearance) return true;
            return false;
        }

        private float Measure(Vector2 p)
        {
            float y=Elevation(p.x,p.y);
            return float.IsNaN(y) ? 0 : lights.Strength(World(p,y));
        }

        // Dense woodland and continuous grandstands may block both normals.
        // Search an arc along the approach and exit, always aiming back at
        // the actual dark sample rather than translating the beam with the mast.
        private bool Fill(Vector2 p,Vector2 normal)
        {
            float y=Elevation(p.x,p.y);
            if (float.IsNaN(y)) return false;
            var aim=World(p,y);
            if (lights.Spread(aim,sites) && lights.Strength(aim)>=.36f) return true;
            var along=new Vector2(-normal.y,normal.x);
            for (int radius=9;radius<=61;radius+=radius<20?1:3)
            {
                bool compact=radius<25;
                int divisions=radius<20?18:28;
                for (int i=0;i<divisions;i++)
                {
                    float angle=((i+1)/2)*(i%2==0?-1:1)*Mathf.PI/divisions;
                    var vector=radius*(normal*Mathf.Cos(angle)+along*Mathf.Sin(angle));
                    if (Place(p+vector,aim,false,compact,true,radius) ||
                        Place(p-vector,aim,false,compact,true,radius)) return true;
                }
            }
            return false;
        }

        // Narrow gaps between trees can fit a twin mast but not a stadium
        // tower. Search at smaller intervals and lift only the narrow fixture.
        private void Reach(Vector2 point)
        {
            float y=Elevation(point.x,point.y);
            if (float.IsNaN(y)) return;
            var aim=World(point,y);
            if (lights.Strength(aim)>=.20f) return;
            for (int radius=10;radius<=56;radius+=2)
            {
                int divisions=4*radius;
                for (int k=0;k<divisions;k++)
                {
                    float theta=2*Mathf.PI*k/divisions;
                    var p=point+new Vector2(Mathf.Cos(theta),Mathf.Sin(theta))*radius;
                    if (Place(p,aim,false,true,false,radius,true)) return;
                }
            }
        }

        private void CheckCoverage(List<Probe> samples)
        {
            // Probe the centre and both racing lanes. A skipped target can
            // already be covered by a neighbouring bank. Fill actual dips.
            foreach (var sample in samples)
            {
                var p=sample.point;
                if (Measure(p)<.38f || Measure(p+sample.side*3)<.23f || Measure(p-sample.side*3)<.23f)
                    Fill(p,sample.side);
            }
            foreach (var p in grid)
                if (Measure(p)<.32f) Fill(p,Vector2.right);
            foreach (var p in boxes)
                if (Measure(p)<.40f) Fill(p,Vector2.right);
            foreach (var sample in samples)
            {
                var p=sample.point;
                if (Measure(p+sample.side*3)<.12f) Fill(p+sample.side*3,sample.side);
                if (Measure(p-sample.side*3)<.12f) Fill(p-sample.side*3,sample.side);
            }
            // Check between the nominal 13 m stations too. At direction
            // changes those are the points most likely to miss both cones.
            for (int i=0;i<samples.Count;i++)
            {
                var s=samples[i];
                var mid=(s.point+samples[(i+1)%samples.Count].point)*.5f;
                if (Measure(mid)<.2f) Fill(mid,s.side);
            }
            for (int i=0;i<samples.Count;i++)
            {
                Reach(samples[i].point);
                Reach((samples[i].point+samples[(i+1)%samples.Count].point)*.5f);
            }
            foreach (var p in boxes) Reach(p);
            foreach (var p in grid) Reach(p);
            if (!audit) return;
            var result=new {
                track=circuit,path=layout,fixtures=evidence,
                grid=grid.Select(Measure).ToArray(),stalls=boxes.Select(Measure).ToArray(),
                samples=samples.Select((s,i)=>new {x=s.point.x,z=s.point.y,c=Measure(s.point),
                    valid=!float.IsNaN(Elevation(s.point.x,s.point.y)),
                    leftValid=!float.IsNaN(Elevation(s.point.x+3*s.side.x,s.point.y+3*s.side.y)),
                    rightValid=!float.IsNaN(Elevation(s.point.x-3*s.side.x,s.point.y-3*s.side.y)),
                    mid=Measure((s.point+samples[(i+1)%samples.Count].point)*.5f),
                    a=Measure(s.point+3*s.side),b=Measure(s.point-3*s.side)}).ToArray()
            };
            FeatureLog.Source.LogInfo("Original lighting survey "+Newtonsoft.Json.JsonConvert.SerializeObject(result));
        }

        private Fixture GetFixture(string type)
        {
            if (!fixtures.TryGetValue(type, out var fixture))
            {
                fixture = new Fixture { model = CircuitFloodlights.Models.Single(m => m.name == type) };
                ProofSceneGeometry.LoadSceneryAsset(fixture.model.mesh,shader,assets.Add,out fixture.mesh,out var vertices,out fixture.paints);
                fixture.radius = Mathf.Sqrt(vertices.Max(v => v.x*v.x + v.z*v.z));
                fixtures.Add(type, fixture);
            }
            return fixture;
        }

        private void Add(Fixture fixture, Vector3 position, Quaternion rotation, float scale, Vector3 aim, float width)
        {
            var mount = new GameObject(fixture.model.name);
            mount.layer = walls;
            mount.transform.SetParent(transform, false);
            mount.transform.localScale=new Vector3(width,scale,width);
            mount.transform.SetPositionAndRotation(position - Vector3.up*fixture.mesh.bounds.min.y, rotation);
            mount.AddComponent<MeshFilter>().sharedMesh = fixture.mesh;
            var renderer = mount.AddComponent<MeshRenderer>();
            renderer.sharedMaterials = fixture.paints;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            lights.AddBank(fixture.model,mount.transform,fixture.paints,ground,circuit,aim);
        }

        private void OnDestroy()
        {
            if (ReferenceEquals(active,this)) active = null;
            foreach (var asset in assets) if (asset) Destroy(asset);
        }
    }
}
