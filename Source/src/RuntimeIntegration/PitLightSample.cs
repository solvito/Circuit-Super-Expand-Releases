using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    internal struct PitLightSample
    {
        internal float red, green, blue;

        internal static PitLightSample Average(Color32[] pixels)
        {
            // Use the same warm/cool mix and overlap limit as the pit surface.
            // A full pool supplies about half the intensity of the midday sun.
            var result = new PitLightSample();
            float scale = 1.6f / (255f * 255f * pixels.Length);
            foreach (var pixel in pixels)
            {
                float weight = pixel.a * scale;
                result.red += pixel.r * weight;
                result.green += pixel.g * weight;
                result.blue += pixel.b * weight;
            }
            return result;
        }

        internal Vector4 WithDaylight(Vector4 key, float power)
        {
            key.x += red * power;
            key.y += green * power;
            key.z += blue * power;
            return key;
        }
    }
}
