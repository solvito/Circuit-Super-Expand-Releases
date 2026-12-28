using System;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // One history per rear tyre. Distances are in metres, independent of render rate.
    internal struct SurfaceTrace
    {
        internal const float Spacing = .46f;
        private const float TransferLength = 7f;
        private float x, z, time, soil, nextDust;
        private bool valid, onSoil;
        internal float Dirt => soil / TransferLength;
        internal float TransferOpacity => (float)Math.Sqrt(Dirt);

        // Keep sampling over kerbs so a long, shallow crossing isn't mistaken for
        // a teleport. No flat decals on raised blocks or across the gap.
        internal void CrossKerb(float px, float pz, float now)
        {
            Advance(px,pz,now,out _,out _);
        }

        internal bool ReleaseDust(float now)
        {
            if (now < nextDust) return false;
            nextDust = now + .065f;
            return true;
        }

        internal bool Step(float px, float pz, float now, bool onApron, out float dx, out float dz)
        {
            if(!Advance(px,pz,now,out dx,out dz)) return false;
            float distance = (float)Math.Sqrt(dx*dx+dz*dz);
            // At speed the entire transfer can finish inside the previous puff's
            // cooldown. Allow one puff on the first paved sample after a kerb.
            if(onSoil && !onApron) nextDust=now;
            onSoil=onApron;
            soil = onApron ? Math.Min(TransferLength,soil+distance*3) : Math.Max(0,soil-distance);
            return true;
        }

        private bool Advance(float px, float pz, float now, out float dx, out float dz)
        {
            dx = px-x;
            dz = pz-z;
            float distance2 = dx*dx+dz*dz;
            bool jump = !valid || now < time || now-time > .18f || distance2 > 2.6f*2.6f;
            if (!jump && distance2 < Spacing*Spacing) return false;
            valid = true;
            time = now;
            x = px;
            z = pz;
            if (jump)
            {
                onSoil=false;
                nextDust=now;
                soil = 0;
                return false;
            }
            return true;
        }

        // Bilinear splats build slowly under rolling tyres, faster in loaded corners.
        internal static byte Rubber(byte old, float weight, float scrub)
        {
            int addition = (int)(weight*(4+10*Math.Min(1,Math.Abs(scrub)*4))+.5f);
            return (byte)Math.Min(108,old+addition);
        }
    }
}
