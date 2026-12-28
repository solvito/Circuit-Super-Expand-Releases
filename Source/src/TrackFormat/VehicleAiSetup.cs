using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace CircuitSuperExpand.TrackFormat
{
    [Serializable] public sealed class VehicleAiSetup
    {
        public string vehicle;
        public AiRaceSettings settings = new AiRaceSettings();
        public bool authoredLineOnly;
        public bool preferManualSetup;
        public bool steerWithPreviewOnAuthoredLine;
        public bool useRecordedLaps;
        public string routeSourceVehicle;
        public float lineSpacing = 4;
        public AiKnot[] lineKnots = new AiKnot[0];

        public static VehicleAiSetup Find(TrackData track, string vehicle)
        {
            return track.vehicleAi?.FirstOrDefault(setup => setup.vehicle == vehicle);
        }

        public AiKnot[] raceStartKnots;
        public AiKnot[] pitExitKnots;
        public AiKnot[] pitEntryKnots;
        public float draftPedalAdvanceMetres;
        public const float MaxDraftPedalAdvanceMetres = 30;

        public bool HasLine => lineKnots != null && lineKnots.Length > 0;

        public bool InheritsAutomaticRoute()
        {
            return preferManualSetup && !HasLine && !authoredLineOnly && string.IsNullOrEmpty(routeSourceVehicle);
        }

        public AiTrackKnowledge Line()
        {
            return new AiTrackKnowledge { maximumSpacing = lineSpacing, knots = lineKnots, racing = settings };
        }

        public static void ValidateSettings(VehicleAiSetup setup)
        {
            if (setup == null || !ValidVehicle(setup.vehicle)) throw new ArgumentException("Invalid per-car AI vehicle ID.");
            if (!string.IsNullOrEmpty(setup.routeSourceVehicle) &&
                (!ValidVehicle(setup.routeSourceVehicle) || setup.authoredLineOnly))
                throw new ArgumentException("Choose either an authored-only line or a published route source.");
            if (!PackageRules.Finite(setup.draftPedalAdvanceMetres) || setup.draftPedalAdvanceMetres < 0 ||
                setup.draftPedalAdvanceMetres > MaxDraftPedalAdvanceMetres)
                throw new ArgumentException("Draft pedal advance must be between 0 and 30 metres.");
            AiRaceSettings.Validate(setup.settings);
        }

        private static bool ValidVehicle(string vehicle)
        {
            return vehicle != null && Regex.IsMatch(vehicle, @"\A[a-z0-9][a-z0-9-]{1,63}\z");
        }

        internal static void Validate(TrackData track, RoadRibbonMesh road, List<string> errors)
        {
            if (track.vehicleAi == null) return;
            if (track.vehicleAi.Length > 64)
            {
                errors.Add("A circuit supports at most 64 per-car AI setups.");
                return;
            }
            var vehicles = new HashSet<string>(StringComparer.Ordinal);
            foreach (var setup in track.vehicleAi)
            {
                try
                {
                    ValidateSettings(setup);
                    if (!vehicles.Add(setup.vehicle)) throw new ArgumentException("Duplicate AI setup for " + setup.vehicle + ".");
                }
                catch (ArgumentException error)
                {
                    errors.Add(error.Message);
                    continue;
                }
                ValidateOpenLine(setup.raceStartKnots, "Race Start", setup.vehicle, road, null, errors);
                if (setup.pitEntryKnots?.Length > 0)
                {
                    var pit = track.raceFeatures?.pitLane;
                    if (pit?.enabled != true) errors.Add("Pit Entry requires an enabled pit lane.");
                    else ValidateOpenLine(setup.pitEntryKnots, "Pit Entry", setup.vehicle, road, PitRoadBuilder.Build(pit,track), errors, entering:true);
                    if (setup.pitEntryKnots.Any(k => k.waypointTargetKmh != 0))
                        errors.Add("Pit Entry uses pedal actions only.");
                }
                if (setup.pitExitKnots?.Length > 0)
                {
                    var pit = track.raceFeatures?.pitLane;
                    if (pit?.enabled != true) errors.Add("Pit Exit requires an enabled pit lane.");
                    else ValidateOpenLine(setup.pitExitKnots, "Pit Exit", setup.vehicle, road, PitRoadBuilder.Build(pit,track), errors);
                }
                if (!setup.HasLine) continue;
                var lineErrors = new List<string>();
                AiKnowledgeRules.Validate(track.WithAi(setup.Line()), road, lineErrors);
                errors.AddRange(lineErrors.Select(error => setup.vehicle + ": " + error));
            }
        }

        private static void ValidateOpenLine(AiKnot[] knots, string label, string vehicle, RoadRibbonMesh road,
            RoadRibbonMesh pit, List<string> errors, bool entering=false)
        {
            if (knots == null || knots.Length == 0) return;
            if (knots.Length < 2 || knots.Length > 2048)
            { errors.Add(label + " requires 2–2048 points."); return; }
            bool OnSurface(Point3 point) => FeatureRules.InsideRoad(road,point) || pit != null && FeatureRules.InsideRoad(pit,point);
            for (int i=0; i<knots.Length; i++)
            {
                var knot=knots[i];
                if (!FeatureRules.Point(knot.position) || Math.Abs(knot.position.y)>.001f ||
                    (uint)knot.waypointAction>(uint)AiWaypointAction.Lift || !OnSurface(knot.position) ||
                    pit!=null && knot.waypointTargetKmh!=0 && (knot.waypointTargetKmh<18 || knot.waypointTargetKmh>360))
                { errors.Add("Invalid "+label+" point "+(i+1)+" for "+vehicle); return; }
                if (i==0) continue;
                var a=knots[i-1].position; var b=knot.position;
                double length=Math.Sqrt(AiSpeedProfile.DistanceSquared(a,b));
                int steps=Math.Max(1,(int)Math.Ceiling(length));
                bool valid=length>=.1;
                for (int j=1;valid && j<steps;j++)
                {
                    float t=j/(float)steps;
                    valid=OnSurface(new Point3(a.x+(b.x-a.x)*t,0,a.z+(b.z-a.z)*t));
                }
                if (!valid) { errors.Add(label+" segment "+i+" must stay on the driving surface and have distinct endpoints."); return; }
            }
            if (entering)
            {
                if (!FeatureRules.InsideRoad(road, knots[0].position) ||
                    !FeatureRules.InsideRoad(pit, knots[knots.Length-1].position))
                    errors.Add("Pit Entry must start on the racing road and finish in the pit lane.");
            }
            else if (pit!=null && !FeatureRules.InsideRoad(road, knots[knots.Length-1].position))
                errors.Add("The last Pit Exit point must rejoin the racing road.");
        }
    }
}
