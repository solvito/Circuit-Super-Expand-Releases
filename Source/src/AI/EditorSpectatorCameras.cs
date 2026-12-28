using System;
using System.Collections.Generic;
using System.Linq;
using Cinemachine;
using CircuitSuperstars;
using UnityEngine;

namespace CircuitSuperExpand.AI
{
    public sealed partial class NativeCircuitAiPlugin
    {
        private sealed class SpectatorView
        {
            internal CircuitCar Racer;
            internal string Team, Name;
            internal PlayerVehicleCamera Follow;
            internal CinemachineBrain Brain;
            internal Camera Output;
            internal int Frames;
        }

        private readonly List<SpectatorView> spectatorViews = new List<SpectatorView>(4);
        private GameObject spectatorRoot, spectatorHud;
        private bool spectatorHudWasActive;
        private Rect spectatorOriginalRect;
        private int spectatorOriginalMask;
        private Rigidbody spectatorOriginalTarget;

        private static Rect SpectatorRect(int index, int count)
        {
            if (count == 1) return new Rect(0, 0, 1, 1);
            if (count == 2) return new Rect(index * .5f, 0, .5f, 1);
            if (count == 3 && index == 0) return new Rect(0, .5f, 1, .5f);
            int tile = count == 3 ? index + 1 : index;
            return new Rect((tile % 2) * .5f, tile < 2 ? .5f : 0, .5f, .5f);
        }

        private void UpdateBenchmarkCamera(RaceManager race, CircuitCar[] active)
        {
            if (race.LocalStageId != RaceStageID.Countdown && race.LocalStageId != RaceStageID.Racing
                && race.LocalStageId != RaceStageID.RaceFinalizing) return;
            if (spectatorViews.Count == 0)
            {
                var manager = ViewportManager.Instance;
                var player = LocalPlayerManager.States[0].RacingTeamID;
                if (active.Length != benchmark.aiCount || manager == null || !manager.TryFindViewport(player, out var primary)
                    || primary.brain == null || primary.playerVehicleCamera == null || !primary.playerVehicleCamera.isActiveAndEnabled) return;
                if (active.Any(c => c.Car.cachedRigidbody == null || c.Car.cachedRacingTeamIDComponent.RacingTeamId.Equals(player))) return;
                InitializeSpectators(manager, primary, active);
            }
            foreach (var view in spectatorViews)
            {
                var body = view.Racer.Car.cachedRigidbody;
                if (view.Follow.GetTarget() != body)
                {
                    view.Follow.SetTarget(body);
                    view.Follow.ResetCamera();
                }
                if (view.Output.isActiveAndEnabled && view.Output.pixelWidth > 0 && view.Output.pixelHeight > 0
                    && view.Follow.GetTarget() == body && ReferenceEquals(view.Brain.ActiveVirtualCamera, view.Follow.virtualCamera))
                    view.Frames++;
            }
        }

        private void InitializeSpectators(ViewportManager manager, ViewportManager.Viewport primary, CircuitCar[] active)
        {
            int count = Math.Min(4, active.Length);
            var random = new System.Random(Guid.NewGuid().GetHashCode());
            var source = primary.brain.GetComponent<Camera>();
            spectatorOriginalRect = source.rect;
            spectatorOriginalMask = source.cullingMask;
            spectatorOriginalTarget = primary.playerVehicleCamera.GetTarget();
            int layerMask = 0;
            foreach (int layer in manager.viewportLayers) layerMask |= 1 << layer;
            var layers = manager.viewportLayers.Where(layer => layer != primary.playerVehicleCamera.virtualCamera.gameObject.layer).ToArray();
            if (count > 1)
            {
                spectatorRoot = new GameObject("Editor AI spectator cameras");
                spectatorRoot.SetActive(false);
                spectatorRoot.transform.SetParent(primary.viewportRoot.transform, false);
                spectatorHud = primary.hudRoot.gameObject;
                spectatorHudWasActive = spectatorHud.activeSelf;
                spectatorHud.SetActive(false);
            }
            for (int i = 0; i < count; i++)
            {
                // Partial Fisher-Yates draw. Keep these assignments throughout all laps.
                int pick = random.Next(i, active.Length);
                var racer = active[pick];
                active[pick] = active[i];
                active[i] = racer;
                if (racer.Car.GetComponent<VehicleDescriptorComponent>().VehicleDescriptor.name != benchmark.vehicle)
                    throw new InvalidOperationException("Spectator car differs from the editor selection.");
                var team = racer.Car.cachedRacingTeamIDComponent.RacingTeamId;
                var follow = primary.playerVehicleCamera;
                var brain = primary.brain;
                if (i > 0)
                {
                    follow = Instantiate(primary.playerVehicleCamera, spectatorRoot.transform);
                    foreach (var t in follow.GetComponentsInChildren<Transform>(true)) t.gameObject.layer = layers[i - 1];
                    var shake = follow.GetComponentInChildren<ShakeSignalReciever>(true);
                    if (shake != null) shake.collisionBroadcaster = racer.Car.GetComponent<CollisionBroadcaster>();
                    follow.gameObject.SetActive(true);
                    brain = Instantiate(manager.viewportBrainTemplate, spectatorRoot.transform);
                    brain.gameObject.SetActive(true);
                }
                var output = brain.GetComponent<Camera>();
                if (count > 1)
                {
                    output.cullingMask = (spectatorOriginalMask & ~layerMask) | (1 << follow.virtualCamera.gameObject.layer);
                    output.rect = SpectatorRect(i, count);
                }
                follow.SetTarget(racer.Car.cachedRigidbody);
                follow.ResetCamera();
                string name = RacingTeamConfigurationManager.TryGetPlayingConfig(team, out var config)
                    ? config.racerName?.Localize() : null;
                spectatorViews.Add(new SpectatorView {Racer = racer, Team = team.ToString(),
                    Name = string.IsNullOrWhiteSpace(name) ? "AI " + (i + 1) : name, Follow = follow, Brain = brain, Output = output});
            }
            if (spectatorRoot) spectatorRoot.SetActive(true);
        }

        private void DrawSpectatorNames()
        {
            if (spectatorViews.Count < 2 || benchmarkCompleted) return;
            foreach (var view in spectatorViews)
            {
                if (!view.Output) continue;
                var rect = view.Output.pixelRect;
                float width = Mathf.Min(rect.width - 12, GUI.skin.box.CalcSize(new GUIContent(view.Name)).x + 16);
                GUI.Box(new Rect(rect.x + 6, Screen.height - rect.yMax + 6, width, 24), view.Name);
            }
        }

        private void ReleaseSpectators()
        {
            if (spectatorViews.Count > 0)
            {
                var primary = spectatorViews[0];
                if (primary.Output)
                {
                    primary.Output.rect = spectatorOriginalRect;
                    primary.Output.cullingMask = spectatorOriginalMask;
                }
                if (primary.Follow) primary.Follow.SetTarget(spectatorOriginalTarget);
                spectatorViews.Clear();
            }
            if (spectatorHud) spectatorHud.SetActive(spectatorHudWasActive);
            if (spectatorRoot) Destroy(spectatorRoot);
            spectatorHud = spectatorRoot = null;
        }
    }
}

