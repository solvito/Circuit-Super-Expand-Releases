using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using CircuitSuperstars;
using CircuitSuperstars.ScenarioSetupUi;
using FireUI;
using FireUI.Localization;
using HarmonyLib;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public sealed partial class StandalonePlugin
    {
        private bool privateLobbyEditing, privateLobbyDirty;
        private int privateLobbyChecksum, privateLobbyButtonCount=4, privateLobbyDrawIndex, privateLobbyDirection;
        private int onlineDriverPage, guestEvent;
        private double privateLobbyNextPublish;
        private TrackAndRouteSelectionPanel[] privateLobbyPanels;
        private bool privateLobbyLargeField;
        private readonly List<string> privateLobbyTrackIds=new List<string>();
        private readonly List<int> privateLobbyPaths=new List<int>();
        private Vector2 privateLobbyTracksScroll,privateLobbySettingsScroll;
        private RaceScenario privateLobbyGuestScenario;
        private string privateLobbyRoom;
        private static readonly FieldInfo NativeDesignerLoading=AccessTools.Field(typeof(NormalRaceScenarioDesigner),"isLoading");
        private static readonly FieldInfo NativeTrackPanels=AccessTools.Field(typeof(NormalRaceScenarioDesigner),"trackAndRouteSelectionPanels");
        private static readonly FieldInfo NativeChoiceLabels=AccessTools.Field(typeof(FireUIChooser),"optionLabels");

        private void ResetPrivateLobbyEditor()
        {
            ResetSeasonMenu();
            difficultyDrag = null;
            preferenceTeam = -1;
            teamDraft=null;guestTeams=null;preparedTeams=null;teamMenuOpen=false;ActivateTeams(null);
            CloseDayMenu();roomDay=null;roomEnhancedPits=false;
            privateLobbyEditing=false;privateNativeDesignerVisible=false;privateLobbyPanels=null;
            privateLobbyTrackIds.Clear();privateLobbyPaths.Clear();privateLobbyGuestScenario=null;privateLobbyRoom=null;
            privateLobbyChecksum=0;privateLobbyDirty=true;privateLobbyViewSequence=0;
            onlineRoomHost=onlineRoomEvent=null;onlineRoomPublic=null;onlineDriverPage=guestEvent=0;
            privateLobbyTracksScroll=privateLobbySettingsScroll=Vector2.zero;
        }
        private void UpdatePrivateLobbyEditor()
        {
            if(context==null||!context.privateNativeSetup||!onlineAttached||onlineLifecycle.Closing)return;
            if(privateLobbyRoom!=liveConfiguration?.roomId)
            {ResetPrivateLobbyEditor();privateLobbyRoom=liveConfiguration?.roomId;}
            var state=GameStateManager.Instance;
            if(!IsPrivateNativeHost||!StablePrivateLiveRoom()||state==null||RaceManager.Instance!=null)return;
            try
            {
                privateLobbyEditing=true;
                if (seasonLoaded) return;
                if (pendingHostSeason!=null)
                {
                    if (roomAuthenticator==null || !roomAuthenticator.ClientRosterRegistered(ConnectedClient.FindLocalClient())) return;
                    var chosen=pendingHostSeason;
                    pendingHostSeason=null;
                    PreviewSavedSeason(chosen);
                    LoadSeason();
                    return;
                }
                if(privateNativeDesigner==null)
                {
                    if(!privateNativeDesignerVisible&&clock.Elapsed.TotalSeconds>=privateLobbyNextPublish)
                    {privateLobbyNextPublish=clock.Elapsed.TotalSeconds+2;OpenPrivateNativeDesigner();}
                    return;
                }
                if((bool)NativeDesignerLoading.GetValue(privateNativeDesigner)||privateNativeDesigner.presetChooser.NumChoices==0)return;
                var panels=(TrackAndRouteSelectionPanel[])NativeTrackPanels.GetValue(privateNativeDesigner);
                int gridCount=privateNativeDesigner.configuration.numRacersToPadTo;
                bool large=gridCount>12;
                if(privateLobbyPanels==null||panels==null||panels.Length!=privateNativeDesigner.configuration.numRaces||large!=privateLobbyLargeField)
                {
                    if(privateLobbyPanels!=null)
                    {
                        privateLobbyTrackIds.Clear();privateLobbyPaths.Clear();
                        foreach(var panel in privateLobbyPanels)
                        {privateLobbyTrackIds.Add(panel.Track?.name);privateLobbyPaths.Add(panel.PathIndex);}
                    }
                    var tracks=privateNativeDesigner.availableTracks;
                    if(large)
                    {
                        var runtime=Type.GetType("CircuitSuperExpand.RuntimeIntegration.CatalogueExperimentPlugin, CircuitSuperExpand.RuntimeIntegration",true);
                        tracks=(TrackDescriptor[])runtime.GetMethod("TracksForField").Invoke(null,new object[]{tracks,gridCount});
                    }
                    AccessTools.Method(typeof(NormalRaceScenarioDesigner),"CreateAndBindTrackChoosers").Invoke(privateNativeDesigner,null);
                    panels=(TrackAndRouteSelectionPanel[])NativeTrackPanels.GetValue(privateNativeDesigner);
                    for(int i=0;i<panels.Length;i++)
                    {
                        string track=i<privateLobbyTrackIds.Count?privateLobbyTrackIds[i]:context.privateTrackId;
                        int choice=Array.FindIndex(tracks,t=>t.name==track);
                        if(choice>=0)panels[i].SetAvailableTracks(TrackPathVisiblityContext.FreePlay,tracks,tracks[choice],
                            i<privateLobbyPaths.Count?privateLobbyPaths[i]:-1);
                    }
                    privateLobbyLargeField=large;
                    privateLobbyPanels=panels;privateLobbyDirty=true;
                }
                int checksum=privateNativeDesigner.configuration.Checksum();
                if(checksum!=privateLobbyChecksum){privateLobbyChecksum=checksum;privateLobbyDirty=true;}
                if(privateLobbyDirty&&!nativeScenarioAwaiting&&roomAuthenticator!=null
                    &&roomAuthenticator.ClientRosterRegistered(ConnectedClient.FindLocalClient())
                    &&clock.Elapsed.TotalSeconds>=privateLobbyNextPublish)
                {
                    RaceScenario scenario;
                    buildingTeamPreview=true;
                    try { scenario=privateNativeDesigner.CreateRaceScenario(); }
                    finally { buildingTeamPreview=false; }
                    PublishPrivateLobbyDraft(scenario);
                    privateLobbyDirty=false;privateLobbyNextPublish=clock.Elapsed.TotalSeconds+.4;
                }
            }
            catch(Exception error)
            {OnlineError=(error is TargetInvocationException?error.InnerException:error)?.Message;privateLobbyNextPublish=clock.Elapsed.TotalSeconds+2;}
        }
        private void StartPrivateLobbyRace()
        {
            if(!IsPrivateNativeHost||privateNativeDesigner==null||privateLobbyPanels==null||privateLobbyDirty||nativeScenarioAwaiting)
            {OnlineError="Wait for the lobby settings to finish updating before starting.";return;}
            try
            {
                var scenario=privateNativeDesigner.CreateRaceScenario();
                privateLobbyTrackIds.Clear();privateLobbyPaths.Clear();
                foreach(var panel in privateLobbyPanels){privateLobbyTrackIds.Add(panel.Track.name);privateLobbyPaths.Add(panel.PathIndex);}
                AccessTools.Method(typeof(NormalRaceScenarioDesigner),"SaveLatestPreset").Invoke(privateNativeDesigner,null);
                SubmitPrivateNativeScenario(scenario);
            }
            catch(Exception error){OnlineError=(error is TargetInvocationException?error.InnerException:error)?.Message;}
        }
        private string LobbyChoiceText(FireUIChooser chooser)
        {
            if(chooser==null||chooser.NumChoices==0)return "…";
            var labels=NativeChoiceLabels.GetValue(chooser) as LocText[];
            return labels!=null&&chooser.ChoiceIndex>=0&&chooser.ChoiceIndex<labels.Length?labels[chooser.ChoiceIndex].Localize():"…";
        }
        private void DrawLobbyChoice(Rect rect,string label,FireUIChooser chooser)
        {
            // Only the numbered event list has short labels. "Race length" is a setting.
            float labelWidth = onlineScrollPanel == 1 ? 84 : rect.width*.43f;
            float x=rect.x+labelWidth,w=rect.width-labelWidth;
            bool enabled=GUI.enabled;GUI.enabled=enabled&&chooser!=null&&chooser.NumChoices>0&&chooser.IsAvailableSelf;
            int index=privateLobbyDrawIndex++,delta=0;
            bool submit = onlineSubmit;
            if (OnlineButton(rect,"",index,compact:true,choice:true))
                delta = !submit && Event.current.mousePosition.x < x+26 ? -1 : 1;
            bool selected = GUI.enabled && index==onlineSelection;
            Color text = selected ? MenuPalette.Ink : Color.white;
            RoomLine(new Rect(rect.x+8,rect.y,labelWidth-10,34),label,17,text);
            RoomLine(new Rect(x+25,rect.y,w-50,34),LobbyChoiceText(chooser),17,text,center:true);
            if (selected)
            {
                if (chooser.loops || chooser.ChoiceIndex>0)
                    RoomLine(new Rect(x,rect.y,24,34),"‹",24,text,true,center:true);
                if (chooser.loops || chooser.ChoiceIndex+1<chooser.NumChoices)
                    RoomLine(new Rect(x+w-24,rect.y,24,34),"›",24,text,true,center:true);
            }
            if(index==onlineSelection&&privateLobbyDirection!=0){delta=privateLobbyDirection;privateLobbyDirection=0;}
            if(GUI.enabled&&delta!=0)
            {
                onlineSelection=index;
                int next=chooser.ChoiceIndex+delta;
                next=chooser.loops?(next+chooser.NumChoices)%chooser.NumChoices:Mathf.Clamp(next,0,chooser.NumChoices-1);
                chooser.OverrideChoice(next);privateLobbyDirty=true;
            }
            GUI.enabled=enabled;
        }
        private void DrawLobbyPresetAction(Rect rect,string label,string nativeMethod,FireUIButton button)
        {
            bool enabled=GUI.enabled;GUI.enabled=enabled&&button!=null&&button.IsAvailableSelf;
            if(OnlineButton(rect,label,privateLobbyDrawIndex++))
            {
                try
                {
                    object[] args={button,1,FireUIStackOperation.None()};
                    AccessTools.Method(typeof(NormalRaceScenarioDesigner),nativeMethod).Invoke(privateNativeDesigner,args);
                    privateLobbyDirty=true;
                }
                catch(Exception error){OnlineError=(error is TargetInvocationException?error.InnerException:error)?.Message;}
            }
            GUI.enabled=enabled;
        }
        private void DrawPrivateLobbySetup(bool host)
        {
            OnlinePanel(new Rect(354,200,400,350));OnlinePanel(new Rect(774,200,442,350));
            if(host || privateLobbyGuestScenario==null)
            {
                PanelTitle(new Rect(372,206,364,38),"Tracks & events");
                PanelTitle(new Rect(792,206,406,38),"Game settings");
            }
            bool enabled=GUI.enabled;
            if(host&&privateNativeDesigner!=null&&privateLobbyPanels!=null)
            {
                var d=privateNativeDesigner;
                DrawLobbyChoice(new Rect(374,252,360,34),"Races",d.numRacesChooser);
                onlineScrollPanel=1;
                privateLobbyTracksScroll=GUI.BeginScrollView(new Rect(372,295,366,237),privateLobbyTracksScroll,
                    new Rect(0,0,342,Mathf.Max(237,privateLobbyPanels.Length*84)));
                for(int i=0;i<privateLobbyPanels.Length;i++)
                {
                    var panel=privateLobbyPanels[i];
                    DrawLobbyChoice(new Rect(0,i*84,340,34),"Race "+(i+1),panel.trackChooser);
                    if(panel.pathChooser.NumChoices>1)DrawLobbyChoice(new Rect(0,i*84+37,340,34),"Route",panel.pathChooser);
                    else GUI.Label(new Rect(6,i*84+37,330,30),"Standard route",onlineMutedStyle);
                }
                GUI.EndScrollView();
                onlineScrollPanel=2;
                int height = MenuFocus.SettingsHeight(d.configuration.customAiDifficulty.isActive,
                    d.configuration.qualifierMode!=QualifierMode.NoQualifiers,d.standingsSlipStreamChooser!=null);
                privateLobbySettingsScroll=GUI.BeginScrollView(new Rect(792,252,410,280),privateLobbySettingsScroll,new Rect(0,0,386,height));
                int y=0;
                Action<string,FireUIChooser> choice=(name,c)=>{DrawLobbyChoice(new Rect(0,y,382,34),name,c);y+=40;};
                choice("Preset",d.presetChooser);choice("Grid incl. AI",d.numRacersToPadToChooser);
                choice("Car class",d.vehicleClassChooser);choice("AI difficulty",d.aiDifficultyTagChooser);
                if(d.configuration.customAiDifficulty.isActive)
                {
                    bool custom = privateLobbyPanels.Any(panel => IsExpansionTrack(panel.Track?.name));
                    DrawDifficultySlider(y,"AI minimum",d.minAiDifficultyChooser,custom);
                    y += MenuFocus.DifficultyRowHeight;
                    DrawDifficultySlider(y,"AI maximum",d.maxAiDifficultyChooser,custom);
                    y += MenuFocus.DifficultyRowHeight;
                }
                choice("Qualifying",d.qualifierModeChooser);
                if(d.configuration.qualifierMode!=QualifierMode.NoQualifiers)
                {choice("Quali type",d.qualifierDurationModeChooser);choice("Quali length",d.qualifierDurationChooser);choice("Quali ghosting",d.qualifierGhostingModeChooser);}
                choice("Race type",d.raceDurationModeChooser);choice("Race length",d.raceDurationChooser);
                choice("Ghosting",d.raceGhostingModeChooser);choice("Tyre wear",d.tireWearRateChooser);
                choice("Pit format",pitFormatChooser);
                choice("Fuel use",d.fuelConsumptionRateChooser);choice("Car damage",d.vehicleDamageMultiplierChooser);
                choice("Env. damage",d.environmentDamageMultiplierChooser);choice("Slipstream",d.geometricSlipStreamChooser);
                if(d.standingsSlipStreamChooser!=null)choice("Catchup",d.standingsSlipStreamChooser);
                DrawLobbyPresetAction(new Rect(0,y,382,34),"Save current preset","OnPlayerActivateOverwritePresetButton",d.overwritePresetButton);
                DrawLobbyPresetAction(new Rect(0,y+40,382,34),"Save new preset","OnPlayerActivateSaveAsNewPresetButton",d.saveAsNewPresetButton);
                GUI.EndScrollView();
            }
            else if(privateLobbyGuestScenario!=null)
            {
                var s=privateLobbyGuestScenario;
                var races=s.raceConfigurations;
                int step=0;
                if(races.Length>1)
                {
                    if(OnlineButton(new Rect(372,209,48,32),"‹",privateLobbyDrawIndex++,compact:true))step=-1;
                    if(OnlineButton(new Rect(689,209,48,32),"›",privateLobbyDrawIndex++,compact:true))step=1;
                }
                int selected=RaceSetupSummary.EventIndex(guestEvent,races.Length,step);
                if(selected!=guestEvent)
                    privateLobbyTracksScroll.y=MenuFocus.Reveal(privateLobbyTracksScroll.y,selected*76,(selected+1)*76,280);
                guestEvent=selected;
                if(s.customAiDifficulty.isActive && IsExpansionTrack(s.trackDescriptorIDs[selected]))
                    onlineTip = DifficultyTierHint;
                var race=races[selected];
                bool mixed=false;
                for(int i=1;i<races.Length;i++)
                    if(!races[0].wearCoefficients.Equals(races[i].wearCoefficients)){mixed=true;break;}
                PanelTitle(new Rect(424,206,261,38),"Event "+(selected+1)+" / "+races.Length);
                PanelTitle(new Rect(792,206,319,38),RaceSetupSummary.EventHeading(selected,mixed));
                bool? hasPitLane=null;
                privateLobbyTracksScroll=GUI.BeginScrollView(new Rect(372,252,366,280),privateLobbyTracksScroll,
                    new Rect(0,0,342,Mathf.Max(280,s.trackDescriptorIDs.Length*76)));
                for(int i=0;i<s.trackDescriptorIDs.Length;i++)
                {
                    var track=TrackDescriptors.All.FirstOrDefault(t=>t.name==s.trackDescriptorIDs[i]);
                    string name=track?.displayName?.Localize()??s.trackDescriptorIDs[i];
                    string eventName=races[i].eventName?.Localize()??"Race";
                    string route=track==null?"":track.namedPaths[s.trackPathIndices[i]].displayName.Localize();
                    if(i==selected && track!=null)hasPitLane=track.namedPaths[s.trackPathIndices[i]].hasPitLane;
                    RoomLine(new Rect(4,i*76,334,42),(i+1)+". "+name,19,i==selected?RoomAccent:Color.white,i==selected);
                    RoomLine(new Rect(4,i*76+42,334,32),eventName+" • "+route,17,MenuPalette.Muted);
                }
                GUI.EndScrollView();
                Func<TagPattern,string> tagNames=pattern=>pattern.requiredTags==null||pattern.requiredTags.Length==0?"Any":
                    string.Join(", ",pattern.requiredTags.Select(id=>TagDescriptors.All.FirstOrDefault(t=>t.name==id)?.displayName?.Localize()??id));
                const int lines = 13, pitch = 38, view = 280;
                int end = lines*pitch-view;
                if(OnlineButton(new Rect(1117,209,84,32),privateLobbySettingsScroll.y>=end?"Top":"More",
                    privateLobbyDrawIndex++,compact:true))
                    privateLobbySettingsScroll.y=privateLobbySettingsScroll.y>=end ? 0 : end;
                privateLobbySettingsScroll=GUI.BeginScrollView(new Rect(792,252,410,view),privateLobbySettingsScroll,
                    new Rect(0,0,386,lines*pitch));
                int line=0;
                void Setting(string label, string value)
                {
                    int y=line++*pitch;
                    RoomLine(new Rect(8,y,164,pitch),label,17,MenuPalette.Muted);
                    RoomLine(new Rect(176,y,202,pitch),value,17,Color.white,right:true);
                }
                Setting("Grid incl. AI",s.numRacersToPadTo+" / "+s.maximumRacerCount);
                Setting("Car class",s.aiCopiesHumanVehicleChoice?"Match player choice":tagNames(s.vehicleTagPattern));
                Setting("AI difficulty",s.customAiDifficulty.isActive?s.customAiDifficulty.minDifficulty.ToString("P0")+" – "+
                    s.customAiDifficulty.maxDifficulty.ToString("P0"):tagNames(s.aiTagPattern));
                Setting("Session",race.standingComparison==StandingComparisonType.BestLapTime?"Qualifying":"Race");
                Setting("Length",race.raceEndConditionConfig.parameter+" "+race.raceEndConditionConfig.type);
                Setting("Pit format",RaceSetupSummary.PitFormat(hasPitLane,roomEnhancedPits));
                Setting("Tyre wear",race.wearCoefficients.tireWear+"×");
                Setting("Fuel use",race.wearCoefficients.fuelUse+"×");
                Setting("Car damage",race.wearCoefficients.vehicleDamage+"×");
                Setting("Env. damage",race.wearCoefficients.environmentDamage+"×");
                Setting("Ghosting",race.proximityGhostingMode.ToString());
                Setting("Slipstream",race.geometricSlipStreamCoefficient.ToString());
                Setting("Catchup",race.standingsSlipStreamCoefficient.ToString());
                GUI.EndScrollView();
            }
            else GUI.Label(new Rect(374,260,360,95),host?"Loading native race settings…":"Waiting for the host's settings…",onlineMutedStyle);
            GUI.enabled=enabled;
        }

        private void DrawPrivateUnifiedLobby(string state,string role)
        {
            bool host=role=="host",enabled=GUI.enabled;
            if (seasonBoard!=null && (host ? seasonLoaded : guestSeasonNext>0 && !showSeasonSettings))
            { DrawSeasonLobby(host); return; }
            if (host && seasonPicker) { DrawSeasonPicker(); return; }
            if (!host && seasonBoard!=null)
                onlineTip="Season loaded. Return to Standings to see points and connected drivers.";
            var players=OnlineStatus?["players"] as Newtonsoft.Json.Linq.JArray??new Newtonsoft.Json.Linq.JArray();
            privateLobbyDrawIndex=0;
            var teams=host?teamDraft:guestTeams;
            RoomLine(new Rect(92,132,488,40),"Drivers   "+players.Count+" / 12"+
                (teams==null?"":"     ·     "+teams.count+" teams / "+(2*teams.count)+" cars"),18,Color.white);
            string timeLabel="Time of Day  ·  "+RaceSetupSummary.TimeOfDay(host?localDay:roomDay);
            string teamLabel=(host?"Team Options":"Team roster")+"  ·  "+RaceSetupSummary.Teams(teams,host || privateLobbyGuestScenario!=null);
            if(OnlineButton(new Rect(584,132,373,40),timeLabel,privateLobbyDrawIndex++,compact:true))OpenDayMenu(null,1);
            if(OnlineButton(new Rect(971,132,224,40),teamLabel,privateLobbyDrawIndex++,compact:true))OpenTeamSetup();
            OnlinePanel(new Rect(64,200,270,350));
            int driverPages=Mathf.Max(1,(players.Count+3)/4);
            onlineDriverPage=Mathf.Min(onlineDriverPage,driverPages-1);
            if (driverPages > 1)
            {
                RoomLine(new Rect(84,206,144,38),"DRIVERS",20,Color.white,true);
                FillOnline(new Rect(82,244,234,1.5f),MenuPalette.Rule);
            }
            else PanelTitle(new Rect(82,206,234,38),"Drivers");
            if(driverPages>1 && OnlineButton(new Rect(244,208,84,34),(onlineDriverPage+1)+" / "+driverPages+"   ›",
                privateLobbyDrawIndex++,compact:true))onlineDriverPage=(onlineDriverPage+1)%driverPages;
            var versions=OnlineStatus?["driverVersions"] as Newtonsoft.Json.Linq.JObject;
            if(GUI.enabled && Event.current.type==EventType.ScrollWheel && new Rect(64,200,270,285).Contains(Event.current.mousePosition))
            {
                onlineDriverPage=Mathf.Clamp(onlineDriverPage+(Event.current.delta.y>0?1:-1),0,driverPages-1);
                Event.current.Use();
            }
            GUI.BeginGroup(new Rect(78,253,242,232));
            for(int i=onlineDriverPage*4;i<Mathf.Min(players.Count,onlineDriverPage*4+4);i++)
            {
                string id=(string)players[i],name="Driver "+(i+1);
                bool self=false;
                foreach(var team in ConnectedClient.Registry.Values.SelectMany(c=>c.playerRacingTeamIDs))
                    if(PrivatePlayerId.Encode(team.value.front,team.value.back)==id
                        &&RacingTeamConfigurationManager.TryGetPlayingConfig(team,out var config))
                    {name=config.racerName.Localize();self=onlineAttached&&LocalPlayerManager.FindStateForRacingTeamID(team)!=null;break;}
                float y=(i%4)*58;
                bool owner=id==onlineRoomHost;

                RoomLine(new Rect(7,y+1,owner?174:227,27),name+(self?" (You)":""),18,Color.white,true);
                if(owner)RoomLine(new Rect(183,y+2,51,26),"HOST",14,RoomAccent,true,true);
                string version=(string)versions?[id];
                RoomLine(new Rect(7,y+26,227,26),version??"Checking…",16,MenuPalette.Muted);
            }
            if(players.Count==0)GUI.Label(new Rect(4,4,210,90),"Connecting to the room…",onlineMutedStyle);
            GUI.EndGroup();
            if(host)
            {
                GUI.enabled=enabled&&!string.IsNullOrEmpty(OnlineInvitation);
                if(OnlineButton(new Rect(84,492,230,38),clock.Elapsed.TotalSeconds<onlineCopiedUntil?"Invitation copied":"Copy invitation",privateLobbyDrawIndex++))
                {OnlineCopyInvitation();onlineCopiedUntil=clock.Elapsed.TotalSeconds+2;}
                GUI.enabled=enabled;
                // Keep settings focus stable while each slider change publishes a lobby draft.
                int inviteIndex=privateLobbyDrawIndex++;
                if(state=="ready"&&!privateLobbyDirty&&!nativeScenarioAwaiting&&
                    (string)(OnlineStatus?["networkPlan"] as Newtonsoft.Json.Linq.JObject)?["mode"]=="steam"&&
                    OnlineButton(new Rect(510,568,395,44),"Invite Steam friend",inviteIndex))
                    OpenSteamFriendInvite();
            }
            GUI.enabled=enabled&&!onlineConfirmLeave&&!onlineSteamInviteOpen;
            DrawPrivateLobbySetup(host);
            onlineScrollPanel=0;
            GUI.enabled=enabled;
            if(OnlineButton(new Rect(64,568,224,44),"Leave room",privateLobbyDrawIndex++))
            {onlineConfirmLeave=true;onlineSelection=0;}
            if (!host && seasonBoard!=null && OnlineButton(new Rect(934,568,282,44),"Standings",privateLobbyDrawIndex++))
            { showSeasonSettings=false; onlineSelection=0; }
            if(host)
            {
                GUI.enabled=enabled&&!privateLobbyDirty&&!nativeScenarioAwaiting&&privateLobbyPanels!=null&&teams?.StartIssue(players.Count)==null
                    &&((bool?)OnlineStatus?["canStartRace"]??false);
                if(OnlineButton(new Rect(934,568,282,44),newSeason?"Start season":"Start racing",privateLobbyDrawIndex++))OnlineStartRace();
                GUI.enabled=enabled&&!nativeScenarioAwaiting;
                if(OnlineButton(new Rect(300,568,197,44),"Seasons",privateLobbyDrawIndex++))BrowseSeasons();
                GUI.enabled=enabled;
            }
            privateLobbyButtonCount=Mathf.Max(1,privateLobbyDrawIndex);
            if(onlineSelection>=privateLobbyButtonCount)onlineSelection=0;
            if(host&&(state=="preparing"||state=="firewall"||state=="starting"||state=="waiting"))
                GUI.Label(new Rect(510,568,408,56),(string)OnlineStatus?["preparationDetail"]??"Connecting to the room…",onlineMutedStyle);
            else if(host&&(privateLobbyDirty||nativeScenarioAwaiting))
                GUI.Label(new Rect(510,568,408,56),"Updating lobby settings…",onlineMutedStyle);
            onlineTip = host ? teams?.StartIssue(players.Count) ?? onlineTip ??
                (onlineStops.AdjustsValue(onlineSelection) ? "Use left and right to change the selected setting." : OnlineNetworkNotice()) :
                onlineTip ?? "The host sets the race options. Choose your car when the host starts the race.";
        }
    }
}
