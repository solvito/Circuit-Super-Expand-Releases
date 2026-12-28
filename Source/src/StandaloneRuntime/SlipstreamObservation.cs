using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using CircuitSuperstars;
using HarmonyLib;
using Newtonsoft.Json;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public sealed partial class StandalonePlugin
    {
        // Poll only local presentation at 2 Hz, outside physics. In particular,
        // do not recalculate drafting or write to native coefficients/particles.
        private readonly Queue<SlipstreamSample> slipstreamSamples = new Queue<SlipstreamSample>(240);
        private LatestSnapshotWriter<SlipstreamReport> slipstreamWriter;
        private double nextSlipstreamSample, nextSlipstreamWrite;
        private bool slipstreamDirty;
        private volatile bool slipstreamObservationFailed;
        private long slipstreamSampleCount, slipstreamActiveSamples, slipstreamEmittingSamples;
        private SlipstreamSample strongestSlipstream, brightestSlipstream;
        private FieldInfo slipstreamParticle, slipstreamGeometric, slipstreamStandings;

        private sealed class SlipstreamSample
        {
            public double seconds;
            public string trackId, scenarioId;
            public int eventIndex, localPlayerIndex;
            public bool online, optimized, controllerPresent, particlePresent;
            public bool playing, emitting, active, rendererEnabled, rendererVisibleToAnyCamera, shaderSupported;
            public string shader;
            public int particleCount;
            public float speed, maxVelocity, maxSlipStream, dragMultiplier, nativeFactor, alpha;
            public float cachedGeometric, cachedStandings, configuredGeometric, configuredStandings;
            public float closestDraftCandidateDistance = -1, candidateAngle, candidateSpeed, candidateLastFrameSpeed;
        }

        private sealed class SlipstreamReport
        {
            [JsonIgnore] public string destination;
            public int schemaVersion = 1;
            public DateTime observedUtc;
            public string scope = "Read-only local-car presentation sampled at 2Hz, not every physics tick. Native factor is inferred from the already-applied native drag multiplier, before handling's wheel-only scaling. Renderer visibility includes any camera and does not prove screen visibility. Strongest sample and sampled counts span this launch; identify its track, scenario and event. No physics, particle or race-setting changes. JSON and disk writes run on one background worker.";
            public long sampleCount, activeSamples, emittingSamples;
            public SlipstreamSample strongest, brightest;
            public SlipstreamSample[] recent;
        }

        private void ObserveSlipstream()
        {
            if (slipstreamObservationFailed || !initialized || Application.isBatchMode) return;
            double now = clock.Elapsed.TotalSeconds;
            try
            {
                if (now >= nextSlipstreamSample)
                {
                    nextSlipstreamSample = now + 0.5;
                    var state = GameStateManager.Instance;
                    if (state != null && !state.IsTransitioning && state.GameState == GameState.Racing
                        && state.ActiveRaceConfiguration.HasValue)
                    {
                        var players = LocalPlayerManager.States;
                        for (int i = 0; i < players.Length; i++)
                        {
                            AutomobilePipeline car;
                            if (players[i].Mode != LocalPlayerMode.Joined
                                || !RacingTeamIDComponent.AutomobileRegistry.TryGetValue(players[i].RacingTeamID, out car)
                                || car == null || car.slipStream == null || car.cachedRigidbody == null) continue;
                            CaptureSlipstream(car, state, i, now);
                        }
                    }
                }
                if (slipstreamDirty && now >= nextSlipstreamWrite)
                {
                    nextSlipstreamWrite = now + 5;
                    QueueSlipstreamReport();
                }
            }
            catch (Exception error)
            {
                slipstreamObservationFailed = true;
                Logger.LogWarning("Slipstream observation disabled: " + error.GetType().Name);
            }
        }

        private void CaptureSlipstream(AutomobilePipeline car, GameStateManager state, int playerIndex, double now)
        {
            if (slipstreamParticle == null)
            {
                slipstreamParticle = AccessTools.Field(typeof(AutomobileSlipStream), "particleController");
                slipstreamGeometric = AccessTools.Field(typeof(AutomobileSlipStream), "geometricSlipStreamCoefficient");
                slipstreamStandings = AccessTools.Field(typeof(AutomobileSlipStream), "standingsSlipStreamCoefficient");
                if (slipstreamParticle == null || slipstreamGeometric == null || slipstreamStandings == null)
                    throw new MissingFieldException("Native slipstream observation fields.");
            }
            var slip = car.slipStream;
            var controller = (ParticleController)slipstreamParticle.GetValue(slip);
            // A car can enter the registry before its first native physics start.
            var particle = controller == null ? null : controller.particle;
            var renderer = particle == null ? null : particle.GetComponent<ParticleSystemRenderer>();
            var material = renderer == null ? null : renderer.sharedMaterial;
            var shader = material == null ? null : material.shader;
            var configuration = state.ActiveRaceConfiguration.Value;
            var sample = new SlipstreamSample {
                seconds = now, trackId = state.ActiveTrackDescriptorID,
                scenarioId = state.ChosenRaceScenario == null ? null : state.ChosenRaceScenario.id.ToString(),
                eventIndex = state.IndexInRaceScenario, localPlayerIndex = playerIndex,
                online = Mirror.NetworkClient.active && !Mirror.NetworkServer.active,
                optimized = car.IsOptimizedPlayer, controllerPresent = controller != null, particlePresent = particle != null,
                speed = car.cachedRigidbody.velocity.XZ().magnitude, maxVelocity = slip.slipStreamMaxVelocity,
                maxSlipStream = slip.maxSlipStream, dragMultiplier = slip.SlipStreamDragMultiplier,
                nativeFactor = controller == null || Mathf.Abs(1 - slip.maxSlipStream) < 0.000001f ? -1
                    : Mathf.Clamp01((1 - slip.SlipStreamDragMultiplier) / (1 - slip.maxSlipStream)),
                cachedGeometric = (float)slipstreamGeometric.GetValue(slip),
                cachedStandings = (float)slipstreamStandings.GetValue(slip),
                configuredGeometric = configuration.geometricSlipStreamCoefficient,
                configuredStandings = configuration.standingsSlipStreamCoefficient,
                playing = particle != null && particle.isPlaying, emitting = particle != null && particle.isEmitting,
                active = particle != null && particle.gameObject.activeInHierarchy,
                particleCount = particle == null ? 0 : particle.particleCount,
                alpha = particle == null ? 0 : particle.main.startColor.color.a,
                rendererEnabled = renderer != null && renderer.enabled,
                rendererVisibleToAnyCamera = renderer != null && renderer.isVisible,
                shader = shader == null ? null : shader.name, shaderSupported = shader != null && shader.isSupported
            };
            // Report the closest candidate inside the native drafting cone,
            // without invoking CalcSlipStreamFactor or changing native state.
            var config = RacingSystemsConfig.Instance;
            if (config != null)
                foreach (var other in RacingTeamIDComponent.AutomobileRegistry.Values)
                {
                    if (other == null || other == car || other.cachedRigidbody == null) continue;
                    var offset = (other.cachedTransform.position - car.cachedTransform.position).XZ();
                    float distance = offset.magnitude;
                    float angle = Vector2.Angle(car.cachedRigidbody.velocity.XZ(), offset.normalized);
                    if (distance > config.slipStreamDistance || angle > config.slipStreamAngle
                        || (sample.closestDraftCandidateDistance >= 0 && distance >= sample.closestDraftCandidateDistance)) continue;
                    sample.closestDraftCandidateDistance = distance;
                    sample.candidateAngle = angle;
                    sample.candidateSpeed = other.cachedRigidbody.velocity.XZ().magnitude;
                    sample.candidateLastFrameSpeed = other.LastFrameVelocity.XZ().magnitude;
                }
            slipstreamSampleCount++;
            if (sample.nativeFactor > 0) slipstreamActiveSamples++;
            if (sample.emitting) slipstreamEmittingSamples++;
            if (strongestSlipstream == null || sample.nativeFactor > strongestSlipstream.nativeFactor)
                strongestSlipstream = sample;
            if (brightestSlipstream == null || sample.alpha > brightestSlipstream.alpha)
                brightestSlipstream = sample;
            slipstreamSamples.Enqueue(sample);
            while (slipstreamSamples.Count > 240) slipstreamSamples.Dequeue();
            slipstreamDirty = true;
        }

        private void QueueSlipstreamReport()
        {
            if (slipstreamWriter == null)
                slipstreamWriter = new LatestSnapshotWriter<SlipstreamReport>(report => {
                    string json = JsonConvert.SerializeObject(report, Formatting.None);
                    string temporary = report.destination + ".tmp";
                    File.WriteAllText(temporary, json);
                    if (File.Exists(report.destination)) File.Replace(temporary, report.destination, null);
                    else File.Move(temporary, report.destination);
                }, error => { slipstreamObservationFailed = true; }, "CSE slipstream observation");
            // Samples are immutable after capture and contain only detached values.
            slipstreamWriter.Submit(new SlipstreamReport {
                destination = Path.Combine(evidence, "slipstream-observation.json"), observedUtc = DateTime.UtcNow,
                sampleCount = slipstreamSampleCount, activeSamples = slipstreamActiveSamples,
                emittingSamples = slipstreamEmittingSamples, strongest = strongestSlipstream, brightest = brightestSlipstream,
                recent = slipstreamSamples.ToArray()
            });
            slipstreamDirty = false;
        }

        private void FinishSlipstreamObservation()
        {
            try
            {
                if (slipstreamDirty && !slipstreamObservationFailed) QueueSlipstreamReport();
                if (slipstreamWriter != null) slipstreamWriter.Complete(250);
            }
            catch (Exception error) { Logger.LogWarning("Slipstream observation shutdown: " + error.GetType().Name); }
        }
    }
}
