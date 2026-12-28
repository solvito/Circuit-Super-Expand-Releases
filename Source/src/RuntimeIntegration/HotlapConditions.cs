using CircuitSuperstars;

namespace CircuitSuperExpand.RuntimeIntegration
{
    internal static class HotlapConditions
    {
        internal static void Apply(ref RaceConfiguration configuration)
        {
            configuration.wearMode = AutomobileWearMode.Normal;
            configuration.wearCoefficients = AutomobileWearCoefficients.Zero;
            configuration.geometricSlipStreamCoefficient = 0f;
            configuration.standingsSlipStreamCoefficient = 0f;
            configuration.recommendedPitStops = 0;
        }
    }
}
