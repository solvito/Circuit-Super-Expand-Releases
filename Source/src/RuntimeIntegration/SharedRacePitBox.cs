using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using CircuitSuperstars;
using HarmonyLib;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // Only the stall index is shared. Each entrant keeps its own native
    // networked crew, car registration, service state and jacks.
    internal static class SharedRacePitBox
    {
        internal static void Install(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(PitManager), nameof(PitManager.ServerCreatePitCrew)),
                transpiler: new HarmonyMethod(typeof(SharedRacePitBox), nameof(SelectBayIndex)));
        }

        private static IEnumerable<CodeInstruction> SelectBayIndex(IEnumerable<CodeInstruction> instructions)
        {
            int found = 0;
            foreach (var code in instructions)
            {
                var method = code.operand as MethodInfo;
                if (method?.Name == "TryGetValue" && method.GetParameters().Length == 2 &&
                    method.GetParameters()[1].ParameterType == typeof(int).MakeByRefType())
                {
                    found++;
                    yield return new CodeInstruction(code) { opcode = OpCodes.Call,
                        operand = AccessTools.Method(typeof(SharedRacePitBox), nameof(TryGetBoxIndex)) };
                }
                else yield return code;
            }
            if (found != 1) throw new InvalidOperationException("The native pit box assignment changed.");
        }

        private static bool TryGetBoxIndex(RacingTeamIntDictionary starts, RacingTeamID id, out int index)
        {
            if (!starts.TryGetValue(id, out index)) return false;
            if (CatalogueExperimentPlugin.UsesSharedRaceBoxes)
            {
                index = CatalogueExperimentPlugin.PitSeat(id, index);
                if (index < 0) return false;
                index = RaceBalanceRules.BoxIndex(index, CatalogueExperimentPlugin.IsChampionship, TrackFormat.ExpansionStartingGrid.Standard);
            }
            return true;
        }

    }
}
