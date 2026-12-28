using System;
using System.Runtime.CompilerServices;
using CircuitSuperstars;
using CircuitSuperstars.NetworkPhysics;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    // Derive the turn from consecutive authoritative velocities. Car heading alone is
    // ambiguous during a slide, and the guest has no authority over the AI's route.
    internal static class PrivateAiTurnPrediction
    {
        private sealed class Motion
        {
            public Motion() { }
            internal uint Tick;
            internal Vector3 Velocity;
            internal double Yaw, TurnRate;
        }

        private static ConditionalWeakTable<ClientRigidbody, Motion> histories = new ConditionalWeakTable<ClientRigidbody, Motion>();

        internal static void Reset() { histories = new ConditionalWeakTable<ClientRigidbody, Motion>(); }

        private static bool Eligible(ClientRigidbody body)
        {
            return PrivatePhysicsReconciliation.Active && !body.isLocalRigidbody
                && body.ccssr is AutomobilePipeline car && car.IsFullyServerControlled
                && car.IsAnyWheelGrounded && !car.IsFreeFalling && !car.IsUncertaintyExpected
                && RacingTeamConfigurationManager.TryGetPlayingConfig(car.RacingTeamId, out var team) && team.isAITeam;
        }

        internal static void Observe(ClientRigidbody __instance, uint tickNumber, double serverLocalTimeAfterTick,
            in NetworkRigidbodySnapshot snapshot, bool isFullyServerControlled, bool isTeleport, bool isFreeFalling)
        {
            if (!PrivatePhysicsReconciliation.Active) return;
            if (!isFullyServerControlled || isTeleport || isFreeFalling || !Eligible(__instance))
            {
                histories.Remove(__instance);
                return;
            }
            if (double.IsInfinity(serverLocalTimeAfterTick) || double.IsNaN(serverLocalTimeAfterTick)) return;
            var state = histories.GetOrCreateValue(__instance);
            if (tickNumber <= state.Tick) return;
            uint gap = tickNumber - state.Tick;
            state.TurnRate = 0;
            var v = snapshot.velocity;
            double yaw = snapshot.angularVelocity.y;
            double dot = state.Velocity.x * v.x + state.Velocity.z * v.z;
            if (state.Tick != 0 && gap <= 6 && dot > 25)
            {
                double cross = state.Velocity.z * v.x - state.Velocity.x * v.z;
                double rate = Math.Atan2(cross, dot) / (.02 * gap);
                // Require both endpoints to confirm the direction. Use the slowest
                // measured rate and leave abrupt spins and low-speed manoeuvres native.
                if (rate * yaw > 0 && rate * state.Yaw > 0 && Math.Abs(rate) <= 3
                    && Math.Abs(yaw) <= 3 && Math.Abs(state.Yaw) <= 3)
                    state.TurnRate = Math.Sign(rate) * Math.Min(Math.Abs(rate), Math.Min(Math.Abs(yaw), Math.Abs(state.Yaw)));
            }
            state.Velocity = v;
            state.Yaw = yaw;
            state.Tick = tickNumber;
        }

        internal static void Apply(ClientRigidbody body, int ticks, in NetworkRigidbodySnapshot server,
            ref NetworkRigidbodySnapshot result)
        {
            if (ticks <= 0 || ticks >= 20 || !histories.TryGetValue(body, out var state)
                || state.TurnRate == 0 || !Eligible(body) || (server.velocity - state.Velocity).sqrMagnitude > .0001f) return;
            double duration = .02 * ticks;
            double horizon = Math.Min(duration, .16);
            double remaining = duration - horizon;
            double rate = state.TurnRate * Math.Min(1, (20 - ticks) / 6.0);
            double angle = rate * horizon;
            if (Math.Abs(angle) < .001) return;
            double sin = Math.Sin(angle), cos = Math.Cos(angle);
            // Integrate a constant-radius arc, then continue tangent once the short
            // prediction horizon expires. Preserve native vertical motion and damping.
            float along = (float)((sin / rate + remaining * cos) / duration);
            float across = (float)(((1 - cos) / rate + remaining * sin) / duration);
            var displacement = result.position - server.position;
            result.position.x = server.position.x + displacement.x * along + displacement.z * across;
            result.position.z = server.position.z + displacement.z * along - displacement.x * across;
            var velocity = result.velocity;
            result.velocity.x = (float)(velocity.x * cos + velocity.z * sin);
            result.velocity.z = (float)(velocity.z * cos - velocity.x * sin);
        }
    }
}
