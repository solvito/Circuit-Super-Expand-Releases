using System;
using System.Collections.Generic;

namespace CircuitSuperExpand.TrackFormat
{
    public sealed class PitAiApproach
    {
        public const float MaximumLead = 28f;
        private const float TurnInLead = 16f;
        private const float TurnInExit = 24f;

        public readonly Point3[] MainApproach;
        private readonly Point3[] entryPath;
        private readonly float[] distanceAlongPath;
        private readonly float[] turnRadius;
        private readonly float trackLength;
        private readonly float forkDistance;
        private readonly Point3[] mainRoad;
        private readonly float split;
        private readonly float pitHalfWidth;
        public const float MissLimit = 10f;
        public enum EntryAction { Approach, Reverse, ContinueRace }
        public float LeadDistance => distanceAlongPath[MainApproach.Length - 1];

        public PitAiApproach(TrackData track, PitLane pit, int firstServiceSegment)
        {
            var route = track.centreline;
            trackLength = RaceFeatureRules.Length(route, true);
            for (int i = 1; i <= pit.entryPointIndex; i++)
                forkDistance += RaceFeatureRules.Distance(route[i - 1], route[i]);
            float remaining = Math.Min(MaximumLead, trackLength * .25f);
            int index = pit.entryPointIndex;
            var upstream = new List<Point3> { pit.points[0] };
            while (remaining > .1f)
            {
                int previous = (index + route.Length - 1) % route.Length;
                var a = route[index];
                var b = route[previous];
                float length = RaceFeatureRules.Distance(a, b);
                float t = Math.Min(remaining / length, 1);
                upstream.Add(new Point3(a.x + (b.x - a.x) * t, 0, a.z + (b.z - a.z) * t));
                remaining -= length;
                index = previous;
            }
            upstream.Reverse();
            MainApproach = upstream.ToArray();
            entryPath = new Point3[MainApproach.Length + firstServiceSegment];
            Array.Copy(MainApproach, entryPath, MainApproach.Length);
            Array.Copy(pit.points, 1, entryPath, MainApproach.Length, firstServiceSegment);
            distanceAlongPath = new float[entryPath.Length];
            for (int i = 1; i < entryPath.Length; i++)
                distanceAlongPath[i] = distanceAlongPath[i - 1] + RaceFeatureRules.Distance(entryPath[i - 1], entryPath[i]);

            // Look across the bend rather than measuring one short tessellation
            // edge. The open pit path must never wrap back to the approach.
            turnRadius = new float[entryPath.Length];
            for (int i = MainApproach.Length - 1; i + 1 < entryPath.Length; i++)
            {
                int back = i - 1, ahead = i + 1;
                while (back > 0 && distanceAlongPath[i] - distanceAlongPath[back] < 6) back--;
                while (ahead + 1 < entryPath.Length && distanceAlongPath[ahead] - distanceAlongPath[i] < 6) ahead++;
                var a = entryPath[back]; var b = entryPath[i]; var c = entryPath[ahead];
                float cross = Math.Abs((b.x - a.x) * (c.z - b.z) - (b.z - a.z) * (c.x - b.x));
                if (cross > .001f)
                    turnRadius[i] = RaceFeatureRules.Distance(a, b) * RaceFeatureRules.Distance(b, c)
                        * RaceFeatureRules.Distance(a, c) / (2 * cross);
            }

            // A pit spline may share a long stretch of tarmac with the racing road.
            // Measure a miss on the racing road, from where the pit centre leaves it.
            pitHalfWidth = pit.width * .5f;
            var road = new List<Point3>(MainApproach);
            float reach = distanceAlongPath[entryPath.Length - 1] + MissLimit + 8;
            for (int i = 1; i < route.Length && reach > 0; i++)
            {
                var next = route[(pit.entryPointIndex + i) % route.Length];
                reach -= RaceFeatureRules.Distance(road[road.Count - 1], next);
                road.Add(next);
            }
            mainRoad = road.ToArray();
            float previousStation = LeadDistance, previousGap = 0;
            for (int i = MainApproach.Length; i < entryPath.Length; i++)
            {
                float gap = Project(mainRoad, entryPath[i], out float station);
                split = station;
                if (gap >= track.roadWidth * .5f && gap > previousGap)
                {
                    split = previousStation + (station - previousStation) *
                        (track.roadWidth * .5f - previousGap) / (gap - previousGap);
                    break;
                }
                previousStation = station;
                previousGap = gap;
            }
        }

        private static float Project(Point3[] path, Point3 position, out float station)
        {
            float best = float.MaxValue, along = 0;
            station = 0;
            for (int i = 1; i < path.Length; i++)
            {
                var a = path[i - 1]; var b = path[i];
                float dx = b.x - a.x, dz = b.z - a.z;
                float length = RaceFeatureRules.Distance(a, b);
                if (length < .001f) continue;
                float x = position.x - a.x, z = position.z - a.z;
                float t = Math.Max(0, Math.Min(1, (x * dx + z * dz) / (length * length)));
                x -= t * dx; z -= t * dz;
                float d = x * x + z * z;
                if (d < best) { best = d; station = along + t * length; }
                along += length;
            }
            return (float)Math.Sqrt(best);
        }

        // Use the measured split, since the two roads may share the first part
        // of the entry. Only move a checkpoint back, never past a future gate.
        public bool TryRecoveryPose(float checkpointTime, out Spawn pose)
        {
            pose = default(Spawn);
            if (!PackageRules.Finite(checkpointTime) || checkpointTime < 0 || checkpointTime > 1) return false;
            float station = checkpointTime * trackLength - forkDistance + LeadDistance;
            float target = split - 16f;
            if (station <= target || station > split + MissLimit || target < 0) return false;
            // Do not rewind across the start/finish line.
            if (forkDistance + target - LeadDistance < 0) return false;
            for (int i = 1; i < mainRoad.Length; i++)
            {
                var a = mainRoad[i - 1];
                var b = mainRoad[i];
                float length = RaceFeatureRules.Distance(a, b);
                if (length < .001f) continue;
                if (target > length) { target -= length; continue; }
                float t = target / length;
                var point = new Point3(a.x + (b.x - a.x) * t, 0, a.z + (b.z - a.z) * t);
                if (!NearEntry(point) || CommittedEntry(point, false) != EntryAction.Approach) return false;
                pose = new Spawn { position = point, yaw = (float)(Math.Atan2(b.x - a.x, b.z - a.z) * 180 / Math.PI) };
                return true;
            }
            return false;
        }

        public bool NearEntry(Point3 position) => Project(entryPath, position, out _) <= 8f;

        public EntryAction CommittedEntry(Point3 position, bool reversing)
            => CommittedEntry(position, reversing, null);

        public EntryAction CommittedEntry(Point3 position, bool reversing, Point3? motion)
        {
            float roadGap = Project(mainRoad, position, out float station);
            float past = station - split;
            float laneGap = Project(entryPath, position, out float laneStation);
            if (laneGap <= pitHalfWidth && laneGap < roadGap) return EntryAction.Approach;
            // Near a curved divider the centre can be just outside the nominal
            // lane while the car is already travelling along or into the branch.
            // Reversing here removes all steering and sends the car into the wall.
            if (motion.HasValue && !reversing && past >= 0 && laneGap <= 8)
            {
                if (laneGap < roadGap) return EntryAction.Approach;
                var velocity = motion.Value;
                float speed = (float)Math.Sqrt(velocity.x * velocity.x + velocity.z * velocity.z);
                if (speed > 2)
                {
                    float dt = Math.Min(.5f, 8 / speed);
                    var ahead = new Point3(position.x + velocity.x * dt, 0, position.z + velocity.z * dt);
                    float gap = Project(entryPath, ahead, out float nextStation);
                    float nextRoadGap = Project(mainRoad, ahead, out _);
                    if (nextStation > laneStation + .5f && gap <= 8 &&
                        (gap < nextRoadGap || gap - nextRoadGap < laneGap - roadGap - .5f))
                        return EntryAction.Approach;
                }
            }
            if (past > MissLimit) return EntryAction.ContinueRace;
            if ((reversing && past > -5f) || (past >= 0 && laneGap > pitHalfWidth))
                return EntryAction.Reverse;
            return EntryAction.Approach;
        }

        public float TurnInBrake(Point3 position, float speed, float lateralAcceleration, float deceleration)
        {
            if (!(speed > 10 && lateralAcceleration > 0 && deceleration > 0) || !PackageRules.Finite(speed)) return 0;
            float gap = Project(entryPath, position, out float station);
            if (gap > 8) return 0;
            float limitSquared = speed * speed;
            for (int i = MainApproach.Length - 1; i < turnRadius.Length; i++)
            {
                float distance = distanceAlongPath[i] - station;
                if (distance < -3 || turnRadius[i] <= 0 || turnRadius[i] > AiRacePlan.TightCornerRadius) continue;
                // An off-line car also needs room to converge on the ramp.
                float corner = Math.Max(100, (turnRadius[i] - gap) * lateralAcceleration);
                float reserve = 2 * deceleration * Math.Max(0, distance - speed * .2f);
                limitSquared = Math.Min(limitSquared, corner + reserve);
            }
            return Math.Min(1, Math.Max(0, (speed - (float)Math.Sqrt(limitSquared)) * .5f));
        }

        public bool ContainsTrackProgress(float progress)
        {
            if (!PackageRules.Finite(progress)) return false;
            float beforeFork = forkDistance - (progress - (float)Math.Floor(progress)) * trackLength;
            // Normalize across the finish line and allow the vehicle's front
            // collider to meet the trigger a few metres before its centre.
            if (beforeFork < -trackLength * .5f) beforeFork += trackLength;
            if (beforeFork > trackLength * .5f) beforeFork -= trackLength;
            return beforeFork >= -MissLimit && beforeFork <= LeadDistance + 6f;
        }

        public static float TurnInGrip(float speed, float steeringAngle)
        {
            if (!PackageRules.Finite(speed) || !PackageRules.Finite(steeringAngle)) return 1f;
            float speedWeight = Math.Max(0, Math.Min(1, (speed - 10) / 8));
            float angleWeight = Math.Max(0, Math.Min(1, (steeringAngle - 7) / 17));
            return 1f + .10f * speedWeight * angleWeight;
        }

        public bool TryTurnIn(Point3 position, float speed, out Point3 target, out Point3 forward,
            bool barcelona = false)
        {
            target = default(Point3);
            forward = default(Point3);
            if (!PackageRules.Finite(position.x) || !PackageRules.Finite(position.z) || !PackageRules.Finite(speed))
                return false;
            float nearest = float.MaxValue, distance = 0;
            for (int i = 1; i < entryPath.Length; i++)
            {
                var a = entryPath[i - 1];
                var b = entryPath[i];
                float dx = b.x - a.x, dz = b.z - a.z;
                float t = Math.Max(0, Math.Min(1, ((position.x - a.x) * dx + (position.z - a.z) * dz) / (dx * dx + dz * dz)));
                float x = position.x - (a.x + t * dx), z = position.z - (a.z + t * dz);
                float distanceSquared = x * x + z * z;
                if (distanceSquared >= nearest) continue;
                nearest = distanceSquared;
                distance = distanceAlongPath[i - 1] + t * (distanceAlongPath[i] - distanceAlongPath[i - 1]);
            }
            float fromFork = distance - LeadDistance;
            if (fromFork < (barcelona ? -MaximumLead : -TurnInLead) ||
                fromFork > (barcelona ? 36f : TurnInExit) || nearest > 64)
                return false;

            float ahead = Math.Max(6, Math.Min(12, speed * .27f));
            float station = Math.Min(distance + ahead, distanceAlongPath[distanceAlongPath.Length - 1]);
            if (station - distance < 2) return false;
            int segment = 1;
            while (distanceAlongPath[segment] < station) segment++;
            var start = entryPath[segment - 1];
            var end = entryPath[segment];
            float length = distanceAlongPath[segment] - distanceAlongPath[segment - 1];
            forward = new Point3((end.x - start.x) / length, 0, (end.z - start.z) / length);
            float offset = station - distanceAlongPath[segment - 1];
            target = new Point3(start.x + offset * forward.x, 0, start.z + offset * forward.z);
            if (barcelona)
            {
                // Stay on the inside of the final right-hander. Unwind onto the
                // authored pit ramp before the divider instead of crossing left.
                float s = station - LeadDistance;
                float right = Math.Max(0, Math.Min(1, Math.Min((s + 24) / 12, (36 - s) / 20))) * 2.8f;
                target = new Point3(target.x + forward.z * right, 0, target.z - forward.x * right);
            }
            return true;
        }
    }
}
