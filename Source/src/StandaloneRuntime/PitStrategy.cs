using System;

namespace CircuitSuperExpand.StandaloneRuntime
{
    // The tyre choice is a service request. Keep leaves the fitted set alone.
    // Compound codes are reserved only. Neither the UI nor the server enables them.
    internal enum TyreRequest : byte { Keep, Change, Hard, Soft }
    internal enum PitStage : byte { Waiting, Repair, Tyres, Fuel, Ready }

    // The visit lasts until the final lane exit. A crew can attend several
    // times during one visit, including after the driver rolls past the box.
    internal sealed partial class PitService
    {
        internal PitPlan Request { get; private set; }
        // The server advances this on final lane exit, including drive-throughs.
        // Each car starts at visit zero. Reliable delivery orders each direction
        // independently, so a delayed edit can arrive after the server's exit.
        internal uint Visit { get; private set; }
        internal PitPlan LockedPlan { get; private set; }
        internal bool Locked => LockedPlan.Specified;
        internal PitStage Stage { get; private set; }
        private bool changeTyres;
        private float fuelLeftToAdd;

        internal bool TryEdit(PitPlan request, uint visit)
        {
            if (visit != Visit || Locked || !request.Valid || Request.Encode() == request.Encode()) return false;
            Request = request;
            return true;
        }

        internal bool TryEdit(PitPlan request) => TryEdit(request, Visit);

        internal void Commit(PitPlan resolved, float fuel)
        {
            if (Locked) return;
            LockedPlan = resolved;
            changeTyres = resolved.Change;
            // An open pump runs until the tank itself reaches full, even after repositioning.
            fuelLeftToAdd = resolved.AddPercent == 100 ? float.PositiveInfinity : resolved.FuelToAdd(fuel);
        }

        internal void ReceiveStage(PitPlan plan, PitStage stage)
        {
            // The server's snapshot wins over a client's prediction at the box.
            LockedPlan = plan;
            Stage = stage;
        }

        internal bool SelectStage(float hp, float tyres, float fuel)
        {
            if (!Locked || Stage == PitStage.Ready) return false;
            // Do not restart a finished optional job for a few metres of wear
            // or consumption while repositioning. The original order stays visible.
            if (tyres >= .995f) changeTyres = false;
            if (fuel >= 1) fuelLeftToAdd = 0;
            var next = LockedPlan.Next(hp, changeTyres, fuelLeftToAdd > 0);
            if (next == Stage) return false;
            Stage = next;
            return true;
        }

        // Only count fuel delivered by the pump. Repositioning cannot order
        // another top-up, even if the driver burns fuel while moving.
        internal float Advance(float current, float dt, float duration)
        {
            if (dt <= 0 || current >= 1) return current;
            if (Stage == PitStage.Repair) return Math.Min(1, current + dt / duration);
            if (Stage != PitStage.Fuel || fuelLeftToAdd <= 0) return current;
            float amount = Math.Min(fuelLeftToAdd, dt / (duration - PitPlan.Setup));
            fuelLeftToAdd -= amount;
            return Math.Min(1, current + amount);
        }

        internal void PauseWork()
        {
            if (Stage != PitStage.Ready) Stage = PitStage.Waiting;
        }

        internal bool IsLaterVisit(uint visit) => unchecked((int)(visit - Visit)) > 0;

        internal void ClearVisit(uint? next = null)
        {
            Visit = next ?? unchecked(Visit + 1);
            Request = LockedPlan = default;
            changeTyres = false;
            fuelLeftToAdd = 0;
            Stage = PitStage.Waiting;
        }
    }

    internal struct PitPlan
    {
        internal bool Specified, FuelFirst;
        internal TyreRequest Tyres;
        internal int AddPercent; // percentage points of tank capacity, 0 = no fuel
        internal float FuelToAdd(float fuel) => Math.Min(Math.Max(0, 1 - fuel), AddPercent / 100f);
        internal float FuelAfter(float fuel) => Math.Min(1, fuel + FuelToAdd(fuel));
        internal bool Change => Tyres == TyreRequest.Change;
        internal bool Valid => (Tyres == TyreRequest.Keep || Change) &&
            AddPercent >= 0 && AddPercent <= 100 && AddPercent % 5 == 0;

        // One byte per plan. Bits 5..6 select tyres, bit 7 selects order.
        // 255 marks an unset request, distinct from a committed repair-only stop.
        internal byte Encode() => !Specified ? (byte)255 :
            (byte)((FuelFirst ? 128 : 0) | ((int)Tyres << 5) | AddPercent / 5);

        internal static bool Decode(byte bits, out PitPlan p)
        {
            p = default;
            if (bits == 255) return true;
            p = new PitPlan { Specified = true, FuelFirst = (bits & 128) != 0,
                Tyres = (TyreRequest)((bits >> 5) & 3), AddPercent = (bits & 31) * 5 };
            return p.Valid;
        }

        internal PitPlan Available(bool fuel, bool wear)
        {
            var p = this;
            if (!fuel) p.AddPercent = 0;
            if (!wear) p.Tyres = TyreRequest.Keep;
            return p;
        }

        internal PitStage FirstStage(float hp, float tyres, float fuel) =>
            Next(hp, Change && tyres < .995f, FuelToAdd(fuel) > 0);

        internal PitStage Next(float hp, bool wheels, bool refuel)
        {
            if (hp < 1f) return PitStage.Repair;
            if (refuel && (FuelFirst || !wheels)) return PitStage.Fuel;
            return wheels ? PitStage.Tyres : PitStage.Ready;
        }

        internal const float Setup = .83f, Duration = 6.25f;
        internal float Estimate(float hp, float tyres, float fuel)
        {
            float add = FuelToAdd(fuel);
            return (hp < 1 ? Setup + (1 - hp) * Duration : 0) +
                (Change && tyres < .995f ? 2.8f : 0) +
                (add > 0 ? Setup + add * (Duration - Setup) : 0);
        }

        internal static PitPlan Player(bool fuelFirst) => new PitPlan {
            Specified = true, FuelFirst = fuelFirst, Tyres = TyreRequest.Change, AddPercent = 100
        };

        internal static PitPlan RecommendAi(float fuel, float tyres, PitForecast forecast, float wear)
        {
            int add = forecast.RecommendedAdd(fuel);
            var plan = new PitPlan { Specified = true, AddPercent = add, Tyres = TyreRequest.Change };

            float stint = forecast.LapsLeft >= 0 ? forecast.LapsLeft : float.MaxValue;
            if (forecast.Measured) stint = Math.Min(stint, Math.Max(1, (int)Math.Floor(1f / forecast.Burn)));
            bool change = wear > .000001f && wear <= 1
                ? tyres < .995f && (tyres < .28f || tyres - wear * stint < .08f)
                : tyres < .65f;
            plan.Tyres = change ? TyreRequest.Change : TyreRequest.Keep;
            plan.FuelFirst = add > 0 && (!change || fuel <= (forecast.Measured ? 1.5f * forecast.Burn : .20f));
            return plan;
        }
    }

    // One history per car. Accumulate only on-track consumption and distance,
    // so refills and pit-lane shortcuts cannot distort the next estimate.
    internal sealed class PitConsumption
    {
        private float previousProgress = -1, previousFuel, distance, used;

        internal float Sample(float progress, float fuel)
        {
            if (progress >= 0 && previousProgress >= 0 && fuel <= previousFuel)
            {
                distance += progress - previousProgress;
                used += previousFuel - fuel;
            }
            previousProgress = progress;
            previousFuel = fuel;
            return distance >= .05f && used > .0001f ? used / distance : 0;
        }
    }

    internal readonly struct PitForecast
    {
        internal readonly float LapsLeft, Burn;
        internal bool Measured => Burn > .000001f && Burn <= 1;
        internal PitForecast(float lapsLeft, float burn)
        {
            LapsLeft = lapsLeft;
            Burn = burn;
        }

        internal string Range(float tank)
        {
            if (!Measured) return "EST.   — LAPS";
            float laps = tank / Burn;
            return "EST.   " + laps.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) +
                (laps < 1.05f ? " LAP" : " LAPS");
        }

        internal static float TimedLaps(float secondsLeft, float lapSeconds, float lapFraction)
        {
            if (secondsLeft <= 0) return 1 - lapFraction;
            if (lapSeconds <= 0 || lapSeconds == float.MaxValue) return -1;
            // Timed races finish at the first line crossing after the clock expires.
            return (float)Math.Floor(lapFraction + secondsLeft / lapSeconds) + 1 - lapFraction;
        }

        internal int RecommendedAdd(float fuel)
        {
            if (LapsLeft == 0) return 0;
            // Budget the rest of the race plus half a lap, independent of tyre life.
            float need = Measured && LapsLeft > 0 ? Math.Min(1, (LapsLeft + .5f) * Burn) : 1;
            return Math.Max(0, Math.Min(100, 5 * (int)Math.Ceiling((need - fuel) * 20 - .00001f)));
        }

        internal const int Unknown = -1, ShortOfNextStop = -2;
        internal int FurtherStops(float departureFuel)
        {
            if (!Measured || LapsLeft < 0) return Unknown;
            const float epsilon = .00001f;
            float range = departureFuel / Burn;
            if (range + epsilon >= LapsLeft) return 0;
            // The box can only be visited once per lap. A fractional final
            // lap is fine, but each intermediate stint must reach the box.
            int first = (int)Math.Floor(range + epsilon);
            if (first == 0) return ShortOfNextStop;
            float full = 1 / Burn;
            int stint = (int)Math.Floor(full + epsilon);
            return 1 + Math.Max(0, (int)Math.Ceiling((LapsLeft - first - full - epsilon) / stint));
        }
    }
}
