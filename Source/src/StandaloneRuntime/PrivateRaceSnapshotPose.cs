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
    internal static class PrivateRaceSnapshotPose
    {
        private static Func<bool> privateSession;

        internal static void Install(Harmony harmony, Func<bool> isPrivateSession)
        {
            privateSession = isPrivateSession;
            var transpiler = new HarmonyMethod(typeof(PrivateRaceSnapshotPose), nameof(Transpile));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(PhysicsServerSimulationResult), "AddRigidbodyState"), transpiler: transpiler);
            harmony.Patch(AccessTools.DeclaredMethod(typeof(PhysicsServer), "SimulateFrame"), transpiler: transpiler);
            harmony.Patch(AccessTools.DeclaredMethod(typeof(ClientRigidbody), "WriteCurrentStateToHistory"), transpiler: transpiler);
            harmony.Patch(AccessTools.DeclaredMethod(typeof(ClientRigidbody), "PrePhysicsUpdate"), transpiler: transpiler);
        }

        internal static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            var code = new List<CodeInstruction>(instructions);
            var ctor = typeof(NetworkRigidbodySnapshot).GetConstructor(new[] { typeof(uint), typeof(Transform), typeof(Rigidbody) });
            bool client = __originalMethod.DeclaringType == typeof(ClientRigidbody);
            var capture = typeof(PrivateRaceSnapshotPose).GetMethod(client ? nameof(ClientPose) : nameof(ServerPose),
                BindingFlags.Static | BindingFlags.NonPublic);
            int sites = 0;
            foreach (var instruction in code)
            {
                if (instruction.opcode != OpCodes.Call || !Equals(instruction.operand, ctor)) continue;
                // All four pinned sites call the value-type constructor on a local
                // address. A static out parameter keeps that stack and every label.
                instruction.operand = capture;
                sites++;
            }
            if (sites != 1) throw new InvalidOperationException("Unexpected snapshot constructor count in " + __originalMethod.Name + ": " + sites);
            return code;
        }

        private static void ServerPose(out NetworkRigidbodySnapshot pose, uint netId, Transform transform, Rigidbody body)
        {
            pose = NetworkServer.active && !NetworkClient.active && privateSession()
                ? PrivatePhysicsPose.FromBody(netId, transform, body) : new NetworkRigidbodySnapshot(netId, transform, body);
        }

        private static void ClientPose(out NetworkRigidbodySnapshot pose, uint netId, Transform transform, Rigidbody body)
        {
            pose = NetworkClient.active && !NetworkServer.active && privateSession()
                ? PrivatePhysicsPose.FromBody(netId, transform, body) : new NetworkRigidbodySnapshot(netId, transform, body);
        }
    }
}
