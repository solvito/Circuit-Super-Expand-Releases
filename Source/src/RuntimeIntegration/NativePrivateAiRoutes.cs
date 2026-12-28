using System;
using System.Collections.Generic;
using System.Reflection;
using CircuitSuperExpand.TrackFormat;
using CircuitSuperstars;
using CircuitSuperExpand.AI;
using FireCore.Geometry;
using HarmonyLib;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // Custom scene content only. The native opener still chooses competitive,
    // drive-assist and relaxed descriptors, teams and adaptive difficulty.
    // The separate offline AI experiment never receives a private capability.
    internal static class NativePrivateAiRoutes
    {
        private static ProofSceneGeometry owner;
        private static NativeAiLine line;
        private static AIPath path;
        private static readonly Dictionary<float,NativeAiLine[]> trafficLines=new Dictionary<float,NativeAiLine[]>();
        private static readonly Dictionary<float,NativeAiLine[]> defensiveLines=new Dictionary<float,NativeAiLine[]>();
        private static readonly Dictionary<VehicleAiSetup,NativeAiLine> manualLines=new Dictionary<VehicleAiSetup,NativeAiLine>();
        private static readonly Dictionary<NativeAiLine,NativeAiLine[]> manualTraffic=new Dictionary<NativeAiLine,NativeAiLine[]>();
        private static readonly Dictionary<NativeAiLine,NativeAiLine[]> manualDefending=new Dictionary<NativeAiLine,NativeAiLine[]>();
        private static AiPassingPlan taperPlan;
        private static readonly PropertyInfo Paths = typeof(AITrackDataManager).GetProperty("Paths");
        private static readonly PropertyInfo Polygons = typeof(AITrackDataManager).GetProperty("AvoidancePolygons");
        private static readonly PropertyInfo Grid = typeof(AITrackDataManager).GetProperty("AvoidanceQueryGrid");

        internal static void Install(Harmony harmony)
        {
            if (Paths == null || Polygons == null || Grid == null
                || Paths.GetSetMethod(true) == null || Polygons.GetSetMethod(true) == null || Grid.GetSetMethod(true) == null)
                throw new InvalidOperationException("The native scene AI catalogue no longer matches the supported build.");
            harmony.CreateClassProcessor(typeof(GatherPrivateDataPatch)).Patch();
            harmony.CreateClassProcessor(typeof(UsePrivateRoutePatch)).Patch();
        }

        internal static void Prepare(ValidatedTrackPackage package, ProofSceneGeometry geometry)
        {
            if (geometry == null || geometry.Root == null)
                throw new InvalidOperationException("A custom AI route requires validated scene geometry.");
            if (ReferenceEquals(owner, geometry) && path != null) return;
            // Authored knowledge is optional; without it the native controller
            // follows a densified centre line validated against the actual road.
            var generated = LoadingPhases.Run("base-ai-route",package.Manifest.trackId,package.Manifest.contentSha256,null,
                ()=>new NativeAiLine(package.Data, geometry.WorldOrigin, 4f, package.Data.ai != null));
            var root = new GameObject("CSE native private AI route");
            root.transform.SetParent(geometry.Root.transform, false);
            root.AddComponent<CCRSpline2DComponent>().spline = generated.Spline;
            var route = root.AddComponent<AIPath>();
            route.requiredVehicleTags = route.disallowedVehicleTags = new TagDescriptor[0];
            route.requiredAITags = route.disallowedAITags = new TagDescriptor[0];
            owner = geometry; line = generated; path = route;ClearRouteCaches();
        }

        internal static void Forget(ProofSceneGeometry geometry)
        {
            if (!ReferenceEquals(owner, geometry)) return;
            // The geometry's scene owner destroys the actual GameObject.
            owner = null; line = null; path = null;ClearRouteCaches();
        }

        private static void ClearRouteCaches()
        {
            trafficLines.Clear();defensiveLines.Clear();taperPlan=null;
            manualLines.Clear();manualTraffic.Clear();manualDefending.Clear();
        }

        internal static NativeAiLine ManualLine(ValidatedTrackPackage package,ProofSceneGeometry geometry,VehicleAiSetup setup)
        {
            Prepare(package,geometry);
            if(!manualLines.TryGetValue(setup,out var route))
            {
                route=new NativeAiLine(package.Data.WithAi(setup.Line()),geometry.WorldOrigin,setup.lineSpacing,true,setup.preferManualSetup);
                manualLines.Add(setup,route);
            }
            return route;
        }

        internal static NativeAiLine[] ManualTrafficLines(NativeAiLine main,Vector3 origin,AiRaceSettings settings,AiPassingPlan taper,bool defensive)
        {
            var cache=defensive?manualDefending:manualTraffic;
            if(!cache.TryGetValue(main,out var routes))
            {
                routes=BuildLearnedTrafficLines(main.Track,origin,settings,main,taper,defensive);
                cache.Add(main,routes);
            }
            return (NativeAiLine[])routes.Clone();
        }

        internal static NativeAiLine[] TrafficLines(ValidatedTrackPackage package,ProofSceneGeometry geometry,AiRaceSettings settings)
        {
            Prepare(package,geometry);
            if(!trafficLines.TryGetValue(settings.trafficLaneScale,out var routes))
                trafficLines.Add(settings.trafficLaneScale,routes=BuildTrafficLines(package,geometry,settings,false));
            return routes;
        }
        internal static NativeAiLine[] DefensiveLines(ValidatedTrackPackage package,ProofSceneGeometry geometry,AiRaceSettings settings)
        {
            Prepare(package,geometry);
            if(!defensiveLines.TryGetValue(settings.trafficLaneScale,out var routes))
                defensiveLines.Add(settings.trafficLaneScale,routes=BuildTrafficLines(package,geometry,settings,true));
            return routes;
        }
        private static NativeAiLine[] BuildTrafficLines(ValidatedTrackPackage package,ProofSceneGeometry geometry,AiRaceSettings settings,bool defensive)
        {
            using (var timer = LoadingPhases.Begin(defensive?"authored-defending":"authored-passing",package.Manifest.trackId,package.Manifest.contentSha256))
            {
                if(taperPlan==null)taperPlan=new AiPassingPlan(package.Data);
                var result=BuildLearnedTrafficLines(package.Data,geometry.WorldOrigin,settings,line,taperPlan,defensive);
                timer.Complete();return result;
            }
        }
        internal static NativeAiLine[] BuildLearnedTrafficLines(TrackData data,Vector3 origin,AiRaceSettings settings,
            NativeAiLine main,AiPassingPlan taper,bool defensive)
        {
            var routes=new NativeAiLine[]{null,main,null};
            if(settings==null)throw new ArgumentNullException(nameof(settings));
            foreach(int lane in new[]{-1,1})
            {
                try
                {
                    var candidate=taper.BuildLane(data,settings,lane,defensive);
                    var errors=new List<string>();AiKnowledgeRules.Validate(candidate,RoadRibbonBuilder.Build(data),errors);
                    if(errors.Count!=0)throw new InvalidOperationException(string.Join("; ",errors));
                    routes[lane+1]=new NativeAiLine(candidate,origin,candidate.ai.maximumSpacing,true);
                }
                catch(ArgumentException error){Debug.LogWarning("CSE "+(defensive?"defensive":"passing")+" route unavailable: lane="+lane+"; "+error.Message);}
                catch(InvalidOperationException error){Debug.LogWarning("CSE "+(defensive?"defensive":"passing")+" route unavailable: lane="+lane+"; "+error.Message);}
            }
            return routes;
        }
        internal static float LaneWeight(Point3 position,float lookahead)
        {
            return taperPlan==null?1:taperPlan.Weight(position,lookahead);
        }

        private static bool TryCurrent(out NativeAiLine current, out AIPath currentPath)
        {
            current = null; currentPath = null;
            ValidatedTrackPackage package; ProofSceneGeometry geometry;
            if (!CatalogueExperimentPlugin.TryGetActiveAiGeometry(out package, out geometry)) return false;
            Prepare(package, geometry);
            current = line; currentPath = path;
            return true;
        }

        [HarmonyPatch(typeof(AITrackDataManager), "GatherData")]
        private static class GatherPrivateDataPatch
        {
            private static bool Prefix(AITrackDataManager __instance)
            {
                NativeAiLine current; AIPath currentPath;
                if (!TryCurrent(out current, out currentPath)) return true;
                Paths.SetValue(__instance, new[] { currentPath }, null);
                // Dirt Oval's original avoidance geometry belongs to the old
                // layout. Car and wall avoidance still use the native sensors.
                Polygons.SetValue(__instance, new AIAvoidancePolygon[0], null);
                Grid.SetValue(__instance, new Triangle2DQueryGrid(new List<Triangle2D>(), 12f), null);
                return false;
            }
        }

        [HarmonyPatch(typeof(AutomobileAIInput), "StartAi")]
        private static class UsePrivateRoutePatch
        {
            private static void Prefix(AutomobileAIInput __instance, AutomobilePipeline automobile, ref CCRSpline2D path)
            {
                NativeAiLine current; AIPath currentPath;
                if (!TryCurrent(out current, out currentPath)) return;
                // Also supplies the native relaxed/post-finish controller with
                // the same road-safe route, without replacing its descriptor.
                if (__instance.Networkmode == AutomobileAIInput.AIMode.Drive) current.CheckVehicle(automobile);
                path = currentPath.Spline;
            }
        }
    }
}
