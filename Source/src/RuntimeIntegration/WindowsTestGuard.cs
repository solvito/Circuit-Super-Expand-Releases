using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Collections.Generic;
using BepInEx;
using HarmonyLib;
using Newtonsoft.Json;
using Steamworks;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // Data isolation is native PlayerSettings identity, including Unity's own
    // PlayerPrefs. Steam's initialization and ownership checks remain unchanged.
    [BepInPlugin(PluginId, "Circuit Super Expand Windows Test Guard", RuntimeBuild.Version)]
    [BepInDependency("local.circuitsuperexpand.standalone", BepInDependency.DependencyFlags.SoftDependency)]
    public sealed class WindowsTestGuard : BaseUnityPlugin
    {
        public const string PluginId = "local.circuitsuperexpand.windowstestguard";
        private sealed class Context
        {
            public string sessionId, profileId, gameDirectory, companyName, productName, persistentDataPath;
        }
        private static Context context;
        private static string evidence;
        private static string refusal = "Windows test launch context is missing.";
        private static bool ready;
        private static bool bootConfirmed;
        private static PropertyInfo standaloneVerified;
        private static Func<bool> isStandaloneVerified;
        private static bool Standalone { get { return standaloneVerified != null; } }
        private static bool PrivateRuntimeReady { get { return Standalone && isStandaloneVerified?.Invoke() == true; } }
        internal static bool IsVerifiedOfflineTest { get { return ready && bootConfirmed && (Standalone ? PrivateRuntimeReady : !SteamUser.BLoggedOn()); } }
        internal static Type VerifiedStandaloneProvider
        { get { return ready && PrivateRuntimeReady ? standaloneVerified.DeclaringType : null; } }
        internal static string VerifiedStandaloneEvidenceDirectory
        { get { return VerifiedStandaloneProvider != null ? evidence : null; } }

        private void Awake()
        {
            if (Application.platform != RuntimePlatform.WindowsPlayer) return;
            var harmony = new Harmony(PluginId);
            try
            {
                if (CircuitSuperstars.FileSystem.Interface != null)
                    throw new InvalidOperationException("Windows test guard arrived after application boot started.");
                var boot = AccessTools.Method(typeof(CircuitSuperstars.AppBoot), "BootStage1");
                if (boot == null) throw new MissingMethodException("AppBoot.BootStage1");
                harmony.Patch(boot, prefix: new HarmonyMethod(typeof(WindowsTestGuard), nameof(BeforeBoot)));
                if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CSE_STANDALONE_CONTEXT")))
                {
                    BepInEx.PluginInfo plugin;
                    if (!BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue("local.circuitsuperexpand.standalone", out plugin)
                        || plugin.Instance == null) throw new InvalidOperationException("Standalone platform plugin is missing.");
                    var type = plugin.Instance.GetType();
                    if (type.FullName != "CircuitSuperExpand.StandaloneRuntime.StandalonePlugin")
                        throw new InvalidOperationException("Unexpected standalone platform provider.");
                    standaloneVerified = type.GetProperty("IsVerifiedPrivateRuntime", BindingFlags.Public | BindingFlags.Static);
                    isStandaloneVerified = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), standaloneVerified.GetGetMethod());
                    var verify = type.GetMethod("VerifyCircuitRuntime", BindingFlags.Public | BindingFlags.Static);
                    if (!PrivateRuntimeReady || verify == null || !(bool)verify.Invoke(null, new object[] { GetType().Assembly.Location }))
                        throw new InvalidOperationException("Circuit runtime differs from the verified standalone launch.");
                    FuelLoadPerformance.Install(harmony);
                    RaceBalance.Install(harmony);
                    CaravanPolicy.Install(harmony);
                    evidence = (string)type.GetProperty("EvidenceDirectory").GetValue(null, null);
                    ready = true;
                    Logger.LogInfo("Standalone circuit runtime verified. Private platform supplies identity and save isolation.");
                    return;
                }
                string root = Path.GetFullPath(Path.Combine(Paths.GameRootPath, "../.."));
                string receipt = Environment.GetEnvironmentVariable("CSE_WINDOWS_TEST_RECEIPT");
                if (string.IsNullOrEmpty(receipt)) throw new InvalidOperationException(refusal);
                context = JsonConvert.DeserializeObject<Context>(File.ReadAllText(receipt));
                string expected = Path.Combine(root, "build", "windows-editor-tests", context.sessionId, "launch-context.json");
                File.WriteAllText(Path.Combine(root, "build", "windows-runtime-identity-diagnostic.json"), JsonConvert.SerializeObject(new {
                    receipt, expected, actualGameRoot = Paths.GameRootPath, context.gameDirectory,
                    actualCompany = Application.companyName, expectedCompany = context.companyName,
                    actualProduct = Application.productName, expectedProduct = context.productName,
                    actualPersistentDataPath = Application.persistentDataPath, expectedPersistentDataPath = context.persistentDataPath
                }, Formatting.Indented));
                if (!Same(receipt, expected) || !Same(context.gameDirectory, Paths.GameRootPath)
                    || context.companyName != "CircuitSuperExpand.PrivateTests"
                    || context.productName != "CircuitSuperstars-" + context.profileId
                    || Application.companyName != context.companyName || Application.productName != context.productName
                    || !Same(Application.persistentDataPath, context.persistentDataPath))
                    throw new InvalidOperationException("Native Windows test identity/path differs from its launch receipt.");
                evidence = Path.GetDirectoryName(expected);
                NoLinks(receipt); NoLinks(context.persistentDataPath);
                var adapter = typeof(CircuitSuperstars.AppBoot).Assembly.GetType("CircuitSuperstars.SteamAchievementAdapter", true);
                foreach (string name in new[] { "Init", "Issue", "Synchronize" })
                {
                    var method = AccessTools.Method(adapter, name);
                    if (method == null) throw new MissingMethodException(adapter.FullName, name);
                    harmony.Patch(method, prefix: new HarmonyMethod(typeof(WindowsTestGuard), nameof(SkipAchievement)));
                }
                var granted = AccessTools.Method(adapter, "AchievementGranted");
                if (granted == null) throw new MissingMethodException("AchievementGranted");
                harmony.Patch(granted, prefix: new HarmonyMethod(typeof(WindowsTestGuard), nameof(NoAchievement)));
                var fs = typeof(CircuitSuperstars.FileSystem).GetNestedType("DotNetFileSystem", BindingFlags.NonPublic);
                var makePath = fs == null ? null : AccessTools.Method(fs, "MakePlatformPath");
                if (makePath == null) throw new MissingMethodException("DotNetFileSystem.MakePlatformPath");
                harmony.Patch(makePath, prefix: new HarmonyMethod(typeof(WindowsTestGuard), nameof(PrivatePath)));
                // The supported game's edition identifier uses companyName.
                // Preserve its original edition calculation while native Unity
                // retains the private company name for saves and PlayerPrefs.
                var edition = AccessTools.Method(typeof(CircuitSuperstars.AppPlatformDetails), "CalcAppIdentifier");
                if (edition == null) throw new MissingMethodException("AppPlatformDetails.CalcAppIdentifier");
                harmony.Patch(edition, transpiler: new HarmonyMethod(typeof(WindowsTestGuard), nameof(KeepOriginalEdition)));
                ready = true;
                Logger.LogInfo("Windows private identity verified. Saves and PlayerPrefs are isolated; achievements disabled. Steam authentication is unchanged.");
            }
            catch (Exception error)
            {
                ready = false; refusal = error.Message;
                Logger.LogError("Windows test refused before application boot: " + error);
                Process.GetCurrentProcess().Kill();
            }
        }

        private static void BeforeBoot()
        {
            try { ConfirmBeforeBoot(); }
            catch (Exception error)
            {
                UnityEngine.Debug.LogError("Windows test refused before game boot: " + error);
                Process.GetCurrentProcess().Kill();
            }
        }

        private static void ConfirmBeforeBoot()
        {
            if (!ready) throw new InvalidOperationException("Windows test refused: " + refusal);
            if (Standalone)
            {
                if (!PrivateRuntimeReady) throw new InvalidOperationException("Standalone platform is no longer verified.");
                bootConfirmed = true;
                File.WriteAllText(Path.Combine(evidence, "circuit-runtime.json"), JsonConvert.SerializeObject(new {
                    pid = Process.GetCurrentProcess().Id, gameRoot = Paths.GameRootPath,
                    platform = "standalone", version = RuntimeBuild.Version, steamInitialized = false,
                    gameFilesystemContained = true, localPracticeOnly = PrivateTrackCapability.SelectedTrackId == null,
                    privateTrackId = PrivateTrackCapability.SelectedTrackId
                }, Formatting.Indented));
                return;
            }
            // This invokes the game's original SteamManager, including its
            // RestartAppIfNecessary and SteamAPI.Init implementation.
            if (!SteamManager.Initialized || SteamUser.BLoggedOn())
                throw new InvalidOperationException("Use the legitimate Steam client in Offline Mode for private circuit tests.");
            bootConfirmed = true;
            File.WriteAllText(Path.Combine(evidence, "runtime-isolation.json"), JsonConvert.SerializeObject(new {
                context.sessionId, pid = Process.GetCurrentProcess().Id, gameRoot = Paths.GameRootPath,
                persistentDataPath = Application.persistentDataPath, Application.companyName, Application.productName,
                registryKey = "Software\\" + Application.companyName + "\\" + Application.productName,
                steamInitialized = true, steamOffline = true, achievementsDisabled = true,
                gameFilesystemContained = true, unityVersion = Application.unityVersion
            }, Formatting.Indented));
        }

        private void Update()
        {
            if (Application.platform == RuntimePlatform.WindowsPlayer && ready && bootConfirmed
                && (Standalone ? !PrivateRuntimeReady : SteamUser.BLoggedOn()))
            {
                Logger.LogError("Private platform verification failed; closing the test copy.");
                Process.GetCurrentProcess().Kill();
            }
        }

        private static bool SkipAchievement() { return false; }
        private static string OriginalCompany() { return "Square Enix Ltd"; }
        private static IEnumerable<CodeInstruction> KeepOriginalEdition(IEnumerable<CodeInstruction> source)
        {
            var result = new List<CodeInstruction>();
            int count = 0;
            var getter = AccessTools.PropertyGetter(typeof(Application), "companyName");
            foreach (var instruction in source)
            {
                if (instruction.Calls(getter))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = AccessTools.Method(typeof(WindowsTestGuard), nameof(OriginalCompany));
                    count++;
                }
                result.Add(instruction);
            }
            if (count != 3) throw new InvalidOperationException("Supported edition-calculation shape differs; test refused.");
            return result;
        }
        private static bool NoAchievement(ref bool __result) { __result = false; return false; }
        private static bool PrivatePath(string user, string path, ref string __result)
        {
            string root = Path.GetFullPath(context.persistentDataPath);
            string target = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(root, user ?? "", path));
            if (!Same(root, target) && !target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Save path escaped the private test profile.");
            NoLinks(target); __result = target; return false;
        }
        private static bool Same(string a, string b)
        { return string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase); }
        private static void NoLinks(string path)
        {
            for (var current = new DirectoryInfo(Path.GetFullPath(path)); current != null; current = current.Parent)
                if ((Directory.Exists(current.FullName) || File.Exists(current.FullName))
                    && (File.GetAttributes(current.FullName) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Linked Windows test path refused: " + current.FullName);
        }
    }
}
