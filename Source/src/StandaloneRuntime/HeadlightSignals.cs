using System.Collections.Generic;

namespace CircuitSuperExpand.StandaloneRuntime
{
    // The low bit is the requested lamp state. The higher seven bits identify
    // the current automatic lighting interval. Midnight is not a transition.
    internal sealed class HeadlightSignals<T>
    {
        private struct Switch
        {
            public bool on, first;
            public float showUntil, expires;
        }
        private readonly Dictionary<T,Switch> active=new Dictionary<T,Switch>(24);
        private readonly Dictionary<T,Switch> early=new Dictionary<T,Switch>();
        private int phase=1;
        internal bool Automatic => (phase&1)==0;

        internal static int Interval(float minutes)
        {
            if (!(minutes>=0)) return 1;
            float clock=minutes%1440;
            int band=DayPlan.FloodlightPower(minutes)==0 ? 1 : clock<720 ? 0 : 2;
            return ((int)(minutes/1440)*2+band)&127;
        }

        internal void Sync(float minutes,float now)
        {
            int next=Interval(minutes);
            if (next==phase) return;
            active.Clear();
            if (next==((phase+1)&127))
                foreach(var pair in early)
                {
                    var state=pair.Value;
                    if (state.expires<now) continue;
                    state.showUntil=now+.1f;
                    active[pair.Key]=state;
                }
            early.Clear();
            phase=next;
        }

        internal byte Toggle(T car)
        {
            bool on=active.TryGetValue(car,out var previous) ? !previous.on : !Automatic;
            active[car]=new Switch {on=on,first=on};
            return (byte)((phase<<1)|(on?1:0));
        }

        internal void Flash(T car,float now)
        {
            if (!active.TryGetValue(car,out var state)) return;
            state.first=!state.on;
            state.showUntil=now+.16f;
            active[car]=state;
        }

        internal void Receive(T car,byte packet,float now)
        {
            int incoming=packet>>1;
            // A peer can cross the boundary slightly earlier. Hold that edge
            // briefly. Never apply the preceding interval's late switch.
            if (incoming!=phase && incoming!=((phase+1)&127)) return;
            var states=incoming==phase ? active : early;
            bool on=(packet&1)!=0;
            if (states.TryGetValue(car,out var state) && state.showUntil>now) state.on=on;
            else state=new Switch {on=on,first=on,showUntil=now+.10f};
            state.expires=now+2f;
            states[car]=state;
        }

        internal bool Read(T car,float now) => active.TryGetValue(car,out var state)
            ? (now<state.showUntil ? state.first : state.on) : Automatic;
    }
}
