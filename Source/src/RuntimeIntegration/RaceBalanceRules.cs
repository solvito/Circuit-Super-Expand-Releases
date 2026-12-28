using System;

namespace CircuitSuperExpand.RuntimeIntegration
{
    internal static class RaceBalanceRules
    {
        // Rank is zero-based and independent of grid size. The native 0.6 scale
        // gives P12 a factor of 0.55. P24's 0.709 models about +15% top speed
        // for the Mantra in clear air. These factors scale resistance, not speed.
        internal static float Standings(int index, float setting, float scale, float minimumDrag)
        {
            if (index <= 0 || !(setting > 0 && scale > 0 && minimumDrag < 1)) return 0;
            const float p12 = .55f, p24 = .709f;
            // Preserve the 12-car ceiling up front, then increase it per place
            // so settings above 100% cannot flatten the P12–P24 progression.
            int extraPlaces = Math.Max(0, Math.Min(index, 23) - 11);
            float ceiling = p12 + extraPlaces * ((p24 - p12) / 12f);
            float standard = index < 11 ? index * .05f : ceiling;
            float factor = Math.Min(ceiling, standard * (scale / .6f) * setting);
            return factor * Math.Min(1f, .2375f / (1f - minimumDrag));
        }

        // All vectors use the horizontal XZ plane. Reject rearward or opposing cars
        // before doing the angle calculation. Keep native near-field strength.
        internal static float Tow(float dx, float dz, float headingX, float headingZ, float vx, float vz,
            float range, float near, float cone, float referenceSpeed, float setting)
        {
            float along = dx * headingX + dz * headingZ;
            float dot = vx * headingX + vz * headingZ;
            float speed2 = vx * vx + vz * vz;
            float distance2 = dx * dx + dz * dz;
            if (!(along > 0 && dot > 0 && speed2 > .01f && range > 0 && distance2 < range * range
                && cone > 0 && referenceSpeed > 0 && setting > 0)) return 0;
            float distance = (float)Math.Sqrt(distance2);
            float angle = (float)(Math.Acos(Math.Min(1f, along / distance)) * (180 / Math.PI));
            if (angle >= cone) return 0;
            float taper = Math.Min(1, (range - distance) / Math.Min(5f, range));
            float weight = (1f - Math.Max(0, distance - near) / range) * taper * taper * (3 - 2 * taper);
            float centre = 1f - angle / cone;
            float alignment = Math.Min(1f, dot / (float)Math.Sqrt(speed2));
            return Math.Min(1f, setting * weight * centre * centre * alignment * speed2 / (referenceSpeed * referenceSpeed));
        }

        internal static int BoxIndex(int seat, bool teams, int stalls) =>
            teams ? seat / 2 : seat % stalls;

        // Give one seat an earlier window. Never postpone an urgent stop to avoid a stack.
        internal static bool TeamStop(bool planned, bool earlySeat, bool partnerPitting, int laps,
            float fuel, float burn, float tyres, float wear, bool damaged)
        {
            if (laps <= 0) return planned;
            bool fuelKnown = burn > .000001f;
            bool fuelDue = fuelKnown && fuel <= burn * 1.2f;
            bool tyresDue = wear > 0 && tyres <= wear * 1.2f;
            if (fuelDue || tyresDue || damaged || fuel <= .005f || tyres <= .005f) return true;
            if (partnerPitting)
                return planned && (!fuelKnown && fuel < .999f || wear <= 0 && tyres < .999f);
            if (planned || !earlySeat || laps < 2) return planned;
            // Avoid bringing a car in early when it can finish or would need an extra stop.
            return EarlyWindow(laps, fuel, burn) || EarlyWindow(laps, tyres, wear);
        }

        private static bool EarlyWindow(int laps, float left, float use)
        {
            if (!(use > .000001f && left < laps * use && left <= 2.2f * use)) return false;
            int capacity = (int)Math.Floor(1f / use);
            return capacity >= 2 && (laps - 1) / capacity == (laps - 2) / capacity;
        }

        internal static int TimedLaps(float secondsLeft, float elapsedLap, float pace)
        {
            if (!(secondsLeft > 0)) return 0;
            if (!(pace > 0) || float.IsInfinity(pace)) return 1; // No completed lap yet. Allow emergency service.
            float toLine = Math.Max(0, pace - Math.Max(0, elapsedLap));
            return Math.Max(0, (int)Math.Ceiling((secondsLeft - toLine) / pace));
        }

        // Preserve native stint balancing and damage allowance. One estimate
        // modifier for both full and partial tanks. A tactical delay must be safe.
        internal static bool PitThisLap(int laps, float use, float fuel, float damage, float undercut,
            float overcut, float modifier, Func<float> draw)
        {
            if (laps <= 0 || !(use > .000001f)) return false;
            if (!(modifier > .000001f)) modifier = 1;
            int capacity = (int)Math.Floor(modifier / use);
            int range = (int)Math.Floor(fuel * modifier / use);
            if (capacity < 1 || range < 1 || fuel < use) return true;
            if (range >= laps && fuel >= use * laps) return false;
            int adjusted = (int)Math.Floor((fuel - damage) * modifier / use);
            int stops = Math.Max(1, (int)Math.Ceiling((double)(laps - adjusted) / capacity));
            int target = capacity - (int)Math.Ceiling((double)(laps + capacity - adjusted) / (stops + 1));
            if (adjusted == target + 1 && target >= 1 && Math.Ceiling((double)laps / capacity) == stops)
                return undercut > 0 && draw() < undercut;
            if (adjusted == target && target >= 1 && fuel > use && overcut > 0 && draw() < overcut) return false;
            return adjusted <= target;
        }
    }
}
