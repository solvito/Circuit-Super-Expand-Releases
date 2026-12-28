using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using CircuitSuperstars;
using HarmonyLib;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal static class PrivateAiWheelPresentation
    {
        private const float NativeThrough = 8f;
        private const float MotionFrom = 18f;
        private static readonly ConditionalWeakTable<Rigidbody, Vehicle> Vehicles = new ConditionalWeakTable<Rigidbody, Vehicle>();
        private static readonly ConditionalWeakTable<Rigidbody, Vehicle>.CreateValueCallback BindVehicle = body => new Vehicle(body);

        private sealed class Vehicle
        {
            internal readonly AutomobilePipeline Car;
            internal readonly float Wheelbase;

            internal Vehicle(Rigidbody body)
            {
                Car = body.GetComponent<AutomobilePipeline>();
                var wheels = Car == null ? null : Car.wheelsSetup;
                if (wheels == null || wheels.frontWheels == null || wheels.frontWheels.Length == 0
                    || wheels.rearWheels == null || wheels.rearWheels.Length == 0
                    || wheels.frontWheels[0] == null || wheels.rearWheels[0] == null) return;
                Vector3 axleOffset = wheels.frontWheels[0].transform.position - wheels.rearWheels[0].transform.position;
                Wheelbase = Mathf.Abs(Vector3.Dot(axleOffset, body.transform.forward));
            }
        }

        internal static void Install(Harmony harmony)
        {
            var visualUpdate = AccessTools.DeclaredMethod(typeof(WheelSystem), "SteerRotationVisualUpdate")
                ?? throw new MissingMethodException(typeof(WheelSystem).FullName, "SteerRotationVisualUpdate");
            harmony.Patch(visualUpdate, transpiler: new HarmonyMethod(typeof(PrivateAiWheelPresentation), nameof(Transpile)));
        }

        internal static float VisualTarget(float steerInput, float maximumAngle, Rigidbody body)
        {
            float nativeAngle = steerInput * maximumAngle;
            if (!PrivatePhysicsReconciliation.Active || maximumAngle <= 0f || body == null) return nativeAngle;
            var vehicle = Vehicles.GetValue(body, BindVehicle);
            var car = vehicle.Car;
            if (car == null || !(vehicle.Wheelbase > 0f) || float.IsInfinity(vehicle.Wheelbase)
                || !car.IsFullyServerControlled || car.FindOwnerClient() != null
                || car.IsFreeFalling || car.IsUncertaintyExpected) return nativeAngle;

            var axes = body.transform;
            float forward = Vector3.Dot(body.velocity, axes.forward);
            float yaw = Vector3.Dot(body.angularVelocity, axes.up);
            return MotionTarget(nativeAngle, maximumAngle, vehicle.Wheelbase, forward, yaw);
        }

        internal static float MotionTarget(float nativeAngle, float maximumAngle, float wheelbase, float forward, float yaw)
        {
            if (!(forward > NativeThrough) || float.IsInfinity(forward) || float.IsNaN(yaw) || float.IsInfinity(yaw)) return nativeAngle;
            // Match the curve the visible car is following. Native steering
            // inputs can reverse while the car keeps travelling nearly straight.
            float angle = Mathf.Atan2(yaw * wheelbase, forward) * Mathf.Rad2Deg;
            float blend = Mathf.Clamp01((forward - NativeThrough) / (MotionFrom - NativeThrough));
            blend *= blend * (3f - 2f * blend);
            return Mathf.Lerp(nativeAngle, Mathf.Clamp(angle, -maximumAngle, maximumAngle), blend);
        }

        internal static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            var references = RequiredField(typeof(WheelSystem), "allReferenceInfo");
            var reference = typeof(WheelSystem.WheelReferenceInfo);
            var pivot = RequiredField(reference, "wheelPivot");
            var body = RequiredField(reference, "rigidbody");
            var steer = RequiredField(typeof(WheelSystem.WheelInputs), "steerInput");
            var maximum = RequiredField(typeof(WheelSystem.WheelSteeringInfo), "visualSteerAngle");
            int wheelRead = 0, multiply = -1;
            for (int i = 0; i + 3 < code.Count; i++)
            {
                if (code[i].opcode == OpCodes.Ldsfld && Equals(code[i].operand, references)
                    && code[i + 1].opcode == OpCodes.Ldloc_0
                    && code[i + 2].opcode == OpCodes.Ldelema && Equals(code[i + 2].operand, reference)
                    && code[i + 3].opcode == OpCodes.Ldfld && Equals(code[i + 3].operand, pivot)) wheelRead++;
                if (code[i].opcode != OpCodes.Ldfld || !Equals(code[i].operand, steer)
                    || code[i + 1].opcode != OpCodes.Ldloc_2 || code[i + 2].opcode != OpCodes.Ldfld
                    || !Equals(code[i + 2].operand, maximum) || code[i + 3].opcode != OpCodes.Mul) continue;
                if (multiply >= 0) throw new InvalidOperationException("Duplicate native wheel visual steering target.");
                multiply = i + 3;
            }
            if (wheelRead != 1 || multiply < 0) throw new InvalidOperationException("Unexpected native wheel visual steering layout.");
            // Replace only the visual target. The original smoothing, mesh
            // pivot write and all wheel force calculations keep their inputs.
            var first = code[multiply];
            first.opcode = OpCodes.Ldsfld;
            first.operand = references;
            code.InsertRange(multiply + 1, new[] {
                new CodeInstruction(OpCodes.Ldloc_0), new CodeInstruction(OpCodes.Ldelema, reference),
                new CodeInstruction(OpCodes.Ldfld, body),
                new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(PrivateAiWheelPresentation), nameof(VisualTarget)))
            });
            return code;
        }

        private static FieldInfo RequiredField(Type type, string name)
        { return AccessTools.Field(type, name) ?? throw new MissingFieldException(type.FullName, name); }
    }
}
