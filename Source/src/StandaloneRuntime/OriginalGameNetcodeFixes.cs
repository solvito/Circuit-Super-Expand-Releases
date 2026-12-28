using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using CircuitSuperstars;
using CircuitSuperstars.NetworkPhysics;
using HarmonyLib;
using Mirror;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal static class OriginalGameNetcodeFixes
    {
        internal const string HarmonyOwner = "local.circuitsuperexpand.netcode";
        private static readonly ConditionalWeakTable<PhysicsServer, IServerState> Servers = new ConditionalWeakTable<PhysicsServer, IServerState>();
        private const uint LoopbackLeadToleranceTicks = 6;
        private const uint GuestLeadToleranceTicks = 4;
        private const double LoopbackSnapshotMaxAgeSeconds = .06;
        private const double GuestSnapshotMaxAgeSeconds = .25;
        private const double GuestClockMaxAgeSeconds = 6;
        private const double LeadObservationMaxGapSeconds = .20;
        private const double LeadMinimumDurationSeconds = .50;
        private const double ServerPhaseToleranceSeconds = .06;

        private enum LeadWatch { Inactive, Loopback, Guest }

        private sealed class ClientState
        {
            public ClientState() { }
            internal bool AwaitingPost, NeedsClockRealign;
            internal uint InputGeneration;
            internal LeadWatch LeadWatchMode;
            internal ulong RequestedClockGeneration, JumpClockGeneration;
            internal uint FirstLeadObservationTick, LastLeadObservationTick;
            internal double LeadSince, LastLeadObservationTime;
        }
        private static readonly ConditionalWeakTable<PhysicsClient, ClientState> Clients = new ConditionalWeakTable<PhysicsClient, ClientState>();
        private static readonly RecentClockIntervals ClockIntervals = new RecentClockIntervals();
        private static Func<bool> PrivateSession;
        private static Func<string> PrivateClientEndpoint;
        private static double ClockLastPongTime, ClockOffsetLowerBound;
        private static bool ClockReady;
        private static ulong ClockGeneration;
        private static readonly AccessTools.FieldRef<PhysicsClient, uint> ClientTick = AccessTools.FieldRefAccess<PhysicsClient, uint>("clientTickNumber");
        private static readonly AccessTools.FieldRef<PhysicsClient, uint> ServerTickSeen = AccessTools.FieldRefAccess<PhysicsClient, uint>("lastServerTickNumber");
        private static readonly AccessTools.FieldRef<PhysicsClient, bool> Networked = AccessTools.FieldRefAccess<PhysicsClient, bool>("isPhysicsNetworked");
        private static readonly AccessTools.FieldRef<PhysicsClient, List<ClientRigidbody>> ClientBodies = AccessTools.FieldRefAccess<PhysicsClient, List<ClientRigidbody>>("clientRigidbodies");
        private static readonly AccessTools.FieldRef<PhysicsClient, PhysicsClientSnapshotBundle> Transmission = AccessTools.FieldRefAccess<PhysicsClient, PhysicsClientSnapshotBundle>("transmissionBundle");
        private static readonly AccessTools.FieldRef<PhysicsClient, double> Leftover = AccessTools.FieldRefAccess<PhysicsClient, double>("leftoverTransmissionTime");
        private static readonly AccessTools.FieldRef<PhysicsClient, Stopwatch> TransmissionTimer = AccessTools.FieldRefAccess<PhysicsClient, Stopwatch>("transmissionTimer");
        private static readonly AccessTools.FieldRef<ClientRigidbody, uint> PendingTick = AccessTools.FieldRefAccess<ClientRigidbody, uint>("pendingRemoteTickNumber");
        private static readonly AccessTools.FieldRef<ClientRigidbody, uint> ProcessedTick = AccessTools.FieldRefAccess<ClientRigidbody, uint>("lastProcessedRemoteTickNumber");
        private static readonly AccessTools.FieldRef<ClientRigidbody, uint> ReceivedAck = AccessTools.FieldRefAccess<ClientRigidbody, uint>("<ServerLastAcknowledgedTickNumber>k__BackingField");
        private static readonly AccessTools.FieldRef<ClientRigidbody, bool> PendingTeleport = AccessTools.FieldRefAccess<ClientRigidbody, bool>("pendingRemoteTeleported");
        private static readonly AccessTools.FieldRef<ClientRigidbody, bool> PendingControlled = AccessTools.FieldRefAccess<ClientRigidbody, bool>("pendingIsFullyServerControlled");
        private static readonly AccessTools.FieldRef<ClientRigidbody, NetworkRigidbodySnapshotWithExtras> PendingSnapshot = AccessTools.FieldRefAccess<ClientRigidbody, NetworkRigidbodySnapshotWithExtras>("pendingRemoteSnapshot");
        private static readonly AccessTools.FieldRef<ClientRigidbody, double> PendingTime = AccessTools.FieldRefAccess<ClientRigidbody, double>("serverTimeAfterPendingRemoteTick");
        private static readonly AccessTools.FieldRef<ClientRigidbody, uint> SoftenUntil = AccessTools.FieldRefAccess<ClientRigidbody, uint>("softenCorrectionsUntilClientTickNumber");
        private static readonly FieldInfo Rtt = RequiredField(typeof(NetworkTime), "_rtt"), Offset = RequiredField(typeof(NetworkTime), "_offset"),
            OffsetMin = RequiredField(typeof(NetworkTime), "offsetMin"), OffsetMax = RequiredField(typeof(NetworkTime), "offsetMax");
        private static readonly Func<double> LocalTime = (Func<double>)Delegate.CreateDelegate(typeof(Func<double>), RequiredMethod(typeof(NetworkTime), "LocalTime"));
        private static readonly Action<PhysicsServer> SendResult = (Action<PhysicsServer>)Delegate.CreateDelegate(typeof(Action<PhysicsServer>), RequiredMethod(typeof(PhysicsServer), "SendSimulationResultToAllClients"));
        private static readonly Action<PhysicsServer, PhysicsServerConfig, long> KickBehind = (Action<PhysicsServer, PhysicsServerConfig, long>)Delegate.CreateDelegate(typeof(Action<PhysicsServer, PhysicsServerConfig, long>), RequiredMethod(typeof(PhysicsServer), "KickFallingBehindClients"));
        private static readonly AccessTools.FieldRef<PhysicsServer, long> LastSimulationTime = AccessTools.FieldRefAccess<PhysicsServer, long>("stopwatchTicksAtLastSimulation");
        private static readonly AccessTools.FieldRef<PhysicsServer, Stopwatch> ServerClock = AccessTools.FieldRefAccess<PhysicsServer, Stopwatch>("stopwatch");
        private static readonly AccessTools.FieldRef<PhysicsServer, List<ServerRigidbody>> ServerBodies = AccessTools.FieldRefAccess<PhysicsServer, List<ServerRigidbody>>("serverRigidbodies");
        private static readonly ConditionalWeakTable<PhysicsServer, IServerState>.CreateValueCallback NewServer = BuildServerFactory();

        internal static void Install(Func<bool> privateSession, Func<string> privateClientEndpoint)
        {
            if (typeof(PhysicsServer).Module.ModuleVersionId != new Guid("4653df00-362e-424b-8431-8a37ac7cd9a4")
                || typeof(NetworkTime).Module.ModuleVersionId != new Guid("ce2191bc-212f-48c0-a7dc-6ab150e2ef63"))
                throw new InvalidOperationException("Unsupported native netcode module identity.");
            PrivateSession = privateSession ?? throw new ArgumentNullException(nameof(privateSession));
            PrivateClientEndpoint = privateClientEndpoint ?? throw new ArgumentNullException(nameof(privateClientEndpoint));
            var harmony = new Harmony(HarmonyOwner);
            harmony.Patch(RequiredMethod(typeof(PhysicsServer), "Update_BeforeMonoBehaviours"), transpiler: Hook(nameof(ServerDueTranspiler)));
            harmony.Patch(RequiredMethod(typeof(PhysicsServer), "OnFramesSimulated"), prefix: Hook(nameof(CompleteFrames)));
            harmony.Patch(RequiredMethod(typeof(PhysicsServer), "BeginNetworkedPhysics"), postfix: Hook(nameof(BeginSegment)));
            harmony.Patch(RequiredMethod(typeof(PhysicsServer), "OnDisable"), postfix: Hook(nameof(DisableServer)));
            harmony.Patch(RequiredMethod(typeof(PhysicsServer), "ServerReceivedClientRigidbodySnapshot"), prefix: Hook(nameof(AdmitServerInput)));
            harmony.Patch(RequiredMethod(typeof(PhysicsClient), "PrePhysicsUpdate"), prefix: Hook(nameof(BeforeClientStep)), postfix: Hook(nameof(AfterClientStep)));
            harmony.Patch(RequiredMethod(typeof(PhysicsClient), "UserCode_TargetNotifyRunningAhead"), prefix: Hook(nameof(CaptureClientTick)), postfix: Hook(nameof(AfterClientRewind)));
            harmony.Patch(RequiredMethod(typeof(PhysicsClient), "UserCode_RpcSetIsPhysicsNetworked"),
                postfix: Hook(nameof(BeginClientSegment)), transpiler: Hook(nameof(StartupRttTranspiler)));
            harmony.Patch(RequiredMethod(typeof(PhysicsClient), "PostPhysicsUpdate"), postfix: Hook(nameof(AfterClientPost)));
            harmony.Patch(RequiredMethod(typeof(PhysicsClient), "SendClientSnapshotBundle"), prefix: Hook(nameof(CanSend)));
            harmony.Patch(RequiredMethod(typeof(PhysicsClient), "OnDisable"), postfix: Hook(nameof(DisableClient)));
            harmony.Patch(RequiredMethod(typeof(ClientRigidbody), "StoreServerSimulationResult"), prefix: Hook(nameof(ValidSnapshotTime)));
            harmony.Patch(RequiredMethod(typeof(ClientRigidbody), "PrePhysicsUpdate"), prefix: Hook(nameof(BeforeBodyStep)),
                postfix: Hook(nameof(AfterBodyStep)), transpiler: Hook(nameof(CatchupTimeTranspiler)));
            var clockHook = Hook(nameof(OnClockPong));
            // Existing performance-observation prefix must capture the old EMA
            // before this replacement prefix runs and skips the native method.
            clockHook.priority = Priority.Last;
            harmony.Patch(RequiredMethod(typeof(NetworkTime), "OnClientPong"), prefix: clockHook);
            harmony.Patch(RequiredMethod(typeof(NetworkTime), "Reset"), postfix: Hook(nameof(ResetClock)));
        }

        private static HarmonyMethod Hook(string name) { return new HarmonyMethod(typeof(OriginalGameNetcodeFixes), name); }
        private static MethodInfo RequiredMethod(Type type, string name)
        { return AccessTools.DeclaredMethod(type, name) ?? throw new MissingMethodException(type.FullName, name); }
        private static FieldInfo RequiredField(Type type, string name)
        { return AccessTools.Field(type, name) ?? throw new MissingFieldException(type.FullName, name); }

        internal static IEnumerable<CodeInstruction> ServerDueTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions); int count = 0;
            for (int i = 2; i < code.Count; i++)
                if (code[i].opcode == OpCodes.Conv_U4 && code[i - 1].opcode == OpCodes.Mul
                    && code[i - 2].opcode == OpCodes.Ldc_R8 && (double)code[i - 2].operand == 50d)
                {
                    code.InsertRange(i + 1, new[] { new CodeInstruction(OpCodes.Ldarg_0),
                        new CodeInstruction(OpCodes.Call, RequiredMethod(typeof(OriginalGameNetcodeFixes), nameof(PrepareDueTicks))) });
                    count++; i += 2;
                }
            if (count != 1) throw new InvalidOperationException("Unexpected native due-tick IL: " + count);
            return code;
        }

        internal static uint PrepareDueTicks(uint elapsedTickTarget, PhysicsServer server)
        { return Servers.GetValue(server, NewServer).Prepare(elapsedTickTarget); }

        private static bool CompleteFrames(PhysicsServer __instance, PhysicsServerConfig config, long currentStopwatchTicks, int numFramesSimulated)
        {
            if (numFramesSimulated > 0 && (ServerClock(__instance).ElapsedTicks - currentStopwatchTicks)
                / (double)Stopwatch.Frequency / numFramesSimulated > 0.017000000923871994)
                PlayFabServerProfiler.NotifyServerLagging();
            LastSimulationTime(__instance) = currentStopwatchTicks;
            SendResult(__instance);
            Servers.GetValue(__instance, NewServer).RemoveConsumed();
            KickBehind(__instance, config, currentStopwatchTicks);
            return false;
        }

        private static void BeginSegment(PhysicsServer __instance)
        { if (!NetworkClient.active) Servers.GetValue(__instance, NewServer).Begin(); }
        private static void DisableServer(PhysicsServer __instance) { Servers.Remove(__instance); }

        internal static bool AdmitServerInput(PhysicsServer __instance, uint tickNumber, NetworkConnectionToClient sender)
        {
            if (!NetworkServer.active || !NetcodePolicies.TooFarAhead(tickNumber, __instance.LastSimulatedTickNumber)) return true;
            if (PhysicsClient.Instance != null)
                PhysicsClient.Instance.TargetNotifyRunningAhead(sender, tickNumber, __instance.LastSimulatedTickNumber);
            // Preserve native late-input/received-ack semantics for FromPast.
            return false;
        }

        private static void CaptureClientTick(PhysicsClient __instance, out uint __state) { __state = ClientTick(__instance); }
        private static void BeforeClientStep(PhysicsClient __instance, out uint __state)
        { TryClockRealignment(__instance); __state = ClientTick(__instance); }
        private static void AfterClientStep(PhysicsClient __instance, uint __state)
        {
            uint tick = ClientTick(__instance);
            if (!NetworkClient.active || NetworkServer.active || !Networked(__instance)
                || !NetcodePolicies.IsDiscontinuity(__state, tick)) return;

            ResetClient(__instance, true);
            // Unity can run queued fixed steps after a native catch-up jump.
            if (tick > __state && PrivateSession?.Invoke() == true)
            {
                var state = Clients.GetOrCreateValue(__instance);
                state.LeadWatchMode = IsPrivateLoopback() ? LeadWatch.Loopback : LeadWatch.Guest;
                state.JumpClockGeneration = ClockGeneration;
            }
        }
        private static void AfterClientRewind(PhysicsClient __instance, uint __state)
        { if (NetworkClient.active && !NetworkServer.active && __state != ClientTick(__instance)) ResetClient(__instance, true); }
        private static void BeginClientSegment(PhysicsClient __instance, bool v, uint serverTickNumber)
        {
            if (!v || !NetworkClient.active || NetworkServer.active) return;
            // A new server/connection may restart its timeline while this client
            // survives in the application. Only its explicit reliable begin is
            // allowed to lower high-water marks, never an ordinary correction.
            if (serverTickNumber < ServerTickSeen(__instance))
            {
                ServerTickSeen(__instance) = serverTickNumber;
                foreach (var body in ClientBodies(__instance)) { ProcessedTick(body) = 0; ReceivedAck(body) = 0; }
            }
            ResetClient(__instance, false);
            var state = Clients.GetOrCreateValue(__instance);
            state.NeedsClockRealign = !ClockReady;
            state.RequestedClockGeneration = ClockGeneration;
            // A queued loading pong can overstate the initial guest lead even
            // without a later native jump. Require a fresh in-race pong and
            // the same sustained, asymmetric-link-safe evidence as a jump.
            if (PrivateSession?.Invoke() == true && !IsPrivateLoopback())
            {
                state.LeadWatchMode = LeadWatch.Guest;
                state.JumpClockGeneration = ClockGeneration;
            }
        }
        private static void AfterClientPost(PhysicsClient __instance)
        {
            ClientState state;
            if (NetworkClient.active && !NetworkServer.active && Networked(__instance) && Clients.TryGetValue(__instance, out state))
                state.AwaitingPost = false;
        }
        internal static bool CanSend(PhysicsClient __instance)
        { ClientState state; return !Clients.TryGetValue(__instance, out state) || !state.AwaitingPost; }
        internal static uint InputGeneration(PhysicsClient client)
        { return Clients.GetOrCreateValue(client).InputGeneration; }
        private static void DisableClient(PhysicsClient __instance) { Clients.Remove(__instance); }

        // GhostingManager switches the full car hierarchy via a reliable RPC.
        // Unreliable poses can arrive on either side of it and native correction
        // otherwise overwrites just the root layer, including during a teleport.
        internal static void PreserveGhostLayer(ClientRigidbody body)
        {
            if (!(body.ccssr is AutomobilePipeline) || body.transform == null) return;
            ref var pose = ref PendingSnapshot(body).rigidbodySnapshot;
            int current = body.transform.gameObject.layer;
            if (pose.layer == current) return;
            var systems = RacingSystemsConfig.Instance;
            if (systems != null && (current == systems.ghostingLayer || pose.layer == systems.ghostingLayer))
                pose.layer = current;
        }

        internal static void ResetClient(PhysicsClient client, bool preservePendingTeleport)
        {
            foreach (var body in ClientBodies(client))
            {
                if (preservePendingTeleport && PendingTeleport(body) && PendingTick(body) != 0
                    && body.transform != null && body.rigidbody != null && body.transform.gameObject.activeInHierarchy)
                {
                    if (PrivateSession?.Invoke() == true) PreserveGhostLayer(body);
                    var snapshot = PendingSnapshot(body).rigidbodySnapshot;
                    PhysicsClientCorrector.TeleportRigidbody(body.transform, body.rigidbody, in snapshot);
                    ProcessedTick(body) = Math.Max(ProcessedTick(body), PendingTick(body));
                }
                body.localHistory.Clear();
                PendingTick(body) = 0; PendingTeleport(body) = false; PendingControlled(body) = false;
                SoftenUntil(body) = ClientTick(client) + PhysicsClientConfig.Instance.ticksToSoftenCorrectionsAfterCollision;
            }
            // Keep the global server high-water mark and native received ACKs.
            // Old tick-indexed action history is deliberately not replayed.
            uint tick = ClientTick(client);
            Transmission(client).Initialize(tick > 0 ? tick - 1 : 0);
            Leftover(client) = 0;
            TransmissionTimer(client).Restart();
            var state = Clients.GetOrCreateValue(client);
            state.InputGeneration = preservePendingTeleport ? unchecked(state.InputGeneration + 1) : 1;
            state.AwaitingPost = true;
            state.LeadWatchMode = LeadWatch.Inactive;
            state.LastLeadObservationTick = 0;
        }

        internal struct BodyStep { internal bool Future; internal uint Remote, PriorDecision; }
        private static void BeforeBodyStep(ClientRigidbody __instance, uint clientTickNumber, ref uint forceClientTickNumber, out BodyStep __state)
        {
            uint pending = PendingTick(__instance);
            __state = new BodyStep { Future = pending != 0 && pending >= clientTickNumber && pending > ProcessedTick(__instance),
                Remote = pending, PriorDecision = forceClientTickNumber };
        }
        private static void AfterBodyStep(ClientRigidbody __instance, uint clientTickNumber, ref uint forceClientTickNumber, BodyStep __state)
        {
            if (!__state.Future) return;
            forceClientTickNumber = NetcodePolicies.ClampCatchup(clientTickNumber, __state.Remote, __state.PriorDecision, forceClientTickNumber);
            // Native future recovery seeds a remote snapshot before PostPhysics
            // writes this step; it must not become an extra implied history tick.
            __instance.localHistory.Clear();
        }
        private static bool ValidSnapshotTime(double serverLocalTimeAfterTick) { return NetcodePolicies.Finite(serverLocalTimeAfterTick); }

        internal static IEnumerable<CodeInstruction> StartupRttTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            var getter = AccessTools.PropertyGetter(typeof(NetworkTime), "rtt");
            int match = -1, count = 0;
            for (int i = 0; i < code.Count; i++)
                if (code[i].Calls(getter)) { match = i; count++; }
            if (count != 1) throw new InvalidOperationException("Unexpected native race-start RTT reads: " + count);

            // The RPC's first argument distinguishes begin from end. Keep
            // the native RTT conversion, delay clamp, log and tick assignment.
            code[match].opcode = OpCodes.Ldarg_1;
            code[match].operand = null;
            code.Insert(match + 1, new CodeInstruction(OpCodes.Call,
                RequiredMethod(typeof(OriginalGameNetcodeFixes), nameof(StartupRtt))));
            return code;
        }

        private static bool IsPrivateLoopback()
        { return NetcodePolicies.IsVerifiedLoopback(PrivateClientEndpoint?.Invoke()); }

        internal static double StartupRtt(bool beginning)
        {
            if (beginning && NetworkClient.active && !NetworkServer.active && IsPrivateLoopback()) return 0d;
            double rtt = NetworkTime.rtt;
            return beginning && NetworkClient.active && !NetworkServer.active && PrivateSession?.Invoke() == true
                ? NetcodePolicies.GuestStartupRtt(rtt, PhysicsServerConfig.Instance.simulationDelaySeconds) : rtt;
        }

        internal static IEnumerable<CodeInstruction> CatchupTimeTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions); int count = 0;
            var getter = AccessTools.PropertyGetter(typeof(NetworkTime), "time");
            for (int i = 0; i < code.Count; i++)
                if (code[i].Calls(getter))
                {
                    // get_time has no arguments; supply the body for its stamp.
                    code[i].opcode = OpCodes.Ldarg_0; code[i].operand = null;
                    code.Insert(i + 1, new CodeInstruction(OpCodes.Call, RequiredMethod(typeof(OriginalGameNetcodeFixes), nameof(BoundedClockForBody))));
                    count++; i++;
                }
            if (count != 1) throw new InvalidOperationException("Unexpected native catch-up clock IL: " + count);
            return code;
        }
        internal static double BoundedClockForBody(ClientRigidbody body)
        {
            double stamp = PendingTime(body), age;
            float delay = PhysicsServerConfig.Instance.simulationDelaySeconds;
            if (ClockReady && NetcodePolicies.TryCatchupAge(NetworkTime.time, stamp, delay, out age)) return stamp + age;
            var client = PhysicsClient.Instance;
            if (client != null)
            {
                var state = Clients.GetOrCreateValue(client);
                state.NeedsClockRealign = true; state.RequestedClockGeneration = ClockGeneration;
            }
            // A grossly invalid age is not proof that we are a full second
            // behind. Use packet-relative RTT temporarily, then explicitly
            // realign after a valid pong and a fresh authoritative snapshot.
            return stamp + NetcodePolicies.RttCatchupAge(NetworkTime.rtt, delay);
        }

        private static void TryClockRealignment(PhysicsClient client)
        {
            ClientState state;
            if (!NetworkClient.active || NetworkServer.active || !Networked(client) || !ClockReady
                || !Clients.TryGetValue(client, out state)) return;
            bool requested = state.NeedsClockRealign;
            if (requested ? state.RequestedClockGeneration == ClockGeneration : state.LeadWatchMode == LeadWatch.Inactive) return;

            bool guest = !requested && state.LeadWatchMode == LeadWatch.Guest;
            double now;
            if (guest)
            {
                double localNow = LocalTime();
                double pongAge = localNow - ClockLastPongTime;
                if (state.JumpClockGeneration == ClockGeneration || !NetcodePolicies.Finite(pongAge)
                    || pongAge < 0 || pongAge > GuestClockMaxAgeSeconds)
                {
                    state.LastLeadObservationTick = 0;
                    return;
                }
                // Offset is client time minus server time. The lower bound
                // gives the latest plausible server phase, including asymmetric links.
                now = localNow - ClockOffsetLowerBound;
            }
            else now = NetworkTime.time;

            uint newest = 0;
            double newestAge = 0, newestStamp = 0;
            float delay = PhysicsServerConfig.Instance.simulationDelaySeconds;
            foreach (var body in ClientBodies(client))
            {
                uint tick = PendingTick(body);
                double stamp = PendingTime(body);
                if (tick > newest && tick > ProcessedTick(body)
                    && NetcodePolicies.TryCatchupAge(now, stamp, delay, out double age))
                { newest = tick; newestAge = age; newestStamp = stamp; }
            }
            if (newest == 0) return;
            uint delayTicks = (uint)(Math.Max(0, Math.Min(1, delay)) * NetcodePolicies.PhysicsHz);
            double ageTicks = newestAge * NetcodePolicies.PhysicsHz;
            ulong estimate = (ulong)newest + (uint)(guest ? Math.Ceiling(ageTicks) : ageTicks) + delayTicks;
            // Cold-clock recovery keeps the native catch-up convention.
            uint proposed = (uint)Math.Min(uint.MaxValue, requested ? estimate - 1 : estimate);
            uint nextTick = NetcodePolicies.ClampCatchup(0, newest, 0, proposed);
            uint completedTick = nextTick - 1;
            uint previous = ClientTick(client);
            if (!requested && !HasPersistentLead(state, newest, newestStamp, newestAge, previous, completedTick, guest)) return;

            state.NeedsClockRealign = false;
            if (completedTick == previous) return;
            ClientTick(client) = completedTick;
            ResetClient(client, true);
            if (!requested)
                UnityEngine.Debug.Log($"Private online physics: corrected sustained {(guest ? "guest" : "loopback")} lead of {previous - completedTick} ticks.");
        }

        private static bool HasPersistentLead(ClientState state, uint tick, double stamp,
            double age, uint current, uint aligned, bool guest)
        {
            var maxAge = guest ? GuestSnapshotMaxAgeSeconds : LoopbackSnapshotMaxAgeSeconds;
            var tolerance = guest ? GuestLeadToleranceTicks : LoopbackLeadToleranceTicks;
            if (age > maxAge || current <= aligned || current - aligned < tolerance)
            {
                state.LastLeadObservationTick = 0;
                return false;
            }
            if (tick <= state.LastLeadObservationTick) return false;

            // A queued packet burst or a single anomalous tick cannot rebase play.
            double gap = stamp - state.LastLeadObservationTime;
            if (state.LastLeadObservationTick == 0 || gap <= 0 || gap > LeadObservationMaxGapSeconds)
            {
                state.LeadSince = stamp;
                state.FirstLeadObservationTick = tick;
            }
            state.LastLeadObservationTime = stamp;
            state.LastLeadObservationTick = tick;
            double elapsed = stamp - state.LeadSince;
            if (elapsed < LeadMinimumDurationSeconds) return false;

            double serverProgress = (tick - state.FirstLeadObservationTick) / (double)NetcodePolicies.PhysicsHz;
            if (Math.Abs(serverProgress - elapsed) <= ServerPhaseToleranceSeconds) return true;
            state.LastLeadObservationTick = 0;
            return false;
        }

        private static bool OnClockPong(NetworkPongMessage message)
        {
            double now = LocalTime();
            if (!ClockIntervals.TryAdd(now, message.clientTime, message.serverTime, NetworkTime.PingWindowSize, out var sample)) return false;
            ClockLastPongTime = now;
            ClockOffsetLowerBound = sample.Low;
            ((ExponentialMovingAverage)Rtt.GetValue(null)).Add(sample.Rtt);
            OffsetMin.SetValue(null, sample.Low); OffsetMax.SetValue(null, sample.High);
            var estimate = (ExponentialMovingAverage)Offset.GetValue(null);
            if (!NetcodePolicies.Finite(estimate.Value) || estimate.Value < sample.Low || estimate.Value > sample.High)
            {
                estimate = new ExponentialMovingAverage(Math.Max(1, Math.Min(64, NetworkTime.PingWindowSize)));
                estimate.Add(sample.Seed);
                Offset.SetValue(null, estimate);
            }
            else if (sample.Midpoint >= sample.Low && sample.Midpoint <= sample.High) estimate.Add(sample.Midpoint);
            ClockReady = true; ClockGeneration = unchecked(ClockGeneration + 1);
            return false;
        }
        private static void ResetClock() { ClockIntervals.Reset(); ClockReady = false; }

        internal static bool AdmitGeneration(PhysicsServer server, ServerRigidbody body, uint generation, uint first, uint tick)
        {
            if (generation == 0 || first > tick || NetcodePolicies.TooFarAhead(tick, server.LastSimulatedTickNumber)) return false;
            return Servers.GetValue(server, NewServer).Admit(body, generation, first);
        }

        private interface IServerState
        {
            uint Prepare(uint elapsed);
            void RemoveConsumed();
            void Begin();
            bool Admit(ServerRigidbody body, uint generation, uint first);
        }
        private static ConditionalWeakTable<PhysicsServer, IServerState>.CreateValueCallback BuildServerFactory()
        {
            var frame = typeof(PhysicsServer).GetNestedType("PendingPhysicsFrame", BindingFlags.NonPublic);
            if (frame == null) throw new MissingMemberException("Native pending frame type.");
            return (ConditionalWeakTable<PhysicsServer, IServerState>.CreateValueCallback)Delegate.CreateDelegate(typeof(ConditionalWeakTable<PhysicsServer, IServerState>.CreateValueCallback),
                RequiredMethod(typeof(OriginalGameNetcodeFixes), nameof(CreateServer)).MakeGenericMethod(frame));
        }
        private static IServerState CreateServer<TFrame>(PhysicsServer server) where TFrame : struct
        { return new ServerState<TFrame>(server); }

        private sealed class ServerState<TFrame> : IServerState where TFrame : struct
        {
            private delegate int EnsureFrame(PhysicsServer server, uint tick, out TFrame frame);
            private static readonly AccessTools.FieldRef<PhysicsServer, List<TFrame>> Pending = AccessTools.FieldRefAccess<PhysicsServer, List<TFrame>>("pendingFrames");
            private static readonly AccessTools.FieldRef<PhysicsServer, List<TFrame>> Pool = AccessTools.FieldRefAccess<PhysicsServer, List<TFrame>>("recyclingPool");
            private static readonly Func<TFrame, uint> Tick = MakeTickReader();
            private static readonly Action<TFrame, uint> RemoveBody = MakeRemoveBody();
            private static readonly EnsureFrame Ensure = MakeEnsure();
            private readonly PhysicsServer server;
            private sealed class Epoch { internal uint Generation, First; public Epoch() { } }
            private ConditionalWeakTable<ServerRigidbody, Epoch> epochs = new ConditionalWeakTable<ServerRigidbody, Epoch>();
            private uint segmentBase;
            internal ServerState(PhysicsServer server) { this.server = server; }
            public void Begin()
            {
                segmentBase = server.LastSimulatedTickNumber;
                epochs = new ConditionalWeakTable<ServerRigidbody, Epoch>();
                var pending = Pending(server); var pool = Pool(server);
                pool.AddRange(pending); pending.Clear();
                foreach (var body in ServerBodies(server))
                {
                    body.fallingBehindStartStopwatchTicks = -1;
                    body.mostRecentClientTickNumber = segmentBase;
                    body.mostRecentClientUserInputs = default(NetworkRigidbodyInputs);
                    body.isTeleporting = false;
                }
            }
            public bool Admit(ServerRigidbody body, uint generation, uint first)
            {
                if (first <= segmentBase) return false;
                var epoch = epochs.GetOrCreateValue(body);
                if (generation == epoch.Generation) return first == epoch.First;
                if (generation < epoch.Generation) return false;
                if (epoch.Generation != 0)
                {
                    // The server has already checked ownership. Only retract
                    // this car's unsimulated inputs and poses from the new
                    // history origin onward. Never move the simulation clock.
                    foreach (var frame in Pending(server))
                        if (Tick(frame) >= first && Tick(frame) > server.LastSimulatedTickNumber)
                            RemoveBody(frame, body.netId);
                    if (body.mostRecentClientTickNumber >= first)
                    {
                        body.mostRecentClientTickNumber = first - 1;
                        body.mostRecentClientUserInputs = default(NetworkRigidbodyInputs);
                    }
                }
                epoch.Generation = generation;
                epoch.First = first;
                return true;
            }
            public uint Prepare(uint elapsed)
            {
                var plan = NetcodePolicies.Plan(server.LastSimulatedTickNumber, segmentBase, elapsed);
                if (plan.Overloaded)
                {
                    AppError.ReportFatalError("Server fell behind", "Unsupported simulation backlog: " + plan.Backlog + " ticks.");
                    server.EndNetworkedPhysics();
                    return server.LastSimulatedTickNumber;
                }
                for (ulong tick = (ulong)server.LastSimulatedTickNumber + 1; tick <= plan.Due; tick++)
                {
                    TFrame frame;
                    if (Ensure(server, (uint)tick, out frame) != 0)
                        throw new InvalidOperationException("Failed to prepare consecutive native physics tick.");
                }
                return plan.Due;
            }
            public void RemoveConsumed()
            {
                var pending = Pending(server); var pool = Pool(server);
                for (int i = pending.Count - 1; i >= 0; i--)
                    if (Tick(pending[i]) <= server.LastSimulatedTickNumber)
                    { pool.Add(pending[i]); pending.RemoveAt(i); }
            }
            private static Func<TFrame, uint> MakeTickReader()
            {
                var frame = Expression.Parameter(typeof(TFrame), "frame");
                return Expression.Lambda<Func<TFrame, uint>>(Expression.Field(frame, RequiredField(typeof(TFrame), "tickNumber")), frame).Compile();
            }
            private static Action<TFrame, uint> MakeRemoveBody()
            {
                // PendingPhysicsFrame is a value type owning three lists.
                // Its native method removes matching entries from all three.
                var frame = Expression.Parameter(typeof(TFrame), "frame");
                var id = Expression.Parameter(typeof(uint), "netId");
                return Expression.Lambda<Action<TFrame, uint>>(Expression.Call(frame,
                    RequiredMethod(typeof(TFrame), "RemoveRigidbody"), id), frame, id).Compile();
            }
            private static EnsureFrame MakeEnsure()
            {
                var owner = Expression.Parameter(typeof(PhysicsServer), "server");
                var tick = Expression.Parameter(typeof(uint), "tick");
                var frame = Expression.Parameter(typeof(TFrame).MakeByRefType(), "frame");
                var call = Expression.Call(owner, RequiredMethod(typeof(PhysicsServer), "TryFindCreateOrRecycleFrame"), tick, frame);
                return Expression.Lambda<EnsureFrame>(Expression.Convert(call, typeof(int)), owner, tick, frame).Compile();
            }
        }
    }
}
