using System;
using System.IO;
using System.Linq;
using CircuitSuperstars;
using Mirror;

namespace CircuitSuperExpand.StandaloneRuntime
{
    // Use the same result and car codecs as the native SyncVars. Never
    // mutate a live classification while preparing a save or a grid change.
    internal static class SeasonResults
    {
        internal static byte[] SeasonBytes<T>(T value)
        {
            var writer = new NetworkWriter();
            Writer<T>.write(writer,value);
            return writer.ToArray();
        }

        internal static T SeasonValue<T>(byte[] bytes)
        {
            var reader = new NetworkReader(new ArraySegment<byte>(bytes));
            var result = Reader<T>.read(reader);
            if (reader.Position != bytes.Length) throw new InvalidDataException("Unexpected season data.");
            return result;
        }

        internal static RaceScenarioResult SnapshotSeasonResults(RaceScenarioResult live, Func<RacingTeamID,RacingTeamID> map)
        {
            var copy=SeasonValue<RaceScenarioResult>(SeasonBytes(live));
            RemapSeasonResults(copy,map);
            // Native scoring drops replaced AI from current standings and old
            // races but leaves them in the previous round's comparison table.
            // Only retain comparisons for cars that can be restored.
            var grid=copy.pointsByRacingTeamID.Select(row=>row.racingTeamID).ToArray();
            copy.previousPointsByRacingTeamID=copy.previousPointsByRacingTeamID
                .Where(row=>grid.Contains(row.racingTeamID)).ToArray();
            return copy;
        }

        internal static void RemapSeasonResults(RaceScenarioResult result, Func<RacingTeamID,RacingTeamID> map)
        {
            foreach (var race in result.raceResults)
                foreach (var driver in race.racerResults) driver.racingTeamID=map(driver.racingTeamID);
            foreach (var row in result.pointsByRacingTeamID.Concat(result.previousPointsByRacingTeamID))
                row.racingTeamID=map(row.racingTeamID);
        }
    }
}
