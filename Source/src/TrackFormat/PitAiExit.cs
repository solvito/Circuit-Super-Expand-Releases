using System;
using System.Collections.Generic;

namespace CircuitSuperExpand.TrackFormat
{
    public sealed class PitAiExit
    {
        private const float MergeLookahead = 24;
        private readonly Point3[] exitPath;
        private readonly Point3 merge, direction;
        private readonly float corridor;

        public readonly Point3[] MainContinuation;

        public PitAiExit(TrackData track, PitLane pit, int lastLimiterSegment)
        {
            merge = pit.points[pit.points.Length - 1];
            var before = pit.points[pit.points.Length - 2];
            float length = RaceFeatureRules.Distance(before, merge);
            direction = new Point3((merge.x - before.x) / length, 0, (merge.z - before.z) / length);
            corridor = pit.width * .7f + 2;

            // Keep upstream overlap if a car leaves the limiter to avoid traffic.
            int first = Math.Max(0, lastLimiterSegment - 1);
            exitPath = new Point3[pit.points.Length - first];
            Array.Copy(pit.points, first, exitPath, 0, exitPath.Length);

            var route = track.centreline;
            var continuation = new List<Point3>();
            float distance = 0;
            int index = pit.exitPointIndex;
            while (distance < MergeLookahead && continuation.Count < route.Length - 1)
            {
                int next = (index + 1) % route.Length;
                continuation.Add(route[next]);
                distance += RaceFeatureRules.Distance(route[index], route[next]);
                index = next;
            }
            MainContinuation = continuation.ToArray();
        }

        public bool NeedsPitRoute(Point3 position)
        {
            float along = (position.x - merge.x) * direction.x + (position.z - merge.z) * direction.z;
            return along < 0 && RaceFeatureRules.DistanceToLane(position, exitPath) <= corridor;
        }
    }
}
