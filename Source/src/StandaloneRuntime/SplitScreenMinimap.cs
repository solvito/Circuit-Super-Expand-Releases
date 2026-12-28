using System;
using CircuitSuperstars;
using HarmonyLib;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal static class SplitScreenMinimap
    {
        internal static void Install(Harmony harmony)
        {
            var arrange = AccessTools.DeclaredMethod(typeof(ViewportManager), "ArrangeViewports");
            // Bind to the game's private arrangement struct without replacing its layout consumer.
            var postfix = AccessTools.DeclaredMethod(typeof(SplitScreenMinimap), nameof(Place))
                .MakeGenericMethod(arrange.ReturnType);
            harmony.Patch(arrange, postfix: new HarmonyMethod(postfix));
        }

        private static void Place<T>(int screenWidth, int screenHeight, int n, ref T __result) where T : struct
        {
            if (n < 2 || n > 4) return;
            object arrangement = __result;
            var viewsField = typeof(T).GetField("viewportRects");
            var views = (Rect[])viewsField.GetValue(arrangement);
            if (n >= 3 && (views.Length != 4 || views[0].height == 1f))
            {
                // Wide displays may use one full-height column per player. A 2x2
                // grid provides the vacant quadrant or the four-way intersection.
                float width = (1f - 4f / Math.Max(5, screenWidth)) * .5f;
                float height = (1f - 4f / Math.Max(5, screenHeight)) * .5f;
                views = new[] {
                    new Rect(0, 1-height, width, height), new Rect(1-width, 1-height, width, height),
                    new Rect(0, 0, width, height), new Rect(1-width, 0, width, height)
                };
                viewsField.SetValue(arrangement, views);
            }

            var center = new Vector2(.5f, .5f);
            var mapField = typeof(T).GetField("minimapTransform");
            var mapType = Nullable.GetUnderlyingType(mapField.FieldType);
            var map = Activator.CreateInstance(mapType);
            mapType.GetField("rootRect").SetValue(map, n == 3 ? views[3] : new Rect(.5f, .5f, 0, 0));
            mapType.GetField("imageAnchor").SetValue(map, center);
            mapType.GetField("imagePivot").SetValue(map, center);
            mapType.GetField("imageLocalPosition").SetValue(map, Vector2.zero);
            mapField.SetValue(arrangement, map);
            __result = (T)arrangement;
        }
    }
}
