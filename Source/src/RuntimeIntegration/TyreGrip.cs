namespace CircuitSuperExpand.RuntimeIntegration
{
    internal static class TyreGrip
    {
        // Remaining health, from empty to full in ten percentage point steps.
        private static readonly float[] Lateral =
            { .72f, .76f, .80f, .84f, .872f, .904f, .928f, .952f, .968f, .984f, 1f };

        internal static void Apply(float health, ref float sideways, ref float steering, ref float forward)
        {
            if (!(health < 1f)) return;
            if (health < 0f) health = 0f;
            float step = health * 10f;
            int i = (int)step;
            float lateral = Lateral[i] + (Lateral[i + 1] - Lateral[i]) * (step - i);
            float longitudinal = 1f - .75f * (1f - lateral);

            // Replace only the native linear wear factors. Retain the material
            // modifiers already computed for this wheel on this physics tick.
            sideways *= lateral / (.8f + .2f * health);
            float ratio = longitudinal / (.85f + .15f * health);
            steering *= ratio;
            forward *= ratio;
        }
    }
}
