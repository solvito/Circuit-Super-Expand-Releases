using System;
using System.Collections.Generic;
using System.Linq;
using CircuitSuperExpand.TrackFormat;
using CircuitSuperstars;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    public sealed class PackageRecoveryArea : MonoBehaviour
    {
        internal RectXZ Bounds;
        internal Vector3 Origin;
        internal BarrierBoundary[] Loops;
        private readonly Dictionary<RacingTeamID, RecoveryAreaState> states = new Dictionary<RacingTeamID, RecoveryAreaState>();
        private float nextPoll;
        private void Update()
        {
            if (Time.unscaledTime < nextPoll) return; nextPoll = Time.unscaledTime + .1f;
            var manager = RespawnManagerServer.Instance; var race = RaceManager.Instance; var progress = RacerProgressManager.Instance;
            if (!Mirror.NetworkServer.active || manager == null || race == null || race.RacerData == null || progress == null) return;
            foreach (var departed in states.Keys.Where(id => !progress.racingTeamIds.Contains(id)).ToArray()) states.Remove(departed);
            foreach (var team in progress.racingTeamIds)
            {
                if (!race.RacerData.RacerIDs.TryGetValue(team, out var racer)) continue;
                AutomobilePipeline car; if (!racer.TryGetComponent<AutomobilePipeline>(out car) || car == null) continue;
                RecoveryAreaState state;
                if (!states.TryGetValue(team, out state)) states.Add(team, state = new RecoveryAreaState());
                Vector3 p = car.cachedTransform.position - Origin;
                var point=new Point3(p.x,p.y,p.z);
                bool inside=Bounds.Contains(point)&&BarrierGeometry.Contains(Loops,point);
                if (!state.Observe(inside, manager.IsRacing)) continue;
                FeatureLog.Source.LogInfo("Verified allowed-area exit: team=" + team + "; local xyz=" + p.ToString("F3") + "; invoking native hard-boundary recovery");
                manager.NotifyOfVehicleInHardBoundary(car);
            }
        }
    }
    internal static class FeatureLog
    { internal static readonly BepInEx.Logging.ManualLogSource Source = BepInEx.Logging.Logger.CreateLogSource("CSE Track Features"); }
}
