using System;

namespace CircuitSuperExpand.TrackFormat
{
    public sealed class AiYawSteeringState
    {
        internal bool initialized;
        internal float motionYawRate,steer;
        public void Reset(float initialSteer=0)
        {
            initialized=false;motionYawRate=0;
            steer=PackageRules.Finite(initialSteer)?Math.Max(-1,Math.Min(1,initialSteer)):0;
        }
    }

    public struct AiYawSteeringCommand
    {
        public bool active;
        public float steer,curvature,slipAngle,desiredMotionYawRate,desiredBodyYawRate;
    }

    // Experimental input controller for the native yaw-force steering actuator.
    // Right turns are positive: yaw=atan2(forward.x,forward.z), matching Unity's
    // angularVelocity.y. All angular quantities below are radians, not degrees.
    // The target is a point on the selected validated route, never a timed replay.
    // This helper only computes the ordinary bounded steering input.
    public static class AiYawSteering
    {
        public static float Lookahead(float speed)
        {return PackageRules.Finite(speed)?Math.Max(9,Math.Min(24,speed*.50f)):9;}

        public static AiYawSteeringCommand Compute(Point3 position,Point3 forward,Point3 velocity,
            float yawRateRadiansPerSecond,Point3 pursuitTarget,float dt,float lateralAccelerationLimit,
            AiYawSteeringState state)
        {
            return Compute(position,forward,velocity,yawRateRadiansPerSecond,pursuitTarget,dt,lateralAccelerationLimit,state,false);
        }

        public static AiYawSteeringCommand ComputeRoadRebel(Point3 position,Point3 forward,Point3 velocity,
            float yawRateRadiansPerSecond,Point3 pursuitTarget,float dt,AiYawSteeringState state)
        {
            return Compute(position,forward,velocity,yawRateRadiansPerSecond,pursuitTarget,dt,23,state,true);
        }

        public static float MantraSteeringDelta(Point3 forward,Point3 velocity,float bodyYawRate,
            Point3 targetChord,Point3 targetTangent,float nativeSteer,float weight)
        {
            if(!Finite(forward)||!Finite(velocity)||!Finite(targetChord)||!Finite(targetTangent)
                ||!PackageRules.Finite(bodyYawRate)||!PackageRules.Finite(nativeSteer)||Math.Abs(nativeSteer)>1
                ||!PackageRules.Finite(weight)||weight<=0||weight>.25f)
                return 0;
            float speed=(float)Math.Sqrt(velocity.x*velocity.x+velocity.z*velocity.z);
            float range=(float)Math.Sqrt(targetChord.x*targetChord.x+targetChord.z*targetChord.z);
            if(speed<18||speed>43||range<5||range>24)return 0;
            float mx=velocity.x/speed,mz=velocity.z/speed;
            if(targetChord.x*mx+targetChord.z*mz<=0)return 0;
            float slip=(float)Math.Atan2(mx*forward.z-mz*forward.x,mx*forward.x+mz*forward.z);
            if(Math.Abs(slip)>=.45f)return 0;

            float tangentAngle=(float)Math.Atan2(targetTangent.x*mz-targetTangent.z*mx,targetTangent.x*mx+targetTangent.z*mz);
            float tangentRate=speed*tangentAngle/range;
            float chordRate=2*speed*(targetChord.x*mz-targetChord.z*mx)/(range*range);
            float desiredMotionRate=Clamp(.60f*tangentRate+.40f*chordRate,-30/speed,30/speed);
            // Stock Mantra fits from the physics-cadence benchmark. Keep the
            // native command as the driver, with a small motion-frame correction.
            float slipDecay=speed<23?2.917f:speed<32?2.520f:2.329f;
            float observedMotionRate=-slipDecay*slip;
            float desiredBodyRate=observedMotionRate+(slip+desiredMotionRate/slipDecay)/.30f;
            float desiredSteer=Clamp(((desiredBodyRate-bodyYawRate)/.18f+4.322f*bodyYawRate-.6055f*speed*slip)/11.207f,-1,1);
            float corrected=Clamp(nativeSteer+Clamp(weight*(desiredSteer-nativeSteer),-.14f,.14f),-1,1);
            return corrected-nativeSteer;
        }

        private static AiYawSteeringCommand Compute(Point3 position,Point3 forward,Point3 velocity,
            float yawRateRadiansPerSecond,Point3 pursuitTarget,float dt,float lateralAccelerationLimit,
            AiYawSteeringState state,bool roadRebel)
        {
            if(state==null)throw new ArgumentNullException(nameof(state));
            if(!Finite(position)||!Finite(forward)||!Finite(velocity)||!Finite(pursuitTarget)
                ||!PackageRules.Finite(yawRateRadiansPerSecond)||!PackageRules.Finite(dt)||dt<.001f||dt>.25f
                ||!PackageRules.Finite(lateralAccelerationLimit)||lateralAccelerationLimit<1||lateralAccelerationLimit>60)
                return Inactive(state);
            float speed=(float)Math.Sqrt(velocity.x*velocity.x+velocity.z*velocity.z);
            float headingLength=(float)Math.Sqrt(forward.x*forward.x+forward.z*forward.z);
            if(speed<8||headingLength<.5f)return Inactive(state);
            float mx=velocity.x/speed,mz=velocity.z/speed,fx=forward.x/headingLength,fz=forward.z/headingLength;
            float alignment=mx*fx+mz*fz;
            if(alignment<.25f)return Inactive(state);
            float dx=pursuitTarget.x-position.x,dz=pursuitTarget.z-position.z;
            float distanceSquared=dx*dx+dz*dz;
            if(distanceSquared<4||dx*mx+dz*mz<=0)return Inactive(state);

            // Pure pursuit supplies geometric feedforward and position feedback
            // in the velocity frame. It does not add a second future tangent.
            float curvature=2*(dx*mz-dz*mx)/distanceSquared;
            float requestedRate=Clamp(speed*curvature,-lateralAccelerationLimit/speed,lateralAccelerationLimit/speed);
            float slip=(float)Math.Atan2(mx*fz-mz*fx,alignment);
            float slipDecay=roadRebel?Clamp(1.924f-.0543f*(speed-24),1.35f,2.45f):SlipDecay(speed);
            float observedMotionRate=-slipDecay*slip;
            if(!state.initialized)
            {state.initialized=true;state.motionYawRate=observedMotionRate;}
            float smoothing=1-(float)Math.Exp(-dt/.06f);
            state.motionYawRate+=(requestedRate-state.motionYawRate)*smoothing;

            // Measured model: motionYawRate ~= -slipDecay*slip. Closing that
            // loop at 8/s yields a desired body rate without treating a normal
            // racing slide as a direction error demanding immediate full lock.
            float motionGain=roadRebel?4:8;
            float desiredBodyRate=observedMotionRate+motionGain/slipDecay*(state.motionYawRate-observedMotionRate);
            desiredBodyRate=Clamp(desiredBodyRate,-4,4);
            float desiredAcceleration=(roadRebel?7:12)*(desiredBodyRate-yawRateRadiansPerSecond);
            // Separate fits from native vehicle telemetry. The observed yaw
            // and slip still close the loop around each approximate model.
            float steeringAuthority=roadRebel?6.294f:7.5f;
            float yawDamping=roadRebel?2.005f:1.5f;
            float slipCoupling=roadRebel?.439f:.52f;
            float requestedSteer=Clamp((desiredAcceleration+yawDamping*yawRateRadiansPerSecond-slipCoupling*speed*slip)/steeringAuthority,-1,1);
            state.steer+=Clamp(requestedSteer-state.steer,-6*dt,6*dt);
            return new AiYawSteeringCommand{active=true,steer=state.steer,curvature=curvature,slipAngle=slip,
                desiredMotionYawRate=state.motionYawRate,desiredBodyYawRate=desiredBodyRate};
        }

        private static float SlipDecay(float speed)
        {
            if(speed<=20)return 2.76f;
            if(speed<28)return 2.76f+(2.49f-2.76f)*(speed-20)/8;
            return 2.49f+(2.15f-2.49f)*Clamp((speed-28)/12,0,1);
        }
        private static bool Finite(Point3 point)
        {return PackageRules.Finite(point.x)&&PackageRules.Finite(point.y)&&PackageRules.Finite(point.z);}
        private static float Clamp(float value,float minimum,float maximum)
        {return Math.Max(minimum,Math.Min(maximum,value));}
        private static AiYawSteeringCommand Inactive(AiYawSteeringState state)
        {state.Reset();return default(AiYawSteeringCommand);}
    }
}
