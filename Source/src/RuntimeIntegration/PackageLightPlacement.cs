using System;
using System.Collections.Generic;
using System.Linq;
using CircuitSuperExpand.TrackFormat;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    public sealed partial class ProofSceneGeometry
    {
        // Presentation only. Never modify the validated package shared with physics, AI or the editor.
        private static IEnumerable<VisualSceneryPlacement> WithCircuitLights(VisualScenery scenery,
            CircuitFloodlights.Model[] fixtures, string circuit)
        {
            foreach (var p in scenery.placements) yield return p;
            if (circuit != "cse.astra-circuit" && circuit != "cse.monaco") yield break;

            int stadium = Array.FindIndex(fixtures, m => m?.name == "02_Stadium");
            int twin = Array.FindIndex(fixtures, m => m?.name == "01_Twin");
            if (circuit == "cse.monaco")
            {
                // Additional street lighting uses the package's own fixtures without
                // consuming the editor slots reserved for buildings, boats and garages.
                if (stadium < 0 || twin < 0 || scenery.placements.Count(p => fixtures[p.mesh] != null) != 28
                    || !scenery.placements.Any(p => p.mesh == twin && At(p.position, 13.70736f, 84.4938f))
                    || !scenery.placements.Any(p => p.mesh == stadium && At(p.position, 221.24377f, 256.55885f))
                    || !scenery.placements.Any(p => p.mesh == twin && At(p.position, 0.64487f, -114.41706f))
                   ) yield break;
                yield return Bank(stadium, -12.5f, 5.897f, 270.0f);
                yield return Bank(stadium, -11.5f, 28.578f, 270.0f);
                yield return Bank(stadium, -11.5f, 51.258f, 270.0f);
                yield return Bank(stadium, -12.5f, 73.939f, 270.0f);
                yield return Bank(stadium, 27.97f, 110.278f, 1.0f);
                yield return Bank(stadium, 49.797f, 110.134f, 357.11f);
                yield return Bank(stadium, 92.622f, 118.563f, 349.5f);
                yield return Bank(stadium, 116.561f, 120.631f, 355.77f);
                yield return Bank(stadium, 158.333f, 132.842f, 348.0f);
                yield return Bank(stadium, 180.681f, 136.01f, 352.13f);
                yield return Bank(stadium, 196.498f, 142.243f, 322.37f);
                yield return Bank(stadium, 228.779f, 147.098f, 106.6f);
                yield return Bank(stadium, 226.289f, 178.19f, 64.2f);
                yield return Bank(stadium, 192.147f, 219.116f, 299.5f);
                yield return Bank(stadium, 207.359f, 238.618f, 309.0f);
                yield return Bank(stadium, 246.648f, 272.908f, 357.75f);
                yield return Bank(stadium, 273.558f, 247.654f, 76.0f);
                yield return Bank(twin, 289.387f, 195.726f, 177.25f);
                yield return Bank(stadium, 311.003f, 228.759f, 70.81f);
                yield return Bank(stadium, 284.34f, 272.494f, 323.06f);
                yield return Bank(twin, 308.881f, 254.42f, 176.0f);
                yield return Bank(stadium, 340.525f, 234.358f, 105.6f);
                yield return Bank(stadium, 333.25f, 212.66f, 105.6f);
                yield return Bank(stadium, 301.257f, 197.835f, 285.6f);
                yield return Bank(stadium, 295.168f, 176.663f, 288.69f);
                yield return Bank(stadium, 287.035f, 158.265f, 298.76f);
                yield return Bank(stadium, 296.15f, 122.95f, 131.7f);
                yield return Bank(stadium, 263.39f, 127.064f, 324.93f);
                yield return Bank(stadium, 246.196f, 118.244f, 340.9f);
                yield return Bank(stadium, 212.014f, 109.872f, 347.0f);
                yield return Bank(stadium, 198.696f, 106.798f, 347.0f);
                yield return Bank(stadium, 179.208f, 92.728f, 294.76f);
                yield return Bank(stadium, 191.547f, 50.944f, 147.96f);
                yield return Bank(stadium, 166.08f, 53.0f, 205.18f);
                yield return Bank(stadium, 162.903f, 79.728f, 17.6f);
                yield return Bank(stadium, 144.117f, 79.65f, 352.0f);
                yield return Bank(stadium, 130.68f, 77.761f, 352.0f);
                yield return Bank(stadium, 94.644f, 73.707f, 352.0f);
                yield return Bank(stadium, 65.821f, 61.545f, 307.54f);
                yield return Bank(stadium, 56.572f, 6.724f, 254.71f);
                yield return Bank(stadium, 89.375f, 11.327f, 12.0f);
                yield return Bank(stadium, 93.313f, -35.404f, 268.0f);
                yield return Bank(twin, 99.4f, -65.6f, 166.33f);
                yield return Bank(stadium, 60.016f, -83.948f, 249.0f);
                yield return Bank(stadium, 92.769f, -89.181f, 43.0f);
                yield return Bank(stadium, 111.671f, -139.521f, 134.64f);
                yield return Bank(stadium, 78.579f, -124.339f, 352.0f);
                yield return Bank(stadium, 42.582f, -129.324f, 33.22f);
                yield return Bank(stadium, 34.689f, -113.575f, 53.08f);
                yield return Bank(stadium, -12.429f, -85.37f, 267.5f);
                yield return Bank(stadium, -12.5f, -62.145f, 270.0f);
                yield return Bank(stadium, -11.5f, -39.464f, 270.0f);
                yield return Bank(stadium, -11.5f, -16.784f, 270.0f);
                yield break;
            }
            // Only fill the reviewed layout. Do not double up a subsequently re-lit export.
            if (stadium < 0 || twin < 0 || scenery.placements.Count(p => fixtures[p.mesh] != null) != 89
                || !scenery.placements.Any(p => p.mesh == stadium && At(p.position, -131.19f, 16.4f))
                || !scenery.placements.Any(p => p.mesh == stadium && At(p.position, 71.09f, 16.4f))) yield break;

            // Behind the straight's outer wall, between the wall and the grandstand.
            foreach (float x in new float[] { -112, -94, -75, -56, -38, -20, -6, 12, 31, 51 })
                yield return Bank(stadium, x, 16.58f, 0);
            // Other gaps around the lap, followed by entry and exit across the pit forks.
            yield return Bank(stadium, 158, -16.85f, 180);
            yield return Bank(stadium, -334.58f, 91.96f, 237);
            yield return Bank(stadium, 20.20f, 209.05f, 150);
            yield return Bank(stadium, -200.13f, 218.09f, 189);
            yield return Bank(stadium, -238.60f, 157.24f, 357);
            yield return Bank(stadium, 35.32f, 165.87f, 279);
            yield return Bank(twin, 96.42f, -23.50f, 114);
            yield return Bank(twin, -93.27f, -24.85f, 246);
        }

        private static VisualSceneryPlacement Bank(int mesh, float x, float z, float yaw) =>
            new VisualSceneryPlacement { mesh = mesh, position = new Point3(x, 0, z),
                rotation = new Point3(0, yaw, 0), scale = new Point3(1, 1, 1) };

        private static bool At(Point3 p, float x, float z) =>
            Mathf.Abs(p.x - x) < .015f && Mathf.Abs(p.z - z) < .015f;

        private static readonly float[] BankSizes = { 1, .84f, .70f, .57f };
        private float FitCircuitLight(Transform mount, CircuitFloodlights.Model model, string circuit, Vector3 view)
        {
            if (sceneryRoad == null || model.name == "04_Pit") return 1; // Wall-mounted strips already clear the cars.
            bool stadium = model.name == "02_Stadium";
            var p = mount.localPosition;
            // These three heads would cover a boundary post even at the lowest mounting height.
            // Match the original coordinates so a moved lamp is still fully editable.
            if (!stadium)
            {
                var site = new Point3(p.x, p.y, p.z);
                if (circuit == "cse.indianapolis-road" && At(site, 20.379f, 208.979f))
                    p = new Vector3(20.20f, p.y, 211.77f);
                if (circuit == "cse.nurburgring-gp" && At(site, -68.276f, 232.91f))
                    p = new Vector3(-70.03f, p.y, 230.46f);
                if (circuit == "cse.watkins-glen" && At(site, 123.564f, -210.957f))
                    p = new Vector3(122.66f, p.y, -213.83f);
                mount.localPosition = p;
            }

            // At the 45 degree driving pitch, one metre of height projects one metre
            // forward. Test the entire head at two heights, including both ends.
            var rotation = mount.localRotation;
            var right = rotation * Vector3.right;
            var forward = rotation * Vector3.forward;
            float width = (stadium ? 2.94f : 2.40f) * mount.localScale.x;
            float depth = 1.1f * mount.localScale.z;
            var throwVector = view * ((stadium ? 11.50f : 7.401f) * mount.localScale.y);
            bool Obscures(float scale)
            {
                for (int h = 0; h < 2; h++)
                for (int side = -1; side <= 1; side += 2)
                {
                    var edge = throwVector * (h == 0 ? 1 : .84f) + forward * (depth * side);
                    for (int k = -4; k <= 4; k++)
                    {
                        var q = p + (edge + right * (width * k / 4)) * scale;
                        var sample = new Point3(q.x, 0, q.z);
                        if (sceneryRoad.Contains(sample) || sceneryPit?.Contains(sample) == true) return true;
                    }
                }
                if (slowdownBoundaryLayout == null) return false;
                foreach (var pole in slowdownBoundaryLayout.poles)
                {
                    var delta = V(pole) - p;
                    if (delta.sqrMagnitude > 17 * 17) continue;
                    for (int h = 0; h < 3; h++)
                    {
                        float fraction = h == 0 ? 1 : h == 1 ? .84f : .70f;
                        var gap = delta - throwVector * (fraction * scale) + view * .8f;
                        if (Mathf.Abs(Vector3.Dot(gap, right)) < width * scale + .42f &&
                            Mathf.Abs(Vector3.Dot(gap, forward)) < depth * scale + .60f) return true;
                    }
                }
                return false;
            }

            float chosen = .46f;
            foreach (var size in BankSizes)
                if (!Obscures(size)) { chosen = size; break; }
            mount.localScale *= chosen;
            return chosen;
        }
    }
}
