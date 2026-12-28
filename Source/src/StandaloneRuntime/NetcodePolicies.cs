using System;
using System.Collections.Generic;
using System.Net;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal static class NetcodePolicies
    {
        internal const int PhysicsHz = 50;
        internal const int FutureTicks = 50;
        // A measured 53-tick scene/results stall is not a future client packet.
        // Recover up to two seconds sequentially, still doing eight fixed 50 Hz
        // steps per update; incoming client lead remains bounded to 50 ticks.
        internal const int MaximumServerBacklogTicks = PhysicsHz * 2;
        internal const int StepsPerUpdate = 8;
        // Avoid losing a fractional physics step to the startup RPC's native
        // integer conversion only where it can consume the remaining margin.
        // The RPC retains its configured maximum, and the RTT EMA is untouched.
        internal static double GuestStartupRtt(double rtt, float delay)
        {
            if (!Finite(rtt) || rtt < 0) return 0;
            if (!Finite(delay) || delay <= 0 || rtt * .5 + 1d / PhysicsHz < delay || rtt * .5 >= delay) return rtt;
            return 2d * Math.Ceiling(rtt * .5 * PhysicsHz) / PhysicsHz;
        }
        internal static bool InputDue(uint tick, uint previous, double rtt, bool changed)
        {
            // A fresh input is available at most once per 20 ms physics step.
            // Retain the stock 25 Hz idle rate on short links.
            return tick > previous && (previous == 0 || changed || tick - previous >= 2 || rtt >= .12);
        }

        internal struct TickPlan
        {
            internal uint Due;
            internal bool Overloaded;
            internal ulong Backlog;
        }

        internal static TickPlan Plan(uint last, uint segmentBase, uint elapsedTicks)
        {
            ulong target = (ulong)segmentBase + elapsedTicks;
            if (target <= last) return new TickPlan { Due = last };
            ulong backlog = target - last;
            if (target > uint.MaxValue || backlog > MaximumServerBacklogTicks)
                return new TickPlan { Due = last, Overloaded = true, Backlog = backlog };
            return new TickPlan { Due = last + (uint)Math.Min((ulong)StepsPerUpdate, backlog), Backlog = backlog };
        }

        internal static bool TooFarAhead(uint tick, uint last)
        { return (ulong)tick > (ulong)last + FutureTicks; }

        internal static bool IsDiscontinuity(uint before, uint after)
        { return after != unchecked(before + 1); }

        internal static bool IsVerifiedLoopback(string endpoint)
        {
            // The caller supplies only the room's validated numeric endpoint.
            // Require the same canonical spelling here and avoid DNS entirely.
            return IPAddress.TryParse(endpoint, out var address) && !address.IsIPv4MappedToIPv6
                && string.Equals(endpoint, address.ToString(), StringComparison.Ordinal) && IPAddress.IsLoopback(address);
        }

        internal static uint ClampCatchup(uint client, uint remote, uint previousDecision, uint proposed)
        {
            ulong lower = Math.Max((ulong)client + 1, (ulong)remote + 1);
            lower = Math.Max(lower, previousDecision);
            ulong upper = Math.Max(lower, (ulong)remote + FutureTicks);
            return (uint)Math.Min(uint.MaxValue, Math.Max(lower, Math.Min(upper, proposed)));
        }

        internal static bool Finite(double value)
        { return !double.IsNaN(value) && !double.IsInfinity(value); }

        internal static double BoundedCatchupTime(double now, double stamp, float delay)
        {
            if (!Finite(stamp)) return 0;
            double age;
            if (!TryCatchupAge(now, stamp, delay, out age)) return stamp;
            double result = stamp + age;
            return Finite(result) ? result : stamp;
        }

        internal static double MaximumCatchupAge(float delay)
        {
            if (!Finite(delay)) return 0;
            int delayTicks = (int)(Math.Max(0, Math.Min(1, delay)) * PhysicsHz);
            return (FutureTicks - delayTicks) / (double)PhysicsHz;
        }
        internal static bool TryCatchupAge(double now, double stamp, float delay, out double age)
        {
            age = now - stamp;
            return Finite(now) && Finite(stamp) && Finite(delay) && Finite(age)
                && age >= 0 && age <= MaximumCatchupAge(delay);
        }
        internal static double RttCatchupAge(double rtt, float delay)
        { return Finite(rtt) && rtt >= 0 ? Math.Min(rtt * 0.5, MaximumCatchupAge(delay)) : 0; }
    }

    // Bounded pong intervals; the native EMA remains responsible for smoothing.
    internal sealed class RecentClockIntervals
    {
        private struct Interval { internal double Low, High; }
        private readonly List<Interval> samples = new List<Interval>(64);
        internal int Count { get { return samples.Count; } }
        internal void Reset() { samples.Clear(); }
        internal struct Sample
        {
            internal double Rtt, Midpoint, Low, High;
            internal double Seed { get { return Math.Max(Low, Math.Min(High, Midpoint)); } }
        }

        internal bool TryAdd(double now, double sent, double serverTime, int requestedWindow, out Sample sample)
        {
            sample = default(Sample);
            if (!NetcodePolicies.Finite(now) || !NetcodePolicies.Finite(sent) || !NetcodePolicies.Finite(serverTime)) return false;
            double rtt = now - sent, low = sent - serverTime, high = now - serverTime;
            if (!NetcodePolicies.Finite(rtt) || rtt < 0 || !NetcodePolicies.Finite(low) || !NetcodePolicies.Finite(high)) return false;
            int capacity = Math.Max(1, Math.Min(64, requestedWindow));
            samples.Add(new Interval { Low = low, High = high });
            while (samples.Count > capacity) samples.RemoveAt(0);
            double combinedLow, combinedHigh;
            while (true)
            {
                combinedLow = double.MinValue; combinedHigh = double.MaxValue;
                foreach (var interval in samples)
                { combinedLow = Math.Max(combinedLow, interval.Low); combinedHigh = Math.Min(combinedHigh, interval.High); }
                if (combinedLow <= combinedHigh) break;
                // Expire inconsistent older observations; the current interval
                // alone is always valid, including a zero-RTT loopback sample.
                samples.RemoveAt(0);
            }
            sample = new Sample { Rtt = rtt, Midpoint = low * 0.5 + high * 0.5, Low = combinedLow, High = combinedHigh };
            return true;
        }
    }
}
