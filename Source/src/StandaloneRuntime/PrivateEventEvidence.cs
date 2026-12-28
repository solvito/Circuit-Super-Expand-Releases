using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CircuitSuperstars;

namespace CircuitSuperExpand.StandaloneRuntime
{
    // One native result ID spans the whole tournament. Keep only the first
    // post-race snapshot for each observed event, even across vehicle selection.
    internal sealed class PrivateResultSeries
    {
        internal readonly string Scenario;
        internal readonly int Expected, FirstEvent;
        internal string ResultId { get; private set; }
        internal int ActiveIndex { get; private set; } = -1;
        internal bool Invalid { get; private set; }
        private readonly List<PrivateEventEvidence> events = new List<PrivateEventEvidence>();

        internal PrivateResultSeries(string scenario, int expected, int firstEvent = 0)
        {
            Scenario = scenario;
            Expected = expected;
            FirstEvent = firstEvent;
            Invalid = expected < 1 || expected > PrivateRaceSchedule.MaximumEvents || firstEvent < 0 || firstEvent >= expected;
        }

        internal void Racing(int index)
        {
            if (index == ActiveIndex) return;
            // Do not generate results for a qualifier missed before a reconnect.
            if (index != FirstEvent + events.Count || index < 0 || index >= Expected) Invalid = true;
            ActiveIndex = index;
        }

        internal void Reject() { Invalid = true; }
        internal bool NeedsResult => !Invalid && ActiveIndex >= 0 && FirstEvent + events.Count == ActiveIndex;
        internal bool Complete => !Invalid && FirstEvent + events.Count == Expected;
        internal PrivateEventEvidence[] Snapshot() => events.ToArray();

        internal void Record(string scenario, string result, PrivateEventEvidence race)
        {
            if (!NeedsResult || scenario != Scenario || string.IsNullOrEmpty(result) ||
                (ResultId != null && ResultId != result) || race?.index != ActiveIndex)
            {
                Reject();
                return;
            }
            ResultId = result;
            events.Add(race);
        }
    }

    // Native standings are mutable. The next round filters earlier RaceResults
    // when a driver leaves, and scoring reuses points objects. Detach at PostRace.
    internal sealed class PrivateEventEvidence
    {
        internal sealed class Driver
        {
            public string playerId, vehicle;
            public float? finishSeconds;
            public float[] lapSeconds, lapPenalties;
            public int bestLapIndex, metresDriven, lapsLed;
        }

        internal sealed class Score
        {
            public string playerId;
            public int points;
        }

        public int index, pathIndex, physicsTicks, observedTicks;
        public string trackId, trackContentSha256, pathId, standingComparison, penaltyMode;
        public bool qualifying;
        public float durationSeconds;
        public Driver[] classification;
        public Score[] points, previousPoints;

        private static string Id(RacingTeamID id) => PrivatePlayerId.Encode(id.value.front, id.value.back);

        private static Score[] Scores(PointsForRacingTeam[] rows)
        {
            if (rows == null || rows.Length > 24) throw new InvalidDataException("Missing or oversized standings.");
            return rows.Select(row => new Score { playerId = Id(row.racingTeamID), points = row.points }).ToArray();
        }

        internal static PrivateEventEvidence Capture(int index, string trackId, string trackContentSha256,
            int pathIndex, string pathId, bool qualifying, RaceConfiguration settings,
            RaceScenarioResult results, int observedTicks, bool server)
        {
            if (index < 0 || index >= PrivateRaceSchedule.MaximumEvents || results?.raceResults?.Length != index + 1 ||
                string.IsNullOrEmpty(trackId) || string.IsNullOrEmpty(pathId) || pathIndex < 0 ||
                (trackId.StartsWith("cse.", StringComparison.Ordinal)
                    ? !PrivateRoomTicket.IsHex(trackContentSha256, 64) : trackContentSha256 != null))
                throw new InvalidDataException("Missing event identity or classification.");
            var result = results.raceResults[index];
            if (result?.racerResults == null || result.racerResults.Length < 1 || result.racerResults.Length > 24 ||
                !(result.durationSeconds > 0) || float.IsInfinity(result.durationSeconds) || observedTicks <= 0)
                throw new InvalidDataException("Invalid event clock or field.");

            // RaceManager scores using (float)PhysicsTicksSinceRaceStart * .02f.
            // The replicated clock is exact. Clients can keep ticking until the stage changes.
            int ticks = checked((int)Math.Round((double)result.durationSeconds / .02f));
            if (ticks <= 0 || ticks * .02f != result.durationSeconds || (server && ticks != observedTicks))
                throw new InvalidDataException("Event clock disagrees with the server tick.");

            var field = new Driver[result.racerResults.Length];
            var ids = new HashSet<string>();
            for (int i = 0; i < field.Length; i++)
            {
                var car = result.racerResults[i];
                if (car == null || !ids.Add(Id(car.racingTeamID)) || car.lapTimes?.Length != car.lapTimePenalties?.Length)
                    throw new InvalidDataException("Invalid ordered race result.");
                field[i] = new Driver {
                    playerId = Id(car.racingTeamID), vehicle = car.vehicleDescriptorID,
                    finishSeconds = car.finishTime == TimeFormat.InvalidTime ? (float?)null : car.finishTime,
                    lapSeconds = car.lapTimes == null ? Array.Empty<float>() : (float[])car.lapTimes.Clone(),
                    lapPenalties = car.lapTimePenalties == null ? Array.Empty<float>() : (float[])car.lapTimePenalties.Clone(),
                    bestLapIndex = car.bestLapTimeIndex, metresDriven = car.metresDriven, lapsLed = car.numLapsLed
                };
            }
            return new PrivateEventEvidence {
                index = index, trackId = trackId, trackContentSha256 = trackContentSha256,
                pathIndex = pathIndex, pathId = pathId, qualifying = qualifying,
                standingComparison = settings.standingComparison.ToString(), penaltyMode = settings.penaltyMode.ToString(),
                durationSeconds = result.durationSeconds, physicsTicks = ticks, observedTicks = observedTicks,
                classification = field, points = Scores(results.pointsByRacingTeamID),
                previousPoints = Scores(results.previousPointsByRacingTeamID)
            };
        }
    }
}
