using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using CircuitSuperstars;
using HarmonyLib;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    internal static class RaceBalance
    {
        private sealed class Wake { internal float Tow, Standings; }
        private static readonly ConditionalWeakTable<AutomobileSlipStream, Wake> wakes = new ConditionalWeakTable<AutomobileSlipStream, Wake>();
        private static readonly Func<float> Draw = () => UnityEngine.Random.value;

        internal static void Install(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(AutomobileSlipStream), "CalcSlipStreamFactor"),
                prefix: new HarmonyMethod(typeof(RaceBalance), nameof(Calculate)));
            harmony.Patch(AccessTools.Method(typeof(RacerAiModeSystem), "CheckToPitThisLap"),
                prefix: new HarmonyMethod(typeof(RaceBalance), nameof(PlanStop)));
            harmony.Patch(AccessTools.Method(typeof(RacerConditionTracker), nameof(RacerConditionTracker.PrePhysicsUpdate)),
                postfix: new HarmonyMethod(typeof(RaceBalance), nameof(TimedRange)));
        }

        internal static bool IsDrafting(AutomobileSlipStream car) =>
            car != null && wakes.TryGetValue(car, out var wake) && wake.Tow * (1 - car.maxSlipStream) > .0001f;
        internal static float TowFactor(AutomobileSlipStream car) =>
            car != null && wakes.TryGetValue(car, out var wake) ? wake.Tow : 0;
        internal static float StandingsFactor(AutomobileSlipStream car) =>
            car != null && wakes.TryGetValue(car, out var wake) ? wake.Standings : 0;

        private static bool Calculate(AutomobileSlipStream __instance, Vector2 __0, Vector2 __1, RacingTeamID __2,
            float ___geometricSlipStreamCoefficient, float ___standingsSlipStreamCoefficient, ref float __result)
        {
            var wake = wakes.GetOrCreateValue(__instance);
            wake.Tow = wake.Standings = 0;
            __result = 0;
            if (___geometricSlipStreamCoefficient <= 0 && ___standingsSlipStreamCoefficient <= 0) return false;
            var config = RacingSystemsConfig.Instance;
            var race = RaceManager.Instance;
            if (___standingsSlipStreamCoefficient > 0 && race != null)
            {
                __result = wake.Standings = RaceBalanceRules.Standings(race.standings.IndexOf(__2),
                    ___standingsSlipStreamCoefficient, config.slipStreamByStandings, __instance.maxSlipStream);
            }
            if (___geometricSlipStreamCoefficient <= 0 || __1.sqrMagnitude <= .01f ||
                __instance.gameObject.layer == config.ghostingLayer) return false;

            var heading = __1.normalized;
            var registry = RacingTeamIDComponent.AutomobileRegistry;
            var origin = registry.TryGetValue(__2, out var self) && self != null && self.cachedRigidbody != null
                ? self.cachedRigidbody.position : new Vector3(__0.x, __instance.transform.position.y, __0.y);
            float radius2 = config.slipStreamDistance * config.slipStreamDistance;
            foreach (var entry in registry)
            {
                var other = entry.Value;
                if (entry.Key == __2 || other == null || other.cachedRigidbody == null ||
                    other.gameObject.layer == config.ghostingLayer) continue;
                var p = other.cachedRigidbody.position;
                float x = p.x - origin.x, z = p.z - origin.z;
                if (x*x + z*z >= radius2 || Math.Abs(p.y - origin.y) > 3f || x*heading.x + z*heading.y <= 0) continue;
                var v = other.cachedRigidbody.velocity;
                float tow = RaceBalanceRules.Tow(x, z, heading.x, heading.y, v.x, v.z, config.slipStreamDistance,
                    config.minSlipStreamDistance, config.slipStreamAngle, __instance.slipStreamMaxVelocity,
                    ___geometricSlipStreamCoefficient);
                if (tow <= wake.Tow) continue;
                // Only test a prospective stronger tow. Ignore pit and checkpoint triggers.
                var lift = Vector3.up * .5f;
                if (Physics.Linecast(origin + lift, p + lift, config.wallAssistPenaltyLayerMask, QueryTriggerInteraction.Ignore)) continue;
                wake.Tow = tow;
                if (tow >= 1f) break;
            }
            __result = Math.Max(__result, wake.Tow);
            return false;
        }

        private static bool PlanStop(int __0, float __1, float __2, float __3, float __4, float __5, float __6, ref bool __result)
        {
            __result = RaceBalanceRules.PitThisLap(__0, __1, __2, __3, __4, __5, __6, Draw);
            return false;
        }

        private static void TimedRange(List<RacerConditionTracker.RacerConditionData> ___allConditionData)
        {
            var race = RaceManager.Instance;
            if (race == null || !(race.EndCondition is TimedEndCondition timed) || race.RacerData == null) return;
            float now = race.TimeSinceRaceStart;
            for (int i = 0; i < ___allConditionData.Count; i++)
            {
                var data = ___allConditionData[i];
                if (data.automobile == null || !race.RacerData.LapData.TryGetValue(data.automobile.RacingTeamId, out var lap)
                    || lap.lapTimeStart == TimeFormat.InvalidTime) continue;
                float pace = lap.bestLapTime > 0 && lap.bestLapTime != TimeFormat.InvalidTime
                    ? lap.bestLapTime : race.RacerData.OverallBestLapTime.Value;
                int remaining = RaceBalanceRules.TimedLaps(timed.DurationSeconds - now, now - lap.lapTimeStart,
                    pace == TimeFormat.InvalidTime ? 0 : pace);
                data.numLapsRemaining = remaining;
                UpdateNeeds(ref data.fuel, remaining);
                UpdateNeeds(ref data.tireHealth, remaining);
                UpdateNeeds(ref data.bodyHealth, remaining);
                ___allConditionData[i] = data;
            }
        }

        private static void UpdateNeeds(ref RacerConditionTracker.TrackedValue value, int laps)
        {
            if (value.amountNeededToFinishRace > 0)
                value.amountNeededToFinishRace = Math.Max(0, value.averageUsedPerLap) * laps;
        }
    }
}
