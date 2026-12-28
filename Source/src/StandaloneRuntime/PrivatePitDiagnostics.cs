using System;
using System.Collections.Generic;
using System.Linq;
using CircuitSuperstars;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public sealed partial class StandalonePlugin
    {
        private double nextPrivatePitObservation;
        private readonly Queue<object> privatePitSamples = new Queue<object>();

        // Read-only evidence from the authoritative copy as well as the local
        // presentation. Never repair client values or bypass server ownership.
        private void ObservePrivatePitService()
        {
            if (!TelemetryEnabled && !PrivatePitProbeEnabled) return;
            if (clock.Elapsed.TotalSeconds < nextPrivatePitObservation) return;
            nextPrivatePitObservation = clock.Elapsed.TotalSeconds + 1;
            var state = GameStateManager.Instance;
            var pits = PitManager.Instance;
            if (state == null || state.IsTransitioning || state.GameState != GameState.Racing || pits == null) return;
            UpdatePrivatePitProbe(pits);
            var rows = pits.PitCrewsByRacingTeamID.ToArray().Select(item => {
                var crew = item.Value;
                AutomobilePipeline car;
                RacingTeamIDComponent.AutomobileRegistry.TryGetValue(item.Key, out car);
                bool inPitLane = pits.IsRacerInPitLane(item.Key);
                float distance = crew == null || car == null ? -1 : Vector2.Distance(crew.transform.position.XZ(), car.cachedTransform.position.XZ());
                if (!inPitLane && !(distance >= 0 && distance < 10)) return null;
                return new {
                    playerId = PrivatePlayerId.Encode(item.Key.value.front, item.Key.value.back),
                    crewPresent = crew != null, carPresent = car != null,
                    inPitLane, distanceToBay = distance,
                    registeredCar = crew != null && car != null && crew.automobile == car,
                    crewState = crew == null ? null : crew.PitcrewState.ToString(),
                    stopSpeed = crew == null ? -1 : crew.vehicleStopSpeed,
                    minimumDistance = crew == null ? -1 : crew.minimumDistance,
                    wheelSpeed = car == null ? 0 : car.AverageWheelForwardSpeed,
                    receivingInput = car != null && PitMember.IsAutomobileReceivingInput(car.playerInput),
                    throttle = car == null ? 0 : car.playerInput.Throttle,
                    brake = car == null ? 0 : car.playerInput.Brake,
                    clutch = car != null && car.playerInput.Clutch,
                    hasPitVehicle = car != null && car.GetComponentInParent<PitcrewVehicle>() != null,
                    fuel = car == null ? -1 : car.condition.Fuel,
                    body = car == null ? -1 : car.condition.BodyHealth,
                    tyres = car == null ? -1 : car.condition.TireHealth,
                    serverOwnedCondition = car != null && car.condition.isServer,
                    members = crew == null ? null : crew.pitMembers.Where(m => m != null).Select(m => new {
                        job = m.pitJob.ToString(), m.enabled, m.movingToDestination, m.taskDuration,
                        task = m.taskState.ToString(), animation = m.AnimationState.ToString()
                    }).ToArray()
                };
            }).Where(row => row != null).ToArray();
            if (rows.Length == 0) return; // Retain the last useful pit observation after driving away.
            privatePitSamples.Enqueue(new { observedUtc = DateTime.UtcNow, cars = rows.Select(row => new {
                row.playerId, row.fuel, row.body, row.tyres, row.distanceToBay, row.wheelSpeed,
                row.receivingInput, row.throttle, row.brake, row.clutch, row.crewState
            }).ToArray() });
            while (privatePitSamples.Count > 8) privatePitSamples.Dequeue();
            liveFiles.PublishPit(new {
                role = IsPrivateLiveServer ? "server" : "client", observedUtc = DateTime.UtcNow,
                serverActive = Mirror.NetworkServer.active, rows, recentSamples = privatePitSamples.ToArray()
            });
        }
    }
}
