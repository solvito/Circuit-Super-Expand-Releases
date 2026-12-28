using System;
using System.Diagnostics;
using System.IO;
using CircuitSuperstars;
using Mirror;
using Newtonsoft.Json;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public sealed partial class StandalonePlugin
    {
        private double serverStartedAt = -1;
        private bool previousDontListen;

        // Development probe only. No socket, local network client or remote
        // admission is enabled here. The ordinary local-play path is unchanged.
        private void UpdateServerProbe(bool joined)
        {
            if (clock.Elapsed.TotalSeconds > 75)
                throw new TimeoutException("Dedicated server probe did not complete.");
            var state = GameStateManager.Instance;
            if (serverStartedAt < 0)
            {
                if (!AppBoot.IsBootComplete || !joined || state == null || state.IsTransitioning
                    || !state.IsGameStateValid || state.GameState != GameState.FrontEndOffline
                    || GameFlowManager.GameFlow != null) return;
                if (readyAt < 0) readyAt = clock.Elapsed.TotalSeconds;
                if (clock.Elapsed.TotalSeconds - readyAt < 3) return;
                if (context.profileId == "team-regression" && !AdvanceChampionshipSettingsCheck()) return;
                if (NetworkClient.active || NetworkServer.active)
                    throw new InvalidOperationException("Server probe requires an inactive network role.");
                var manager = NetworkManager.singleton as CSNetworkManager;
                if (manager == null) throw new InvalidOperationException("Native race network manager is missing.");
                previousDontListen = NetworkServer.dontListen;
                NetworkServer.dontListen = true;
                manager.StartServer();
                serverStartedAt = clock.Elapsed.TotalSeconds;
                Logger.LogInfo("Dedicated server probe started without listening or a local client.");
            }
            if (!NetworkServer.active || NetworkClient.active || !NetworkServer.dontListen
                || NetworkServer.connections.Count != 0 || RaceScenarioState.Instance == null)
                throw new InvalidOperationException("Dedicated server probe did not maintain its isolated server role.");
            if (clock.Elapsed.TotalSeconds - serverStartedAt < 5) return;
            int spawned = NetworkIdentity.spawned.Count;
            if (spawned < 3) throw new InvalidOperationException("Required server network state did not spawn.");
            if (context.profileId == "team-regression" && !AdvanceChampionshipResultsCheck()) return;
            NetworkManager.singleton.StopServer();
            if (NetworkServer.active || NetworkClient.active)
                throw new InvalidOperationException("Dedicated server did not stop cleanly.");
            NetworkServer.dontListen = previousDontListen;
            File.WriteAllText(Path.Combine(evidence, "server-probe.json"), JsonConvert.SerializeObject(new {
                schemaVersion = 1, status = "passed", pid = Process.GetCurrentProcess().Id,
                serverActiveDuringProbe = true, networkClientActiveDuringProbe = false,
                listeningDisabledDuringProbe = true, connectionCount = 0,
                spawnedNetworkObjects = spawned, raceScenarioStatePresent = true,
                serverActiveAfterStop = NetworkServer.active,
                networkClientActiveAfterStop = NetworkClient.active,
                steamInitializationCalls, unexpectedSteamCalls,
                limitation = "Server startup and teardown only. No socket, authentication, connected clients or race simulation tested.",
                utc = DateTime.UtcNow.ToString("o")
            }, Formatting.Indented));
            WriteResult("passed", null);
            recorded = true;
            Application.Quit(0);
        }
    }
}
