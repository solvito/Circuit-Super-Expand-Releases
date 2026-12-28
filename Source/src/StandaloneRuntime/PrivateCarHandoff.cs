using System;
using System.Collections.Generic;
using System.Linq;
using CircuitSuperstars;
using CircuitSuperstars.NetworkPhysics;
using CircuitSuperstars.TrackData;
using HarmonyLib;
using Mirror;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal enum HandoffStep : byte { Load, Sync, Visible, Countdown, Elapsed, Driving, Reset, Alias }

    internal struct CarHandoff : NetworkMessage
    {
        internal HandoffStep Step;
        internal uint Race, Car, Tick, Segment;
        internal int Round, RaceTicks;
        internal string Seat;
    }

    public sealed partial class StandalonePlugin
    {
        private sealed class Handoff
        {
            internal CarHandoff Grant;
            internal RacingTeamID Id;
            internal RacingTeamConfiguration Driver;
            internal bool Registered, Initialized, Ready, Finished;
            internal ServerRigidbody ControlledBody;
            internal float Started, Countdown = -1;
            internal CarHandoff Message(HandoffStep step)
            {
                var message = Grant;
                message.Step = step;
                return message;
            }
        }

        private Handoff localHandoff, configuringCar;
        private readonly Dictionary<NetworkConnection,Handoff> handoffs = new Dictionary<NetworkConnection,Handoff>();
        // The active race and its results are keyed by the existing car ID.
        // Keep the authenticated profile distinct from that temporary entry.
        private readonly Dictionary<RacingTeamID,RacingTeamID> driverProfiles = new Dictionary<RacingTeamID,RacingTeamID>();
        private string DriverIdentity(RacingTeamID seat) => TeamId(driverProfiles.TryGetValue(seat, out var profile) ? profile : seat);
        private static bool LoadingAssignedCar => instance != null && instance.roomAuthenticator?.LoadingRace == true &&
            instance.localHandoff != null && instance.privateLobbyGuestScenario != null && !IsPrivateLiveServer;

        private static void RegisterHandoffCodec()
        {
            Writer<CarHandoff>.write = (w,m) => {
                w.WriteByte((byte)m.Step); w.WriteUInt32(m.Race); w.WriteUInt32(m.Car);
                w.WriteUInt32(m.Tick); w.WriteUInt32(m.Segment); w.WriteInt32(m.Round);
                w.WriteInt32(m.RaceTicks); w.WriteString(m.Seat);
            };
            Reader<CarHandoff>.read = r => new CarHandoff {
                Step=(HandoffStep)r.ReadByte(), Race=r.ReadUInt32(), Car=r.ReadUInt32(),
                Tick=r.ReadUInt32(), Segment=r.ReadUInt32(), Round=r.ReadInt32(),
                RaceTicks=r.ReadInt32(), Seat=r.ReadString()
            };
        }

        private static void InstallHandoffClient(Harmony harmony)
        {
            harmony.Patch(AccessTools.DeclaredMethod(typeof(VehicleSelectWidget),"RefreshChooserAvailability"),
                postfix:new HarmonyMethod(typeof(StandalonePlugin),nameof(LockSeasonVehicle)));
            // Mirror normally sends Ready from OnClientConnect. A new racer
            // must load the current level before receiving the world spawn batch.
            harmony.Patch(AccessTools.Method(typeof(NetworkManager), nameof(NetworkManager.OnClientConnect)),
                prefix:new HarmonyMethod(typeof(StandalonePlugin),nameof(WaitForHandoffScene)));
            harmony.Patch(AccessTools.Method(typeof(CSNetworkManager), nameof(CSNetworkManager.OnClientSceneChanged)),
                postfix:new HarmonyMethod(typeof(StandalonePlugin),nameof(SpawnHandoffClient)));
            harmony.Patch(AccessTools.PropertyGetter(typeof(GameStateManager),nameof(GameStateManager.ChosenRaceScenario)),
                postfix:new HarmonyMethod(typeof(StandalonePlugin),nameof(HandoffScenario)));
            harmony.Patch(AccessTools.PropertyGetter(typeof(GameStateManager),nameof(GameStateManager.IndexInRaceScenario)),
                postfix:new HarmonyMethod(typeof(StandalonePlugin),nameof(HandoffRound)));
            harmony.Patch(AccessTools.PropertyGetter(typeof(LocalPlayerState),nameof(LocalPlayerState.RacingTeamID)),
                postfix:new HarmonyMethod(typeof(StandalonePlugin),nameof(HandoffSeat)));
        }

        private static bool WaitForHandoffScene() => instance?.roomAuthenticator?.LoadingRace != true;
        private static void SpawnHandoffClient()
        {
            if (LoadingAssignedCar && NetworkClient.ready && NetworkClient.localPlayer == null)
                NetworkClient.AddPlayer();
        }

        private static void HandoffScenario(ref RaceScenario __result)
        {
            if (LoadingAssignedCar && __result == null) __result = instance.privateLobbyGuestScenario;
        }
        private static void HandoffRound(ref int __result)
        {
            if (LoadingAssignedCar) __result = instance.localHandoff.Grant.Round;
        }
        private static void HandoffSeat(LocalPlayerState __instance, ref RacingTeamID __result)
        {
            // Native couch guests get a random ID on every login. Derive their
            // online identity from the cached primary profile and controller slot.
            if (context?.privateLive == true && context.privateNativeSetup && __instance.IsGuest && __instance.PlayerIndex > 0)
            {
                var primary=LocalPlayerManager.States[0].RacingTeamID.value;
                __result=new RacingTeamID(primary.front ^ (0x4353450000000000UL + (ulong)__instance.PlayerIndex), primary.back);
            }
            if (__instance.PlayerIndex == 0 && instance != null && instance.localHandoff != null &&
                context?.privateLive == true && ClientConnectionManager.Instance != null &&
                ClientConnectionManager.Instance.ConnectionState == ClientConnectionState.RemoteGame)
                __result = instance.localHandoff.Id;
        }

        private static bool RacingCar(Handoff h, out AutomobilePipeline car)
        {
            car = null;
            var race = RaceManager.Instance;
            return race && race.netId == h.Grant.Race && race.LocalStageId == RaceStageID.Racing &&
                race.RacerData != null && race.RacerData.RacerIDs.ContainsKey(h.Id) && !race.RacerData.IsFinished(h.Id) &&
                RacingTeamIDComponent.AutomobileRegistry.TryGetValue(h.Id, out car) && car && car.netId == h.Grant.Car;
        }

        private void UpdateHandoffServer(GameStateManager state)
        {
            if (StablePrivateLiveRoom())
            {
                // Restore profile IDs before the host can submit another championship.
                if (driverProfiles.Count > 0)
                {
                    foreach (var client in ConnectedClient.Registry.Values)
                        for (int i=0; i<client.NumPlayers; i++)
                        {
                            var seat=client.playerRacingTeamIDs[i];
                            if (!driverProfiles.TryGetValue(seat,out var profile) || profile == seat) continue;
                            if (RacingTeamConfigurationManager.TryGetPlayingConfig(seat,out var config))
                            {
                                RacingTeamConfigurationManager.ServerDropPlayingConfig(seat);
                                RacingTeamConfigurationManager.ServerAddPlayingConfig(profile,config);
                            }
                            client.playerRacingTeamIDs[i]=profile;
                        }
                    driverProfiles.Clear();
                }
                handoffs.Clear();
                return;
            }
            var race = RaceManager.Instance;
            if (handoffs.Count > 0)
                foreach (var pair in handoffs.ToArray())
                {
                    var conn=pair.Key;
                    var h=pair.Value;
                    if (!conn.isAuthenticated || !NetworkServer.connections.TryGetValue(conn.connectionId,out var live) ||
                        !ReferenceEquals(conn,live)) { handoffs.Remove(conn); continue; }
                    if (!race || race.netId!=h.Grant.Race || race.LocalStageId!=RaceStageID.Racing)
                    {
                        // Never carry a countdown into a different event.
                        if (h.Registered) SetDriverControl(conn,h,false);
                        handoffs.Remove(conn);
                        continue;
                    }
                    if (h.ControlledBody != null && h.ControlledBody.mostRecentClientTickNumber > h.Grant.Tick)
                    {
                        Logger.LogInfo("Handoff: received driver input for car "+h.Grant.Car+
                            " at physics tick "+h.ControlledBody.mostRecentClientTickNumber);
                        h.ControlledBody=null;
                        handoffs.Remove(conn);
                    }
                    if (h.Registered && !h.Initialized && conn.isReady)
                    {
                        var sync = h.Message(HandoffStep.Sync);
                        sync.Tick = PhysicsServer.Instance.LastSimulatedTickNumber;
                        sync.Segment = PrivateRaceSnapshots.ActiveSegment;
                        sync.RaceTicks = race.PhysicsTicksSinceRaceStart;
                        conn.Send(sync);
                        h.Initialized = true;
                    }
                }
            if (roomAuthenticator.WaitingDriverCount == 0 || liveStopping || state.IsTransitioning || state.InHandshakedTransition ||
                state.GameState != GameState.Racing || !race || race.LocalStageId != RaceStageID.Racing ||
                race.EndCondition == null || race.EndCondition.EstimateSecondsUntilEnd() < 35 ||
                !PhysicsServer.Instance || !PhysicsClient.Instance || serverPrivateLobbyView?.Started != true) return;

            foreach (var roster in roomAuthenticator.QueuedRosters().ToArray())
            {
                // Never split a local group across a running race and the next grid.
                if (roster.Count != 1) continue;
                bool returning = coveredDrivers.Keys.Any(id=>DriverIdentity(id)==roster.Primary);
                if (seasonRoster != null && !returning && (seasonRoster.Contains(roster.Primary) || seasonRoster.Count>=12)) continue;
                IEnumerable<RacingTeamID> pool = returning ? coveredDrivers.Keys.AsEnumerable() :
                    seasonRoster != null ? SeasonMidfield(race.standings) : race.standings.Reverse();
                var candidates = pool.Where(id => race.RacerData.RacerIDs.ContainsKey(id) &&
                    !race.RacerData.IsFinished(id) && !handoffs.Values.Any(h=>h.Id==id) &&
                    RacingTeamConfigurationManager.TryGetPlayingConfig(id,out var config) && config.isAITeam &&
                    RacingTeamIDComponent.AutomobileRegistry.TryGetValue(id,out var car) && car && car.IsFullyServerControlled);
                foreach (var seat in candidates)
                {
                    if (returning ? !coveredDrivers.ContainsKey(seat) || DriverIdentity(seat)!=roster.Primary :
                        coveredDrivers.ContainsKey(seat) || driverProfiles.ContainsKey(seat)) continue;
                    var h = new Handoff {
                        Id=seat, Started=Time.realtimeSinceStartup,
                        Grant=new CarHandoff { Race=race.netId, Car=RacingTeamIDComponent.AutomobileRegistry[seat].netId,
                            Seat=TeamId(seat), Round=state.IndexInRaceScenario }
                    };
                    roomAuthenticator.PromoteRacingDriver(roster,conn=>{
                        Logger.LogInfo("Handoff: reserved car "+h.Grant.Car+" at "+h.Started+", returning="+returning);
                        handoffs.Add(conn,h);
                        var view=serverPrivateLobbyView.Value;
                        view.Host=nativeScenarioOwner; view.Public=liveConfiguration.publicRoom;
                        conn.Send(view);
                        conn.Send(h.Message(HandoffStep.Load));
                        SendTeamStandings(conn);
                        privateLobbySentPeers.Add(conn);
                    });
                    break;
                }
            }
        }

        private bool RegisterRacingDriver(ConnectedClient client, AddPlayerRequest request)
        {
            var conn = client.connectionToClient;
            if (!handoffs.TryGetValue(conn,out var h))
            {
                // A returning driver can also reclaim an inherited ID at car selection.
                if (!StableCarSelection() || !driverProfiles.ContainsValue(request.playerTeamId)) return false;
                var seat = driverProfiles.First(p=>p.Value==request.playerTeamId).Key;
                if (!pendingGrid.Any(s=>s.ai==seat && s.incoming==TeamId(request.playerTeamId))) return false;
                conn.Send(new CarHandoff { Step=HandoffStep.Alias, Seat=TeamId(seat) });
                ConfigureSeat(client,request,seat);
                return true;
            }
            if (h.Registered || !RacingCar(h,out var car) || !car.IsFullyServerControlled ||
                ConnectedClient.TryFindClientAndPlayerIndexFor(h.Id,out _,out _)) return false;
            // The room authenticator has already checked the original seat and
            // proof. Bind the new input object without spawning another car.
            configuringCar=h;
            try { ConfigureSeat(client,request,h.Id); }
            finally { configuringCar=null; }
            var seated=RacingTeamConfigurationManager.GatherPlayingConfigsById()[h.Id];
            if (coveredDrivers.TryGetValue(h.Id,out var saved))
            {
                saved.cpiID=h.Driver.cpiID;
                saved.racerName=h.Driver.racerName;
                h.Driver=saved;
            }
            else
            {
                h.Driver.vehicleDescriptorID=seated.vehicleDescriptorID;
                h.Driver.vehicleLivery=seated.vehicleLivery;
                coveredDrivers[h.Id]=h.Driver;
                if (activeTeams!=null && teamSeats.TryGetValue(h.Id,out int seat))
                {
                    activeTeams.SetDriver(seat,"H"+TeamId(h.Id));
                    PublishTeamChanges();
                }
            }
            driverProfiles[h.Id]=request.playerTeamId;
            if (seasonRoster!=null)
            {
                seasonRoster.Add(TeamId(request.playerTeamId));
                seasonCars[h.Id]=h.Driver;
            }
            Logger.LogInfo("Handoff: registered car "+h.Grant.Car);
            h.Registered=true;
            GameStateNetworkData.Instance.TargetCompleteSceneTransitionHandshake(conn);
            return true;
        }

        private static void ConfigureSeat(ConnectedClient client,AddPlayerRequest request,RacingTeamID seat)
        {
            // Native ServerAddPlayer clears this flag before checking capacity.
            // This is an existing entry, so finish that same registration step.
            client.NetworkwaitingForPlayers=false;
            AccessTools.DeclaredMethod(typeof(ConnectedClient),"ServerConfigurePlayer").Invoke(client,
                new object[]{request,seat,GameStateManager.Instance.ChosenRaceScenario.vehicleTagPattern});
        }

        private void ReceiveDriverReady(NetworkConnection conn, CarHandoff message)
        {
            if (!conn.isAuthenticated || !conn.isReady || !handoffs.TryGetValue(conn,out var h) ||
                !h.Initialized || h.Finished || message.Race!=h.Grant.Race || message.Car!=h.Grant.Car ||
                !RacingCar(h,out var car) || !car.IsFullyServerControlled) return;
            float now=Time.realtimeSinceStartup;
            if (message.Step==HandoffStep.Visible && h.Countdown<0 && HandoffClock.CanStart(h.Started,now,true))
            {
                h.Countdown=now;
                Logger.LogInfo("Handoff: camera ready, countdown started at "+now);
                conn.Send(h.Message(HandoffStep.Countdown));
            }
            else if (message.Step==HandoffStep.Reset) h.Countdown=-1;
            else if (message.Step==HandoffStep.Elapsed && HandoffClock.Done(h.Countdown,now))
            {
                if (PitManager.Instance && PitManager.Instance.IsRacerInPitLane(h.Id)) return;
                SetDriverControl(conn,h,true);
            }
        }

        private void SetDriverControl(NetworkConnection conn,Handoff h,bool drive)
        {
            if (h.Finished || !ConnectedClient.TryFindClientAndPlayerIndexFor(h.Id,out var client,out _) ||
                !ReferenceEquals(client.connectionToClient,conn)) return;
            var manager=ConfigurationManager();
            if (manager==null || !PlayingConfigNetIds(manager).TryGetValue(h.Id,out var netId) ||
                !NetworkIdentity.spawned.TryGetValue(netId,out var identity) ||
                !identity.TryGetComponent<RacingTeamConfigurationComponent>(out var component)) return;
            if (drive)
            {
                if (!RacingCar(h,out var car)) return;
                // The original rigidbody cached its owner when the AI spawned.
                // Rebind the network wrapper only, preserving the live simulation.
                var bodies=AccessTools.FieldRefAccess<PhysicsServer,List<ServerRigidbody>>("serverRigidbodies")(PhysicsServer.Instance);
                int i=bodies.FindIndex(b=>b.netId==car.netId);
                if (i<0) return;
                var owner=new ServerRigidbody(car.netId,car);
                if (owner.connectedClient!=client) return;
                bodies[i]=owner;
                h.Grant.Tick=PhysicsServer.Instance.LastSimulatedTickNumber;
                h.ControlledBody=owner;
                RaceManager.Instance.RacerData.ConnectedPlayerInputIDs[h.Id]=h.Driver.cpiID;
                car.playerInput.NetworkcpiID=h.Driver.cpiID.value;
                car.playerInput.ServerInputOverride=null;
                car.aiInput.Networkmode=AutomobileAIInput.AIMode.None;
            }
            component.NetworkracingTeamConfiguration=h.Driver;
            coveredDrivers.Remove(h.Id);
            h.Finished=true;
            Logger.LogInfo("Handoff: driver assigned car "+h.Grant.Car+" at "+Time.realtimeSinceStartup+", live="+drive);
            conn.Send(h.Message(HandoffStep.Driving));
            if (activeTeams!=null) ApplyTeamKits();
        }

        private void ReceiveHandoff(CarHandoff message)
        {
            if (!context.privateNativeSetup || roomAuthenticator?.ClientAccepted!=true || NetworkServer.active) return;
            if (message.Step==HandoffStep.Load || message.Step==HandoffStep.Alias)
            {
                bool load=message.Step==HandoffStep.Load;
                if (load && (!roomAuthenticator.LoadingRace || privateLobbyGuestScenario==null || message.Round<0 ||
                    message.Round>=privateLobbyGuestScenario.raceConfigurations.Length || message.Car==0 || message.Race==0)) return;
                if (!PrivatePlayerId.TryDecode(message.Seat,out ulong front,out ulong back)) return;
                localHandoff=new Handoff { Grant=message, Id=new RacingTeamID(front,back),
                    Started=Time.realtimeSinceStartup, Finished=!load };
                roomAuthenticator.AssignedCarId=message.Seat;
                if (load) GameStateManager.Instance.FlowToRace(message.Round);
                return;
            }
            var h=localHandoff;
            if (h==null || h.Grant.Race!=message.Race || h.Grant.Car!=message.Car) return;
            if (message.Step==HandoffStep.Sync && !h.Initialized)
            {
                h.Grant=message;
                h.Registered=true;
            }
            if (message.Step==HandoffStep.Countdown && h.Ready && h.Countdown<0)
                h.Countdown=Time.realtimeSinceStartup;
            if (message.Step==HandoffStep.Driving)
            {
                h.Finished=true;
                roomAuthenticator.LoadingRace=false;
            }
        }

        private void UpdateHandoffClient()
        {
            var h=localHandoff;
            if (h==null) return;
            var state=GameStateManager.Instance;
            if (StablePrivateLiveRoom())
            {
                localHandoff=null;
                roomAuthenticator.AssignedCarId=null;
                roomAuthenticator.LoadingRace=false;
                return;
            }
            if (h.Finished || !h.Registered) return;
            var race=RaceManager.Instance;
            float now=Time.realtimeSinceStartup;
            var view=Singleton<ViewportManager>.Instance;
            if (!h.Initialized)
            {
                if (!race || race.netId!=h.Grant.Race || !state || state.IsTransitioning || state.InHandshakedTransition ||
                    !DynamicTrackData.IsInitialized || race.EndCondition==null || !PhysicsClient.Instance || !view ||
                    !view.raceUI || !NetworkClient.ready || !liveClientAdmitted ||
                    !RacingTeamIDComponent.AutomobileRegistry.TryGetValue(h.Id,out var car) || !car ||
                    !car.cachedRigidbody || car.netId!=h.Grant.Car || car.FindOwnerClient()!=ConnectedClient.FindLocalClient() ||
                    !race.RacerData.LapData.ContainsKey(h.Id)) return;
                if (race.LocalStageId != RaceStageID.WaitingForPreRace) return;
                // Recreate only the missed client-side startup steps. Never run
                // the grid flyover or restart the server clock for existing peers.
                ScoreCardDataSync.Instance.OnRaceStart();
                view.raceUI.EnsureGridCameraIsDisabled();
                race.EnableRacerViewport(h.Id,0f);
                PitManager.Instance.OnViewportsCreated();
                view.raceUI.StartScreenFade(0f,.5f);
                foreach (var entry in race.RacerData.RacerIDs)
                    if (entry.Value.TryGetComponent<AutomobilePipeline>(out var vehicle)) vehicle.EnableAutomobilePhysics();
                RacerAiManager.Instance.enabled=true;
                RespawnManagerClient.Instance.IsRacing=true;
                PenaltyManager.Instance.OnRaceBegin(race.RacerData,race.RacerHUDs);
                race.PhysicsTicksSinceRaceStart=h.Grant.RaceTicks;
                AccessTools.DeclaredMethod(typeof(RaceManager),"UserCode_RpcSetClientStageID")
                    .Invoke(race,new object[]{RaceStageID.Racing});
                AccessTools.DeclaredMethod(typeof(PhysicsClient),"UserCode_RpcSetIsPhysicsNetworked")
                    .Invoke(PhysicsClient.Instance,new object[]{true,h.Grant.Tick,PhysicsServerConfig.Instance.simulationDelaySeconds});
                PrivateRaceSnapshots.ResumeSegment(PhysicsClient.Instance,h.Grant.Segment,h.Grant.Car);
                roomAuthenticator.LoadingRace=false;
                h.Initialized=true;
                Logger.LogInfo("Handoff: live viewport initialized for car "+h.Grant.Car);
                return;
            }
            bool visible=RacingCar(h,out var assigned) && assigned.cachedRigidbody && view &&
                view.TryFindViewport(h.Id,out _) && !LoadingScreen.IsActive && !state.IsTransitioning &&
                !state.InHandshakedTransition && NetworkClient.ready && (Application.isFocused || context.privateHeadlessClient) &&
                now-PrivateRaceSnapshots.LastHandoffPose<1f;
            if (!visible)
            {
                if (h.Ready && NetworkClient.isConnected) NetworkClient.Send(h.Message(HandoffStep.Reset));
                h.Ready=false;
                h.Countdown=-1;
                return;
            }
            if (!h.Ready && HandoffClock.CanStart(h.Started,now,visible))
            {
                h.Ready=true;
                NetworkClient.Send(h.Message(HandoffStep.Visible));
            }
            if (HandoffClock.Done(h.Countdown,now) && now>=nextHandoffRequest)
            {
                nextHandoffRequest=now+.25f;
                NetworkClient.Send(h.Message(HandoffStep.Elapsed));
            }
        }

        private float nextHandoffRequest;
        private GUIStyle handoffText;
        private void DrawHandoff()
        {
            var h=localHandoff;
            if (h==null || h.Finished || !h.Initialized || !context.privateLive ||
                Event.current.type!=EventType.Repaint || !RacingCar(h,out _)) return;
            int seconds=HandoffClock.Remaining(h.Countdown,Time.realtimeSinceStartup);
            string label=h.Countdown<0 ? "AI driving  ·  Getting your car ready" :
                seconds>0 ? "Take control in "+seconds+(seconds==1 ? " second" : " seconds") :
                "AI driving  ·  Waiting for control";
            if (handoffText==null) handoffText=new GUIStyle(GUI.skin.label) {
                alignment=TextAnchor.MiddleCenter, fontStyle=FontStyle.Bold, richText=false };
            float scale=Mathf.Min(Screen.width/1280f,Screen.height/720f);
            handoffText.fontSize=Mathf.Max(13,Mathf.RoundToInt(24*scale));
            handoffText.normal.textColor=seconds<=3 && h.Countdown>=0 ? new Color(1f,.82f,.36f) : Color.white;
            var rect=new Rect(Screen.width*.5f-240*scale,Screen.height*.17f,480*scale,56*scale);
            GUI.DrawTexture(rect,Texture2D.whiteTexture,ScaleMode.StretchToFill,true,0,new Color(.05f,.05f,.12f,.94f),0,12*scale);
            GUI.Label(rect,label,handoffText);
        }
    }
}
