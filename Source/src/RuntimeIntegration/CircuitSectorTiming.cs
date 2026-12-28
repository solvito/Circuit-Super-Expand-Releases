using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CircuitSuperExpand.AI;
using CircuitSuperExpand.TrackFormat;
using CircuitSuperstars;
using CircuitSuperstars.TrackData;
using UnityEngine.SceneManagement;
using HarmonyLib;
using Mirror;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // Scene owned, shared by Practice, Free Play and the authoritative Online server.
    internal sealed partial class CircuitSectorTiming : MonoBehaviour
    {
        private sealed class Driver
        {
            internal string Key, Owner, Name, Vehicle;
            internal int Lap;
            internal float Start;
            internal SectorLapClock Clock;
            internal int CompletedLap;
            internal double LastSeconds;
            internal double[] LastSectors;
            internal bool LastInvalid;
            internal bool IsAi;
            internal bool NeedsPresentation, PendingRecord;
            internal Task<SectorTimingRecord> Import;
            internal readonly SectorTimingComparison Comparison = new SectorTimingComparison();
        }
        private static readonly Dictionary<int, CircuitSectorTiming> Scenes = new Dictionary<int, CircuitSectorTiming>();
        private static readonly Dictionary<string, SectorTimingStore> Stores = new Dictionary<string, SectorTimingStore>();
        private static NetworkConnection clientConnection;
        private static CircuitSectorTiming active;
        private SectorRecordBook book = new SectorRecordBook();
        private readonly Dictionary<RacingTeamID, Driver> drivers = new Dictionary<RacingTeamID, Driver>();
        private readonly Dictionary<string, RacingTeamID> teamsByOwner = new Dictionary<string, RacingTeamID>(StringComparer.Ordinal);
        private readonly List<Driver> driverOrder = new List<Driver>(24);
        private readonly SectorTimingSync sync = new SectorTimingSync();
        private readonly HashSet<NetworkConnection> ready = new HashSet<NetworkConnection>();
        private string track, revision, handling, setup, telemetryRoot;
        private string layout;
        private SectorTimingStore store;
        private bool loaded, persistenceFailed, dirty;
        private float refreshBaseline;
        private float nextWarning;
        private RaceManager boundRace;
        private float lastRaceClock = float.MinValue;
        internal string CircuitName { get; private set; }
        private float[] gateLevel;
        private GameObject[] alignedGates;

        // Native Segment2D gates are instantiated from XZ data after the track
        // builder runs. Center each native trigger on the same road it times.
        // Leave ids, widths, crossing direction and event handling untouched.
        private static void PositionGates()
        {
            var gates=DynamicTrackData.Checkpoints;
            if (gates==null || gates.Length==0 || gates[0]==null ||
                !Scenes.TryGetValue(gates[0].gameObject.scene.handle,out var owner) ||
                owner==null || owner.gateLevel==null) return;
            if (gates.Length!=owner.gateLevel.Length)
                throw new InvalidOperationException("Unexpected native checkpoint count on the graded road.");
            int adjusted=0;
            for(int i=0;i<gates.Length;i++)
            {
                var gate=gates[i].gameObject;
                if(owner.alignedGates[i]==gate) continue;
                // Collider.bounds can still refer to the prefab origin before the
                // first physics step. Resolve the actual centre from local space.
                var box=gate.GetComponentsInChildren<BoxCollider>(true).FirstOrDefault(c=>c.isTrigger);
                float level=owner.gateLevel[i];
                float target=owner.transform.position.y+level+.75f;
                float centre=box ? box.transform.TransformPoint(box.center).y : gate.transform.position.y;
                gate.transform.position+=Vector3.up*(target-centre);
                owner.alignedGates[i]=gate;
                adjusted++;
            }
            if(adjusted>0)
            {
                Physics.SyncTransforms();
                for(int i=0;i<gates.Length;i++)
                {
                    var box=gates[i].gameObject.GetComponentsInChildren<BoxCollider>(true).FirstOrDefault(c=>c.isTrigger);
                    if (!box || !box.enabled || !box.gameObject.activeInHierarchy) continue;
                    float level=owner.transform.position.y + owner.gateLevel[i];
                    if (box.bounds.min.y>level || box.bounds.max.y<level+1f)
                        throw new InvalidOperationException("Checkpoint "+i+" misses the graded surface.");
                }
                FeatureLog.Source.LogInfo("Positioned "+adjusted+" native checkpoints at local road height.");
            }
        }

        internal void Configure(TrackFormat.TrackData data, string circuitId, string circuitName)
        {
            track = circuitId; CircuitName = circuitName;
            var road=TrackFormat.RoadElevation.Create(data);
            if (road!=null)
            {
                gateLevel=new float[data.checkpoints.Length];
                alignedGates=new GameObject[gateLevel.Length];
                for(int i=0;i<gateLevel.Length;i++)
                    gateLevel[i]=road.Height(data.centreline[data.checkpoints[i].pointIndex]);
            }
            layout = TrackLayoutIdentity.Compute(data);
            revision = TrackLayoutIdentity.LearningRevision(track, null, layout);
        }

        private int originalPath = -1;
        private float finish;

        // Native path selection resolves reverse routes, the finish and pit availability.
        // Run on both the simulation and presentation copies before cars are created.
        private static void OriginalReady(int pathIndex)
        {
            PositionGates();
            var game = GameStateManager.Instance;
            if (WindowsTestGuard.VerifiedStandaloneProvider == null || game == null ||
                !OriginalRaceGrid.Supports(game.ActiveTrackDescriptorID, pathIndex)) return;
            GameObject root = null;
            try
            {
                string id = game.ActiveTrackDescriptorID;
                var line = DynamicTrackData.Checkpoints[0];
                var scene = line.gameObject.scene;
                if (Scenes.TryGetValue(scene.handle, out var previous))
                {
                    if (previous.originalPath < 0) return;
                    if (previous.track == id && previous.originalPath == pathIndex && previous.finish == line.TimeOnProgressPath) return;
                    previous.gameObject.SetActive(false);
                    Destroy(previous.gameObject);
                }
                root = new GameObject("CSE original race features");
                root.SetActive(false);
                SceneManager.MoveGameObjectToScene(root, scene);
                var timing = root.AddComponent<CircuitSectorTiming>();
                timing.track = timing.CircuitName = id;
                timing.originalPath = pathIndex;
                timing.finish = line.TimeOnProgressPath;
                timing.revision = "original-v1:" + id + ":" + pathIndex.ToString(System.Globalization.CultureInfo.InvariantCulture);
                foreach (var descriptor in TrackDescriptors.All)
                    if (descriptor != null && descriptor.name == id)
                    {
                        if (descriptor.namedPaths[pathIndex].hasPitLane)
                            AttachPitFeatures(root, OriginalRaceGrid.NetworkSession, PrivateTrackCapability.PhysicsOnly);
                        break;
                    }
                root.SetActive(true);
                FeatureLog.Source.LogInfo("Original timing ready " + timing.revision + " finish=" + timing.finish +
                    " pit service=" + (root.GetComponent<PackagePitServiceArea>() != null));
            }
            catch (Exception error)
            {
                if (root != null) { root.SetActive(false); Destroy(root); }
                Debug.LogWarning("Original circuit timing and pit setup failed: " + error);
            }
        }

        internal static void AttachPitFeatures(GameObject root, bool online, bool physicsOnly)
        {
            root.AddComponent<PackagePitServiceArea>().Online = online;
            if (!physicsOnly) root.AddComponent<PackagePitBoxHighlight>();
        }

        internal static void Install(Harmony harmony)
        {
            harmony.Patch(AccessTools.DeclaredMethod(typeof(DynamicTrackData), nameof(DynamicTrackData.Initialize)),
                postfix: new HarmonyMethod(typeof(CircuitSectorTiming), nameof(OriginalReady)));
            Writer<TimingMessage>.write = Write;
            Reader<TimingMessage>.read = Read;
            Application.quitting -= FlushStores;
            Application.quitting += FlushStores;
            harmony.Patch(AccessTools.DeclaredMethod(typeof(RacerProgressManager), "UpdateProgress"),
                postfix: new HarmonyMethod(typeof(CircuitSectorTiming), nameof(Progress)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(RacerProgressManager), "ServerOnCheckpointPassed"),
                postfix: new HarmonyMethod(typeof(CircuitSectorTiming), nameof(Checkpoint)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(RacerProgressManager), "ServerOnLapCompleteInternal"),
                prefix: new HarmonyMethod(typeof(CircuitSectorTiming), nameof(CompleteLap)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(RespawnManagerServer), "RespawnVehicle"),
                prefix: new HarmonyMethod(typeof(CircuitSectorTiming), nameof(Recovery)));
            harmony.CreateClassProcessor(typeof(SectorTimingHud.ViewportPatch)).Patch();
        }

        private void OnEnable()
        {
            if (track == null) return;
            Scenes[gameObject.scene.handle] = this; active = this;
            try { Initialize(); }
            catch (Exception error) { Debug.LogWarning("Circuit timing initialization deferred: " + error.Message); }
        }
        private void OnDisable()
        {
            foreach (var driver in drivers.Values) RetainPending(driver);
            if (dirty && !persistenceFailed) { store.Save(book); dirty = false; }
            Scenes.Remove(gameObject.scene.handle);
            if (active == this) active = null;
        }
        internal static CircuitSectorTiming For(Rigidbody car) => car != null && Scenes.TryGetValue(car.gameObject.scene.handle, out var owner) ? owner : null;
        internal SectorTimingComparison View(RacingTeamID team)
        {
            if (!drivers.TryGetValue(team, out var driver)) return null;
            driver.Comparison.RefreshLatest(book);
            return driver.Comparison;
        }

        private bool Initialize()
        {
            if (store != null) return true;
            if (WindowsTestGuard.VerifiedStandaloneProvider == null || GameStateManager.Instance == null) return false;
            var context = JObject.Parse(File.ReadAllText(Environment.GetEnvironmentVariable("CSE_STANDALONE_CONTEXT")));
            string profile = (string)context["profileDirectory"];
            handling = (string)context["handlingSha256"] ?? "vanilla";
            setup = HumanDrivingTelemetry.SetupKey(GameStateManager.Instance.ActiveRaceConfiguration.Value);
            telemetryRoot = Path.Combine(Directory.GetParent(profile).Parent.FullName, "human-telemetry");
            string path = Path.Combine(profile, "circuit-sector-records-v1.json");
            if (!Stores.TryGetValue(path, out store)) Stores[path] = store = new SectorTimingStore(path);
            book = store.Book; loaded = store.Loaded;
            return true;
        }

        private void Update()
        {
            try
            {
                if (!Initialize()) return;
                if (NetworkClient.active && NetworkClient.connection != null && clientConnection != NetworkClient.connection)
                {
                    NetworkClient.RegisterHandler<TimingMessage>(Receive, true);
                    clientConnection = NetworkClient.connection;
                }
                if (!NetworkClient.active) clientConnection = null;
                if (!persistenceFailed && !loaded && store.Loading.IsCompleted)
                {
                    // Bound main-thread integration even for a large saved history.
                    loaded = store.LoadNext(64);
                    foreach (var driver in drivers.Values) driver.Comparison.RefreshReferences(book);
                }
                if (!persistenceFailed && store.Check() is Exception writeError)
                    Debug.LogWarning("Sector archive save deferred: " + writeError.Message);
                foreach (var driver in drivers.Values)
                    if (driver.Import != null && driver.Import.IsCompleted)
                    {
                        try { if (book.Retain(driver.Import.GetAwaiter().GetResult())) dirty = true; }
                        catch (Exception error) { Debug.LogWarning("Previous sector reference could not be imported: " + error.Message); }
                        driver.Import = null;
                        driver.Comparison.RefreshReferences(book);
                    }
                var race = RaceManager.Instance;
                if (race != null) BindRace(race);
                bool server = NetworkServer.active && race != null;
                bool broadcast = server && !NetworkClient.isLocalClient && ReadyToBroadcast(Time.unscaledTime);
                int periodic = broadcast ? sync.Due(Time.unscaledTime, driverOrder.Count) : -1;
                for (int i = 0; server && i < driverOrder.Count; i++)
                {
                    var driver = driverOrder[i];
                    if (driver.NeedsPresentation)
                    {
                        bool newLap = driver.Comparison.Frame == null || driver.Comparison.Frame.Lap != driver.Lap;
                        Present(driver, race);
                        RetainPending(driver);
                        driver.Comparison.RefreshReferences(book, newLap);
                        if (broadcast) Send(driver, race);
                        driver.NeedsPresentation = false;
                    }
                    else if (periodic == i && driver.Comparison.Frame != null)
                    {
                        driver.Comparison.Frame.Elapsed = Math.Max(0, race.TimeSinceRaceStart - driver.Start);
                        Send(driver, race);
                    }
                }
                if (dirty && loaded && !persistenceFailed) { store.Save(book); dirty = false; }
            }
            catch (Exception error)
            {
                // A damaged archive must never be replaced by a partial history.
                // Transport or presentation failures do not disable persistence.
                if (!loaded && store != null && (store.Loading.IsFaulted && !store.RetryLoad()
                    || store.Book.AtCapacity && error is InvalidDataException))
                {
                    persistenceFailed = true;
                    book.FinishRestore();
                    loaded = true;
                }
                if (Time.unscaledTime >= nextWarning)
                {
                    nextWarning = Time.unscaledTime + 5f;
                    Debug.LogWarning("Circuit sector timing update deferred: " + error.Message);
                }
            }
        }

        private void OnGUI()
        {
            if (Application.isBatchMode || (!persistenceFailed && !book.AtCapacity)) return;
            GUI.Box(new Rect(8, Screen.height - 40, Screen.width - 16, 32), persistenceFailed
                ? "Sector history unavailable. Original file preserved. New times are session only."
                : "Sector history full. Existing records can still improve. New entries cannot be saved.");
        }

        private bool ReadyToBroadcast(float now)
        {
            int count = 0;
            bool changed = false;
            foreach (var peer in NetworkServer.connections.Values)
            {
                if (peer == null || !peer.isReady) continue;
                count++;
                if (!ready.Contains(peer)) changed = true;
            }
            if (changed || count != ready.Count)
            {
                ready.Clear();
                foreach (var peer in NetworkServer.connections.Values)
                    if (peer != null && peer.isReady) ready.Add(peer);
                sync.InvalidateRecords();
                // A client can become ready just before its scene owns the HUD.
                refreshBaseline = now + 2f;
            }
            else if (count != 0 && now >= refreshBaseline)
            {
                sync.InvalidateRecords();
                refreshBaseline = now + 30f;
            }
            return count != 0;
        }

        private void OnApplicationQuit()
        {
            try
            {
                foreach (var driver in drivers.Values) RetainPending(driver);
                if (dirty && !persistenceFailed) { store.Save(book); dirty = false; }
                store?.Flush();
            }
            catch (Exception error) { Debug.LogWarning("Circuit sector record save failed: " + error.Message); }
        }

        private static void FlushStores()
        {
            foreach (var archive in Stores.Values)
                try { archive.Flush(); }
                catch (Exception error) { Debug.LogWarning("Sector archive flush failed: " + error.Message); }
        }

        private static bool Current(out CircuitSectorTiming owner, out RaceManager race)
        {
            owner = active; race = RaceManager.Instance;
            return owner != null && race != null && race.RacerData != null && GameStateManager.Instance != null
                && GameStateManager.Instance.ActiveTrackDescriptorID == owner.track
                && (race.LocalStageId == RaceStageID.Racing || race.LocalStageId == RaceStageID.RaceFinalizing)
                && owner.store != null && owner.BindRace(race);
        }

        private bool BindRace(RaceManager race)
        {
            float now = race.TimeSinceRaceStart;
            if (boundRace != race || now < lastRaceClock - .5f)
            {
                foreach (var driver in drivers.Values) RetainPending(driver);
                drivers.Clear(); driverOrder.Clear(); teamsByOwner.Clear();
                sync.Reset(); ready.Clear(); boundRace = race;
            }
            lastRaceClock = now;
            return true;
        }

        private Driver DriverFor(RacingTeamID team)
        {
            if (drivers.TryGetValue(team, out var driver)) return driver;
            if (!RacingTeamConfigurationManager.TryGetPlayingConfig(team, out var config)) return null;
            string key = HumanReferenceArchive.Identity(track, GameStateManager.Instance.ActiveTrackPathIndex, config.vehicleDescriptorID,
                "sectors-v1:" + revision, handling, setup);
            string name = config.racerName?.Localize() ?? "Player";
            driver = new Driver { Owner = team.value.ToString(), Key = key,
                Name = name.Substring(0, Math.Min(128, name.Length)),
                Vehicle = config.vehicleDescriptorID, IsAi = config.isAITeam };
            drivers.Add(team, driver);
            driverOrder.Add(driver);
            teamsByOwner[driver.Owner] = team;
            if (originalPath < 0 && LocalPlayerManager.FindStateForRacingTeamID(team) != null)
            {
                string car = driver.Vehicle, owner = driver.Owner, playerName = driver.Name;
                string root = telemetryRoot, trackId = track, currentLayout = layout, currentHandling = handling, currentSetup = setup;
                int path = GameStateManager.Instance.ActiveTrackPathIndex;
                driver.Import = Task.Run(() => SectorTelemetryReference.Read(root, trackId, path, car, currentLayout, currentHandling, currentSetup, key, owner, playerName));
            }
            return driver;
        }

        private static void Checkpoint(RacerProgressManager __instance, AutomobilePipeline automobile)
        {
            if (!NetworkServer.active || automobile == null || !Current(out var owner, out var race)) return;
            var team = automobile.cachedRacingTeamIDComponent.RacingTeamId;
            int index = __instance.racingTeamIds.IndexOf(team);
            if (index < 0 || __instance.lastCheckpoints[index] != 0 || !race.RacerData.LapData.TryGetValue(team, out var lap)
                || lap.lapTimeStart == TimeFormat.InvalidTime) return;
            var driver = owner.DriverFor(team);
            if (driver == null || driver.Clock != null && driver.Lap == lap.currentLapNumber && driver.Start == lap.lapTimeStart) return;
            driver.Clock = new SectorLapClock(); driver.Lap = lap.currentLapNumber; driver.Start = lap.lapTimeStart;
            driver.NeedsPresentation = true;
        }

        private static void Progress(RacerProgressManager __instance)
        {
            if (!NetworkServer.active || !Current(out var owner, out var race)) return;
            for (int i = 0; i < __instance.racingTeamIds.Count; i++)
            {
                var team = __instance.racingTeamIds[i];
                if (!owner.drivers.TryGetValue(team, out var driver) || driver.Clock == null || race.RacerData.IsFinished(team)) continue;
                double elapsed = Math.Max(0, race.TimeSinceRaceStart - driver.Start);
                double first = driver.Clock.Splits[0], second = driver.Clock.Splits[1]; bool invalid = driver.Clock.Invalid;
                double progress = __instance.timesOnProgressPath[i].clampedTime;
                if (owner.originalPath >= 0) progress = driver.Clock.FromFinish(progress, owner.finish);
                driver.Clock.Observe(progress, elapsed);
                if (PitManager.Instance != null && PitManager.Instance.IsRacerInPitLane(team)) driver.Clock.Invalidate();
                if (!driver.IsAi && RacingTeamIDComponent.AutomobileRegistry.TryGetValue(team, out var car) && car != null
                    && (car.playerInput.usePIDAISteer || car.playerInput.usePIDAIThrottle || car.playerInput.ServerInputOverride.HasValue)) driver.Clock.Invalidate();
                if (first != driver.Clock.Splits[0] || second != driver.Clock.Splits[1] || invalid != driver.Clock.Invalid) driver.NeedsPresentation = true;
            }
        }

        private static void CompleteLap(RaceManager raceManager, RacingTeamIDComponent racingTeamIDComponent, float intraTickTimeAdjustment)
        {
            if (!NetworkServer.active || !Current(out var owner, out var race)) return;
            var team = racingTeamIDComponent.RacingTeamId;
            if (!owner.drivers.TryGetValue(team, out var driver) || driver.Clock == null) return;
            double raw = race.TimeSinceRaceStart + intraTickTimeAdjustment - driver.Start;
            double penalty = race.RacerData.LapTimePenalties[team];
            driver.CompletedLap = driver.Lap; driver.LastSeconds = raw + penalty;
            driver.LastSectors = driver.Clock.Complete(raw);
            driver.LastInvalid = penalty > 0 || driver.LastSectors == null;
            if (driver.LastInvalid) driver.LastSectors = null;
            driver.PendingRecord = !driver.LastInvalid;
            driver.NeedsPresentation = true;
            driver.Clock = null;
        }

        private static void Recovery(AutomobilePipeline __3)
        {
            if (__3 == null || !NetworkServer.active || !Current(out var owner, out _)) return;
            if (owner.drivers.TryGetValue(__3.cachedRacingTeamIDComponent.RacingTeamId, out var driver))
            { driver.Clock?.Invalidate(); driver.NeedsPresentation = true; }
        }

        private void RetainPending(Driver driver)
        {
            if (!driver.PendingRecord) return;
            driver.PendingRecord = false;
            if (book.Retain(new SectorTimingRecord { Key = driver.Key, Owner = driver.Owner, Name = driver.Name,
                Seconds = driver.LastSeconds, Sectors = driver.LastSectors, Source = "native-server" })) dirty = true;
        }

        private void Present(Driver driver, RaceManager race)
        {
            var frame = new SectorTimingFrame { Key = driver.Key, Owner = driver.Owner, Lap = driver.Lap,
                Start = driver.Start,
                Elapsed = Math.Max(0, race.TimeSinceRaceStart - driver.Start), Splits = driver.Clock == null ? new double[2] : (double[])driver.Clock.Splits.Clone(),
                Invalid = driver.Clock == null || driver.Clock.Invalid, CompletedLap = driver.CompletedLap,
                LastSeconds = driver.LastSeconds, LastSectors = driver.LastSectors, LastInvalid = driver.LastInvalid };
            driver.Comparison.Observe(frame, book, race.RacerData.OverallBestLapTime.Value);
        }

        private void Send(Driver driver, RaceManager race)
        {
            var packet = new Packet { Track = track, Revision = revision, Race = race.netId,
                Frame = driver.Comparison.Frame, Records = sync.Changed(book, driver.Key, driver.Owner) };
            NetworkServer.SendToAll(new TimingMessage { Data = packet }, 0, true);
        }

        private static void Receive(TimingMessage message)
        {
            if (NetworkServer.active || !Current(out var owner, out var race)) return;
            var packet = message.Data;
            if (packet == null || packet.Track != owner.track || packet.Revision != owner.revision || packet.Race != race.netId
                || packet.Frame == null || packet.Records == null || packet.Records.Length > SectorRecordBook.MaximumShared) return;
            if (string.IsNullOrEmpty(packet.Frame.Owner) || !ValidFrame(packet.Frame)) return;
            if (!owner.teamsByOwner.TryGetValue(packet.Frame.Owner, out var team))
            {
                foreach (var id in race.RacerData.RacingTeamIDs) owner.teamsByOwner[id.value.ToString()] = id;
                if (!owner.teamsByOwner.TryGetValue(packet.Frame.Owner, out team)) return;
            }
            var driver = owner.DriverFor(team);
            var f = packet.Frame;
            if (driver == null || driver.Key != f.Key) return;
            bool newLap = driver.Comparison.Frame == null || driver.Comparison.Frame.Lap != f.Lap;
            driver.Comparison.Observe(f, owner.book, race.RacerData.OverallBestLapTime.Value);
            foreach (var record in packet.Records)
                if (record != null && record.Key == driver.Key && owner.book.Retain(record)) owner.dirty = true;
            driver.Comparison.RefreshReferences(owner.book, newLap);
        }
    }
}
