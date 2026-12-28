using System;
using CircuitSuperExpand.TrackFormat;
using CircuitSuperstars;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    public sealed partial class ProofSceneGeometry
    {
        // Identical on interactive and physics-only peers. The posts mark the
        // physical limit without creating a new solid obstacle. Outside shortcut
        // coverage is authored separately using the existing cut-zone contract.
        private void BuildLimitPostTrigger(PrimitivePlacement placement)
        {
            var obj = Child("Track limits post trigger - " + placement.id, Root.transform);
            obj.layer = LayerMask.NameToLayer("RaceSystems");
            if (obj.layer != 16) throw new InvalidOperationException("Native track-limits trigger layer is unavailable.");
            obj.transform.localPosition = Graded(placement.position);
            obj.transform.localRotation = Quaternion.Euler(0, placement.yaw, 0);
            var box = obj.AddComponent<BoxCollider>();
            box.isTrigger = true; box.size = V(placement.size);
            var trigger = obj.AddComponent<PenaltyTrigger>();
            trigger.speedLimiterDuration = 2;
            trigger.lapTimePenalty = 2;
            trigger.penaltyType = PenaltyManager.PenaltyType.TrackLimits;
            trigger.triggerOnlyOncePerRespawn = false;
            BindPenaltyGroup(trigger,placement.id);
        }
    }
}
