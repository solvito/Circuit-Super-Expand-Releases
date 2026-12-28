using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using CircuitSuperstars;
using CircuitSuperstars.NetworkPhysics;
using HarmonyLib;
using Mirror;
using Newtonsoft.Json;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    // Observation only. Hooks never change arguments, return values, exceptions,
    // bodies or clocks. Update copies bounded value snapshots; a single worker
    // serializes/writes them, retaining at most one replacement pending snapshot.
    internal static class PrivatePhysicsDiagnostics
    {
        private const int Capacity = 512, BodyCapacity = 32;
        private const string Owner = "local.circuitsuperexpand.private-physics-observation";
        private static readonly Sample[] samples = new Sample[Capacity];
        private static readonly Body[] bodies = new Body[BodyCapacity];
        private static readonly Segment[] segments = new Segment[8];
        // Separate contact samples from the rolling pose window. Coasting to
        // results must not erase the corrections we need to diagnose traffic.
        // Each role gets its own half so eleven remote cars cannot evict the
        // human's entire sample window. Aggregates survive body deregistration.
        private static readonly Sample[] contactSamples = new Sample[256];
        private static readonly CorrectionSummary[] correctionSummaries = new CorrectionSummary[32];
        private static readonly TeleportEvent[] teleports = new TeleportEvent[128];
        private static int nextLocalTeleport, nextRemoteTeleport;
        private static long teleportCount;
        private static int nextLocalContact, nextRemoteContact;
        private static Func<bool> isPrivate;
        private static string outputPath, disabledReason;
        private static bool installed, dirty;
        private static volatile bool disabled, writeFailed;
        private static int count, next, nextBody;
        private static long origin, nextFlush, nextRegistryRefresh, hookTicks, maxHookTicks, captureTicks;
        private static long workerTicks, workerSerializationTicks, workerDiskTicks;
        private static LatestSnapshotWriter<Report> writer;
        // Update and shutdown capture on the same thread. One buffer can be
        // published, another pending, and the third filled without waiting on I/O.
        private static readonly Report[] reportBuffers = new Report[3];
        private static long calls, poseSamples, correctionSamples, overwritten, bodyEvictions, sampleSequence;
        private static int segmentNumber;
        private static AccessTools.FieldRef<ClientRigidbody, uint> pendingTick;
        private static AccessTools.FieldRef<ClientRigidbody, bool> markedTeleport;
        private static AccessTools.FieldRef<PhysicsClient, List<ClientRigidbody>> clientBodies;
        private static AccessTools.FieldRef<PhysicsClient, uint> clientTick;
        [ThreadStatic] private static BodyContext activeBody;
        [ThreadStatic] private static LocalBlend localBlend;
        [ThreadStatic] private static TeleportCause teleportSite;

        internal struct XYZ
        {
            public float x, y, z;
            internal XYZ(Vector3 v) { x = v.x; y = v.y; z = v.z; }
        }
        internal struct XYZW
        {
            public float x, y, z, w;
            internal XYZW(Quaternion v) { x = v.x; y = v.y; z = v.z; w = v.w; }
        }
        private struct BodyContext
        {
            internal ClientRigidbody body;
            internal uint clientTick, pendingServerTick;
        }
        private enum TeleportCause { Unknown, FutureSnapshot, ServerMarkedRecovery, EmergencyThreshold, RestingThreshold }
        private struct TeleportEvent
        {
            public long sequence, ageTicks;
            public int segment;
            public uint netId, clientTick, serverTick;
            public bool local, ownershipKnown, clientTickKnown, serverTickKnown, serverMarked, serverMarkKnown;
            public string cause;
            public double monotonicSeconds;
            public float distance, rotationDegrees;
            public XYZ before, after;
            public XYZW beforeRotation, afterRotation;
        }
        private struct LocalBlend
        {
            internal Rigidbody body;
            internal Vector3 position;
            internal Quaternion rotation;
            internal bool uncertainty;
            internal int sampleIndex, contactIndex;
            internal long sequence;
        }
        private struct Body
        {
            internal uint netId;
            internal IClientControlledServerSimulatedRigidbody ccssr;
            internal long nextCorrection, nextPose, calls, samples;
            internal float maxPositionDelta, maxVelocityDelta, maxRotationDelta, maxAngularVelocityDelta;
        }
        private struct Sample
        {
            public long sequence;
            public int segment;
            public double monotonicSeconds;
            public int kind; // 1=requested correction, 2=client post-physics, 3=server post-batch.
            public uint netId, tick, pendingServerTick;
            public bool tickKnown, pendingTickKnown, local, serverControlled, uncertainty, freeFalling;
            public int correctionReasons;
            public float strengthMultiplier, positionDelta, velocityDelta, rotationDeltaDegrees, angularVelocityDelta;
            public bool positionMoveScheduled, rotationMoveScheduled;
            public float scheduledPositionDistance, scheduledRotationDegrees;
            public XYZ position, velocity, angularVelocity, desiredPosition, desiredVelocity, desiredAngularVelocity;
            public XYZW rotation, desiredRotation;
            public double rttSeconds;
        }
        private struct Segment
        {
            public PrivateMotionMetrics.Counts inputAndTraffic;
            public int number;
            public long utcTicks;
            public uint startTick;
            public string trackId;
            public bool server;
        }
        private struct BodySummary
        {
            public uint netId;
            public long correctionCalls, sampledCorrectionCalls;
            public float maxPositionDelta, maxVelocityDelta, maxRotationDelta, maxAngularVelocityDelta;
        }
        private struct CorrectionSummary
        {
            public int segment;
            public bool local, uncertainty;
            public long count;
            public double positionDeltaSum, positionDeltaSquaredSum, velocityDeltaSum, rotationDeltaSum;
            public float maxPositionDelta, maxVelocityDelta, maxRotationDelta;
            public long scheduledPositionMoves, scheduledRotationMoves;
            public double scheduledPositionSum, scheduledRotationSum;
            public float maxScheduledPosition, maxScheduledRotation;
        }
        // Only detached values go to the worker. In particular no Unity objects,
        // body interfaces, session predicates or live ring arrays are retained.
        private sealed class Report
        {
            [JsonIgnore] public string destination;
            public int schemaVersion = 4;
            public DateTime observedUtc;
            public string scope = "Read-only requested corrections, not proof each request applied. Kind 1=correction request; 2=client post-physics; 3=server post-batch. Each body sampled at most 5Hz per kind; unsampled calls counted. Compare matching race segments AND ticks, never tick alone. Segment numbers are process-local; align using track, start tick and transition time. No traffic payloads or identity credentials. Capture runs on the main thread; JSON and disk run on one background worker. At most one pending snapshot; newer captures coalesce older pending captures. Worker timings describe the previous completed write, not main-thread stalls.";
            public bool enabled;
            public string disabledReason;
            public int capacity = Capacity, bodyCapacity = BodyCapacity;
            public double elapsedSeconds, hookMilliseconds, maximumHookMilliseconds;
            public double captureMilliseconds, priorCaptureMilliseconds;
            public double priorWorkerMilliseconds, priorWorkerSerializationMilliseconds, priorWorkerDiskMilliseconds;
            public long correctionCalls, correctionSamples, poseSamples, overwrittenSamples, bodyEvictions;
            public LatestSnapshotWriter<Report>.Statistics writerAtCapture;
            public Segment[] segments = new Segment[PrivatePhysicsDiagnostics.segments.Length];
            public string inputScope = "Segment inputAndTraffic counters cover this process. Generated and sent ticks refer to the local client. Server arrival compares each driver's newest received sample with the last completed simulation tick, including repeated packets. Arrival counts are distinct from per-step future fills, holds and guess attempts. A lane-budget veto keeps server motion and does not establish contact.";
            public BodySummary?[] bodies = new BodySummary?[BodyCapacity];
            public Sample[] samples = Array.Empty<Sample>();
            public Sample[] contactSamples = new Sample[PrivatePhysicsDiagnostics.contactSamples.Length];
            public CorrectionSummary[] correctionSummaries = new CorrectionSummary[PrivatePhysicsDiagnostics.correctionSummaries.Length];
            public long completedClientTeleports;
            public TeleportEvent[] recentClientTeleports = new TeleportEvent[PrivatePhysicsDiagnostics.teleports.Length];
            public string motionScope = "Teleport events record the transform immediately before and after a completed native client teleport. Age in ticks is signed client tick minus pending server tick when both are known. Local correction moves record targets passed to and accepted by MovePosition or MoveRotation. Post-physics poses include subsequent physics and collisions.";
            public string retainedScope = "Contact samples are requested corrections while native collision uncertainty is true, not proof of car contact or applied correction. Fixed 128-sample rings per local/remote role, sorted by sequence when analyzing; empty rows have sequence 0. Segment-local all-call summaries retain local/remote and uncertainty separation for the latest eight segments, even after bodies leave the registry. Pose-only post-race samples cannot overwrite these records.";
        }

        internal static void Install(Func<bool> isPrivateSession, string evidenceDirectory)
        {
            if (installed || disabled) return;
            try
            {
                if (isPrivateSession == null || string.IsNullOrEmpty(evidenceDirectory))
                    throw new ArgumentException("Private physics observation requires a session predicate and evidence directory.");
                isPrivate = isPrivateSession;
                outputPath = Path.Combine(evidenceDirectory, "private-physics-diagnostics.json");
                origin = Stopwatch.GetTimestamp();
                writer = new LatestSnapshotWriter<Report>(WriteReport, WriteFailure, "CSE private physics diagnostics");
                pendingTick = AccessTools.FieldRefAccess<ClientRigidbody, uint>("pendingRemoteTickNumber");
                markedTeleport = AccessTools.FieldRefAccess<ClientRigidbody, bool>("pendingRemoteTeleported");
                clientBodies = AccessTools.FieldRefAccess<PhysicsClient, List<ClientRigidbody>>("clientRigidbodies");
                clientTick = AccessTools.FieldRefAccess<PhysicsClient, uint>("clientTickNumber");
                var harmony = new Harmony(Owner);
                harmony.Patch(Method(typeof(ClientRigidbody), "PrePhysicsUpdate"),
                    prefix: Hook(nameof(BeforeBody)), transpiler: Hook(nameof(TagTeleportSites)), finalizer: Hook(nameof(AfterBody)));
                harmony.Patch(Method(typeof(PhysicsClientCorrector), "TeleportRigidbody"),
                    prefix: Hook(nameof(BeforeTeleport)), postfix: Hook(nameof(AfterTeleport)));
                harmony.Patch(Method(typeof(PhysicsClientCorrector), "CorrectRigidbody"), prefix: Hook(nameof(Correction)),
                    transpiler: Hook(nameof(ObserveMoveCalls)), finalizer: Hook(nameof(AfterCorrection)));
                harmony.Patch(Method(typeof(PhysicsClient), "PostPhysicsUpdate"), postfix: Hook(nameof(ClientPost)));
                harmony.Patch(Method(typeof(PhysicsServer), "OnFramesSimulated"), postfix: Hook(nameof(ServerPost)));
                harmony.Patch(Method(typeof(PhysicsServer), "InterpolateMissingUserInputsFromFuture"), postfix: Hook(nameof(FutureFill)));
                harmony.Patch(Method(typeof(PhysicsServer), "TryExtrapolateMissingUserInputsFromPast"), postfix: Hook(nameof(Hold)));
                harmony.Patch(Method(typeof(PhysicsServer), "GuessUserInputs"), prefix: Hook(nameof(Guess)));
                harmony.Patch(Method(typeof(PhysicsServer), "BeginNetworkedPhysics"), postfix: Hook(nameof(ServerBegin)));
                harmony.Patch(Method(typeof(PhysicsClient), "UserCode_RpcSetIsPhysicsNetworked"), postfix: Hook(nameof(ClientBegin)));
                installed = true;
            }
            catch (Exception error) { Disable(error); }
        }

        private static MethodInfo Method(Type type, string name)
        { return AccessTools.DeclaredMethod(type, name) ?? throw new MissingMethodException(type.FullName, name); }
        private static HarmonyMethod Hook(string name)
        { return new HarmonyMethod(typeof(PrivatePhysicsDiagnostics), name); }
        private static bool Active()
        { return !disabled && installed && isPrivate != null && isPrivate(); }
        private static void Disable(Exception error)
        {
            PrivateMotionMetrics.Enabled = false;
            disabled = true;
            // Error type only: exception messages can contain paths or session data.
            disabledReason = error.GetType().Name;
            dirty = true;
        }
        private static void Account(long start)
        {
            long elapsed = Stopwatch.GetTimestamp() - start;
            hookTicks += elapsed;
            if (elapsed > maxHookTicks) maxHookTicks = elapsed;
        }

        private static void BeforeBody(ClientRigidbody __instance, uint clientTickNumber, out BodyContext __state)
        {
            __state = activeBody;
            if (disabled || !installed) return;
            long start = Stopwatch.GetTimestamp();
            try
            {
                if (!Active()) return;
                activeBody = new BodyContext { body = __instance, clientTick = clientTickNumber,
                    pendingServerTick = pendingTick(__instance) };
            }
            catch (Exception error) { Disable(error); }
            finally { Account(start); }
        }
        private static Exception AfterBody(Exception __exception, BodyContext __state)
        {
            activeBody = __state;
            return __exception; // Preserve a native failure exactly; do not swallow it.
        }

        // The four ordered call sites in the pinned native method are distinct.
        // Other callers, including a pending server recovery consumed at clock reset,
        // go through the same observed native helper without a synthetic branch tag.
        private static IEnumerable<CodeInstruction> TagTeleportSites(IEnumerable<CodeInstruction> instructions)
        {
            var native = Method(typeof(PhysicsClientCorrector), "TeleportRigidbody");
            int site = 0;
            foreach (var code in instructions)
            {
                if (!code.Calls(native)) { yield return code; continue; }
                yield return new CodeInstruction(code) { opcode = OpCodes.Ldc_I4, operand = ++site };
                yield return new CodeInstruction(OpCodes.Call, Method(typeof(PrivatePhysicsDiagnostics), nameof(MarkNextTeleport)));
                yield return new CodeInstruction(code.opcode, code.operand);
            }
            if (site != 4) throw new InvalidOperationException("Unexpected native physics teleport branches.");
        }
        private static void MarkNextTeleport(TeleportCause cause) { teleportSite = cause; }
        private static void BeforeTeleport(Transform transform, Rigidbody rigidbody, in NetworkRigidbodySnapshot snapshot, out TeleportEvent __state)
        {
            __state = default(TeleportEvent);
            var cause = teleportSite;
            teleportSite = TeleportCause.Unknown;
            if (disabled || !installed) return;
            try
            {
                if (!NetworkClient.active || NetworkServer.active || !Active() || transform == null || rigidbody == null) return;
                var body = activeBody.body;
                bool inBody = body != null && body.netId == snapshot.netId && ReferenceEquals(body.rigidbody, rigidbody);
                var client = PhysicsClient.Instance;
                if (!inBody)
                {
                    body = null;
                    if (client != null)
                        foreach (var candidate in clientBodies(client))
                            if (candidate.netId == snapshot.netId && ReferenceEquals(candidate.rigidbody, rigidbody))
                            { body = candidate; break; }
                }
                var car = body?.ccssr;
                if (car == null) CcssrRegistry.ReadOnly.TryGetValue(snapshot.netId, out car);
                var owner = car?.FindOwnerClient();
                uint tick = inBody ? activeBody.clientTick : client != null ? clientTick(client) : 0;
                uint server = body != null ? pendingTick(body) : 0;
                bool marked = body != null && markedTeleport(body);
                if (cause == TeleportCause.Unknown && marked) cause = TeleportCause.ServerMarkedRecovery;
                __state = new TeleportEvent {
                    cause = cause == TeleportCause.EmergencyThreshold ? "emergency-threshold" :
                        cause == TeleportCause.RestingThreshold ? "resting-threshold" :
                        cause == TeleportCause.FutureSnapshot ? "future-or-current-snapshot" :
                        cause == TeleportCause.ServerMarkedRecovery ? "server-marked-recovery" : "unknown",
                    netId = snapshot.netId, clientTick = tick, serverTick = server,
                    clientTickKnown = inBody || client != null, serverTickKnown = server != 0,
                    serverMarked = marked, serverMarkKnown = body != null,
                    ageTicks = (inBody || client != null) && server != 0 ? (long)tick - server : 0,
                    local = owner != null && owner == ConnectedClient.FindLocalClient(), ownershipKnown = car != null,
                    before = new XYZ(transform.position), beforeRotation = new XYZW(transform.rotation),
                    segment = segmentNumber, monotonicSeconds = (double)(Stopwatch.GetTimestamp() - origin) / Stopwatch.Frequency
                };
            }
            catch (Exception error) { Disable(error); }
        }
        private static void AfterTeleport(Transform transform, TeleportEvent __state)
        {
            if (__state.cause == null) return;
            try
            {
                Vector3 position = transform.position;
                Quaternion rotation = transform.rotation;
                var from = __state.before; var q = __state.beforeRotation;
                __state.distance = Vector3.Distance(new Vector3(from.x, from.y, from.z), position);
                __state.rotationDegrees = Quaternion.Angle(new Quaternion(q.x, q.y, q.z, q.w), rotation);
                __state.after = new XYZ(position); __state.afterRotation = new XYZW(rotation);
                __state.sequence = ++teleportCount;
                int half = teleports.Length / 2;
                if (__state.local) { teleports[nextLocalTeleport] = __state; nextLocalTeleport = (nextLocalTeleport + 1) % half; }
                else { teleports[half + nextRemoteTeleport] = __state; nextRemoteTeleport = (nextRemoteTeleport + 1) % half; }
                dirty = true;
            }
            catch (Exception error) { Disable(error); }
        }

        private static IEnumerable<CodeInstruction> ObserveMoveCalls(IEnumerable<CodeInstruction> instructions)
        {
            var move = Method(typeof(Rigidbody), "MovePosition");
            var rotate = Method(typeof(Rigidbody), "MoveRotation");
            int positions = 0, rotations = 0;
            foreach (var code in instructions)
            {
                if (code.Calls(move))
                {
                    positions++;
                    yield return new CodeInstruction(code) { opcode = OpCodes.Call, operand = Method(typeof(PrivatePhysicsDiagnostics), nameof(MovePosition)) };
                }
                else if (code.Calls(rotate))
                {
                    rotations++;
                    yield return new CodeInstruction(code) { opcode = OpCodes.Call, operand = Method(typeof(PrivatePhysicsDiagnostics), nameof(MoveRotation)) };
                }
                else yield return code;
            }
            if (positions != 1 || rotations != 1) throw new InvalidOperationException("Unexpected native rigidbody move sites.");
        }
        private static void MovePosition(Rigidbody body, Vector3 target)
        {
            body.MovePosition(target);
            if (!ReferenceEquals(body, localBlend.body)) return;
            try { RecordMove(true, Vector3.Distance(localBlend.position, target)); }
            catch (Exception error) { Disable(error); }
        }
        private static void MoveRotation(Rigidbody body, Quaternion target)
        {
            body.MoveRotation(target);
            if (!ReferenceEquals(body, localBlend.body)) return;
            try { RecordMove(false, Quaternion.Angle(localBlend.rotation, target)); }
            catch (Exception error) { Disable(error); }
        }
        private static void RecordMove(bool position, float magnitude)
        {
            int slot = CorrectionSlot(true, localBlend.uncertainty);
            ref var summary = ref correctionSummaries[slot];
            if (position)
            {
                summary.scheduledPositionMoves++; summary.scheduledPositionSum += magnitude;
                summary.maxScheduledPosition = Mathf.Max(summary.maxScheduledPosition, magnitude);
            }
            else
            {
                summary.scheduledRotationMoves++; summary.scheduledRotationSum += magnitude;
                summary.maxScheduledRotation = Mathf.Max(summary.maxScheduledRotation, magnitude);
            }
            if (localBlend.sequence > 0)
            {
                ref var sample = ref samples[localBlend.sampleIndex];
                if (sample.sequence != localBlend.sequence) return;
                if (position) { sample.positionMoveScheduled = true; sample.scheduledPositionDistance = magnitude; }
                else { sample.rotationMoveScheduled = true; sample.scheduledRotationDegrees = magnitude; }
                if (localBlend.uncertainty && contactSamples[localBlend.contactIndex].sequence == sample.sequence)
                    contactSamples[localBlend.contactIndex] = sample;
            }
        }
        private static Exception AfterCorrection(Exception __exception)
        {
            localBlend = default(LocalBlend);
            return __exception;
        }

        private static int FindBody(uint netId, IClientControlledServerSimulatedRigidbody ccssr)
        {
            for (int i = 0; i < bodies.Length; i++)
                if (bodies[i].netId == netId && ReferenceEquals(bodies[i].ccssr, ccssr)) return i;
            for (int i = 0; i < bodies.Length; i++)
                if (bodies[i].ccssr == null)
                { bodies[i] = new Body { netId = netId, ccssr = ccssr }; return i; }
            int index = nextBody;
            nextBody = (nextBody + 1) % BodyCapacity;
            bodyEvictions++;
            bodies[index] = new Body { netId = netId, ccssr = ccssr };
            return index;
        }
        private static void Add(Sample sample)
        {
            sample.sequence = ++sampleSequence;
            sample.segment = segmentNumber;
            samples[next] = sample;
            next = (next + 1) % Capacity;
            if (count == Capacity) overwritten++; else count++;
            dirty = true;
        }

        private static int CorrectionSlot(bool local, bool uncertainty)
        {
            return ((System.Math.Max(1, segmentNumber) - 1) % segments.Length) * 4
                + (local ? 0 : 2) + (uncertainty ? 1 : 0);
        }
        private static void RetainCorrection(bool local, bool uncertainty, float position, float velocity, float rotation)
        {
            int slot = CorrectionSlot(local, uncertainty);
            var summary = correctionSummaries[slot];
            if (summary.segment != segmentNumber) summary = default(CorrectionSummary);
            summary.segment = segmentNumber; summary.local = local; summary.uncertainty = uncertainty;
            summary.count++; summary.positionDeltaSum += position;
            summary.positionDeltaSquaredSum += (double)position * position;
            summary.velocityDeltaSum += velocity; summary.rotationDeltaSum += rotation;
            summary.maxPositionDelta = Mathf.Max(summary.maxPositionDelta, position);
            summary.maxVelocityDelta = Mathf.Max(summary.maxVelocityDelta, velocity);
            summary.maxRotationDelta = Mathf.Max(summary.maxRotationDelta, rotation);
            correctionSummaries[slot] = summary;
        }

        private static void RetainContact(Sample sample)
        {
            if (!sample.uncertainty) return;
            sample.sequence = sampleSequence; sample.segment = segmentNumber;
            if (sample.local)
            { contactSamples[nextLocalContact] = sample; nextLocalContact = (nextLocalContact + 1) % 128; }
            else
            { contactSamples[128 + nextRemoteContact] = sample; nextRemoteContact = (nextRemoteContact + 1) % 128; }
        }
        private static Sample Make(int kind, uint netId, IClientControlledServerSimulatedRigidbody ccssr,
            in NetworkRigidbodySnapshot snapshot, long now, uint tick, bool tickKnown)
        {
            var owner = ccssr.FindOwnerClient();
            var localClient = ConnectedClient.FindLocalClient();
            return new Sample { kind = kind, netId = netId, tick = tick, tickKnown = tickKnown,
                monotonicSeconds = (double)(now - origin) / Stopwatch.Frequency,
                local = owner != null && localClient != null && owner == localClient,
                serverControlled = ccssr.IsFullyServerControlled, uncertainty = ccssr.IsUncertaintyExpected,
                freeFalling = ccssr.IsFreeFalling, position = new XYZ(snapshot.position),
                rotation = new XYZW(snapshot.rotation), velocity = new XYZ(snapshot.velocity),
                angularVelocity = new XYZ(snapshot.angularVelocity), rttSeconds = NetworkTime.rtt };
        }
        private static void Correction(float correctionStrengthMultiplier, CorrectionMask correctionReasons,
            IClientControlledServerSimulatedRigidbody ccssr, in NetworkRigidbodySnapshot currentState,
            in NetworkRigidbodySnapshot desiredState)
        {
            localBlend = default(LocalBlend);
            if (disabled || !installed) return;
            long start = Stopwatch.GetTimestamp();
            try
            {
                if (!Active() || ccssr == null) return;
                calls++;
                int index = FindBody(currentState.netId, ccssr);
                var body = bodies[index];
                body.calls++;
                float dp = Vector3.Distance(currentState.position, desiredState.position);
                float dv = Vector3.Distance(currentState.velocity, desiredState.velocity);
                float dr = Quaternion.Angle(currentState.rotation, desiredState.rotation);
                float da = Vector3.Distance(currentState.angularVelocity, desiredState.angularVelocity);
                var owner = ccssr.FindOwnerClient();
                var localClient = ConnectedClient.FindLocalClient();
                bool local = owner != null && localClient != null && owner == localClient;
                bool uncertainty = ccssr.IsUncertaintyExpected;
                RetainCorrection(local, uncertainty, dp, dv, dr);
                if (local) localBlend = new LocalBlend { body = ccssr.CachedRigidbody, position = currentState.position,
                    rotation = currentState.rotation, uncertainty = uncertainty };
                body.maxPositionDelta = Mathf.Max(body.maxPositionDelta, dp);
                body.maxVelocityDelta = Mathf.Max(body.maxVelocityDelta, dv);
                body.maxRotationDelta = Mathf.Max(body.maxRotationDelta, dr);
                body.maxAngularVelocityDelta = Mathf.Max(body.maxAngularVelocityDelta, da);
                dirty = true;
                if (start < body.nextCorrection) { bodies[index] = body; return; }
                body.nextCorrection = start + Stopwatch.Frequency / 5;
                body.samples++;
                bodies[index] = body;
                bool contextKnown = activeBody.body != null && ReferenceEquals(activeBody.body.ccssr, ccssr);
                var sample = Make(1, currentState.netId, ccssr, in currentState, start,
                    contextKnown ? activeBody.clientTick : 0, contextKnown);
                sample.pendingServerTick = contextKnown ? activeBody.pendingServerTick : 0;
                sample.pendingTickKnown = contextKnown;
                sample.correctionReasons = (int)correctionReasons;
                sample.strengthMultiplier = correctionStrengthMultiplier;
                sample.positionDelta = dp; sample.velocityDelta = dv;
                sample.rotationDeltaDegrees = dr; sample.angularVelocityDelta = da;
                sample.desiredPosition = new XYZ(desiredState.position);
                sample.desiredRotation = new XYZW(desiredState.rotation);
                sample.desiredVelocity = new XYZ(desiredState.velocity);
                sample.desiredAngularVelocity = new XYZ(desiredState.angularVelocity);
                if (local) { localBlend.sampleIndex = next; localBlend.contactIndex = nextLocalContact; }
                Add(sample);
                if (local) localBlend.sequence = sampleSequence;
                RetainContact(sample);
                correctionSamples++;
            }
            catch (Exception error) { Disable(error); }
            finally { Account(start); }
        }

        private static void ClientPost(PhysicsClient __instance)
        {
            if (disabled || !installed) return;
            long start = Stopwatch.GetTimestamp();
            try
            {
                if (Active() && NetworkClient.active && !NetworkServer.active)
                    CapturePoses(2, clientTick(__instance), start);
            }
            catch (Exception error) { Disable(error); }
            finally { Account(start); }
        }
        private static void ServerPost(PhysicsServer __instance)
        {
            if (disabled || !installed) return;
            long start = Stopwatch.GetTimestamp();
            try
            {
                if (Active() && NetworkServer.active && !NetworkClient.active)
                {
                    PrivateMotionMetrics.Current.lastCompletedServerTick = __instance.LastSimulatedTickNumber;
                    CapturePoses(3, __instance.LastSimulatedTickNumber, start);
                }
            }
            catch (Exception error) { Disable(error); }
            finally { Account(start); }
        }
        private static void CapturePoses(int kind, uint tick, long now)
        {
            for (int i = 0; i < bodies.Length; i++)
            {
                var body = bodies[i];
                var ccssr = body.ccssr;
                if (ccssr == null || now < body.nextPose) continue;
                IClientControlledServerSimulatedRigidbody registered;
                if (!CcssrRegistry.ReadOnly.TryGetValue(body.netId, out registered) || !ReferenceEquals(registered, ccssr)) continue;
                body.nextPose = now + Stopwatch.Frequency / 5;
                bodies[i] = body;
                var rigidbody = ccssr.CachedRigidbody;
                var transform = ccssr.CachedTransform;
                if (rigidbody == null || transform == null) continue;
                // Post-physics state, never an asynchronous Update pose labeled as a tick.
                var snapshot = PrivatePhysicsPose.FromBody(body.netId, transform, rigidbody);
                Add(Make(kind, body.netId, ccssr, in snapshot, now, tick, true));
                poseSamples++;
            }
        }

        private static void ServerBegin(PhysicsServer __instance)
        {
            if (disabled || !installed) return;
            try { if (Active() && NetworkServer.active && !NetworkClient.active) BeginSegment(__instance.LastSimulatedTickNumber, true); }
            catch (Exception error) { Disable(error); }
        }
        private static bool HumanInput(ServerRigidbody body)
        {
            try { return PrivateMotionMetrics.Enabled && body.connectedClient != null && !body.IsFullyServerControlled; }
            catch (Exception error) { Disable(error); return false; }
        }
        private static void FutureFill(ServerRigidbody serverRigidbody)
        { if (HumanInput(serverRigidbody)) PrivateMotionMetrics.Current.futureFills++; }
        private static void Hold(ServerRigidbody serverRigidbody, bool __result)
        { if (__result && HumanInput(serverRigidbody)) PrivateMotionMetrics.Current.heldInputs++; }
        private static void Guess(ServerRigidbody serverRigidbody)
        { if (HumanInput(serverRigidbody)) PrivateMotionMetrics.Current.guessAttempts++; }
        private static void ClientBegin(bool v, uint serverTickNumber)
        {
            if (disabled || !installed) return;
            try { if (v && Active() && NetworkClient.active && !NetworkServer.active) BeginSegment(serverTickNumber, false); }
            catch (Exception error) { Disable(error); }
        }
        private static void BeginSegment(uint tick, bool server)
        {
            SnapshotMotionCounters();
            PrivateMotionMetrics.Current = default(PrivateMotionMetrics.Counts);
            PrivateMotionMetrics.Enabled = true;
            segmentNumber++;
            Array.Clear(correctionSummaries, ((segmentNumber - 1) % segments.Length) * 4, 4);
            for (int i = 0; i < contactSamples.Length; i++)
                if (contactSamples[i].segment <= segmentNumber - segments.Length)
                    contactSamples[i] = default(Sample);
            var state = GameStateManager.Instance;
            segments[(segmentNumber - 1) % segments.Length] = new Segment { number = segmentNumber,
                utcTicks = DateTime.UtcNow.Ticks, startTick = tick, server = server,
                trackId = state == null ? null : state.ActiveTrackDescriptorID };
            Array.Clear(bodies, 0, bodies.Length);
            activeBody = default(BodyContext);
            nextRegistryRefresh = 0;
            nextBody = 0;
            dirty = true;
        }
        private static void SnapshotMotionCounters()
        {
            if (segmentNumber > 0)
                segments[(segmentNumber - 1) % segments.Length].inputAndTraffic = PrivateMotionMetrics.Current;
        }

        internal static void Update()
        {
            if ((!installed && !disabled) || writeFailed) return;
            long now = Stopwatch.GetTimestamp();
            try
            {
                if (!disabled && Active() && now >= nextRegistryRefresh)
                {
                    nextRegistryRefresh = now + Stopwatch.Frequency;
                    for (int i = 0; i < bodies.Length; i++)
                    {
                        IClientControlledServerSimulatedRigidbody registered;
                        if (bodies[i].ccssr != null && (!CcssrRegistry.ReadOnly.TryGetValue(bodies[i].netId, out registered)
                            || !ReferenceEquals(registered, bodies[i].ccssr))) bodies[i] = default(Body);
                    }
                    // Interface enumeration may allocate: deliberately outside physics hooks.
                    foreach (var pair in CcssrRegistry.ReadOnly)
                        if (pair.Value != null) FindBody(pair.Key, pair.Value);
                }
                if (!dirty || now < nextFlush || outputPath == null) return;
                nextFlush = now + 2 * Stopwatch.Frequency;
                QueueSnapshot(now);
            }
            catch (Exception error) { Disable(error); }
        }
        private static Report GetWritableReport()
        {
            for (int i = 0; i < reportBuffers.Length; i++)
            {
                var report = reportBuffers[i];
                if (report == null) return reportBuffers[i] = new Report();
                // Only this producer can subsequently submit the free buffer.
                if (!writer.Owns(report)) return report;
            }
            throw new InvalidOperationException("All physics diagnostic snapshot buffers are in use.");
        }

        private static void QueueSnapshot(long now)
        {
            long started = Stopwatch.GetTimestamp();
            var report = GetWritableReport();
            // Keep the JSON array exact while the ring warms up. Once full,
            // each buffer keeps its 512-entry array for the rest of the session.
            if (report.samples.Length != count) report.samples = new Sample[count];
            int oldest = (next - count + Capacity) % Capacity;
            int first = Math.Min(count, Capacity - oldest);
            Array.Copy(samples, oldest, report.samples, 0, first);
            Array.Copy(samples, 0, report.samples, first, count - first);
            for (int i = 0; i < bodies.Length; i++)
            {
                var body = bodies[i];
                if (body.ccssr == null) report.bodies[i] = null;
                else report.bodies[i] = new BodySummary { netId = body.netId, correctionCalls = body.calls,
                    sampledCorrectionCalls = body.samples, maxPositionDelta = body.maxPositionDelta,
                    maxVelocityDelta = body.maxVelocityDelta, maxRotationDelta = body.maxRotationDelta,
                    maxAngularVelocityDelta = body.maxAngularVelocityDelta };
            }
            SnapshotMotionCounters();
            Array.Copy(segments, report.segments, segments.Length);
            Array.Copy(contactSamples, report.contactSamples, contactSamples.Length);
            Array.Copy(correctionSummaries, report.correctionSummaries, correctionSummaries.Length);
            Array.Copy(teleports, report.recentClientTeleports, teleports.Length);
            report.destination = outputPath;
            report.observedUtc = DateTime.UtcNow;
            report.enabled = !disabled;
            report.disabledReason = disabledReason;
            report.elapsedSeconds = (double)(now - origin) / Stopwatch.Frequency;
            report.correctionCalls = calls;
            report.correctionSamples = correctionSamples;
            report.poseSamples = poseSamples;
            report.overwrittenSamples = overwritten;
            report.bodyEvictions = bodyEvictions;
            report.hookMilliseconds = 1000d * hookTicks / Stopwatch.Frequency;
            report.maximumHookMilliseconds = 1000d * maxHookTicks / Stopwatch.Frequency;
            report.priorCaptureMilliseconds = 1000d * captureTicks / Stopwatch.Frequency;
            report.completedClientTeleports = teleportCount;
            report.writerAtCapture = writer.GetStatistics();
            captureTicks = Stopwatch.GetTimestamp() - started;
            report.captureMilliseconds = 1000d * captureTicks / Stopwatch.Frequency;
            dirty = false;
            writer.Submit(report);
        }
        private static void WriteReport(Report report)
        {
            // Worker-only fields. Never invoke Unity APIs or inspect live recorder
            // storage here. This report owns every array passed to serialization.
            long started = Stopwatch.GetTimestamp();
            report.priorWorkerMilliseconds = 1000d * workerTicks / Stopwatch.Frequency;
            report.priorWorkerSerializationMilliseconds = 1000d * workerSerializationTicks / Stopwatch.Frequency;
            report.priorWorkerDiskMilliseconds = 1000d * workerDiskTicks / Stopwatch.Frequency;
            Directory.CreateDirectory(Path.GetDirectoryName(report.destination));
            string temporary = report.destination + ".tmp";
            long serializationTicks;
            try
            {
                using (var file = new TimedReportFile(temporary))
                using (var output = new StreamWriter(file))
                {
                    long encodingStarted = Stopwatch.GetTimestamp();
                    JsonSerializer.CreateDefault().Serialize(output, report);
                    output.Flush();
                    serializationTicks = Stopwatch.GetTimestamp() - encodingStarted - file.IoTicks;
                }
                if (File.Exists(report.destination)) File.Replace(temporary, report.destination, null);
                else File.Move(temporary, report.destination);
            }
            catch
            {
                if (File.Exists(temporary)) File.Delete(temporary);
                throw;
            }
            workerTicks = Stopwatch.GetTimestamp() - started;
            workerSerializationTicks = serializationTicks;
            workerDiskTicks = workerTicks - serializationTicks;
        }

        // Streaming interleaves encoding and file I/O. Keep the existing
        // per-worker timing fields comparable without building the JSON string.
        private sealed class TimedReportFile : FileStream
        {
            internal long IoTicks { get; private set; }
            internal TimedReportFile(string path) : base(path, FileMode.Create, FileAccess.Write, FileShare.None) { }

            public override void Write(byte[] buffer, int offset, int count)
            {
                long start = Stopwatch.GetTimestamp();
                base.Write(buffer, offset, count);
                IoTicks += Stopwatch.GetTimestamp() - start;
            }

            public override void Flush()
            {
                long start = Stopwatch.GetTimestamp();
                base.Flush();
                IoTicks += Stopwatch.GetTimestamp() - start;
            }
        }
        private static void WriteFailure(string errorType)
        {
            PrivateMotionMetrics.Enabled = false;
            // Publish the type before the volatile flags. No retry, Unity call,
            // file operation or exception propagation on the gameplay thread.
            disabledReason = errorType;
            writeFailed = true;
            disabled = true;
        }
        internal static void Shutdown()
        {
            PrivateMotionMetrics.Enabled = false;
            // Queue the final detached capture, then wait at most 250ms. A slow
            // filesystem never stalls game shutdown indefinitely. The worker is
            // background-only; if the process exits, pending evidence may be lost.
            try
            {
                if (writer != null)
                {
                    if (dirty && outputPath != null && !writeFailed) QueueSnapshot(Stopwatch.GetTimestamp());
                    writer.Complete(250);
                }
            }
            catch (Exception error) { Disable(error); }
            disabled = true;
            Array.Clear(reportBuffers, 0, reportBuffers.Length);
        }
    }

    // One active publication and at most one pending replacement. The lock only
    // protects reference/counter swaps; publication and waiting never hold it.
    internal sealed class LatestSnapshotWriter<T> where T : class
    {
        internal struct Statistics
        {
            public long submitted, coalesced, written;
            public bool pending, active, completed, failed;
        }
        private readonly object gate = new object();
        private readonly AutoResetEvent wake = new AutoResetEvent(false);
        private readonly Action<T> publish;
        private readonly Action<string> failure;
        private readonly Thread thread;
        private T pending, publishing;
        private Statistics statistics;
        private bool stopping;
        internal LatestSnapshotWriter(Action<T> publish, Action<string> failure, string name)
        {
            this.publish = publish ?? throw new ArgumentNullException(nameof(publish));
            this.failure = failure ?? throw new ArgumentNullException(nameof(failure));
            thread = new Thread(Run) { IsBackground = true, Name = name };
            thread.Start();
        }
        internal bool Submit(T snapshot)
        {
            if (snapshot == null) throw new ArgumentNullException(nameof(snapshot));
            lock (gate)
            {
                if (stopping || statistics.failed) return false;
                statistics.submitted++;
                if (pending != null) statistics.coalesced++;
                pending = snapshot;
                statistics.pending = true;
                wake.Set();
                return true;
            }
        }
        internal Statistics GetStatistics() { lock (gate) return statistics; }
        internal bool Owns(T snapshot)
        {
            lock (gate) return ReferenceEquals(snapshot, pending) || ReferenceEquals(snapshot, publishing);
        }
        internal bool Complete(int maximumWaitMilliseconds)
        {
            lock (gate)
            {
                if (!stopping)
                {
                    stopping = true;
                    if (!statistics.completed) wake.Set();
                }
            }
            return thread.Join(Math.Max(0, Math.Min(250, maximumWaitMilliseconds)));
        }
        private void Run()
        {
            try
            {
                while (true)
                {
                    T snapshot;
                    lock (gate)
                    {
                        snapshot = pending;
                        pending = null;
                        publishing = snapshot;
                        statistics.pending = false;
                        if (snapshot == null && stopping) return;
                        statistics.active = snapshot != null;
                    }
                    if (snapshot == null) { wake.WaitOne(); continue; }
                    publish(snapshot);
                    lock (gate) { publishing = null; statistics.written++; statistics.active = false; }
                }
            }
            catch (Exception error)
            {
                lock (gate)
                {
                    statistics.failed = true;
                    statistics.active = false;
                    statistics.pending = false;
                    pending = publishing = null;
                    stopping = true;
                }
                // Even a diagnostic failure callback must never escape a
                // background thread and terminate the game process.
                try { failure(error.GetType().Name); } catch (Exception) { }
            }
            finally
            {
                lock (gate) { statistics.completed = true; }
                wake.Dispose();
            }
        }
    }
}
