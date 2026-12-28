using System;
using System.Collections.Generic;
using CircuitSuperExpand.TrackFormat;

namespace CircuitSuperExpand.AI
{
    // Experimental steering only. The caller owns benchmark identity, course,
    // live traffic/reverse, and vehicle footprint/feature checks.
    internal sealed class MantraCurvatureTracking
    {
        internal const float FixedStep = .02f;
        private const double GridSpacing = .7;
        private const double GaussianSigma = 2.5;
        private const double MinimumPointDistanceSquared = 1e-12;
        private const int SearchBehind = 10;
        private const int SearchAhead = 12;
        private static readonly double DemandAlpha = 1 - Math.Exp(-FixedStep / .05);
        private readonly Xz[] route;
        private readonly Xz[] segments;
        private readonly double[] segmentSquared;
        private readonly double[] heading;
        private readonly double[] curvature;
        private readonly double spacing;

        internal double Length { get; }

        internal sealed class State
        {
            internal MantraCurvatureTracking Owner;
            internal int Segment;
            internal float LastFixedTime;
            internal double FilteredMotionRate;
            internal double Steer;
            internal Result LastResult;

            internal void Reset()
            {
                Owner = null;
                Segment = 0;
                LastFixedTime = 0;
                FilteredMotionRate = 0;
                Steer = 0;
                LastResult = default(Result);
            }
        }

        internal struct Result
        {
            internal float Steer;
            internal float Station;
            internal float LateralError;
            internal float RoadHeading;
            internal float Curvature;
            internal float Slip;
            internal float ObservedMotionRate;
            internal float DesiredMotionRate;
            internal float DesiredBodyYawRate;
        }

        internal MantraCurvatureTracking(IList<Point3> actualNativePoints)
        {
            if (actualNativePoints == null) throw new ArgumentNullException(nameof(actualNativePoints));
            var points = new List<Xz>(actualNativePoints.Count + 1);
            foreach (var point in actualNativePoints)
            {
                var next = new Xz(point.x, point.z);
                if (!next.Finite) throw new ArgumentException("The native route position is nonfinite.");
                // Native segment samples share endpoints.
                if (points.Count == 0 || (next - points[points.Count - 1]).Squared > MinimumPointDistanceSquared)
                    points.Add(next);
            }
            if (points.Count > 1 && (points[points.Count - 1] - points[0]).Squared <= MinimumPointDistanceSquared)
                points.RemoveAt(points.Count - 1);
            if (points.Count < 4) throw new ArgumentException("The closed native route needs four distinct positions.");
            points.Add(points[0]);
            var stations = new double[points.Count];
            for (int i = 1; i < stations.Length; i++)
                stations[i] = stations[i - 1] + Math.Sqrt((points[i] - points[i - 1]).Squared);
            Length = stations[stations.Length - 1];
            int count = (int)Math.Ceiling(Length / GridSpacing);
            if (count < 7) throw new ArgumentException("The native route is too short to estimate periodic curvature.");
            spacing = Length / count;
            route = new Xz[count];
            segments = new Xz[count];
            segmentSquared = new double[count];
            heading = new double[count];
            curvature = new double[count];

            int source = 0;
            for (int i = 0; i < count; i++)
            {
                double station = i * spacing;
                while (stations[source + 1] <= station && source + 1 < stations.Length - 1) source++;
                double fraction = (station - stations[source]) / (stations[source + 1] - stations[source]);
                route[i] = points[source] + (points[source + 1] - points[source]) * fraction;
            }
            for (int i = 0; i < count; i++)
            {
                segments[i] = route[Index(i + 1)] - route[i];
                segmentSquared[i] = segments[i].Squared;
                if (segmentSquared[i] <= MinimumPointDistanceSquared)
                    throw new ArgumentException("Periodic sampling produced a degenerate route segment.");
            }

            // The projection uses route above. Gaussian smoothing is applied
            // only to the derivative reference, never to the route positions.
            var smoothed = SmoothForDerivatives();
            for (int i = 0; i < count; i++)
            {
                var tangent = smoothed[Index(i + 2)] - smoothed[Index(i - 2)];
                if (tangent.Squared <= MinimumPointDistanceSquared)
                    throw new ArgumentException("The regularized route tangent is degenerate.");
                heading[i] = Math.Atan2(tangent.X, tangent.Z);
            }
            for (int i = 0; i < count; i++)
                curvature[i] = WrapAngle(heading[Index(i + 3)] - heading[Index(i - 3)]) / (6 * spacing);
        }

        // Call State.Reset whenever the host's authority/safety gate fails.
        // Native steering is authoritative when TryStep returns false.
        internal bool TryStep(State state, Point3 localPosition, Point3 chassisForward, Point3 velocity,
            float bodyYawRate, float nativeSteer, float fixedTime, out Result result)
        {
            if (state == null) throw new ArgumentNullException(nameof(state));
            result = default(Result);
            var position = new Xz(localPosition.x, localPosition.z);
            var forward = new Xz(chassisForward.x, chassisForward.z);
            var motion = new Xz(velocity.x, velocity.z);
            if (!position.Finite || !forward.Finite || !motion.Finite || forward.Squared < .25
                || motion.Squared < MinimumPointDistanceSquared || !IsFinite(bodyYawRate)
                || !IsFinite(nativeSteer) || Math.Abs(nativeSteer) > 1 || !IsFinite(fixedTime))
            {
                state.Reset();
                return false;
            }

            bool continuing = ReferenceEquals(state.Owner, this);
            if (continuing && fixedTime == state.LastFixedTime)
            {
                result = state.LastResult;
                return true;
            }
            if (continuing && Math.Abs(fixedTime - state.LastFixedTime - FixedStep) > .001f)
            {
                state.Reset();
                return false;
            }
            int first = continuing ? state.Segment - SearchBehind : 0;
            int last = continuing ? state.Segment + SearchAhead : route.Length - 1;
            var projection = Project(position, first, last);
            if (continuing && (projection.Segment == Index(first) || projection.Segment == Index(last)))
            {
                // Next tick may seed a fresh global projection. Do not jump
                // within an active filtered steering command.
                state.Reset();
                return false;
            }

            double speed = Math.Sqrt(motion.Squared);
            double motionHeading = Math.Atan2(motion.X, motion.Z);
            double slip = WrapAngle(motionHeading - Math.Atan2(forward.X, forward.Z));
            double decay = SlipDecay(speed);
            double observed = -decay * slip;
            if (!continuing)
            {
                state.Owner = this;
                state.FilteredMotionRate = observed;
                state.Steer = nativeSteer;
            }
            double aheadCurvature = CurvatureAt(projection.Station + .10 * speed);
            double requested = Clamp(speed * aheadCurvature
                + 2.3 * WrapAngle(projection.Heading - motionHeading) - .65 * projection.LateralError,
                -30 / speed, 30 / speed);
            state.FilteredMotionRate += (requested - state.FilteredMotionRate) * DemandAlpha;
            double desiredSlip = -state.FilteredMotionRate / decay;
            double desiredBodyRate = observed + (slip - desiredSlip) / .30;
            double targetSteer = Clamp(((desiredBodyRate - bodyYawRate) / .18
                + 4.322 * bodyYawRate - .6055 * speed * slip) / 11.207, -1, 1);
            state.Steer += Clamp(targetSteer - state.Steer, -8 * FixedStep, 8 * FixedStep);
            state.Segment = projection.Segment;
            state.LastFixedTime = fixedTime;
            result = new Result
            {
                Steer = (float)state.Steer,
                Station = (float)projection.Station,
                LateralError = (float)projection.LateralError,
                RoadHeading = (float)projection.Heading,
                Curvature = (float)aheadCurvature,
                Slip = (float)slip,
                ObservedMotionRate = (float)observed,
                DesiredMotionRate = (float)state.FilteredMotionRate,
                DesiredBodyYawRate = (float)desiredBodyRate
            };
            state.LastResult = result;
            return true;
        }

        private Xz[] SmoothForDerivatives()
        {
            int radius = (int)Math.Ceiling(4 * GaussianSigma / spacing);
            var weights = new double[radius + 1];
            double total = 0;
            for (int offset = 0; offset <= radius; offset++)
            {
                double sigmaOffset = offset * spacing / GaussianSigma;
                weights[offset] = Math.Exp(-.5 * sigmaOffset * sigmaOffset);
                total += (offset == 0 ? 1 : 2) * weights[offset];
            }
            var points = new Xz[route.Length];
            for (int i = 0; i < points.Length; i++)
            {
                Xz sum = route[i] * weights[0];
                for (int offset = 1; offset <= radius; offset++)
                    sum += (route[Index(i - offset)] + route[Index(i + offset)]) * weights[offset];
                points[i] = sum * (1 / total);
            }
            return points;
        }

        private Projection Project(Xz position, int first, int last)
        {
            double nearest = double.PositiveInfinity;
            var projected = new Projection();
            for (int segment = first; segment <= last; segment++)
            {
                int i = Index(segment);
                Xz offset = position - route[i];
                Xz edge = segments[i];
                double fraction = Clamp(offset.Dot(edge) / segmentSquared[i], 0, 1);
                Xz residual = offset - edge * fraction;
                double squared = residual.Squared;
                if (squared >= nearest) continue;
                nearest = squared;
                double angle = heading[i];
                projected = new Projection
                {
                    Segment = i,
                    Station = (i + fraction) * spacing,
                    Heading = angle,
                    LateralError = residual.X * Math.Cos(angle) - residual.Z * Math.Sin(angle)
                };
            }
            return projected;
        }

        private double CurvatureAt(double station)
        {
            double index = station / spacing;
            int first = (int)Math.Floor(index);
            double mix = index - first;
            return (1 - mix) * curvature[Index(first)] + mix * curvature[Index(first + 1)];
        }

        private int Index(int i)
        {
            int wrapped = i % route.Length;
            return wrapped < 0 ? wrapped + route.Length : wrapped;
        }

        private static double SlipDecay(double speed)
        {
            if (speed <= 16) return 2.917;
            if (speed < 27.5) return 2.917 + (2.520 - 2.917) * (speed - 16) / (27.5 - 16);
            if (speed < 38) return 2.520 + (2.329 - 2.520) * (speed - 27.5) / (38 - 27.5);
            return 2.329;
        }

        private static double Clamp(double value, double minimum, double maximum)
        {
            return Math.Max(minimum, Math.Min(maximum, value));
        }

        private static double WrapAngle(double angle)
        {
            return angle - 2 * Math.PI * Math.Floor((angle + Math.PI) / (2 * Math.PI));
        }

        private static bool IsFinite(double value)
        {
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }

        private struct Projection
        {
            internal int Segment;
            internal double Station;
            internal double Heading;
            internal double LateralError;
        }

        private readonly struct Xz
        {
            internal readonly double X, Z;
            internal Xz(double x, double z) { X = x; Z = z; }
            internal double Squared => X * X + Z * Z;
            internal bool Finite => IsFinite(X) && IsFinite(Z);
            internal double Dot(Xz second) => X * second.X + Z * second.Z;
            public static Xz operator +(Xz first, Xz second) => new Xz(first.X + second.X, first.Z + second.Z);
            public static Xz operator -(Xz first, Xz second) => new Xz(first.X - second.X, first.Z - second.Z);
            public static Xz operator *(Xz point, double scale) => new Xz(point.X * scale, point.Z * scale);
        }
    }
}
