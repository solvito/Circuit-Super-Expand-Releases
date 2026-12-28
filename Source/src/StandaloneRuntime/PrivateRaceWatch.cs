using System;
using CircuitSuperstars;
using CircuitSuperstars.TrackData;
using UnityEngine;
using Phase = CircuitSuperExpand.StandaloneRuntime.RaceWatchFrame.Phase;
using Status = CircuitSuperExpand.StandaloneRuntime.RaceWatchFrame.Status;
using Point = CircuitSuperExpand.StandaloneRuntime.RaceWatchFrame.Point;

namespace CircuitSuperExpand.StandaloneRuntime
{
    // Server samples the active route, live standings and actual car poses. A
    // watcher never spawns a car, joins the scene or predicts race physics.
    internal sealed class PrivateRaceWatch
    {
        private const int Width=548, Height=274;
        private static Course course;
        private static int courseSequence;

        private sealed class Course
        {
            internal readonly int Id;
            internal readonly Vector2[] Source;
            internal readonly Point[] Shape;
            internal readonly string Name;
            private readonly Vector2 centre;
            private readonly float scale;

            internal Course(int id, string track, Vector2[] points)
            {
                Id=id;
                Source=points;
                Name=track;
                foreach (var descriptor in TrackDescriptors.All)
                    if (descriptor != null && descriptor.name == track)
                    {
                        Name=descriptor.displayName?.Localize() ?? track;
                        break;
                    }
                Vector2 min=points[0], max=points[0];
                for (int i=1;i<points.Length;i++)
                {
                    min=Vector2.Min(min,points[i]);
                    max=Vector2.Max(max,points[i]);
                }
                centre=(max+min)*.5f;
                scale=Mathf.Min((Width-40)/Mathf.Max(1,max.x-min.x),(Height-40)/Mathf.Max(1,max.y-min.y));
                int count=Math.Min(points.Length,RaceWatchFrame.MaxPoints);
                Shape=new Point[count];
                for (int i=0;i<count;i++)
                    Shape[i]=Project(points[(int)((long)i*(points.Length-1)/(count-1))]);
            }

            internal Point Project(Vector2 p)
            {
                var delta=(p-centre)*scale;
                return new Point(Pack(.5f+delta.x/Width),Pack(.5f-delta.y/Height));
            }

            private static ushort Pack(float f) => (ushort)Mathf.RoundToInt(65535*Mathf.Clamp01(f));
        }

        internal static byte[] Capture()
        {
            // RaceManager and track data initialize and disappear at different
            // times. A spectator must never block the server during a scene swap.
            try
            {
                var state=GameStateManager.Instance;
                if (state==null || state.IsTransitioning) return Waiting(Phase.Loading);
                if (state.GameState==GameState.FrontEndVehicleSelect) return Waiting(Phase.VehicleSelect);
                if (state.GameState==GameState.Podium) return Waiting(Phase.Podium);
                if (state.GameState==GameState.FrontEndDesignRaceScenario) return Waiting(Phase.Lobby);
                var race=RaceManager.Instance;
                if (state.GameState!=GameState.Racing || !state.ActiveRaceConfiguration.HasValue || !race ||
                    race.EndCondition==null || race.RacerData==null || !DynamicTrackData.IsInitialized)
                    return Waiting(Phase.Loading);
                var points=DynamicTrackData.ProgressSpline?.pointPositions;
                if (points==null || points.Length<2) return Waiting(Phase.Loading);
                int id=race.GetInstanceID();
                if (course==null || course.Id!=id || !ReferenceEquals(course.Source,points))
                {
                    course=new Course(id,state.ActiveTrackDescriptorID,points);
                    // A championship can swap the route in an existing scene.
                    // Each new projection needs a fresh map and marker history.
                    courseSequence++;
                }
                var frame=new RaceWatchFrame {
                    RaceId=courseSequence, Track=course.Name, Route=course.Shape,
                    TotalLaps=(ushort)Mathf.Clamp((race.EndCondition as LapRaceEndCondition)?.TotalLaps ?? 0,0,65535),
                    Duration=Mathf.Max(0,(int)((race.EndCondition as TimedEndCondition)?.DurationSeconds ?? 0)),
                    Elapsed=Mathf.Max(0,(int)race.TimeSinceRaceStart),
                    ByBestLap=state.ActiveRaceConfiguration.Value.standingComparison==StandingComparisonType.BestLapTime,
                    Order=new RaceWatchFrame.Driver[Math.Min(RaceWatchFrame.MaxCars,race.standings.Count)]
                };
                switch (race.LocalStageId)
                {
                    case RaceStageID.Countdown: frame.Stage=Phase.Countdown; break;
                    case RaceStageID.Racing: frame.Stage=Phase.Racing; break;
                    case RaceStageID.RaceFinalizing: frame.Stage=Phase.Finishing; break;
                    case RaceStageID.RaceScoring:
                    case RaceStageID.PostRace:
                    case RaceStageID.Replay: frame.Stage=Phase.Results; break;
                    default: frame.Stage=Phase.Grid; break;
                }
                for (int i=0;i<frame.Order.Length;i++)
                {
                    var team=race.standings[i];
                    ref var driver=ref frame.Order[i];
                    if (RacingTeamConfigurationManager.TryGetPlayingConfig(team,out var config))
                    {
                        driver.Name=config.racerName?.Localize();
                        if (config.isAITeam) driver.Flags|=Status.Ai;
                    }
                    if (race.RacerData.LapData.TryGetValue(team,out var lap))
                    {
                        driver.Lap=(ushort)Mathf.Clamp(lap.currentLapNumber,0,65535);
                        float seconds=frame.ByBestLap ? lap.bestLapTime : lap.lastLapTime;
                        if (seconds>0 && seconds<86400) driver.LapMs=Mathf.RoundToInt(1000*seconds);
                        if (race.RacerData.IsFinished(team)) driver.Flags|=Status.Finished;
                        else if (PitManager.Instance && PitManager.Instance.IsRacerInPitLane(team)) driver.Flags|=Status.Pit;
                    }
                    if (!RacingTeamIDComponent.AutomobileRegistry.TryGetValue(team,out var car) ||
                        !car || !car.cachedRigidbody) continue;
                    Vector3 p=car.cachedRigidbody.position;
                    driver.Car=car.netId;
                    driver.Position=course.Project(new Vector2(p.x,p.z));
                    driver.Flags|=Status.OnMap;
                }
                return frame.Encode();
            }
            catch (Exception) { return Waiting(Phase.Loading); }
        }

        private static byte[] Waiting(Phase phase)
        {
            course=null;
            return new[] { (byte)phase };
        }

        private RaceWatchFrame current, previous;
        private float updated, blendSeconds;
        private Texture2D map;
        private int mapRace;
        private uint target, preferred;
        internal bool Returning { get; }
        internal PrivateRaceWatch(uint coveredCar)
        {
            preferred = coveredCar;
            Returning = coveredCar != 0;
        }
        internal bool Overview { get; private set; }
        private readonly System.Collections.Generic.Dictionary<uint,float> headings =
            new System.Collections.Generic.Dictionary<uint,float>();

        internal void ToggleView() => Overview = !Overview;
        internal void Cycle(int step)
        {
            if (current == null) return;
            int index = current.FollowIndex(target, step);
            if (index < 0) return;
            preferred = 0;
            target = current.Order[index].Car;
            Overview = false;
        }
        private GUIStyle label;
        private static readonly Color Mint=new Color(.39f,.94f,.79f);
        private static readonly Color Gold=new Color(1,.79f,.35f);
        private static readonly Color Violet=new Color(.71f,.68f,.96f);
        private static readonly Color Mist=MenuPalette.Muted;
        private static readonly Color Panel=MenuPalette.Panel;

        internal void Receive(byte[] frame)
        {
            var incoming=RaceWatchFrame.Decode(frame);
            if (incoming==null) return;
            float now=Time.realtimeSinceStartup;
            previous=current!=null && incoming.RaceId==current.RaceId && now-updated<.75f ? current : null;
            blendSeconds=Mathf.Clamp(now-updated,.08f,.25f);
            if (current == null || current.RaceId != incoming.RaceId)
            {
                target = 0;
                headings.Clear();
            }
            if (previous != null)
                foreach (var d in incoming.Order)
                    foreach (var old in previous.Order)
                        if (d.Car != 0 && d.Car == old.Car && (d.Flags & old.Flags & Status.OnMap) != 0)
                        {
                            var motion = Pixel(d.Position) - Pixel(old.Position);
                            if (motion.sqrMagnitude > .003f)
                                headings[d.Car] = Mathf.Atan2(motion.y, motion.x) * Mathf.Rad2Deg;
                            break;
                        }
            int index = incoming.FollowIndex(preferred != 0 ? preferred : target, 0);
            if (index >= 0 && incoming.Order[index].Car == preferred) preferred = 0;
            if (index >= 0) target = incoming.Order[index].Car;
            current=incoming;
            updated=now;
        }

        internal void Clear()
        {
            previous=current=null;
            if (map!=null) UnityEngine.Object.Destroy(map);
            map=null;
        }

        private static Vector2 Pixel(Point point) =>
            new Vector2(point.X*(Width/65535f),point.Y*(Height/65535f));

        // Bake the static circuit outline only on a race change. The front end
        // then draws one textured quad and at most 24 interpolated markers.
        private void BakeMap()
        {
            var pixels=new Color32[Width*Height];
            var ink=new Color32(151,145,208,255);
            Vector2 a=Pixel(current.Route[0]);
            for (int i=1;i<current.Route.Length;i++)
            {
                Vector2 b=Pixel(current.Route[i]), d=b-a;
                float length=Mathf.Max(d.sqrMagnitude,.0001f);
                int left=Math.Max(0,(int)Mathf.Min(a.x,b.x)-5), right=Math.Min(Width-1,(int)Mathf.Max(a.x,b.x)+5);
                int top=Math.Max(0,(int)Mathf.Min(a.y,b.y)-5), bottom=Math.Min(Height-1,(int)Mathf.Max(a.y,b.y)+5);
                for (int y=top;y<=bottom;y++)
                {
                    // Only touch a narrow band around the segment, even for a
                    // long diagonal from an untrusted remote route.
                    int first=left,last=right;
                    if (Mathf.Abs(d.y)>5)
                    {
                        float slope=d.x/d.y, mid=a.x+(y-a.y)*slope, extent=5*(1+Mathf.Abs(slope));
                        first=Math.Max(first,(int)(mid-extent));
                        last=Math.Min(last,(int)(mid+extent));
                    }
                    for (int x=first;x<=last;x++)
                    {
                        Vector2 v=new Vector2(x,y)-a;
                        float t=Mathf.Clamp01(Vector2.Dot(v,d)/length);
                        float distance=(v-t*d).sqrMagnitude;
                        if (distance>20) continue;
                        int slot=(Height-1-y)*Width+x;
                        ink.a=(byte)Mathf.Clamp((20-distance)*29,0,255);
                        if (ink.a>pixels[slot].a) pixels[slot]=ink;
                    }
                }
                a=b;
            }
            if (map==null)
                map=new Texture2D(Width,Height,TextureFormat.RGBA32,false) {
                    hideFlags=HideFlags.HideAndDontSave, wrapMode=TextureWrapMode.Clamp, name="Expand live race map" };
            map.SetPixels32(pixels);
            map.Apply(false);
            mapRace=current.RaceId;
        }

        private static void Fill(Rect box, Color color, float radius=0)
        {
            GUI.DrawTexture(box,Texture2D.whiteTexture,ScaleMode.StretchToFill,true,0,color,0,radius);
        }

        private void Text(Rect box,string text,int size,Color color,bool bold=false,TextAnchor align=TextAnchor.MiddleLeft)
        {
            label.fontSize=size;
            label.alignment=align;
            label.fontStyle=bold?FontStyle.Bold:FontStyle.Normal;
            label.normal.textColor=label.hover.textColor=color;
            var content=new GUIContent(text);
            float width=label.CalcSize(content).x;
            if (width>box.width) label.fontSize=Mathf.Max(12,(int)(size*box.width/width));
            GUI.Label(box,content,label);
        }

        private static string Clock(int seconds) => (seconds/60)+":"+(seconds%60).ToString("00");

        private static string PhaseLabel(Phase stage)
        {
            switch (stage)
            {
                case Phase.VehicleSelect: return "Drivers are choosing cars";
                case Phase.Grid: return "On the grid";
                case Phase.Countdown: return "Lights out soon";
                case Phase.Racing: return "Racing";
                case Phase.Finishing: return "Finishing";
                case Phase.Results: return "Results";
                case Phase.Podium: return "Podium";
                case Phase.Lobby: return "Returning to the lobby";
                default: return "Loading the circuit";
            }
        }

        private static Color RankColor(int index, Status flags) =>
            index==0 ? Gold : (flags&Status.Ai)!=0 ? Violet : Mint;

        internal void Draw(Font font=null)
        {
            if (Event.current.type!=EventType.Repaint) return;
            if (label==null) label=new GUIStyle(GUI.skin.label) {
                font=font, richText=false, wordWrap=false, clipping=TextClipping.Clip, padding=new RectOffset() };
            float age=Time.realtimeSinceStartup-updated;
            bool stale=current!=null && age>3;
            if (current==null || current.Route.Length==0)
            {
                Fill(new Rect(64,152,1152,372),Panel,18);
                Text(new Rect(84,162,1112,42),"LIVE TIMING",22,Color.white,true,TextAnchor.MiddleCenter);
                Fill(new Rect(84,204,1112,1.5f),MenuPalette.Rule,0);
                string message=current==null ? "Connecting to the race" :
                    stale ? "Waiting for the server" : PhaseLabel(current.Stage);
                Text(new Rect(110,298,1060,66),message,22,Color.white,false,TextAnchor.MiddleCenter);
                Text(new Rect(110,372,1060,38),"The track map and standings appear when the cars are on track.",
                    19,Mist,false,TextAnchor.MiddleCenter);
                return;
            }
            if (!map || mapRace!=current.RaceId) BakeMap();
            var order=current.Order;
            Fill(new Rect(64,138,1152,54),Panel,18);
            Fill(new Rect(84,158,13,13),stale?Gold:Mint,7);
            Text(new Rect(109,141,430,48),current.Track,24,Color.white,true);
            string stage=stale?"Awaiting update":
                current.ByBestLap && current.Stage==Phase.Racing ? "Qualifying" : PhaseLabel(current.Stage);
            Text(new Rect(556,141,254,48),stage,19,stale?Gold:Mint,true);
            int lap=order.Length==0 ? 0 : order[0].Lap;
            string progress=current.TotalLaps>0 ? "Lap "+Mathf.Clamp(lap,1,current.TotalLaps)+" / "+current.TotalLaps :
                current.Duration>0 ? Clock(Math.Max(0,current.Duration-current.Elapsed))+" left" : "";
            Text(new Rect(820,141,195,48),progress,20,Color.white,true,TextAnchor.MiddleRight);
            Text(new Rect(1020,141,173,48),Clock(current.Elapsed),22,Color.white,true,TextAnchor.MiddleRight);

            Fill(new Rect(64,202,580,338),Panel,18);
            Fill(new Rect(660,202,556,338),Panel,18);
            int follow = Overview ? -1 : current.FollowIndex(target,0);
            Text(new Rect(84,206,230,40),follow < 0 ? "TRACK MAP" : "P"+(follow+1)+"  "+order[follow].Name,19,Color.white,true);
            Fill(new Rect(82,244,544,1.5f),MenuPalette.Rule,0);
            Fill(new Rect(678,244,520,1.5f),MenuPalette.Rule,0);
            Legend(327,"Leader",Gold);
            Legend(438,"Human",Mint);
            Legend(550,"AI",Violet);
            int hover=DrawOrder(order,follow);
            if (follow >= 0)
            {
                GUI.BeginGroup(new Rect(80,250,Width,Height));
                try
                {
                    const float zoom = 5;
                    var origin = new Vector2(Width*.5f,Height*.5f) - zoom*Position(order[follow],age);
                    GUI.DrawTexture(new Rect(origin.x,origin.y,Width*zoom,Height*zoom),map);
                    for (int i=order.Length-1;i>=0;i--)
                        if (i!=follow) DrawCar(i,origin,zoom,age,false);
                    DrawCar(follow,origin,zoom,age,true);
                }
                finally { GUI.EndGroup(); }
                return;
            }
            GUI.DrawTexture(new Rect(80,250,Width,Height),map);
            for (int i=order.Length-1;i>=0;i--)
                if (i!=hover) DrawMarker(i,age,false);
            if (hover>=0) DrawMarker(hover,age,true);
        }

        private void Legend(float x,string name,Color color)
        {
            Fill(new Rect(x,220,12,12),color,6);
            Text(new Rect(x+20,208,77,35),name,16,Mist);
        }

        private int DrawOrder(RaceWatchFrame.Driver[] order,int follow)
        {
            bool split=order.Length>12;
            int hover=-1;
            Text(new Rect(678,206,285,39),"RUNNING ORDER",19,Color.white,true);
            Text(new Rect(964,206,233,39),current.ByBestLap?"BEST LAP":"LAST LAP",16,Mist,true,TextAnchor.MiddleRight);
            if (order.Length==0)
                Text(new Rect(678,320,510,40),"Waiting for the first timing update",18,Mist,false,TextAnchor.MiddleCenter);
            for(int i=0;i<order.Length;i++)
            {
                var d=order[i];
                int x=i>=12?946:678, y=246+i%12*24, width=split?250:520;
                var rect=new Rect(x,y,width,24);
                if (rect.Contains(Event.current.mousePosition)) hover=i;
                if (i==follow) Fill(rect,new Color(.26f,.25f,.43f),5);
                if (hover==i) Fill(rect,MenuPalette.Paper,5);
                var color=hover==i ? MenuPalette.Ink : RankColor(i,d.Flags);
                Text(new Rect(x+3,y,25,24),(i+1).ToString(),16,color,true,TextAnchor.MiddleCenter);
                Text(new Rect(x+33,y,width-118,24),d.Name,16,hover==i ? MenuPalette.Ink : Color.white,i==0);
                string time=(d.Flags&Status.Finished)!=0 ? "FIN" : (d.Flags&Status.Pit)!=0 ? "PIT" :
                    d.LapMs>0 ? Clock(d.LapMs/1000)+"."+(d.LapMs%1000).ToString("000") : "—";
                Text(new Rect(x+width-83,y,78,24),time,15,hover==i ? MenuPalette.Ink : Mist,false,TextAnchor.MiddleRight);
            }
            return hover;
        }

        private void DrawCar(int index,Vector2 origin,float zoom,float age,bool selected)
        {
            var d=current.Order[index];
            if ((d.Flags&Status.OnMap)==0 || d.Car==0) return;
            Vector2 p=origin+zoom*Position(d,age);
            if (p.x < -20 || p.x > Width+20 || p.y < -20 || p.y > Height+20) return;
            var matrix=GUI.matrix;
            headings.TryGetValue(d.Car,out float angle);
            GUIUtility.RotateAroundPivot(angle,p);
            Fill(new Rect(p.x-15,p.y-9,30,18),selected?Color.white:Panel,5);
            Fill(new Rect(p.x-13,p.y-7,26,14),RankColor(index,d.Flags),4);
            Fill(new Rect(p.x-6,p.y-5,13,10),Panel,3);
            Fill(new Rect(p.x+10,p.y-5,2,10),Color.white);
            GUI.matrix=matrix;
            Fill(new Rect(p.x-14,p.y-36,28,20),Panel,6);
            Text(new Rect(p.x-14,p.y-36,28,20),(index+1).ToString(),14,Color.white,true,TextAnchor.MiddleCenter);
        }

        private Vector2 Position(RaceWatchFrame.Driver d,float age)
        {
            Vector2 p=Pixel(d.Position);
            if (previous!=null && d.Car!=0 && age<blendSeconds)
                foreach(var old in previous.Order)
                    if (old.Car==d.Car && (old.Flags&Status.OnMap)!=0)
                    {
                        var from=Pixel(old.Position);
                        if ((from-p).sqrMagnitude<2500) p=Vector2.Lerp(from,p,age/blendSeconds);
                        break;
                    }
            return p;
        }

        private void DrawMarker(int index,float age,bool highlight)
        {
            var d=current.Order[index];
            if ((d.Flags&Status.OnMap)==0) return;
            var p=Position(d,age);
            int radius=highlight?16:index==0?13:10;
            float x=Mathf.Clamp(p.x,radius,Width-radius)+80, y=Mathf.Clamp(p.y,radius,Height-radius)+250;
            var box=new Rect(x-radius,y-radius,radius*2,radius*2);
            Fill(new Rect(box.x-2,box.y-2,box.width+4,box.height+4),highlight?Color.white:Panel,radius+2);
            Fill(box,RankColor(index,d.Flags),radius);
            Text(box,(index+1).ToString(),highlight?17:13,Panel,true,TextAnchor.MiddleCenter);
        }
    }
}
