using CircuitSuperstars;
using Mirror;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public sealed partial class StandalonePlugin
    {
        internal static void SendPitSelection(AutomobilePipeline car, PitPlan plan)
        {
            if (IsNativePrivateSetup && NetworkClient.isConnected && !NetworkServer.active &&
                car.netId != 0 && RaceManager.Instance)
                NetworkClient.Send(new PitSelection { Race = RaceManager.Instance.netId, Car = car.netId,
                    Visit = PitService.For(car).Visit, Plan = plan.Encode(), Phase = PitSelection.Edit });
        }

        private void AcceptPitSelection(NetworkConnection sender, PitSelection change)
        {
            if (!EnhancedPits || change.Phase != PitSelection.Edit ||
                !OwnsRaceCar(sender, change.Race, change.Car, out var id) ||
                !PitPlan.Decode(change.Plan, out var plan) || !PitManager.Instance) return;
            var car = RacingTeamIDComponent.AutomobileRegistry[id];
            var stop = PitService.For(car);
            if (change.Visit != stop.Visit)
            {
                // The regular release may have preceded the client's car registration.
                // A repeated release for the current visit is harmless.
                sender.Send(PitSelection.Snapshot(change.Race, change.Car, stop));
                return;
            }
            stop.TryEdit(PitPlan.Player(plan.FuelFirst), change.Visit);
        }

        // Only the server sends stage changes. Health, fuel and tyres continue
        // to travel exclusively through the existing AutomobileCondition sync.
        internal static void PublishStop(AutomobilePipeline car, PitService stop)
        {
            if (TelemetryEnabled && car.condition.isServer)
            {
                var plan = stop.LockedPlan;
                var c = car.condition;
                string action = stop.Locked ?
                    $"{stop.Stage} tyres={plan.Tyres} order={(plan.FuelFirst ? "FuelFirst" : "TyresFirst")}" : "LaneExit";
                RecordGameMessage($"EnhancedPit team={car.RacingTeamId.value.ToHexString()} {action} " +
                    $"hp={c.BodyHealth:F4} tyreHealth={c.TireHealth:F4} fuel={c.Fuel:F4}", null, UnityEngine.LogType.Log);
            }
            if (!IsPrivateLiveServer || !NetworkServer.active || !RaceManager.Instance || car.netId == 0) return;
            var change = PitSelection.Snapshot(RaceManager.Instance.netId, car.netId, stop);
            foreach (var connection in NetworkServer.connections.Values)
                if (connection != null && connection.isReady && connection.isAuthenticated) connection.Send(change);
        }

        private void ReceivePitSelection(PitSelection change)
        {
            if (!EnhancedPits || !RaceManager.Instance || change.Race != RaceManager.Instance.netId ||
                change.Car == 0 || !PitPlan.Decode(change.Plan, out var plan)) return;
            foreach (var car in RacingTeamIDComponent.AutomobileRegistry.Values)
            {
                if (!car || car.netId != change.Car) continue;
                var stop = PitService.For(car);
                if (change.Phase != PitSelection.Released && (change.Phase > (byte)PitStage.Ready || !plan.Specified))
                    return;
                if (stop.IsLaterVisit(change.Visit)) stop.Reset(change.Visit);
                if (change.Visit == stop.Visit && change.Phase != PitSelection.Released)
                    stop.ReceiveStage(plan, (PitStage)change.Phase);
                return;
            }
        }
    }
}
