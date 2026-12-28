using System;
using System.Collections.Generic;
using System.Linq;
using CircuitSuperstars;
using CircuitSuperstars.TrackData;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // Build once, before any light models exist. Many props (including tents,
    // spectators and canopies) only have visuals. They still occupy space.
    internal sealed class OriginalLampSites
    {
        private const float Cell = 12f;
        private readonly Dictionary<long,List<Bounds>> scenery = new Dictionary<long,List<Bounds>>();
        private readonly List<Vector2[]> branches = new List<Vector2[]>();
        internal readonly List<MeshRenderer> posts = new List<MeshRenderer>();
        private readonly string venue;
        private readonly int wallMask;
        private readonly Vector3[] starts;
        private readonly Vector3 sight;

        internal OriginalLampSites(Scene scene, string circuit, int layout, int ground, int walls)
        {
            venue=circuit;
            wallMask = 1 << walls;
            starts=DynamicTrackData.VehicleSpawnMarkers.Select(m=>m.position).ToArray();
            var forward=(starts[0]-starts[starts.Length-1]).normalized;
            var side=Vector3.Cross(forward,Vector3.up).normalized;
            var eye=Vector3.up*53f-side*32f-forward*10f;
            sight=eye/eye.y;
            foreach (var root in scene.GetRootGameObjects())
            {
                foreach (var routes in root.GetComponentsInChildren<TrackRoutes>(true))
                {
                    // Keep the other branches clear even when their race barriers
                    // are disabled, for example Buffalo Hill's dirt shortcut.
                    var points = routes.controlPoints.ToDictionary(p => p.id, p => Flat(routes.transform.TransformPoint(p.localPosition)));
                    for (int i = 0; i < routes.paths.Length; i++)
                    {
                        if (i == layout) continue;
                        var p = routes.paths[i];
                        var ids = p.controlPointIDs;
                        if (ids == null || ids.Length < 2 || ids.Any(id => !points.ContainsKey(id))) continue;
                        var path = ids.Select(id => points[id]).ToList();
                        if (p.isClosed) path.Add(path[0]);
                        branches.Add(path.ToArray());
                    }
                }
                foreach (var r in root.GetComponentsInChildren<MeshRenderer>())
                {
                    if (!r.enabled) continue;
                    if (r.name.StartsWith("Plastic_Pole_Red",StringComparison.Ordinal) &&
                        r.sharedMaterial && r.sharedMaterial.name == "Plastic_Pole_Red_Mat") posts.Add(r);
                    if (r.gameObject.layer == ground) continue;
                    // Generated barrier meshes can wrap an entire hairpin.
                    // Their matching non-trigger colliders define the solid
                    // part, whereas a bounding box would also block the road.
                    if (r.name.StartsWith("cs_sweep_barrier",StringComparison.Ordinal) ||
                        r.name.StartsWith("cs_fence_barrier",StringComparison.Ordinal) ||
                        r.name.StartsWith("cs_wire_fence",StringComparison.Ordinal) ||
                        r.name.StartsWith("cs_object_barrier",StringComparison.Ordinal)) continue;
                    var b = r.bounds;
                    // Broad terrain and fence sweeps have empty space inside
                    // their bounds. Test those with their actual colliders.
                    if (b.size.y < .30f || b.size.x > 46 || b.size.z > 46 || b.size.y > 45) continue;
                    b.Expand(new Vector3(.6f,.15f,.6f));
                    var a=b.min; var z=b.max;
                    for (int x=Index(a.x);x<=Index(z.x);x++)
                    for (int y=Index(a.z);y<=Index(z.z);y++)
                    {
                        var key=Key(x,y);
                        if (!scenery.TryGetValue(key,out var list)) scenery[key]=list=new List<Bounds>();
                        list.Add(b);
                    }
                }
            }
        }

        private static Vector2 Flat(Vector3 p) => new Vector2(p.x,p.z);
        private static int Index(float x) => Mathf.FloorToInt(x / Cell);
        private static long Key(int x,int z) => ((long)x << 32) | (uint)z;

        internal bool ClearOfRoutes(Vector2 point,float minimum)
        {
            // The animated train follows the rail bed east of the Interstate
            // grid. Its moving cars are not a stationary obstacle at race load.
            if (venue=="grand-canyon-track" && Mathf.Abs(point.x + .052f*point.y - 258.3f) < 6f) return false;
            // Flat painted walkways have no volume or colliders. Keep
            // the pedestrian gate, camping lane and apex island open.
            if (venue=="sunny-side-track" && point.y>196 && point.y<218 &&
                Mathf.Abs(point.x-281-(point.y-199)*.36f)<5.2f) return false;
            if (venue=="dirt-oval-track" && point.y>=160 && point.y<169 &&
                point.x>237 && point.x<256) return false;
            if (venue=="whistlevalley-track" && point.x>210 && point.x<227 &&
                point.y>78 && point.y<95) return false;
            foreach (var path in branches)
                if (OriginalCircuitLights.DistanceTo(path,point) < minimum) return false;
            return true;
        }

        private bool Occupied(Bounds volume)
        {
            var a=volume.min; var z=volume.max;
            for (int x=Index(a.x);x<=Index(z.x);x++)
            for (int y=Index(a.z);y<=Index(z.z);y++)
            {
                if (!scenery.TryGetValue(Key(x,y),out var list)) continue;
                foreach (var b in list)
                    if (volume.Intersects(b)) return true;
            }
            return false;
        }

        internal bool Clear(Vector3 position, Quaternion rotation, Bounds model, float scale,
            Vector3 target, Vector2 nearest, bool pit, bool compact)
        {
            // Test the projected housing against the whole staggered grid,
            // even when a tower actually serves an adjacent section of track.
            // The overview looks across the grid as in CaptureOriginalGrid.
            float height=model.size.y*scale;
            float clearance=model.extents.x+1.85f;
            foreach (var start in starts)
            {
                float rise=position.y+height-start.y-.4f;
                if (rise<=0) continue;
                var gap=Flat(start+sight*rise-position);
                if (gap.sqrMagnitude<clearance*clearance) return false;
            }

            var half=model.extents;
            half.y *= scale;
            half += new Vector3(.16f,.04f,.16f);
            var center=position+rotation*new Vector3(model.center.x,half.y+.06f,model.center.z);
            var r=rotation*Vector3.right;
            var f=rotation*Vector3.forward;
            var worldHalf=new Vector3(Mathf.Abs(r.x)*half.x+Mathf.Abs(f.x)*half.z,half.y,
                Mathf.Abs(r.z)*half.x+Mathf.Abs(f.z)*half.z);
            if (compact)
            {
                // Slim twin on the protected side of an actual track wall.
                // Keep the full head clearance as well as the slender foot.
                var shaft=new Vector3(.34f,half.y,.34f);
                float lid=1.12f*scale;
                var cap=center+Vector3.up*(half.y-lid);
                var headBox=new Vector3(worldHalf.x,lid,worldHalf.z);
                if (Occupied(new Bounds(center,2*shaft)) || Occupied(new Bounds(cap,2*headBox))) return false;
                if (Physics.CheckBox(center,shaft,rotation,wallMask,QueryTriggerInteraction.Ignore) ||
                    Physics.CheckBox(cap,new Vector3(half.x,lid,half.z),rotation,wallMask,QueryTriggerInteraction.Ignore)) return false;
            }
            else
            {
                if (Occupied(new Bounds(center,2*worldHalf))) return false;
                if (Physics.CheckBox(center,half,rotation,wallMask,QueryTriggerInteraction.Ignore)) return false;
            }
            var outward=Flat(position)-nearest;
            if (!pit && outward.sqrMagnitude<20*20)
            {
                var away=new Vector3(outward.x,0,outward.y).normalized;
                var origin=position+Vector3.up*.55f;
                bool shield=Physics.Raycast(origin,-away,outward.magnitude,wallMask,QueryTriggerInteraction.Ignore) ||
                    Physics.Raycast(origin-away*outward.magnitude,away,outward.magnitude,wallMask,QueryTriggerInteraction.Ignore);
                if (!shield && (outward.sqrMagnitude<16*16 ||
                    Physics.Raycast(origin,away,6f,wallMask,QueryTriggerInteraction.Ignore))) return false;
            }
            // The ground field itself cannot cast a shadow. Reject a blocked
            // central beam at load time, including non-colliding roofs.
            var head=position+Vector3.up*(model.size.y*scale*.86f);
            var aim=target+Vector3.up*.45f;
            return ClearBeam(head,aim);
        }

        internal bool ClearBeam(Vector3 head,Vector3 aim)
        {
            if (Physics.Linecast(head,aim,wallMask,QueryTriggerInteraction.Ignore)) return false;
            Vector3 span=aim-head;
            var ray=new Ray(head,span.normalized);
            var length=span.magnitude;
            var low=Vector3.Min(head,aim); var high=Vector3.Max(head,aim);
            for (int x=Index(low.x);x<=Index(high.x);x++)
            for (int z=Index(low.z);z<=Index(high.z);z++)
            {
                if (!scenery.TryGetValue(Key(x,z),out var list)) continue;
                foreach (var b in list)
                    if (b.IntersectRay(ray,out float hit) && hit>=0 && hit<length-.5f) return false;
            }
            return true;
        }
    }
}
