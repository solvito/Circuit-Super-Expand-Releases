using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using CircuitSuperExpand.TrackFormat;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CircuitSuperExpand.AI
{
    // Frozen measured data travels with the runtime, including to dedicated
    // servers. It never depends on a player's private local telemetry directory.
    internal sealed class PublishedCircuitAiProfile
    {
        internal const string ResourcePrefix = "CircuitSuperExpand.CircuitAi.";
        internal sealed class Entry
        {
            public string track {get;set;}
            public string contentSha256 {get;set;}
            public string layoutSha256 {get;set;}
            public string vehicle {get;set;}
            public string handlingSha256 {get;set;}
            public string setup {get;set;}
            public string sourceRun {get;set;}
            public string status {get;set;}
            public string sourceRuntime {get;set;}
            public bool retainSettingsAcrossLayouts {get;set;}
            public bool routeOnly {get;set;}
            public bool aiOnly {get;set;}
            public bool humanPaceGuidanceOnly {get;set;}
            public string geometrySourceRun {get;set;}
            public string geometrySourceVehicle {get;set;}
            public string geometrySourceHandling {get;set;}
            public string geometrySourceContentSha256 {get;set;}
            public string geometrySourceLayoutSha256 {get;set;}
            public bool independentHumanGeometry {get;set;}
            public int pathIndex {get;set;}
            public AiRaceSettings settings {get;set;}
            public string[] references {get;set;}
            public string fittedLineSha256 {get;set;}
            public string mantraSoloLineSha256 {get;set;}
            public float[][] mantraSoloSegments {get;set;}
            [JsonIgnore] internal Lazy<FittedRoute> Fitted;
            internal bool HasFittedRoute=>fittedLineSha256!=null;
            internal bool MatchesIdentity(string trackId,string content,int path,string car,string handling,string layout=null)
            {
                return track==trackId&&pathIndex==path&&vehicle==car&&handlingSha256==handling
                    &&(HasFittedRoute?content==contentSha256&&layout==layoutSha256
                        :content==contentSha256||TrackLayoutIdentity.Compatible(track,content,layout,contentSha256,layoutSha256));
            }
            internal bool Matches(string trackId,string content,int path,string car,string handling,string raceSetup,string layout=null)
            {
                return MatchesIdentity(trackId,content,path,car,handling,layout)&&MatchesSetup(raceSetup);
            }
            internal bool MatchesSetup(string raceSetup)
            {return JToken.DeepEquals(JToken.Parse(setup),JToken.Parse(raceSetup));}
        }
        private sealed class Catalogue { public int schemaVersion {get;set;} public Entry[] profiles {get;set;} }
        internal sealed class FittedRoute
        {
            internal SharedVehicleAiPreset.FittedLinePayload Main,Solo;
            internal HumanCornerPace Reference;
            internal string Error;
        }
        private static readonly Lazy<Entry[]> catalogue = new Lazy<Entry[]>(ReadCatalogue);
        private static readonly Dictionary<Tuple<Entry,bool>,HumanCornerPace> references = new Dictionary<Tuple<Entry,bool>,HumanCornerPace>();
        internal AiRaceSettings Settings;
        internal HumanCornerPace Reference;
        internal FittedRoute Fitted;
        internal bool PaceSetupMatched;
        internal bool RequiresCurrentRouteValidation;
        internal Entry Provenance;
        internal static Entry[] Entries { get { return catalogue.Value; } }
        internal static Stream Resource(string name)
        {
            return OpenResource(name) ?? throw new InvalidOperationException("Missing published AI resource: "+name);
        }
        internal static Stream OpenDrivingReference(string hash)
        {
            return OpenResource(hash+".json.gz");
        }
        private static Stream OpenResource(string name)
        {
#if CSE_AI_AUTHORING
            return AiAuthoringTool.OpenWorkspaceResource(name);
#else
            return typeof(PublishedCircuitAiProfile).Assembly.GetManifestResourceStream(ResourcePrefix+name);
#endif
        }
        private static Entry[] ReadCatalogue()
        {
            Catalogue value;
            using(var stream=Resource("catalogue.json"))using(var reader=new StreamReader(stream))
                value=JsonConvert.DeserializeObject<Catalogue>(reader.ReadToEnd());
            if(value==null||value.schemaVersion!=1||value.profiles==null||value.profiles.Length>64)
                throw new InvalidOperationException("Invalid published circuit AI catalogue.");
            foreach(var entry in value.profiles)
            {
                AiRaceSettings.Validate(entry.settings);
                if(entry.settings.useConquestHumanPaceGuide&&(!entry.humanPaceGuidanceOnly||!entry.aiOnly
                    ||entry.vehicle!="prototype-conquest"||entry.geometrySourceVehicle!=entry.vehicle
                    ||entry.geometrySourceHandling!=entry.handlingSha256||!entry.independentHumanGeometry
                    ||entry.references==null||entry.references.Length!=1||entry.settings.useQualifiedPaceFallbacks))
                    throw new InvalidOperationException("Invalid Conquest recorded-condition pace guide provenance.");
                if(entry.references==null||entry.references.Length<(entry.aiOnly?0:1)||entry.references.Length>5
                    ||entry.references.Distinct().Count()!=entry.references.Length)
                    throw new InvalidOperationException("Invalid published AI reference set.");
                if(entry.aiOnly&&(!entry.routeOnly||entry.settings.forceAssistMultiplier!=1||entry.settings.learnedFullThrottleSmoothing!=0
                    ||entry.references.Length>1||entry.references.Length==1&&
                    (string.IsNullOrEmpty(entry.geometrySourceRun)||string.IsNullOrEmpty(entry.geometrySourceVehicle)
                        ||entry.independentHumanGeometry&&string.IsNullOrEmpty(entry.geometrySourceHandling)
                        ||!entry.independentHumanGeometry&&entry.geometrySourceVehicle!="gt-panther")))
                    throw new InvalidOperationException("Invalid AI-only settings or geometry provenance.");
                if(entry.HasFittedRoute||entry.mantraSoloLineSha256!=null||entry.mantraSoloSegments!=null)
                {
                    ValidateFittedRoute(entry);
                    entry.Fitted=new Lazy<FittedRoute>(()=>ReadFittedRoute(entry));
                }
            }
            return value.profiles;
        }
        private static bool IsHash(string value)=>value?.Length==64&&value.All(Uri.IsHexDigit);
        private static void ValidateFittedRoute(Entry entry)
        {
            if(entry.track!="cse.barcelona"||entry.vehicle!="80s-gp-generic"||entry.pathIndex!=0
                ||!entry.routeOnly||!entry.aiOnly||!entry.independentHumanGeometry||entry.humanPaceGuidanceOnly
                ||entry.geometrySourceVehicle!=entry.vehicle||entry.geometrySourceHandling!=entry.handlingSha256
                ||entry.references.Length!=1||!IsHash(entry.references[0])||!IsHash(entry.contentSha256)||!IsHash(entry.layoutSha256)
                ||!IsHash(entry.geometrySourceContentSha256)||!IsHash(entry.geometrySourceLayoutSha256)
                ||!IsHash(entry.fittedLineSha256)||!IsHash(entry.mantraSoloLineSha256)||entry.fittedLineSha256==entry.mantraSoloLineSha256
                ||entry.mantraSoloSegments==null||entry.mantraSoloSegments.Length<1||entry.mantraSoloSegments.Length>4)
                throw new InvalidOperationException("Invalid published Mantra fitted-route provenance.");
            float previousEnd=0;
            foreach(var section in entry.mantraSoloSegments)
            {
                if(section?.Length!=6||section.Any(value=>!PackageRules.Finite(value))
                    ||section[0]<=0||section[0]<previousEnd||section[1]>=1||section[1]<=section[0]||section[1]-section[0]>.20f
                    ||section[2]<18||section[2]>45||section[3]<.25f||section[3]>1.75f
                    ||section[4]<4.5f||section[4]>12||section[5]<4||section[5]>8)
                    throw new InvalidOperationException("Invalid published Mantra solo interval.");
                previousEnd=section[1];
            }
        }
        private static FittedRoute ReadFittedRoute(Entry entry)
        {
            try
            {
                var reference=ReferenceFor(entry,false);
                if(reference==null)throw new InvalidOperationException("Missing published fitted line geometry reference.");
                return new FittedRoute {Reference=reference,
                    Main=ReadFittedLine(entry,entry.fittedLineSha256),Solo=ReadFittedLine(entry,entry.mantraSoloLineSha256)};
            }
            catch(Exception error) when(error is IOException||error is InvalidDataException||error is JsonException
                ||error is ArgumentException||error is InvalidOperationException||error is InvalidCastException
                ||error is FormatException||error is OverflowException)
            {return new FittedRoute {Error=error.Message};}
        }
        private static SharedVehicleAiPreset.FittedLinePayload ReadFittedLine(Entry entry,string hash)
        {
            return SharedVehicleAiPreset.ReadEmbeddedFittedLine(hash,entry.track,entry.vehicle,entry.layoutSha256,
                entry.contentSha256,entry.references[0],entry.geometrySourceLayoutSha256,entry.settings);
        }
        internal static Entry GeometrySource(string track,string content,string layout,int path,string vehicle)
        {
            if(vehicle!="bambino-cup-bambino"&&vehicle!="prototype-conquest")return null;
            return Entries.SingleOrDefault(e=>!e.aiOnly&&e.vehicle=="gt-panther"&&
                e.settings.forceAssistMultiplier==1&&
                e.MatchesIdentity(track,content,path,e.vehicle,e.handlingSha256,layout));
        }
        private static HumanCornerPace ReferenceFor(Entry entry,bool useFallbacks)
        {
            var key=Tuple.Create(entry,useFallbacks);
            if(!references.TryGetValue(key,out var pace))
            {
                pace=entry.references.Length==0?null:ReadReference(entry,entry.references[0]);
                if(pace!=null&&useFallbacks)
                    pace.SetQualifiedFallbacks(entry.references.Skip(1).Select(hash=>ReadReference(entry,hash)).Where(item=>item!=null));
                references.Add(key,pace);
            }
            return pace;
        }
        internal static HumanCornerPace SelectRoute(string track,string content,int path,string car,string handling,string layout)
        {
            // A historical fitted provenance lap is never a free-standing learned line.
            var entry=Entries.SingleOrDefault(e=>!e.HasFittedRoute&&e.MatchesIdentity(track,content,path,car,handling,layout));
            return entry==null?null:ReferenceFor(entry,false);
        }
        internal static PublishedCircuitAiProfile Select(string track,string content,int path,string car,string handling,string setup,string layout=null,bool? useFallbacks=null)
        {
            var entry=Entries.SingleOrDefault(e=>e.MatchesIdentity(track,content,path,car,handling,layout));
            if(entry==null)return null;
            var fitted=entry.Fitted?.Value;
            var reference=fitted==null?ReferenceFor(entry,useFallbacks??entry.settings.useQualifiedPaceFallbacks):fitted.Reference;
            var settings=JsonConvert.DeserializeObject<AiRaceSettings>(JsonConvert.SerializeObject(entry.settings));
            if(fitted?.Error!=null)ClearFittedRouteSettings(settings);
            return new PublishedCircuitAiProfile { Provenance=entry,Reference=reference,Fitted=fitted,
                RequiresCurrentRouteValidation=fitted?.Main!=null,PaceSetupMatched=reference!=null&&!entry.routeOnly&&entry.MatchesSetup(setup),
                Settings=settings };
        }
        internal static PublishedCircuitAiProfile SelectForRace(string track,string content,int path,string car,string handling,string setup,string layout=null,bool? useFallbacks=null)
        {
            var matched=Select(track,content,path,car,handling,setup,layout,useFallbacks);
            if(matched!=null)return matched;
            // A circuit's accepted controller settings remain useful after map
            // editing. Recorded trajectories/pace still require layout identity.
            var entry=Entries.SingleOrDefault(e=>e.retainSettingsAcrossLayouts&&e.track==track
                &&e.pathIndex==path&&e.vehicle==car&&e.handlingSha256==handling);
            if(entry==null)return null;
            var settings=JsonConvert.DeserializeObject<AiRaceSettings>(JsonConvert.SerializeObject(entry.settings));
            if(entry.HasFittedRoute)
            {
                ClearFittedRouteSettings(settings);
                return new PublishedCircuitAiProfile {Provenance=entry,Settings=settings};
            }
            bool compatibleLayout=TrackLayoutIdentity.CompatibleAiRoute(track,content,layout,entry.contentSha256,entry.layoutSha256);
            if(!compatibleLayout)
            {
                settings.defensiveLaneExclusions=Array.Empty<AiDefensiveLaneExclusion>();
                settings.approachCoastRegions=Array.Empty<AiApproachCoastRegion>();
                settings.steeringTangentRegions=settings.steeringTangentRegions?.Where(region=>!region.clearMainOnly).ToArray();
            }
            bool carryRoute=entry.references.Length!=0&&compatibleLayout;
            var reference=carryRoute?ReferenceFor(entry,false):null;
            if(reference!=null)settings.useConquestHumanPaceGuide=false;
            return new PublishedCircuitAiProfile { Provenance=entry,Reference=reference,
                RequiresCurrentRouteValidation=reference!=null,PaceSetupMatched=false,Settings=settings };
        }
        internal static void ClearFittedRouteSettings(AiRaceSettings settings)
        {
            settings.defensiveLaneExclusions=Array.Empty<AiDefensiveLaneExclusion>();
            settings.approachLiftRegions=Array.Empty<AiApproachLiftRegion>();
            settings.approachCoastRegions=Array.Empty<AiApproachCoastRegion>();
            settings.steeringTangentRegions=settings.steeringTangentRegions?.Where(region=>!region.clearMainOnly).ToArray();
        }
        internal static HumanCornerPace ReadReference(Entry entry,string expectedHash)
        {
            if(expectedHash.Length!=64||expectedHash.Any(c=>!Uri.IsHexDigit(c)))
                throw new InvalidOperationException("Invalid published AI reference hash.");
            byte[] bytes;
            using(var stream=OpenDrivingReference(expectedHash))
            {
                if(stream==null)return null;
                using(var gzip=new GZipStream(stream,CompressionMode.Decompress))
                using(var buffer=new MemoryStream())
                {
                    var chunk=new byte[8192];int count;
                    while((count=gzip.Read(chunk,0,chunk.Length))>0)
                    {
                        if(buffer.Length+count>8*1024*1024)throw new InvalidOperationException("Published AI reference exceeds bound.");
                        buffer.Write(chunk,0,count);
                    }
                    bytes=buffer.ToArray();
                }
            }
            string actual;using(var sha=SHA256.Create())actual=BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-","").ToLowerInvariant();
            if(actual!=expectedHash)throw new InvalidOperationException("Published AI reference hash mismatch.");
            var lap=JsonConvert.DeserializeObject<HumanDrivingLap>(Encoding.UTF8.GetString(bytes));
            bool identity=lap!=null&&(entry.routeOnly
                ?entry.track==lap.track&&entry.pathIndex==lap.pathIndex&&
                    (entry.aiOnly?entry.geometrySourceVehicle==lap.vehicle&&(!entry.independentHumanGeometry||
                        entry.geometrySourceRun==lap.runId&&entry.geometrySourceHandling==lap.handlingSha256&&
                        (entry.HasFittedRoute?lap.contentSha256==entry.geometrySourceContentSha256&&lap.layoutSha256==entry.geometrySourceLayoutSha256
                            :TrackLayoutIdentity.Compatible(lap.track,entry.contentSha256,entry.layoutSha256,lap.contentSha256,lap.layoutSha256)))
                        :entry.vehicle==lap.vehicle&&entry.handlingSha256==lap.handlingSha256)
                :entry.Matches(lap.track,lap.contentSha256,lap.pathIndex,lap.vehicle,lap.handlingSha256,lap.setup,lap.layoutSha256));
            // Route-only imports were tested on this profile's layout and are
            // revalidated by the shared main/passing/defending builder. Never pace.
            if(!identity
                ||HumanQuickLapRules.Rejection(lap,null)!=null)
                throw new InvalidOperationException("Published AI reference is not a qualified matching lap.");
            return new HumanCornerPace(lap,actual);
        }
    }
}
