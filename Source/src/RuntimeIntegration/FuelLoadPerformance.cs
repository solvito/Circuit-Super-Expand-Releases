using System;
using CircuitSuperstars;
using HarmonyLib;

namespace CircuitSuperExpand.RuntimeIntegration
{
    internal static class FuelLoadPerformance
    {
        internal const string SetupField = "fuelLoadModel";
        internal const string SetupModel = "linear-drive-torque-v1";
        internal const string NativeBenchmarkModel = "native-unweighted";
        private const float FullTankTorqueLoss = 0.10f;

        internal static bool UseNativeBenchmarkModel { get; set; }

        internal static void Install(Harmony harmony)
        {
            var update = AccessTools.DeclaredMethod(typeof(AutomobileMotor), nameof(AutomobileMotor.AutomobilePhysicsUpdate));
            if (update == null)
                throw new MissingMethodException(typeof(AutomobileMotor).FullName, nameof(AutomobileMotor.AutomobilePhysicsUpdate));
            harmony.Patch(update, postfix: new HarmonyMethod(typeof(FuelLoadPerformance), nameof(ScaleDriveTorque)));
        }

        internal static void ScaleDriveTorque(AutomobileCondition condition, AutomobileMotorController motorController)
        {
            var state = GameStateManager.Instance;
            if (UseNativeBenchmarkModel || state == null || !(state.ActiveRaceConfiguration?.wearCoefficients.fuelUse > 0f))
                return;

            // PowerDrive writes fresh wheel torque each tick from the limited
            // throttle. Apply the same factor to every driver's native output.
            float factor = 1f - FullTankTorqueLoss * Math.Min(1f, Math.Max(0f, condition.Fuel));
            foreach (var wheel in motorController.motorWheels)
                wheel.inputs.motorTorque *= factor;
        }
    }
}
