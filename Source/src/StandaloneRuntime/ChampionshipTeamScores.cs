using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CircuitSuperstars;
using HarmonyLib;
using Mirror;
using Newtonsoft.Json;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public struct PrivateTeamStandings : NetworkMessage { public string room,book; }

    public sealed partial class StandalonePlugin
    {
        private static TeamScorebook teamScores;

        // Only the authoritative scoring call produces awards. Resume and SyncVar updates
        // can assign RaceScenarioState.SetResult repeatedly without earning more points.
        [HarmonyPatch(typeof(RaceManager),"ServerUpdateScenarioResult")]
        private static class TeamScoreRound
        {
            private static void Postfix(int indexInRaceScenario,ICollection<RacingTeamID> permittedRacingTeamIds,RaceScenarioResult __result)
            {
                if(activeTeams==null || __result==null || !NetworkServer.active ||
                    PrivatePlayerId.Encode(__result.raceScenarioID.front,__result.raceScenarioID.back)!=activeTeams.scenario)return;
                var before=SeatPoints(__result.previousPointsByRacingTeamID,out _,permittedRacingTeamIds);
                var after=SeatPoints(__result.pointsByRacingTeamID,out var classified);
                if(IsPrivateLiveServer)
                {
                    teamScores.Record(indexInRaceScenario,before,after,classified);
                    instance.SendTeamStandings();
                }
                else if (teamScores.rounds.Length == indexInRaceScenario)
                    teamScores.Record(indexInRaceScenario,before,after,classified);
                else
                    teamScores=TeamScorebook.Checkpoint(activeTeams.scenario,indexInRaceScenario,before,after,classified);
            }
        }

        private static int[] SeatPoints(PointsForRacingTeam[] rows,out bool[] classified,ICollection<RacingTeamID> retained=null)
        {
            int count=2*activeTeams.count;
            var points=new int[count];classified=new bool[count];
            foreach(var row in rows??Array.Empty<PointsForRacingTeam>())
                if((retained==null || retained.Contains(row.racingTeamID)) && teamSeats.TryGetValue(row.racingTeamID,out int seat))
                {points[seat]=row.points;classified[seat]=true;}
            return points;
        }
        private void SendTeamStandings(NetworkConnection target=null)
        {
            if(teamScores==null || teamScores.rounds.Length==0)return;
            var message=new PrivateTeamStandings{room=liveConfiguration.roomId,book=JsonConvert.SerializeObject(teamScores)};
            if(target!=null){target.Send(message);return;}
            foreach(var peer in NetworkServer.connections.Values)
                if(peer!=null && peer.isAuthenticated)peer.Send(message);
        }
        private void ReceiveTeamStandings(PrivateTeamStandings message)
        {
            if(activeTeams==null || message.room!=liveConfiguration?.roomId || message.book==null || message.book.Length>32768)return;
            try
            {
                int limit=RaceScenarioState.Instance?.Scenario?.raceConfigurations?.Length ?? PrivateRaceSchedule.MaximumEvents;
                teamScores=TeamSidecar.Standings(message.book,activeTeams.scenario,activeTeams.count*2,Math.Min(PrivateRaceSchedule.MaximumEvents,limit));
            }
            catch(Exception error) when(error is JsonException || error is InvalidDataException || error is OverflowException)
            { Logger.LogWarning("Ignored invalid team standings. Using the native classification."); }
        }
    }
}
