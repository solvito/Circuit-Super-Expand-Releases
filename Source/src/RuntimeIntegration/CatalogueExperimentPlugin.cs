using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using BepInEx;
using BepInEx.Configuration;
using CircuitSuperstars;
using CircuitSuperstars.ScenarioSetupUi;
using CircuitSuperExpand.TrackFormat;
using FireUI.Localization;
using HarmonyLib;
using Mirror;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // Offline Practice experiments and a separate, launch-selected private-room
    // capability use package geometry inside the installed Dirt Oval scene.
    [BepInPlugin(PluginId, "Circuit Super Expand Catalogue Experiment", RuntimeBuild.Version)]
    [BepInDependency(WindowsTestGuard.PluginId)]
    public sealed partial class CatalogueExperimentPlugin : BaseUnityPlugin
    {
        public const string PluginId = "local.circuitsuperexpand.catalogueexperiment";
        public const string AliasId = "cse.catalogue-test.dirt-oval-original-geometry";
        private const string SourceId = "dirt-oval-track";
        private static readonly Type LocalConnectionType = typeof(NetworkServer).Assembly.GetType("Mirror.LocalConnectionToClient", false);
        private static CatalogueExperimentPlugin instance;
        private ConfigEntry<bool> enabledExperiment;
        private ConfigEntry<bool> enabledPackage;
        private ConfigEntry<string> packageId;
        private ConfigEntry<bool> allInstalledPackages;
        private ConfigEntry<bool> oneLapProofRace;
        private ConfigEntry<bool> showDevelopmentCircuits;
        private readonly ProofProgressObserver progressObserver = new ProofProgressObserver();
        private ValidatedTrackPackage package;
        private readonly Dictionary<string, ValidatedTrackPackage> packages = new Dictionary<string, ValidatedTrackPackage>(StringComparer.Ordinal);
        // Published once after startup. The attachment worker never reads mutable
        // package models, Unity objects or the live session's alias dictionaries.
        private static volatile Dictionary<string, TrackValidation> initialValidations;
        private sealed class RoomPreparation
        {
            internal Dictionary<string, ValidatedTrackPackage> Pending =
                new Dictionary<string, ValidatedTrackPackage>(StringComparer.Ordinal);
        }
        private ProofSceneGeometry constructed;
        private int constructedSceneHandle;
        private Harmony harmony;
        private FieldInfo allField;
        private FieldInfo visibleField;
        private TrackDescriptor alias;
        private TrackDescriptor constructedDescriptor;
        private readonly Dictionary<string, TrackDescriptor> aliases = new Dictionary<string, TrackDescriptor>(StringComparer.Ordinal);
        private readonly Dictionary<TrackDescriptor, Sprite> selectionPreviews = new Dictionary<TrackDescriptor, Sprite>();
        private readonly List<UnityEngine.Object> previewAssets = new List<UnityEngine.Object>();
        private readonly SelectionPreviewInsetState selectionInsetStates = new SelectionPreviewInsetState();
        private readonly Dictionary<TrackScreenshotDisplayConnector, float> selectionScreens =
            new Dictionary<TrackScreenshotDisplayConnector, float>();
        private readonly Dictionary<UnityEngine.UI.Image, (SelectionPreviewFit Fit, bool PreserveAspect)> fittedPreviews =
            new Dictionary<UnityEngine.UI.Image, (SelectionPreviewFit, bool)>();
        private TrackDescriptor[] previousAll;
        private TrackDescriptor[] installedAll;
        private Dictionary<TrackPathVisiblityContext, TrackDescriptor[]> previousVisible;
        private Dictionary<TrackPathVisiblityContext, TrackDescriptor[]> installedVisible;
        private bool returningToFrontEnd;
        private bool compatible;
        private string privateTrackId;
        private bool embeddedPrivateSession, privatePatchesInstalled;
        private ValidatedTrackPackage embeddedPreviousPackage;
        private string CurrentId { get { return package != null ? package.Manifest.trackId : AliasId; } }
        private bool IsEnabled { get { return privateTrackId != null || enabledExperiment.Value || enabledPackage.Value; } }

        private static bool IsRetiredCircuit(string id)
        { return id == "cse.starter-oval" || id == "cse.track.33e6f63aeff7"; }

        private void Awake()
        {
            StartupPackageDiagnostics.Reset();
            enabledExperiment = Config.Bind("Experiment", "EnableCatalogueAlias", false,
                "Opt in to a single-player Practice catalogue test using ORIGINAL Dirt Oval geometry. " +
                "This is not a custom track or a loading proof. Restart the game after changing this setting.");
            enabledPackage = Config.Bind("Experiment", "EnablePackageTrack", false,
                "Opt in to the experimental procedural package loader in single-player offline Practice. Restart required.");
            packageId = Config.Bind("Experiment", "PackageTrackId", "cse.proof-oval",
                "Exact ID of a validated unpacked package under plugins/CircuitSuperExpand/tracks. Restart required.");
            allInstalledPackages = Config.Bind("Experiment", "ShowAllInstalledPackages", false,
                "Offer every fully validated installed package in offline single-player Practice. Invalid packages are rejected with a log diagnostic. Restart required; overrides PackageTrackId.");
            oneLapProofRace = Config.Bind("Experiment", "EnableOneLapProofRace", false,
                "For the package track only, use the native one-lap finish condition in the offline proof session. Restart required.");
            showDevelopmentCircuits=Config.Bind("Practice","ShowDevelopmentCircuits",false,"Show AI baseline and braking measurement circuits in Practice. Telemetry and assets are retained.");
            privateTrackId = PrivateTrackCapability.SelectedTrackId;
            if (privateTrackId == null && enabledExperiment.Value && enabledPackage.Value)
            {
                Logger.LogError("Choose either the original-geometry catalogue alias or a package track, not both. Experiment refused.");
                return;
            }
            if (!IsEnabled && WindowsTestGuard.VerifiedStandaloneProvider == null)
            {
                Logger.LogInfo("Catalogue experiment is disabled (default). No catalogue changes or patches installed.");
                return;
            }

            var assemblyPath = Path.Combine(Paths.GameRootPath, "circuit-superstars_Data", "Managed", "Assembly-CSharp.dll");
            compatible = Application.unityVersion == PackageRules.UnityVersion && File.Exists(assemblyPath)
                && Hash(File.ReadAllBytes(assemblyPath)) == PackageRules.AssemblySha256;
            allField = typeof(TrackDescriptors).GetField("_all", BindingFlags.NonPublic | BindingFlags.Static);
            visibleField = typeof(TrackDescriptors).GetField("_visibleByContext", BindingFlags.NonPublic | BindingFlags.Static);
            if (!compatible || allField == null || allField.FieldType != typeof(TrackDescriptor[])
                || visibleField == null || visibleField.FieldType != typeof(Dictionary<TrackPathVisiblityContext, TrackDescriptor[]>))
            {
                compatible = false;
                Logger.LogError("Unsupported game/Unity identity or catalogue fields. Catalogue experiment refused.");
                return;
            }
            if (privateTrackId == null && HasRemoteConnection())
            {
                compatible = false;
                Logger.LogError("Multiplayer is active or connecting. Catalogue experiment refused for this process.");
                return;
            }
            // Reward lookups by name must survive an empty or disabled circuit installation.
            harmony = new Harmony(PluginId);
            if (privateTrackId == null && WindowsTestGuard.VerifiedStandaloneProvider != null) InstallGrandPrixHistory();
            if (enabledPackage.Value || privateTrackId != null)
            {
                try
                {
                    var ids = privateTrackId != null ? PrivateTrackCapability.TrackIds
                        : allInstalledPackages.Value ? TrackPackageReader.InstalledIds() : new[] { packageId.Value };
                    var prepared = privateTrackId != null || allInstalledPackages.Value
                        ? TrackPackageReader.PrepareCatalogue(ids.Where(id => !IsRetiredCircuit(id)).ToArray())
                        : null;
                    int nextPrepared = 0;
                    foreach (var id in ids)
                    {
                        if (IsRetiredCircuit(id))
                        {
                            if (privateTrackId != null)
                                throw new InvalidOperationException("Retired test circuit is unavailable for Online: " + id);
                            continue;
                        }
                        try
                        {
                            ValidatedTrackPackage item;
                            try
                            {
                                var candidate = prepared == null ? null : prepared[nextPrepared++];
                                item = TrackPackageReader.ReadForRoom(id, null, candidate);
                                StartupPackageDiagnostics.Record(id, item.Manifest.contentSha256, item.Data.centreline.Length, null);
                            }
                            catch (Exception error)
                            {
                                StartupPackageDiagnostics.Record(id, null, 0, error.Message);
                                throw;
                            }
                            if (privateTrackId != null && !PrivateTrackCapability.CanUse(item, false))
                                throw new InvalidOperationException("Selected private track differs from its verified launch grant.");
                            if (privateTrackId != null && (item.Data.spawns == null || item.Data.spawns.Length < 2))
                                throw new InvalidOperationException("Private circuits require at least two starting-grid markers.");
                            packages.Add(item.Manifest.trackId, item);
                            Logger.LogInfo("Validated package for " + (privateTrackId != null ? "selected private race: " : "experimental local Practice: ") + item.Manifest.trackId
                                + "; content SHA256=" + item.Manifest.contentSha256);
                        }
                        catch (Exception error)
                        {
                            Logger.LogError("Installed track rejected in full: " + id + "; " + error.Message);
                            if (privateTrackId != null || !allInstalledPackages.Value) throw;
                        }
                    }
                    if (packages.Count == 0) throw new InvalidDataException("No compatible track packages were found.");
                    package = privateTrackId != null ? packages[privateTrackId]
                        : packages.OrderBy(p => p.Key, StringComparer.Ordinal).First().Value;
                }
                catch (Exception error)
                {
                    compatible = false;
                    Logger.LogError("Package experiment refused before catalogue registration: " + error.Message);
                    return;
                }
            }

            initialValidations = packages.ToDictionary(p => p.Key, p => p.Value.Validation, StringComparer.Ordinal);
            instance = this;
            try
            {
                if (privateTrackId == null)
                {
                    harmony.CreateClassProcessor(typeof(PracticeCataloguePatch)).Patch();
                    harmony.CreateClassProcessor(typeof(PracticeAdvanceGuardPatch)).Patch();
                    harmony.CreateClassProcessor(typeof(PracticeScenarioPatch)).Patch();
                    harmony.CreateClassProcessor(typeof(PracticeGhostPlaybackPatch)).Patch();
                    harmony.CreateClassProcessor(typeof(PracticeReadyTimerPatch)).Patch();
                    harmony.CreateClassProcessor(typeof(LocalRaceDesignerPatch)).Patch();
                    harmony.CreateClassProcessor(typeof(LocalRaceDesignerRestorePatch)).Patch();
                    InstallPrivatePatches();
                }
                else
                {
                    InstallPrivatePatches();
                }
                if (package != null || WindowsTestGuard.VerifiedStandaloneProvider != null)
                {
                    PackagePitServiceArea.Install(harmony);
                    CircuitSectorTiming.Install(harmony);
                    try { InstallExpansionField(harmony); }
                    catch (Exception error) { Logger.LogError("Expanded starting grids unavailable: " + error); }
                }
                if (package != null)
                {
                    NativePrivateAiRoutes.Install(harmony);
                    PackageCheckpointRecovery.Install(harmony);
                    try { NativeRaceProgress.Install(harmony); }
                    catch (Exception error) { Logger.LogWarning("Native race-progress acceleration unavailable: " + error.Message); }
                    harmony.CreateClassProcessor(typeof(PackagePenaltyContactPatch)).Patch();
                    harmony.CreateClassProcessor(typeof(PackageBootstrapPatch)).Patch();
                    if (!PrivateTrackCapability.PhysicsOnly)
                    {
                        harmony.CreateClassProcessor(typeof(PackageTyreMarks.WheelPaintPatch)).Patch();
                        harmony.CreateClassProcessor(typeof(PackageTyreMarks.FadePatch)).Patch();
                        harmony.CreateClassProcessor(typeof(PackageSelectionPreviewPatch)).Patch();
                        harmony.CreateClassProcessor(typeof(PackageScreenshotPreviewPatch)).Patch();
                        harmony.CreateClassProcessor(typeof(PackageRaceThumbnailPatch)).Patch();
                        harmony.CreateClassProcessor(typeof(PackageLobbyThumbnailPatch)).Patch();
                        harmony.CreateClassProcessor(typeof(PackageGridOverviewLifetime.PreRaceIntroPatch)).Patch();
                        harmony.CreateClassProcessor(typeof(PackageGridOverviewLifetime.GridPlayPatch)).Patch();
                        harmony.CreateClassProcessor(typeof(PackageGridOverviewLifetime.CameraHandoffPatch)).Patch();
                        if (privateTrackId == null && enabledPackage.Value) InstallGrandPrix();
                    }
                    SceneManager.sceneUnloaded += OnSceneUnloaded;
                    Logger.LogWarning(privateTrackId != null
                        ? "Selected private circuit grant verified. Native construction still requires private room admission."
                        : "Installed circuits enabled in Free Practice and Free Race; Online retains exact-package room admission.");
                }
                else Logger.LogWarning("Catalogue experiment opted in: ORIGINAL geometry only. Alias is offered only in single-player local Practice.");
            }
            catch (Exception error)
            {
                compatible = false;
                harmony.UnpatchSelf();
                Logger.LogError("Catalogue experiment could not install its Practice UI guards: " + error.Message);
            }
        }

        private void InstallPrivatePatches()
        {
            if(privatePatchesInstalled)return;
            harmony.CreateClassProcessor(typeof(PrivateFlowCataloguePatch)).Patch();
            harmony.CreateClassProcessor(typeof(PrivateRaceGuardPatch)).Patch();
            harmony.CreateClassProcessor(typeof(PrivateRearBumperResponse)).Patch();
            privatePatchesInstalled=true;
        }

        // Called by the pending attachment worker. The opaque result belongs
        // to this one request and is discarded if its session is cancelled.
        public static object PrepareEmbeddedPrivateSession(string[] trackIds)
        {
            if (trackIds == null || trackIds.Length == 0 || trackIds.Length > 64)
                throw new InvalidOperationException("Invalid private circuit catalogue size.");
            var previous = initialValidations;
            var result = new RoomPreparation();
            foreach (var id in trackIds)
            {
                TrackValidation validation = null;
                if (id != null && previous != null) previous.TryGetValue(id, out validation);
                result.Pending.Add(id, TrackPackageReader.ReadForRoom(id, validation, null));
            }
            return result;
        }

        // A verified normal window may select a private track after boot from
        // its Online menu. The provider must grant the exact installed bytes
        // before this call, and retain that capability until End returns.
        public static void BeginEmbeddedPrivateSession(string trackId,string contentHash,object preparation = null)
        {
            var plugin=instance;
            if(plugin==null||!plugin.compatible||!plugin.enabledPackage.Value||plugin.harmony==null)
                throw new InvalidOperationException("The validated installed-package catalogue is unavailable.");
            if(plugin.privateTrackId!=null||plugin.embeddedPrivateSession)
                throw new InvalidOperationException("A private circuit session is already selected.");
            RequireEmbeddedIdle(plugin);
            var pending = preparation as RoomPreparation;
            var prepared = pending == null ? null : System.Threading.Interlocked.Exchange(ref pending.Pending, null);
            var ids = PrivateTrackCapability.TrackIds;
            if (preparation != null && (prepared == null || prepared.Count != ids.Length))
                throw new InvalidOperationException("The prepared circuit catalogue differs from the room grant.");
            var granted = new Dictionary<string, ValidatedTrackPackage>(StringComparer.Ordinal);
            foreach (var id in ids)
            {
                if (IsRetiredCircuit(id))
                    throw new InvalidOperationException("Retired test circuit is unavailable for Online: " + id);
                ValidatedTrackPackage candidate = null;
                if (prepared != null && !prepared.TryGetValue(id, out candidate))
                    throw new InvalidOperationException("An authorized circuit is missing from room preparation.");
                plugin.packages.TryGetValue(id, out var previousPackage);
                var item = TrackPackageReader.ReadForRoom(id, previousPackage?.Validation, candidate);
                if (!PrivateTrackCapability.CanUse(item, false) || item.Data.spawns == null || item.Data.spawns.Length < 2)
                    throw new InvalidOperationException("A private catalogue circuit differs from its grant or has fewer than two grid markers.");
                granted.Add(id, item);
            }
            ValidatedTrackPackage selected;
            if(trackId==null||!granted.TryGetValue(trackId,out selected)
                ||selected.Manifest.contentSha256!=contentHash
                ||PrivateTrackCapability.SelectedTrackId!=trackId)
                throw new InvalidOperationException("The selected circuit differs from its validated private-session capability.");
            if(selected.Data.spawns==null||selected.Data.spawns.Length<2)
                throw new InvalidOperationException("Private races require a circuit with at least two starting-grid markers.");
            var previous=plugin.package;
            try
            {
                // At the idle offline menu no race or Practice panel can retain
                // these aliases. Restore owned cache entries before registering
                // a selected-only private alias; keep the validated data cache.
                plugin.RemoveAlias();
                foreach (var item in granted) plugin.packages[item.Key] = item.Value;
                plugin.package=selected;
                plugin.privateTrackId=trackId;
                plugin.embeddedPreviousPackage=previous;
                plugin.embeddedPrivateSession=true;
                plugin.returningToFrontEnd=false;
                plugin.InstallPrivatePatches();
                plugin.RegisterForPrivateContext();
                plugin.Logger.LogInfo("Embedded private circuit selected: "+trackId+"; exact content grant; local Practice catalogue suspended.");
            }
            catch
            {
                plugin.RemoveAlias();
                plugin.privateTrackId=null;
                plugin.package=previous;
                plugin.embeddedPreviousPackage=null;
                plugin.embeddedPrivateSession=false;
                throw;
            }
        }

        public static void EndEmbeddedPrivateSession()
        {
            var plugin=instance;
            if(plugin==null||!plugin.embeddedPrivateSession)return;
            RequireEmbeddedIdle(plugin);
            plugin.RemoveAlias();
            plugin.privateTrackId=null;
            plugin.package=plugin.embeddedPreviousPackage;
            plugin.embeddedPreviousPackage=null;
            plugin.embeddedPrivateSession=false;
            plugin.returningToFrontEnd=false;
            // Practice aliases are registered by the existing isolated local
            // Practice OnEnable gate, after its native local host is ready.
            plugin.Logger.LogInfo("Embedded private circuit released; normal isolated Practice catalogue restored on entry.");
        }

        private static void RequireEmbeddedIdle(CatalogueExperimentPlugin plugin)
        {
            var state=GameStateManager.Instance;
            if(!AppBoot.IsBootComplete||state==null||state.GameState!=GameState.FrontEndOffline
                ||!state.IsGameStateValid||state.IsTransitioning||GameFlowManager.GameFlow!=null
                ||NetworkClient.active||NetworkServer.active||HasRemoteConnection()
                ||RaceManager.Instance!=null||plugin.constructed!=null||LocalDesignerIsOpen())
                throw new InvalidOperationException("Wait for a disconnected offline menu and complete race cleanup before changing the private circuit session.");
        }

        private static bool HasRemoteConnection()
        {
            var connectionManager = ClientConnectionManager.Instance;
            if (connectionManager != null && (connectionManager.ConnectionState == ClientConnectionState.ConnectingToRemoteGame
                || connectionManager.ConnectionState == ClientConnectionState.RemoteGame)) return true;
            if (NetworkClient.active && !NetworkClient.isLocalClient) return true;
            if (LocalConnectionType == null || NetworkServer.connections == null) return true;
            return NetworkServer.connections.Values.Any(connection => connection != null && !LocalConnectionType.IsInstanceOfType(connection));
        }

        private static bool IsSingleLocalPracticeSession()
        {
            var manager = GameStateManager.Instance;
            return manager != null && manager.RaceScenarioDesignerType == RaceScenarioDesignerType.Practice
                && manager.ChosenRaceScenario?.statsAndRewardsMode != RaceScenarioStatsAndRewardsMode.GrandPrix
                && IsVerifiedLocalCircuitSession();
        }

        // Shared operational gate for the independently enabled native-AI experiment.
        // Returning data does not authorize an original/remote/public session.
        internal static bool TryGetOfflinePackage(string id, out ValidatedTrackPackage value)
        {
            value = null;
            return instance != null && instance.compatible && instance.enabledPackage.Value
                && instance.privateTrackId==null
                && instance.IsEnabled && IsSingleLocalPracticeSession()
                && instance.packages.TryGetValue(id, out value);
        }

        internal static RoadEdgeDetails CompiledRoadEdges(CircuitSuperExpand.TrackFormat.TrackData data)
        {
            var current = instance?.package;
            return current != null && ReferenceEquals(current.Data, data)
                ? current.Validation.Compiled?.Edges?.Value : null;
        }

        internal static bool TryGetOfflinePackageOrigin(string id, out Vector3 origin)
        {
            origin = Vector3.zero;
            ValidatedTrackPackage value;
            if (!TryGetOfflinePackage(id, out value) || instance.CurrentId != id || instance.constructed == null) return false;
            origin = instance.constructed.WorldOrigin;
            return true;
        }

        internal static bool TryGetActiveAiGeometry(out ValidatedTrackPackage value,out ProofSceneGeometry geometry)
        {
            if(TryGetPrivateActiveGeometry(out value,out geometry))return true;
            value=null;geometry=null;
            var p=instance;
            if(p==null||p.constructed==null||p.privateTrackId!=null
                ||!TryGetLocalPackage(p.CurrentId,out value))return false;
            geometry=p.constructed;return true;
        }

        private static bool IsIsolatedOfflineTest()
        {
            if (Application.platform == RuntimePlatform.WindowsPlayer) return WindowsTestGuard.IsVerifiedOfflineTest;
            // The Python launch wrapper verifies the real namespace/interfaces.
            // This marker is an operational guard, not a network sandbox itself.
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CSE_ISOLATED_STEAM_CONTEXT"))) return false;
            try { return !Steamworks.SteamUser.BLoggedOn(); }
            catch { return false; }
        }

        internal static void PrepareEditorTestCatalogue()
        {
            if(instance!=null && IsSingleLocalPracticeSession())instance.RegisterForLocalSession();
        }

        private void RegisterForLocalSession()
        {
            if(privateTrackId!=null)return;
            if (!compatible || !IsEnabled || !IsVerifiedLocalCircuitSession())
            {
                Logger.LogWarning("Custom circuits require a verified local host with one Practice driver or up to four Free Play drivers.");
                RemoveAlias();
                return;
            }
            if (aliases.Count != 0) return;
            RegisterAliases(packages.Count != 0 ? packages.Keys.OrderBy(id => id, StringComparer.Ordinal).ToArray()
                : new[] { AliasId }, false);
        }

        private void RegisterForPrivateContext()
        {
            var ids = PrivateTrackCapability.TrackIds.OrderBy(id => id, StringComparer.Ordinal).ToArray();
            if (privateTrackId == null || !compatible || package == null || ids.Length == 0
                || !ids.Contains(privateTrackId) || (!PrivateTrackCapability.IsNativeSetup && ids.Length != 1)
                || ids.Any(id => !packages.ContainsKey(id) || !PrivateTrackCapability.CanUse(packages[id], false)))
                throw new InvalidOperationException("Private circuit registration requires the selected verified package grant.");
            if (aliases.Count != 0)
            {
                if (aliases.Count != ids.Length || ids.Any(id => !aliases.ContainsKey(id)
                    || aliases[id] == null || !TrackDescriptors.All.Contains(aliases[id])))
                    throw new InvalidOperationException("Private circuit catalogue ownership changed.");
                return;
            }
            RegisterAliases(ids, true);
        }

        // Native FreePlay applies the game's DLC/path visibility rules. Add only
        // this room's exact granted custom descriptors to that same catalogue.
        public static TrackDescriptor[] GetPrivateDesignerTracks()
        {
            var plugin = instance;
            if (plugin == null || !plugin.compatible || plugin.privateTrackId == null || !PrivateTrackCapability.IsNativeSetup)
                throw new InvalidOperationException("A verified native private setup session is required.");
            plugin.RegisterForPrivateContext();
            TrackDescriptor[] tracks;
            if (!TrackDescriptors.VisibleByContext.TryGetValue(TrackPathVisiblityContext.FreePlay, out tracks) || tracks == null)
                throw new InvalidOperationException("The native FreePlay catalogue is unavailable.");
            return tracks.Where(track => track != null
                && track.SelectablePathIndicesByContext.ContainsKey(TrackPathVisiblityContext.FreePlay)
                && track.SelectablePathIndicesByContext[TrackPathVisiblityContext.FreePlay].Any()).ToArray();
        }

        private void RegisterAliases(string[] ids, bool privateCatalogue)
        {
            try
            {
                var all = TrackDescriptors.All;
                // Force the game's ordinary cache initialization before taking our snapshots.
                var visible = TrackDescriptors.VisibleByContext;
                if (all.Any(track => track != null && ids.Contains(track.name)))
                    throw new InvalidOperationException("Experiment ID is already registered.");
                var source = all.SingleOrDefault(track => track != null && track.name == SourceId);
                if (source == null || string.IsNullOrEmpty(source.sceneFileName) || source.namedPaths == null
                    || source.namedPaths.Length == 0 || source.namedPaths[0].pathID != "Path-A"
                    || source.namedPaths[0].dlcRequiredForVisibility != DlcId.None)
                    throw new InvalidOperationException("Expected installed non-DLC Dirt Oval Path-A descriptor is unavailable.");
                if (privateCatalogue && (source.sceneFileName != "Dirt Oval" || source.namedPaths.Length != 1))
                    throw new InvalidOperationException("Private circuit bootstrap descriptor differs from the supported stock scene.");

                previousAll = allField.GetValue(null) as TrackDescriptor[];
                previousVisible = visibleField.GetValue(null) as Dictionary<TrackPathVisiblityContext, TrackDescriptor[]>;
                if (!ReferenceEquals(previousAll, all) || previousVisible == null || !ReferenceEquals(previousVisible, visible))
                    throw new InvalidOperationException("Catalogue cache changed unexpectedly during registration.");

                foreach (var id in ids)
                {
                    ValidatedTrackPackage item; packages.TryGetValue(id, out item);
                    var descriptor = UnityEngine.Object.Instantiate(source);
                    aliases.Add(id, descriptor); // Own it before any fallible preview construction.
                    descriptor.name = id;
                    descriptor.displayName = LocText.NonLocalized(item != null ? item.Manifest.displayName
                        : "CATALOGUE TEST - Dirt Oval (ORIGINAL geometry)");
                    descriptor.rank = int.MaxValue;
                    descriptor.namedPaths = source.namedPaths.ToArray();
                    for (int i = 0; i < descriptor.namedPaths.Length; i++)
                    {
                        var path = descriptor.namedPaths[i];
                        path.visibilityMask = i != 0 ? TrackPathVisiblityFlag.None : !privateCatalogue
                            ? TrackPathVisiblityFlag.Practice | (IsLocalRaceCircuit(id) ? TrackPathVisiblityFlag.FreePlay : TrackPathVisiblityFlag.None) : PrivateTrackCapability.IsNativeSetup
                                ? TrackPathVisiblityFlag.FreePlay | TrackPathVisiblityFlag.CustomLobby : TrackPathVisiblityFlag.None;
                        if (i == 0) path.displayName = LocText.NonLocalized("Path-A - ORIGINAL geometry");
                        if (item != null && i == 0)
                        {
                            path.displayName = LocText.NonLocalized(privateCatalogue ? "Custom circuit"
                                : CircuitSuperExpand.AI.NativeAiBaselinePlugin.LayoutCaption(id)
                                    ?? (oneLapProofRace.Value ? "ONE LAP PROOF RACE" : "Custom circuit"));
                            if (!privateCatalogue || !PrivateTrackCapability.PhysicsOnly)
                            {
                                path.minimapImage = LoadingPhases.Run("selection-preview",id,item.Manifest.contentSha256,null,
                                    ()=>ProofSceneGeometry.CreateSelectionPreview(item.Data, previewAssets));
                                path.showcaseImages = SelectionShowcase.Create(item, path.minimapImage, previewAssets);
                                selectionPreviews.Add(descriptor, path.minimapImage);
                            }
                            else
                            {
                                path.minimapImage = null;
                                path.showcaseImages = new Sprite[0];
                            }
                            path.minimapMesh = null;
                            path.isPathClosed = true;
                            path.hasPitLane = item.Data.raceFeatures != null && item.Data.raceFeatures.pitLane != null && item.Data.raceFeatures.pitLane.enabled;
                            path.pathLength = PackagePathLength(item.Data);
                        }
                        descriptor.namedPaths[i] = path;
                    }
                    if (item != null) descriptor.instantiateAfterTrackLoadPrefabs = new GameObject[0];
                    descriptor.ResetSelectablePathIndices();
                    if (privateCatalogue ? PrivateTrackCapability.IsNativeSetup
                            ? descriptor.SelectablePathIndicesByContext.Count != 2
                                || !descriptor.SelectablePathIndicesByContext.ContainsKey(TrackPathVisiblityContext.FreePlay)
                                || !descriptor.SelectablePathIndicesByContext.ContainsKey(TrackPathVisiblityContext.CustomLobby)
                            : descriptor.SelectablePathIndicesByContext.Count != 0
                        : !descriptor.SelectablePathIndicesByContext.ContainsKey(TrackPathVisiblityContext.Practice)
                            || descriptor.SelectablePathIndicesByContext.Count != (IsLocalRaceCircuit(id) ? 2 : 1))
                        throw new InvalidOperationException("Alias visibility did not resolve to its authorized catalogue contexts: " + id);
                }
                alias = aliases[CurrentId];
                var registered = ids.Select(id => aliases[id]).ToArray();
                installedAll = previousAll.Concat(registered).ToArray();
                installedVisible = new Dictionary<TrackPathVisiblityContext, TrackDescriptor[]>(previousVisible);
                if (!privateCatalogue)
                {
                    TrackDescriptor[] practice;
                    if (!installedVisible.TryGetValue(TrackPathVisiblityContext.Practice, out practice))
                        throw new InvalidOperationException("Installed Practice catalogue is unavailable.");
                    var practiceAliases = registered.Where(t => showDevelopmentCircuits.Value
                        || !CircuitSuperExpand.AI.NativeCircuitAiPlugin.IsDevelopmentCircuit(t.name));
                    installedVisible[TrackPathVisiblityContext.Practice] = package != null
                        ? practiceAliases.Concat(practice).ToArray()
                        : practice.Concat(practiceAliases).ToArray();
                    TrackDescriptor[] freeRace;
                    if (!installedVisible.TryGetValue(TrackPathVisiblityContext.FreePlay, out freeRace) || freeRace == null)
                        throw new InvalidOperationException("Installed Free Race catalogue is unavailable.");
                    installedVisible[TrackPathVisiblityContext.FreePlay] = registered.Where(t => IsLocalRaceCircuit(t.name))
                        .Concat(freeRace).ToArray();
                }
                else if (PrivateTrackCapability.IsNativeSetup)
                {
                    foreach (var context in new[] { TrackPathVisiblityContext.FreePlay, TrackPathVisiblityContext.CustomLobby })
                    {
                        TrackDescriptor[] original;
                        if (!installedVisible.TryGetValue(context, out original) || original == null)
                            throw new InvalidOperationException("Installed native race catalogue is unavailable: " + context);
                        installedVisible[context] = registered.Concat(original).ToArray();
                    }
                }
                allField.SetValue(null, installedAll);
                visibleField.SetValue(null, installedVisible);
                foreach (var id in ids)
                    Logger.LogInfo((privateCatalogue ? "Private selected track registered: " : "Practice track registered: ") + id + " -> installed bootstrap scene " + source.sceneFileName
                        + (packages.Count != 0 ? "; procedural package geometry." : "; ORIGINAL geometry catalogue test.")
                        + " Source descriptor and arrays were not modified.");
            }
            catch (Exception error)
            {
                RemoveAlias();
                if (privateCatalogue) throw;
                Logger.LogError("Catalogue alias registration refused: " + error.Message);
            }
        }

        private bool OwnsId(string id)
        { return id != null && (privateTrackId!=null ? (aliases.Count != 0 ? aliases.ContainsKey(id) : PrivateTrackCapability.TrackIds.Contains(id))
            : packages.Count != 0 ? packages.ContainsKey(id) : id == AliasId); }

        private bool SelectPackage(string id)
        {
            ValidatedTrackPackage selected;
            if (id == null || !packages.TryGetValue(id, out selected)) return false;
            package = selected;
            aliases.TryGetValue(id, out alias);
            return true;
        }

        private static bool ScenarioUsesAlias()
        {
            var manager = GameStateManager.Instance;
            var scenario = manager != null ? manager.ChosenRaceScenario : null;
            if (instance == null || scenario?.trackDescriptorIDs == null) return false;
            foreach (string id in scenario.trackDescriptorIDs) if (instance.OwnsId(id)) return true;
            return false;
        }

        private static bool PracticePanelIsOpen()
        {
            return UnityEngine.Object.FindObjectsOfType<PracticeRaceScenarioDesigner>().Any(designer => designer.isActiveAndEnabled);
        }

        private void Update()
        {
            LoadingPhases.Flush();
            if (privateTrackId != null)
            {
                if (!compatible || !AppBoot.IsBootComplete) return;
                if(embeddedPrivateSession && returningToFrontEnd)return;
                try
                {
                    // Revalidate the full grant at session and game-flow transitions.
                    // On steady frames check the live grant and catalogue ownership only.
                    if (aliases.Count == 0 || !ReferenceEquals(installedAll, TrackDescriptors.All)
                        || !ReferenceEquals(installedVisible, TrackDescriptors.VisibleByContext))
                        RegisterForPrivateContext();
                    var privateState = GameStateManager.Instance;
                    bool privateRace = privateState != null && privateState.GameState == GameState.Racing && ScenarioUsesAlias();
                    if (!PrivateTrackCapability.CanUse(package, privateRace) && !(privateRace && PrivateTrackCapability.CanRetainForRoom(package)))
                        throw new InvalidOperationException("Private circuit race no longer has admitted peers.");
                }
                catch (Exception error)
                {
                    // The immutable build remains compatible when an embedded
                    // room's temporary admission expires. Keep enforcing the
                    // selected-track grant while native disconnect/scene cleanup
                    // returns this window to its ordinary offline menu.
                    if(!embeddedPrivateSession)compatible = false;
                    Logger.LogError("Private circuit capability refused: " + error);
                    if(embeddedPrivateSession)returningToFrontEnd=true;
                    var privateState = GameStateManager.Instance;
                    if (privateState != null && ScenarioUsesAlias()) privateState.FlowToFrontEndOffline();
                    if (RaceManager.Instance == null && !embeddedPrivateSession) RemoveAlias();
                }
                return;
            }
            if (aliases.Count == 0) return;
            var manager = GameStateManager.Instance;
            if (manager == null) return;
            bool raceLoaded = RaceManager.Instance != null;
            bool flowActive = GameFlowManager.GameFlow != null;
            bool scenarioUsesAlias = ScenarioUsesAlias();
            bool scenarioOwnsCatalogue = scenarioUsesAlias && (flowActive || raceLoaded);
            bool racing = raceLoaded && manager.GameState == GameState.Racing && !manager.IsTransitioning;
            // A running race can use the native scenario to determine catalogue ownership.
            bool designerOpen = !scenarioOwnsCatalogue && !racing && LocalDesignerIsOpen();
            bool activeAlias = scenarioOwnsCatalogue || designerOpen;
            if (activeAlias && (!IsEnabled || !IsVerifiedLocalCircuitSession()))
            {
                // Use the game's normal offline exit path, retaining its descriptor
                // until the race is gone so existing consumers never see a missing ID.
                if (!returningToFrontEnd)
                {
                    returningToFrontEnd = true;
                    Logger.LogWarning("Custom circuit no longer has a verified local Practice/Free Race session. Returning to the offline menu.");
                    manager.FlowToFrontEndOffline();
                }
                return;
            }
            if ((manager.GameState == GameState.FrontEndOffline && !raceLoaded && !flowActive && !designerOpen)
                || (!activeAlias && (!IsEnabled || HasRemoteConnection())))
            {
                RemoveAlias();
                returningToFrontEnd = false;
            }
            if (package != null && scenarioUsesAlias && IsVerifiedLocalCircuitSession())
                progressObserver.Poll(CurrentId, Logger);
        }

        private void RemoveAlias()
        {
            RestoreSelectionInsets();
            if (aliases.Count == 0) return;
            var owned = new HashSet<TrackDescriptor>(aliases.Values);
            var currentAll = allField.GetValue(null) as TrackDescriptor[];
            var currentVisible = visibleField.GetValue(null) as Dictionary<TrackPathVisiblityContext, TrackDescriptor[]>;
            // Restore the exact original references when nobody changed our cache.
            // Otherwise remove only our object and preserve other mods' entries.
            if (ReferenceEquals(currentAll, installedAll)) allField.SetValue(null, previousAll);
            else if (currentAll != null && currentAll.Any(owned.Contains))
                allField.SetValue(null, currentAll.Where(track => !owned.Contains(track)).ToArray());
            if (ReferenceEquals(currentVisible, installedVisible)) visibleField.SetValue(null, previousVisible);
            else if (currentVisible != null && currentVisible.Values.Any(tracks => tracks != null && tracks.Any(owned.Contains)))
            {
                var cleaned = currentVisible.ToDictionary(pair => pair.Key,
                    pair => pair.Value == null ? null : pair.Value.Where(track => !owned.Contains(track)).ToArray());
                visibleField.SetValue(null, cleaned);
            }
            foreach (var descriptor in owned) if (descriptor != null) UnityEngine.Object.Destroy(descriptor);
            aliases.Clear(); selectionPreviews.Clear();
            foreach (var asset in previewAssets) if (asset != null) UnityEngine.Object.Destroy(asset);
            previewAssets.Clear();
            alias = null;
            previousAll = installedAll = null;
            previousVisible = installedVisible = null;
            Logger.LogInfo("Catalogue alias removed; original catalogue/cache references restored where unchanged.");
        }

        private void RestoreSelectionInsets()
        {
            selectionInsetStates.Restore();
            foreach (var pair in selectionScreens)
                if (pair.Key != null) pair.Key.cyclePeriod = pair.Value;
            selectionScreens.Clear();
            foreach (var image in fittedPreviews.Keys.ToArray())
                SetPreviewFit(image, null);
        }

        private void SetPreviewFit(UnityEngine.UI.Image image, TrackDescriptor track,
            bool thumbnail = false, RectTransform caption = null)
        {
            if (ReferenceEquals(image, null)) return;
            if (IsSelectionPreview(track) && image != null)
            {
                if (!fittedPreviews.ContainsKey(image))
                {
                    var originalAspect = image.preserveAspect;
                    image.preserveAspect = true;
                    fittedPreviews.Add(image, (image.gameObject.AddComponent<SelectionPreviewFit>(), originalAspect));
                }
                fittedPreviews[image].Fit.Bind(track, thumbnail, caption);
            }
            else if (fittedPreviews.TryGetValue(image, out var original))
            {
                if (image != null) image.preserveAspect = original.PreserveAspect;
                if (original.Fit != null)
                {
                    original.Fit.Detach();
                    UnityEngine.Object.Destroy(original.Fit);
                }
                fittedPreviews.Remove(image);
            }
        }

        [HarmonyPatch(typeof(MinimapDisplayConnector), "Display")]
        private static class PackageSelectionPreviewPatch
        {
            private static void Postfix(MinimapDisplayConnector __instance, TrackDescriptor track)
            {
                var plugin=instance;
                if(plugin==null)return;
                var inset=__instance.minimapImage;
                if(inset==null)return;
                plugin.selectionInsetStates.Apply(inset, plugin.IsSelectionPreview(track));
            }
        }

        [HarmonyPatch(typeof(TrackScreenshotDisplayConnector), nameof(TrackScreenshotDisplayConnector.Display))]
        private static class PackageScreenshotPreviewPatch
        {
            // Keep one clock for the photo, its outline and the full card. The race
            // and lobby thumbnails have no native timer. Restore stock cycling on exit.
            private static void Postfix(TrackScreenshotDisplayConnector __instance, TrackDescriptor track, int pathIndex)
            {
                var plugin = instance;
                if (plugin == null || __instance.screenshotImage == null) return;
                bool custom = pathIndex == 0 && plugin.IsSelectionPreview(track);
                var screens = plugin.selectionScreens;
                if (custom)
                {
                    if (!screens.ContainsKey(__instance))
                        screens.Add(__instance, __instance.cyclePeriod);
                    __instance.cyclePeriod = 0f;
                }
                else if (screens.TryGetValue(__instance, out var original))
                {
                    __instance.cyclePeriod = original;
                    screens.Remove(__instance);
                }
                plugin.SetPreviewFit(__instance.screenshotImage, custom ? track : null);
            }
        }

        [HarmonyPatch(typeof(RaceConfigurationDisplayConnector), nameof(RaceConfigurationDisplayConnector.Display))]
        private static class PackageRaceThumbnailPatch
        {
            private static void Postfix(RaceConfigurationDisplayConnector __instance, RaceConfigurationWithRoute e)
            {
                var plugin = instance;
                if (plugin == null || __instance.trackThumbnail == null) return;
                plugin.SetPreviewFit(__instance.trackThumbnail, e.trackPathIndex == 0 ? e.track : null,
                    true, __instance.trackNameDisplay ? __instance.trackNameDisplay.transform.parent as RectTransform : null);
            }
        }

        [HarmonyPatch(typeof(CustomLobbyTrackAndRouteButton), nameof(CustomLobbyTrackAndRouteButton.Display))]
        private static class PackageLobbyThumbnailPatch
        {
            private static void Postfix(CustomLobbyTrackAndRouteButton __instance, TrackDescriptor ___track, int ___pathIndex)
            {
                if (instance == null || __instance.trackPathImageDisplays == null) return;
                foreach (var image in __instance.trackPathImageDisplays)
                    instance.SetPreviewFit(image, ___pathIndex == 0 ? ___track : null);
            }
        }

        private void OnDestroy()
        {
            LoadingPhases.Flush(true);
            RestoreSelectionInsets();
            SceneManager.sceneUnloaded -= OnSceneUnloaded;
            PackageTyreMarks.End();
            if (privatePatchesInstalled) PrivateRearBumperResponse.Reset();
            if (harmony != null) harmony.UnpatchSelf();
            ClearGrandPrix();
            if (aliases.Count != 0 && (LocalDesignerIsOpen() || (RaceManager.Instance != null && ScenarioUsesAlias())))
                Logger.LogWarning("Plugin unloaded while catalogue-test metadata is in use. Keeping it alive until process exit; restart to fully revert.");
            else RemoveAlias();
            if (ReferenceEquals(instance, this)) instance = null;
        }

        private static string Hash(byte[] bytes)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        // Called by the verified private platform before the new scenario is
        // serialized or checksummed. This does not grant the offline AI adapter.
        public static void PreparePrivateScenario(RaceScenario scenario)
        {
            var plugin = instance;
            if (plugin == null || !plugin.compatible || plugin.privateTrackId == null
                || !PrivateTrackCapability.CanUse(plugin.package, true))
                throw new InvalidOperationException("Private scenario preparation requires an admitted selected-track grant.");
            plugin.RegisterForPrivateContext();
            plugin.ValidatePrivateScenario(scenario);
            if (PrivateTrackCapability.IsNativeSetup)
            {
                plugin.Logger.LogInfo("Native private scenario validated without changing its settings; events="
                    + scenario.raceConfigurations.Length + "; native racer limit=" + scenario.maximumRacerCount
                    + "; AI padding target=" + scenario.numRacersToPadTo);
                return;
            }
            for (int i = 0; i < scenario.raceConfigurations.Length; i++)
            {
                var configuration = scenario.raceConfigurations[i];
                if (plugin.package.Data.raceFeatures != null)
                {
                    configuration.penaltyMode = PenaltyMode.SpeedLimiter;
                    var pit = plugin.package.Data.raceFeatures.pitLane;
                    if (pit != null && pit.enabled)
                    {
                        configuration.wearMode = AutomobileWearMode.Normal;
                        if (configuration.wearCoefficients == AutomobileWearCoefficients.Zero)
                            configuration.wearCoefficients = AutomobileWearCoefficients.One;
                    }
                }
                configuration.startConfiguration = new RaceStartConfiguration(
                    StartOrderMode.ByLobbyOrder, StartPositionMode.StartingGrid, StartTimingMode.StationaryCountdown);
                scenario.raceConfigurations[i] = configuration;
            }
            // No private-room AI is authorized by this capability.
            scenario.numRacersToPadTo = 0;
            scenario.aiTeamIDs = new string[0];
            scenario.aiCopiesHumanVehicleChoice = false;
            plugin.Logger.LogInfo("Private selected circuit scenario prepared: " + plugin.privateTrackId
                + "; authored grid; no AI padding; maximum racers=" + scenario.maximumRacerCount);
        }

        private void ValidatePrivateScenario(RaceScenario scenario, bool checkPlayingRoster = false)
        {
            if (PrivateTrackCapability.IsNativeSetup)
            {
                ValidateNativePrivateScenario(scenario, checkPlayingRoster);
                return;
            }
            if (scenario == null || package == null || scenario.trackDescriptorIDs == null
                || scenario.trackDescriptorIDs.Length != 1 || scenario.trackDescriptorIDs[0] != privateTrackId
                || scenario.trackPathIndices == null || scenario.trackPathIndices.Length != 1
                || scenario.trackPathIndices[0] != 0 || scenario.raceConfigurations == null
                || scenario.raceConfigurations.Length == 0 || scenario.maximumRacerCount < 1
                || scenario.maximumRacerCount > package.Data.spawns.Length
                || scenario.numRacersToPadTo != 0 || (scenario.aiTeamIDs != null && scenario.aiTeamIDs.Length != 0))
                throw new InvalidOperationException("Private circuit scenario must use only its selected track, path zero, authored spawn capacity and no AI.");
        }

        private void ValidateNativePrivateScenario(RaceScenario scenario, bool checkPlayingRoster)
        {
            if (scenario == null || scenario.trackDescriptorIDs == null || scenario.trackDescriptorIDs.Length == 0
                || scenario.trackPathIndices == null || scenario.trackPathIndices.Length == 0
                || scenario.raceConfigurations == null || scenario.raceConfigurations.Length == 0
                || scenario.maximumRacerCount < 1 || scenario.maximumRacerCount > ExpansionStartingGrid.Maximum
                || scenario.numRacersToPadTo < 0 || scenario.numRacersToPadTo > scenario.maximumRacerCount
                || (scenario.aiTeamIDs != null && scenario.aiTeamIDs.Length > scenario.maximumRacerCount))
                throw new InvalidOperationException("The private event exceeds its racer capacity or omits race/track data.");
            ValidateExpansionField(scenario);

            var allowed = GetPrivateDesignerTracks();
            // The native maximum is an admission ceiling, not a count of cars.
            // Its padding target is the total grid size, including human racers.
            int humans = Math.Max(1, ConnectedClient.CalcTotalNumPlayers());
            int explicitAi = scenario.aiTeamIDs == null ? 0 : scenario.aiTeamIDs.Distinct(StringComparer.Ordinal).Count();
            int requested = Math.Max(humans + explicitAi, Math.Min(scenario.maximumRacerCount, scenario.numRacersToPadTo));
            int playing = checkPlayingRoster && RacingTeamConfigurationManager.IsValid
                ? RacingTeamConfigurationManager.NumPlayingConfigs : 0;
            int racers = Math.Max(requested, playing);
            if (racers > scenario.maximumRacerCount)
                throw new InvalidOperationException("The actual native human/AI roster exceeds the race's supported racer limit.");

            for (int i = 0; i < scenario.raceConfigurations.Length; i++)
            {
                string id = scenario.GetTrackDescriptorIDForRaceIndex(i);
                int pathIndex = scenario.GetTrackPathIndexForRaceIndex(i);
                var descriptor = allowed.SingleOrDefault(track => track.name == id);
                if (descriptor == null || descriptor.namedPaths == null || pathIndex < 0
                    || pathIndex >= descriptor.namedPaths.Length
                    || !descriptor.SelectablePathIndicesByContext[TrackPathVisiblityContext.FreePlay].Contains(pathIndex))
                    throw new InvalidOperationException("Native private event selects an unavailable track or path: " + id);
                ValidatedTrackPackage custom;
                if (!packages.TryGetValue(id, out custom)) continue;
                if (!OwnsId(id) || !PrivateTrackCapability.CanUse(custom, true) || pathIndex != 0
                    || custom.Data.spawns == null || custom.Data.spawns.Length < 2)
                    throw new InvalidOperationException("A custom tournament circuit has no admitted exact-content grant or valid grid: " + id);
                if (racers > GetRaceCapacity(id))
                    throw new InvalidOperationException("The native human/AI roster needs " + racers
                        + " grid markers, but " + custom.Manifest.displayName + " provides " + GetRaceCapacity(id) + ".");
            }
        }

        internal static bool TryGetPrivateActiveGeometry(out ValidatedTrackPackage custom, out ProofSceneGeometry geometry)
        {
            custom = null; geometry = null;
            var plugin = instance;
            var state = GameStateManager.Instance;
            if (plugin == null || !plugin.compatible || plugin.privateTrackId == null || !PrivateTrackCapability.IsNativeSetup
                || plugin.constructed == null || state == null || !plugin.OwnsId(state.ActiveTrackDescriptorID)
                || !plugin.packages.TryGetValue(state.ActiveTrackDescriptorID, out custom)
                || !PrivateTrackCapability.CanUse(custom, true)) return false;
            geometry = plugin.constructed;
            return true;
        }

        [HarmonyPatch(typeof(GameFlowManager), "SetGameFlow")]
        private static class PrivateFlowCataloguePatch
        {
            private static void Prefix()
            {
                if (instance == null) return;
                if (instance.privateTrackId != null) instance.RegisterForPrivateContext();
                else if (IsVerifiedLocalCircuitSession()) instance.RegisterForLocalSession();
            }
        }

        [HarmonyPatch(typeof(GameStateManager), "FlowToRace")]
        private static class PrivateRaceGuardPatch
        {
            private static bool Prefix(GameStateManager __instance)
            {
                var plugin = instance;
                var scenario = __instance.ChosenRaceScenario;
                if (plugin != null && scenario?.trackDescriptorIDs?.Any(IsRetiredCircuit) == true)
                {
                    plugin.Logger.LogWarning("Returning to the menu because the saved event includes a retired Starter Oval test circuit.");
                    __instance.FlowToFrontEndOffline();
                    return false;
                }
                if (plugin != null && plugin.packages.Count != 0 && plugin.privateTrackId == null && scenario != null
                    && scenario.trackDescriptorIDs != null && (LargeField(scenario) || scenario.trackDescriptorIDs.Any(plugin.OwnsId)))
                {
                    try { plugin.ValidateLocalRaceScenario(scenario); }
                    catch (Exception e) when (plugin.IsExpansionGrandPrix(scenario))
                    {
                        plugin.Logger.LogError("Unable to start this Grand Prix. Returning to the offline menu. " + e);
                        __instance.FlowToFrontEndOffline();
                        return false;
                    }
                    return true;
                }
                if (plugin == null || plugin.privateTrackId == null || scenario == null
                    || scenario.trackDescriptorIDs == null || (!PrivateTrackCapability.IsNativeSetup && !scenario.trackDescriptorIDs.Any(id =>
                        id != null && id.StartsWith("cse.", StringComparison.Ordinal)))) return true;
                plugin.ValidatePrivateScenario(scenario, true);
                if (!plugin.compatible || !PrivateTrackCapability.CanUse(plugin.package, true))
                    throw new InvalidOperationException("Private custom race entry requires its admitted selected-track grant.");
                plugin.RegisterForPrivateContext();
                return true;
            }
        }

        [HarmonyPatch(typeof(PracticeRaceScenarioDesigner), "OnEnable")]
        private static class PracticeCataloguePatch
        {
            private static void Prefix()
            {
                if (instance != null && instance.IsEnabled) instance.RegisterForLocalSession();
            }
        }

        [HarmonyPatch(typeof(PracticeRaceScenarioDesigner), "OnAdvanceFromTrackSelection")]
        private static class PracticeAdvanceGuardPatch
        {
            private static bool Prefix(PracticeRaceScenarioDesigner __instance)
            {
                var panel = __instance.trackAndRouteSelectionPanel;
                if (instance == null || panel == null || panel.Track == null || !instance.OwnsId(panel.Track.name)) return true;
                if (instance.privateTrackId==null && instance.compatible && instance.IsEnabled && IsSingleLocalPracticeSession())
                {
                    if (!CircuitSuperExpand.AI.NativeAiBaselinePlugin.IsSelected(panel.Track.name)) return true;
                    CircuitSuperExpand.AI.NativeAiBaselinePlugin.AdvancePreparedScenario(__instance);
                    return false;
                }
                if (instance != null) instance.Logger.LogError("Catalogue test selection refused outside single-player local Practice.");
                return false;
            }
        }

        [HarmonyPatch(typeof(PracticeRaceScenarioDesigner), "CreateRaceScenario")]
        private static class PracticeScenarioPatch
        {
            private static void Postfix(RaceScenario __result)
            {
                var plugin = instance;
                if (plugin == null || !plugin.compatible || plugin.privateTrackId!=null
                    || !IsSingleLocalPracticeSession() || __result == null || __result.trackDescriptorIDs == null
                    || __result.trackDescriptorIDs.Length != 1)
                    return;

                string trackId = __result.trackDescriptorIDs[0];
                bool custom = plugin.SelectPackage(trackId);
                bool nativeAiProof = custom && CircuitSuperExpand.AI.NativeAiBaselinePlugin.IsSelected(trackId);
                bool oneLapProof = custom && plugin.oneLapProofRace.Value;
                var configuration = __result.raceConfigurations[0];
                if (!nativeAiProof && !oneLapProof)
                {
                    __result.maximumRacerCount = 1;
                    __result.numRacersToPadTo = 0;
                    HotlapConditions.Apply(ref configuration);
                }
                if (custom || OriginalRaceGrid.Supports(trackId))
                {
                    __result.allowRestarts = true;
                    if (custom && plugin.package.Data.raceFeatures != null)
                        configuration.penaltyMode = PenaltyMode.SpeedLimiter;
                    // Start at the selected starting grid, including original circuits.
                    configuration.startConfiguration = new RaceStartConfiguration(
                        StartOrderMode.ByLobbyOrder, StartPositionMode.StartingGrid,
                        nativeAiProof || oneLapProof ? StartTimingMode.StationaryCountdown : StartTimingMode.Immediate);
                    if (oneLapProof)
                        configuration.raceEndConditionConfig = new RaceEndConditionConfig {
                            type = RaceEndConditionType.LapRace, parameter = 1
                        };
                }
                __result.raceConfigurations[0] = configuration;
                if (nativeAiProof)
                    CircuitSuperExpand.AI.NativeAiBaselinePlugin.PrepareScenario(__result, plugin.package);
                plugin.Logger.LogInfo("Practice scenario prepared: " + trackId
                    + "; racer limit=" + __result.maximumRacerCount + "; start=" + configuration.startConfiguration.timing
                    + "; end condition=" + __result.raceConfigurations[0].raceEndConditionConfig.type
                    + "; AI padding target=" + __result.numRacersToPadTo);
            }
        }

        private static bool IsSoloHotlapScenario()
        {
            var scenario = GameStateManager.Instance?.ChosenRaceScenario;
            return scenario != null && scenario.statsAndRewardsMode == RaceScenarioStatsAndRewardsMode.Practice
                && scenario.maximumRacerCount == 1 && IsSingleLocalPracticeSession();
        }

        [HarmonyPatch(typeof(PracticePlaybackManager), "TryChooseRecording")]
        private static class PracticeGhostPlaybackPatch
        {
            private static void Postfix(PracticePlaybackManager __instance, bool __result,
                RacingTeamID playerTeamId, float playbackLapTime, RecordedRace recording)
            {
                if (!__result || !IsSoloHotlapScenario()) return;
                var hud = __instance.GetComponent<PracticeGhostDelta>() ?? __instance.gameObject.AddComponent<PracticeGhostDelta>();
                hud.SetRecording(playerTeamId, playbackLapTime, recording);
            }
        }

        [HarmonyPatch(typeof(GameFlowManager), "RunFlowTimers")]
        private static class PracticeReadyTimerPatch
        {
            // Keep native vehicle selection, but move on as soon as the driver is ready.
            private static bool Prefix()
            {
                var state = GameStateManager.Instance;
                if (state == null || state.GameState != GameState.FrontEndVehicleSelect || state.IsTransitioning
                    || !IsSoloHotlapScenario()) return true;
                var client = ConnectedClient.FindLocalClient();
                if (client == null || !client.CalcAllPlayersReadyForRace()) return true;
                GameFlowManager.ForceFinishCurrentTimer();
                return false;
            }
        }

        private static float PackagePathLength(CircuitSuperExpand.TrackFormat.TrackData data)
        {
            double length = 0;
            for (int i = 0; i < data.centreline.Length; i++)
            {
                var a = data.centreline[i]; var b = data.centreline[(i + 1) % data.centreline.Length];
                double x = b.x - a.x, z = b.z - a.z;
                length += Math.Sqrt(x * x + z * z);
            }
            return (float)length;
        }

        private void OnSceneUnloaded(Scene scene)
        {
            foreach (var connector in selectionScreens.Keys.Where(c => c == null).ToArray())
                selectionScreens.Remove(connector);
            foreach (var image in fittedPreviews.Keys.Where(i => i == null).ToArray())
                fittedPreviews.Remove(image);
            if (constructed == null || scene.handle != constructedSceneHandle) return;
            PackageTyreMarks.End();
            PrivateRearBumperResponse.Reset();
            NativePrivateAiRoutes.Forget(constructed);
            CircuitSuperExpand.AI.NativeCircuitAiPlugin.ForgetLearnedRoutes(constructed);
            if (constructedDescriptor != null && constructedDescriptor.namedPaths.Length != 0)
            {
                var path = constructedDescriptor.namedPaths[0];
                if (ReferenceEquals(path.minimapMesh, constructed.MinimapMesh)) path.minimapMesh = null;
                if (ReferenceEquals(path.minimapImage, constructed.MinimapSprite))
                {
                    Sprite preview; selectionPreviews.TryGetValue(constructedDescriptor, out preview);
                    path.minimapImage = preview;
                }
                constructedDescriptor.namedPaths[0] = path;
            }
            // The adapter's scene owner releases generated resources on unload.
            constructed = null;
            constructedDescriptor = null;
            Logger.LogInfo("Package scene unloaded; generated-scene descriptor references cleared.");
        }

        [HarmonyPatch(typeof(TrackBootstrapper), "Start")]
        private static class PackageBootstrapPatch
        {
            private static bool Prefix(TrackBootstrapper __instance)
            {
                var plugin = instance;
                var state = GameStateManager.Instance;
                if (plugin == null || state == null || state.ActiveTrackDescriptorID == null
                    || !plugin.packages.ContainsKey(state.ActiveTrackDescriptorID)) return true;
                try
                {
                    bool privateConstruction = plugin.privateTrackId != null;
                    if (!plugin.SelectPackage(state.ActiveTrackDescriptorID)) throw new InvalidOperationException("Selected package is unavailable.");
                    if (!plugin.compatible || !plugin.IsEnabled || (privateConstruction
                        ? !PrivateTrackCapability.CanUse(plugin.package, true) : !IsVerifiedLocalCircuitSession()))
                        throw new InvalidOperationException("Package construction requires an admitted private track grant or verified local Practice/Free Race.");
                    if (privateConstruction) plugin.ValidatePrivateScenario(state.ChosenRaceScenario, true);
                    if (plugin.alias == null) throw new InvalidOperationException("Package descriptor is no longer registered.");
                    if (plugin.constructed != null) throw new InvalidOperationException("Previous package scene has not unloaded; refusing overlapping construction.");
                    bool physicsOnly = privateConstruction && PrivateTrackCapability.PhysicsOnly;
                    plugin.constructed = LoadingPhases.Run("scene-geometry",plugin.CurrentId,plugin.package.Manifest.contentSha256,null,
                        ()=>ProofSceneGeometry.Apply(plugin.package.Data, __instance.gameObject.scene, physicsOnly,
                            plugin.package.Manifest.displayName, plugin.package.Manifest.trackId, online: privateConstruction));
                    plugin.constructedSceneHandle = __instance.gameObject.scene.handle;
                    plugin.constructedDescriptor = plugin.alias;
                    if (!privateConstruction || PrivateTrackCapability.IsNativeSetup)
                        NativePrivateAiRoutes.Prepare(plugin.package, plugin.constructed);
                    var path = plugin.alias.namedPaths[0];
                    path.minimapMesh = plugin.constructed.MinimapMesh;
                    path.minimapImage = plugin.constructed.MinimapSprite;
                    path.pathLength = plugin.constructed.PathLength;
                    plugin.alias.namedPaths[0] = path;
                    plugin.Logger.LogInfo("Procedural package constructed before native race bootstrap: " + plugin.CurrentId
                        + "; road vertices=" + plugin.constructed.RoadMesh.vertexCount + "; path length=" + path.pathLength);
                    if (privateConstruction)
                        PrivateTrackCapability.WriteConstruction(plugin.package, plugin.alias.sceneFileName,
                            __instance.gameObject.scene.name, path.pathID, path.pathLength, physicsOnly);
                    PackageTyreMarks.Begin(plugin.constructed);
                    return true;
                }
                catch (Exception error)
                {
                    plugin.Logger.LogError("Package scene construction refused; returning to offline menu: " + error);
                    state.FlowToFrontEndOffline();
                    return false;
                }
            }
        }
    }
}
