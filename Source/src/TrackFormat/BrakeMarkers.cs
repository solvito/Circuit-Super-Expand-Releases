using System;
using System.Collections.Generic;
using System.Linq;

namespace CircuitSuperExpand.TrackFormat
{
    [Serializable] public sealed class BrakeMarker
    {
        public string id, style, barrierId;
        public int distanceMetres, targetTurn;
        // Metres along the exported closed centreline. Target is turn-in, not apex.
        public float progress, targetProgress;
        // Attachment on the host block's top, in track-local coordinates.
        public Point3 position;
    }

    public static class BrakeMarkerRules
    {
        public static readonly string[] Styles = { "classic-gp", "red-frame", "yellow-race" };
        public static readonly int[] Distances = { 25, 50, 75, 100 };
        public static readonly int[] SupportedDistances = { 25, 50, 75, 100, 150, 200 };
        public const float SweepRadius = 3.15f;
        public static bool HasMarkers(TrackData data)
        { return data != null && data.features != null && data.features.brakeMarkers != null && data.features.brakeMarkers.Length > 0; }
        public static bool HasShortMarkers(TrackData data)
        { return HasMarkers(data) && data.features.brakeMarkers.Any(m => m != null && (m.distanceMetres == 25 || m.distanceMetres == 75)); }
        public static bool HasCompactMarkers(TrackData data)
        { return HasMarkers(data) && data.features.brakeMarkers.Any(m => m != null && IsCompactStyle(m.style)); }
        public static bool IsCompactStyle(string style)
        { return style != null && style.EndsWith("-compact",StringComparison.Ordinal) && Array.IndexOf(Styles,style.Substring(0,style.Length-8)) >= 0; }
        public static string BaseStyle(string style)
        { return IsCompactStyle(style) ? style.Substring(0,style.Length-8) : style; }
        public static bool KnownStyle(string style) { return Array.IndexOf(Styles,BaseStyle(style)) >= 0; }
        public static float VisualScale(string style) { return IsCompactStyle(style) ? .75f : 1f; }

        public static float Wrap(float value, float length) { return (value % length + length) % length; }
        public static bool StraightApproach(TrackData data, float progress, int distance)
        {
            float localDeviation, localAngle, approachDeviation, approachAngle;
            Straightness(data, progress-5, 10, out localDeviation, out localAngle);
            Straightness(data, progress, distance, out approachDeviation, out approachAngle);
            return localDeviation <= .08f && localAngle <= 2 && approachDeviation <= .5f && approachAngle <= 7.6f;
        }
        private static void Straightness(TrackData data,float start,float length,out float deviation,out float angle)
        {
            int count=Math.Max(1,(int)Math.Ceiling(length/2));var points=new Point3[count+1];Point3 unused;
            for(int i=0;i<=count;i++)points[i]=At(data,start+length*i/count,out unused);
            float dx=points[count].x-points[0].x,dz=points[count].z-points[0].z;
            double chord=Math.Sqrt(dx*dx+dz*dz);deviation=0;angle=0;
            if(chord<.0001){deviation=float.MaxValue;angle=180;return;}
            for(int i=0;i<=count;i++) {
                float px=points[i].x-points[0].x,pz=points[i].z-points[0].z;
                double t=Math.Max(0,Math.Min(1,(px*dx+pz*dz)/(chord*chord)));
                deviation=Math.Max(deviation,(float)Math.Sqrt(Math.Pow(px-t*dx,2)+Math.Pow(pz-t*dz,2)));
                if(i==0)continue;float sx=points[i].x-points[i-1].x,sz=points[i].z-points[i-1].z;
                if(sx*sx+sz*sz<.000001)continue;
                angle=Math.Max(angle,(float)(Math.Abs(Math.Atan2(sx*dz-sz*dx,sx*dx+sz*dz))*180/Math.PI));
            }
        }
        public static Point3 At(TrackData data, float distance, out Point3 tangent)
        {
            float length = RaceFeatureRules.Length(data.centreline, true);
            distance = Wrap(distance, length);
            for (int i = 0; i < data.centreline.Length; i++)
            {
                var a = data.centreline[i]; var b = data.centreline[(i + 1) % data.centreline.Length];
                float n = RaceFeatureRules.Distance(a, b);
                if (distance <= n || i == data.centreline.Length - 1)
                {
                    tangent = new Point3((b.x - a.x) / n, 0, (b.z - a.z) / n);
                    return new Point3(a.x + tangent.x * distance, 0, a.z + tangent.z * distance);
                }
                distance -= n;
            }
            throw new InvalidOperationException("Missing brake marker route.");
        }

        public static void Validate(TrackData data, List<string> errors)
        {
            if (!HasMarkers(data)) return;
            var markers = data.features.brakeMarkers;
            if (markers.Length > 128) { errors.Add("At most 128 brake markers are supported."); return; }
            if (data.centreline == null || data.centreline.Length < 4) return;
            float length = RaceFeatureRules.Length(data.centreline, true);
            if (!PackageRules.Finite(length) || length <= 0) return;
            var ids = new HashSet<string>();
            if (errors.Count != 0) return;
            RoadRibbonMesh road, pitRoad = null;
            var pit = data.raceFeatures == null ? null : data.raceFeatures.pitLane;
            try {
                road = RoadRibbonBuilder.Build(data);
                if (pit != null && pit.enabled) {
                    if (pit.points == null || pit.points.Length < 4 || pit.points.Any(p => !FeatureRules.Point(p)))
                    { errors.Add("Brake marker clearance requires a valid pit route."); return; }
                    pitRoad = PitRoadBuilder.BuildSurface(pit, data);
                }
            } catch (ArgumentException e) { errors.Add("Brake marker route geometry is invalid: " + e.Message); return; }
            foreach (var m in markers)
            {
                if (m == null || string.IsNullOrWhiteSpace(m.id) || m.id.Length > 64 || !ids.Add(m.id))
                { errors.Add("Brake markers require unique IDs."); continue; }
                if (!KnownStyle(m.style) || Array.IndexOf(SupportedDistances, m.distanceMetres) < 0 || m.targetTurn < 1 || m.targetTurn > 99)
                    errors.Add("Invalid brake marker style/distance/turn: " + m.id);
                if (!PackageRules.Finite(m.progress) || !PackageRules.Finite(m.targetProgress) || m.progress < 0 || m.progress >= length || m.targetProgress < 0 || m.targetProgress >= length)
                { errors.Add("Brake marker progress must lie on the closed route: " + m.id); continue; }
                if (Math.Abs(Wrap(m.targetProgress - m.progress, length) - m.distanceMetres) > .025f)
                    errors.Add("Brake marker distance differs from the along-route distance to turn-in: " + m.id);
                if (HasShortMarkers(data) && !StraightApproach(data,m.progress,m.distanceMetres))
                    errors.Add("Short brake markers require a straight station and clear straight approach: " + m.id);
                var host = (data.features.objects ?? new PrimitivePlacement[0]).FirstOrDefault(o => o != null && o.id == m.barrierId && o.kind == "barrier");
                if (host == null) { errors.Add("Brake marker must attach to an existing barrier: " + m.id); continue; }
                if (host.size.x < .25f || host.size.x > 2.5f) errors.Add("Brake marker clamps support block widths of 0.25–2.5 m: " + m.id);
                if (!FeatureRules.Point(m.position) || Math.Abs(m.position.y - host.position.y - host.size.y / 2) > .025f || !Inside(BarrierGeometry.Footprint(host), m.position))
                    errors.Add("Brake marker attachment must sit on its host block: " + m.id);
                Point3 tangent; var p = At(data, m.progress, out tangent);
                if (Math.Abs((m.position.x - p.x) * tangent.x + (m.position.z - p.z) * tangent.z) > .04f)
                    errors.Add("Brake marker must align with its measured route station: " + m.id);
                if (IsCompactStyle(m.style))
                {
                    Point3 ignored;var before=At(data,m.targetProgress-8,out ignored);var turn=At(data,m.targetProgress,out ignored);var after=At(data,m.targetProgress+18,out ignored);
                    double bend=(turn.x-before.x)*(after.z-turn.z)-(turn.z-before.z)*(after.x-turn.x);
                    double side=(m.position.x-p.x)*tangent.z-(m.position.z-p.z)*tangent.x;
                    if (Math.Abs(bend)<.01 || side*bend<=0) errors.Add("Compact brake marker must be on the outside wall of its target turn: "+m.id);
                }
                // Conservative full rotation envelope. Signs never add solid colliders.
                if (RaceFeatureRules.OverlapsRoad(road, m.position, SweepRadius * 2, SweepRadius * 2, 0))
                    errors.Add("Brake marker camera-facing envelope overlaps the road: " + m.id);
                if (pitRoad != null && RaceFeatureRules.OverlapsRoad(pitRoad, m.position, SweepRadius * 2, SweepRadius * 2, 0))
                    errors.Add("Brake marker camera-facing envelope overlaps the pit road: " + m.id);
                if (data.features.groundBounds != null && !data.features.groundBounds.Contains(m.position, SweepRadius))
                    errors.Add("Brake marker leaves the authored ground: " + m.id);
            }
        }
        private static bool Inside(Point3[] polygon, Point3 p)
        {
            for (int i = 0; i < polygon.Length; i++)
            {
                var a = polygon[i]; var b = polygon[(i + 1) % polygon.Length];
                if ((b.x - a.x) * (p.z - a.z) - (b.z - a.z) * (p.x - a.x) < -.025f) return false;
            }
            return true;
        }
    }

    // Original solid, untextured meshes. All styles share five painted materials;
    // numbers are geometry, with no font, bitmap, asset-bundle or texture dependency.
    public sealed class BrakeMarkerMesh
    {
        public Point3[] vertices;
        public int[][] triangles;
    }
    public static class BrakeMarkerMeshBuilder
    {
        public static readonly Point3[] Palette = { new Point3(.055f,.065f,.078f), new Point3(.94f,.925f,.875f),
            new Point3(.88f,.025f,.018f), new Point3(1,.74f,.015f), new Point3(.28f,.30f,.33f) };
        private sealed class Builder
        {
            internal readonly List<Point3> vertices = new List<Point3>();
            internal readonly List<int>[] triangles = Enumerable.Range(0, 5).Select(i => new List<int>()).ToArray();
            internal void Quad(Point3 a, Point3 b, Point3 c, Point3 d, int color)
            { int n = vertices.Count; vertices.AddRange(new[] { a,b,c,d }); triangles[color].AddRange(new[] { n,n+1,n+2,n,n+2,n+3 }); }
            internal void Rect(float x, float y, float w, float h, float z, int color, float slant=0)
            { Quad(P(x+slant*y,y,z),P(x+w+slant*y,y,z),P(x+w+slant*(y+h),y+h,z),P(x+slant*(y+h),y+h,z),color); }
            internal void Box(float x,float y,float z,float w,float h,float d,int color)
            {
                var a=P(x-w/2,y-h/2,z-d/2);var b=P(x+w/2,y+h/2,z+d/2);
                Quad(P(a.x,a.y,b.z),P(b.x,a.y,b.z),b,P(a.x,b.y,b.z),color);
                Quad(P(b.x,a.y,a.z),P(a.x,a.y,a.z),P(a.x,b.y,a.z),P(b.x,b.y,a.z),color);
                Quad(P(a.x,a.y,a.z),P(a.x,a.y,b.z),P(a.x,b.y,b.z),P(a.x,b.y,a.z),color);
                Quad(P(b.x,a.y,b.z),P(b.x,a.y,a.z),P(b.x,b.y,a.z),b,color);
                Quad(P(a.x,b.y,b.z),b,P(b.x,b.y,a.z),P(a.x,b.y,a.z),color);
                Quad(P(a.x,a.y,a.z),P(b.x,a.y,a.z),P(b.x,a.y,b.z),P(a.x,a.y,b.z),color);
            }
            internal void Polygon(Point3[] points,int color)
            {
                var remaining=Enumerable.Range(0,points.Length).ToList();float area=0;
                for(int i=0;i<points.Length;i++){var a=points[i];var b=points[(i+1)%points.Length];area+=a.x*b.y-a.y*b.x;}
                if(area<0)remaining.Reverse();
                while(remaining.Count>2) {
                    bool found=false;
                    for(int i=0;i<remaining.Count;i++) {
                        int ai=remaining[(i+remaining.Count-1)%remaining.Count],bi=remaining[i],ci=remaining[(i+1)%remaining.Count];
                        var a=points[ai];var b=points[bi];var c=points[ci];
                        if(Cross(a,b,c)<=.0000001f)continue;
                        bool contains=false;
                        foreach(int j in remaining)if(j!=ai&&j!=bi&&j!=ci&&Cross(a,b,points[j])>=-.0000001f&&Cross(b,c,points[j])>=-.0000001f&&Cross(c,a,points[j])>=-.0000001f){contains=true;break;}
                        if(contains)continue;
                        int n=vertices.Count;vertices.AddRange(new[]{a,b,c});triangles[color].AddRange(new[]{n,n+1,n+2});remaining.RemoveAt(i);found=true;break;
                    }
                    if(!found)throw new InvalidOperationException("Invalid brake marker glyph outline.");
                }
            }
            private static float Cross(Point3 a,Point3 b,Point3 c){return(b.x-a.x)*(c.y-a.y)-(b.y-a.y)*(c.x-a.x);}
            internal void Plate(float w,float h,float cut,float y,float z,float depth,int color)
            {
                var outline = new[] { P(-w/2+cut,y,z),P(w/2-cut,y,z),P(w/2,y+cut,z),P(w/2,y+h-cut,z),
                    P(w/2-cut,y+h,z),P(-w/2+cut,y+h,z),P(-w/2,y+h-cut,z),P(-w/2,y+cut,z) };
                for(int i=1;i<7;i++) {
                    int n=vertices.Count;vertices.AddRange(new[]{outline[0],outline[i],outline[i+1]});triangles[color].AddRange(new[]{n,n+1,n+2});
                }
                if(depth<=0)return;
                for(int i=0;i<8;i++) {
                    var a=outline[i];var b=outline[(i+1)%8];Quad(b,a,P(a.x,a.y,z-depth),P(b.x,b.y,z-depth),color);
                }
                for(int i=1;i<7;i++) {
                    int n=vertices.Count;vertices.AddRange(new[]{P(outline[0].x,outline[0].y,z-depth),P(outline[i+1].x,outline[i+1].y,z-depth),P(outline[i].x,outline[i].y,z-depth)});triangles[color].AddRange(new[]{n,n+1,n+2});
                }
            }
            internal BrakeMarkerMesh Finish() { return new BrakeMarkerMesh { vertices=vertices.ToArray(),triangles=triangles.Select(t=>t.ToArray()).ToArray() }; }
        }
        private static Point3 P(float x,float y,float z) { return new Point3(x,y,z); }
        private static readonly string[] Glyphs = {
            "01110/11011/11011/11011/11011/11011/01110", "00110/01110/00110/00110/00110/00110/01111",
            "01110/11011/00011/00110/01100/11000/11111", "11110/00011/00011/01110/00011/00011/11110",
            "00011/00111/01111/11011/11111/00011/00011", "11111/11000/11000/11110/00011/11011/01110",
            "01110/11000/11000/11110/11011/11011/01110", "11111/00011/00110/00110/01100/01100/01100",
            "01110/11011/11011/01110/11011/11011/01110", "01110/11011/11011/01111/00011/00011/01110" };
        private static readonly Dictionary<char,float[]> Outlines=new Dictionary<char,float[]> {
            {'1',new float[]{1.2f,0,4.8f,0,4.8f,1.2f,3.9f,1.2f,3.9f,7,2.5f,7,.8f,5.8f,.8f,4.3f,2.3f,5.3f,2.3f,1.2f,1.2f,1.2f}},
            {'2',new float[]{0,0,5,0,5,1.4f,1.7f,1.4f,1.7f,2.1f,4.3f,3.8f,5,4.7f,5,6.2f,4.2f,7,.8f,7,0,6.2f,0,5.2f,1.5f,5.2f,1.5f,5.7f,1.9f,6,3.1f,6,3.5f,5.7f,3.5f,4.9f,.6f,2.9f,0,2.1f}},
            {'5',new float[]{.8f,0,4.2f,0,5,.8f,5,3.4f,4.2f,4.2f,1.6f,4.2f,1.6f,5.6f,4.8f,5.6f,4.8f,7,.1f,7,.1f,2.8f,3.2f,2.8f,3.5f,2.5f,3.5f,1.6f,3.2f,1.3f,1.8f,1.3f,1.5f,1.6f,1.5f,2,0,2,0,.8f}},
            {'7',new float[]{1.3f,0,2.9f,0,5,5.6f,5,7,0,7,0,5.6f,3.35f,5.6f}}
        };
        private static void Outline(Builder b,float[] xy,float x,float y,float cell,float z,int color,float slant)
        {
            var points=new Point3[xy.Length/2];
            for(int i=0;i<points.Length;i++){float py=y+xy[i*2+1]*cell;points[i]=P(x+xy[i*2]*cell+slant*py,py,z);}
            b.Polygon(points,color);
        }
        private static void Text(Builder b,string text,float x,float y,float height,float z,int color,float slant=0)
        {
            float cell=height/7,advance=cell*6;
            foreach(char c in text) {
                if(c=='0') {
                    float[] outer={.8f,0,4.2f,0,5,.8f,5,6.2f,4.2f,7,.8f,7,0,6.2f,0,.8f};
                    float[] inner={1.8f,1.25f,3.2f,1.25f,3.45f,1.5f,3.45f,5.5f,3.2f,5.75f,1.8f,5.75f,1.55f,5.5f,1.55f,1.5f};
                    for(int i=0;i<8;i++) {
                        int j=(i+1)%8;float ay=y+outer[i*2+1]*cell,by=y+outer[j*2+1]*cell,cy=y+inner[j*2+1]*cell,dy=y+inner[i*2+1]*cell;
                        b.Quad(P(x+outer[i*2]*cell+slant*ay,ay,z),P(x+outer[j*2]*cell+slant*by,by,z),P(x+inner[j*2]*cell+slant*cy,cy,z),P(x+inner[i*2]*cell+slant*dy,dy,z),color);
                    }
                    x+=advance;continue;
                }
                float[] outline;
                if(Outlines.TryGetValue(c,out outline)){Outline(b,outline,x,y,cell,z,color,slant);x+=advance;continue;}
                if(c=='T') {b.Rect(x,y+5.6f*cell,5*cell,1.4f*cell,z,color,slant);b.Rect(x+1.8f*cell,y,1.4f*cell,5.6f*cell,z,color,slant);x+=advance;continue;}
                if(c=='4') {
                    b.Rect(x+3.4f*cell,y,1.4f*cell,7*cell,z,color,slant);b.Rect(x,y+2.4f*cell,5*cell,1.4f*cell,z,color,slant);
                    Outline(b,new float[]{0,3.8f,1.55f,3.8f,3.4f,7,2,7},x,y,cell,z,color,slant);x+=advance;continue;
                }
                string glyph=c>='0'&&c<='9'?Glyphs[c-'0']:c=='T'?"11111/00100/00100/00100/00100/00100/00100":"00000/00000/11010/11111/10101/10101/10101";
                var rows=glyph.Split('/');
                for(int row=0;row<7;row++)for(int col=0;col<5;) {
                    if(rows[row][col]=='0'){col++;continue;}int start=col;while(col<5&&rows[row][col]=='1')col++;
                    b.Rect(x+start*cell,y+(6-row)*cell,(col-start)*cell,cell,z,color,slant);
                }
                x+=advance;
            }
        }
        public static BrakeMarkerMesh Board(string style,int distance,int turn=0)
        {
            if(!BrakeMarkerRules.KnownStyle(style)||Array.IndexOf(BrakeMarkerRules.SupportedDistances,distance)<0)throw new ArgumentException("Unknown brake marker asset.");
            style=BrakeMarkerRules.BaseStyle(style);
            var b=new Builder();bool red=style=="red-frame",yellow=style=="yellow-race";
            b.Plate(3.7f,2.3f,red?.20f:.13f,.12f,.08f,.22f,red?2:0);
            b.Plate(red?3.26f:3.50f,red?1.90f:2.10f,.10f,red?.32f:.22f,.12f,0,yellow?3:1);
            if(style=="classic-gp")b.Rect(-1.65f,2.10f,3.3f,.19f,.15f,2);
            if(yellow) {
                b.Quad(P(-1.60f,.31f,.16f),P(-1.48f,.31f,.16f),P(-1.63f,.54f,.16f),P(-1.75f,.54f,.16f),0);
                b.Quad(P(1.47f,.31f,.16f),P(1.59f,.31f,.16f),P(1.74f,.54f,.16f),P(1.62f,.54f,.16f),0);
            }
            string number=distance.ToString(System.Globalization.CultureInfo.InvariantCulture);float height=1.26f;
            float width=(number.Length*6-1)*height/7;
            Text(b,number,-width/2-.055f,.61f,height,.18f,0,.045f);
            Text(b,"m",1.31f,.40f,.27f,.18f,0);
            if(turn>0)Text(b,"T"+turn,-.37f-(turn>=10?.13f:0),.32f,.23f,.18f,0);
            // Readable front is local -Z, as with Unity's standard quad.
            var result=b.Finish();
            for(int i=0;i<result.vertices.Length;i++){var p=result.vertices[i];p.z=-p.z;result.vertices[i]=p;}
            foreach(var t in result.triangles)for(int i=0;i<t.Length;i+=3){int swap=t[i+1];t[i+1]=t[i+2];t[i+2]=swap;}
            return result;
        }
        public static BrakeMarkerMesh Mount(float wallWidth,string style,float scale=1)
        {
            if(!PackageRules.Finite(scale)||scale<=0||scale>1)throw new ArgumentException("Invalid marker scale.");
            var b=new Builder();float width=Math.Max(.1f,wallWidth);style=BrakeMarkerRules.BaseStyle(style);
            b.Box(0,.075f*scale,0,width+.18f*scale,.15f*scale,1.52f*scale,4);
            b.Box(-width/2-.055f*scale,-.23f*scale,0,.11f*scale,.60f*scale,1.52f*scale,4);
            b.Box(width/2+.055f*scale,-.23f*scale,0,.11f*scale,.60f*scale,1.52f*scale,4);
            b.Box(0,.32f*scale,0,.30f*scale,.45f*scale,.32f*scale,style=="red-frame"?2:0);
            b.Box(0,.55f*scale,0,.54f*scale,.18f*scale,.48f*scale,0);
            return b.Finish();
        }
    }
}
