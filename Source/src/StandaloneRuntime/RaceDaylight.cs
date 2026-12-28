using System;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal enum DayMode { Race, Fixed, RealTime, Accelerated, Original, Night, Cycle }
    internal enum DayStart { Random, Sunrise, Morning, Afternoon, Evening, Sundown, Night, Specific }

    // All values are minutes except speed (simulated seconds per race second).
    // Only the settings travel with the event. Never serialize a running clock.
    [Serializable]
    internal sealed class DaySettings
    {
        internal const int Dawn=360, Dusk=1200, NextNoon=2160;
        internal static readonly int[] Speeds={2,5,10,15,30,60,120,240};
        private static readonly int[] Presets={-1,5*60+30,9*60,14*60,17*60+30,18*60+30,0};
        // Same clock as the race. Extra samples cover noon and the short floodlight
        // transitions between presets when a player dials in a specific minute.
        internal static readonly int[] PreviewTimes = { 0, 330, 390, 540, 720, 840, 1050, 1110, 1155 };
        internal int PreviewMinute
        {
            get
            {
                if (mode == DayMode.Night) return 0;
                if (mode == DayMode.Original || start < 0) return -1;
                int minute = start % 1440;
                if (minute < 330 || minute >= 1200) return 0;
                for (int i = 1; i < PreviewTimes.Length - 1; i++)
                    if (2 * minute < PreviewTimes[i] + PreviewTimes[i + 1]) return PreviewTimes[i];
                return PreviewTimes[PreviewTimes.Length - 1];
            }
        }
        public DayMode mode=DayMode.Race;
        public int start=-1, earliest=Dawn, latest=Dusk, speed=30, finish=-1;
        // Keep the chosen UI mode even if the clock matches a named preset.
        public bool specificTime;
        private int lastSpecific=720;

        internal static DaySettings MenuDefaults(DaySettings previous)
        {
            var settings=new DaySettings {earliest=0,latest=NextNoon};
            if(previous!=null && previous.Valid())
            {
                settings.speed=previous.speed;
                if(previous.mode!=DayMode.Night && previous.mode!=DayMode.Original)
                    settings.mode=previous.mode;
            }
            return settings;
        }

        internal DayStart StartChoice
        {
            get
            {
                int index=Array.IndexOf(Presets,start);
                return specificTime || index<0 ? DayStart.Specific : (DayStart)index;
            }
        }

        // The previous menu saved preset minutes. Migrate only local, named
        // starts. Exact clocks and received room settings keep their minutes.
        internal void RestorePreset()
        {
            if(specificTime) return;
            if(start==6*60) SelectStart(DayStart.Sunrise);
            else if(start==19*60) SelectStart(DayStart.Sundown);
        }

        internal void SelectStart(DayStart choice)
        {
            if(StartChoice==DayStart.Specific) lastSpecific=start%1440;
            specificTime=choice==DayStart.Specific;
            start=specificTime ? lastSpecific : Presets[(int)choice];
            FitStart();
        }

        internal void AdjustClock(bool hour,int step)
        {
            int h=start/60%24, m=start%60;
            if(hour) h=(h+step+24)%24;
            else m=(m+step+60)%60;
            start=lastSpecific=h*60+m;
            specificTime=true;
            FitStart();
        }

        private void FitStart()
        {
            // A narrow random window must never silently change an explicit start.
            if(start>=0)
            {
                earliest=Math.Min(earliest,start/30*30);
                if(start>=latest) latest=NextNoon;
            }
            if(finish<=Math.Max(start,earliest)) finish=-1;
        }

        internal int FirstFinish => (Math.Max(start,earliest)/30+1)*30;

        internal static DaySettings Preview(bool sunrise)
        {
            int begin=sunrise?300:1050;
            return new DaySettings {mode=DayMode.Race,earliest=begin,start=begin,finish=begin+210,latest=begin+210};
        }

        internal bool Valid()
        {
            return (uint)mode<=(uint)DayMode.Cycle && Array.IndexOf(Speeds,speed)>=0 &&
                earliest>=0 && earliest<1440 && latest>0 && latest<=NextNoon && latest-earliest>=30 &&
                earliest%30==0 && latest%30==0 &&
                (specificTime ? start>=earliest && start<1440 && start<=latest :
                    start==-1 || (start>=earliest && start<=latest && start%30==0)) &&
                (finish==-1 || (finish>Math.Max(start,earliest) && finish<=latest && finish%30==0));
        }

        private int RandomStart(uint mix,int choices)
        {
            // Match the rendered light curve, including the fully lit endpoints.
            // Restricted races keep the relative weights of the available bands.
            int day=0,twilight=0,night=0;
            for(int i=0;i<choices;i++)
            {
                float power=DayPlan.FloodlightPower(earliest+30*i);
                if(power==0) day++;
                else if(power==1) night++;
                else twilight++;
            }
            int dayWeight=day>0?7:0, twilightWeight=twilight>0?2:0;
            uint total=(uint)(dayWeight+twilightWeight+(night>0?1:0));
            uint draw=mix%total;
            int count=draw<dayWeight?day:draw<dayWeight+twilightWeight?twilight:night;
            // Use the quotient so slot selection is independent of the band draw.
            int slot=(int)((mix/total)%(uint)count);
            for(int i=0;i<choices;i++)
            {
                int minute=earliest+30*i;
                float power=DayPlan.FloodlightPower(minute);
                bool matches=draw<dayWeight ? power==0 :
                    draw<dayWeight+twilightWeight ? power>0 && power<1 : power==1;
                if(matches && slot--==0) return minute;
            }
            throw new InvalidOperationException("No matching random start time.");
        }

        internal DayPlan Resolve(uint seed, int round, int laps, float duration)
        {
            if(mode==DayMode.Night) return new DayPlan(0,0,0,false);
            // Reserve enough daylight for automatic lap races. Timed races
            // use a 30x window, open sessions progress at 30x until dusk.
            int span=laps>0 ? (laps<=3?60:laps<=5?120:laps<=10?240:laps<=20?480:840)
                : duration>0 ? 30*Math.Min(28,Math.Max(1,(int)Math.Ceiling(duration/60))) : 120;
            int ceiling=latest;
            if(mode==DayMode.Race) ceiling=finish>=0 ? finish-30 : latest-span;
            if(mode==DayMode.RealTime || mode==DayMode.Accelerated)
            {
                float planned=duration>0 ? duration : Math.Max(1,laps)*60f;
                ceiling-=30*(int)Math.Min(28,Math.Ceiling(planned*(mode==DayMode.RealTime?1:speed)/1800));
            }
            // A finish can be on the next day. Count each possible clock start once.
            int choices=1+Math.Max(0,Math.Min(1410,ceiling)-earliest)/30;
            // Same scenario id + round yields the same start on every peer and restart.
            uint mix=unchecked(seed+(uint)round*0x9e3779b9u);
            mix=unchecked((mix^(mix>>16))*0x7feb352du);
            mix^=mix>>15;
            int begin=start<0 ? RandomStart(mix,choices) : start;
            bool bounded=laps>0 || duration>0;
            if(mode==DayMode.Cycle) return new DayPlan(begin,int.MaxValue,speed,false);
            int end=mode==DayMode.Race ? (finish>=0?finish:bounded?Math.Min(latest,begin+span):latest) : latest;
            int rate=mode==DayMode.Accelerated ? speed : mode==DayMode.RealTime ? 1 :
                mode==DayMode.Race && !bounded ? 30 : 0;
            return new DayPlan(begin,end,rate,mode==DayMode.Race && bounded);
        }
    }

    internal struct DayPlan
    {
        internal readonly int Start, End, Rate;
        internal readonly bool ByProgress;
        internal DayPlan(int start,int end,int rate,bool progress)
        { Start=start; End=end; Rate=rate; ByProgress=progress; }

        internal float Minutes(float elapsed,float progress)
        {
            return ByProgress ? Start+(End-Start)*Math.Min(1,Math.Max(0,progress)) :
                Math.Min(End,Start+Math.Max(0,elapsed)*(Rate/60f));
        }

        // The sun and every bank of lamps share this race-clock fade. The
        // timeline stays monotonic across midnight, including on remote peers.
        internal static float FloodlightPower(float minutes)
        {
            float clock=minutes%1440f;
            float t=clock<720 ? (450-clock)/120 : (clock-1080)/120;
            t=Math.Max(0,Math.Min(1,t));
            return t*t*(3-2*t);
        }

        // The five challenge routes share an unfloodlit scene. Keep their
        // indirect environment readable without changing clock or lamp timing.
        internal static float EnvironmentFade(string track,float night) =>
            track=="trivia-track" ? night*.6f : night;
        internal static float NightKey(string track) => track=="trivia-track" ? .35f : .045f;

        // Checkpoint zero is the timing line. Resolve the seam using the last
        // validated checkpoint, even when the closest spline point wraps to zero.
        internal static float Laps(int adjusted,int count,float line,float last,float next,float path)
        {
            if(adjusted<0 || count<=0) return 0;
            float lower=last-line;
            if(lower<0) lower+=1;
            float upper=adjusted%count==count-1 ? 1 : next-line;
            if(upper<0) upper+=1;
            float offset=path-last;
            if(offset<0) offset+=1;
            // A path sample can arrive just before or after the gate update.
            // Snap out-of-sector samples to the nearer boundary.
            float width=Math.Max(0,upper-lower);
            if(offset>width) offset=offset-width<1-offset ? width : 0;
            return adjusted/count+lower+offset;
        }
    }
}
