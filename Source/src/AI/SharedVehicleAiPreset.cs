using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using CircuitSuperExpand.TrackFormat;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CircuitSuperExpand.AI
{
    // A vehicle controller default, not a catalogue of certified circuit pace.
    // Embedded qualified laps supply geometry only; every generated route still
    // passes the normal main/passing/defending vehicle-clearance validation.
    internal sealed class SharedVehicleAiPreset
    {
        private sealed class Route
        {
            public string track,contentSha256,layoutSha256,referenceSha256;
            public string sourceRun,sourceVehicle,sourceHandling;
            public string sourceContentSha256,sourceLayoutSha256,validatedRun;
            public string routeAuditSha256;
            public string[] reviewedTargetLayouts;
            public string fittedLineSha256;
            public AiRaceSettings fittedSettings;
            public string paceReferenceSha256;
            public AiRaceSettings measuredSettings;
            public AiRaceSettings geometrySettings;
            public int pathIndex;
            public float? steeringPidScale,preferredLearnedLineBlend,lateralAcceleration;
            public bool? useRoadRebelMotionAlignedPace;
            public AiSteeringPreviewRegion[] additionalSteeringPreviewRegions;
            public AiSteeringTangentRegion[] steeringTangentRegions;
            public AiBrakingMarginRegion[] brakingMarginRegions;
            public AiLateralAccelerationRegion[] lateralAccelerationRegions;
            public AiPlannedSpeedAlignmentRegion[] plannedSpeedAlignmentRegions;
            public AiLearnedLineRegion[] learnedLineRegions;
            public AiLearnedLineBlendBoostRegion[] learnedLineBlendBoostRegions;
            public AiLearnedLineOffsetRegion[] learnedLineOffsetRegions;
            [JsonIgnore] internal Lazy<FittedRoute> fitted;
            [JsonIgnore] internal Lazy<HumanCornerPace> measuredPace;
        }
        private sealed class FittedRoute
        {
            internal FittedLinePayload Line;
            internal HumanCornerPace Reference;
            internal string Error;
        }

        internal sealed class FittedLinePayload
        {
            internal readonly string Sha256,Track,Vehicle,LayoutSha256,ContentSha256,ReferenceSha256;
            private readonly float maximumSpacing;
            private readonly AiKnot[] knots;

            internal FittedLinePayload(string sha256,string track,string vehicle,string layoutSha256,
                string contentSha256,string referenceSha256,float maximumSpacing,AiKnot[] knots)
            {
                Sha256=sha256;Track=track;Vehicle=vehicle;LayoutSha256=layoutSha256;
                ContentSha256=contentSha256;ReferenceSha256=referenceSha256;
                this.maximumSpacing=maximumSpacing;this.knots=(AiKnot[])knots.Clone();
            }

            internal AiTrackKnowledge CreateKnowledge(AiRaceSettings settings)
            {return new AiTrackKnowledge {maximumSpacing=maximumSpacing,knots=(AiKnot[])knots.Clone(),racing=settings};}
        }

        private sealed class Catalogue
        {
            public int schemaVersion;
            public string presetId,vehicle,handlingSha256;
            public AiRaceSettings settings;
            public Route[] routes;
        }
        internal const string Conquest="prototype-conquest",RoadRebel="touring-road-rebel";
        private const string Monza="cse.track.20b4c410cb60";
        private static readonly Lazy<Catalogue> conquest=new Lazy<Catalogue>(()=>ReadCatalogue("shared-conquest-default.json",Conquest));
        private static readonly Lazy<Catalogue> roadRebel=new Lazy<Catalogue>(()=>ReadCatalogue("shared-road-rebel-default.json",RoadRebel));
        private static readonly Dictionary<Route,HumanCornerPace> references=new Dictionary<Route,HumanCornerPace>();
        private readonly Catalogue catalogue;
        internal readonly string Id;
        internal readonly AiRaceSettings Settings;
        private readonly AiRaceSettings authoredSettings;
        internal readonly bool RequiresRouteFeatureCheck;
        internal readonly bool RequiresCurrentRouteValidation;
        private readonly float? preferredLearnedLineBlend;
        private readonly Lazy<HumanCornerPace> measuredPace;
        private readonly bool hasValidatedConquestRoute;
        internal readonly FittedLinePayload FittedLine;
        internal readonly string FittedLineError;

        private SharedVehicleAiPreset(Catalogue source,Route matchedRoute,Route controllerRoute,string currentLayout)
        {
            catalogue=source;
            Id=source.presetId;
            hasValidatedConquestRoute=source.vehicle==Conquest&&matchedRoute?.validatedRun!=null;
            // A previously driven route with a different source layout needs current-scene obstacle and penalty checks.
            RequiresCurrentRouteValidation=matchedRoute!=null&&(matchedRoute.measuredSettings!=null||matchedRoute.geometrySettings!=null
                ||matchedRoute.fittedSettings!=null
                ||currentLayout!=null&&matchedRoute.layoutSha256!=currentLayout);
            RequiresRouteFeatureCheck=RequiresCurrentRouteValidation
                ||hasValidatedConquestRoute&&matchedRoute.sourceLayoutSha256!=matchedRoute.layoutSha256;
            preferredLearnedLineBlend=matchedRoute?.preferredLearnedLineBlend;
            if(controllerRoute?.geometrySettings!=null)
            {
                authoredSettings=WithoutRouteRegions(controllerRoute.geometrySettings);
                bool exactGeometry=matchedRoute?.geometrySettings!=null&&
                    TrackLayoutIdentity.KerbLineage(matchedRoute.track,currentLayout).Contains(matchedRoute.layoutSha256);
                Settings=exactGeometry?CopySettings(matchedRoute.geometrySettings):authoredSettings;
                return;
            }
            if(controllerRoute?.measuredSettings!=null)
            {
                // Keep the controller's regional settings for a reviewed kerb
                // revision. Pace evidence retains the exact measured layout.
                authoredSettings=WithoutRouteRegions(controllerRoute.measuredSettings);
                bool exactMeasured=matchedRoute?.measuredSettings!=null&&matchedRoute.layoutSha256==currentLayout;
                bool reviewedKerbs=matchedRoute?.measuredSettings!=null&&
                    TrackLayoutIdentity.KerbLineage(matchedRoute.track,currentLayout).Contains(matchedRoute.layoutSha256);
                Settings=exactMeasured||reviewedKerbs?CopySettings(matchedRoute.measuredSettings):authoredSettings;
                measuredPace=exactMeasured?matchedRoute.measuredPace:null;
                return;
            }
            var settings=CopySettings(source.settings);
            if(controllerRoute?.steeringPidScale!=null)settings.steeringPidScale=controllerRoute.steeringPidScale.Value;
            if(controllerRoute?.lateralAcceleration!=null)settings.lateralAcceleration=controllerRoute.lateralAcceleration.Value;
            if(controllerRoute?.useRoadRebelMotionAlignedPace!=null)
                settings.useRoadRebelMotionAlignedPace=controllerRoute.useRoadRebelMotionAlignedPace.Value;
            // Progress intervals and fitted knots depend on the driving layout. Keep
            // the accepted circuit-wide controller if the line cannot be used.
            authoredSettings=controllerRoute?.fittedSettings!=null?WithoutRouteRegions(controllerRoute.fittedSettings)
                :hasValidatedConquestRoute?CopySettings(settings):settings;
            if(matchedRoute?.additionalSteeringPreviewRegions!=null)
                settings.additionalSteeringPreviewRegions=Array.ConvertAll(matchedRoute.additionalSteeringPreviewRegions,region=>new AiSteeringPreviewRegion{
                    start=region.start,end=region.end,seconds=region.seconds,maximumDistance=region.maximumDistance,
                    continuousTangent=region.continuousTangent});
            if(matchedRoute?.steeringTangentRegions!=null)
                settings.steeringTangentRegions=Array.ConvertAll(matchedRoute.steeringTangentRegions,region=>new AiSteeringTangentRegion{
                    start=region.start,end=region.end,scale=region.scale});
            if(matchedRoute?.brakingMarginRegions!=null)
                settings.brakingMarginRegions=Array.ConvertAll(matchedRoute.brakingMarginRegions,region=>new AiBrakingMarginRegion{
                    start=region.start,end=region.end,metres=region.metres});
            if(matchedRoute?.lateralAccelerationRegions!=null)
                settings.lateralAccelerationRegions=Array.ConvertAll(matchedRoute.lateralAccelerationRegions,region=>new AiLateralAccelerationRegion{
                    start=region.start,end=region.end,acceleration=region.acceleration});
            if(matchedRoute?.plannedSpeedAlignmentRegions!=null)
                settings.plannedSpeedAlignmentRegions=Array.ConvertAll(matchedRoute.plannedSpeedAlignmentRegions,region=>new AiPlannedSpeedAlignmentRegion{
                    start=region.start,end=region.end,tolerance=region.tolerance});
            if(matchedRoute?.learnedLineRegions!=null)
                settings.learnedLineRegions=Array.ConvertAll(matchedRoute.learnedLineRegions,region=>new AiLearnedLineRegion{
                    start=region.start,end=region.end});
            if(matchedRoute?.learnedLineBlendBoostRegions!=null)
                settings.learnedLineBlendBoostRegions=Array.ConvertAll(matchedRoute.learnedLineBlendBoostRegions,region=>new AiLearnedLineBlendBoostRegion{
                    start=region.start,end=region.end,extraBlend=region.extraBlend});
            if(matchedRoute?.learnedLineOffsetRegions!=null)
                settings.learnedLineOffsetRegions=Array.ConvertAll(matchedRoute.learnedLineOffsetRegions,region=>new AiLearnedLineOffsetRegion{
                    start=region.start,end=region.end,metres=region.metres});
            var fitted=matchedRoute?.fitted?.Value;
            FittedLine=fitted?.Line;
            FittedLineError=fitted?.Error;
            Settings=FittedLine!=null?CopySettings(matchedRoute.fittedSettings)
                :controllerRoute?.fittedSettings!=null?authoredSettings:settings;
        }

        private static AiRaceSettings CopySettings(AiRaceSettings settings)
        {return JsonConvert.DeserializeObject<AiRaceSettings>(JsonConvert.SerializeObject(settings));}

        private static AiRaceSettings WithoutRouteRegions(AiRaceSettings source)
        {
            var settings=CopySettings(source);
            settings.useRegionalSteeringPreview=false;
            settings.useRoadRebelSpatialSteering=false;
            settings.lateralAccelerationRegions=Array.Empty<AiLateralAccelerationRegion>();
            settings.plannedSpeedAlignmentRegions=Array.Empty<AiPlannedSpeedAlignmentRegion>();
            settings.defensiveLaneExclusions=Array.Empty<AiDefensiveLaneExclusion>();
            settings.cornerSpeedPlanBlendRegions=Array.Empty<AiCornerSpeedPlanBlendRegion>();
            settings.brakingMarginRegions=Array.Empty<AiBrakingMarginRegion>();
            settings.additionalSteeringPreviewRegions=Array.Empty<AiSteeringPreviewRegion>();
            settings.steeringTangentRegions=Array.Empty<AiSteeringTangentRegion>();
            settings.steeringDerivativeRegions=Array.Empty<AiSteeringDerivativeRegion>();
            settings.roadRebelSpatialSteeringRegions=Array.Empty<AiSteeringTangentRegion>();
            settings.approachLiftRegions=Array.Empty<AiApproachLiftRegion>();
            settings.approachCoastRegions=Array.Empty<AiApproachCoastRegion>();
            settings.learnedLineRegions=Array.Empty<AiLearnedLineRegion>();
            settings.learnedLineBlendBoostRegions=Array.Empty<AiLearnedLineBlendBoostRegion>();
            settings.learnedLineDelayRegions=Array.Empty<AiLearnedLineDelayRegion>();
            settings.learnedLineOffsetRegions=Array.Empty<AiLearnedLineOffsetRegion>();
            return settings;
        }
        internal static bool Supports(string vehicle,string track)
        {return vehicle==Conquest||vehicle==RoadRebel&&track!=null&&track.StartsWith("cse.",StringComparison.Ordinal)&&track!=Monza;}

        internal static SharedVehicleAiPreset SelectForRace(string vehicle,string handling,bool explicitBenchmark,
            string track=null,string content=null,int path=0,string layout=null,VehicleAiSetup manual=null)
        {
            if(explicitBenchmark||handling!="vanilla"||!Supports(vehicle,track)
                ||manual?.preferManualSetup==true&&manual.vehicle==vehicle)return null;
            var catalogue=vehicle==Conquest?conquest.Value:roadRebel.Value;
            var route=FindRoute(catalogue,track,content,path,layout);
            var controllerRoute=route??catalogue.routes.LastOrDefault(r=>r.track==track&&r.pathIndex==path&&r.validatedRun!=null);
            return new SharedVehicleAiPreset(catalogue,route,controllerRoute,layout);
        }
        internal static AiRaceSettings ResolveSettings(AiRaceSettings benchmark,SharedVehicleAiPreset shared,
            AiRaceSettings manual,AiRaceSettings published,AiRaceSettings authored)
        {return benchmark??shared?.Settings??manual??published??authored??new AiRaceSettings();}

        internal AiRaceSettings SettingsForAuthoredRoute()
        {return authoredSettings;}

        internal HumanCornerPace SelectPaceReference(string setup)
        {
            if(measuredPace==null||string.IsNullOrEmpty(setup))return null;
            var pace=measuredPace.Value;
            return pace!=null&&JToken.DeepEquals(JToken.Parse(pace.SourceSetup),JToken.Parse(setup))?pace:null;
        }

        internal float[] LearnedLineBlends(AiRaceSettings settings=null)
        {
            var candidates=(settings??Settings).LearnedLineBlends();
            if(!preferredLearnedLineBlend.HasValue)return candidates;
            // Try the confirmed blend first. Every candidate still has to pass the scene's clearance checks.
            float preferred=preferredLearnedLineBlend.Value;
            return new[]{preferred}.Concat(candidates.Where(blend=>blend!=preferred)).ToArray();
        }

        private static Route FindRoute(Catalogue catalogue,string track,string content,int path,string layout)
        {
            var candidates=catalogue.routes.Where(r=>r.track==track&&r.pathIndex==path);
            var lineage=TrackLayoutIdentity.KerbLineage(track,layout).ToArray();
            foreach(string revision in lineage)
            {
                var exact=candidates.SingleOrDefault(r=>r.layoutSha256==revision);
                if(exact!=null)return exact;
            }
            var compatible=candidates.Where(r=>r.validatedRun!=null
                ?r.reviewedTargetLayouts?.Any(lineage.Contains)==true
                    ||TrackLayoutIdentity.ReviewedAiRouteTransfer(track,layout,r.layoutSha256)
                :TrackLayoutIdentity.CompatibleAiRoute(track,content,layout,r.contentSha256,r.layoutSha256))
                .Take(2).ToArray();
            return compatible.Length==1?compatible[0]:null;
        }

        internal HumanCornerPace SelectRoute(string track,string content,int path,string layout)
        {
            var route=FindRoute(catalogue,track,content,path,layout);
            if(route==null)return null;
            if(route.fitted!=null)return route.fitted.Value.Reference;
            if(!references.TryGetValue(route,out var reference))
            {
                reference=ReadReference(catalogue,route);
                references.Add(route,reference);
            }
            return reference;
        }

        private static HumanCornerPace ReadReference(Catalogue catalogue,Route route)
        {
            var lap=ReadDrivingLap(route.referenceSha256);
            if(lap==null)return null;
            if(lap.track!=route.track||lap.pathIndex!=route.pathIndex||lap.runId!=route.sourceRun
                ||lap.vehicle!=catalogue.vehicle||lap.vehicle!=route.sourceVehicle
                ||lap.handlingSha256!=catalogue.handlingSha256||lap.handlingSha256!=route.sourceHandling
                ||!(route.validatedRun!=null?lap.contentSha256==route.sourceContentSha256&&lap.layoutSha256==route.sourceLayoutSha256:
                    TrackLayoutIdentity.Compatible(lap.track,route.contentSha256,route.layoutSha256,lap.contentSha256,lap.layoutSha256))
                ||route.fittedSettings!=null&&lap.samples?.Any(sample=>sample==null)==true
                ||HumanQuickLapRules.Rejection(lap,null)!=null)
                throw new InvalidOperationException("Shared AI route is not a qualified identity-matched human lap.");
            return new HumanCornerPace(lap,route.referenceSha256);
        }

        private static HumanCornerPace ReadMeasuredPaceReference(Catalogue catalogue,Route route)
        {
            var lap=ReadDrivingLap(route.paceReferenceSha256);
            if(lap==null)return null;
            if(lap.track!=route.track||lap.pathIndex!=route.pathIndex||lap.vehicle!=catalogue.vehicle
                ||lap.handlingSha256!=catalogue.handlingSha256||lap.contentSha256!=route.contentSha256||lap.layoutSha256!=route.layoutSha256
                ||string.IsNullOrEmpty(lap.setup)||lap.samples?.Any(sample=>sample==null)==true||HumanQuickLapRules.Rejection(lap,null)!=null)
                throw new InvalidOperationException("Shared measured pace requires a qualified lap from the exact published circuit layout and handling.");
            return new HumanCornerPace(lap,route.paceReferenceSha256);
        }

        private static HumanDrivingLap ReadDrivingLap(string hash)
        {
            byte[] bytes;
            using(var stream=PublishedCircuitAiProfile.OpenDrivingReference(hash))
            {
                if(stream==null)return null;
                using(var gzip=new GZipStream(stream,CompressionMode.Decompress))
                    bytes=ReadBytes(gzip,8*1024*1024,"Shared AI route reference exceeds bound.");
            }
            if(Digest(bytes)!=hash)throw new InvalidOperationException("Shared AI route reference hash mismatch.");
            return JsonConvert.DeserializeObject<HumanDrivingLap>(Encoding.UTF8.GetString(bytes))
                ??throw new InvalidOperationException("Shared AI reference is missing its driving lap.");
        }

        private static FittedRoute ReadFittedRoute(Catalogue catalogue,Route route)
        {
            try
            {
                var line=ReadEmbeddedFittedLine(route.fittedLineSha256,route.track,catalogue.vehicle,route.layoutSha256,
                    route.contentSha256,route.referenceSha256,route.sourceLayoutSha256,route.fittedSettings);
                return new FittedRoute {Line=line,Reference=ReadReference(catalogue,route)};
            }
            catch(Exception error) when(error is IOException||error is InvalidDataException||error is JsonException
                ||error is ArgumentException||error is InvalidOperationException||error is InvalidCastException
                ||error is FormatException||error is OverflowException)
            {
                return new FittedRoute {Error=error.Message};
            }
        }

        internal static FittedLinePayload ReadEmbeddedFittedLine(string hash,string track,string vehicle,string layout,
            string content,string reference,string sourceLayout,AiRaceSettings settings)
        {
            byte[] bytes;
            using(var stream=Resource(hash+".json"))
                bytes=ReadBytes(stream,1024*1024,"Fitted AI line exceeds bound.");
            if(Digest(bytes)!=hash)throw new InvalidOperationException("Fitted AI line hash mismatch.");
            var json=JObject.Parse(Encoding.UTF8.GetString(bytes));
            if((string)json["track"]!=track||(string)json["vehicle"]!=vehicle
                ||(string)json["trackLayoutSha256"]!=layout||(string)json["trackContentSha256"]!=content
                ||(string)json["humanLapSha256"]!=reference
                ||sourceLayout!=layout&&(string)json["sourceLayoutSha256"]!=sourceLayout)
                throw new InvalidOperationException("Fitted AI line identity does not match its validated route.");
            var knotData=json["knots"] as JArray;
            float spacing=(float?)json["maximumSpacing"]??0;
            if(knotData==null||knotData.Count<4||knotData.Count>2048||!PackageRules.Finite(spacing)||spacing<1||spacing>8)
                throw new InvalidOperationException("Fitted AI line has invalid spacing or knot count.");
            var line=new FittedLinePayload(hash,track,vehicle,layout,content,reference,spacing,knotData.ToObject<AiKnot[]>());
            // The scene validates the road, checkpoints, native vehicles and all three route families.
            var knowledge=line.CreateKnowledge(settings);
            new AiSpeedProfile(knowledge);
            AiLineBuilder.Densify(knowledge.knots.Select(k=>k.position).ToArray(),spacing,AiLineBuilder.RacingMaximumPoints);
            return line;
        }

        private static byte[] ReadBytes(Stream stream,int maximum,string error)
        {
            using(var buffer=new MemoryStream())
            {
                var chunk=new byte[8192];int count;
                while((count=stream.Read(chunk,0,chunk.Length))>0)
                {
                    if(buffer.Length+count>maximum)throw new InvalidOperationException(error);
                    buffer.Write(chunk,0,count);
                }
                return buffer.ToArray();
            }
        }

        private static string Digest(byte[] bytes)
        {
            using(var sha=SHA256.Create())return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-","").ToLowerInvariant();
        }

        private static Stream Resource(string name)
        {
            return PublishedCircuitAiProfile.Resource(name);
        }
        private static Catalogue ReadCatalogue(string file,string vehicle)
        {
            Catalogue source;
            using(var stream=Resource(file))using(var reader=new StreamReader(stream))
                source=JsonConvert.DeserializeObject<Catalogue>(reader.ReadToEnd());
            if(source==null||source.schemaVersion!=1||string.IsNullOrEmpty(source.presetId)
                ||source.vehicle!=vehicle||source.handlingSha256!="vanilla"||source.routes==null||source.routes.Length>64)
                throw new InvalidOperationException("Invalid shared vehicle AI default.");
            if(vehicle==RoadRebel)
                using(var stream=Resource("road-rebel-native.json"))using(var reader=new StreamReader(stream))
                    source.settings=JsonConvert.DeserializeObject<AiRaceSettings>(reader.ReadToEnd());
            AiRaceSettings.Validate(source.settings);
            if(source.settings.forceAssistMultiplier!=1||source.settings.useYawRateSteering
                ||source.settings.useConquestHumanPaceGuide||source.settings.useQualifiedPaceFallbacks
                ||source.settings.learnedFullThrottleSmoothing!=0||source.settings.learnedLineRegions?.Length>0
                ||source.settings.learnedLineBlendBoostRegions?.Length>0)
                throw new InvalidOperationException("Shared vehicle AI requires native physics and geometry-only references.");
            var identities=new HashSet<string>();
            foreach(var route in source.routes)
            {
                if(route==null||string.IsNullOrEmpty(route.track)||route.pathIndex<0||route.pathIndex>63
                    ||!Hash(route.contentSha256)||!Hash(route.layoutSha256)||!Hash(route.referenceSha256)
                    ||string.IsNullOrEmpty(route.sourceRun)||route.sourceVehicle!=source.vehicle
                    ||route.sourceHandling!=source.handlingSha256
                    ||route.steeringPidScale.HasValue&&(vehicle!=RoadRebel||route.validatedRun==null
                        ||!PackageRules.Finite(route.steeringPidScale.Value)||route.steeringPidScale.Value<.1f||route.steeringPidScale.Value>1)
                    ||(route.validatedRun!=null
                        ?!Guid.TryParseExact(route.validatedRun,"N",out _)||!Hash(route.sourceContentSha256)||!Hash(route.sourceLayoutSha256)
                        :route.sourceContentSha256!=null||route.sourceLayoutSha256!=null)
                    ||!identities.Add(route.track+"\n"+route.pathIndex+"\n"+route.layoutSha256))
                    throw new InvalidOperationException("Invalid shared vehicle geometry provenance.");
                bool validatedConquest=vehicle==Conquest&&route.validatedRun!=null;
                bool revisedConquestLayout=validatedConquest&&route.layoutSha256!=route.sourceLayoutSha256;
                if(revisedConquestLayout?!Hash(route.routeAuditSha256):route.routeAuditSha256!=null)
                    throw new InvalidOperationException("Conquest geometry imports across driving layouts require a separate route audit.");
                if(route.reviewedTargetLayouts!=null&&(vehicle!=RoadRebel||route.validatedRun==null
                    ||route.reviewedTargetLayouts.Length>16||route.reviewedTargetLayouts.Distinct().Count()!=route.reviewedTargetLayouts.Length
                    ||route.reviewedTargetLayouts.Any(layout=>!Hash(layout)||layout==route.layoutSha256)))
                    throw new InvalidOperationException("Reviewed target layouts require a validated Road Rebel route and distinct layout identities.");
                if(route.preferredLearnedLineBlend.HasValue&&(route.validatedRun==null||route.fittedLineSha256!=null
                    ||!source.settings.LearnedLineBlends().Contains(route.preferredLearnedLineBlend.Value)))
                    throw new InvalidOperationException("Preferred blend must be a standard candidate for a validated unfitted route.");
                if(route.useRoadRebelMotionAlignedPace.HasValue&&(vehicle!=RoadRebel||route.validatedRun==null))
                    throw new InvalidOperationException("Motion-aligned pace requires a validated Road Rebel route.");
                bool roadRebelLineFit=route.learnedLineRegions!=null||route.learnedLineBlendBoostRegions!=null||route.learnedLineOffsetRegions!=null;
                bool regionalSteering=route.additionalSteeringPreviewRegions!=null||route.steeringTangentRegions!=null;
                if(roadRebelLineFit||regionalSteering||route.brakingMarginRegions!=null||route.lateralAcceleration.HasValue
                    ||route.lateralAccelerationRegions!=null||route.plannedSpeedAlignmentRegions!=null)
                {
                    if(route.lateralAccelerationRegions!=null&&vehicle!=Conquest)
                        throw new InvalidOperationException("Regional lateral acceleration requires a Conquest route.");
                    if(route.plannedSpeedAlignmentRegions!=null&&vehicle!=Conquest)
                        throw new InvalidOperationException("Regional planned-speed alignment requires a Conquest route.");
                    if((roadRebelLineFit||vehicle==RoadRebel)&&(vehicle!=RoadRebel||!route.steeringPidScale.HasValue))
                        throw new InvalidOperationException("Regional steering and learned-line settings require an accepted Road Rebel route.");
                    if(vehicle==Conquest&&regionalSteering&&!validatedConquest)
                        throw new InvalidOperationException("Regional Conquest steering requires a validated route.");
                    if(route.lateralAcceleration.HasValue&&(!validatedConquest||route.layoutSha256!=route.sourceLayoutSha256))
                        throw new InvalidOperationException("A circuit-wide Conquest acceleration override requires same-layout driving evidence.");
                    AiRaceSettings.Validate(new AiRaceSettings{
                        lateralAcceleration=route.lateralAcceleration??source.settings.lateralAcceleration,
                        additionalSteeringPreviewRegions=route.additionalSteeringPreviewRegions,brakingMarginRegions=route.brakingMarginRegions,
                        steeringTangentRegions=route.steeringTangentRegions,
                        lateralAccelerationRegions=route.lateralAccelerationRegions,
                        plannedSpeedAlignmentRegions=route.plannedSpeedAlignmentRegions,
                        learnedLineRegions=route.learnedLineRegions,learnedLineBlendBoostRegions=route.learnedLineBlendBoostRegions,
                        learnedLineOffsetRegions=route.learnedLineOffsetRegions});
                }
                if(route.fittedLineSha256!=null||route.fittedSettings!=null)
                {
                    if(vehicle!=RoadRebel||route.pathIndex!=0||route.validatedRun==null
                        ||!Hash(route.fittedLineSha256)||route.fittedSettings==null)
                        throw new InvalidOperationException("Fitted AI settings require a validated Road Rebel route and exact target resource.");
                    AiRaceSettings.Validate(route.fittedSettings);
                    if(route.fittedSettings.forceAssistMultiplier!=1||route.fittedSettings.useYawRateSteering
                        ||route.fittedSettings.useConquestHumanPaceGuide||route.fittedSettings.useQualifiedPaceFallbacks
                        ||route.fittedSettings.learnedFullThrottleSmoothing!=0)
                        throw new InvalidOperationException("Fitted Road Rebel profiles require native physics and a geometry-only reference.");
                    route.fitted=new Lazy<FittedRoute>(()=>ReadFittedRoute(source,route));
                }
                if(route.geometrySettings!=null)
                {
                    if(vehicle!=RoadRebel||route.pathIndex!=0||route.validatedRun==null||route.measuredSettings!=null
                        ||route.paceReferenceSha256!=null||route.fittedSettings!=null||route.fittedLineSha256!=null)
                        throw new InvalidOperationException("Geometry settings require a validated geometry-only Road Rebel route.");
                    AiRaceSettings.Validate(route.geometrySettings);
                    if(route.geometrySettings.forceAssistMultiplier!=1||route.geometrySettings.useYawRateSteering
                        ||route.geometrySettings.useConquestHumanPaceGuide||route.geometrySettings.useQualifiedPaceFallbacks)
                        throw new InvalidOperationException("Geometry settings require native physics and no human pace replay.");
                }
                if(route.measuredSettings!=null||route.paceReferenceSha256!=null)
                {
                    if(vehicle!=RoadRebel||route.pathIndex!=0||route.validatedRun==null||route.measuredSettings==null
                        ||!Hash(route.paceReferenceSha256)||route.fitted!=null)
                        throw new InvalidOperationException("Measured settings require a validated unfitted Road Rebel route and an exact pace reference.");
                    AiRaceSettings.Validate(route.measuredSettings);
                    if(route.measuredSettings.forceAssistMultiplier!=1||route.measuredSettings.useYawRateSteering
                        ||route.measuredSettings.useConquestHumanPaceGuide||route.measuredSettings.useQualifiedPaceFallbacks)
                        throw new InvalidOperationException("Measured Road Rebel profiles require native physics and a single pace reference.");
                    route.measuredPace=new Lazy<HumanCornerPace>(()=>ReadMeasuredPaceReference(source,route));
                }
            }
            return source;
        }
        private static bool Hash(string value)
        {return value!=null&&value.Length==64&&value.All(c=>c>='0'&&c<='9'||c>='a'&&c<='f');}
    }
}
