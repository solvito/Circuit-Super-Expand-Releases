using System;
using System.Collections.Generic;
using System.Text;
using CircuitSuperstars;
using Mirror;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public struct PrivateNativeLobbyDraft:NetworkMessage
    {public string Room,Player,Proof;public long Sequence;public byte[] Payload;}
    public struct PrivateNativeLobbyView:NetworkMessage
    {public string Room,Host;public long Sequence;public bool Started,Public;public byte[] Payload;}

    public sealed partial class StandalonePlugin
    {
        private PrivateNativeLobbyView? serverPrivateLobbyView;
        private readonly HashSet<NetworkConnection> privateLobbySentPeers=new HashSet<NetworkConnection>();
        private double privateLobbyRetryAt;
        private long privateLobbyViewSequence;
        private string onlineRoomHost;
        private string onlineRoomEvent;
        private bool? onlineRoomPublic;
        private static void WritePrivateLobbyPayload(NetworkWriter w,byte[] payload)
        {
            if(payload==null||payload.Length<1||payload.Length>PrivateScenarioProof.MaximumBytes)throw new FormatException("Invalid lobby draft size.");
            w.WriteInt32(payload.Length);w.WriteBytes(payload,0,payload.Length);
        }
        private static byte[] ReadPrivateLobbyPayload(NetworkReader r)
        {int size=r.ReadInt32();if(size<1||size>PrivateScenarioProof.MaximumBytes)throw new FormatException("Invalid lobby draft size.");return r.ReadBytes(size);}
        private static void PreparePrivateLobbyCodecs()
        {
            Writer<PrivateNativeLobbyDraft>.write=(w,m)=>{w.WriteString(m.Room);w.WriteString(m.Player);w.WriteString(m.Proof);w.WriteInt64(m.Sequence);WritePrivateLobbyPayload(w,m.Payload);};
            Reader<PrivateNativeLobbyDraft>.read=r=>new PrivateNativeLobbyDraft {Room=r.ReadString(),Player=r.ReadString(),Proof=r.ReadString(),Sequence=r.ReadInt64(),Payload=ReadPrivateLobbyPayload(r)};
            Writer<PrivateNativeLobbyView>.write=(w,m)=>{
                w.WriteString(m.Room);w.WriteInt64(m.Sequence);w.WriteByte(m.Started?(byte)1:(byte)0);
                w.WriteString(m.Host);w.WriteByte(m.Public?(byte)1:(byte)0);WritePrivateLobbyPayload(w,m.Payload);};
            Reader<PrivateNativeLobbyView>.read=r=>new PrivateNativeLobbyView {
                Room=r.ReadString(),Sequence=r.ReadInt64(),Started=r.ReadByte()!=0,
                Host=r.ReadString(),Public=r.ReadByte()!=0,Payload=ReadPrivateLobbyPayload(r)};
            PrepareTeamChoiceCodec();
        }
        private void PublishPrivateLobbyDraft(RaceScenario scenario, byte[] preview=null)
        {
            if(!IsPrivateNativeHost||nativeScenarioAwaiting||!StablePrivateLiveRoom())return;
            ValidateNativePrivateScenario(scenario);
            byte[] payload=preview ?? PackTeamScenario(scenario);
            var team=LocalPlayerManager.States[0].RacingTeamID.value;
            string player=PrivatePlayerId.Encode(team.front,team.back);long sequence=++nativeScenarioSequence;
            NetworkClient.Send(new PrivateNativeLobbyDraft {Room=liveConfiguration.roomId,Player=player,Sequence=sequence,Payload=payload,
                Proof=PrivateScenarioProof.CreateDraft(liveConfiguration.ownerProofKey,liveConfiguration.roomId,player,sequence,payload)});
            nativeScenarioAwaiting=true;
        }
        private void ReceivePrivateLobbyDraft(NetworkConnection conn,PrivateNativeLobbyDraft draft)
        {
            try
            {
                if(!IsPrivateLiveServer||!context.privateNativeSetup||liveStopping||!StablePrivateLiveRoom()||roomAuthenticator==null
                    ||!roomAuthenticator.MatchesAdmittedPlayer(conn,draft.Player)||draft.Room!=liveConfiguration.roomId
                    ||draft.Sequence<=nativeAcceptedSequence||(nativeScenarioOwner!=null&&nativeScenarioOwner!=draft.Player)
                    ||!PrivateRoomTicket.EqualHex(draft.Proof,PrivateScenarioProof.CreateDraft(liveConfiguration.ownerProofKey,draft.Room,draft.Player,draft.Sequence,draft.Payload)))
                    throw new InvalidOperationException("Only the room host may update lobby settings.");
                var scenario=ReadTeamScenario(draft.Payload,out var teams,out _);
                ValidateNativePrivateScenario(scenario);
                if(teams!=null)ValidateLockedTeams(scenario,teams,true);
            }
            catch(Exception error)
            {
                if(conn!=null&&conn.isAuthenticated)
                    TryPrivateRoomNotification("draft refusal",()=>conn.Send(new PrivateNativeScenarioReceipt {
                        Sequence=draft.Sequence,Accepted=false,Message=error.Message.Length>1800?error.Message.Substring(0,1800):error.Message}));
                return;
            }
            // A draft never chooses a scenario, creates AI teams or advances
            // the native flow. Only the existing signed start proposal does.
            nativeAcceptedSequence=draft.Sequence;nativeScenarioOwner=draft.Player;
            serverPrivateLobbyView=new PrivateNativeLobbyView {Room=draft.Room,Sequence=draft.Sequence,Payload=draft.Payload};
            privateLobbySentPeers.Clear();privateLobbyRetryAt=0;
            TryPrivateRoomNotification("draft broadcast",UpdatePrivateLobbyNetwork);
            TryPrivateRoomNotification("draft receipt",()=>conn.Send(new PrivateNativeScenarioReceipt {
                Sequence=draft.Sequence,Accepted=true,Message="Lobby settings updated. Waiting for Start racing."}));
        }
        private void ReceivePrivateLobbyView(PrivateNativeLobbyView view)
        {
            if(!context.privateNativeSetup||view.Room!=liveConfiguration?.roomId||view.Sequence<privateLobbyViewSequence ||
                (view.Sequence==privateLobbyViewSequence && !view.Started))return;
            var scenario=ReadTeamScenario(view.Payload,out var teams,out _,out var day,out var enhanced);
            if (view.Sequence==privateLobbyViewSequence &&
                (teams==null || activeTeams?.scenario!=teams.scenario || teams.scenario!=ScenarioKey(scenario))) return;
            ValidateNativePrivateScenario(scenario);
            var setup=RaceSetupEnvelope.Read(view.Payload);
            if (setup.previewEvent<0 || setup.previewEvent>=scenario.raceConfigurations.Length) return;
            guestSeasonNext=setup.previewEvent;
            if (!view.Started && !IsPrivateNativeHost)
            {
                seasonBoard=setup.board;
                seasonBoardPage=0;
                showSeasonSettings=false;
            }
            if (guestSeasonNext>0) guestEvent=guestSeasonNext;
            onlineRoomHost=view.Host;onlineRoomPublic=view.Public;
            if (view.Public && IsPrivateNativeHost && scenario.trackDescriptorIDs.Length>0)
            {
                // Use the accepted draft, since the installation anchor may
                // have nothing to do with the host's chosen first event.
                string first=scenario.trackDescriptorIDs[guestSeasonNext];
                var track=privateLobbyPanels==null?Array.Find(TrackDescriptors.All,t=>t!=null && t.name==first):Array.Find(privateLobbyPanels,
                    p=>p!=null && p.Track?.name==first)?.Track;
                string label=track?.displayName?.Localize();
                int count=scenario.trackDescriptorIDs.Length;
                onlineRoomEvent=string.IsNullOrWhiteSpace(label)?null:label.Trim()+(count>1?"  +"+(count-1):"");
            }
            roomDay=day;
            roomEnhancedPits=enhanced;
            roomDayFront=scenario.id.front;
            roomDayBack=scenario.id.back;
            if(dayPanel!=null && !IsPrivateNativeHost) RenderDayMenu();
            privateLobbyGuestScenario=scenario;privateLobbyViewSequence=view.Sequence;guestTeams=teams;
            // The authorized echo also acknowledges this exact host request
            // if the separate success reply could not be delivered.
            if(IsPrivateNativeHost&&view.Sequence==nativeScenarioSequence)nativeScenarioAwaiting=false;
            if (!IsPrivateNativeHost)
            {
                teamMenuError=null;teamRequestUntil=0;teamViewDirty=true;
                if(teamMenuOpen && teams!=null)RefreshGuestAi();
                if (!view.Started) ApplyPreferredTeam(teams);
            }
            if(view.Started){ ResetSeasonMenu(); seasonClient=setup.season; seasonFirstEvent=setup.previewEvent; CloseDayMenu();ActivateTeams(teams);teamMenuOpen=false; }
        }
        private void UpdatePrivateLobbyNetwork()
        {
            if(!IsPrivateLiveServer||!context.privateNativeSetup||!serverPrivateLobbyView.HasValue)return;
            if(clock.Elapsed.TotalSeconds<privateLobbyRetryAt)return;
            privateLobbySentPeers.RemoveWhere(c=>!NetworkServer.connections.TryGetValue(c.connectionId,out var current)||!ReferenceEquals(c,current));
            foreach(var peer in NetworkServer.connections.Values)
            {
                if(peer==null||!peer.isAuthenticated||privateLobbySentPeers.Contains(peer))continue;
                try
                {
                    // Guests who entered by code also see the actual visibility and owner.
                    var view=serverPrivateLobbyView.Value;
                    view.Host=nativeScenarioOwner;view.Public=liveConfiguration.publicRoom;
                    peer.Send(view);
                    if(serverPrivateLobbyView.Value.Started)SendTeamStandings(peer);
                    privateLobbySentPeers.Add(peer);
                }
                catch(Exception error)
                {
                    privateLobbyRetryAt=clock.Elapsed.TotalSeconds+1;
                    Logger.LogWarning("Private lobby update will retry: "+error.GetType().Name);
                }
            }
        }
    }
}
