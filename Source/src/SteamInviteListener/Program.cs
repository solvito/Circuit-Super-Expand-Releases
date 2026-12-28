using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
using Steamworks;

// Run only from the verified game directory, under the Steam Play launcher.
// The parent keeps stdin open for the lifetime of a listener. The sole output
// is a validated lobby ID per line on the parent pipe, never a diagnostic.
internal static class Program
{
    private const uint AppId = 1097130;

    private static int Main(string[] args)
    {
        try
        {
            if (args.Length != 1 || args[0] is not ("listen" or "identify")
                || !Console.IsInputRedirected || !Console.IsOutputRedirected || !HasSteamContext()) return 2;
            ulong id = 0;
            if (args[0] == "identify")
            {
                string? line = Console.ReadLine();
                if (!ulong.TryParse(line, NumberStyles.None, CultureInfo.InvariantCulture, out id)
                    || id == 0 || id.ToString(CultureInfo.InvariantCulture) != line) return 1;
            }
            var data = Path.Combine(Environment.CurrentDirectory, "circuit-superstars_Data");
            var managed = Path.Combine(data, "Managed");
            var loader = AssemblyLoadContext.Default;
            loader.LoadFromAssemblyPath(Path.Combine(managed, "UnityEngine.CoreModule.dll"));
            var steam = loader.LoadFromAssemblyPath(Path.Combine(managed, "Steamworks.NET.dll"));
            var nativePath = Path.Combine(data, "Plugins", "x86_64", "steam_api64.dll");
            var native = new Lazy<IntPtr>(() => NativeLibrary.Load(nativePath));
            NativeLibrary.SetDllImportResolver(steam, (name, _, _) =>
                name is "steam_api64" or "steam_api64.dll" ? native.Value : throw new DllNotFoundException());
            return Run(id);
        }
        catch (Exception) { return 2; }
    }

    private static bool HasSteamContext()
    {
        string? app = Environment.GetEnvironmentVariable("SteamAppId");
        string? game = Environment.GetEnvironmentVariable("SteamGameId");
        string expected = AppId.ToString(CultureInfo.InvariantCulture);
        return (app == expected || game == expected)
            && (string.IsNullOrEmpty(app) || app == expected)
            && (string.IsNullOrEmpty(game) || game == expected);
    }

    // Keep all references to game types behind the explicit assembly loads.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run(ulong id)
    {
        bool identify = id != 0;
        if (identify && !IsLobby(new CSteamID(id))) return 1;
        if (!SteamAPI.Init()) return 2;
        try
        {
            var app = SteamUtils.GetAppID();
            if (app.m_AppId != AppId || !SteamUser.BLoggedOn() || !SteamUser.GetSteamID().IsValid()
                || !SteamApps.BIsSubscribedApp(app)) return 2;

            // Callbacks are pumped on this thread. Do not join a lobby, touch
            // P2P state or act on unsolicited LobbyInvite_t notifications.
            var accepted = new Queue<CSteamID>();
            var updates = new Queue<LobbyDataUpdate_t>();
            var pending = new Dictionary<ulong, long>();
            using var requests = identify ? null : Callback<GameLobbyJoinRequested_t>.Create(
                request => accepted.Enqueue(request.m_steamIDLobby));
            using var results = Callback<LobbyDataUpdate_t>.Create(updates.Enqueue);
            Task? closed = null;
            if (identify) accepted.Enqueue(new CSteamID(id));
            else closed = Task.Run(() => { while (Console.Read() != -1) { } });

            while (closed?.IsCompleted != true)
            {
                long now = Environment.TickCount64;
                while (accepted.TryDequeue(out var lobby))
                {
                    if (IsLobby(lobby) && !pending.ContainsKey(lobby.m_SteamID)
                        && SteamMatchmaking.RequestLobbyData(lobby))
                        pending.Add(lobby.m_SteamID, now + 3500);
                }
                SteamAPI.RunCallbacks();
                while (updates.TryDequeue(out var update))
                {
                    ulong key = update.m_ulSteamIDLobby;
                    if (update.m_ulSteamIDMember != key || !pending.Remove(key, out long deadline)
                        || update.m_bSuccess == 0 || Environment.TickCount64 > deadline
                        || !IsExpand(new CSteamID(key))) continue;
                    Console.WriteLine(key.ToString(CultureInfo.InvariantCulture));
                    Console.Out.Flush();
                    if (identify) return 0;
                }
                foreach (var pair in pending)
                    if (Environment.TickCount64 >= pair.Value) pending.Remove(pair.Key);
                if (identify && pending.Count == 0) return 1;
                Thread.Sleep(40);
            }
            return 0;
        }
        finally { SteamAPI.Shutdown(); }
    }

    private static bool IsLobby(CSteamID id) => id.IsValid() && id.IsLobby();

    private static bool IsExpand(CSteamID lobby)
    {
        string mode = SteamMatchmaking.GetLobbyData(lobby, "cse_mode");
        if (mode is not ("expand-private-v1" or "expand-public-v1")) return false;
        string hash = SteamMatchmaking.GetLobbyData(lobby, "cse_fingerprint");
        return hash is { Length: 64 } && hash.AsSpan().IndexOfAnyExcept("0123456789abcdef") < 0;
    }
}
