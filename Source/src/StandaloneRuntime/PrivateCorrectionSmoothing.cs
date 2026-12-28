using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using CircuitSuperstars;
using CircuitSuperstars.NetworkPhysics;
using HarmonyLib;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal static class PrivateCorrectionSmoothing
    {
        internal static void Install(Harmony harmony)
        {
            harmony.Patch(AccessTools.DeclaredMethod(typeof(PhysicsClientCorrector), "CorrectRigidbody"),
                transpiler: new HarmonyMethod(typeof(PrivateCorrectionSmoothing), nameof(Transpile)));
        }

        private static bool Eligible(IClientControlledServerSimulatedRigidbody car)
        {
            if (!PrivatePhysicsReconciliation.Active || car == null || car.IsFullyServerControlled || car.IsFreeFalling) return false;
            var local = ConnectedClient.FindLocalClient();
            return local != null && car.FindOwnerClient() == local;
        }
        private static bool EligibleAi(IClientControlledServerSimulatedRigidbody car)
        {
            // Ownerless server-controlled racers are AI. Human cars temporarily
            // driven by podium/pit AI still have an owner and retain their path.
            return PrivatePhysicsReconciliation.Active && car != null && !car.IsFreeFalling
                && car.IsFullyServerControlled && car.FindOwnerClient() == null;
        }
        private static Vector3 Position(Vector3 current, Vector3 desired, float ratio, IClientControlledServerSimulatedRigidbody car)
        {
            // Include remote human racers in positional catch-up too: they can
            // be the adjacent car, and previously kept the unrestricted blend.
            bool remoteHuman=PrivatePhysicsReconciliation.Active && car != null && !car.IsFreeFalling
                && !car.IsFullyServerControlled && car.FindOwnerClient()!=null;
            bool local = Eligible(car);
            if (local || EligibleAi(car) || remoteHuman)
            {
                float error = Vector3.Distance(current, desired);
                ratio = PrivateCorrectionLimits.Position(error, ratio);
                if (local) ratio = PrivateLocalMotion.LimitContactPosition(car, error, ratio);
            }
            Vector3 adjusted = Vector3.LerpUnclamped(current, desired, ratio);
            if (local) PrivateLocalMotion.RecordPosition(car, adjusted - current);
            return adjusted;
        }
        private static Quaternion Rotation(Quaternion current, Quaternion desired, float ratio, IClientControlledServerSimulatedRigidbody car)
        {
            bool local = Eligible(car);
            if (local || EligibleAi(car)) ratio = PrivateCorrectionLimits.Rotation(Quaternion.Angle(current, desired), ratio);
            Quaternion adjusted = Quaternion.SlerpUnclamped(current, desired, ratio);
            if (local) PrivateLocalMotion.RecordRotation(car, current, adjusted);
            return adjusted;
        }
        private static Vector3 Velocity(Vector3 current, Vector3 desired, float ratio, IClientControlledServerSimulatedRigidbody car)
        {
            Vector3 adjusted = Vector3.LerpUnclamped(current, desired, ratio);
            if (Eligible(car)) PrivateLocalMotion.RecordVelocity(car, adjusted - current);
            return adjusted;
        }
        private static Vector3 AngularVelocity(Vector3 current, Vector3 desired, float ratio, IClientControlledServerSimulatedRigidbody car)
        {
            // AI needs the authoritative turning rate immediately. Limiting its
            // yaw-rate correction would prolong prediction error between packets.
            bool local = Eligible(car);
            if (local) ratio = PrivateCorrectionLimits.AngularVelocity(Vector3.Distance(current, desired), ratio);
            Vector3 adjusted = Vector3.LerpUnclamped(current, desired, ratio);
            if (local) PrivateLocalMotion.RecordAngularVelocity(car, adjusted - current);
            return adjusted;
        }
        internal static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions)
        {
            var source = new List<CodeInstruction>(instructions);
            var vector = AccessTools.Method(typeof(Vector3), "LerpUnclamped");
            var rotation = AccessTools.Method(typeof(Quaternion), "SlerpUnclamped");
            int vectors = 0, rotations = 0;
            foreach (var code in source)
            {
                string replacement = null;
                if (code.Calls(vector))
                {
                    vectors++;
                    if (vectors == 1) replacement = nameof(Position);
                    if (vectors == 2) replacement = nameof(Velocity);
                    if (vectors == 3) replacement = nameof(AngularVelocity);
                }
                else if (code.Calls(rotation)) { rotations++; replacement = nameof(Rotation); }
                if (replacement != null)
                {
                    var load = new CodeInstruction(code) { opcode = OpCodes.Ldarg_3, operand = null };
                    yield return load;
                    yield return new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(PrivateCorrectionSmoothing), replacement));
                    continue;
                }
                yield return code;
            }
            if (vectors != 3 || rotations != 1)
                throw new InvalidOperationException("Unexpected native correction blend layout.");
        }
    }
}
