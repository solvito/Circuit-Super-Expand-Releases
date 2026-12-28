using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace CircuitSuperExpand.TrackFormat
{
    // Plain serializable fields work with Unity 2020 JsonUtility without game references.
    [Serializable] public sealed class TrackManifest
    {
        public int schemaVersion;
        public string trackId;
        public string displayName;
        public string requiredRuntimeVersion;
        public string gameBuild;
        public string gameAssemblySha256;
        public string unityVersion;
        public string contentFile;
        public string contentSha256;
        public string[] dependencies;
    }

    [Serializable] public struct Point3
    {
        public float x, y, z;
        public Point3(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }
    }

    [Serializable] public struct Spawn
    {
        public Point3 position;
        public float yaw;
    }

    [Serializable] public struct Checkpoint
    {
        public int pointIndex;
        public Point3 begin;
        public Point3 end;
    }

    // Distances are fractions of the closed centreline. Store a finish-line crossing as two ranges.
    [Serializable] public struct CautionArea
    {
        public float start, end;
        public CautionArea(float start,float end) { this.start=start; this.end=end; }
    }

    public sealed class CircuitCautionMap
    {
        private readonly Point3[] road;
        private readonly float[] distances;
        public CircuitCautionMap(Point3[] road)
        {
            this.road=road;
            distances=new float[road.Length+1];
            for(int i=0;i<road.Length;i++)
            {
                var a=road[i];var b=road[(i+1)%road.Length];
                float dx=b.x-a.x,dz=b.z-a.z;
                distances[i+1]=distances[i]+(float)Math.Sqrt(dx*dx+dz*dz);
            }
        }

        public float Progress(Point3 point)
        {
            float best=float.PositiveInfinity,station=0;
            for(int i=0;i<road.Length;i++)
            {
                var a=road[i];var b=road[(i+1)%road.Length];
                float dx=b.x-a.x,dz=b.z-a.z,lengthSquared=dx*dx+dz*dz;
                if(lengthSquared<.0001f)continue;
                float t=Math.Max(0,Math.Min(1,((point.x-a.x)*dx+(point.z-a.z)*dz)/lengthSquared));
                float x=a.x+t*dx-point.x,z=a.z+t*dz-point.z,d=x*x+z*z;
                if(d>=best)continue;
                best=d;station=distances[i]+t*(distances[i+1]-distances[i]);
            }
            float length=distances[road.Length];
            return length>0 && station<length?station/length:0;
        }

        public static bool Contains(CautionArea[] areas,float progress)
        {
            if(areas!=null)foreach(var area in areas)
                if(progress>=area.start && progress<area.end)return true;
            return false;
        }

        public IEnumerable<CautionArea> Segment(Point3 from,Point3 to)
        {
            float a=Progress(from),b=Progress(to);
            float min=Math.Min(a,b),max=Math.Max(a,b);
            if(max-min>.5f)
            {
                if(min>0)yield return new CautionArea(0,min);
                if(max<1)yield return new CautionArea(max,1);
            }
            else if(max>min)yield return new CautionArea(min,max);
        }

        public static CautionArea[] Set(CautionArea[] existing,IEnumerable<CautionArea> selection,bool enabled)
        {
            var result=new List<CautionArea>(existing??Array.Empty<CautionArea>());
            foreach(var area in selection)
            {
                if(enabled){result.Add(area);continue;}
                var kept=new List<CautionArea>();
                foreach(var old in result)
                {
                    if(old.end<=area.start||old.start>=area.end){kept.Add(old);continue;}
                    if(old.start<area.start)kept.Add(new CautionArea(old.start,area.start));
                    if(old.end>area.end)kept.Add(new CautionArea(area.end,old.end));
                }
                result=kept;
            }
            result.Sort((a,b)=>a.start.CompareTo(b.start));
            var merged=new List<CautionArea>();
            foreach(var area in result)
            {
                int last=merged.Count-1;
                if(last>=0 && area.start<=merged[last].end)
                    merged[last]=new CautionArea(merged[last].start,Math.Max(area.end,merged[last].end));
                else merged.Add(area);
            }
            return merged.ToArray();
        }
    }

    [Serializable] public sealed class TrackData
    {
        public bool closed;
        public float roadWidth;
        public string surfaceId;
        public Point3[] centreline;
        public ElevationKey[] elevation;
        public Checkpoint[] checkpoints;
        public Spawn[] spawns;
        public float playerCameraYaw;
        public TrackFeatures features;
        public AiTrackKnowledge ai;
        public CautionArea[] cautionAreas;
        public VehicleAiSetup[] vehicleAi;
        public TrackRaceFeatures raceFeatures;
        public VisualScenery visualScenery;

        public TrackData WithAi(AiTrackKnowledge knowledge)
        {
            var copy = (TrackData)MemberwiseClone();
            copy.ai = knowledge;
            return copy;
        }
    }

    public static class PackageRules
    {
        public const string RuntimeVersion = "0.2.0";
        public const string AiRuntimeVersion = "0.8.0";
        public const string AiRacingRuntimeVersion = "0.21.0";
        public const string AiAggressiveRuntimeVersion = "0.23.0";
        public static string RacingRuntimeVersion(AiRaceSettings settings)
        { return settings != null && settings.overrideTrafficAggression ? AiAggressiveRuntimeVersion : AiRacingRuntimeVersion; }
        public const string RaceRuntimeVersion = "0.11.0";
        public const string DecorationRuntimeVersion = "0.13.0";
        public const string BarrierRuntimeVersion = "0.15.0";
        public const string NativeAssetsRuntimeVersion = "0.16.0";
        public const string KerbRuntimeVersion = "0.17.0";
        public const string KerbJoinsRuntimeVersion = "0.18.0";
        public const string GroupedPenaltyRuntimeVersion = "0.20.0";
        public const string BrakeMarkersRuntimeVersion = "0.25.0";
        public const string ShortBrakeMarkersRuntimeVersion = "0.26.0";
        public const string CompactBrakeMarkersRuntimeVersion = "0.27.0";
        public static bool UsesNativeAssets(TrackData data) {return NativePropCatalog.HasProps(data)||(data!=null&&data.features!=null&&data.features.roadAppearance!=null&&data.features.roadAppearance.enabled);}
        public const string LegacyRuntimeVersion = "0.1.0";
        public const string GameBuild = "14824651";
        public const string AssemblySha256 = "f171fdbdf51ae449bb366e6e32a590ce6c1e7f0bce4a802a7b511fabf45e4dcd";
        public const string UnityVersion = "2020.3.40f1";
        public const int MaxJsonBytes = 2 * 1024 * 1024;
        public const string LargeSceneryRuntimeVersion = "0.29.16";

        public const string PropPhysicsRuntimeVersion = "0.29.18";
        public const string PromotedPropsRuntimeVersion = "0.29.19";
        public const string BodyPaintRuntimeVersion = "0.29.21";
        public const string VehicleAiRuntimeVersion = "0.29.32";
        public const string RecordedLapAiRuntimeVersion = "0.29.34";
        public const string RaisedSpectatorRuntimeVersion = "0.29.36";
        public const string ManualPriorityRuntimeVersion = "0.29.145";
        public const string WaypointTargetRuntimeVersion = "0.29.147";
        public const string WaypointActionRuntimeVersion = "0.29.146";

        public const string ElevationRuntimeVersion = "0.29.213";
        public static string RequiredRuntimeVersion(int schemaVersion, TrackData data)
        {
            if (data?.elevation?.Length > 0) return ElevationRuntimeVersion;
            if (data?.vehicleAi != null && Array.Exists(data.vehicleAi, s => s?.pitEntryKnots?.Length > 0)) return "0.29.212";
            if (KerbRampBuilder.HasSinglePlaneRoofs(data)) return "0.29.175";
            if (KerbRampBuilder.HasRoofs(data)) return "0.29.173";
            if(data?.vehicleAi!=null && Array.Exists(data.vehicleAi,s=>s?.pitExitKnots?.Length>0))return "0.29.160";
            if(data?.vehicleAi!=null && Array.Exists(data.vehicleAi,s=>s?.draftPedalAdvanceMetres>0))return "0.29.158";
            if(data?.ai?.racing?.passPullOutMetres>0 || data?.vehicleAi!=null && Array.Exists(data.vehicleAi,s=>s?.settings?.passPullOutMetres>0))return "0.29.157";
            if(data?.vehicleAi!=null && Array.Exists(data.vehicleAi,s=>s?.raceStartKnots?.Length>0))return "0.29.155";
            if(data?.cautionAreas?.Length>0)return "0.29.150";
            if (data?.vehicleAi != null && Array.Exists(data.vehicleAi, s => s?.HasLine == true &&
                Array.Exists(s.lineKnots, k => k.passingArea)))
                return "0.29.148";
            if (data?.vehicleAi != null && Array.Exists(data.vehicleAi, s => s?.HasLine == true &&
                Array.Exists(s.lineKnots, k => k.waypointTargetKmh != 0)))
                return WaypointTargetRuntimeVersion;
            if (data?.vehicleAi != null && Array.Exists(data.vehicleAi, s => s?.HasLine == true &&
                Array.Exists(s.lineKnots, k => k.waypointAction != AiWaypointAction.Automatic || k.waypointColor != 0)))
                return WaypointActionRuntimeVersion;
            if (data?.vehicleAi != null && Array.Exists(data.vehicleAi, setup => setup?.preferManualSetup == true))
                return ManualPriorityRuntimeVersion;
            if (data?.visualScenery != null) return data.visualScenery.formatVersion == 2
                ? VisualSceneryCodec.GlazedRuntimeVersion : VisualSceneryCodec.RuntimeVersion;
            var objects = data?.features?.objects;
            if (objects != null && Array.Exists(objects, FeatureRules.IsRaisedSpectator)) return RaisedSpectatorRuntimeVersion;
            if (data?.vehicleAi?.Length > 0)
                return Array.Exists(data.vehicleAi, setup=>setup?.useRecordedLaps==true)?RecordedLapAiRuntimeVersion:VehicleAiRuntimeVersion;
            if (objects != null && Array.Exists(objects, o => o != null && o.customPaint)) return BodyPaintRuntimeVersion;
            if (NativePropCatalog.UsesPromotedProps(data)) return PromotedPropsRuntimeVersion;
            if (objects != null && Array.Exists(objects, o => o != null && o.physics != PropPhysics.Default)) return PropPhysicsRuntimeVersion;
            if (objects != null && objects.Length > 2048) return LargeSceneryRuntimeVersion;
            if (BrakeMarkerRules.HasCompactMarkers(data)) return CompactBrakeMarkersRuntimeVersion;
            if (BrakeMarkerRules.HasShortMarkers(data)) return ShortBrakeMarkersRuntimeVersion;
            if (BrakeMarkerRules.HasMarkers(data)) return BrakeMarkersRuntimeVersion;
            if (data?.ai?.racing != null) return RacingRuntimeVersion(data.ai.racing);
            if (PenaltyContactRules.UsesGroups(data)) return GroupedPenaltyRuntimeVersion;
            if (KerbRampBuilder.HasOutlines(data)) return KerbJoinsRuntimeVersion;
            if (KerbRampBuilder.HasRamps(data)) return KerbRuntimeVersion;
            if (UsesNativeAssets(data)) return NativeAssetsRuntimeVersion;
            if (BarrierGeometry.UsesExtendedFeatures(data)) return BarrierRuntimeVersion;
            if (FeatureRules.HasDecorations(data)) return DecorationRuntimeVersion;
            return schemaVersion == 1 ? LegacyRuntimeVersion : schemaVersion == 2 ? RuntimeVersion : schemaVersion == 3 ? AiRuntimeVersion : RaceRuntimeVersion;
        }

        public static List<string> Validate(TrackManifest manifest, TrackData data)
        {
            var errors = new List<string>();
            if (manifest == null) { errors.Add("Manifest is missing."); return errors; }
            if (manifest.schemaVersion < 1 || manifest.schemaVersion > 4) errors.Add("Only experimental schemas 1–4 are supported.");
            if (manifest.trackId == null || !Regex.IsMatch(manifest.trackId, @"^cse\.[a-z0-9][a-z0-9.-]{2,63}$"))
                errors.Add("Track ID must be a unique cse. identifier with lowercase letters, digits, dots or hyphens.");
            if (string.IsNullOrWhiteSpace(manifest.displayName) || manifest.displayName.Length > 100)
                errors.Add("Display name must contain 1–100 characters.");
            if (manifest.requiredRuntimeVersion != RequiredRuntimeVersion(manifest.schemaVersion,data))
                errors.Add("Unsupported runtime/schema combination.");
            if (manifest.schemaVersion >= 2 && manifest.dependencies == null) errors.Add("Schemas 2 and 3 must explicitly declare dependencies (empty for built-in primitives).");
            if (manifest.dependencies != null && manifest.dependencies.Length != 0) errors.Add("External content dependencies are not supported by this adapter.");
            if (manifest.gameBuild != GameBuild || manifest.gameAssemblySha256 != AssemblySha256)
                errors.Add("Unsupported game build/assembly identity.");
            if (manifest.unityVersion != UnityVersion) errors.Add("Unsupported Unity authoring version.");
            if (manifest.contentFile != "track.json") errors.Add("Content filename must be track.json.");
            if (manifest.contentSha256 == null || !Regex.IsMatch(manifest.contentSha256, "^[0-9a-f]{64}$"))
                errors.Add("Content SHA256 must be 64 lowercase hexadecimal characters.");
            if (data == null) { errors.Add("Track data is missing."); return errors; }
            if(data.cautionAreas!=null)
                foreach(var area in data.cautionAreas)
                    if(!Finite(area.start)||!Finite(area.end)||area.start<0||area.end>1||area.start>=area.end)
                    {errors.Add("Caution areas must be increasing ranges within one lap.");break;}
            if (data.elevation?.Length > 0 && manifest.schemaVersion < 2) errors.Add("Elevation requires schema 2 or later.");
            if (data.visualScenery != null && manifest.schemaVersion < 2) errors.Add("Visual scenery requires schema 2 or later.");
            VisualSceneryCodec.Validate(data.visualScenery, errors, data.features?.objects, data.raceFeatures?.pitLane);
            if (!data.closed) errors.Add("The initial proof supports closed circuits only.");
            if (!Finite(data.roadWidth) || data.roadWidth < 4 || data.roadWidth > 40)
                errors.Add("Road width must be between 4 and 40 Unity units.");
            if (data.surfaceId == null || !Regex.IsMatch(data.surfaceId, "^drivingsurfacematerial-[a-z0-9-]+$"))
                errors.Add("Surface must reference a game driving-surface descriptor by its exact ID.");
            var points = data.centreline;
            if (points == null || points.Length < 4 || points.Length > 2048)
                errors.Add("Centreline must contain 4–2048 unique consecutive points.");
            else
            {
                for (int i = 0; i < points.Length; i++)
                {
                    var a = points[i]; var b = points[(i + 1) % points.Length];
                    if (!ValidPoint(a)) errors.Add("Invalid centreline position at " + i);
                    if (Math.Abs(a.y) > 0.001f) errors.Add("Plan coordinates require y=0. Author height in the elevation profile.");
                    if (DistanceSquared(a, b) < 0.01f) errors.Add("Degenerate centreline edge at " + i);
                }
                // Reject crossings: the first package has no grade-separated geometry.
                for (int i = 0; i < points.Length; i++)
                    for (int j = i + 2; j < points.Length; j++)
                    {
                        if (i == 0 && j == points.Length - 1) continue;
                        if (Crosses(points[i], points[(i + 1) % points.Length], points[j], points[(j + 1) % points.Length]))
                            errors.Add("Centreline intersects itself at edges " + i + " and " + j);
                    }
            }
            var cps = data.checkpoints;
            if (cps == null || cps.Length < 2 || cps.Length > 128) errors.Add("Provide 2–128 ordered checkpoints, start/finish first.");
            else
            {
                var used = new HashSet<int>(); int previous = -1;
                foreach (var cp in cps)
                {
                    if (points == null || cp.pointIndex < 0 || cp.pointIndex >= points.Length || !used.Add(cp.pointIndex))
                        errors.Add("Checkpoint has invalid or duplicate centreline index.");
                    if (cp.pointIndex <= previous) errors.Add("Checkpoint indices must follow centreline order.");
                    previous = cp.pointIndex;
                    if (!ValidPoint(cp.begin) || !ValidPoint(cp.end) || DistanceSquared(cp.begin, cp.end) < 1)
                        errors.Add("Checkpoint segment is invalid or too short.");
                }
            }
            if (data.spawns == null || data.spawns.Length < 1 || data.spawns.Length > 12)
                errors.Add("The measured reference grid supports 1–12 spawn markers; other limits remain unverified.");
            else foreach (var spawn in data.spawns)
                if (!ValidPoint(spawn.position) || !Finite(spawn.yaw)) errors.Add("Invalid spawn pose.");
            if (!Finite(data.playerCameraYaw)) errors.Add("Invalid camera yaw.");
            if (!FeatureRules.KnownSurface(data.surfaceId)) errors.Add("Unknown installed surface ID.");
            if (manifest.schemaVersion == 1 && data.features != null) errors.Add("Schema 1 cannot contain schema 2 features.");
            if(manifest.schemaVersion<3 && data.ai!=null) errors.Add("AI knowledge requires schema 3 and runtime 0.8.0.");
            if(manifest.schemaVersion==3 && data.ai==null) errors.Add("Schema 3 AI knowledge is missing.");
            if(manifest.schemaVersion<4 && data.raceFeatures!=null) errors.Add("Pit lanes and corner-cut zones require schema 4.");
            if(manifest.schemaVersion<2 && data.vehicleAi?.Length>0) errors.Add("Per-car AI requires schema 2 or later.");
            if (manifest.schemaVersion >= 2)
            {
                FeatureRules.Validate(data, errors);
                if (errors.Count == 0)
                    try {
                        var road=RoadRibbonBuilder.Build(data);
                        FeatureRules.ValidateGeometry(data,road,errors);
                        if(errors.Count==0 && data.ai!=null) AiKnowledgeRules.Validate(data,road,errors);
                        if(errors.Count==0 && manifest.schemaVersion==4) RaceFeatureRules.Validate(data,road,errors);
                        if(errors.Count==0) VehicleAiSetup.Validate(data,road,errors);
                    }
                    catch (InvalidOperationException e) { errors.Add(e.Message); }
            }
            return errors;
        }

        public static bool Finite(float x) { return !float.IsNaN(x) && !float.IsInfinity(x); }
        private static bool ValidPoint(Point3 p)
        {
            return Finite(p.x) && Finite(p.y) && Finite(p.z) && Math.Abs(p.x) <= 10000 && Math.Abs(p.y) <= 1000 && Math.Abs(p.z) <= 10000;
        }
        private static float DistanceSquared(Point3 a, Point3 b)
        { float x = a.x - b.x, y = a.y - b.y, z = a.z - b.z; return x * x + y * y + z * z; }
        private static float Side(Point3 a, Point3 b, Point3 p)
        { return (b.x - a.x) * (p.z - a.z) - (b.z - a.z) * (p.x - a.x); }
        private static bool Crosses(Point3 a, Point3 b, Point3 c, Point3 d)
        { return Side(a, b, c) * Side(a, b, d) < 0 && Side(c, d, a) * Side(c, d, b) < 0; }
    }
}
