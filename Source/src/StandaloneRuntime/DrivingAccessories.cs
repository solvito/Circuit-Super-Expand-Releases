namespace CircuitSuperExpand.StandaloneRuntime
{
    // Gesture time is valid only while the same seat owns uninterrupted driving input.
    internal struct ViewGesture
    {
        private bool armed, held;
        private float since;
        private int frame;
        private object owner;

        internal bool Sample(object player, int current, float now, bool down, bool pressed, bool released)
        {
            if (!ReferenceEquals(owner,player) || unchecked((uint)(current-frame))>1)
                armed=held=false;
            owner=player;
            frame=current;
            if (!down)
            {
                bool tap=held && released && now<since+.35f;
                held=false;
                armed=true;
                return tap;
            }
            if (pressed && armed)
            {
                since=now;
                armed=false;
                held=true;
            }
            return false;
        }

        internal bool Respawn(object player, int current, float now) =>
            held && ReferenceEquals(owner,player) && unchecked((uint)(current-frame))<=1 && now>=since+.35f;
    }

    internal struct HornHold
    {
        internal const float Limit = 3f;
        private float cutoff, nextRenew;
        internal bool stopped { get; private set; }

        internal HornHold(float now)
        {
            cutoff = now + Limit;
            nextRenew = now + 1f;
            stopped = false;
        }

        internal enum Action { None, Renew, Stop }

        internal Action Update(float now)
        {
            if (stopped) return Action.None;
            if (now >= cutoff)
            {
                stopped = true;
                return Action.Stop;
            }
            if (now < nextRenew) return Action.None;
            nextRenew = now + 1f;
            return Action.Renew;
        }

        internal static float RemoteExpiry(float started, float now) =>
            System.Math.Min(started + Limit, now + 2.5f);
    }

    internal static class DrivingAccessories
    {
        internal static bool CanClear(int seat,int action) =>
            seat>0 && seat<4 && action==3;

        internal static bool NeedsScreenSpace(int seat, int sticks, bool enabled) =>
            seat>=0 && seat<4 && sticks>0 && enabled;

        internal static float HornMix(float master,int effects,bool muted) =>
            muted || !(master>0) || effects<=0 ? 0 : System.Math.Min(1,master)*System.Math.Min(10,effects)*.1f;

        internal static float HornDistanceGain(float metres) =>
            .8f-.5f*(System.Math.Min(60,System.Math.Max(0,metres))/60f);
    }
}
