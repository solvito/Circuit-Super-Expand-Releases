using System;
using System.Linq;
using CircuitSuperExpand.TrackFormat;
using CircuitSuperstars;
using CircuitSuperstars.TrackData;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    public sealed partial class ProofSceneGeometry
    {
        internal PitAiApproach PitApproach { get; private set; }
        internal CCRSpline2D PitApproachSpline { get; private set; }
        internal PitAiExit PitExit { get; private set; }
        internal CCRSpline2D PitExitSpline { get; private set; }
        internal MeshCollider PitRoadCollider { get; private set; }

        private void BuildRaceFeatures(CircuitSuperExpand.TrackFormat.TrackData data, RoadRibbonMesh mainRoad, int groundLayer)
        {
            var features = data.raceFeatures;
            if (features == null) return;
            int raceLayer = LayerMask.NameToLayer("RaceSystems");
            foreach (var zone in features.cutZones)
            {
                var obj = Child("Track limits - " + zone.id, Root.transform);
                obj.layer = raceLayer;
                obj.transform.localPosition = V(elevation?.Lift(zone.position) ?? zone.position) + Vector3.up * 2;
                obj.transform.localRotation = Quaternion.Euler(0, zone.yaw, 0);
                var box = obj.AddComponent<BoxCollider>();
                box.isTrigger = true; box.size = new Vector3(zone.width, 8, zone.length);
                var trigger = obj.AddComponent<PenaltyTrigger>();
                trigger.speedLimiterDuration = zone.slowdownSeconds;
                trigger.lapTimePenalty = zone.lapTimePenalty;
                trigger.penaltyType = PenaltyManager.PenaltyType.TrackLimits;
                trigger.triggerOnlyOncePerRespawn = false;
                BindPenaltyGroup(trigger,zone.id);
            }
            var pit = features.pitLane;
            if (pit == null || !pit.enabled) return;
            // Shared miter vertices prevent grass wedges at curved pit joins.
            // The mesh uses the same height, material and world-space UVs as the road.
            var ribbon=pitSurface;
            var mesh=Own(new Mesh {name="CSE joined flared pit road"});
            mesh.vertices=ribbon.Vertices.Select(V).ToArray();mesh.triangles=ribbon.Triangles;
            mesh.RecalculateNormals();mesh.RecalculateBounds();SurfaceMeshChannels(mesh);
            var road=Child("Continuous pit tarmac",Root.transform);road.layer=groundLayer;
            road.AddComponent<MeshFilter>().sharedMesh=mesh;
            road.AddComponent<MeshRenderer>().sharedMaterial=SurfaceMaterial(data.surfaceId);
            PitRoadCollider = road.AddComponent<MeshCollider>();
            PitRoadCollider.sharedMesh = mesh;
            road.AddComponent<DrivingSurfaceMaterialComponent>().surfaceMaterialDescriptor=Surface(data.surfaceId);
            AttachSurfaceImpact(road, data.surfaceId);
            var area = Child("Pit lane - native speed limiter", Root.transform);
            area.layer = raceLayer;
            area.AddComponent<Polygon2DTriggerSet>();
            area.AddComponent<PitLaneArea>().isSpeedLimiter = true;
            var limiter = PitRoadBuilder.LimiterAreas(data, pit, mainRoad, out int limiterFirst);
            for (int i = 0; i < limiter.Length; i++)
            {
                var span = limiter[i];
                var corners = AddAreaBox(area, V(span.Center), span.Width, span.Length, span.Yaw);
                if (!physicsOnly && i == 0)
                {
                    // Corners 0 and 3 are the upstream edge of the native limiter.
                    var left = new Point3(corners[0].x - WorldOrigin.x, 0, corners[0].y - WorldOrigin.z);
                    var right = new Point3(corners[3].x - WorldOrigin.x, 0, corners[3].y - WorldOrigin.z);
                    var paint = PitRoadBuilder.BuildEntryLine(ribbon, left, right);
                    if (paint.triangles.Length > 0)
                        DetailObject("Pit lane entry line", paint, RoadLinePaint());
                }
            }
            var markers = Child("Twelve native pit crew markers", Root.transform).AddComponent<PitCrewSpawnMarkerList>();
            markers.markers = pit.stalls.Select((stall, index) => {
                var t = Child("Pit box " + (index+1), markers.transform).transform;
                t.localPosition=V(elevation?.Lift(stall.position) ?? stall.position);
                t.localRotation=Quaternion.Euler(0,stall.yaw,0);
                return t;
            }).ToArray();
            var entry = Child("Native pit entry", Root.transform);
            entry.layer = raceLayer; entry.AddComponent<Polygon2DTriggerSet>();
            var entryTrigger = entry.AddComponent<RacerAiPitLaneEntryTrigger>();
            PitApproach = new PitAiApproach(data, pit, limiterFirst);
            foreach (var part in PitRoadBuilder.AiEntryTriggerAreas(data, pit, limiterFirst, PitApproach))
                AddAreaBox(entry, V(part.Center), part.Width, part.Length, part.Yaw);
            // AI targets can look across either join. Native progress and
            // checkpoint recovery continue using the authored pit spline.
            var approach = PitApproach.MainApproach.Select(V).ToArray();
            PitApproachSpline = CreatePitTargetSpline(approach.Concat(pit.points.Skip(1).Select(V)).ToArray());
            PitExit = new PitAiExit(data, pit, limiterFirst + limiter.Length - 1);
            PitExitSpline = CreatePitTargetSpline(pit.points.Concat(PitExit.MainContinuation).Select(V).ToArray());
            int firstId=preparedPoints.Length+1;
            var handles = new[] { V(pit.points[0])*2-V(pit.points[1]) }
                .Concat(pit.points.Select(V)).Concat(new[] { V(pit.points[pit.points.Length-1])*2-V(pit.points[pit.points.Length-2]) }).ToArray();
            if(elevation!=null)
                for(int i=0;i<handles.Length;++i) handles[i].y+=elevation.Height(handles[i].x,handles[i].z);
            preparedPoints=preparedPoints.Concat(handles.Select((p,i)=>new TrackRoutes.ControlPointWithID {id=firstId+i,localPosition=p})).ToArray();
            preparedPath.pitLane=new TrackRoutes.PathPitLane {mode=TrackRoutes.PathPitLaneMode.Override,
                overrideAiEntryTrigger=entryTrigger,overridePitCrewSpawnMarkerList=markers,
                overrideControlPointIds=Enumerable.Range(firstId,handles.Length).ToArray()};
            preparedPath.pitLaneBeginTimeOnLinearSpline=ProgressTime(data,pit.entryPointIndex);
            preparedPath.pitLaneEndTimeOnLinearSpline=ProgressTime(data,pit.exitPointIndex);
            FeatureLog.Source.LogInfo("Prepared native pits: 12 boxes, entry/exit progress="+preparedPath.pitLaneBeginTimeOnLinearSpline+"/"+preparedPath.pitLaneEndTimeOnLinearSpline+"; cut zones="+features.cutZones.Length);
        }
        private CCRSpline2D CreatePitTargetSpline(Vector3[] points)
        {
            int last = points.Length - 1;
            var spline = new CCRSpline2D();
            foreach (var p in new[] { points[0] * 2 - points[1] }.Concat(points)
                .Concat(new[] { points[last] * 2 - points[last - 1] }))
                spline.AddPoint(new Vector2(WorldOrigin.x + p.x, WorldOrigin.z + p.z), spline.NumPoints);
            return spline;
        }

        private static float ProgressTime(CircuitSuperExpand.TrackFormat.TrackData data, int index)
        {
            float distance=0;
            for(int i=1;i<=index;i++) distance+=RaceFeatureRules.Distance(data.centreline[i-1],data.centreline[i]);
            return distance/RaceFeatureRules.Length(data.centreline,true);
        }
        private Vector2[] AddAreaBox(GameObject area, Vector3 center, float width, float length, float yaw)
        {
            var obj=Child("Joined trigger",area.transform); obj.layer=area.layer;
            // Polygon2DTriggerSet consumes world-space polygons, as in the installed tracks.
            var polygon=obj.AddComponent<Polygon2DComponent>();
            var q=Quaternion.Euler(0,yaw,0);
            var corners=new[] {new Vector3(-width/2,0,-length/2),new Vector3(-width/2,0,length/2),new Vector3(width/2,0,length/2),new Vector3(width/2,0,-length/2)}
                .Select(p=>WorldOrigin+center+q*p).Select(p=>new Vector2(p.x,p.z)).ToArray();
            polygon.polygon.points = corners;
            return corners;
        }
    }
}
