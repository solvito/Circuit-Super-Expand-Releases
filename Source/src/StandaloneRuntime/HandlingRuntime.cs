using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using CircuitSuperstars;
using HarmonyLib;
using Newtonsoft.Json;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    /// <summary>Per-instance changes to native components before their wheel constants are registered.</summary>
    public static class HandlingRuntime
    {
        private sealed class CarState
        {
            internal string Id;
            internal int InstanceId, RaceId;
            internal VehicleDamageAndWearData OwnedWear;
            internal readonly Dictionary<string, float> Original = new Dictionary<string, float>();
            internal readonly Dictionary<string, float> Applied = new Dictionary<string, float>();
            internal readonly Dictionary<int, object> RegisteredWheels = new Dictionary<int, object>();
            internal readonly Dictionary<string, object> Samples = new Dictionary<string, object>();
            internal float LiftFactor = 1, WornPowerLoss;
        }
        private static HandlingProfile profile;
        private static string profileHash, receiptDirectory;
        private static readonly ConditionalWeakTable<AutomobilePipeline, CarState> states =
            new ConditionalWeakTable<AutomobilePipeline, CarState>();
        private static readonly Dictionary<int, object> receipts = new Dictionary<int, object>();
        private static int receiptRace;
        private static bool collectDetails, receiptsDirty;
        private static Task receiptWrite;
        private static float nextReceipt;
        private static readonly ConditionalWeakTable<AutomobileWheelsSetup, CarState> setups =
            new ConditionalWeakTable<AutomobileWheelsSetup, CarState>();

        public static void Initialize(Harmony harmony, string profileJson, string expectedSha, string evidenceDirectory)
        {
            if (profile != null) throw new InvalidOperationException("Handling runtime was initialized twice.");
            if (!string.IsNullOrEmpty(profileJson))
            {
                using (var sha = SHA256.Create())
                    profileHash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(profileJson))).Replace("-", "").ToLowerInvariant();
                if (profileHash != expectedSha) throw new InvalidDataException("Handling snapshot hash differs from its launch context.");
            }
            else if (!string.IsNullOrEmpty(expectedSha)) throw new InvalidDataException("Handling profile content is missing.");
            profile = HandlingProfile.Parse(profileJson);
            receiptDirectory = evidenceDirectory;
            collectDetails = profile.HasChanges && !string.IsNullOrEmpty(receiptDirectory)
                && Environment.GetEnvironmentVariable("CSE_TELEMETRY_DISABLED") != "1";
            WriteReceipt(Array.Empty<object>());
            if (!profile.HasChanges) return; // Exact native path: no patches, component writes or wear-asset cloning.
            Patch(harmony, typeof(AutomobilePipeline), "TryPhysicsStart", nameof(BeforePhysicsStart), true);
            Patch(harmony, typeof(AutomobilePipeline), "PhysicsUpdateAutomobileComponents", nameof(AfterComponents), false);
            Patch(harmony, typeof(AutomobilePipeline), "OnDestroy", nameof(ReleaseOwnedWear), false);
            Patch(harmony, typeof(AutomobileWheelsSetup), "MakeConstantInfo", nameof(AfterWheelConstants), false);
        }

        private static void Patch(Harmony harmony, Type type, string name, string callback, bool before)
        {
            var target = AccessTools.DeclaredMethod(type, name);
            if (target == null) throw new MissingMethodException(type.FullName, name);
            var hook = new HarmonyMethod(typeof(HandlingRuntime), callback);
            harmony.Patch(target, prefix: before ? hook : null, postfix: before ? null : hook);
        }

        private static void BeforePhysicsStart(AutomobilePipeline __instance)
        {
            // Match the native startup gate: configure before centre-of-mass and wheel initialization.
            if (RacerProgressManager.Instance == null || RaceManager.Instance == null || PitManager.Instance == null
                || GameStateManager.Instance == null) return;
            var gameState = GameStateManager.Instance.GameState;
            if (gameState != GameState.Racing && gameState != GameState.Replay) return;
            CarState existing;
            if (states.TryGetValue(__instance, out existing)) return;
            Apply(__instance);
        }

        private static string CarId(AutomobilePipeline car)
        {
            RacingTeamConfiguration configuration;
            if (RacingTeamConfigurationManager.TryGetPlayingConfig(car.RacingTeamId, out configuration)
                && !string.IsNullOrEmpty(configuration.vehicleDescriptorID)) return configuration.vehicleDescriptorID;
            string name = car.gameObject.name.Replace("(Clone)", "").Trim();
            foreach (var descriptor in VehicleDescriptors.All)
                if (descriptor != null && descriptor.vehiclePrefab != null && descriptor.vehiclePrefab.name == name)
                    return descriptor.name;
            throw new InvalidOperationException("Cannot identify a native car for the handling profile: " + name);
        }

        private static object Component(AutomobilePipeline car, string component)
        {
            switch (component)
            {
                case "motor": return car.motor;
                case "brakes": return car.brakes;
                case "steering": return car.steering;
                case "wheelsSetup": return car.wheelsSetup;
                case "rigidbody": return car.cachedRigidbody;
                case "wear": return car.condition.damageAndWearData;
                case "centerOfMass": return car.centerOfMass;
                default: throw new InvalidDataException("Unknown native handling component: " + component);
            }
        }

        private static void Apply(AutomobilePipeline car)
        {
            var state = new CarState { Id = CarId(car), InstanceId = car.GetInstanceID(), RaceId = RaceManager.Instance.GetInstanceID() };
            foreach (var field in HandlingProfile.Fields.Values)
            {
                float baseline = field.component == "custom" ? (float)(field.vanilla ?? 0)
                    : HandlingNativeFields.Read(Component(car, field.component), field.path);
                state.Original.Add(field.key, baseline);
                state.Applied.Add(field.key, (float)profile.Resolve(state.Id, field.key, baseline));
            }
            if (state.Applied["minRPM"] >= state.Applied["maxRPM"])
                throw new InvalidDataException("Minimum RPM must stay below maximum RPM for " + state.Id);
            bool cloneWear = HandlingProfile.Fields.Values.Any(f => f.component == "wear" && state.Applied[f.key] != state.Original[f.key]);
            if (cloneWear)
            {
                state.OwnedWear = UnityEngine.Object.Instantiate(car.condition.damageAndWearData);
                state.OwnedWear.name = car.condition.damageAndWearData.name + " (handling instance)";
                car.condition.damageAndWearData = state.OwnedWear;
            }
            foreach (var field in HandlingProfile.Fields.Values)
                if (field.component != "custom" && state.Applied[field.key] != state.Original[field.key])
                    HandlingNativeFields.Write(Component(car, field.component), field.path, state.Applied[field.key]);
            state.LiftFactor = state.Applied["liftResistance"];
            state.WornPowerLoss = state.Applied["tyreWearPowerLoss"];
            states.Add(car, state);
            setups.Add(car.wheelsSetup, state);
            if (!collectDetails) return;
            if (receiptRace != state.RaceId)
            {
                receipts.Clear();
                receiptRace = state.RaceId;
                nextReceipt = 0;
            }
            CaptureReceipt(state);
        }

        private static void CaptureReceipt(CarState state)
        {
            if (state.RaceId != receiptRace) return;
            // The scalar baseline and effective dictionaries are immutable after
            // Apply. Snapshot only the wheel and sample dictionaries that change.
            receipts[state.InstanceId] = new {
                carId = state.Id, instanceId = state.InstanceId, nativeBaseline = state.Original,
                effective = state.Applied, clonedWearAsset = state.OwnedWear != null,
                appliedBeforeWheelRegistration = true,
                extensions = new { liftFactor = state.LiftFactor, wornTyrePowerLoss = state.WornPowerLoss }
                , registeredWheelConstants = new Dictionary<int, object>(state.RegisteredWheels)
                , observedModifiers = new Dictionary<string, object>(state.Samples)
            };
            receiptsDirty = true;
        }

        private static void AfterWheelConstants(AutomobileWheelsSetup __instance, AutomobileWheel wheel,
            WheelSystem.WheelConstantInfo __result)
        {
            CarState state;
            if (!collectDetails || !setups.TryGetValue(__instance, out state)) return;
            state.RegisteredWheels[wheel.GetInstanceID()] = new {
                basic = __result.basicInfo, spring = __result.springInfo, friction = __result.frictionInfo,
                steering = __result.steeringInfo, resistance = __result.rollingResistanceAndDragInfo,
                grip = __result.gripInfo, rotation = __result.angularVelocityInfo
            };
            // First full set is the actual native registration payload; later re-enables replace it without reapplying deltas.
            if (state.RegisteredWheels.Count == __instance.allWheels.Length) CaptureReceipt(state);
        }

        private static void AfterComponents(AutomobilePipeline __instance)
        {
            CarState state;
            if (!states.TryGetValue(__instance, out state)) return;
            var car = __instance;
            bool sampled = false;
            if (state.LiftFactor != 1 && car.playerInput.Throttle <= 0.001f && car.playerInput.Brake <= 0.001f)
            {
                // Native SlipStream.AutomobilePhysicsUpdate assigns this fresh every tick before this postfix.
                // Multiplying its value preserves drafting while scaling both resistance terms only during lift.
                float native = car.wheelsSetup.allWheels.Length == 0 ? 1 : car.wheelsSetup.allWheels[0].inputs.slipStreamDragMultiplier;
                foreach (var wheel in car.wheelsSetup.allWheels)
                    wheel.inputs.slipStreamDragMultiplier *= state.LiftFactor;
                if (collectDetails && !state.Samples.ContainsKey("lift"))
                {
                    state.Samples.Add("lift", new { throttle = car.playerInput.Throttle, brake = car.playerInput.Brake,
                        nativeSlipStreamDragMultiplier = native, liftFactor = state.LiftFactor,
                        appliedSlipStreamDragMultiplier = native * state.LiftFactor });
                    sampled = true;
                }
            }
            if (state.WornPowerLoss != 0)
            {
                float factor = Mathf.Max(0, 1 - state.WornPowerLoss * (1 - Mathf.Clamp01(car.condition.TireHealth)));
                float native = car.motorController.motorWheels.Length == 0 ? 0 : car.motorController.motorWheels[0].inputs.motorTorque;
                foreach (var wheel in car.motorController.motorWheels) wheel.inputs.motorTorque *= factor;
                if (collectDetails && !state.Samples.ContainsKey("tyrePower"))
                {
                    state.Samples.Add("tyrePower", new { tyreHealth = car.condition.TireHealth, wornPowerLoss = state.WornPowerLoss,
                        appliedPowerFactor = factor, nativeWheelTorque = native, appliedWheelTorque = native * factor });
                    sampled = true;
                }
            }
            if (sampled) CaptureReceipt(state);
        }

        private static void ReleaseOwnedWear(AutomobilePipeline __instance)
        {
            CarState state;
            if (!states.TryGetValue(__instance, out state)) return;
            if (state.RaceId == receiptRace) receipts.Remove(state.InstanceId);
            if (state.OwnedWear != null) UnityEngine.Object.Destroy(state.OwnedWear);
            setups.Remove(__instance.wheelsSetup);
            states.Remove(__instance);
        }

        internal static void PumpReceipts()
        {
            if (!collectDetails) return;
            if (receiptWrite != null)
            {
                if (!receiptWrite.IsCompleted) return;
                CompleteReceipt();
            }
            if (!receiptsDirty || Time.unscaledTime < nextReceipt || receipts.Count == 0) return;
            var snapshot = receipts.Values.ToArray();
            receiptsDirty = false;
            nextReceipt = Time.unscaledTime + .5f;
            receiptWrite = Task.Run(() => WriteReceipt(snapshot));
        }

        private static void CompleteReceipt()
        {
            try { receiptWrite.GetAwaiter().GetResult(); }
            catch (Exception error)
            {
                receiptsDirty = true;
                nextReceipt = Time.unscaledTime + 5;
                Debug.LogWarning("Handling receipt save deferred: " + error.Message);
            }
            finally { receiptWrite = null; }
        }

        internal static void FlushReceipts()
        {
            if (receiptWrite != null) CompleteReceipt();
            if (!receiptsDirty || receipts.Count == 0) return;
            try { WriteReceipt(receipts.Values.ToArray()); receiptsDirty = false; }
            catch (Exception error) { Debug.LogWarning("Handling receipt save failed: " + error.Message); }
        }

        private static void WriteReceipt(object[] snapshot)
        {
            if (string.IsNullOrEmpty(receiptDirectory)) return;
            string path = Path.Combine(receiptDirectory, "handling-applied.json");
            string temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonConvert.SerializeObject(new {
                schemaVersion = 1, profileSha256 = profileHash, mode = profile.HasChanges ? "adjusted" : "vanilla",
                source = "native per-instance fields before initialization; custom modifiers after native component update",
                cars = snapshot
            }, Formatting.Indented));
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }
    }
}
