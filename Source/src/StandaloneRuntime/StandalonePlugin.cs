using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using BepInEx;
using CircuitSuperstars;
using HarmonyLib;
using Newtonsoft.Json;
using PlayFab;
using UnityEngine;
using GameFileSystem = CircuitSuperstars.FileSystem;

namespace CircuitSuperExpand.StandaloneRuntime
{
    [BepInPlugin("local.circuitsuperexpand.standalone", "Circuit Super Expand Private Runtime", "0.9.55")]
    public sealed partial class StandalonePlugin : BaseUnityPlugin
    {
        private const string MainHash = "f171fdbdf51ae449bb366e6e32a590ce6c1e7f0bce4a802a7b511fabf45e4dcd";
        private const string Company = "CircuitSuperExpand.Standalone";
        private const string Product = "CircuitSuperstars-standalone-dev";
        private static string PlatformId { get { return context.instanceId == "main"
            ? "cse-" + context.profileId : "cse-" + context.instanceId + "." + context.profileId; } }
        private static readonly Regex SafeId = new Regex(@"\A[A-Za-z0-9][A-Za-z0-9_-]{0,63}\z", RegexOptions.CultureInvariant);
        private static StandalonePlugin instance;
        private static Context context;
        private static string evidence;
        private static string runtimeHash;
        private static int steamInitializationCalls;
        private static int unexpectedSteamCalls;
        private static bool playerJoined;
        private static bool initialized;
        private static readonly bool TelemetryEnabled=Environment.GetEnvironmentVariable("CSE_TELEMETRY_DISABLED")!="1";
        public static bool IsVerifiedPrivateRuntime { get { return initialized && context != null && steamInitializationCalls == 0 && unexpectedSteamCalls == 0; } }
        public static string EvidenceDirectory { get { return IsVerifiedPrivateRuntime ? evidence : null; } }
        public static string PrivateTrackId { get { return context != null && CanUsePrivateTrack(context.privateTrackId, context.privateTrackContentSha256, false) ? context.privateTrackId : null; } }
        public static bool IsNativePrivateSetup { get { return IsVerifiedPrivateRuntime&&context.privateLive&&context.privateNativeSetup; } }
        public static string[] PrivateTrackIds
        { get { return IsNativePrivateSetup&&context.privateTrackCatalogue!=null ? Array.ConvertAll(context.privateTrackCatalogue,t=>t.trackId) : PrivateTrackId==null?new string[0]:new[]{PrivateTrackId}; } }
        // Retain catalogue metadata while the empty live server cancels its race.
        // This does not grant admission or authorize any track construction.
        public static bool PrivateRoomCanRetainTrack
        {
            get
            {
                return IsVerifiedPrivateRuntime && IsPrivateLiveServer && instance != null
                    && instance.liveStarted && !instance.liveStopping && Mirror.NetworkServer.active && !Mirror.NetworkClient.active
                    && instance.roomAuthenticator != null && instance.roomAuthenticator.AcceptedCount == 0
                    && CanUsePrivateTrack(context.privateTrackId, context.privateTrackContentSha256, false);
            }
        }
        public static bool CanUsePrivateTrack(string trackId, string contentSha256, bool requireAdmission)
        {
            if (!IsVerifiedPrivateRuntime || string.IsNullOrEmpty(trackId))return false;
            bool granted = false;
            if (context.privateNativeSetup && context.privateTrackCatalogue != null)
            {
                foreach (var track in context.privateTrackCatalogue)
                    if (track.trackId == trackId && track.contentSha256 == contentSha256) { granted = true; break; }
            }
            else granted = trackId == context.privateTrackId && contentSha256 == context.privateTrackContentSha256;
            if(!granted)return false;
            bool live = context.privateLive && (context.mode == "private-server" || context.mode == "private-client"
                || (context.privateOnlineMenu && instance != null && instance.onlineAttached));
            if (!live && (!context.privateRaceProbe || !context.mode.StartsWith("admission-", StringComparison.Ordinal)
                || !UnityEngine.Application.isBatchMode)) return false;
            if (!requireAdmission) return true;
            if (instance == null || instance.roomAuthenticator == null) return false;
            return context.mode == "admission-server" || context.mode == "private-server"
                ? Mirror.NetworkServer.active && !Mirror.NetworkClient.active
                    && (live ? instance.roomAuthenticator.AcceptedCount >= 1 : instance.roomAuthenticator.AcceptedCount == 2)
                : !Mirror.NetworkServer.active && Mirror.NetworkClient.active && instance.roomAuthenticator.ClientAccepted
                    && (ClientConnectionManager.Instance.ConnectionState == ClientConnectionState.RemoteGame || LoadingAssignedCar);
        }
        public static bool VerifyCircuitRuntime(string path)
        {
            if (!IsVerifiedPrivateRuntime || !Same(path, Path.Combine(Paths.GameRootPath,
                "BepInEx", "plugins", "CircuitSuperExpand", "CircuitSuperExpand.RuntimeIntegration.dll"))) return false;
            NoLinks(path);
            using (var stream = File.OpenRead(path))
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant() == context.expectedCircuitRuntimeSha256;
        }
        private static readonly PrivateServiceTransport transport = new PrivateServiceTransport();
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private double readyAt = -1;
        private bool recorded;
        private bool headlessIntroHandled;
        private double nextProgressAt;
        private static int recordedGameMessages;
        private static readonly NativeExceptionCounter nativeExceptions = new NativeExceptionCounter();
        private static int nativeGameExceptions => nativeExceptions.Total;
        private static bool writingLateExceptionEvidence;
        private sealed class PrivateTrackGrant {public string trackId {get;set;} public string contentSha256 {get;set;} }

        private sealed class Context
        {
            public int schemaVersion { get; set; }
            public string runId { get; set; }
            public string instanceId { get; set; }
            public string gameDirectory { get; set; }
            public string profileId { get; set; }
            public string displayName { get; set; }
            public string profileDirectory { get; set; }
            public string evidenceDirectory { get; set; }
            public string companyName { get; set; }
            public string productName { get; set; }
            public string mode { get; set; }
            public string expectedMainAssemblySha256 { get; set; }
            public string expectedRuntimeSha256 { get; set; }
            public string expectedCircuitRuntimeSha256 { get; set; }
            public string handlingProfile { get; set; }
            public string handlingSha256 { get; set; }
            public string privateSessionDirectory { get; set; }
            public string privateContentFingerprint { get; set; }
            public bool privateInvitation { get; set; }
            public bool privateRaceProbe { get; set; }
            public bool privateOriginalGridProbe { get; set; }
            public string privateTrackId { get; set; }
            public string privateTrackContentSha256 { get; set; }
            public bool privateLive { get; set; }
            public bool privateHeadlessClient { get; set; }
            public bool privateLiveTest { get; set; }
            public bool privateReceiptHost { get; set; }
            public bool privateOnlineMenu { get; set; }
            public bool steamExpand { get; set; }
            public string privateMenuControlFile { get; set; }
            public bool privateNativeSetup {get;set;}
            public PrivateTrackGrant[] privateTrackCatalogue {get;set;}
            public bool aiBenchmarkMuted {get;set;}
            public string aiBenchmarkDesktop {get;set;}
            public bool sharedAiBenchmark {get;set;}
            public string aiBatchId {get;set;}
            public string aiBatchJobId {get;set;}
            public string aiSnapshotDirectory {get;set;}
            public string aiSnapshotContentSha256 {get;set;}
            public string aiTrackId {get;set;}
            public string expectedAiBootstrapSha256 {get;set;}
        }

        private void Awake()
        {
            instance = this;
            try
            {
                ReadContext();
                LoadRacerName();
                if (GameFileSystem.Interface != null || AppBoot.IsBootComplete)
                    throw new InvalidOperationException("Private adapter loaded after game initialization.");
                if (context.aiBenchmarkMuted)
                {
                    Application.runInBackground = true;
                    ApplyBenchmarkWindow();
                    ApplyLaunchAudio();
                }
                InstallPatches();
#if CSE_GAME_CAMERA_CHECKS
                InstallPreviewCaptureNetworkGuard();
#endif
                LogFileWriter.RegisterLogCallback(RecordGameMessage);
                // Let PlayFabHttp initialize its update pump on the first request.
                // Eager initialization would leave queued rejection callbacks idle.
                PluginManager.SetPlugin(transport, PluginContract.PlayFab_Transport);
                initialized = true;
                Logger.LogInfo("Private platform installed: local identity, isolated saves, no Steam initialization, rejecting PlayFab transport.");
            }
            catch (Exception error) { Fail(error); }
        }

        private static void ReadContext()
        {
            string contextPath = Environment.GetEnvironmentVariable("CSE_STANDALONE_CONTEXT");
            if (string.IsNullOrEmpty(contextPath)) throw new InvalidOperationException("Launch with Play-CircuitSuperstars.cmd; context is missing.");
            NoLinks(contextPath);
            var candidate = JsonConvert.DeserializeObject<Context>(File.ReadAllText(contextPath));
            string root = Path.GetFullPath(Path.Combine(Paths.GameRootPath, ".."));
            string instanceId = candidate?.instanceId ?? "main";
            bool isMain = instanceId == "main";
            string expectedProduct = isMain ? Product : "CircuitSuperstars-standalone-" + instanceId;
            bool instanceRoot = isMain ? Path.GetFileName(root) == "standalone"
                : Path.GetFileName(root) == instanceId
                    && Path.GetFileName(Path.GetDirectoryName(root)) == "instances"
                    && Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(root))) == "standalone";
            if (candidate == null || candidate.schemaVersion != 1
                || !Regex.IsMatch(instanceId, @"\A[a-z0-9][a-z0-9_-]{0,39}\z")
                || instanceId == "dev" || !instanceRoot
                || !SafeId.IsMatch(candidate.profileId ?? "")
                || string.IsNullOrWhiteSpace(candidate.displayName) || candidate.displayName.Length > 25
                || candidate.displayName.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0
                || (candidate.mode != "boot-probe" && candidate.mode != "local" && candidate.mode != "server-probe"
                    && candidate.mode != "admission-server" && candidate.mode != "admission-client"
                    && candidate.mode != "private-server" && candidate.mode != "private-client")
                || !Same(candidate.gameDirectory, Paths.GameRootPath)
                || !Same(Paths.GameRootPath, Path.Combine(root, "game"))
                || !Same(candidate.profileDirectory, Path.Combine(root, "profiles", candidate.profileId))
                || !Within(Path.Combine(root, "runs"), candidate.evidenceDirectory)
                || !Same(contextPath, Path.Combine(candidate.evidenceDirectory, "context.json"))
                || candidate.companyName != Company || candidate.productName != expectedProduct
                || Application.companyName != Company || Application.productName != expectedProduct
                || candidate.expectedMainAssemblySha256 != MainHash)
                throw new InvalidOperationException("Private launch context or native Unity identity is invalid.");
            string nativePath = Application.persistentDataPath.Replace('\\', '/').TrimEnd('/');
            if (!nativePath.EndsWith("/" + Company.Replace('.', '_') + "/" + expectedProduct, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Native Unity save identity is not isolated.");
            NoLinks(candidate.profileDirectory); NoLinks(candidate.evidenceDirectory); NoLinks(Application.persistentDataPath);
            // BepInEx loads the entrypoint-patched assembly from memory. Bind its
            // original MVID and the verified on-disk source, rather than requiring
            // Assembly.Location (empty for Assembly.Load(byte[])).
            var liveAssembly = typeof(AppBoot).Assembly;
            string assembly = Path.Combine(Paths.GameRootPath, "circuit-superstars_Data", "Managed", "Assembly-CSharp.dll");
            NoLinks(assembly);
            if (liveAssembly.ManifestModule.ModuleVersionId != new Guid("4653df00-362e-424b-8431-8a37ac7cd9a4"))
                throw new InvalidOperationException("Unexpected live game module identity.");
            using (var stream = File.OpenRead(assembly))
            using (var sha = SHA256.Create())
                if (BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant() != MainHash)
                    throw new InvalidOperationException("Unsupported game assembly.");
            if (!string.IsNullOrEmpty(liveAssembly.Location) && !Same(liveAssembly.Location, assembly))
                throw new InvalidOperationException("Game assembly loaded from another installation.");
            string runtime = typeof(StandalonePlugin).Assembly.Location;
            if (!Same(runtime, Path.Combine(Paths.GameRootPath, "BepInEx", "plugins", "Standalone", "CircuitSuperExpand.StandaloneRuntime.dll")))
                throw new InvalidOperationException("Private runtime loaded from another installation.");
            NoLinks(runtime);
            using (var stream = File.OpenRead(runtime))
            using (var sha = SHA256.Create())
                runtimeHash = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
            if (runtimeHash != candidate.expectedRuntimeSha256)
                throw new InvalidOperationException("Private runtime differs from the verified launch build.");
            candidate.instanceId = instanceId;
            ValidateSharedAiBenchmark(root,candidate);
            context = candidate;
            evidence = candidate.evidenceDirectory;
            if (candidate.aiBenchmarkMuted && (candidate.mode != "local" || candidate.profileId != "ai-benchmark"&&!candidate.sharedAiBenchmark
                || Application.isBatchMode || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CSE_AI_BENCHMARK_REQUEST"))))
                throw new InvalidOperationException("Benchmark mute requires an owned interactive AI benchmark.");
            if(candidate.privateOnlineMenu && (candidate.mode!="local" || Application.isBatchMode
                || !PrivateRoomTicket.IsHex(candidate.runId,32)
                || !Same(candidate.privateMenuControlFile,Path.Combine(evidence,"online-controller.json"))))
                throw new InvalidOperationException("In-game Online controls require an owned interactive launch.");
            Directory.CreateDirectory(context.profileDirectory);
            if (context.mode.StartsWith("admission-", StringComparison.Ordinal))
            {
                string standaloneRoot = Path.GetDirectoryName(Path.GetDirectoryName(root));
                if (isMain || !Application.isBatchMode
                    || !Within(Path.Combine(standaloneRoot, "labs"), context.privateSessionDirectory)
                    || !PrivateRoomTicket.IsHex(context.privateContentFingerprint, 64))
                    throw new InvalidOperationException("Private admission probe requires a separate headless lab instance.");
                NoLinks(context.privateSessionDirectory);
            }
            ValidatePrivateLiveContext(root, isMain);
            if(context.privateNativeSetup)ValidatePrivateTrackCatalogue();
            if (!string.IsNullOrEmpty(context.privateTrackId) || !string.IsNullOrEmpty(context.privateTrackContentSha256))
            {
                if ((!context.privateLive && (!context.privateRaceProbe || !context.mode.StartsWith("admission-", StringComparison.Ordinal)))
                    || !Regex.IsMatch(context.privateTrackId ?? "", @"\Acse\.[a-z0-9][a-z0-9.-]{2,63}\z")
                    || !PrivateRoomTicket.IsHex(context.privateTrackContentSha256, 64))
                    throw new InvalidOperationException("Invalid private circuit capability.");
                string track = Path.Combine(Paths.GameRootPath, "BepInEx", "plugins", "CircuitSuperExpand", "tracks", context.privateTrackId, "track.json");
                NoLinks(track);
                using (var stream = File.OpenRead(track))
                using (var sha = SHA256.Create())
                    if (BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant() != context.privateTrackContentSha256)
                        throw new InvalidOperationException("Selected private circuit differs from verified launch bytes.");
            }
        }

        private static void InstallPatches()
        {
            var harmony = new Harmony("local.circuitsuperexpand.standalone");
            InstallSharedAiBenchmark(harmony);
            InstallDedicatedServerAudio(harmony);
            if (!Application.isBatchMode)
            {
                harmony.CreateClassProcessor(typeof(RaceHudRow.ViewportPatch)).Patch();
                SplitScreenMinimap.Install(harmony);
                harmony.CreateClassProcessor(typeof(PitStandingsBadge.FinishPriorityPatch)).Patch();
                if (context.mode == "local") InstallRacerNameMenu(harmony);
            }
            InstallAiDriverNames(harmony);
            InstallChampionshipTeams(harmony);
            InstallPitStrategy(harmony);
            if (!Application.isBatchMode && !IsPrivateLiveServer && !context.privateHeadlessClient && workerPrefs==null)
            {
                InstallDaylightMenu(harmony);
                harmony.Patch(AccessTools.Method(typeof(RaceUI), "Start"),
                    postfix: new HarmonyMethod(typeof(StandalonePlugin), nameof(TrackRaceMenu)));
                Patch(harmony, typeof(FireUI.FireUIRootInputReceiver), "UpdateFloatInput", nameof(NativeMenuAxis));
                Patch(harmony, typeof(FireUI.FireUIRootInputReceiver), "UpdateBoolInput", nameof(NativeMenuButton));
            }
            HandlingRuntime.Initialize(harmony, context.handlingProfile, context.handlingSha256, evidence);
            Patch(harmony, typeof(SteamManager), "get_Initialized", nameof(SteamUnavailable));
            foreach (string name in new[] { "Awake", "OnEnable", "Update", "OnDestroy" })
                Patch(harmony, typeof(SteamManager), name, nameof(Skip));
            // Trap unexpected paths instead of fabricating a logged-in Steam user.
            Patch(harmony, typeof(Steamworks.SteamAPI), "Init", nameof(UnexpectedSteamInitialization));
            var interop = typeof(Steamworks.SteamAPI).Assembly.GetType("Steamworks.InteropHelp", true);
            Patch(harmony, interop, "TestIfAvailableClient", nameof(UnexpectedSteamApi));
            Patch(harmony, typeof(PcUserMapper), "EstablishSteamUser", nameof(Skip));
            Patch(harmony, typeof(PcUserMapper), "LogSteamUserIntoPrimaryPlayer", nameof(LoginPrivatePlayer));
            Patch(harmony, typeof(AppPlatformInit), "SteamInit", nameof(Skip));
            Patch(harmony, typeof(AppPlatformDetails), "CalcAppIdentifier", nameof(SetPrivateAppIdentifier));
            Patch(harmony, typeof(PlayFabShared), "OnAppBoot", nameof(InitializePrivateServices));
            Patch(harmony, typeof(AchievementDatabase), "OnAppBoot", nameof(Skip));
            // Standalone diagnostics stay in our local evidence logs. The stock
            // crash reporter collects Steam login metadata before uploading.
            Patch(harmony, typeof(CustomBacktraceConfiguration), "Start", nameof(Skip));
            var backtrace = Assembly.Load("Backtrace.Unity").GetType("Backtrace.Unity.BacktraceClient", true);
            Patch(harmony, backtrace, "Awake", nameof(Skip));
            Patch(harmony, backtrace, "Refresh", nameof(Skip));
            Patch(harmony, backtrace, "SendReport", nameof(Skip));
            Patch(harmony, typeof(DlcManager), "OnAppBoot", nameof(InitializeBaseContent));
            // The same adapter must be ready for cached-player login before stage 3.
            InitializeBaseContent();
            OriginalGameResourceFixes.Install(harmony);
            if (!Application.isBatchMode) ReplaySaveQueue.Install(harmony);
            if (!Application.isBatchMode) RacePointsAudio.Install(harmony);
            if (!Application.isBatchMode && !context.aiBenchmarkMuted && !EditorGridLaunch && Application.platform == RuntimePlatform.WindowsPlayer)
                LoadingIndicator.Install(harmony);
            if(TelemetryEnabled)InstallPerformanceObservation(harmony);
            // The guest's UDP bridge is local, but the authoritative server is remote.
            OriginalGameNetcodeFixes.Install(() => context?.privateLive == true,
                () => context?.privateLive == true && instance?.liveConfiguration?.steamRelay != true
                    ? instance?.liveConfiguration?.address : null);
            PrivateRaceSnapshots.Install(harmony, () => context?.privateLive == true || IsOriginalGridProbe);
            PrivateServerTrafficAuthority.Install(harmony, () => IsPrivateLiveServer, PrivateLagProtection.Protects);
            PrivatePhysicsReconciliation.Install(() => context != null && context.privateLive);
            PrivateCorrectionSmoothing.Install(harmony);
            PrivateAiWheelPresentation.Install(harmony);
            if (TelemetryEnabled)
            {
                PrivatePhysicsDiagnostics.Install(() => context != null && context.privateLive, evidence);
                PrivateMantraGuestTrace.Install(harmony, evidence, () => instance.IsPrivateNativeHost);
            }
            InstallTopGearOfflinePatches(harmony);
            if (!Application.isBatchMode)
                Patch(harmony, typeof(SplashScreenManager), "Start", nameof(InstallStefGamesSplash));
            RaceMenuTerminology.Install(harmony);
            harmony.CreateClassProcessor(typeof(TournamentGridOrder)).Patch();
            DrivingCameraFeature.Install(harmony, context.profileDirectory, message => instance.Logger.LogInfo(message));
            if (!Application.isBatchMode && !context.privateLiveTest && !context.privateRaceProbe)
                SteeringFeature.Install(harmony, context.profileDirectory, message => instance.Logger.LogInfo(message));
            var fs = typeof(GameFileSystem).GetNestedType("DotNetFileSystem", BindingFlags.NonPublic);
            Patch(harmony, fs, "MakePlatformPath", nameof(PrivatePath));
            Patch(harmony, typeof(GameFileSystem), "StandaloneGetPersistentDataPath", nameof(PrivatePersistentPath));
            // The stock frontend restarts its scene when its blur render texture
            // is unavailable. A no-graphics server has no render texture by design.
            // Keep this presentation workaround out of every interactive launch.
            if ((context.mode == "server-probe" || context.mode.StartsWith("admission-", StringComparison.Ordinal)
                || context.privateLive) && Application.isBatchMode)
                Patch(harmony, typeof(GameStateManager), "CheckTranslucentImageError", nameof(Skip));
            if (context.mode == "admission-server") InstallAdmissionServerPatches(harmony);
            if (context.mode == "admission-client")
                Patch(harmony, typeof(CircuitSuperstars.ScenarioSetupUi.NormalRaceScenarioDesigner), "OnEnable", nameof(SelectAdmissionProfileContext));
            if (context.mode.StartsWith("admission-", StringComparison.Ordinal))
                FireUI.FireUIRootInputReceiver.IgnoreInputPredicates.Add(IgnoreAdmissionMenuInput);
            if (context.privateRaceProbe) InstallPrivateRaceProbePatches(harmony);
            if (context.privateLive) InstallPrivateLivePatches(harmony);
            if (context.privateOnlineMenu) InstallPrivateOnlineMenuPatches(harmony);
        }

        private static bool IgnoreAdmissionMenuInput()
        { return Application.isBatchMode && context != null && context.mode.StartsWith("admission-", StringComparison.Ordinal); }

        private static bool SelectAdmissionProfileContext()
        {
            // The outgoing menu clears its profile scope during the transition.
            // Bind the incoming private designer at activation, after that clear.
            if (LocalPlayerManager.States[0].Mode != LocalPlayerMode.Joined)
                throw new InvalidOperationException("Private designer has no joined local player.");
            LocalPlayerManager.SetProfileContextPlayer(1);
            return true;
        }

        private static void Patch(Harmony harmony, Type type, string method, string prefix)
        {
            var target = type == null ? null : AccessTools.Method(type, method);
            if (target == null) throw new MissingMethodException(type?.FullName ?? "missing type", method);
            harmony.Patch(target, prefix: new HarmonyMethod(typeof(StandalonePlugin), prefix));
        }
        private static bool Skip() { return false; }
        private static bool SteamUnavailable(ref bool __result) { __result = false; return false; }
        private static bool UnexpectedSteamInitialization()
        {
            steamInitializationCalls++;
            throw new InvalidOperationException("Unexpected Steam initialization in private runtime.");
        }
        private static bool UnexpectedSteamApi()
        {
            unexpectedSteamCalls++;
            throw new InvalidOperationException("Unexpected Steam API use in private runtime.");
        }
        private static bool SetPrivateAppIdentifier()
        {
            AccessTools.PropertySetter(typeof(AppPlatformDetails), "Branch").Invoke(null, new object[] { "cse-private-v1" });
            AccessTools.PropertySetter(typeof(AppPlatformDetails), "AppIdentifier").Invoke(null, new object[] { "cse_private_v1_" + Application.version });
            return false;
        }
        private static bool InitializePrivateServices()
        {
            PlayFabSettings.TitleId = "CSEPRIVATE";
            var complete = AccessTools.Method(typeof(PlayFabTitleData), "OnTitleDataComplete");
            if (complete == null) throw new MissingMethodException("PlayFabTitleData.OnTitleDataComplete");
            complete.Invoke(null, new object[] { new Dictionary<string, string>() });
            return false;
        }
        private static bool InitializeBaseContent()
        {
            var field = AccessTools.Field(typeof(DlcManager), "dlcCheck");
            if (field == null) throw new MissingFieldException("DlcManager.dlcCheck");
            field.SetValue(null, new BaseContent());
            return false;
        }
        private static bool LoginPrivatePlayer()
        {
            LocalPlayerManager.States[0].Mode = LocalPlayerMode.LoggingIn;
            PlayFabClientLogin.LoginAsync(new PrivateIdentity(), (id, player) => {
                var state = LocalPlayerManager.States[0];
                state.SetPlatformUser(player.platformId, player.displayName, false);
                state.PlayFabID = id;
                state.Mode = LocalPlayerMode.Joined;
                state.SetAllPermissions(true);
                AppSettings.LoadSettings(player);
                PlayFabClientPlayerCache.MarkPlayerCacheDirty(id);
                playerJoined = true;
                instance.Logger.LogInfo("Private local player joined: " + context.profileId);
            });
            return false;
        }
        private sealed class PrivateIdentity : IPlayFabAuthenticationProvider
        {
            public void LoginToPlayFabAsync(Action<PlayFabLoginResult> callback)
            {
                callback(new PlayFabLoginResult { platformID = PlatformId, userName = context.displayName });
            }
            public bool Update() { return false; }
        }
        private sealed class BaseContent : DlcManager.IPlatformDlcGrantCheck
        {
            public void OnAppBoot(Action changed) { }
            public bool IsTriviaGranted() { return true; }
            public bool IsTopGearPaidGranted() { return true; }
            public bool IsCarPack1_60sGp_Granted() { return false; }
            public bool IsCarPack1_80sGp_Granted() { return false; }
            public bool IsCarPack1_Eurotruck_Granted() { return false; }
            public bool IsCarPack1_GT_Granted() { return false; }
            public void ValidateInventoryDuringLogin(string platformId, List<string> inventory)
            {
                DlcInventoryUtil.HandleTriviaInventory(true, inventory);
                DlcInventoryUtil.HandleTopGearPaidInventory(true, inventory);
            }
        }
        private static bool PrivatePath(string user, string path, ref string __result)
        {
            string root = Path.GetFullPath(context.profileDirectory);
            string target = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(root, user ?? "", path));
            if (!Same(root, target) && !Within(root, target)) throw new IOException("Save path escaped the private profile.");
            NoLinks(target);
            __result = target;
            return false;
        }
        private static bool PrivatePersistentPath(ref string __result)
        { __result = context.profileDirectory; return false; }

        private static void RecordGameMessage(string message, string stack, LogType type)
        {
            if (type == LogType.Exception)
            {
                nativeExceptions.Record();
                // Application.Quit still invokes native close callbacks after the
                // normal completion receipt. A later exception revokes that pass.
                if (instance != null && instance.recorded && !writingLateExceptionEvidence &&
                    (context?.privateLive == true ? instance.liveStoppedReceiptWritten : TelemetryEnabled))
                {
                    writingLateExceptionEvidence = true;
                    try
                    {
                        string error = TelemetryEnabled ? "Native game exception after completion: " + message + "\n" + (stack ?? "")
                            : "Native game exception after completion.";
                        InvalidateCompletedResult(error);
                        if (context != null && context.privateLive)
                        {
                            instance.liveStopSucceeded = false;
                            instance.liveStopReason = error;
                            instance.WritePrivateLiveStoppedReceipt();
                            instance.WritePrivateLiveStatus(true);
                        }
                    }
                    catch { /* Never recursively log from the Unity log callback. */ }
                    finally { writingLateExceptionEvidence = false; }
                }
            }
            if (!TelemetryEnabled || evidence == null || recordedGameMessages++ >= 2000) return;
            try {
                File.AppendAllText(Path.Combine(evidence, "game-events.log"),
                    DateTime.UtcNow.ToString("o") + " " + type + " " + message + "\n" + (stack ?? "") + "\n");
            } catch { /* A log sink must not recursively throw into Unity's log handler. */ }
        }

        private static void InvalidateCompletedResult(string error)
        {
            if (evidence == null) return;
            // Reuse the completed snapshot: querying Unity during teardown (or
            // a background-thread log callback) can itself be invalid.
            string path = Path.Combine(evidence, "boot-result.json");
            var result = File.Exists(path)
                ? JsonConvert.DeserializeObject<Dictionary<string, object>>(File.ReadAllText(path))
                : new Dictionary<string, object>();
            result["status"] = "failed";
            result["error"] = error;
            result["nativeGameExceptions"] = nativeGameExceptions;
            result["steamInitializationCalls"] = steamInitializationCalls;
            result["unexpectedSteamCalls"] = unexpectedSteamCalls;
            result["lateNativeException"] = true;
            result["utc"] = DateTime.UtcNow.ToString("o");
            WriteAdmissionFile(path, result);
        }

        private void OnApplicationQuit()
        {
            ReplaySaveQueue.Flush();
            HandlingRuntime.FlushReceipts();
            workerPrefs?.Save();
            liveFiles?.Complete(250);
            if (TelemetryEnabled)
            {
                PrivateMantraGuestTrace.Shutdown();
                PrivatePhysicsDiagnostics.Shutdown();
                FinishSlipstreamObservation();
            }
        }

        private float nextPadCheck;
        private bool padReported, padError;
        private Rewired.Joystick lastPad;

        // Direct solo practice skips the controller-join UI. Let Rewired finish
        // detection, including late wireless reconnects. Never move another driver's pad.
        private void CheckHotlapPad()
        {
            if(context.instanceId!="hotlap" || context.mode!="local" || context.profileId!="ai-benchmark"
                || context.aiBenchmarkMuted || Application.isBatchMode || !playerJoined
                || Time.unscaledTime<nextPadCheck) return;
            nextPadCheck=Time.unscaledTime+.5f;
            try
            {
                if(!Rewired.ReInput.isReady) return;
                var seats=LocalPlayerManager.States;
                var driver=seats[0];
                if(driver.Mode!=LocalPlayerMode.Joined || driver.RewiredPlayer==null) return;
                foreach(var other in seats)
                    if(other!=driver && other.Mode==LocalPlayerMode.Joined) return;
                var controls=driver.RewiredPlayer.controllers;
                Rewired.Joystick pad=null;
                foreach(var stick in controls.Joysticks)
                    if(stick.GetTemplate<Rewired.IGamepadTemplate>()!=null) { pad=stick; break; }
                bool assigned=false;
                if(pad==null)
                {
                    foreach(var stick in Rewired.ReInput.controllers.Joysticks)
                    {
                        if(stick.GetTemplate<Rewired.IGamepadTemplate>()==null) continue;
                        pad=stick;
                        break;
                    }
                    if(pad!=null)
                    {
                        controls.AddController(pad,true);
                        assigned=true;
                    }
                }
                if(!padReported || lastPad!=pad || assigned)
                {
                    Logger.LogInfo("Solo hotlap input: "+(pad==null ? "waiting for a gamepad" :
                        pad.name+" player 1, assigned="+assigned+", maps="+controls.maps.GetMaps(pad).Count)
                        +", detected="+Rewired.ReInput.controllers.Joysticks.Count+", focus="+Application.isFocused);
                    lastPad=pad;
                    padReported=true;
                }
            }
            catch(Exception e)
            {
                if(!padError) Logger.LogWarning("Solo hotlap gamepad check: "+e.Message);
                padError=true;
            }
        }

        private void Update()
        {
            if (context == null) return;
            CheckHotlapPad();
            ReplaySaveQueue.Pump();
            HandlingRuntime.PumpReceipts();
            UpdateDaylight();
            if (!DayMenuInput()) TeamMenuInput();
#if CSE_GAME_CAMERA_CHECKS
            if (RunIsolatedDrivingCameraChecks()) return;
#endif
            if (TelemetryEnabled)
            {
                PrivatePhysicsDiagnostics.Update();
                ObserveSlipstream();
                ObservePerformance();
            }
            try
            {
                ApplyLaunchAudio();
                if (steamInitializationCalls != 0 || unexpectedSteamCalls != 0)
                    throw new InvalidOperationException("A remaining Steam call was detected.");
                if(context.privateOnlineMenu)
                {
                    UpdatePrivateOnlineMenu();
                    if(onlineAttached)
                    {
                        bool attachedJoined=playerJoined&&LocalPlayerManager.States[0].Mode==LocalPlayerMode.Joined;
                        UpdatePrivateLiveSession(attachedJoined);return;
                    }
                }
                if (recorded) return;
                if (!headlessIntroHandled && (Application.isBatchMode || EditorGridLaunch) && Time.frameCount > 3)
                {
                    headlessIntroHandled = true;
                    bool finished = UnityEngine.Rendering.SplashScreen.isFinished;
                    RecordGameMessage("Headless intro state before stop: " + finished, null, LogType.Log);
                    // The stock client waits for rendered splash completion even
                    // with -nographics. End only that intro in the headless probe.
                    if (!finished) UnityEngine.Rendering.SplashScreen.Stop(UnityEngine.Rendering.SplashScreen.StopBehavior.StopImmediate);
                }
                if (!liveStarted && clock.Elapsed.TotalSeconds >= nextProgressAt)
                {
                    nextProgressAt = clock.Elapsed.TotalSeconds + 5;
                    File.WriteAllText(Path.Combine(evidence, "startup-progress.json"), JsonConvert.SerializeObject(new {
                        frame = Time.frameCount, seconds = clock.Elapsed.TotalSeconds,
                        splashFinished = UnityEngine.Rendering.SplashScreen.isFinished,
                        appBootComplete = AppBoot.IsBootComplete, playerJoined,
                        gameState = GameStateManager.Instance == null ? null : GameStateManager.Instance.GameState.ToString(),
                        stateValid = GameStateManager.Instance != null && GameStateManager.Instance.IsGameStateValid,
                        transitioning = GameStateManager.Instance != null && GameStateManager.Instance.IsTransitioning,
                        gameFlowPresent = GameFlowManager.GameFlow != null,
                        serverActive = Mirror.NetworkServer.active, clientActive = Mirror.NetworkClient.active
                    }, Formatting.Indented));
                }
                bool joined = playerJoined && LocalPlayerManager.States[0].Mode == LocalPlayerMode.Joined
                    && LocalPlayerManager.States[0].PlatformUserId == PlatformId;
                if (AppBoot.IsBootComplete && joined) RecordTopGearContent();
                if (context.privateLive)
                {
                    UpdatePrivateLiveSession(joined);
                    return;
                }
                if (context.mode.StartsWith("admission-", StringComparison.Ordinal))
                {
                    UpdateAdmissionProbe(joined);
                    return;
                }
                if (context.mode == "server-probe")
                {
                    UpdateServerProbe(joined);
                    return;
                }
                if (AppBoot.IsBootComplete && joined)
                {
                    if (readyAt < 0) readyAt = clock.Elapsed.TotalSeconds;
                    if (clock.Elapsed.TotalSeconds - readyAt < 3) return;
                    WriteResult("passed", null);
                    recorded = true;
                    Logger.LogInfo("Standalone boot probe passed. This does not establish race or multiplayer readiness.");
                    if (context.mode == "boot-probe") Application.Quit(0);
                }
                else if (PrivateLoadingTimeout.BootExpired(context.mode, context.sharedAiBenchmark, clock.Elapsed.TotalSeconds))
                    throw new TimeoutException("Private boot did not establish both game boot and player login.");
            }
            catch (Exception error)
            {
                if (context.privateLive) HandlePrivateLiveFailure(error);
                else Fail(error);
            }
        }
        private static void WriteResult(string status, string error)
        {
            if (evidence == null) return;
            if (status == "passed" && nativeGameExceptions != 0)
            {
                status = "failed";
                error = error ?? (TelemetryEnabled ? "Native game exceptions were recorded. Inspect game-events.log."
                    : "Native game exceptions were recorded.");
            }
            var state = LocalPlayerManager.States != null && LocalPlayerManager.States.Length > 0 ? LocalPlayerManager.States[0] : null;
            var result = new {
                schemaVersion = 1, status, error, context.mode, context.profileId, context.instanceId,
                context.sharedAiBenchmark,context.aiBatchId,context.aiBatchJobId,context.aiTrackId,
                context.aiSnapshotDirectory,context.aiSnapshotContentSha256,context.expectedAiBootstrapSha256,
                pid = Process.GetCurrentProcess().Id, appBootComplete = AppBoot.IsBootComplete,
                privatePlayerJoined = playerJoined && state != null && state.Mode == LocalPlayerMode.Joined,
                platformUserId = state?.PlatformUserId, localCachePlayerId = state?.PlayFabID,
                context.gameDirectory, context.profileDirectory, nativePersistentDataPath = Application.persistentDataPath,
                Application.companyName, Application.productName,
                steamInitializationCalls, unexpectedSteamCalls,
                nativeGameExceptions,
                playFabTransport = "rejecting-no-network", rejectedPlayFabRequests = transport.RejectedRequests,
                mainAssemblySha256 = MainHash, mainAssemblyMvid = typeof(AppBoot).Assembly.ManifestModule.ModuleVersionId,
                runtimeAssemblySha256 = runtimeHash,
                mainAssemblyLoadedFromMemory = string.IsNullOrEmpty(typeof(AppBoot).Assembly.Location),
                bootstrapEntrypoint = "Assembly-CSharp.dll/AppBoot.OnLoad", utc = DateTime.UtcNow.ToString("o"),
                limitations = "Boot and private login only; race, Steam-closed launch, multiplayer and Internet reachability require separate tests. SDK transport replacement is not a process firewall."
            };
            string path = Path.Combine(evidence, "boot-result.json");
            WriteAdmissionFile(path, result);
        }
        private static void Fail(Exception error)
        {
            instance?.Logger.LogError("Private standalone runtime refused: " + error);
            try { WriteResult("failed", error.ToString()); } catch { }
            Process.GetCurrentProcess().Kill();
        }
        private static bool Same(string a, string b)
        { return a != null && b != null && string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase); }
        private static bool Within(string root, string path)
        { return root != null && path != null && Path.GetFullPath(path).StartsWith(Path.GetFullPath(root).TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase); }
        private static void NoLinks(string path)
        {
            for (var current = new DirectoryInfo(Path.GetFullPath(path)); current != null; current = current.Parent)
                if ((Directory.Exists(current.FullName) || File.Exists(current.FullName))
                    && (File.GetAttributes(current.FullName) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Linked private-runtime path refused: " + current.FullName);
        }
    }
}
