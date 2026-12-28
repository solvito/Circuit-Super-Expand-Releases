using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using BepInEx;
using CircuitSuperstars;
using HarmonyLib;
using Mirror;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public sealed partial class StandalonePlugin
    {
        private bool OnlineMenuVisible,OnlineBusy,onlineAttached,onlineLivePatches,onlineReturning;
        private string OnlineError,OnlineInvitation,onlineStatusFault;
        private JObject OnlineStatus;
        private JArray OnlineCircuits;
        private JObject onlineConnection;
        private Task<JObject> onlineTask;
        private string onlineOperation;
        private double onlineNextPoll;
        private string onlineQueuedOperation;
        private JObject onlineQueuedBody;
        private readonly PrivateOnlineLifecycle onlineLifecycle = new PrivateOnlineLifecycle();
        private int onlineTaskGeneration;
        private int onlineBrowserGeneration;
        private double onlineCloseRetryAt;
        private NetworkAuthenticator onlinePreviousAuthenticator;
        private sealed class OnlinePreparation { internal object Catalogue; }
        private const string ControllerRecoveryMessage = "Waiting for the last room to close. You can return to the main menu.";

        private void OpenOnlineMenu()
        {
            if(context==null||!context.privateOnlineMenu||!IsVerifiedPrivateRuntime)return;
            // The race setup object can be destroyed by a native scene exit,
            // without running our explicit designer Back/Submit callbacks.
            if(!onlineAttached && GameStateManager.Instance!=null
                && GameStateManager.Instance.GameState==GameState.FrontEndOffline)
                privateNativeDesignerVisible=false;
            if(!OnlineMenuVisible){onlinePage=OnlinePage.Home;onlineConfirmLeave=false;onlineSelection=0;
                string previousLanAddress = PlayerPrefs.GetInt("CSE.PrivateOnline.LanHost",0)==1
                    ? PlayerPrefs.GetString("CSE.PrivateOnline.PublicIpv4","") : "";
                onlineLanAddress=PlayerPrefs.GetString("CSE.PrivateOnline.LanAddress",previousLanAddress);
                hostOptions.BeginSession(context.steamExpand);
                ApplyLanDefault();
                onlineHostPort=PlayerPrefs.GetInt("CSE.PrivateOnline.UdpPort",39777).ToString();}
            OnlineMenuVisible=true;OnlineError=null;onlineNextPoll=0;
        }
        private void CloseOnlineMenu()
        {
            if(OnlineBusy)return;
            // The attached client's native state is the private room, not the
            // offline main menu. Hiding its only interactive view strands input.
            // Keep presenting it until the player confirms a clean room exit.
            if(OnlineRoomActive()||onlineAttached||onlineReturning)
            {
                onlineConfirmLeave=true;onlineSelection=0;
                onlineClearFocus=true;return;
            }
            OnlineMenuVisible=false;
            ReleaseOnlinePresentation();
        }
        private void OnlineHost(string trackId)
        {
            int port; IPAddress address;
            if(hostOptions.Steam)
            {
                OnlineError=null;
                QueueOnline("host",new JObject { ["trackId"]=trackId,["name"]=context.displayName,["networkMode"]=hostOptions.NetworkMode,
                    ["visibility"]=hostOptions.VisibilityMode });
                return;
            }
            if(!int.TryParse(onlineHostPort,out port)||port<1024||port>65535)
            { OnlineError="Choose a UDP port from 1024 to 65535.";return; }
            if(!IPAddress.TryParse(onlineLanAddress.Trim(),out address)
                || address.AddressFamily!=System.Net.Sockets.AddressFamily.InterNetwork)
            { OnlineError="Enter this PC's local IPv4 address before hosting.";return; }
            PlayerPrefs.SetString("CSE.PrivateOnline.LanAddress",address.ToString());
            PlayerPrefs.SetInt("CSE.PrivateOnline.UdpPort",port);PlayerPrefs.Save();
            OnlineError=null;QueueOnline("host",new JObject { ["trackId"]=trackId,["name"]=context.displayName,
                ["networkMode"]=hostOptions.NetworkMode,["publicAddress"]=address.ToString(),["port"]=port,
                ["visibility"]=hostOptions.VisibilityMode });
        }
        private void OnlineJoin(string code)
        { OnlineError=null;QueueOnline("join",new JObject { ["code"]=code,["name"]=context.displayName }); }
        private void OnlineStartRace()
        {
            OnlineError=null;
            if(context.privateNativeSetup){StartPrivateLobbyRace();return;}
            QueueOnline("start-race",new JObject());
        }
        private void OnlineLeaveRoom()
        {
            if(PrivateNativeDesignerVisible)TryPrivateRoomNotification("designer close",ClosePrivateNativeDesigner);
            TryPrivateRoomNotification("lobby cleanup",ResetPrivateLobbyEditor);
            BeginPrivateOnlineExit(true);
            if(onlineAttached)RequestPrivateLiveStop("player-left-room",true);
            else onlineLifecycle.MarkLocalDetached();
        }
        private void BeginPrivateOnlineExit(bool showMenu)
        {
            OnlineMenuVisible=showMenu;
            if(!onlineLifecycle.BeginExit(clock.Elapsed.TotalSeconds))return;
            pendingHostSeason=null;
            OnlineInvitation=null;onlineJoinCode="";onlineConfirmLeave=false;
            onlinePage=OnlinePage.Home;onlineBrowser.Reset();
            onlineSteamInviteOpen=false;
            onlineSteamFriends=null;
            onlineQueuedOperation=null;onlineQueuedBody=null;
            privateNativeDesignerVisible=false;
            if(privateNativeDesigner!=null)
                TryPrivateRoomNotification("designer cleanup",()=>RestorePrivateNativeDesignerTracks(privateNativeDesigner));
            TryPrivateRoomNotification("menu cleanup",ReleaseOnlinePresentation);
            OnlineStatus=new JObject { ["state"]="closing" };
            onlineCloseRetryAt=0;
            // Closing dominates queued starts/attachments, including an HTTP
            // status or attachment that was dispatched before native Quit.
            QueueOnline("close-room",new JObject());
        }
        private static void ObserveNativePrivateExit()
        {
            if(instance==null||!instance.onlineAttached||!instance.liveStarted||instance.liveStopping)return;
            try
            {
                instance.BeginPrivateOnlineExit(false);
                instance.RequestPrivateLiveStop("player-left-race",true);
            }
            catch(Exception error)
            {
                // This is an observer prefix: a controller/presentation failure
                // must never prevent the native Quit action from disconnecting.
                instance.Logger.LogError("Private room exit observation failed: "+error.GetType().Name);
            }
        }
        private void OnlineCopyInvitation()
        { if(!string.IsNullOrEmpty(OnlineInvitation))GUIUtility.systemCopyBuffer=OnlineInvitation;else QueueOnline("invitation",null); }

        private void QueueOnline(string operation,JObject body)
        {
            if(!onlineLifecycle.AllowOperation(operation))
            {
                if(onlineLifecycle.Recovering)OnlineError=ControllerRecoveryMessage;
                return;
            }
            if(onlineTask!=null)
            {
                if(body!=null){onlineQueuedOperation=operation;onlineQueuedBody=body;OnlineBusy=true;}
                return;
            }
            onlineOperation=operation;onlineTaskGeneration=onlineLifecycle.Generation;
            onlineBrowserGeneration=onlineBrowser.Generation;
            OnlineBusy=body!=null||onlineLifecycle.Closing;
            onlineTask=Task.Run(()=>{
                var result=OnlineRequest(operation,body);
                if(operation=="attachment")
                {
                    var catalogue=result["trackCatalogue"] as JArray;
                    var ids=catalogue==null ? new[]{(string)result["trackId"]} : catalogue.Select(item=>(string)item["trackId"]).ToArray();
                    result.AddAnnotation(new OnlinePreparation {
                        Catalogue=InvokeOnlineCatalogue("PrepareEmbeddedPrivateSession",(object)ids) });
                }
                return result;
            });
        }
        private JObject OnlineRequest(string operation,JObject body)
        {
            if(onlineConnection==null)
            {
                var path=context.privateMenuControlFile;NoLinks(path);
                if(!File.Exists(path))throw new InvalidOperationException("Online controls are starting. Please wait a moment.");
                if(new FileInfo(path).Length>4096)throw new InvalidOperationException("Invalid Online control connection.");
                var connection=JObject.Parse(File.ReadAllText(path));
                int port=(int?)connection["port"]??0;
                if(port<1024||port>65535||(int?)connection["pid"]!=Process.GetCurrentProcess().Id
                    ||!PrivateRoomTicket.IsHex((string)connection["token"],64))
                    throw new InvalidOperationException("Online controls do not belong to this game.");
                onlineConnection=connection;
            }
            var request=(HttpWebRequest)WebRequest.Create("http://127.0.0.1:"+(int)onlineConnection["port"]+"/"+operation);
            request.Proxy=null;request.AllowAutoRedirect=false;request.Timeout=5000;request.ReadWriteTimeout=5000;
            request.Headers.Add("X-CSE-Control",(string)onlineConnection["token"]);
            request.Method=body==null?"GET":"POST";
            if(body!=null)
            {
                byte[] bytes=Encoding.UTF8.GetBytes(body.ToString(Formatting.None));request.ContentType="application/json";request.ContentLength=bytes.Length;
                using(var stream=request.GetRequestStream())stream.Write(bytes,0,bytes.Length);
            }
            try
            {
                using(var response=request.GetResponse())using(var stream=response.GetResponseStream())using(var reader=new StreamReader(stream))
                    return JObject.Parse(reader.ReadToEnd());
            }
            catch(WebException error)
            {
                if(error.Response!=null)
                    using(var response=error.Response)using(var stream=response.GetResponseStream())using(var reader=new StreamReader(stream))
                    { var message=JObject.Parse(reader.ReadToEnd());throw new InvalidOperationException((string)message["error"]??"Online request was refused."); }
                throw new InvalidOperationException("The Online controller is unavailable. Leave the room and reopen Online.");
            }
        }
        private string pendingSteamJoin;
        private double nextSteamJoinCheck;

        // An accepted Steam invite never replaces an open dialog, active room or race.
        private bool CanOfferSteamJoin()
        {
            if (!context.steamExpand || onlineAttached || onlineReturning || OnlineBusy || OnlineRoomActive()
                || onlineLifecycle.Closing || onlineLifecycle.Recovering || editingRacerName || keyGridOpen
                || onlineConfirmLeave || onlineSteamInviteOpen || TeamOwnsMenuInput) return false;
            return OnlineMenuVisible ? onlinePage == OnlinePage.Home && ShouldDrawPrivateOnlineMenu()
                : GetRacerNameMenuPlayer() != null;
        }

        private void CheckSteamJoin()
        {
            if (onlineTask != null || clock.Elapsed.TotalSeconds < nextSteamJoinCheck) return;
            nextSteamJoinCheck = clock.Elapsed.TotalSeconds + 1.5;
            if (!CanOfferSteamJoin()) return;
            if (pendingSteamJoin == null)
            {
                QueueOnline("steam-join", null);
                return;
            }
            if (!OnlineMenuVisible) OpenOnlineMenu();
            if (!OnlineMenuVisible) return;
            hostOptions.Choose(OnlineHostOptions.Internet);
            OpenOnlinePage(OnlinePage.SteamInvite);
            onlineOpenedFrame = Time.frameCount;
            onlineReady = onlineSubmit = false;
        }

        private void UpdatePrivateOnlineMenu()
        {
            if(onlineLifecycle.ReleaseOfflineMenu(clock.Elapsed.TotalSeconds))
            {
                OnlineStatus=null;OnlineError=ControllerRecoveryMessage;
                onlineNextPoll=0;onlineCloseRetryAt=clock.Elapsed.TotalSeconds+2;
            }
            if(onlineTask!=null&&onlineTask.IsCompleted)
            {
                var task=onlineTask;var operation=onlineOperation;int generation=onlineTaskGeneration;
                onlineTask=null;onlineOperation=null;OnlineBusy=onlineQueuedBody!=null||onlineLifecycle.Closing;
                bool search=operation.StartsWith("rooms/",StringComparison.Ordinal);
                if(!onlineLifecycle.AcceptResponse(generation) || (search &&
                    (onlinePage!=OnlinePage.Rooms || onlineBrowserGeneration!=onlineBrowser.Generation)))
                {
                    // Observe faults without letting an obsolete request alter
                    // attachment/menu state or enqueue another old-room request.
                    if(task.IsFaulted){var ignored=task.Exception;}
                }
                else if(operation=="steam-join")
                {
                    // Optional idle check. A missing helper during startup must not block Online.
                    if (task.IsFaulted) { var ignored=task.Exception; onlineConnection=null; }
                    else
                    {
                        var code=(string)task.Result["steamInvite"];
                        if (code != null && System.Text.RegularExpressions.Regex.IsMatch(code,@"\ACSEST1:[1-9][0-9]{0,19}\z"))
                        { pendingSteamJoin=code; nextSteamJoinCheck=0; }
                    }
                }
                else if(search)
                {
                    if(task.IsFaulted)
                    {
                        onlineBrowserError=task.Exception.GetBaseException().Message;
                        onlineRooms=new JArray();
                        onlineBrowser.Receive(clock.Elapsed.TotalSeconds,hostOptions.Steam,false,0);
                        onlineConnection=null;
                    }
                    else ReceiveOnlineRooms(task.Result);
                }
                else if(task.IsFaulted)
                {
                    OnlineError=task.Exception.GetBaseException().Message;
                    if(operation=="status")onlineStatusFault=OnlineError;
                    // Status and Steam controls are not a heartbeat for the race.
                    // The verified room lease and native transport remain authoritative.
                    if(operation=="close-room")onlineCloseRetryAt=clock.Elapsed.TotalSeconds+2;
                    if(operation=="status"||operation=="close-room")onlineConnection=null;
                    if(operation=="attachment"&&!onlineAttached){BeginPrivateOnlineExit(true);onlineLifecycle.MarkLocalDetached();}
                    onlineNextPoll=clock.Elapsed.TotalSeconds+2;
                }
                else
                {
                    try
                    {
                        var result=task.Result;
                        if(operation=="status")
                        {
                            if(OnlineError==onlineStatusFault)OnlineError=null;
                            onlineStatusFault=null;
                            string state=(string)result["state"];
                            bool wasRecovering=onlineLifecycle.Recovering;
                            onlineLifecycle.ObserveControllerState(state);
                            if(wasRecovering&&!onlineLifecycle.Recovering)OnlineError=null;
                            bool newlyFailed=state=="failed" && (string)OnlineStatus?["state"]!="failed";
                            OnlineStatus=onlineLifecycle.Recovering ? null : result;
                            if(newlyFailed&&!string.IsNullOrEmpty((string)result["error"]))OnlineError=(string)result["error"];
                            string startResult=(string)result["startRequest"];
                            if(startResult!=null&&startResult.StartsWith("rejected",StringComparison.Ordinal))OnlineError=startResult;
                            if(PrivateOnlineLifecycle.IsTerminal(state)&&onlineAttached&&!liveStopping)
                                RequestPrivateLiveStop(state=="failed"?"private-room-failed":"private-room-closed",state!="failed");
                            if(onlineLifecycle.AllowOperation("attachment")&&!PrivateOnlineLifecycle.IsTerminal(state))
                            {
                                if((bool?)result["attachmentAvailable"]==true&&!onlineAttached)QueueOnline("attachment",null);
                                else if((bool?)result["invitationAvailable"]==true&&string.IsNullOrEmpty(OnlineInvitation))QueueOnline("invitation",null);
                            }
                        }
                        else if(operation=="circuits")
                        {
                            OnlineCircuits=(JArray)result["circuits"];
                            onlineVersion=(string)result["version"];
                            onlineLanAddresses=result["lanAddresses"]?.ToObject<string[]>()??new string[0];
                            ApplyLanDefault();
                        }
                        else if(operation=="host"||operation=="join"||operation=="join-public"||operation=="reconnect")
                        {
                            pendingHostSeason=operation=="host" && seasonPicker ? loadedSeason : null;
                            seasonPicker=false;
                            pendingSteamJoin=null;onlinePage=OnlinePage.Home;onlineSelection=0;
                            OnlineStatus=new JObject { ["state"]="preparing", ["role"]=operation=="host"?"host":"join",
                                ["visibility"]=operation=="host"?(hostOptions.VisibilityMode):
                                    operation=="join-public"?"public":null };
                            OnlineInvitation=null;onlineJoinCode="";
                        }
                        else if(operation=="steam-friends")onlineSteamFriends=(JArray)result["friends"];
                        else if(operation=="steam-invite")onlineSteamInvitePending=true;
                        else if(operation=="invitation")OnlineInvitation=(string)result["code"];
                        else if(operation=="attachment")AttachPrivateOnlineSession(result);
                        else if(operation=="close-room")onlineCloseRetryAt=0;
                        onlineNextPoll=clock.Elapsed.TotalSeconds+(operation=="host"||operation=="join"||operation=="join-public"||operation=="reconnect"?0:.5);
                    }
                    catch(Exception error)
                    {
                        OnlineError=error is TargetInvocationException&&error.InnerException!=null?error.InnerException.Message:error.Message;
                        if(operation=="attachment"&&!onlineAttached){BeginPrivateOnlineExit(true);onlineLifecycle.MarkLocalDetached();}
                    }
                }
            }
            if(onlineTask==null&&onlineQueuedBody!=null)
            {
                var operation=onlineQueuedOperation;var body=onlineQueuedBody;onlineQueuedBody=null;onlineQueuedOperation=null;
                QueueOnline(operation,body);
            }
            if(onlineTask==null&&(onlineLifecycle.Closing||onlineLifecycle.Recovering)&&onlineCloseRetryAt>0&&clock.Elapsed.TotalSeconds>=onlineCloseRetryAt)
            {onlineCloseRetryAt=0;QueueOnline("close-room",new JObject());}
            if(onlineTask==null && OnlineMenuVisible && onlinePage==OnlinePage.Rooms && OnlineCircuits!=null
                && !OnlineRoomActive() && !onlineAttached && !onlineLifecycle.Closing && !onlineLifecycle.Recovering)
            {
                var request=onlineBrowser.Request(clock.Elapsed.TotalSeconds,hostOptions.Steam);
                if(request!=null)QueueOnline(request,null);
            }
            if(context.steamExpand) CheckSteamJoin();
            if(onlineTask==null&&(OnlineMenuVisible||onlineAttached||onlineLifecycle.Closing||onlineLifecycle.Recovering)&&clock.Elapsed.TotalSeconds>=onlineNextPoll)
                QueueOnline(OnlineCircuits==null&&!onlineLifecycle.Closing&&!onlineLifecycle.Recovering?"circuits":"status",null);
            if(onlineLifecycle.Recovering)OnlineError=ControllerRecoveryMessage;
            OnlineBusy=!onlineLifecycle.Recovering&&(onlineLifecycle.Closing||onlineQueuedBody!=null||(onlineTask!=null
                &&onlineOperation!="status"&&onlineOperation!="circuits"&&onlineOperation!="invitation"&&onlineOperation!="attachment"&&onlineOperation!="steam-join"
                &&!onlineOperation.StartsWith("rooms/",StringComparison.Ordinal)));
            UpdatePrivateLobbyEditor();
        }

        private void AttachPrivateOnlineSession(JObject grant)
        {
            var state=GameStateManager.Instance;
            if(!onlineLifecycle.AllowOperation("attachment")||onlineAttached||!AppBoot.IsBootComplete||state==null||state.IsTransitioning||!state.IsGameStateValid
                ||state.GameState!=GameState.FrontEndOffline||GameFlowManager.GameFlow!=null||NetworkClient.active||NetworkServer.active)
                throw new InvalidOperationException("Return to the main menu before joining a private room.");
            string instanceRoot=Path.GetDirectoryName(Paths.GameRootPath);
            string standaloneRoot=context.instanceId=="main"?instanceRoot:Path.GetDirectoryName(Path.GetDirectoryName(instanceRoot));
            string session=(string)grant["sessionDirectory"],track=(string)grant["trackId"],hash=(string)grant["trackContentSha256"];
            if((int?)grant["schemaVersion"]!=1||(string)grant["instanceId"]!=context.instanceId
                ||(int?)grant["pid"]!=Process.GetCurrentProcess().Id||(string)grant["runId"]!=context.runId
                ||!Within(Path.Combine(standaloneRoot,"labs"),session)
                ||!PrivateRoomTicket.IsHex(Path.GetFileName(session),32)
                ||!Same(Path.GetDirectoryName(session),Path.Combine(standaloneRoot,"labs"))
                ||!System.Text.RegularExpressions.Regex.IsMatch(track??"",@"\Acse\.[a-z0-9][a-z0-9.-]{2,63}\z")
                ||!PrivateRoomTicket.IsHex(hash,64)||!PrivateRoomTicket.IsHex((string)grant["contentFingerprint"],64))
                throw new InvalidOperationException("Private room grant does not match this running game.");
            NoLinks(session);
            var record=JObject.Parse(File.ReadAllText(Path.Combine(session,"session.json")));
            var binding=record["embeddedClient"];
            if(binding==null||(string)binding["instanceId"]!=context.instanceId||(int?)binding["pid"]!=Process.GetCurrentProcess().Id
                ||(string)binding["runId"]!=context.runId||(string)record["trackId"]!=track||(string)record["trackContentSha256"]!=hash
                ||(string)record["contentFingerprint"]!=(string)grant["contentFingerprint"])
                throw new InvalidOperationException("Private room session binding is invalid.");
            string trackFile=Path.Combine(Paths.GameRootPath,"BepInEx","plugins","CircuitSuperExpand","tracks",track,"track.json");NoLinks(trackFile);
            bool nativeSetup=(bool?)grant["nativeSetup"]==true;
            var tracks=grant["trackCatalogue"]?.ToObject<PrivateTrackGrant[]>();
            if(nativeSetup!=((bool?)record["nativeSetup"]==true)||!JToken.DeepEquals(record["trackCatalogue"],grant["trackCatalogue"]))
                throw new InvalidOperationException("The tournament catalogue differs from its room grant.");
            context.privateSessionDirectory=session;context.privateTrackId=track;context.privateTrackContentSha256=hash;
            context.privateContentFingerprint=(string)grant["contentFingerprint"];context.privateInvitation=true;
            context.privateNativeSetup=nativeSetup;context.privateTrackCatalogue=tracks;
            nativeExceptions.BeginRoom();
            context.privateLive=true;context.privateLiveTest=false;context.privateHeadlessClient=false;
            onlineAttached=true;onlineReturning=false;
            liveIncomplete=false;liveSeries=null;liveCompletedRaces=liveReceipts=0;
            liveCompletionState="complete";
            try
            {
                liveConfiguration=RoomConfigurationReader(SessionFile(".json"))(null);
                if(liveConfiguration==null||liveConfiguration.roomId!=(string)grant["roomId"])throw new InvalidOperationException("The room configuration is not ready.");
                if(context.privateNativeSetup)ValidatePrivateTrackCatalogue(embedded:true);
                if(!onlineLivePatches)
                {
                    var patches=new Harmony("local.circuitsuperexpand.standalone.online-live");
                    try { InstallPrivateLivePatches(patches);onlineLivePatches=true; }
                    catch
                    {
                        FireUI.FireUIRootInputReceiver.IgnoreInputPredicates.Remove(IgnorePrivateLiveMenuInput);
                        patches.UnpatchSelf();
                        throw;
                    }
                }
                // The catalogue owns rollback inside Begin. Acquire it last, after
                // all other fallible setup, and release only via the normal stop.
                InvokeOnlineCatalogue("BeginEmbeddedPrivateSession",track,hash,grant.Annotation<OnlinePreparation>()?.Catalogue);
            }
            catch
            {
                if(liveConfiguration!=null&&liveConfiguration.roomId==(string)grant["roomId"])
                {
                    liveStopSucceeded=false;liveStopReason="private-room-attachment-failed";
                    liveCompletedRaces=0;liveStatusRetries=livePitWriteFailures=0;
                    TryPrivateRoomNotification("failed attachment receipt",WritePrivateLiveStoppedReceipt);
                }
                ClearPrivateOnlineGrant();
                throw;
            }
            liveStarted=liveReadyPublished=liveClientAdmitted=liveIdentityPublished=false;
            liveStopping=liveStopInitiated=liveStoppedReceiptWritten=false;liveStopSucceeded=true;liveStopReason=null;
            liveRaceAdvanced=liveTestReady=false;
            liveStartRequest=null;
            liveStartRequested=false;liveNextStatus=0;liveStatusRetries=livePitWriteFailures=0;
            liveLaunchAt=clock.Elapsed.TotalSeconds;readyAt=-1;recorded=false;
            OnlineError=null;
            TryPrivateRoomNotification("attachment receipt",()=>WriteAdmissionFile(Path.Combine(evidence,"online-attachment.json"),
                new {status="attached",context.instanceId,context.runId,trackId=track,contentSha256=hash,sessionDirectory=session,pid=Process.GetCurrentProcess().Id}));
        }
        private static object InvokeOnlineCatalogue(string method,params object[] args)
        {
            var type=Type.GetType("CircuitSuperExpand.RuntimeIntegration.CatalogueExperimentPlugin, CircuitSuperExpand.RuntimeIntegration",true);
            var target=type.GetMethod(method,BindingFlags.Public|BindingFlags.Static);
            if(target==null)throw new MissingMethodException("Installed circuit runtime lacks in-game Online support.");
            return target.Invoke(null,args);
        }
        private void ClearPrivateOnlineGrant()
        {
            localHandoff=null;
            onlineAttached=false;onlineReturning=false;context.privateLive=false;
            context.privateNativeSetup=false;context.privateTrackCatalogue=null;
            context.privateTrackId=context.privateTrackContentSha256=context.privateSessionDirectory=context.privateContentFingerprint=null;
            context.privateInvitation=false;liveConfiguration=null;OnlineInvitation=null;
        }
        private void CompletePrivateOnlineStop()
        {
            if(!onlineReturning)
            {
                if(!liveStopSucceeded)OnlineError=liveStopReason;
                GameFlowManager.ForceEndGameFlow();
                onlineReturning=true;
            }
            var state=GameStateManager.Instance;
            if(state==null||state.IsTransitioning||!state.IsGameStateValid||state.GameState!=GameState.FrontEndOffline
                ||GameFlowManager.GameFlow!=null||NetworkClient.active||NetworkServer.active||RaceManager.Instance!=null)return;
            try {InvokeOnlineCatalogue("EndEmbeddedPrivateSession");}
            catch(TargetInvocationException error)
            {if(clock.Elapsed.TotalSeconds-liveStopAt<15)return;OnlineError=error.InnerException?.Message??error.Message;return;}
            if(roomAuthenticator!=null)
            {
                var manager=NetworkManager.singleton;
                if(manager!=null&&manager.authenticator==roomAuthenticator)manager.authenticator=onlinePreviousAuthenticator;
                UnityEngine.Object.Destroy(roomAuthenticator);roomAuthenticator=null;
            }
            onlinePreviousAuthenticator=null;
            TryPrivateRoomNotification("lobby cleanup",ResetPrivateLobbyEditor);
            TryPrivateRoomNotification("menu cleanup",ReleaseOnlinePresentation);
            ClearPrivateOnlineGrant();recorded=true;
            privateNativeDesignerVisible=false;onlineConfirmLeave=false;onlinePage=OnlinePage.Home;onlineSelection=0;
            onlineLifecycle.MarkLocalDetached();
            onlineNextPoll=0;
        }
    }
}
