using System;
using System.IO;
using CircuitSuperExpand.AI;
using CircuitSuperExpand.TrackFormat;
using Newtonsoft.Json;

namespace CircuitSuperExpand.RuntimeIntegration
{
    internal static class SectorTelemetryReference
    {
        internal static SectorTimingRecord Read(string root, string track, int path, string car, string layout, string handling,
            string setup, string key, string owner, string name)
        {
            if (!Directory.Exists(root)) return null;
            foreach (var file in HumanReferenceArchive.Files(root, track, path, car, null, layout, handling, setup))
            {
                var lap = JsonConvert.DeserializeObject<HumanDrivingLap>(File.ReadAllText(file.Path));
                if (lap.track != track || lap.pathIndex != path || lap.vehicle != car || lap.handlingSha256 != handling || lap.setup != setup
                    || !TrackLayoutIdentity.Compatible(track, null, layout, lap.contentSha256, lap.layoutSha256)
                    || HumanQuickLapRules.Rejection(lap, null) != null) continue;
                var clock = new SectorLapClock();
                bool started = false;
                foreach (var sample in lap.samples)
                {
                    // The native recording starts when the nose crosses the line;
                    // the centre can still project onto the previous lap's end.
                    if (!started && sample.routeTime > .15) continue;
                    started = true;
                    clock.Observe(sample.routeTime, sample.seconds);
                }
                return new SectorTimingRecord { Key = key, Owner = owner, Name = name, Seconds = lap.seconds,
                    Sectors = clock.Complete(lap.seconds), Source = "qualified-human-telemetry:" + lap.id };
            }
            return null;
        }

    }
}
