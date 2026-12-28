using System;

namespace CircuitSuperExpand.AI
{
    // Observation only. Missing samples are not evidence of an idle driver.
    internal sealed class HumanMotionActivity
    {
        private bool initialized;
        private double lastTime, movedAt, anchorX, anchorZ;
        internal bool Away { get; private set; }
        internal double StationarySeconds { get; private set; }
        internal void Reset()
        { initialized=false;Away=false;StationarySeconds=0; }
        internal void Observe(double time,double x,double z)
        {
            if(double.IsNaN(time)||double.IsInfinity(time)||double.IsNaN(x)||double.IsInfinity(x)||double.IsNaN(z)||double.IsInfinity(z))
            {Reset();return;}
            double dx=x-anchorX,dz=z-anchorZ;
            if(!initialized||time<lastTime||time-lastTime>.5||dx*dx+dz*dz>.01)
            {initialized=true;movedAt=time;anchorX=x;anchorZ=z;}
            lastTime=time;StationarySeconds=Math.Max(0,time-movedAt);Away=StationarySeconds>=30;
        }
    }
}
