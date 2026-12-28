using System;
using System.Reflection;
using CircuitSuperstars;
using CircuitSuperstars.ScenarioSetupUi;
using FireUI;
using HarmonyLib;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // FireUI can restore the active flag of every original row when it
    // opens a page. Remove this control after that pass, before rendering.
    internal sealed class HiddenRaceSetting : UnityEngine.MonoBehaviour
    {
        private void LateUpdate()
        {
            var selector = GetComponentInParent<FireUISelector>();
            gameObject.SetActive(false);
            if (selector) selector.RequestRebuildNeighbourLookup();
        }
    }

    // Keep the original DLC and saved data intact while racing without trailers.
    internal static class CaravanPolicy
    {
        internal static void Install(Harmony harmony)
        {
            var normal = typeof(NormalRaceScenarioDesigner);
            var lobby = typeof(CustomLobbyRaceScenarioDesigner);
            harmony.Patch(AccessTools.Method(normal, "BindChoosers"), prefix: Patch(nameof(ClearNormal)), postfix: Patch(nameof(HideNormal)));
            harmony.Patch(AccessTools.Method(normal, "CreateRaceScenario"), prefix: Patch(nameof(ClearNormal)));
            harmony.Patch(AccessTools.Method(lobby, "BindAll"), prefix: Patch(nameof(ClearLobby)), postfix: Patch(nameof(HideLobby)));
            harmony.Patch(AccessTools.Method(lobby, "CreateRaceScenario"), prefix: Patch(nameof(ClearLobby)));
            harmony.Patch(AccessTools.Method(typeof(RaceScenarioState), "SetRaceScenario"), prefix: Patch(nameof(CopyWithoutTrailers)));
            harmony.Patch(AccessTools.Method(typeof(RaceOpener), "SpawnCaravans"), prefix: Patch(nameof(PreventSpawn)));
        }

        private static HarmonyMethod Patch(string name) => new HarmonyMethod(typeof(CaravanPolicy), name);
        private static void ClearNormal(NormalRaceScenarioDesigner __instance) => __instance.configuration.spawnCaravans = false;
        private static void HideNormal(NormalRaceScenarioDesigner __instance) => HideRow(__instance.caravansChooser);
        private static void ClearLobby()
        {
            if (CustomLobbyRaceScenarioDesigner.Configuration != null)
                CustomLobbyRaceScenarioDesigner.Configuration.spawnCaravans = false;
        }
        private static void HideLobby(CustomLobbyRaceScenarioDesigner __instance) => HideRow(__instance.caravansChooser);
        private static void HideRow(FireUIChooser row)
        {
            if (!row) return;
            row.IsAvailableSelf = false;
            if (!row.GetComponent<HiddenRaceSetting>()) row.gameObject.AddComponent<HiddenRaceSetting>();
        }
        private static bool PreventSpawn() => false;

        // A resumed tournament can bypass both designers and have a cached checksum.
        private static void CopyWithoutTrailers(ref RaceScenario __0)
        {
            var races = __0?.raceConfigurations;
            if (races == null || !Array.Exists(races, race => race.spawnCaravans)) return;
            const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
            var copy = (RaceScenario)typeof(object).GetMethod("MemberwiseClone", instance).Invoke(__0, null);
            copy.raceConfigurations = (RaceConfiguration[])races.Clone();
            for (int i = 0; i < races.Length; i++) copy.raceConfigurations[i].spawnCaravans = false;
            typeof(RaceScenario).GetField("_checksum", instance).SetValue(copy, 0);
            __0 = copy;
        }
    }
}
