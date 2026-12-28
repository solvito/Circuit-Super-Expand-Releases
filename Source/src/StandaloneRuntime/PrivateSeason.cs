using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CircuitSuperstars;
using Mirror;
using static CircuitSuperExpand.StandaloneRuntime.SeasonResults;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public struct PrivateSeasonBreak : NetworkMessage
    {
        public long sequence;
        public int next;
        public byte action;
        public string digest;
    }

    public sealed partial class StandalonePlugin
    {
        private const byte SeasonReady = 1, SeasonContinue = 2, SeasonSave = 3, SeasonWritten = 4, SeasonFailed = 5;
        private HashSet<string> seasonRoster;
        private int heldSeasonEvent;
        private readonly Dictionary<RacingTeamID,RacingTeamConfiguration> seasonCars =
            new Dictionary<RacingTeamID,RacingTeamConfiguration>();

        private static void LockSeasonVehicle(VehicleSelectWidget __instance)
        {
            if (instance!=null && instance.seasonClient && instance.onlineAttached &&
                RaceScenarioState.Instance != null && RaceScenarioState.Instance.IndexInScenario>0 && __instance.vehicleChooser)
                __instance.vehicleChooser.IsAvailableSelf=false;
        }

        private void ConfirmSeasonCars()
        {
            if (seasonRoster==null) return;
            foreach (var entry in RacingTeamConfigurationManager.GatherPlayingConfigsById())
            {
                if (entry.Value.isAITeam) continue;
                if (seasonCars.TryGetValue(entry.Key,out var car)) RestoreSeasonCar(entry.Key,car);
                else seasonCars.Add(entry.Key,entry.Value);
            }
        }
        private PrivateSeasonBreak? seasonPrompt;
        private string SeasonDirectory => Path.Combine(context.profileDirectory,"online-seasons");
        private string SeasonTransfer => Path.Combine(context.privateSessionDirectory,"season.checkpoint");

        private static string ReadSeasonFile(string path)
        {
            NoLinks(path);
            if (new FileInfo(path).Length > SeasonCheckpoint.Limit)
                throw new InvalidDataException("Season file is too large.");
            return File.ReadAllText(path);
        }

        private static Dictionary<string,string> SeasonCircuits(RaceScenario scenario)
        {
            return scenario.trackDescriptorIDs.Distinct().Where(t => t.StartsWith("cse.",StringComparison.Ordinal))
                .ToDictionary(t => t,t => context.privateTrackCatalogue.Single(g => g.trackId == t).contentSha256);
        }

        private static void CheckSeasonRoutes(SeasonCheckpoint save, RaceScenario scenario)
        {
            if (ScenarioKey(scenario) != save.scenario || scenario.raceConfigurations.Length != save.total
                || !SeasonCheckpoint.OfferBreak(save.next-1,save.total,scenario.IsQualifier(save.next-1)))
                throw new InvalidDataException("Season schedule does not match the saved round.");
            var tracks = SeasonCircuits(scenario);
            if (save.circuits.Count != tracks.Count || tracks.Any(t => !save.circuits.TryGetValue(t.Key,out var hash) || hash != t.Value))
                throw new InvalidDataException("A season circuit has changed. Restore the saved circuit version to resume.");
        }

        private static RacingTeamID SeasonId(string key)
        {
            if (!PrivatePlayerId.TryDecode(key,out ulong front,out ulong back))
                throw new InvalidDataException("Invalid season driver ID.");
            return new RacingTeamID(front,back);
        }

        private static string[] Standings(RaceScenarioResult result)
            => result?.pointsByRacingTeamID?.Select(row=>TeamId(row.racingTeamID)).ToArray() ?? Array.Empty<string>();

        private RacingTeamID[] SeasonMidfield(IEnumerable<RacingTeamID> cars)
        {
            var eligible=cars.Where(id => !coveredDrivers.ContainsKey(id) && !driverProfiles.ContainsKey(id)
                && !seasonRoster.Contains(TeamId(id))).Select(TeamId);
            return SeasonCheckpoint.Midfield(Standings(RaceScenarioState.Instance.ScenarioResult),eligible).Select(SeasonId).ToArray();
        }

        private static RacingTeamConfigurationComponent SeasonComponent(RacingTeamID id)
        {
            var manager=ConfigurationManager();
            if (manager == null || !PlayingConfigNetIds(manager).TryGetValue(id,out uint netId) ||
                !NetworkIdentity.spawned.TryGetValue(netId,out var obj) || !obj ||
                !obj.TryGetComponent<RacingTeamConfigurationComponent>(out var component))
                throw new InvalidDataException("A season car is no longer on the grid.");
            return component;
        }

        private static void RestoreSeasonCar(RacingTeamID id, RacingTeamConfiguration saved)
        {
            var component=SeasonComponent(id);
            // Retain the newly admitted driver's name, credentials and input.
            var current=component.racingTeamConfiguration;
            current.vehicleDescriptorID=saved.vehicleDescriptorID;
            current.vehicleLivery=saved.vehicleLivery;
            component.NetworkracingTeamConfiguration=current;
        }

        private void AssignSeasonCar(RacingTeamID ai, RacingTeamID player, RacingTeamConfiguration config)
        {
            var state=RaceScenarioState.Instance;
            var copy=SeasonValue<RaceScenarioResult>(SeasonBytes(state.ScenarioResult));
            RemapSeasonResults(copy,id=>id==ai?player:id);
            RestoreSeasonCar(player,config);
            seasonCars[player]=config;
            state.SetResult(copy);
            seasonRoster.Add(TeamId(player));
        }

        private SeasonCheckpoint CaptureSeason()
        {
            var state = RaceScenarioState.Instance;
            var scenario = state.Scenario;
            var result = state.ScenarioResult;
            if (state.IndexInScenario + 1 != heldSeasonEvent || result.raceResults.Length != heldSeasonEvent
                || result.raceScenarioID != scenario.id) throw new InvalidDataException("Results are not final.");
            // A live takeover uses the AI's ID until the scene ends. Normalize
            // a detached copy so a new room always binds by permanent profile.
            var copy=SnapshotSeasonResults(result,id=>driverProfiles.TryGetValue(id,out var profile)?profile:id);
            var setup = RaceSetupEnvelope.Read(serverPrivateLobbyView.Value.Payload);
            if (setup.teamGrid != null)
                foreach (var pair in driverProfiles)
                    if (teamSeats.TryGetValue(pair.Key,out int seat)) setup.teamGrid.SetDriver(seat,"H"+TeamId(pair.Value));
            var save = new SeasonCheckpoint {
                version=1, scenario=ScenarioKey(scenario), owner=nativeScenarioOwner, next=heldSeasonEvent,
                total=scenario.raceConfigurations.Length, restarts=state.NumRestarted,
                setup=RaceSetupEnvelope.Pack(setup.nativeScenario,setup.teamGrid,setup.daylight,setup.enhancedPits,true),
                results=SeasonBytes(copy), scores=teamScores, circuits=SeasonCircuits(scenario), standings=Standings(copy),
                drivers=new Dictionary<string,string>(), driverCars=new Dictionary<string,byte[]>(),
                opponents=new Dictionary<string,byte[]>()
            };
            foreach (var entry in RacingTeamConfigurationManager.GatherPlayingConfigsById())
            {
                string id = DriverIdentity(entry.Key);
                // A regular tournament has no locked roster. Capture its actual
                // drivers, including absent players whose cars AI now controls.
                var driver=coveredDrivers.TryGetValue(entry.Key,out var original)?original:entry.Value;
                if (!driver.isAITeam)
                {
                    driver.cpiID=default;
                    save.drivers.Add(id,driver.racerName?.Localize() ?? "Driver");
                    save.driverCars.Add(id,SeasonBytes(driver));
                }
                else save.opponents.Add(id,SeasonBytes(driver));
            }
            save.CheckRoster(seasonRoster);
            return save;
        }

        private sealed class SeasonRestore
        {
            internal SeasonCheckpoint save;
            internal RaceScenarioResult result;
            internal Dictionary<RacingTeamID,RacingTeamConfiguration> cars = new Dictionary<RacingTeamID,RacingTeamConfiguration>();

            internal void Apply()
            {
                RacingTeamConfigurationManager.ServerDestroyPlayingAndPaddingAiConfigs();
                var state = RaceScenarioState.Instance;
                state.SetIndexInScenario(save.next);
                state.SetResult(result);
                state.SetRestarted(save.restarts);
                teamScores = save.scores;
                foreach (var entry in cars)
                {
                    if (!entry.Value.isAITeam || instance.seasonRoster.Contains(TeamId(entry.Key)))
                        instance.seasonCars[entry.Key]=entry.Value;
                    if (RacingTeamConfigurationManager.TryGetPlayingConfig(entry.Key,out _))
                        RestoreSeasonCar(entry.Key,entry.Value);
                    else
                    {
                        RacingTeamConfigurationManager.ServerAddPlayingConfig(entry.Key,entry.Value);
                        if (!entry.Value.isAITeam && !BeginDriverCover(GameStateManager.Instance,entry.Key))
                            throw new InvalidDataException("Could not reserve an absent driver's car.");
                    }
                }
            }
        }

        private SeasonRestore PrepareSeason(PrivateNativeScenarioProposal proposal, RaceScenario scenario, ChampionshipTeams teams, out bool season)
        {
            var setup = RaceSetupEnvelope.Read(proposal.Payload);
            season = setup.season;
            if (!season) return null;
            if (Enumerable.Range(0,scenario.raceConfigurations.Length).Count(i => !scenario.IsQualifier(i)) < 2)
                throw new InvalidOperationException("Choose at least two races for an online season.");
            if (setup.resume == null) return null;
            var save = SeasonCheckpoint.Decode(ReadSeasonFile(SeasonTransfer),setup.resume);
            CheckSeasonRoutes(save,scenario);
            var swaps=save.Assignments(PrivateLivePlayers());
            if (save.owner != proposal.Player || swaps==null)
                throw new InvalidOperationException("The original host and a free midfield AI seat for each new driver are required.");
            if (!save.setup.SequenceEqual(RaceSetupEnvelope.Pack(setup.nativeScenario,setup.teamGrid,setup.daylight,setup.enhancedPits,true)))
                throw new InvalidDataException("Saved settings changed during loading.");
            var restore = new SeasonRestore { save=save, result=SeasonValue<RaceScenarioResult>(save.results) };
            var result = restore.result;
            var ids = new HashSet<string>(save.drivers.Keys.Concat(save.opponents.Keys));
            if (result == null || result.raceScenarioID != scenario.id || result.raceResults?.Length != save.next
                || ids.Count > scenario.maximumRacerCount || ids.Count < scenario.numRacersToPadTo
                || result.raceResults.Any(r => r == null || r.racerResults == null || r.racerResults.Length > ids.Count ||
                    r.racerResults.Any(d => !ids.Contains(TeamId(d.racingTeamID))))
                || !Standings(result).SequenceEqual(save.standings) || result.previousPointsByRacingTeamID == null
                || result.previousPointsByRacingTeamID.Any(p => !ids.Contains(TeamId(p.racingTeamID))))
                throw new InvalidDataException("Season classification does not match the grid.");
            foreach (var car in save.driverCars.Concat(save.opponents))
            {
                var config = SeasonValue<RacingTeamConfiguration>(car.Value);
                var id=SeasonId(car.Key);
                if (config.isAITeam != save.opponents.ContainsKey(car.Key) || string.IsNullOrEmpty(config.vehicleDescriptorID)
                    || UnsupportedCars.Contains(config.vehicleDescriptorID)
                    || (config.isAITeam && string.IsNullOrEmpty(config.aiDescriptorID)))
                    throw new InvalidDataException("Saved driver or vehicle is unavailable.");
                if (swaps.TryGetValue(car.Key,out var incoming))
                {
                    if (teams!=null)
                    {
                        var descriptor=RacingTeamDescriptors.FindByRacingTeamId(id);
                        int seat=teams.Find("A"+descriptor.name);
                        if (seat<0) throw new InvalidDataException("Missing AI team seat.");
                        teams.SetDriver(seat,"H"+incoming);
                    }
                    id=SeasonId(incoming);
                }
                restore.cars.Add(id,config);
            }
            RemapSeasonResults(result,id=>swaps.TryGetValue(TeamId(id),out var player)?SeasonId(player):id);
            return restore;
        }

        private static void PrepareSeasonCodec()
        {
            Writer<PrivateSeasonBreak>.write = (w,m) => {
                w.WriteInt64(m.sequence); w.WriteInt32(m.next); w.WriteByte(m.action); w.WriteString(m.digest);
            };
            Reader<PrivateSeasonBreak>.read = r => new PrivateSeasonBreak {
                sequence=r.ReadInt64(), next=r.ReadInt32(), action=r.ReadByte(), digest=r.ReadString()
            };
        }

        private void BroadcastSeasonBreak(byte action)
        {
            var message = new PrivateSeasonBreak { sequence=nativeAcceptedSequence, next=heldSeasonEvent, action=action };
            foreach (var peer in NetworkServer.connections.Values)
                if (peer != null && peer.isAuthenticated)
                    TryPrivateRoomNotification("championship decision",()=>peer.Send(message));
        }

        private System.Collections.IEnumerator HoldChampionshipBreak()
        {
            var state = RaceScenarioState.Instance;
            // Both Start racing and Start season use this native flow. Only the
            // latter locks cars and seats before a host actually requests a save.
            if (liveStopping || context.privateLiveTest || serverPrivateLobbyView?.Started != true ||
                state?.Scenario == null || !SeasonCheckpoint.OfferBreak(state.IndexInScenario,
                    state.Scenario.raceConfigurations.Length,state.Scenario.IsQualifier(state.IndexInScenario))) yield break;
            heldSeasonEvent = state.IndexInScenario+1;
            Logger.LogInfo("Waiting for the host after championship event "+heldSeasonEvent+".");
            double notifyAt=0;
            while (heldSeasonEvent != 0 && !liveStopping)
            {
                // A client may still be switching UI or applying a team update
                // when results arrive. Repeat the same offer without a deadline.
                if (clock.Elapsed.TotalSeconds>=notifyAt)
                {
                    if (!NetworkServer.connections.Values.Any(peer=>roomAuthenticator.MatchesAdmittedPlayer(peer,nativeScenarioOwner)))
                    {
                        heldSeasonEvent=0;
                        RequestPrivateLiveStop("championship-host-left",true);
                        yield break;
                    }
                    BroadcastSeasonBreak(SeasonReady);
                    notifyAt=clock.Elapsed.TotalSeconds+2;
                }
                yield return null;
            }
        }

        private void ReceiveSeasonDecision(NetworkConnection peer, PrivateSeasonBreak message)
        {
            if (heldSeasonEvent == 0 || message.sequence != nativeAcceptedSequence || message.next != heldSeasonEvent
                || liveStopping || !roomAuthenticator.MatchesAdmittedPlayer(peer,nativeScenarioOwner)) return;
            if (message.action == SeasonContinue)
            {
                BroadcastSeasonBreak(SeasonContinue);
                heldSeasonEvent=0;
                return;
            }
            if (message.action != SeasonSave) return;
            try
            {
                string text = CaptureSeason().Encode();
                WriteAdmissionText(SeasonTransfer,text);
                message.digest = SeasonCheckpoint.Digest(text);
                message.action = SeasonWritten;
            }
            catch (Exception error)
            {
                Logger.LogWarning("Season checkpoint failed: "+error.Message);
                message.action = SeasonFailed;
                message.digest = null;
            }
            peer.Send(message);
        }

        private void ReceiveSeasonBreak(PrivateSeasonBreak message)
        {
            if (!onlineAttached || liveStopping || message.sequence != privateLobbyViewSequence ||
                message.next < 1 || message.next >= (privateLobbyGuestScenario?.raceConfigurations.Length ?? 0)) return;
            if (message.action == SeasonReady)
            {
                if (seasonPrompt?.next == message.next) return;
                seasonPrompt=message;
                seasonDecision=new SeasonDecision(IsPrivateNativeHost);
                seasonInputFrame=UnityEngine.Time.frameCount;
                seasonError=null;
                seasonContinuing=false;
                seasonPendingUntil=0;
                return;
            }
            if (message.action == SeasonContinue && seasonPrompt?.next == message.next)
            {
                seasonPrompt=null;
                return;
            }
            if (!IsPrivateNativeHost || seasonPrompt?.next != message.next || seasonPendingUntil == 0 || seasonContinuing) return;
            seasonPendingUntil=0;
            try
            {
                if (message.action != SeasonWritten || !PrivateRoomTicket.IsHex(message.digest,64))
                    throw new IOException("The server could not prepare a checkpoint.");
                string text = ReadSeasonFile(SeasonTransfer);
                var save = SeasonCheckpoint.Decode(text,message.digest);
                if (save.next != message.next || save.scenario != ScenarioKey(privateLobbyGuestScenario) || save.owner != onlineRoomHost)
                    throw new InvalidDataException("Unexpected checkpoint.");
                NoLinks(SeasonDirectory);
                Directory.CreateDirectory(SeasonDirectory);
                string path = Path.Combine(SeasonDirectory,save.scenario+".season");
                WriteAdmissionText(path,text);
                SeasonCheckpoint.Decode(ReadSeasonFile(path),message.digest);
            }
            catch (Exception error)
            {
                Logger.LogWarning("Season save failed: "+error.Message);
                seasonError="Save failed. The room is still open. Retry or continue racing.";
                return;
            }
            seasonPrompt=null;
            OnlineLeaveRoom();
        }
    }
}
