using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using CircuitSuperstars.NetworkPhysics;
using HarmonyLib;
using Mirror;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    // Histories contain completed steps. These corrections run before the next
    // physics step, so their target must stop at the same completed tick.
    internal static class PrivatePhysicsReconciliation
    {
        internal const string HarmonyOwner = "local.circuitsuperexpand.private-reconciliation";
        private static Func<bool> privateSession;
        internal static void Install(Func<bool> isPrivateSession)
        {
            if (isPrivateSession == null) throw new ArgumentNullException(nameof(isPrivateSession));
            if (typeof(ClientRigidbody).Module.ModuleVersionId != new Guid("4653df00-362e-424b-8431-8a37ac7cd9a4"))
                throw new InvalidOperationException("Unsupported native reconciliation module identity.");
            privateSession = isPrivateSession;
            var harmony = new Harmony(HarmonyOwner);
            harmony.Patch(RequiredMethod(typeof(ClientRigidbody), "StoreServerSimulationResult"),
                postfix: new HarmonyMethod(typeof(PrivateAiTurnPrediction), nameof(PrivateAiTurnPrediction.Observe)));
            harmony.Patch(RequiredMethod(typeof(PhysicsClient), "UserCode_RpcSetIsPhysicsNetworked"),
                postfix: new HarmonyMethod(typeof(PrivateAiTurnPrediction), nameof(PrivateAiTurnPrediction.Reset)));
            harmony.Patch(RequiredMethod(typeof(ClientRigidbody), "TryExtrapolateRemoteSnapshotToPresent"),
                prefix: new HarmonyMethod(typeof(PrivatePhysicsReconciliation), nameof(ExtrapolatePrefix)));
            harmony.Patch(RequiredMethod(typeof(ClientRigidbody), "PrePhysicsUpdate"),
                transpiler: new HarmonyMethod(typeof(PrivatePhysicsReconciliation), nameof(PrePhysicsTranspiler)));
            harmony.Patch(RequiredMethod(typeof(ClientRigidbody), "WriteCurrentStateToHistory"),
                postfix: new HarmonyMethod(typeof(PrivateLocalMotion), nameof(PrivateLocalMotion.ObserveCompletedStep)));
        }
        private static MethodInfo RequiredMethod(Type type, string name)
        { return AccessTools.DeclaredMethod(type, name) ?? throw new MissingMethodException(type.FullName, name); }
        internal static bool Active
        { get { return NetworkClient.active && !NetworkServer.active && privateSession != null && privateSession(); } }

        internal static bool ExtrapolatePrefix(ClientRigidbody __instance, PhysicsClientConfig allConfig,
            bool isFullyServerControlledOrRemote, int historyIndex,
            in NetworkRigidbodySnapshotWithExtras localSnapshot, in NetworkRigidbodySnapshotWithExtras remoteSnapshot,
            ref NetworkRigidbodySnapshot extrapolatedSnapshot, ref bool __result)
        {
            if (!Active) return true;
            // Preserve native failure behaviour for an unexpected history shape.
            if (historyIndex < 0 || historyIndex > __instance.localHistory.Count) return true;
            var projected = default(NetworkRigidbodySnapshot);
            var motion = isFullyServerControlledOrRemote ? default(PrivateLocalMotion.Projection) : PrivateLocalMotion.Project(__instance, historyIndex,
                in localSnapshot, in remoteSnapshot, ref projected);
            if (motion.Complete)
            { extrapolatedSnapshot = projected; __result = true; return false; }
            extrapolatedSnapshot = remoteSnapshot.rigidbodySnapshot;
            bool previousFreeFall = localSnapshot.isFreeFalling || remoteSnapshot.isFreeFalling;
            bool grounded = !previousFreeFall;
            for (int index = historyIndex - 1; index >= 0; index--)
            {
                var sample = __instance.localHistory[index];
                if (!__instance.ccssr.TryExtrapolateServerSnapshot(allConfig, isFullyServerControlledOrRemote,
                    sample.userInputs, sample.isFreeFalling, previousFreeFall, ref extrapolatedSnapshot))
                { __result = false; return false; }
                previousFreeFall = sample.isFreeFalling;
                grounded &= !sample.isFreeFalling;
            }
            if (isFullyServerControlledOrRemote && grounded)
                PrivateAiTurnPrediction.Apply(__instance, historyIndex, in remoteSnapshot.rigidbodySnapshot, ref extrapolatedSnapshot);
            if (motion.valid)
            {
                extrapolatedSnapshot.position = projected.position;
                extrapolatedSnapshot.rotation = Quaternion.SlerpUnclamped(extrapolatedSnapshot.rotation, projected.rotation, motion.rotation);
                extrapolatedSnapshot.velocity = Vector3.LerpUnclamped(extrapolatedSnapshot.velocity, projected.velocity, motion.velocity);
                extrapolatedSnapshot.angularVelocity = Vector3.LerpUnclamped(extrapolatedSnapshot.angularVelocity, projected.angularVelocity, motion.angular);
            }
            // The native extra call predicts the upcoming simulation twice.
            __result = true;
            return false;
        }

        internal static int ExtraRestingTick() { return Active ? 0 : 1; }

        internal static IEnumerable<CodeInstruction> PrePhysicsTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(RestingHorizonTranspiler(instructions));
            var correct = RequiredMethod(typeof(ClientRigidbody), "ShouldCorrect");
            var extrapolate = RequiredMethod(typeof(ClientRigidbody), "TryExtrapolateRemoteSnapshotToPresent");
            int decision = code.FindIndex(i => i.Calls(correct));
            int prediction = code.FindIndex(i => i.Calls(extrapolate));
            if (decision < 8 || prediction <= decision || code[decision - 7].opcode != OpCodes.Ldloc_2
                || !IsLoadLocal(code[decision - 8]) || !IsLoadLocal(code[prediction - 4])
                || code[prediction - 3].opcode != OpCodes.Ldloca_S || code[prediction - 2].opcode != OpCodes.Ldloca_S
                || !Equals(code[decision - 5].operand, code[prediction - 3].operand)
                || !Equals(code[decision - 3].operand, code[prediction - 2].operand))
                throw new InvalidOperationException("Unexpected native contact correction decision.");
            // The explicit recovery/future branches already returned. Only the
            // decision receives this flag. Input ownership and prediction still
            // receive the untouched native remote/local classification.
            code.InsertRange(decision - 6, new[] {
                new CodeInstruction(OpCodes.Ldarg_0),
                Load(code[prediction - 4]), Load(code[prediction - 3]), Load(code[prediction - 2]),
                Load(code[decision - 8]), new CodeInstruction(OpCodes.Call, RequiredMethod(typeof(PrivateLocalMotion), nameof(PrivateLocalMotion.UseFullCorrection))) });
            return code;
        }
        private static CodeInstruction Load(CodeInstruction instruction)
        { return new CodeInstruction(instruction.opcode, instruction.operand); }
        internal static IEnumerable<CodeInstruction> RestingHorizonTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            var extrapolate = RequiredMethod(typeof(NetworkRigidbodySnapshot), "Extrapolate");
            int found = -1, count = 0;
            for (int i = 0; i + 13 < code.Count; i++)
                if (code[i].opcode == OpCodes.Ldc_I4_1 && IsLoadLocal(code[i + 1])
                    && code[i + 2].opcode == OpCodes.Add && code[i + 3].opcode == OpCodes.Conv_R4
                    && FloatConstant(code[i + 4], .02f) && code[i + 5].opcode == OpCodes.Mul
                    && FloatConstant(code[i + 10], 0f) && FloatConstant(code[i + 11], .5f)
                    && FloatConstant(code[i + 12], .5f) && code[i + 13].Calls(extrapolate))
                { found = i; count++; }
            if (count != 1) throw new InvalidOperationException("Unexpected native resting horizon IL: " + count);
            // Replace in place, retaining all branch labels and exception blocks.
            code[found].opcode = OpCodes.Call;
            code[found].operand = RequiredMethod(typeof(PrivatePhysicsReconciliation), nameof(ExtraRestingTick));
            return code;
        }
        private static bool FloatConstant(CodeInstruction instruction, float value)
        { return instruction.opcode == OpCodes.Ldc_R4 && instruction.operand is float && (float)instruction.operand == value; }
        private static bool IsLoadLocal(CodeInstruction instruction)
        {
            var op = instruction.opcode;
            return op == OpCodes.Ldloc || op == OpCodes.Ldloc_S || op == OpCodes.Ldloc_0
                || op == OpCodes.Ldloc_1 || op == OpCodes.Ldloc_2 || op == OpCodes.Ldloc_3;
        }
    }
}
