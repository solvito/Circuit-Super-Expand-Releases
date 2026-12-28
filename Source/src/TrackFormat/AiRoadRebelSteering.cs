using System;

namespace CircuitSuperExpand.TrackFormat
{
    public static class AiRoadRebelSteering
    {
        public static float Preview(AiCornerApproach corner, float speed, float referenceSpeed, float lateralAcceleration,
            float nativeLookahead, float basePreview, float alignment, out float tangentScale)
        {
            tangentScale = 1;
            if (corner.id < 0 || corner.radius <= 0 || referenceSpeed <= 0 || lateralAcceleration <= 0)
                return basePreview;

            // Use radius for the corner's own demand. The speed envelope can
            // label a gentle bend as braking for a tighter corner beyond it.
            float demand = referenceSpeed * referenceSpeed / (lateralAcceleration * corner.radius);
            float tightness = Ramp(demand, 1.25f, 2.3f) * Ramp(corner.turnRadians, .45f, 1f);
            float speedExcess = Ramp(speed - corner.minimumSpeed, 3, 9);
            float roomBeforeApex = corner.apexDistance - nativeLookahead - basePreview;
            float approach = Ramp(33 - corner.apexDistance, 0, 13) * Ramp(roomBeforeApex, 0, 3);
            float extraPreview = Math.Min(Math.Max(0, roomBeforeApex), 2 * tightness * speedExcess * approach);

            // Ease feed-forward in fast, shallow sections where the car is
            // already tracking its route. Keep positional recovery authority.
            float shallow = 1 - Ramp(demand, .75f, 1.35f);
            float fast = Ramp(speed / referenceSpeed, .72f, .88f);
            float close = Ramp(23 - corner.distance, 0, 15);
            float ease = shallow * fast * close * alignment;
            tangentScale = 1 - .30f * ease;
            return basePreview + extraPreview;
        }

        public static float TangentScale(float requestedScale, float tangentAngle, float chordAngle)
        {
            // Angles are signed into the bend. Only ease tangent steering that
            // would add to the positional turn-in.
            float addedTurn = Math.Min(tangentAngle, tangentAngle - chordAngle);
            return 1 - (1 - requestedScale) * Ramp(addedTurn, 0, 6);
        }

        public static float BrakingPreview(AiCornerApproach corner, float speed)
        {
            if (corner.id < 0) return 0;
            float approach = Ramp(36 - corner.apexDistance, 0, 12) * Ramp(corner.apexDistance, 7, 15);
            return 2.5f * approach * Ramp(speed - corner.minimumSpeed, 3, 7) * Ramp(speed, 18, 22);
        }

        public static float ReleaseSteeringInSlide(float steer, float slipDegrees, float targetAngleDegrees, float laneError)
        {
            float direction = Math.Sign(steer);
            float supportedSlide = Ramp(direction * slipDegrees, 13, 23);
            float turnStillNeeded = Ramp(direction * targetAngleDegrees, 3, 11);
            float centered = 1 - Ramp(Math.Abs(laneError), 1.65f, 3);
            float cap = 1 - .38f * supportedSlide * (1 - turnStillNeeded);
            float magnitude = Math.Abs(steer);
            return direction * (magnitude - centered * Math.Max(0, magnitude - cap));
        }

        public static float EaseSmallAngleSteering(float nativeSteer, float angleDegrees, float weight)
        {
            if(!PackageRules.Finite(nativeSteer)||!PackageRules.Finite(angleDegrees)||!PackageRules.Finite(weight))return nativeSteer;
            float angle=Math.Abs(angleDegrees);
            float blend=Math.Max(0,Math.Min(1,weight))*(1-Ramp(angle,3,7));
            float excess=Math.Max(0,Math.Abs(nativeSteer)-(.08f+.16f*angle));
            return nativeSteer-Math.Sign(nativeSteer)*excess*blend;
        }

        private static float Ramp(float value, float start, float end)
        {
            float weight = Math.Max(0, Math.Min(1, (value - start) / (end - start)));
            return weight * weight * (3 - 2 * weight);
        }
    }
}
