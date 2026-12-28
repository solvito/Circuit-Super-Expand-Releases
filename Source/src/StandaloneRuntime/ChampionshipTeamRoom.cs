using System;
using System.Linq;
using CircuitSuperstars;
using Mirror;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public struct PrivateTeamChoice : NetworkMessage
    {
        public string room, primary, driver, value;
        public long revision;
        public int seat, action;
    }

    public sealed partial class StandalonePlugin
    {
        private ChampionshipTeams guestTeams;
        private static byte[] PackTeamScenario(RaceScenario scenario,bool season=false)
        {
            string native=JsonUtility.ToJson(scenario);
            var grid=preparedTeams?.scenario==ScenarioKey(scenario)?preparedTeams:null;
            return RaceSetupEnvelope.Pack(native,grid,localDay,localEnhancedPits,season);
        }
        private static RaceScenario ReadTeamScenario(byte[] payload,out ChampionshipTeams teams,out string native)
            => ReadTeamScenario(payload,out teams,out native,out _,out _);
        private static RaceScenario ReadTeamScenario(byte[] payload,out ChampionshipTeams teams,out string native,out DaySettings day)
            => ReadTeamScenario(payload,out teams,out native,out day,out _);
        private static RaceScenario ReadTeamScenario(byte[] payload,out ChampionshipTeams teams,out string native,out DaySettings day,out bool enhanced)
        {
            var setup=RaceSetupEnvelope.Read(payload);
            native=setup.nativeScenario;
            teams=setup.teamGrid;
            day=setup.daylight;
            enhanced=setup.enhancedPits;
            return JsonUtility.FromJson<RaceScenario>(native);
        }
        private static void PrepareTeamChoiceCodec()
        {
            Writer<PrivateTeamStandings>.write=(w,m)=>{w.WriteString(m.room);w.WriteString(m.book);};
            Reader<PrivateTeamStandings>.read=r=>new PrivateTeamStandings{room=r.ReadString(),book=r.ReadString()};
            Writer<PrivateTeamChoice>.write=(w,m)=>{w.WriteString(m.room);w.WriteString(m.primary);w.WriteString(m.driver);
                w.WriteInt64(m.revision);w.WriteInt32(m.seat);w.WriteInt32(m.action);w.WriteString(m.value);};
            Reader<PrivateTeamChoice>.read=r=>new PrivateTeamChoice{room=r.ReadString(),primary=r.ReadString(),driver=r.ReadString(),
                revision=r.ReadInt64(),seat=r.ReadInt32(),action=r.ReadInt32(),value=r.ReadString()};
        }

        // Guests act only for a driver admitted on their own connection. The host serializes
        // accepted edits into the existing signed draft and the server checks the final field.
        private void RelayTeamChoice(NetworkConnection connection,PrivateTeamChoice choice)
        {
            if (!IsPrivateLiveServer || !StablePrivateLiveRoom() || !serverPrivateLobbyView.HasValue ||
                serverPrivateLobbyView.Value.Started || choice.revision!=serverPrivateLobbyView.Value.Sequence ||
                choice.room!=liveConfiguration.roomId || !roomAuthenticator.OwnsAdmittedDriver(connection,choice.primary,choice.driver) ||
                choice.seat<0 || choice.seat>=24 || choice.action<0 || choice.action>6 || choice.value?.Length>128) return;
            var client=ConnectedClient.Registry.Values.FirstOrDefault(c=>c.connectionToClient==connection);
            if(client==null || !client.playerRacingTeamIDs.Any(id=>TeamId(id)==choice.driver))return;
            var host=NetworkServer.connections.Values.FirstOrDefault(c=>roomAuthenticator.MatchesAdmittedPlayer(c,nativeScenarioOwner));
            host?.Send(choice);
        }

        private void ReceiveTeamChoice(PrivateTeamChoice choice)
        {
            if (!IsPrivateNativeHost || teamDraft==null || privateLobbyDirty || nativeScenarioAwaiting ||
                choice.room!=liveConfiguration.roomId || choice.revision!=privateLobbyViewSequence ||
                choice.seat<0 || choice.seat>=2*teamDraft.count) return;
            string id="H"+choice.driver;
            if(!TeamHumans().Contains(id))return;
            int team=choice.seat/2;
            if(choice.action==0)
            {
                if(teamDraft.Driver(choice.seat)?.StartsWith("H",StringComparison.Ordinal)==true)return;
                if(teamDraft.Driver(choice.seat)==ChampionshipTeams.OpenHuman)teamDraft.SetDriver(choice.seat,null);
                teamDraft.Assign(choice.seat,id);
            }
            else
            {
                if(teamDraft.Captain(team)!=id)return;
                if(choice.action==6)
                {
                    if (!teamDraft.Rename(team, choice.value, false, new[] { id })) return;
                }
                else if(choice.action==1)teamDraft.teams[team].name=teamDraft.NewName();
                else if(choice.action==2)teamDraft.teams[team].colour=(teamDraft.teams[team].colour+1)%kitNames.Length;
                else
                {
                    if(teamDraft.Driver(choice.seat)?.StartsWith("H",StringComparison.Ordinal)==true)return;
                    if(choice.action==3)teamDraft.SetDriver(choice.seat,null);
                    else if(choice.action==4)teamDraft.SetDriver(choice.seat,ChampionshipTeams.OpenHuman);
                    else if(choice.action==5)
                    {
                        int assigned=teamDraft.Find(choice.value);
                        if((assigned>=0 && assigned!=choice.seat) || privateLobbyGuestScenario==null ||
                            !TeamAiPool(privateLobbyGuestScenario.vehicleTagPattern,privateLobbyGuestScenario.aiTagPattern).Any(p=>p.Id==choice.value))return;
                        teamDraft.SetDriver(choice.seat,choice.value);
                    }
                    else return;
                }
            }
            privateLobbyDirty=true;teamViewDirty=true;
        }

    }
}
