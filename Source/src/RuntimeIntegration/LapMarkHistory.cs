using System;
using System.Collections.Generic;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // A timestamp is the first 1/32-lap boundary AFTER contact. A full lap
    // of fading follows the ten complete laps of protection.
    internal static class MarkLife
    {
        internal const int Hold=10, Steps=32, FadeSteps=8;
        internal static int Tick(float laps) => (int)(laps*Steps);
        internal static int Due(int tick) => tick+Hold*Steps+1;
        internal static float Progress(int gate,int count,float line,float last,float next,float path)
        {
            if(gate<0 || count<=0) return 0;
            // Only interpolate inside the confirmed sector. A spline sample
            // just behind the line must not advance the history a whole lap.
            float start=last-line;
            if(start<0) start+=1;
            float finish=next-line;
            if(finish<0) finish+=1;
            if(gate%count==count-1) finish=1;
            float step=path-last;
            if(step<0) step+=1;
            float width=Math.Max(0,finish-start);
            if(step>width) step=step-width<1-step ? width : 0;
            return gate/count+start+step;
        }
        internal static int Fade(int due,int tick) => tick<due ? 0 :
            Math.Min(FadeSteps,1+(tick-due)/(Steps/FadeSteps));
    }

    // Each pixel keeps its most recent contact, not a history of every car.
    // Work is sliced into bounded scans and contiguous row spans for the GPU.
    internal sealed class MarkPixels
    {
        internal struct Span
        {
            internal int Start,End,Old,Next;
            internal float Erase => (float)(Next-Old)/(MarkLife.FadeSteps-Old);
        }
        internal readonly Span[] Changes=new Span[96];
        private readonly int[] cells;
        private readonly int size;
        private int cursor,earliest=int.MaxValue;
        internal int Count {get;private set;}
        internal MarkPixels(int size) { this.size=size; cells=new int[size*size]; }

        internal void Touch(int index,int tick)
        {
            if(cells[index]==0) Count++;
            int due=MarkLife.Due(tick);
            cells[index]=due<<3;
            if(due<earliest) earliest=due;
        }

        // Mirror PaintSurfaceManager's top-left pixel matrix and brush footprint.
        internal void Brush(float x,float y,float radius,int tick)
        {
            int left=Math.Max(0,(int)Math.Floor(x-radius)),right=Math.Min(size,(int)Math.Ceiling(x+radius));
            int top=Math.Max(0,(int)Math.Floor(y-radius)),bottom=Math.Min(size,(int)Math.Ceiling(y+radius));
            for(int row=top;row<bottom;row++)
                for(int col=left;col<right;col++) Touch(row*size+col,tick);
        }

        internal int Sweep(int tick,int budget)
        {
            if(tick<earliest || Count==0) return 0;
            int limit=Math.Min(cursor+budget,cells.Length),n=0;
            while(cursor<limit && n<Changes.Length)
            {
                int packed=cells[cursor];
                if(packed==0 || tick<(packed>>3)) {cursor++;continue;}
                int old=packed&7, next=MarkLife.Fade(packed>>3,tick);
                if(old>=next) {cursor++;continue;}
                int first=cursor, end=Math.Min(limit,(cursor/size+1)*size);
                int update=next==MarkLife.FadeSteps ? 0 : (packed&~7)|next;
                do { cells[cursor++]=update; } while(cursor<end && cells[cursor]==packed);
                if(update==0) Count-=cursor-first;
                Changes[n++]=new Span{Start=first,End=cursor,Old=old,Next=next};
            }
            if(cursor==cells.Length) cursor=0;
            return n;
        }

        internal void Clear()
        {
            Array.Clear(cells,0,cells.Length);
            Count=cursor=0; earliest=int.MaxValue;
        }
    }

    // Keep ground geometry in local batches. Reusing the same quarter-metre
    // patch refreshes it. A full cache refuses new areas instead of erasing a
    // driver's recent trail when another car spins elsewhere.
    internal sealed class GroundMarks
    {
        internal const int Batch=512, Pages=256, Capacity=Batch*Pages;
        internal struct Mark
        {
            internal float X,Z,DX,DZ,Width,Length,Alpha;
            internal int Due;
            internal long Key;
            internal bool Apron => (Key&1)!=0;
        }
        internal readonly Mark[] Items=new Mark[Capacity];
        private readonly Dictionary<long,int> positions=new Dictionary<long,int>(Capacity);
        private readonly int[] used=new int[Pages], tile=new int[Pages], nextFade=new int[Pages];
        private readonly bool[] dirty=new bool[Pages];
        private int cursor,highWater;
        internal int Count => positions.Count;
        internal int Dropped {get;private set;}
        internal int Peak {get;private set;}
        internal int Used(int page) => used[page];

        internal void Add(Mark mark,bool apron,int tick)
        {
            int x=(int)Math.Floor(mark.X*4), z=(int)Math.Floor(mark.Z*4);
            mark.Key=((long)x<<32)|((long)(z&0x7fffffff)<<1)|(apron?1L:0L);
            mark.Due=MarkLife.Due(tick);
            int page;
            if(!positions.TryGetValue(mark.Key,out int index))
            {
                // Split into 64 m squares so Unity can cull distant corners.
                int region=((x>>8)<<16)|((z>>8)&65535);
                int free=-1;
                for(page=0;page<highWater;page++)
                {
                    if(used[page]==0) free=page;
                    else if(tile[page]==region && used[page]<Batch) break;
                }
                if(page==highWater)
                {
                    if(free>=0) page=free;
                    else if(highWater==Pages) { Dropped++;return; }
                    else highWater++;
                    tile[page]=region;
                    nextFade[page]=mark.Due;
                }
                index=page*Batch+used[page]++;
                positions.Add(mark.Key,index);
                Peak=Math.Max(Peak,Count);
            }
            else
            {
                page=index/Batch;
                mark.Alpha=Math.Max(mark.Alpha,Items[index].Alpha);
            }
            Items[index]=mark;
            dirty[page]=true;
        }

        // Process only changed batches. Compact expired slots within the batch.
        internal int Take(int tick)
        {
            for(int i=0;i<highWater;i++)
            {
                int page=cursor++;
                if(cursor>=highWater) cursor=0;
                if(!dirty[page] && (used[page]==0 || tick<nextFade[page])) continue;
                dirty[page]=false;
                int start=page*Batch,end=start+used[page],write=start;
                int next=int.MaxValue;
                for(int j=start;j<end;j++)
                {
                    var m=Items[j];
                    int fade=MarkLife.Fade(m.Due,tick);
                    if(fade==MarkLife.FadeSteps) {positions.Remove(m.Key);continue;}
                    next=Math.Min(next,m.Due+fade*(MarkLife.Steps/MarkLife.FadeSteps));
                    if(write!=j) {Items[write]=m;positions[m.Key]=write;}
                    write++;
                }
                used[page]=write-start;
                nextFade[page]=next;
                return page;
            }
            return -1;
        }

        internal void Clear()
        {
            positions.Clear();
            Array.Clear(used,0,Pages);
            Array.Clear(dirty,0,Pages);
            cursor=highWater=Peak=Dropped=0;
        }
    }
}
