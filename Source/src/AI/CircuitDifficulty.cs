using System;

namespace CircuitSuperExpand.AI
{
    // Both menus and the server use the expansion's published point scale.
    // The original descriptors have overlapping bands and cannot identify Custom.
    internal static class CircuitDifficulty
    {
        internal static readonly int[] Anchors = { 70, 80, 90, 95, 100 };
        internal static readonly string[] Names = { "Amateur", "Pro-Am", "Pro", "Master", "Superstar" };

        internal static string Label(int points)
        {
            if (points <= Anchors[0]) return Names[0];
            for (int i = 1; i < Anchors.Length; i++)
            {
                if (points == Anchors[i]) return Names[i];
                if (points < Anchors[i]) return Names[i - 1] + "–" + Names[i];
            }
            return Names[Names.Length - 1];
        }

        internal static float Points(float minimum, float maximum, float baseDifficultyRatio)
        {
            // Reuse the native ratio, including its fallback for missing grid slots.
            // With adaptive difficulty disabled its interpolation weight is 1 - ratio.
            float weight = 1f - Math.Max(0f, Math.Min(1f, baseDifficultyRatio));
            float points = (minimum + (maximum - minimum) * weight) * 100f;
            // Menu points travel through the native scenario as hundredths of a float.
            float nearest = (float)Math.Round(points);
            return Math.Abs(points - nearest) < .0001f ? nearest : points;
        }

        // Use the same reduction table as the five named selections. Superstar
        // has no additional lift threshold, including for native settings over 100.
        internal static float? StraightLimit(float points, float reference, Func<int, int> reductionAt, out float reduction)
        {
            if (points >= Anchors[Anchors.Length - 1] || float.IsNaN(points))
            {
                reduction = 0;
                return null;
            }
            int upper = 1;
            while (points > Anchors[upper]) upper++;
            int lower = upper - 1;
            float t = Math.Max(0f, points - Anchors[lower]) / (Anchors[upper] - Anchors[lower]);
            int start = reductionAt(lower);
            reduction = start + (reductionAt(upper) - start) * t;
            return reference * (100f - reduction) / 100f;
        }
    }
}
