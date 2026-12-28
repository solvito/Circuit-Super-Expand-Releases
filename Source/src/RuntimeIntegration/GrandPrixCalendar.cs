using System;
using System.Collections.Generic;
using System.Linq;
using CircuitSuperExpand.TrackFormat;

namespace CircuitSuperExpand.RuntimeIntegration
{
    internal sealed class GrandPrixCup
    {
        internal readonly string Vehicle, Template, Title, Name;
        internal readonly Guid Id;
        internal readonly string[] Tracks;

        internal GrandPrixCup(string vehicle, string template, string title, string key, int number, string[] tracks)
        {
            Vehicle = vehicle;
            Template = "racescenario-grandprix-" + template;
            Title = title;
            Name = "cse-gp-v1-" + vehicle + "-" + key;
            Id = new Guid(0x43534547, 0x5001, (short)number, 0x80, 0, 0, 0, 0, 0, 0, 1);
            Tracks = tracks;
        }
    }

    internal static class GrandPrixCalendar
    {
        internal const string Piccino = "bambino-cup-bambino";

        // Recognize only the supported game's inverted Pro table. Preserve the
        // original data and leave future game fixes and custom tables alone.
        internal static int[] ProAwards(int[] points)
        {
            if (points == null || !points.SequenceEqual(new[] { 400, 320, 230, 240, 200, 160, 120, 100, 80, 60, 40, 20 }))
                return points;
            var corrected = (int[])points.Clone();
            corrected[2] = 280;
            return corrected;
        }

        internal static bool CanResume(GrandPrixCup cup, string vehicle, int lastEvent, int completed) =>
            vehicle == cup.Vehicle && lastEvent >= 0 && lastEvent < cup.Tracks.Length * 2 - 1
                && completed == lastEvent + 1;

        private const string Astra = "cse.astra-circuit", Monza = "cse.track.20b4c410cb60",
            Zandvoort = "cse.zandvoort", Phillip = "cse.phillip-island", Faenza = "cse.jmg-faenza",
            Silverstone = "cse.silverstone", Barcelona = "cse.barcelona", Hockenheim = "cse.hockenheim",
            Hungary = "cse.hungaroring", Nurburgring = "cse.nurburgring-gp", Indy = "cse.indianapolis-road",
            Glen = "cse.watkins-glen", RoadAmerica = "cse.road-america", BuenosAires = "cse.buenos-aires",
            Interlagos = "cse.interlagos";

        // Saves store the next event by index, not by venue. These numbers, keys and ordered
        // calendars are permanent. Never compact a calendar around missing packages or new AI.
        internal static IEnumerable<GrandPrixCup> Cups(IDictionary<string, ValidatedTrackPackage> packages = null)
        {
            // Resolve the replacement in the same calendar slot. Keep the original
            // schedule for history and installations that still have the old track.
            const string replacement = "cse.monza-2";
            var monzaRound = packages != null && !packages.ContainsKey(Monza)
                && packages.ContainsKey(replacement) ? replacement : Monza;
            // The opening Piccino cup can be driven entirely on already installed lines.
            yield return new GrandPrixCup(Piccino, "piccino", "Piccino Sprint", "sprint", 101,
                new[] { Barcelona, Hungary, Hockenheim, RoadAmerica, BuenosAires });
            yield return new GrandPrixCup(Piccino, "piccino", "Piccino Masters", "masters", 102,
                new[] { Faenza, Zandvoort, Nurburgring, Silverstone, monzaRound });
            yield return new GrandPrixCup(Piccino, "piccino", "Piccino World Cup", "world", 103,
                new[] { Phillip, Indy, Glen, Interlagos, Astra });

            foreach (var car in new[] {
                new { Key = 2, Vehicle = "rally-vost", Template = "rally-hatchback", Label = "Vost" },
                new { Key = 3, Vehicle = "gt-panther", Template = "gt", Label = "Panther" },
                new { Key = 4, Vehicle = "50s-gt-brusso", Template = "50sGT", Label = "Brusso" },
                new { Key = 5, Vehicle = "prototype-conquest", Template = "prototype", Label = "Conquest" },
                new { Key = 6, Vehicle = "eurotruck-geiger", Template = "euro-trucks", Label = "Bonk" },
                new { Key = 7, Vehicle = "60s-gp-osprey", Template = "60sGP", Label = "Osprey" },
                new { Key = 8, Vehicle = "80s-gp-generic", Template = "80sGP", Label = "Mantra" },
                new { Key = 9, Vehicle = "gp-spectre", Template = "gp", Label = "Storm" }
            })
            {
                yield return new GrandPrixCup(car.Vehicle, car.Template, car.Label + " Americas", "americas",
                    car.Key * 100 + 1, new[] { Indy, Glen, RoadAmerica, BuenosAires, Interlagos });
                yield return new GrandPrixCup(car.Vehicle, car.Template, car.Label + " Europa", "europa",
                    car.Key * 100 + 2, new[] { Barcelona, Hockenheim, Nurburgring, Hungary, monzaRound });
                var world = new List<string> { Phillip, Faenza };
                if (car.Vehicle != "prototype-conquest") world.Add(Zandvoort);
                world.Add(Silverstone);
                if (car.Vehicle == "gt-panther" || car.Vehicle == "gp-spectre") world.Add(Astra);
                yield return new GrandPrixCup(car.Vehicle, car.Template, car.Label + " World Cup", "world",
                    car.Key * 100 + 3, world.ToArray());
            }
        }

        internal static bool HasAuthoredLine(string vehicle, TrackData track)
        {
            var ai = VehicleAiSetup.Find(track, vehicle);
            return ai != null && ai.preferManualSetup && ai.authoredLineOnly && ai.HasLine
                && string.IsNullOrEmpty(ai.routeSourceVehicle);
        }

        internal static bool Eligible(string vehicle, TrackData track)
        {
            var pit = track?.raceFeatures?.pitLane;
            return track?.closed == true && track.spawns?.Length >= 12 && pit?.enabled == true
                && pit.stalls?.Length >= 12 && (vehicle == Piccino || HasAuthoredLine(vehicle, track));
        }

        internal static bool Available(GrandPrixCup cup, IDictionary<string, ValidatedTrackPackage> packages) =>
            cup.Tracks.All(id => packages.TryGetValue(id, out var package)
                && package?.Manifest.trackId == id && Eligible(cup.Vehicle, package.Data));
    }
}
