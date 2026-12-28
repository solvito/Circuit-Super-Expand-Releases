using System;
using System.Collections.Generic;
using CircuitSuperExpand.TrackFormat;
using CircuitSuperstars;

namespace CircuitSuperExpand.AI
{
    // Assigned once at car registration. The grid is still spawning at this
    // point, but the host already has the complete set of playing configs.
    internal readonly struct RivalPace
    {
        internal readonly int Rank, Count;
        internal readonly float TierPercent, StraightReduction;

        internal static RivalPace Assign(Dictionary<RacingTeamID, RacingTeamConfiguration> configs,
            RacingTeamID team, int level, string levelSource, bool benchmark)
        {
            if (benchmark || levelSource != "scenario" ||
                !configs.TryGetValue(team, out var driver) || !driver.isAITeam)
                return new RivalPace(level, 0, 0);

            // Both halves of the persistent driver ID break ties, including
            // teammates sharing an AI descriptor. Never rank by spawn order,
            // championship points, vehicle or the current grid position.
            int count = 0, rank = 1;
            foreach (var entry in configs)
            {
                if (!entry.Value.isAITeam) continue;
                count++;
                var id = entry.Key.value;
                if (id.front < team.value.front || (id.front == team.value.front && id.back < team.value.back))
                    rank++;
            }
            return new RivalPace(level, rank, count);
        }

        private RivalPace(int level, int rank, int count)
        {
            Rank = rank;
            Count = count;
            TierPercent = 100f;
            StraightReduction = AiRacePlan.StraightReductionPercent(level);

            // About a quarter can win at full pace. Five of twelve run at
            // 98.0–98.4% of this tier, with the rest evenly spaced in between.
            int leaders = Math.Max(1, (count + 2) / 4);
            if (rank <= leaders) return;
            int tail = Math.Max(1, (count * 5 + 6) / 12);
            int middle = count - leaders - tail;
            int place = rank - leaders;
            float loss = place <= middle
                ? 1.6f * place / (middle + 1)
                : 2f - .4f * (count - rank) / Math.Max(1, tail - 1);

            float target = 100f - StraightReduction;
            StraightReduction += target * loss / 100f;
            // Even the slowest Superstar must stay above full Master.
            if (level > 0)
                StraightReduction = Math.Min(StraightReduction, AiRacePlan.StraightReductionPercent(level - 1) - .01f);
            TierPercent = (100f - StraightReduction) * 100f / target;
        }

        internal float? Limit(float reference) => StraightReduction == 0 ? (float?)null
            : reference * (100f - StraightReduction) / 100f;
    }
}
