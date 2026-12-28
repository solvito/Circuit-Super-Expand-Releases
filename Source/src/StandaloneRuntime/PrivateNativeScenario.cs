using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using CircuitSuperstars;
using Mirror;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public struct PrivateNativeScenarioProposal:NetworkMessage
    {public string Room,Player,Proof;public long Sequence;public byte[] Payload;}
    public struct PrivateNativeScenarioReceipt:NetworkMessage
    {public long Sequence;public bool Accepted;public string Message;}

    public sealed partial class StandalonePlugin
    {
        private long nativeScenarioSequence,nativeAcceptedSequence;
        private string nativeScenarioOwner;
        private bool nativeScenarioAwaiting;
        private bool IsPrivateNativeHost
        {get{return (onlineAttached || (context.privateLiveTest && context.privateHeadlessClient))&&context.privateNativeSetup&&PrivateRoomTicket.IsHex(liveConfiguration?.ownerProofKey,64);}}

        private static void ValidatePrivateTrackCatalogue(bool embedded = false)
        {
            var list=context.privateTrackCatalogue;
            if(!context.privateLive||list==null||list.Length<1||list.Length>64||list.Any(t=>t==null)||list.Select(t=>t.trackId).Distinct().Count()!=list.Length)
                throw new InvalidOperationException("Invalid private tournament catalogue.");
            foreach(var item in list)
            {
                if(item==null||!System.Text.RegularExpressions.Regex.IsMatch(item.trackId??"",@"\Acse\.[a-z0-9][a-z0-9.-]{2,63}\z")
                    ||!PrivateRoomTicket.IsHex(item.contentSha256,64))throw new InvalidOperationException("Invalid tournament circuit grant.");
                string path=Path.Combine(BepInEx.Paths.GameRootPath,"BepInEx","plugins","CircuitSuperExpand","tracks",item.trackId,"track.json");NoLinks(path);
                // Embedded Begin hashes each installed file against its grant
                // immediately before taking ownership of the prepared catalogue.
                if(embedded)continue;
                using(var stream=File.OpenRead(path))using(var sha=SHA256.Create())
                    if(BitConverter.ToString(sha.ComputeHash(stream)).Replace("-","").ToLowerInvariant()!=item.contentSha256)
                        throw new InvalidOperationException("A tournament circuit differs from its installed grant: "+item.trackId);
            }
            if(!Array.Exists(list,t=>t.trackId==context.privateTrackId&&t.contentSha256==context.privateTrackContentSha256))
                throw new InvalidOperationException("The room's primary circuit is absent from its catalogue.");
        }

        private static void PreparePrivateNativeScenarioCodecs()
        {
            var types=new[]{typeof(PrivateScenarioPart),typeof(CarHandoff),typeof(PrivateSeasonBreak),typeof(PrivateNativeScenarioProposal),typeof(PrivateNativeScenarioReceipt),typeof(PrivateNativeLobbyDraft),typeof(PrivateNativeLobbyView),typeof(PrivateTeamChoice),typeof(PrivateTeamStandings),
                typeof(PrivateLagProbe),typeof(PrivateRaceInputGroup),typeof(PrivateRaceSnapshotGroup),typeof(HornPress),typeof(HeadlightSwitch),typeof(PitSelection)};
            var getId=typeof(MessagePacking).GetMethod("GetId");
            var ids=types.ToDictionary(t=>(int)getId.MakeGenericMethod(t).Invoke(null,null),t=>t);
            foreach(var assembly in new[]{typeof(NetworkMessage).Assembly,typeof(CSNetworkManager).Assembly,typeof(StandalonePlugin).Assembly})
                foreach(var type in assembly.GetTypes())
                    if(type.IsValueType&&!type.ContainsGenericParameters&&typeof(NetworkMessage).IsAssignableFrom(type))
                    {int id=(int)getId.MakeGenericMethod(type).Invoke(null,null);if(ids.TryGetValue(id,out var ours)&&ours!=type)throw new InvalidOperationException("Native scenario message ID collision.");}
            Writer<PrivateNativeScenarioProposal>.write=(w,m)=> {
                if(m.Payload==null||m.Payload.Length>PrivateScenarioProof.MaximumBytes)throw new FormatException("Oversized native scenario.");
                w.WriteString(m.Room);w.WriteString(m.Player);w.WriteInt64(m.Sequence);w.WriteString(m.Proof);
                w.WriteInt32(m.Payload.Length);w.WriteBytes(m.Payload,0,m.Payload.Length);
            };
            Reader<PrivateNativeScenarioProposal>.read=r=> {
                var m=new PrivateNativeScenarioProposal {Room=r.ReadString(),Player=r.ReadString(),Sequence=r.ReadInt64(),Proof=r.ReadString()};
                int length=r.ReadInt32();if(length<1||length>PrivateScenarioProof.MaximumBytes)throw new FormatException("Oversized native scenario.");
                m.Payload=r.ReadBytes(length);return m;
            };
            Writer<PrivateNativeScenarioReceipt>.write=(w,m)=>{w.WriteInt64(m.Sequence);w.WriteByte(m.Accepted?(byte)1:(byte)0);w.WriteString(m.Message);};
            Reader<PrivateNativeScenarioReceipt>.read=r=> {
                var m=new PrivateNativeScenarioReceipt {Sequence=r.ReadInt64(),Accepted=r.ReadByte()==1,Message=r.ReadString()};
                if(m.Message==null||m.Message.Length>2048)throw new FormatException("Oversized native scenario response.");return m;
            };
            Writer<PrivateScenarioPart>.write=PrivateScenarioPart.Write;
            Reader<PrivateScenarioPart>.read=PrivateScenarioPart.Read;
            PrepareSeasonCodec();
            RegisterHandoffCodec();
            PreparePrivateLobbyCodecs();
            HeadlightSwitch.RegisterCodec();
            PitSelection.RegisterCodec();
            HornPress.RegisterCodec();
        }
        private void RegisterPrivateNativeScenarioServer()
        {
            if(!context.privateNativeSetup)
            {
                if (EnhancedPitProbe)
                {
                    PitSelection.RegisterCodec();
                    NetworkServer.RegisterHandler<PitSelection>(AcceptPitSelection, true);
                }
                return;
            }
            PreparePrivateNativeScenarioCodecs();nativeAcceptedSequence=0;nativeScenarioOwner=null;
            seasonRoster=null; heldSeasonEvent=0;
            NetworkServer.RegisterHandler<PrivateSeasonBreak>(ReceiveSeasonDecision,true);
            NetworkServer.RegisterHandler<CarHandoff>(ReceiveDriverReady, true);
            roomAuthenticator.RegisterRacingDriver = RegisterRacingDriver;
            NetworkServer.RegisterHandler<PrivateNativeScenarioProposal>(ReceivePrivateNativeScenario,true);
            serverPrivateLobbyView=null;privateLobbySentPeers.Clear();
            NetworkServer.RegisterHandler<PrivateNativeLobbyDraft>(ReceivePrivateLobbyDraft,true);
            NetworkServer.RegisterHandler<PrivateTeamChoice>(RelayTeamChoice,true);
            NetworkServer.UnregisterHandler<PitSelection>();
            NetworkServer.RegisterHandler<PitSelection>(AcceptPitSelection,true);
            NetworkServer.UnregisterHandler<HeadlightSwitch>();
            NetworkServer.RegisterHandler<HeadlightSwitch>(RelayHeadlights,true);
            NetworkServer.UnregisterHandler<HornPress>();
            NetworkServer.RegisterHandler<HornPress>(RelayHorn,true);
        }
        private void RegisterPrivateNativeScenarioClient()
        {
            PrivateRaceSnapshots.RegisterClient();
            if(!context.privateNativeSetup)
            {
                if (EnhancedPitProbe)
                {
                    PitSelection.RegisterCodec();
                    NetworkClient.RegisterHandler<PitSelection>(ReceivePitSelection, true);
                }
                return;
            }
            PreparePrivateNativeScenarioCodecs();nativeScenarioSequence=0;nativeScenarioAwaiting=false;
            NetworkClient.UnregisterHandler<PitSelection>();
            NetworkClient.RegisterHandler<PitSelection>(ReceivePitSelection,true);
            NetworkClient.UnregisterHandler<HeadlightSwitch>();
            NetworkClient.RegisterHandler<HeadlightSwitch>(ReceiveHeadlights,true);
            NetworkClient.UnregisterHandler<HornPress>();
            NetworkClient.RegisterHandler<HornPress>(ReceiveHorn,true);
            ResetPrivateLobbyEditor();privateLobbyRoom=liveConfiguration?.roomId;
            PrivateScenarioPart.RegisterClient();
            NetworkClient.UnregisterHandler<PrivateSeasonBreak>();
            NetworkClient.RegisterHandler<PrivateSeasonBreak>(ReceiveSeasonBreak,true);
            NetworkClient.UnregisterHandler<CarHandoff>();
            NetworkClient.RegisterHandler<CarHandoff>(ReceiveHandoff,true);
            NetworkClient.UnregisterHandler<PrivateNativeScenarioReceipt>();
            NetworkClient.RegisterHandler<PrivateNativeScenarioReceipt>(ReceivePrivateNativeScenarioReceipt,true);
            NetworkClient.UnregisterHandler<PrivateNativeLobbyView>();
            NetworkClient.RegisterHandler<PrivateNativeLobbyView>(ReceivePrivateLobbyView,true);
            NetworkClient.UnregisterHandler<PrivateTeamChoice>();
            NetworkClient.RegisterHandler<PrivateTeamChoice>(ReceiveTeamChoice,true);
            NetworkClient.UnregisterHandler<PrivateTeamStandings>();
            NetworkClient.RegisterHandler<PrivateTeamStandings>(ReceiveTeamStandings,true);
        }
        private void SubmitPrivateNativeScenario(RaceScenario scenario, byte[] savedPayload=null)
        {
            if(!IsPrivateNativeHost||!StablePrivateLiveRoom()||roomAuthenticator==null
                ||!roomAuthenticator.ClientRosterRegistered(ConnectedClient.FindLocalClient())||nativeScenarioAwaiting)
                throw new InvalidOperationException("Only the connected host can submit race setup from the room.");
            ValidateNativePrivateScenario(scenario);
            // This is the game's exact serializer used by GameFlowNode.SetRaceScenario.
            // No private settings model or field-by-field reconstruction is involved.
            byte[] payload=savedPayload ?? PackTeamScenario(scenario,newSeason);
            string player=PrivateLivePlayers().Single(id=>id==PrivatePlayerId.Encode(LocalPlayerManager.States[0].RacingTeamID.value.front,LocalPlayerManager.States[0].RacingTeamID.value.back));
            long sequence=++nativeScenarioSequence;
            string proof=PrivateScenarioProof.Create(liveConfiguration.ownerProofKey,liveConfiguration.roomId,player,sequence,payload);
            NetworkClient.Send(new PrivateNativeScenarioProposal {Room=liveConfiguration.roomId,Player=player,Sequence=sequence,Payload=payload,Proof=proof});
            nativeScenarioAwaiting=true;OnlineError=null;
            TryPrivateRoomNotification("scenario submission evidence",()=>WriteAdmissionFile(Path.Combine(evidence,"native-scenario-submitted.json"),
                new {sequence,checksum=scenario.Checksum,scenario,utc=DateTime.UtcNow.ToString("o")}));
        }
        private void ReceivePrivateNativeScenario(NetworkConnection connection,PrivateNativeScenarioProposal proposal)
        {
            RaceScenario scenario;
            int checksum;
            try
            {
                if(!IsPrivateLiveServer||!context.privateNativeSetup||!CanStartPrivateLiveRace()||roomAuthenticator==null
                    ||!roomAuthenticator.MatchesAdmittedPlayer(connection,proposal.Player)||proposal.Room!=liveConfiguration.roomId
                    ||proposal.Sequence<=nativeAcceptedSequence
                    ||(nativeScenarioOwner!=null&&nativeScenarioOwner!=proposal.Player)
                    ||!PrivateRoomTicket.EqualHex(proposal.Proof,PrivateScenarioProof.Create(liveConfiguration.ownerProofKey,proposal.Room,proposal.Player,proposal.Sequence,proposal.Payload)))
                    throw new InvalidOperationException("The tournament setup was not authorized by this room's host.");
                scenario=ReadTeamScenario(proposal.Payload,out var teams,out var nativeJson,out _,out var enhanced);
                ValidateNativePrivateScenario(scenario);
                var restore=PrepareSeason(proposal,scenario,teams,out bool season);
                var roster=season ? new HashSet<string>(PrivateLivePlayers(),StringComparer.Ordinal) : null;
                if (restore != null)
                {
                    roster.UnionWith(restore.save.drivers.Keys);
                    var setup = RaceSetupEnvelope.Read(proposal.Payload);
                    proposal.Payload=RaceSetupEnvelope.Pack(nativeJson,teams,setup.daylight,enhanced,true,previewEvent:restore.save.next);
                }
                var type=Type.GetType("CircuitSuperExpand.RuntimeIntegration.CatalogueExperimentPlugin, CircuitSuperExpand.RuntimeIntegration",true);
                var prepare=type.GetMethod("PreparePrivateScenario",BindingFlags.Public|BindingFlags.Static);
                if(prepare==null)throw new MissingMethodException("Native tournament catalogue is unavailable.");
                checksum=scenario.Checksum;
                prepare.Invoke(null,new object[]{scenario});
                // Native choices must survive validation untouched, including scoring and AI.
                if(JsonUtility.ToJson(scenario)!=nativeJson)
                    throw new InvalidOperationException("The native tournament settings changed during validation.");
                int vehicleNode;var flow=ResolveNativeTournamentFlow(out vehicleNode);
                seasonRoster=roster;
                try
                {
                    if(teams!=null)ValidateLockedTeams(scenario,teams);
                    ActivatePrivateTournament(scenario,teams,flow,vehicleNode,restore);
                }
                catch
                {
                    seasonRoster=null;
                    seasonCars.Clear();
                    coveredDrivers.Clear();
                    throw;
                }
                heldSeasonEvent=0;
                seasonFirstEvent=restore?.save.next ?? 0;
                roomEnhancedPits=enhanced;
                roomDayFront=scenario.id.front;
                roomDayBack=scenario.id.back;
            }
            catch(Exception exception)
            {
                string error=exception is TargetInvocationException&&exception.InnerException!=null?exception.InnerException.Message:exception.Message;
                liveStartRequest="rejected: "+error;Logger.LogWarning("Native tournament setup refused: "+error);
                if(connection!=null&&connection.isAuthenticated)
                    TryPrivateRoomNotification("scenario refusal",()=>connection.Send(new PrivateNativeScenarioReceipt {
                        Sequence=proposal.Sequence,Accepted=false,Message=error.Length>1800?error.Substring(0,1800):error}));
                TryPrivateRoomNotification("scenario status",()=>WritePrivateLiveStatus(true));
                return;
            }
            // From here the native flow is active. No notification or evidence
            // failure may send a contradictory rejection or roll back the race.
            nativeAcceptedSequence=proposal.Sequence;nativeScenarioOwner=proposal.Player;liveStartRequest="accepted-native-tournament";
            serverPrivateLobbyView=new PrivateNativeLobbyView{Room=proposal.Room,Sequence=proposal.Sequence,Started=true,Payload=proposal.Payload};
            privateLobbySentPeers.Clear();privateLobbyRetryAt=0;
            TryPrivateRoomNotification("scenario broadcast",UpdatePrivateLobbyNetwork);
            TryPrivateRoomNotification("scenario acceptance",()=>connection.Send(new PrivateNativeScenarioReceipt {
                Sequence=proposal.Sequence,Accepted=true,Message="Native tournament setup accepted."}));
            TryPrivateRoomNotification("scenario status",()=>WritePrivateLiveStatus(true));
            TryPrivateRoomNotification("scenario evidence",()=>WriteAdmissionFile(Path.Combine(evidence,"native-scenario-accepted.json"),
                new {proposal.Sequence,proposal.Player,checksum,scenario,utc=DateTime.UtcNow.ToString("o")}));
        }
        private void ActivatePrivateTournament(RaceScenario scenario,ChampionshipTeams teams,GameFlow flow,int vehicleNode,SeasonRestore restore)
        {
            var state=RaceScenarioState.Instance;
            var previous=state.Scenario;
            var result=state.ScenarioResult;
            int index=state.IndexInScenario,restarts=state.NumRestarted;
            var previousTeams=preparedTeams;
            var previousScores=teamScores;
            try
            {
                preparedTeams=teams;
                GameStateManager.Instance.ChooseRaceScenario(scenario,"Private native tournament");
                restore?.Apply();
                GameFlowManager.SetGameFlow(flow,vehicleNode);
            }
            catch
            {
                // Choosing a scenario can create AI and reset team scores, and
                // SetGameFlow can broadcast before its local transition fails.
                preparedTeams=previousTeams;
                try
                {
                    if(previous!=null)GameStateManager.Instance.ChooseRaceScenario(previous,"Restore private lobby");
                    else
                    {
                        RacingTeamConfigurationManager.ServerDestroyPlayingAndPaddingAiConfigs();
                        state.SetRaceScenario(null,"Restore private lobby");
                    }
                    state.SetIndexInScenario(index);state.SetResult(result);state.SetRestarted(restarts);
                    teamScores=previousScores;
                    ReturnPrivateLiveRoomAfterCancellation();
                }
                catch(Exception restoreError)
                {
                    Logger.LogError("Could not restore the private lobby: "+restoreError.GetType().Name);
                    RequestPrivateLiveStop("private-lobby-restore-failed",false);
                }
                throw;
            }
        }
        private void ReceivePrivateNativeScenarioReceipt(PrivateNativeScenarioReceipt receipt)
        {
            if(!context.privateNativeSetup||!nativeScenarioAwaiting||receipt.Sequence!=nativeScenarioSequence)return;
            nativeScenarioAwaiting=false;
            if (!receipt.Accepted)
            {
                OnlineError=receipt.Message;
                OnlineMenuVisible=true;
            }
        }
        private static void ValidateNativePrivateScenario(RaceScenario scenario)
        {
            if(scenario?.raceConfigurations==null || !PrivateRaceSchedule.Fits(scenario.raceConfigurations.Length,scenario.IsQualifier)
                ||scenario.trackDescriptorIDs==null||scenario.trackDescriptorIDs.Length!=scenario.raceConfigurations.Length
                ||scenario.trackPathIndices==null||scenario.trackPathIndices.Length!=scenario.trackDescriptorIDs.Length
                ||scenario.maximumRacerCount<1||scenario.maximumRacerCount>24||scenario.numRacersToPadTo<0||scenario.numRacersToPadTo>scenario.maximumRacerCount
                ||ConnectedClient.CalcTotalNumPlayers()>scenario.maximumRacerCount)
                throw new InvalidOperationException("The native tournament exceeds its supported event or racer capacity.");
            var type=Type.GetType("CircuitSuperExpand.RuntimeIntegration.CatalogueExperimentPlugin, CircuitSuperExpand.RuntimeIntegration",true);
            CheckOnlineCars(scenario);
            type.GetMethod("ValidateExpansionField").Invoke(null,new object[]{scenario});
            var tracks=(TrackDescriptor[])type.GetMethod("GetPrivateDesignerTracks",BindingFlags.Public|BindingFlags.Static).Invoke(null,null);
            for(int i=0;i<scenario.trackDescriptorIDs.Length;i++)
            {
                var track=tracks.SingleOrDefault(t=>t.name==scenario.trackDescriptorIDs[i]);int path=scenario.trackPathIndices[i];
                if(track==null||path<0||path>=track.namedPaths.Length||!track.SelectablePathIndicesByContext[TrackPathVisiblityContext.FreePlay].Contains(path))
                    throw new InvalidOperationException("The tournament contains a circuit or route outside this room's native catalogue.");
            }
            var json=JToken.Parse(JsonUtility.ToJson(scenario));
            foreach(var value in json.SelectTokens("$..*").OfType<JValue>())
                if(value.Type==JTokenType.Float&&(double.IsNaN(value.Value<double>())||double.IsInfinity(value.Value<double>())))
                    throw new InvalidOperationException("The native tournament contains a non-finite setting.");
        }
    }
}
