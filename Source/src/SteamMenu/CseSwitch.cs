using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using BepInEx;
using CircuitSuperstars;
using FireUI;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
#if EXPAND_MENU
    public sealed partial class StandalonePlugin
    {
        internal static bool AllowSteamSwitch => IsVerifiedPrivateRuntime && context.mode == "local"
            && context.steamExpand && instance != null && !instance.OnlineMenuVisible
            && !instance.onlineOwnsPresentation && !instance.onlineAttached && !instance.onlineReturning
            && !instance.editingRacerName && !instance.keyGridOpen;
    }
#endif

    // Same UI in both processes. The vanilla DLL has no Expand runtime dependencies.
    [BepInPlugin("cse.steam.switch", "Circuit Super Expand edition switch", "1.0.0")]
    public sealed class CseSwitch : BaseUnityPlugin
    {
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
        string root, ticket, invitation, error;
        string session = null;
        bool switching, ready, resume, checking;
        float deadline, nextCheck;
        GUIStyle label;
        string Folder => Path.Combine(root, "SteamSwitch");
        string Choice => Path.Combine(Folder, "edition.txt");
        string Signal(string suffix) => Path.Combine(Folder, ticket + suffix);
        bool Expand => session != null;
        static string Env(string name) => Environment.GetEnvironmentVariable(name);
        static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        void Save(string value)
        {
            string temp = Choice + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, value);
            if (File.Exists(Choice)) File.Replace(temp, Choice, null);
            else File.Move(temp, Choice);
        }

        void Awake()
        {
            enabled = false;
            if (Application.isBatchMode) return;
            try
            {
#if EXPAND_MENU
                session = Env("CSE_SWITCH_SESSION");
                if (!Guid.TryParseExact(session, "N", out _)) return;
                root = Path.GetFullPath(Path.Combine(Paths.GameRootPath, "..", "..", ".."));
#else
                string app = Env("SteamAppId"), game = Env("SteamGameId");
                if ((string.IsNullOrEmpty(app) && string.IsNullOrEmpty(game))
                    || (!string.IsNullOrEmpty(app) && app != "1097130")
                    || (!string.IsNullOrEmpty(game) && game != "1097130")) return;
                string[] link = File.ReadAllLines(Path.Combine(Paths.PluginPath, "CseSwitch.path"));
                if (link.Length != 2 || !Same(link[1], Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData))) return;
                root = Path.GetFullPath(link[0]);
                if (!Same(File.ReadAllText(Path.Combine(Folder, "original.txt")).Trim(), Paths.GameRootPath)) return;
                bool recover = GetAsyncKeyState(16) < 0;
                if (recover) Save("vanilla");
                if (!recover && Env("CSE_SWITCH_RETURN") != "1")
                {
                    var args = Environment.GetCommandLineArgs();
                    int index = Array.FindIndex(args, arg => Same(arg, "+connect_lobby"));
                    if (index < 0) resume = File.Exists(Choice) && File.ReadAllText(Choice).Trim() == "expand";
                    else if (index + 1 < args.Length && ulong.TryParse(args[index + 1], out ulong lobby) && lobby > 0)
                    {
                        invitation = lobby.ToString();
                        resume = true;
                    }
                }
#endif
                enabled = Directory.Exists(Folder);
            }
            catch (Exception ex) { Logger.LogWarning("Edition switch unavailable: " + ex.Message); }
        }

        bool AtMenu()
        {
#if EXPAND_MENU
            if (!StandalonePlugin.AllowSteamSwitch) return false;
#endif
            var state = GameStateManager.Instance;
            if (state == null || state.IsTransitioning || state.GameState != GameState.FrontEndOffline) return false;
            var nav = FrontEndNavigator.Instance;
            var stack = nav != null ? nav.stack : null;
            if (stack == null || stack.IsTransitioning || stack.StackView.Count != 1
                || !(stack.StackView[0] is MonoBehaviour top) || top.GetComponent<PlatformSetAtMainMenuRoot>() == null) return false;
            var overlay = stack.GetComponentInParent<FireUIOverlayStack>();
            return overlay == null || (!overlay.IsTransitioning && overlay.StackView.Count == 1);
        }

        void Switch()
        {
            if (switching || checking) return;
            try
            {
                error = null;
                if (Expand)
                {
                    File.WriteAllText(Path.Combine(Folder, session + ".return"), "vanilla");
                    switching = true;
                    Application.Quit(0);
                    return;
                }

                string python = Path.Combine(root, @".venv\Scripts\python.exe");
                string runner = Path.Combine(root, @"scripts\steam_switch.py");
                if (!File.Exists(python) || !File.Exists(runner)) throw new FileNotFoundException();
                ticket = Guid.NewGuid().ToString("N");
                string args = "-E -s -B \"" + runner + "\" " + Process.GetCurrentProcess().Id + " " + ticket;
                var start = new ProcessStartInfo(python, args)
                {
                    UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root
                };
                start.EnvironmentVariables.Remove("CSE_SWITCH_RETURN");
                if (invitation != null) start.EnvironmentVariables["CSE_SWITCH_INVITE"] = invitation;
                invitation = null;
                using (Process.Start(start)) { }
                checking = true;
                deadline = Time.realtimeSinceStartup + 60;
            }
            catch (Exception ex) { Failed(ex); }
        }

        void Failed(Exception ex)
        {
            checking = false;
            error = "Switch failed. Check the Expand installation.";
            Logger.LogWarning(error + " " + ex.Message);
        }

        void Update()
        {
            if (switching) return;
            if (resume) { resume = false; Switch(); return; }
            if (ready && !checking) return;
            float now = Time.realtimeSinceStartup;
            if (now < nextCheck) return;
            nextCheck = now + .15f;
            try
            {
                if (checking)
                {
                    if (!File.Exists(Signal(".reply")))
                    {
                        if (now > deadline) Failed(new TimeoutException());
                        return;
                    }
                    string reply = File.ReadAllText(Signal(".reply"));
                    File.Delete(Signal(".reply"));
                    checking = false;
                    if (reply == "native") return;
                    if (reply != "ready") { Failed(new InvalidOperationException()); return; }
                    // If boot fails or crashes, the next Play must be able to recover.
                    Save("vanilla");
                    File.WriteAllText(Signal(".accepted"), "yes");
                    switching = true;
                    Application.Quit(0);
                    return;
                }
                if (!AtMenu()) return;
                ready = true;
                if (Expand) Save("expand");
            }
            catch (Exception ex) { Failed(ex); }
        }

        void OnGUI()
        {
            if (switching || !AtMenu() || (!ready && !checking)) return;
            float scale = Mathf.Clamp(Screen.height / 900f, .72f, 1.8f);
            var rect = new Rect(Screen.width - 344 * scale, 22 * scale, 320 * scale, 47 * scale);
            if (label == null) label = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontStyle = FontStyle.Bold };
            label.fontSize = Mathf.RoundToInt(17 * scale);
            label.normal.textColor = Color.white;
            var old = GUI.color;
            GUI.color = rect.Contains(Event.current.mousePosition) ? new Color(.02f,.36f,.36f,.98f) : new Color(.035f,.09f,.14f,.97f);
            GUI.DrawTexture(rect, Texture2D.whiteTexture);
            GUI.color = new Color(.20f,1f,.72f);
            GUI.DrawTexture(new Rect(rect.x, rect.y, 5 * scale, rect.height), Texture2D.whiteTexture);
            GUI.color = Color.white;
            string action = Expand ? "Unload" : "Load";
            GUI.Label(rect, checking ? "Checking Expand..." : action + " Circuit Super Expand   [F9]", label);
            GUI.color = old;
            if (error != null) GUI.Label(new Rect(rect.x, rect.yMax, rect.width, 60 * scale), error);
            if (!checking && (GUI.Button(rect, "", GUIStyle.none)
                || (Event.current.type == EventType.KeyDown && Event.current.keyCode == KeyCode.F9))) Switch();
        }
    }
}
