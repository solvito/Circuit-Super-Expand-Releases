using System;
using System.Linq;

namespace CircuitSuperExpand.StandaloneRuntime
{
    [Serializable]
    internal sealed class TeamRoundAward
    {
        public int round;
        public int[] seats;
    }

    [Serializable]
    internal sealed class TeamScorebook
    {
        public string scenario;
        public TeamRoundAward[] rounds = Array.Empty<TeamRoundAward>();

        // Local standings come directly from the native checkpoint, including
        // after resume or replay. The previous total is a display baseline only.
        internal static TeamScorebook Checkpoint(string key, int round, int[] before, int[] after, bool[] classified)
        {
            var result = new TeamScorebook { scenario = key };
            if (round > 0)
                result.rounds = new[] { new TeamRoundAward { round = round - 1, seats = (int[])before.Clone() } };
            result.Record(round, before, after, classified);
            return result;
        }

        internal bool Matches(int round, int[] before, int[] after, bool[] classified)
        {
            if (round < 0 || rounds == null || rounds.Length <= round) return false;
            var sums = new long[after.Length];
            for (int i = 0; i <= round; i++)
            {
                if (rounds[i]?.round != i || rounds[i].seats?.Length != after.Length) return false;
                for (int k = 0; k < sums.Length; k++)
                {
                    // A departed online entrant keeps the points already earned.
                    if (i == round && !classified[k] && rounds[i].seats[k] != 0) return false;
                    if (i == round && classified[k] && sums[k] != before[k]) return false;
                    sums[k] += rounds[i].seats[k];
                    if (i == round && classified[k] && sums[k] != after[k]) return false;
                }
            }
            return true;
        }

        internal void Record(int round, int[] before, int[] after, bool[] classified)
        {
            if (round < 0 || after.Length < 2 || after.Length > ChampionshipTeams.Maximum * 2 ||
                after.Length % 2 != 0 || before.Length != after.Length || classified.Length != after.Length)
                throw new ArgumentException("Invalid team round or seat count.");
            var awards = new int[after.Length];
            for (int seat = 0; seat < after.Length; seat++)
                if (classified[seat]) awards[seat] = after[seat] - before[seat];

            // Replaying a round replaces its result and drops later rounds on that timeline.
            rounds = rounds.Where(r => r.round < round)
                .Concat(new[] { new TeamRoundAward { round = round, seats = awards } }).ToArray();
        }

        internal int[] Totals(int count, int throughRound = int.MaxValue)
        {
            var totals = new int[count];
            foreach (var award in rounds.Where(r => r.round <= throughRound))
                for (int seat = 0; seat < award.seats.Length; seat++) totals[seat / 2] += award.seats[seat];
            return totals;
        }
    }
}
