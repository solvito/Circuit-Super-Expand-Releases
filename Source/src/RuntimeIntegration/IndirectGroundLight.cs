using System;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // Approximate diffuse spill from the actual lit footprint. Two separable
    // box filters give a soft tent falloff in metres, independent of map size.
    internal static class IndirectGroundLight
    {
        internal static float[] Bake(Color32[] direct, int width, float metresPerCell)
        {
            int radius = Math.Min(width - 1, Math.Max(1, (int)Math.Round(6f / metresPerCell)));
            var light = new float[direct.Length];
            var scratch = new float[direct.Length];
            for (int i = 0; i < light.Length; i++) light[i] = direct[i].a / 255f;
            for (int pass = 0; pass < 2; pass++)
            {
                BlurAndTranspose(light, scratch, width, radius);
                BlurAndTranspose(scratch, light, width, radius);
            }

            for (int i = 0; i < light.Length; i++)
            {
                // Leave the bright part of each pool alone. Drop the faint
                // tail smoothly so distant cells still need no geometry.
                float t = Math.Min(1f, direct[i].a / (255f * .4f));
                light[i] = .18f * Math.Max(0f, light[i] - .006f) * (1 - t*t*(3 - 2*t));
            }
            return light;
        }

        private static void BlurAndTranspose(float[] input, float[] output, int width, int radius)
        {
            float scale = 1f / (2 * radius + 1);
            for (int y = 0; y < width; y++)
            {
                int row = y * width;
                float sum = 0;
                for (int x = 0; x < radius; x++) sum += input[row + x];
                for (int x = 0; x < width; x++)
                {
                    if (x + radius < width) sum += input[row + x + radius];
                    if (x > radius) sum -= input[row + x - radius - 1];
                    output[x * width + y] = sum * scale;
                }
            }
        }
    }
}
