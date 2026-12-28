using System;
using HarmonyLib;
using I2.Loc;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal static class RaceMenuTerminology
    {
        internal static void Install(Harmony harmony)
        {
            // Both native I2 labels and FireUI LocText captions resolve through
            // this entry point, including Free Play and Online race settings.
            harmony.Patch(AccessTools.Method(typeof(LocalizationManager), "TryGetTranslation"),
                prefix: new HarmonyMethod(typeof(RaceMenuTerminology), nameof(TranslateCaption)));
        }

        private static bool TranslateCaption(string Term, ref string Translation, ref bool __result)
        {
            // Keep the serialized term and scenario/preset fields intact. Only
            // the visible caption changes; its native explanatory tip is retained.
            if (string.Equals(Term, "Controller Extras", StringComparison.Ordinal)) Translation = SteeringFeature.Category;
            else if (string.Equals(Term, "Race Rubberband", StringComparison.Ordinal)) Translation = "Catchup";
            else return true;
            __result = true;
            return false;
        }
    }
}
