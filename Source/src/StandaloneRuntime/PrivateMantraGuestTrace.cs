using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using CircuitSuperExpand.Diagnostics;
using CircuitSuperstars;
using CircuitSuperstars.NetworkPhysics;
using HarmonyLib;
using Mirror;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal static class PrivateMantraGuestTrace
    {
        private struct Row
        {
            public string kind, scenarioId, track, role, interpolation;
            public uint netId, tick, snapshotTick, segmentStartTick;
            public int eventIndex, pathIndex;
            public float x, z, bodyX, bodyZ, forwardX, forwardZ;
            public double? snapshotAgeMs, physicsPhase, rttMs;
            public bool recovery;
        }

        private sealed class Car
        {
            internal ClientRigidbody Body;
            internal bool Mantra, HaveStep, HavePair;
            internal uint Newest, Usable, CompletedTick, Presented, PresentedSource;
            internal Vector3 PreviousPhysics, CurrentPhysics;
            internal readonly uint[] ReceiptTicks = new uint[32];
            internal readonly long[] ReceiptTimes = new long[32];
        }

        private static readonly Dictionary<ClientRigidbody, Car> cars = new Dictionary<ClientRigidbody, Car>();
        private static readonly Dictionary<uint, Car> tracked = new Dictionary<uint, Car>();
        private static readonly AccessTools.FieldRef<PhysicsClient,uint> ClientTick =
            AccessTools.FieldRefAccess<PhysicsClient,uint>("clientTickNumber");
        private static readonly AccessTools.FieldRef<ClientRigidbody,uint> Pending =
            AccessTools.FieldRefAccess<ClientRigidbody,uint>("pendingRemoteTickNumber");
        private static PhysicsClient owner;
        private static string directory;
        private static Func<bool> hostPlayer;
        private static RaceTraceWriter<Row> writer;
        private static readonly List<RaceTraceWriter<Row>> finishing = new List<RaceTraceWriter<Row>>();
        private static Row race;
        private static bool failed;

        private static bool Active => owner != null && ReferenceEquals(owner, PhysicsClient.Instance) && !failed
            && PrivatePhysicsReconciliation.Active;

        internal static void Install(Harmony harmony, string evidence, Func<bool> isHostPlayer)
        {
            directory = evidence; hostPlayer = isHostPlayer;
            harmony.Patch(AccessTools.DeclaredMethod(typeof(PhysicsClient), "UserCode_RpcSetIsPhysicsNetworked"),
                postfix: new HarmonyMethod(typeof(PrivateMantraGuestTrace), nameof(Segment)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(PhysicsClient), "OnDisable"),
                postfix: new HarmonyMethod(typeof(PrivateMantraGuestTrace), nameof(Disabled)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(ClientRigidbody), "StoreServerSimulationResult"),
                postfix: new HarmonyMethod(typeof(PrivateMantraGuestTrace), nameof(Received)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(PhysicsClientCorrector), "CorrectRigidbody"),
                postfix: new HarmonyMethod(typeof(PrivateMantraGuestTrace), nameof(Corrected)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(PhysicsClientCorrector), "TeleportRigidbody"),
                postfix: new HarmonyMethod(typeof(PrivateMantraGuestTrace), nameof(Teleported)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(PhysicsClient), "PostPhysicsUpdate"),
                postfix: new HarmonyMethod(typeof(PrivateMantraGuestTrace), nameof(Completed)));
        }

        private static void Segment(PhysicsClient __instance, bool v, uint serverTickNumber)
        {
            if (!v) { Disabled(__instance); return; }
            if (!ReferenceEquals(__instance, PhysicsClient.Instance) || !PrivatePhysicsReconciliation.Active) return;
            End();
            owner = __instance;
            race.segmentStartTick = serverTickNumber;
        }

        private static void Disabled(PhysicsClient __instance)
        {
            if (ReferenceEquals(owner, __instance)) End();
        }

        private static void End()
        {
            if (writer != null)
            {
                writer.Finish();
                finishing.Add(writer);
            }
            writer = null; cars.Clear(); tracked.Clear(); race = default(Row); owner = null; failed = false;
        }

        internal static void Shutdown()
        {
            End();
            FinishPending(250);
        }

        private static void FinishPending(int wait)
        {
            if (finishing.Count == 0) return;
            long started = Stopwatch.GetTimestamp();
            for (int i = finishing.Count - 1; i >= 0; i--)
            {
                int remaining = wait > 0 ? Math.Max(0, wait - (int)((Stopwatch.GetTimestamp() - started) * 1000 / Stopwatch.Frequency)) : 0;
                try { if (!finishing[i].Complete(remaining)) continue; }
                catch (IOException error) { UnityEngine.Debug.LogWarning("Previous Mantra presentation trace failed: " + error.GetType().Name); }
                finishing.RemoveAt(i);
            }
        }

        private static bool BeginFile()
        {
            if (writer != null) return true;
            var state = GameStateManager.Instance;
            if (state == null || state.ChosenRaceScenario == null || string.IsNullOrEmpty(state.ActiveTrackDescriptorID)) return false;
            var id = state.ChosenRaceScenario.id;
            race.scenarioId = PrivatePlayerId.Encode(id.front, id.back);
            race.track = state.ActiveTrackDescriptorID;
            race.eventIndex = state.IndexInRaceScenario; race.pathIndex = state.ActiveTrackPathIndex;
            race.role = hostPlayer() ? "host-player" : "guest";
            writer = new RaceTraceWriter<Row>(Path.Combine(directory, "mantra-guest-" + Guid.NewGuid().ToString("N") + ".jsonl"), 2048);
            return true;
        }

        private static void Received(ClientRigidbody __instance, uint tickNumber, double serverLocalTimeAfterTick,
            in NetworkRigidbodySnapshot snapshot, bool isFullyServerControlled, bool isTeleport)
        {
            if (!isFullyServerControlled || !Active
                || double.IsNaN(serverLocalTimeAfterTick) || double.IsInfinity(serverLocalTimeAfterTick)) return;
            try
            {
                if (!cars.TryGetValue(__instance, out var car))
                {
                    if (!(__instance.ccssr is AutomobilePipeline auto)) return;
                    var descriptor = auto.GetComponent<VehicleDescriptorComponent>()?.VehicleDescriptor;
                    if (descriptor == null || !RacingTeamConfigurationManager.TryGetPlayingConfig(auto.RacingTeamId, out var team)) return;
                    car = new Car { Body = __instance, Mantra = descriptor.name == "80s-gp-generic" && team.isAITeam };
                    cars.Add(__instance, car);
                    if (car.Mantra) tracked[__instance.netId] = car;
                }
                if (!car.Mantra || tickNumber <= car.Newest || !BeginFile()) return;
                car.Newest = tickNumber;
                car.ReceiptTicks[tickNumber % 32] = tickNumber;
                car.ReceiptTimes[tickNumber % 32] = Stopwatch.GetTimestamp();
                var row = race;
                row.kind = "received"; row.netId = __instance.netId; row.tick = row.snapshotTick = tickNumber;
                row.x = row.bodyX = snapshot.position.x; row.z = row.bodyZ = snapshot.position.z;
                var forward = snapshot.rotation * Vector3.forward;
                row.forwardX = forward.x; row.forwardZ = forward.z; row.recovery = isTeleport;
                row.snapshotAgeMs = 0;
                row.rttMs = RttMilliseconds();
                writer.TryWrite(row);
            }
            catch (Exception error) { Disable(error); }
        }

        private static double? RttMilliseconds()
        {
            double rtt = NetworkTime.rtt * 1000;
            return rtt >= 0 && !double.IsInfinity(rtt) ? (double?)rtt : null;
        }

        // Observe the actual reconciler calls. Native advances its watermark even when
        // it subsequently rejects a snapshot outside history or cannot extrapolate a landing.
        private static void Corrected(IClientControlledServerSimulatedRigidbody ccssr, in NetworkRigidbodySnapshot desiredState)
        {
            if (writer != null && tracked.TryGetValue(desiredState.netId, out var car)
                && ReferenceEquals(car.Body.ccssr, ccssr)) RecordReconciliation(car);
        }

        private static void Teleported(Rigidbody rigidbody, in NetworkRigidbodySnapshot snapshot)
        {
            if (writer == null || !tracked.TryGetValue(snapshot.netId, out var car) || car.Body.rigidbody != rigidbody) return;
            car.HaveStep = car.HavePair = false;
            RecordReconciliation(car);
        }

        private static void RecordReconciliation(Car car)
        {
            uint pending = Pending(car.Body);
            if (PrivateMantraTraceAlignment.IsNewReconciliation(pending, car.Usable, car.Newest)) car.Usable = pending;
        }

        private static void Completed(PhysicsClient __instance)
        {
            if (writer == null || !ReferenceEquals(owner, __instance) || !Active) return;
            try
            {
                uint tick = ClientTick(__instance);
                foreach (var car in tracked.Values)
                {
                    var body = car.Body;
                    if (body.rigidbody == null || body.transform == null || !body.transform.gameObject.activeInHierarchy) continue;
                    car.HavePair = car.HaveStep && tick > car.CompletedTick && tick - car.CompletedTick == 1;
                    car.PreviousPhysics = car.CurrentPhysics;
                    car.CurrentPhysics = body.rigidbody.position;
                    car.HaveStep = true;
                    car.CompletedTick = tick;
                }
            }
            catch (Exception error) { Disable(error); }
        }

        internal static void CapturePresentation()
        {
            FinishPending(0);
            if (writer == null || !Active) return;
            try
            {
                long now = Stopwatch.GetTimestamp();
                double? rtt = RttMilliseconds();
                foreach (var car in tracked.Values)
                {
                    var body = car.Body;
                    if (body.transform == null || body.rigidbody == null || !body.transform.gameObject.activeInHierarchy) continue;
                    uint source = car.Usable, tick = car.CompletedTick;
                    // A good prediction may need no corrections. Its observed pose
                    // is still meaningful before the first applied network correction.
                    if (!car.HaveStep || (tick == car.Presented && source == car.PresentedSource)) continue;
                    car.Presented = tick; car.PresentedSource = source;
                    var row = race;
                    row.kind = "presented"; row.netId = body.netId; row.tick = tick; row.snapshotTick = source;
                    var shown = body.transform.position;
                    var physics = car.CurrentPhysics;
                    var forward = body.transform.forward;
                    var mode = body.rigidbody.interpolation;
                    row.interpolation = mode == RigidbodyInterpolation.Interpolate ? "Interpolate"
                        : mode == RigidbodyInterpolation.Extrapolate ? "Extrapolate" : "None";
                    if (car.HavePair && mode != RigidbodyInterpolation.None)
                        row.physicsPhase = PrivateMantraTraceAlignment.RenderPhase(mode == RigidbodyInterpolation.Extrapolate,
                            car.PreviousPhysics, physics, shown);
                    row.rttMs = rtt;
                    row.x = shown.x; row.z = shown.z; row.bodyX = physics.x; row.bodyZ = physics.z;
                    row.forwardX = forward.x; row.forwardZ = forward.z;
                    if (source != 0 && car.ReceiptTicks[source % 32] == source)
                        row.snapshotAgeMs = (now - car.ReceiptTimes[source % 32]) * 1000d / Stopwatch.Frequency;
                    writer.TryWrite(row);
                }
            }
            catch (Exception error) { Disable(error); }
        }

        private static void Disable(Exception error)
        {
            failed = true;
            UnityEngine.Debug.LogWarning("Mantra presentation trace disabled: " + error.GetType().Name);
        }
    }
}
