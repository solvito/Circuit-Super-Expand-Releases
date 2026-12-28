using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using CircuitSuperstars;
using Mirror;
using UnityEngine;
using static CircuitSuperExpand.StandaloneRuntime.SeasonResults;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public sealed partial class StandalonePlugin
    {
        private bool seasonPicker, newSeason, seasonLoaded, seasonClient;
        private SeasonDecision seasonDecision;
        private int guestSeasonNext, seasonFirstEvent;
        private SeasonCheckpoint pendingHostSeason;
        private SeasonLobbyRow[] seasonBoard;
        private int seasonBoardPage;
        private bool showSeasonSettings;
        private FileInfo[] seasonFiles = Array.Empty<FileInfo>();
        private int seasonFileIndex, seasonInputFrame;
        private SeasonCheckpoint loadedSeason;
        private RaceScenario savedSchedule;
        private string seasonError, seasonLoadError;
        private double seasonPendingUntil;
        private bool seasonContinuing;

        private void ResetSeasonMenu()
        {
            seasonPicker=newSeason=seasonLoaded=seasonClient=false;
            guestSeasonNext=seasonFirstEvent=0;
            seasonPrompt=null;
            seasonPendingUntil=0;
            seasonContinuing=false;
            seasonBoard=null;
            seasonBoardPage=0;
            showSeasonSettings=false;
            loadedSeason=null;
            savedSchedule=null;
            seasonFiles=Array.Empty<FileInfo>();
        }

        private string SeasonTrack(RaceScenario scenario, int index)
        {
            string id=scenario.trackDescriptorIDs[index];
            return TrackDescriptors.All.FirstOrDefault(t=>t!=null && t.name==id)?.displayName?.Localize()
                ?? (string)OnlineCircuits?.FirstOrDefault(c=>(string)c["trackId"]==id)?["name"] ?? id;
        }

        private void BrowseSeasons()
        {
            try
            {
                NoLinks(SeasonDirectory);
                seasonFiles=Directory.Exists(SeasonDirectory)
                    ? new DirectoryInfo(SeasonDirectory).GetFiles("*.season").OrderByDescending(f=>f.LastWriteTimeUtc).ToArray()
                    : Array.Empty<FileInfo>();
                seasonPicker=true;
                onlineSelection=0;
                SelectSeason(0);
            }
            catch (Exception error) { OnlineError=error.Message; }
        }

        private void SelectSeason(int index)
        {
            seasonFileIndex=index;
            OnlineError=seasonLoadError=null;
            seasonBoard=null;
            seasonBoardPage=0;
            loadedSeason=null;
            savedSchedule=null;
            if (seasonFiles.Length==0) return;
            try
            {
                var file=seasonFiles[index];
                var save=SeasonCheckpoint.Decode(ReadSeasonFile(file.FullName));
                if (file.Name != save.scenario+".season" || save.owner != TeamId(LocalPlayerManager.States[0].RacingTeamID))
                    throw new InvalidDataException("Use the original host profile to load this season.");
                PreviewSavedSeason(save);
            }
            catch (Exception error) { seasonLoadError=error.GetBaseException().Message; }
        }

        private void PreviewSavedSeason(SeasonCheckpoint save)
        {
            var scenario=ReadTeamScenario(save.setup,out _,out _);
            // Room-specific grants only exist after the controller attaches.
            if (onlineAttached)
            {
                ValidateNativePrivateScenario(scenario);
                CheckSeasonRoutes(save,scenario);
            }
            var result=SeasonValue<RaceScenarioResult>(save.results);
            if (!Standings(result).SequenceEqual(save.standings) || scenario.raceConfigurations.Length!=save.total ||
                scenario.trackDescriptorIDs.Length!=save.total || save.owner!=TeamId(LocalPlayerManager.States[0].RacingTeamID))
                throw new InvalidDataException("Season schedule or drivers do not match this save.");
            var rows=save.standings.Select((id,i)=>{
                bool ai=!save.drivers.TryGetValue(id,out string name);
                if (ai) name=SeasonValue<RacingTeamConfiguration>(save.opponents[id]).racerName?.Localize();
                return new SeasonLobbyRow {id=id, ai=ai, name=string.IsNullOrWhiteSpace(name) ? (ai?"AI":"Driver") : name,
                    points=result.pointsByRacingTeamID[i].points};
            }).ToArray();
            SeasonLobbyRow.Validate(rows);
            seasonBoard=rows;
            seasonBoardPage=0;
            loadedSeason=save;
            savedSchedule=scenario;
        }

        private void LoadSeason()
        {
            try
            {
                if (!seasonLoaded)
                {
                    if (!StablePrivateLiveRoom() || !IsPrivateNativeHost || nativeScenarioAwaiting)
                        throw new InvalidOperationException("Wait for the room to finish connecting.");
                    var preview=RaceSetupEnvelope.Read(loadedSeason.setup);
                    // Publish the calendar before admission. Team slots remain
                    // locked until all present profiles have been resolved.
                    var draft=RaceSetupEnvelope.Pack(preview.nativeScenario,null,
                        preview.daylight,preview.enhancedPits,true,previewEvent:loadedSeason.next,board:seasonBoard);
                    PublishPrivateLobbyDraft(savedSchedule,draft);
                    seasonLoaded=true;
                    onlineSelection=0;
                    return;
                }
                string text=loadedSeason.Encode();
                WriteAdmissionText(SeasonTransfer,text);
                var setup=RaceSetupEnvelope.Read(loadedSeason.setup);
                var payload=RaceSetupEnvelope.Pack(setup.nativeScenario,setup.teamGrid,setup.daylight,
                    setup.enhancedPits,true,SeasonCheckpoint.Digest(text));
                SubmitPrivateNativeScenario(savedSchedule,payload);
            }
            catch (Exception error) { OnlineError=error.GetBaseException().Message; }
        }

        private static string CurrentSeasonName(string id)
        {
            return RacingTeamConfigurationManager.TryGetPlayingConfig(SeasonId(id),out var config)
                ? config.racerName?.Localize() ?? "Driver" : "Driver";
        }

        private void DrawSeasonPicker()
        {
            bool creating=!onlineAttached;
            bool enabled=GUI.enabled;
            GUI.enabled=enabled && (creating || !nativeScenarioAwaiting);
            int button=0;
            string title=creating?"Load saved season":"Online seasons";
            if (seasonFiles.Length>0)
                title+="    ·    "+(seasonFileIndex+1)+" / "+seasonFiles.Length+"    ·    "+
                    seasonFiles[seasonFileIndex].LastWriteTime.ToString("dd MMM yyyy   HH:mm");
            RoomLine(new Rect(162,128,956,46),title,21,Color.white,true,center:true);
            if (seasonFiles.Length>1)
            {
                int delta=0;
                if (OnlineButton(new Rect(88,128,60,42),"‹",button++)) delta=-1;
                if (OnlineButton(new Rect(1132,128,60,42),"›",button++)) delta=1;
                if (delta!=0) SelectSeason((seasonFileIndex+delta+seasonFiles.Length)%seasonFiles.Length);
            }
            if (loadedSeason!=null)
            {
                DrawSeasonStandings(ref button,null,null);
                OnlinePanel(new Rect(704,200,512,350));
                PanelTitle(new Rect(724,206,472,40),"Next event");
                int next=loadedSeason.next;
                string kind=savedSchedule.IsQualifier(next)?"Qualifying":"Race";
                RoomLine(new Rect(722,265,476,46),SeasonTrack(savedSchedule,next),25,Color.white,true,center:true);
                RoomLine(new Rect(722,311,476,40),kind+"    ·    Event "+(next+1)+" / "+loadedSeason.total,
                    20,MenuPalette.Muted,center:true);
                RoomLine(new Rect(722,370,476,40),loadedSeason.drivers.Count+" drivers    ·    "+
                    loadedSeason.opponents.Count+" AI cars",18,Color.white,center:true);
                string network=hostOptions.Steam?"Steam Internet":"Local LAN";
                if (creating) RoomLine(new Rect(722,445,476,40),network+(hostOptions.Public?"    /    Public":"    /    Private"),
                    18,MenuPalette.Muted,center:true);
                string action=creating?(hostOptions.Public?"Create public room":"Create private room"):"Load season";
                if (OnlineButton(new Rect(900,568,316,44),action,button++))
                {
                    if (creating)
                    {
                        string nextId=savedSchedule.trackDescriptorIDs[next];
                        OnlineHost(OnlineCircuits.Any(c=>(string)c["trackId"]==nextId)?nextId:onlineSelectedTrackId);
                    }
                    else LoadSeason();
                }
                onlineTip=creating?"Create the room with this season. Racing starts when you select Resume season.":
                    "Load this season or choose New season to set up a fresh schedule.";
            }
            else
            {
                OnlinePanel(new Rect(64,200,1152,350));
                RoomLine(new Rect(94,315,1092,52),seasonLoadError ?? "No seasons saved on this profile yet.",
                    21,Color.white,true,center:true);
                RoomLine(new Rect(94,371,1092,38),"Host two or more races and choose Save & exit between races.",
                    18,MenuPalette.Muted,center:true);
            }
            if (OnlineButton(new Rect(64,568,222,44),creating?"Back to setup":"Back to lobby",button++)) OnlineBack();
            if (!creating)
            {
                if (OnlineButton(new Rect(300,568,245,44),"New season",button++))
                { newSeason=true; seasonPicker=false; onlineSelection=0; OnlineError=null; }
                if (OnlineButton(new Rect(559,568,306,44),"Regular tournament",button++))
                { newSeason=false; seasonPicker=false; onlineSelection=0; OnlineError=null; }
            }
            GUI.enabled=enabled;
            privateLobbyButtonCount=button;
        }

        private void DrawSeasonStandings(ref int button,string[] players,Dictionary<string,string> assignments)
        {
            OnlinePanel(new Rect(64,200,620,350));
            RoomLine(new Rect(85,205,320,40),"Season standings",21,Color.white,true);
            if (seasonBoard.Length>12)
            {
                if (OnlineButton(new Rect(394,207,132,34),seasonBoardPage==0?"P13–"+seasonBoard.Length+"  ›":"‹  P1–12",
                    button++,compact:true)) seasonBoardPage=1-seasonBoardPage;
            }
            RoomLine(new Rect(549,205,112,40),"Points",17,MenuPalette.Muted,right:true);
            FillOnline(new Rect(84,247,580,1),MenuPalette.Rule);
            int start=12*seasonBoardPage;
            for (int i=start;i<Math.Min(start+12,seasonBoard.Length);i++)
            {
                var row=seasonBoard[i];
                float y=252+24*(i-start);
                string id=row.id;
                bool inherited=assignments!=null && assignments.ContainsKey(id);
                if (inherited) id=assignments[id];
                bool joined=players!=null && players.Contains(id);
                bool self=joined && LocalPlayerManager.FindStateForRacingTeamID(SeasonId(id))!=null;
                if (self || i%2==0) FillOnline(new Rect(80,y,588,24),new Color(1,1,1,self ? .19f : .045f));
                string status=inherited?"New":row.ai?"AI":players==null?"Driver":joined?"In room":"Away";
                RoomLine(new Rect(87,y,48,24),(i+1).ToString(),16,MenuPalette.Muted);
                RoomLine(new Rect(137,y,290,24),joined?CurrentSeasonName(id):row.name,17,Color.white,self);
                RoomLine(new Rect(435,y,106,24),status,15,MenuPalette.Muted);
                RoomLine(new Rect(548,y,112,24),row.points.ToString(),17,Color.white,true,right:true);
            }
        }

        private void DrawSeasonLobby(bool host)
        {
            int button=0;
            bool enabled=GUI.enabled;
            var players=PrivateLivePlayers();
            var assignments=SeasonLobbyRow.Assignments(seasonBoard,players);
            int next=host?loadedSeason.next:guestSeasonNext;
            var calendar=host?savedSchedule:privateLobbyGuestScenario;
            string kind=calendar.IsQualifier(next)?"Qualifying":"Race";
            RoomLine(new Rect(88,130,786,42),"Next    "+kind+" at "+SeasonTrack(calendar,next),21,Color.white,true);
            RoomLine(new Rect(900,130,288,42),"Event "+(next+1)+" / "+calendar.raceConfigurations.Length,
                18,MenuPalette.Muted,right:true);
            DrawSeasonStandings(ref button,players,assignments);
            OnlinePanel(new Rect(704,200,512,350));
            RoomLine(new Rect(725,205,462,40),"Drivers in room    "+players.Length+" / 12",21,Color.white,true);
            FillOnline(new Rect(724,247,470,1),MenuPalette.Rule);
            for (int i=0;i<players.Length && i<12;i++)
            {
                string id=players[i];
                float y=252+24*i;
                bool self=LocalPlayerManager.FindStateForRacingTeamID(SeasonId(id))!=null;
                int rank=Array.FindIndex(seasonBoard,row=>row.id==id ||
                    (assignments!=null && assignments.TryGetValue(row.id,out var incoming) && incoming==id));
                RoomLine(new Rect(727,y,284,24),CurrentSeasonName(id)+(self?" (You)":""),17,Color.white,self);
                string label=rank<0?"No seat":(id==onlineRoomHost?"Host    ":"")+"P"+(rank+1);
                RoomLine(new Rect(1018,y,172,24),label,16,rank<0?MenuPalette.Warning:MenuPalette.Muted,right:true);
            }
            if (host)
            {
                GUI.enabled=enabled && !nativeScenarioAwaiting;
                if (OnlineButton(new Rect(64,568,222,44),"Back to lobby",button++)) OnlineBack();
                GUI.enabled=enabled && !string.IsNullOrEmpty(OnlineInvitation);
                if (OnlineButton(new Rect(300,568,262,44),clock.Elapsed.TotalSeconds<onlineCopiedUntil?
                    "Invitation copied":"Copy invitation",button++))
                { OnlineCopyInvitation(); onlineCopiedUntil=clock.Elapsed.TotalSeconds+2; }
                GUI.enabled=enabled && !nativeScenarioAwaiting;
                if ((string)OnlineStatus?["networkPlan"]?["mode"]=="steam" &&
                    OnlineButton(new Rect(576,568,302,44),"Invite Steam friend",button++)) OpenSteamFriendInvite();
                GUI.enabled=enabled && !nativeScenarioAwaiting && assignments!=null && ((bool?)OnlineStatus?["canStartRace"]??false);
                if (OnlineButton(new Rect(900,568,316,44),"Resume season",button++)) LoadSeason();
            }
            else
            {
                if (OnlineButton(new Rect(64,568,222,44),"Leave room",button++))
                { onlineConfirmLeave=true; onlineSelection=0; }
                if (OnlineButton(new Rect(900,568,316,44),"Race settings",button++))
                { showSeasonSettings=true; onlineSelection=0; }
            }
            GUI.enabled=enabled;
            privateLobbyButtonCount=button;
            onlineTip=assignments==null?"Not enough unowned midfield AI cars. Extra drivers must leave before starting.":
                host?"Invite drivers or resume now. AI covers absent drivers until they return.":
                "Waiting for the host to resume. New drivers inherit available midfield AI cars.";
        }

        private void DrawSeasonBreak()
        {
            var message=seasonPrompt.Value;
            var state=GameStateManager.Instance;
            if (liveStopping || !onlineAttached || state==null || state.GameState!=GameState.Racing ||
                state.IsTransitioning || state.IndexInRaceScenario+1!=message.next)
            { seasonPrompt=null; return; }
            bool host=IsPrivateNativeHost;
            PrepareOnlineStyles();
            var matrix=GUI.matrix;
            int depth=GUI.depth;
            float scale=Mathf.Min(Screen.width/1280f,Screen.height/720f);
            try
            {
                GUI.depth=-150;
                GUI.matrix=Matrix4x4.TRS(new Vector3((Screen.width-1280*scale)/2,(Screen.height-720*scale)/2,0),
                    Quaternion.identity,new Vector3(scale,scale,1));
                var menu=seasonDecision;
                if (seasonPendingUntil>0 && clock.Elapsed.TotalSeconds>seasonPendingUntil)
                { seasonPendingUntil=0; seasonContinuing=false; seasonError="No reply from the server. Retry or continue."; }
                int pressed=-1;
                if (seasonPendingUntil==0 && seasonInputFrame!=Time.frameCount)
                {
                    seasonInputFrame=Time.frameCount;
                    if (Input.GetKeyDown(KeyCode.Escape) || Input.GetMouseButtonDown(1) || MenuPlayer?.GetButtonDown("UICancel")==true)
                        menu.Back();
                    else if (Input.GetKeyDown(KeyCode.LeftArrow) || MenuPlayer?.GetNegativeButtonDown("UIHorizontal")==true) menu.Move(-1);
                    else if (Input.GetKeyDown(KeyCode.RightArrow) || Input.GetKeyDown(KeyCode.Tab) ||
                        MenuPlayer?.GetButtonDown("UIHorizontal")==true) menu.Move(1);
                    else if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter) ||
                        MenuPlayer?.GetButtonDown("UISubmit")==true) pressed=menu.Selection;
                }
                OnlinePanel(new Rect(160,236,960,248));
                PanelTitle(new Rect(181,249,918,44),menu.Confirming ?
                    (host?"Quit without saving?":"Leave this room?") : "Online championship   ·   Race complete");
                string next=privateLobbyGuestScenario.IsQualifier(message.next)?"Qualifying":"Race";
                string detail=menu.Confirming ?
                    (host?"The room will close for everyone. Unsaved race results will be lost.":"The championship will continue without you.") :
                    "Next   "+next+" at "+SeasonTrack(privateLobbyGuestScenario,message.next);
                RoomLine(new Rect(180,300,920,40),detail,21,Color.white,true,center:true);
                string status=menu.Confirming ? (host?"Any previous save will stay unchanged.":"AI will cover your car until you return.") :
                    !host?"Waiting for the host to choose the next step…":
                    seasonPendingUntil>0?(seasonContinuing?"Continuing…":"Saving championship…"):
                    seasonError ?? "Saving closes the room. Resume with these cars under Load saved season.";
                RoomLine(new Rect(180,347,920,38),status,17,MenuPalette.Muted,center:true);
                if (seasonPendingUntil>0) return;
                float width=menu.Count==3?294:360;
                float left=640-(menu.Count*(width+16)-16)/2;
                for (int i=0;i<menu.Count;i++)
                {
                    string label=menu.Confirming && i==0?"Stay in room":!host?"Leave room":
                        menu.Confirming || i==2?"Quit without saving":i==0?"Continue to next race":"Save & exit";
                    if (GUI.Button(new Rect(left+i*(width+16),402,width,54),label,
                        menu.Selection==i?onlineSelectedStyle:onlineButtonStyle)) pressed=i;
                }
                var choice=menu.Choose(pressed);
                if (choice==SeasonChoice.None) return;
                if (choice==SeasonChoice.Leave)
                {
                    seasonPrompt=null;
                    OnlineLeaveRoom();
                    return;
                }
                message.action=choice==SeasonChoice.Save ? SeasonSave : SeasonContinue;
                seasonContinuing=message.action==SeasonContinue;
                seasonPendingUntil=clock.Elapsed.TotalSeconds+12;
                NetworkClient.Send(message);
            }
            finally { GUI.depth=depth; GUI.matrix=matrix; }
        }
    }
}
