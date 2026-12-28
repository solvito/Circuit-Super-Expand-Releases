using System;
using System.Collections.Generic;
using CircuitSuperExpand.TrackFormat;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // All coordinates are track-local. Reuse the field's opaque draw, lifetime and
    // lighting. Do not attach components, touch the apron or consume Unity's RNG.
    internal sealed class MiddleDistance
    {
        private enum Place { BuenosAires, Hockenheim, Eifel, Phillip, Zandvoort, Watkins,
            Interlagos, Astra, Barcelona, Faenza, Hungary, Wisconsin, Indy, Monza, Silverstone }

        private readonly Place site;
        private readonly System.Random random;
        private readonly Vector3 centre;
        private readonly float radius;
        private readonly List<Vector3> vertices = new List<Vector3>(16000);
        private readonly List<Vector2> uv = new List<Vector2>(16000);
        private readonly List<int> triangles = new List<int>(36000);

        // The convex envelope includes the road edges, all recovery loops, barriers
        // and the pit lane. The apron is often much larger, particularly at Astra.
        // A shared bit on all three vertices proves that the entire face lies on
        // the exterior side of one separating plane, including across concavities.
        private readonly Vector3[] axes = new Vector3[32];
        private readonly float[] support = new float[32];
        private readonly List<uint> outside = new List<uint>(16000);
        private static readonly Vector3 Up = Vector3.up;

        private enum Tint { Soil, Field, Straw, Leaf, Bush, Dark, Pine, Trunk, Stone, Trail, Flower, Accent }
        private readonly int[] palette;
        private readonly float rise, trees;
        private readonly bool autumn, dry;

        private static Vector3 Direction(float a) => new Vector3(Mathf.Cos(a), 0, Mathf.Sin(a));
        private static Vector3 Across(Vector3 d) => new Vector3(-d.z, 0, d.x);
        private float Range(float a, float b) => a + (float)random.NextDouble() * (b - a);
        private bool Chance(float p) => random.NextDouble() < p;

        internal MiddleDistance(string id, TrackData data, Vector3 centre, float radius)
        {
            this.centre = centre;
            this.radius = radius;
            switch (id)
            {
                case "cse.buenos-aires": site = Place.BuenosAires; break;
                case "cse.hockenheim": site = Place.Hockenheim; break;
                case "cse.nurburgring-gp": site = Place.Eifel; break;
                case "cse.phillip-island": site = Place.Phillip; break;
                case "cse.zandvoort": site = Place.Zandvoort; break;
                case "cse.watkins-glen": site = Place.Watkins; break;
                case "cse.interlagos": site = Place.Interlagos; break;
                case "cse.astra-circuit": site = Place.Astra; break;
                case "cse.barcelona": site = Place.Barcelona; break;
                case "cse.jmg-faenza": site = Place.Faenza; break;
                case "cse.hungaroring": site = Place.Hungary; break;
                case "cse.road-america": site = Place.Wisconsin; break;
                case "cse.indianapolis-road": site = Place.Indy; break;
                case "cse.monza-2":
                case "cse.track.20b4c410cb60": site = Place.Monza; break;
                case "cse.silverstone": site = Place.Silverstone; break;
                default: throw new ArgumentException("Missing landscape profile for " + id);
            }
            random = new System.Random(5303 + 37 * (int)site);
            autumn = site == Place.BuenosAires || site == Place.Hockenheim || site == Place.Eifel;
            dry = site == Place.Barcelona || site == Place.Faenza || site == Place.Phillip;
            // Two shades per swatch run vertically. Top faces catch the live sun;
            // foliage bases stay dark even with realtime shadow casting disabled.
            if (autumn)
                palette = new[] { 0x85512F,0xA56331,0xC18C49,0xB45826,0x853F27,0x56302A,
                    0x465036,0x593831,0x756363,0xBF8145,0xF0AC47,0x96332A };
            else if (dry)
                palette = new[] { 0xC49559,0xBE8A45,0xD6AB60,0x909556,0x777846,0x605431,
                    0x485437,0x6D4932,0x715849,0xE5BC77,0xFFCF53,0xBD723D };
            else
                palette = new[] { 0x6D8A31,0x849F3D,0xBDAB53,0x649C3B,0x436F2C,0x315730,
                    0x294D3C,0x694636,0x827961,0xC5AC75,0xD6921F,0x7F9C35 };
            rise = 1.1f;
            trees = .46f;
            switch (site)
            {
                case Place.BuenosAires: rise = .52f; trees = .53f; break;
                case Place.Hockenheim: trees = .73f; break;
                case Place.Eifel: rise = 2.45f; trees = .74f; break;
                case Place.Phillip: rise = 1.25f; trees = 0; palette[(int)Tint.Stone] = 0x544948; break;
                case Place.Zandvoort: rise = 1.85f; trees = 0; palette[(int)Tint.Straw] = 0xD5BC80; break;
                case Place.Watkins: rise = 1.6f; trees = .76f; break;
                case Place.Interlagos: trees = .6f; palette[(int)Tint.Bush] = 0x327237; break;
                case Place.Astra: trees = .59f; palette[(int)Tint.Accent] = 0xDC7235; break;
                case Place.Barcelona: trees = .2f; palette[(int)Tint.Bush] = 0x8B8B57; break;
                case Place.Faenza: trees = .12f; break;
                case Place.Hungary: rise = 1.25f; trees = .29f; break;
                case Place.Wisconsin: trees = .57f; break;
                case Place.Indy: rise = .28f; trees = .39f; palette[(int)Tint.Trail] = 0xB4AC98; break;
                // Monza 2 uses native tree models exclusively, including the edge of the park.
                case Place.Monza: trees = id == "cse.monza-2" ? 0 : .72f; break;
                case Place.Silverstone: rise = .32f; trees = .09f; break;
            }
            var pit = data.raceFeatures?.pitLane;
            for (int k = 0; k < axes.Length; k++)
            {
                Vector3 n = axes[k] = Direction(2 * Mathf.PI * k / axes.Length);
                float edge = Vector3.Dot(centre, n);
                foreach (var p in data.centreline)
                    edge = Mathf.Max(edge, n.x*p.x + n.z*p.z + data.roadWidth*.5f);
                if (pit != null && pit.enabled)
                    foreach (var p in pit.points)
                        edge = Mathf.Max(edge, n.x*p.x + n.z*p.z + pit.width*.5f);
                if (data.features?.recoveryLoops != null)
                    foreach (var loop in data.features.recoveryLoops)
                        foreach (var p in loop.points) edge = Mathf.Max(edge, n.x*p.x + n.z*p.z);
                if (data.features?.objects != null)
                    foreach (var obj in data.features.objects)
                        if (obj.kind == "barrier")
                            edge = Mathf.Max(edge, n.x*obj.position.x + n.z*obj.position.z);
                // Keep the exterior banks beyond Monza 2's historic oval and courtyards.
                if (id == "cse.monza-2") edge += 64f;
                support[k] = edge - Vector3.Dot(centre, n);
            }
        }

        // Exit distance of a ray through the padded convex envelope.
        private float Edge(Vector3 d, float padding)
        {
            float distance = radius;
            for (int k = 0; k < axes.Length; k++)
            {
                float along = Vector3.Dot(d, axes[k]);
                if (along > 0) distance = Mathf.Min(distance, (support[k] + padding) / along);
            }
            return distance;
        }

        private int Vertex(Vector3 p, Tint tint, float shade)
        {
            int i = vertices.Count;
            vertices.Add(p);
            uv.Add(Swatch(tint,shade));
            uint mask = 0;
            Vector3 r = p - centre;
            if (r.sqrMagnitude < (radius - 2)*(radius - 2))
                for (int k = 0; k < axes.Length; k++)
                    if (Vector3.Dot(r, axes[k]) > support[k] + 9f) mask |= 1u << k;
            outside.Add(mask);
            return i;
        }

        private void Face(int a, int b, int c)
        {
            if ((outside[a] & outside[b] & outside[c]) == 0) return;
            triangles.Add(a); triangles.Add(b); triangles.Add(c);
        }

        private void Strip(int a, int b, int nextA, int nextB)
        {
            Face(a, b, nextA);
            Face(nextA, b, nextB);
        }

        // An uneven fan makes a bank, a patch of leaf litter or a bush.
        private void Mound(Vector3 p, Vector3 axis, float w, float depth, float height, Tint tint, float light = 1)
        {
            Vector3 side = Across(axis);
            int top = Vertex(p + Up*height + axis*(w*Range(-.22f,.22f)), tint, light);
            for (int j = 0; j < 7; j++)
            {
                var v = Direction(j*(2*Mathf.PI/7));
                Vertex(p + (axis*(v.x*w) + side*(v.z*depth))*Range(.8f,1.16f), tint, Range(.05f,.44f)*light);
            }
            for (int j = 0; j < 7; j++) Face(top, top+1+(j+1)%7, top+1+j);
        }

        // Tiny opaque atlas. The bottom quarter holds the terrain swatches,
        // the rest holds clumps of foliage. Keep a gutter for the mip chain.
        internal const int AtlasSize = 256;
        private static Vector2 Swatch(Tint tint, float shade) =>
            new Vector2(((int)tint+.5f)/12, .03f+.185f*Mathf.Clamp01(shade));

        private static Color32 Shade(Color32 c, float light)
        {
            return new Color32((byte)Mathf.Min(255,c.r*light), (byte)Mathf.Min(255,c.g*light),
                (byte)Mathf.Min(255,c.b*light+Mathf.Max(0,1-light)*9),255);
        }

        private void Paint(Texture2D atlas)
        {
            var pixels = new Color32[AtlasSize*AtlasSize];
            var rng = new System.Random(572);
            for (int i = 0; i < palette.Length; i++)
            {
                int hex = palette[i];
                Color32 c = new Color32((byte)(hex>>16),(byte)(hex>>8),(byte)hex,255);
                for (int y=0;y<64;y++)
                    for (int x=i*256/12;x<(i+1)*256/12;x++)
                        pixels[y*256+x] = Shade(c,.54f+y*.0076f);

                int start = (1+i/4)*64*256+(i%4)*64;
                if (i==(int)Tint.Soil)
                {
                    for (int y=0;y<64;y++)
                        for (int x=0;x<64;x++)
                        {
                            float patch=Mathf.PerlinNoise(.15f*x,.15f*y);
                            float fine=Mathf.PerlinNoise(.71f*x,.71f*y);
                            pixels[start+y*256+x]=Shade(c,.64f+.30f*patch+.12f*fine);
                        }
                    continue;
                }
                // Overlapping patches of sunlit leaf tips over a darker base.
                // Vary hue as well as value so the shrubs read at road height.
                bool flower = i==(int)Tint.Flower;
                bool needles = i==(int)Tint.Pine;
                for (int y=0;y<64;y++)
                    for (int x=0;x<64;x++)
                        pixels[start+y*256+x]=Shade(flower ? new Color32(75,93,36,255) : c,.34f+.006f*y);
                for (int j=0;j<440;j++)
                {
                    int y=(j*64)/440, x=rng.Next(64);
                    int w=flower ? rng.Next(1,3) : rng.Next(2,6);
                    int h=flower ? w : needles ? 2 : rng.Next(3,9);
                    float light = .35f + .0095f*y + (float)rng.NextDouble()*.34f;
                    if (flower) light=.56f+(float)rng.NextDouble()*.39f;
                    var low = Shade(c,light*.81f);
                    var body = Shade(c,light);
                    var tip = Shade(c,light*1.19f);
                    for(int v=-h;v<=h;v++)
                    {
                        if (v+y<0 || v+y>=64) continue;
                        int span=w-Math.Abs(v)*w/(h+1);
                        int offset=needles ? v : v/3;
                        for(int u=-span;u<=span;u++)
                        {
                            int column=x+offset+u;
                            if (column>=0 && column<64)
                                pixels[start+(v+y)*256+column]= v<-h/3 ? low : v>h/3 ? tip : body;
                        }
                    }
                }
            }
            atlas.SetPixels32(pixels);
            atlas.Apply(true,true);
        }

        private int LeafVertex(Vector3 p, Tint tint, float x, float y)
        {
            int v=Vertex(p,tint,1);
            uv[v]=new Vector2(((int)tint%4+.08f+x*.84f)*.25f,((int)tint/4+1.08f+y*.84f)*.25f);
            return v;
        }

        // Convex towards the track, with a jagged outline instead of alpha-cut
        // quads. All silhouettes are fixed in world space, never camera driven.
        private static readonly Vector2[] Brush = {
            new Vector2(0,0),new Vector2(.06f,.46f),new Vector2(.16f,.58f),new Vector2(.21f,.84f),
            new Vector2(.34f,.72f),new Vector2(.41f,.94f),new Vector2(.52f,1),new Vector2(.61f,.76f),
            new Vector2(.72f,.87f),new Vector2(.84f,.64f),new Vector2(.95f,.5f),new Vector2(1,0) };
        private static readonly Vector2[] Broadleaf = {
            new Vector2(.12f,.07f),new Vector2(.02f,.33f),new Vector2(.12f,.47f),new Vector2(.06f,.55f),
            new Vector2(.16f,.78f),new Vector2(.29f,.79f),new Vector2(.39f,.96f),new Vector2(.53f,1),
            new Vector2(.74f,.89f),new Vector2(.79f,.74f),new Vector2(.93f,.64f),new Vector2(.98f,.39f),
            new Vector2(.91f,.34f),new Vector2(.92f,.16f),new Vector2(.67f,.04f),new Vector2(.41f,.095f) };
        private static readonly Vector2[] Fir = {
            new Vector2(0,0),new Vector2(.26f,.29f),new Vector2(.09f,.24f),new Vector2(.37f,.57f),
            new Vector2(.19f,.49f),new Vector2(.43f,.8f),new Vector2(.34f,.75f),new Vector2(.5f,1),
            new Vector2(.68f,.73f),new Vector2(.57f,.78f),new Vector2(.81f,.52f),new Vector2(.65f,.55f),
            new Vector2(.91f,.27f),new Vector2(.74f,.32f),new Vector2(1,0) };

        private void Foliage(Vector3 p, float w, float h, Tint tint, Vector2[] outline)
        {
            Vector3 toward=(centre-p).normalized, axis=Across(-toward);
            bool tree=outline==Broadleaf;
            float lift=tree ? .46f : .1f;
            int mid=LeafVertex(p+toward*(w*.23f)+Up*(h*lift),tint,.5f,lift);
            float skew = Mathf.Sin(p.x*5+p.z)*.09f;
            for (int i=0;i<outline.Length;i++)
            {
                var v=outline[i];
                float y=v.y*(1+skew*Mathf.Sin(i*2.1f));
                var q=p+axis*((2*v.x-1+skew*v.y)*w)+Up*(y*h);
                LeafVertex(q,tint,v.x,v.y);
            }
            for (int i=0;i<outline.Length;i++)
                Face(mid,mid+1+(i+1)%outline.Length,mid+1+i);
        }

        private void Tuft(Vector3 p, float h, Tint tint)
        {
            var axis=Across((p-centre).normalized);
            int root=Vertex(p,tint,.09f);
            for(int j=0;j<=10;j++)
            {
                float x=(j-5)*.227f;
                float y=(j%2==0 ? .28f : 1)*(1-x*x*.63f)*(.87f+.17f*Mathf.Sin(p.z+j*4));
                int k=Vertex(p+(axis*(x*(1+y*.29f))+Up*y)*h,tint,j%2==0 ? .36f : 1);
                if (j>0) Face(root,k,k-1);
            }
        }

        private void Tree(Vector3 p, float h, bool fir, Tint tint)
        {
            bool palm=site==Place.Interlagos && Chance(.63f);
            bool cypress=site==Place.Barcelona || site==Place.Faenza;
            float w=h*(cypress ? .125f : fir ? .29f : Range(.36f,.54f));
            float bottom=h*(palm ? .82f : fir ? .085f : .233f);
            Vector3 axis=Across((p-centre).normalized)*(.04f*h);
            Vector3 top=p+Up*(bottom+h*.16f);
            int start=Vertex(p-axis,Tint.Trunk,.28f);
            Vertex(p+axis,Tint.Trunk,.2f);
            Vertex(top-axis*.63f,Tint.Trunk,.58f);
            Vertex(top+axis*.63f,Tint.Trunk,.48f);
            Strip(start,start+1,start+2,start+3);
            if (palm)
            {
                var bud=top-Up*(h*.04f);
                for (int j=0;j<6;j++)
                {
                    var d=Direction(j*Mathf.PI/3);
                    var mid=bud+d*(w*.54f)+Up*(h*.09f);
                    int v=Vertex(bud,Tint.Bush,.5f);
                    Vertex(mid+Across(d)*(.27f*w),Tint.Bush,.94f);
                    Vertex(bud+d*w-Up*(h*.15f),Tint.Bush,.55f);
                    Vertex(mid-Across(d)*(.27f*w),Tint.Bush,.85f);
                    Face(v,v+1,v+3); Face(v+3,v+1,v+2);
                    Face(v,v+3,v+1); Face(v+3,v+2,v+1);
                }
            }
            else Foliage(p+Up*bottom,w,h-bottom,fir?Tint.Pine:tint,fir && !cypress ? Fir : Broadleaf);
        }

        // Sightlines in track space. Allow for the change in apparent bearing
        // between nearer vegetation and the distant panorama on an offset camera.
        private float Opening(float degrees, float depth)
        {
            float bearing, span;
            switch (site)
            {
                case Place.BuenosAires:
                    if (degrees < 180) { bearing = 105; span = 32; }
                    else { bearing = 258; span = 7; }
                    break;
                case Place.Hockenheim: bearing = Mathf.Lerp(125,94,depth); span = 12; break;
                case Place.Eifel: bearing = Mathf.Lerp(146,173,depth); span = 10; break;
                case Place.Watkins: bearing = Mathf.Lerp(71,48,depth); span = 31; break;
                case Place.Interlagos: bearing = Mathf.Lerp(202,168,depth); span = 23; break;
                case Place.Astra: bearing = 164; span = 39; break;
                case Place.Barcelona: bearing = 250; span = 14; break;
                case Place.Faenza: bearing = 24; span = 14; break;
                case Place.Wisconsin: bearing = 256; span = 15; break;
                case Place.Monza: bearing = 136; span = 10; break;
                case Place.Hungary: bearing = 55; span = 20; break;
                case Place.Indy: bearing = 215; span = 15; break;
                case Place.Silverstone: bearing = 160; span = 26; break;
                default: return 1; // dry shore and dunes, never a tall tree belt
            }
            return 1-Mathf.SmoothStep(0,1,Mathf.InverseLerp(span*.6f,span*1.28f,
                Mathf.Abs(Mathf.DeltaAngle(degrees,bearing))));
        }

        private void Grove(float degrees, float depth, bool distant)
        {
            float open = Opening(degrees,depth);
            Vector3 d = Direction(degrees*Mathf.Deg2Rad), side = Across(d);
            float start = Edge(d,36);
            if (start > radius-41) return;
            var p = centre + d*Mathf.Lerp(start,radius-28,depth);
            float h = rise*Range(.35f,1.36f)*(1-.46f*open);
            float w = Range(10,24);
            // Broken slopes, with exposed sand between low green dune caps.
            bool dunes = site == Place.Zandvoort;
            bool sand = dry || (dunes && Chance(.56f));
            var ground = sand ? Tint.Straw : Chance(.58f) ? Tint.Field : Tint.Soil;
            Mound(p,side,w,Range(6,15),h,ground);
            if (dunes || site == Place.Phillip)
                Mound(p+side*(w*.42f)-d*3,side,w*.58f,6,h*1.09f,dunes ? Tint.Field : Tint.Soil);
            int bushes = random.Next(2,4);
            for (int j=0;j<bushes;j++)
            {
                var q = p+side*Range(-w,w)-d*Range(3,8);
                float size = Range(1.45f,3.72f);
                var tint = Chance(.62f) ? Tint.Bush : autumn ? Tint.Leaf : Tint.Dark;
                float bushHeight=Range(1.5f,3.0f)*(1-.30f*open);
                if (site==Place.Faenza || site==Place.Hungary || site==Place.Silverstone)
                    bushHeight*=.62f;
                Foliage(q,size*1.23f,bushHeight,tint,Brush);
            }
            float forest = trees*(1-open*.76f);
            if (!Chance(forest*(distant ? 1.24f : .91f))) return;
            int count = dry ? 2 : random.Next(2,5);
            bool fir = site==Place.Eifel || site==Place.Astra || dry ||
                (site==Place.Hockenheim || site==Place.Wisconsin || site==Place.Watkins) && Chance(.49f);
            float height = Range(5.5f,10.5f)*(distant ? 1.1f : .92f)*(1-.46f*open);
            for (int j=0;j<count;j++)
            {
                var q = p + side*((j-(count-1)*.5f)*Range(3.3f,6.2f)) + d*Range(-2,4);
                var colour = Chance(.33f) ? Tint.Bush : Chance(.68f) ? Tint.Leaf : Tint.Accent;
                float scale=Range(.72f,1.19f);
                // Keep the church spire visible on the village side.
                if (site==Place.Hockenheim && open>.61f) scale*=.43f;
                Tree(q,height*scale,fir && (dry || Chance(.8f)),colour);
            }
        }

        private void Verge(float degrees)
        {
            Vector3 d = Direction(degrees*Mathf.Deg2Rad), side = Across(d);
            float dist = Edge(d, Range(18,38));
            if (dist > radius-19) return;
            Vector3 p = centre + d*dist;
            float size = Range(.64f,1.27f);
            Mound(p,side,7*size,3.2f*size,.09f,autumn ? Tint.Soil : dry ? Tint.Soil : Tint.Bush,.55f);
            for (int i=0;i<2;i++)
            {
                var q = p+side*((i-.5f)*3.15f*size)+d*Range(-1,1);
                var colour = Chance(.56f) ? Tint.Bush : autumn ? Tint.Accent : dry ? Tint.Dark : Tint.Leaf;
                float h = Range(.82f,1.85f)*size;
                if (site==Place.Silverstone || site==Place.Phillip) h *= .68f;
                Foliage(q,Range(2.16f,3.7f)*size,h*1.18f,colour,Brush);
            }
            Tuft(p-side*size-d*(2.25f*size),size,autumn || dry ? Tint.Straw : Tint.Field);
            Tuft(p+side*size*3-d*(2.1f*size),size*.8f,Tint.Straw);
            if (site==Place.Eifel || site==Place.Phillip || site==Place.Barcelona)
                Mound(p-side*4.6f-d*1.4f,side,1.6f,1.15f,.51f,Tint.Stone);
        }

        // Segments of trail taper into the grass, with bends offset from one
        // another so they never read as a second racing surface.
        private void Trail(float degrees)
        {
            float a = degrees*Mathf.Deg2Rad;
            Vector3 d=Direction(a), across=Across(d);
            float start = Edge(d,17);
            float length = Mathf.Min(radius-start-30,Range(88,156));
            if (length < 36) return;
            int previous=0;
            float phase = Range(0,5);
            for (int j=0;j<=18;j++)
            {
                float t=j/18f;
                float shift = site==Place.Indy ? 17*t : 7*Mathf.Sin(8*t+phase)+4*Mathf.Sin(3*t+phase);
                Vector3 p = centre + d*(start+t*length) + across*shift + Up*.094f;
                float w = Mathf.Lerp(.12f,1.78f,Mathf.Clamp01(6*Mathf.Min(t,1-t)));
                int v = Vertex(p-across*w,Tint.Trail,.82f);
                Vertex(p+across*w,Tint.Trail,1);
                if (j>0) Strip(previous,previous+1,v,v+1);
                previous=v;
            }
        }

        // Fan-shaped plots on alternating bearings. Crop rows are strips of
        // colour with a raised edge, not thousands of separate plants.
        private void Plots(float degrees)
        {
            bool mown = site == Place.Silverstone;
            bool vines = site == Place.Faenza;
            bool gold = site == Place.Hungary;
            Vector3 d=Direction(degrees*Mathf.Deg2Rad), side=Across(d);
            float start=Edge(d, mown ? 27 : 43);
            if (start>radius-55) return;
            float span = Mathf.Min(radius-start-16, 100);
            int rows = mown ? 6 : 10;
            float step = span/rows;
            var right = side * Range(24,47);
            for(int j=0;j<rows;j++)
            {
                float t = (j+.5f)/rows;
                float half = step*(vines ? .14f : gold ? .21f : .438f);
                var p = centre + d*(start+span*t)+side*(t*19);
                var a = p-right*(.94f+t*.24f)+d*(span*.21f);
                var b = p+right*(1.12f-t*.31f)-d*(span*.21f);
                float baseY = mown ? .046f : .022f;
                var tint = site==Place.Barcelona ?
                    Tint.Straw : j%2==0 ? Tint.Field : Tint.Soil;
                float crest = gold ? .41f : vines ? .56f : mown ? .054f : .62f;
                if (gold || vines)
                {
                    var colour = gold ? Tint.Flower : Tint.Bush;
                    for (int k=0;k<8;k++)
                    {
                        var l=Vector3.Lerp(a,b,k/8f);
                        var r=Vector3.Lerp(a,b,(k+1)/8f);
                        int v=LeafVertex(l-d*half+Up*baseY,colour,0,.05f);
                        LeafVertex(r-d*half+Up*baseY,colour,1,.05f);
                        LeafVertex(l+Up*crest,colour,0,.95f);
                        LeafVertex(r+Up*crest,colour,1,.95f);
                        Strip(v,v+1,v+2,v+3);
                        LeafVertex(l+d*half,colour,0,.05f);
                        LeafVertex(r+d*half,colour,1,.05f);
                        Strip(v+2,v+3,v+4,v+5);
                    }
                    continue;
                }
                int first = Vertex(a+d*half+Up*baseY,tint,.44f);
                Vertex(b+d*half+Up*baseY,tint,.57f);
                Vertex(a+Up*crest,tint,.96f);
                Vertex(b+Up*crest,tint,1);
                Vertex(a-d*half+Up*baseY,tint,.29f);
                Vertex(b-d*half+Up*baseY,tint,.41f);
                Strip(first+1,first,first+3,first+2);
                Strip(first+3,first+2,first+5,first+4);

            }
        }

        // Smaller stands on the flanks of the approved landmarks. Bearings
        // are local to the track, distances are beyond the protected course.
        private void Stand(float angle, float setback, int count, float h, bool fir)
        {
            var d=Direction(angle*Mathf.Deg2Rad);
            var axis=Across(d);
            var p=centre+d*Edge(d,setback);
            if ((p-centre).magnitude>radius-20) return;
            Mound(p,axis,count*2.8f,5,.085f,Tint.Soil,.46f);
            for(int j=0;j<count;j++)
            {
                var q=p+axis*((j-(count-1)*.5f)*3.7f)+d*Range(-2.2f,2.2f);
                Tree(q,h*Range(.68f,1.13f),fir,j%3==1 ? Tint.Bush : j%3==0 ? Tint.Leaf : Tint.Accent);
            }
            Foliage(p-d*3,5,1.38f,Tint.Bush,Brush);
            Tuft(p-axis*3-d*4,.8f,Tint.Straw);
        }

        private void Accents()
        {
            switch (site)
            {
                case Place.BuenosAires:
                    Stand(253.6f,64,4,6.4f,false); Stand(263.4f,74,3,6,false);
                    Stand(166,52,3,6.6f,false); Stand(311,42,4,5.4f,false);
                    Trail(170); Trail(314);
                    break;
                case Place.Hockenheim:
                    Stand(120,55,5,7.5f,true); Stand(131,58,6,6.2f,false);
                    Stand(109,91,4,5.3f,false); Stand(121,87,5,6.4f,false);
                    break;
                case Place.Eifel:
                    Stand(145,59,6,7.1f,true); Stand(147,78,5,8.4f,true);
                    Stand(161,86,5,5.3f,true); break;
                case Place.Astra:
                    Trail(186.6f); Stand(182,35,4,4.2f,true); Stand(189,38,3,3.6f,true); break;
                case Place.Monza:
                    Trail(122);
                    if (trees > 0) { Stand(123,31,7,9.4f,false); Stand(136,51,5,7.5f,false); }
                    break;
                case Place.Indy:
                    Stand(235,49,3,5.3f,false); Stand(223,70,2,4.8f,false); break;
                case Place.Wisconsin:
                    Stand(270,54,6,5.1f,false); Stand(253,90,4,6.1f,true); break;
                case Place.Watkins:
                    Stand(34,42,5,6.2f,false); Stand(56,55,5,7,true); break;
                case Place.Interlagos:
                    Stand(167,54,5,6.9f,false); Stand(191,75,5,5.7f,false); break;
                case Place.Barcelona:
                    Stand(249,59,2,5.9f,true); Stand(258,73,2,4.7f,true); break;
                case Place.Faenza:
                    Stand(345,58,3,5.8f,true); break;
                case Place.Hungary:
                    Stand(57,67,3,4.4f,false); break;
            }

            // Low sweeps of cover in the spaces between groves, including the
            // open airfield and both coasts. Break up the flat apron transition.
            for(int i=0;i<96;i++)
            {
                var d=Direction(2*Mathf.PI*(i+Range(-.38f,.38f))/96);
                var side=Across(d);
                bool dunes=site==Place.Zandvoort;
                float offset=Range(16,45);
                var p=centre+d*Edge(d,offset);
                float w=Range(6,17);
                float h=dunes ? Range(.42f,1.26f) : dry ? Range(.17f,.55f) : Range(.045f,.16f);
                var tone=dunes || dry ? Tint.Straw : autumn && Chance(.5f) ? Tint.Trail : Tint.Field;
                Mound(p,side,w,Range(2,6),h,tone,Range(.77f,1));
                if (i%3==0 || dunes || dry)
                    Tuft(p+side*(w*.46f)-d*1.4f,Range(.51f,1.14f),dunes ? Tint.Field : Tint.Straw);
            }
        }

        internal void Build(Mesh mesh, Texture2D colours)
        {
            Paint(colours);

            // Keep the four original ground strips. The material is separate
            // from driving surfaces, so dirt and rubber maps never smear here.
            vertices.AddRange(mesh.vertices);
            triangles.AddRange(mesh.triangles);
            for (int j=0;j<vertices.Count;j++)
            {
                // Map muted field variation across the outer strips instead of
                // spreading a clamped sample of the native grass texture.
                Vector3 unit = (vertices[j]-centre)/radius;
                uv.Add(new Vector2(.125f+.091f*unit.x,.375f+.091f*unit.z));
                outside.Add(0);
            }

            bool trail = site==Place.BuenosAires || site==Place.Monza || site==Place.Astra || site==Place.Indy;
            bool crops = site==Place.Faenza || site==Place.Wisconsin || site==Place.Hungary ||
                site==Place.Barcelona || site==Place.Silverstone;
            if (trail)
            {
                float start = site==Place.BuenosAires ? 257 : site==Place.Monza ? 144 : site==Place.Indy ? 226 : 183;
                for (int i=0;i<6;i++) Trail(start+60*i+(i==0 ? 0 : Range(-9,9)));
                if (site==Place.BuenosAires) { Trail(188); Trail(321); }
            }
            if (crops)
            {
                float start = site==Place.Faenza ? 3 : site==Place.Hungary ? 54 : site==Place.Barcelona ? 253 :
                    site==Place.Silverstone ? 150 : 264;
                for (int i=0;i<9;i++) Plots(start+40*i+(i==0 ? 0 : Range(-7,7)));
            }
            for (int i=0;i<76;i++)
            {
                float a=360f*i/76;
                if (Chance(.82f)) Verge(a+Range(-1.5f,1.5f));
                Grove(Mathf.Repeat(a+Range(-1.7f,1.7f),360), Range(.05f,.26f), false);
                Grove(Mathf.Repeat(a+Range(.6f,3.8f),360), Range(.54f,.94f), true);
            }
            Accents();
            mesh.name = "CSE middle distance";
            mesh.SetVertices(vertices);
            mesh.SetUVs(0,uv);
            mesh.SetTriangles(triangles,0);
            mesh.RecalculateNormals();
            var normals = mesh.normals;
            for (int i=0;i<normals.Length;i++) normals[i] = (normals[i]*.38f+Up).normalized;
            mesh.normals = normals;
            mesh.RecalculateBounds();
        }
    }
}
