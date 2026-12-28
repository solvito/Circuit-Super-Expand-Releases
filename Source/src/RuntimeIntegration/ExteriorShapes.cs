using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    internal sealed partial class ExteriorScenery
    {
        private const int PaletteWidth = 32;
        private readonly Dictionary<string, Vector2> colours = new Dictionary<string, Vector2>();
        private readonly Color32[] pixels = new Color32[PaletteWidth * PaletteWidth];
        private readonly List<Vector3> positions = new List<Vector3>(4096);
        private readonly List<Vector2> uv = new List<Vector2>(4096);
        private readonly List<int> indices = new List<int>(6144);
        private Vector3 origin;
        private Quaternion orient;
        private static Vector3 P(float x, float y, float z) => new Vector3(x, y, z);
        private static Quaternion Yaw(float angle) => Quaternion.Euler(0, angle, 0);

        private void Place(Dressing a)
        {
            if (a.beginSection) EndSection();
            origin = P(a.x, a.up, a.z);
            orient = Yaw(a.yaw);
            switch (a.kind)
            {
                case "la-diez": new LaDiez(this).Build(); break;
                case "villa": Villa(a.style, Block, Face); break;
                case "gelato": Gelateria(); break;
                case "parasol": case "canopy": Shade(a); break;
                case "rail": Rail(a); break;
                case "flags": Pennants(a); break;
                case "tuft": Scrub(a); break;
                case "rock": Boulder(a); break;
                case "plinth": B(0, a.h / 2, 0, a.w, a.h, a.d, a.tint); break;
                case "native-recovered-football-goal": FootballGoal(a); break;
                case "native-recovered-lifeguard-tower-low": BeachSeat(a); break;
                case "native-recovered-surfboards": BoardRack(a); break;
                case "native-recovered-picnic-bench-low": OakSeat(a); break;
                case "native-recovered-windmill-low": Windmill(a); break;
                case "native-recovered-phone-booth-low": Phone(a); break;
                case "native-recovered-sm-water-tower-gc-vc": Water(a); break;
                default: Native(a); break;
            }
        }

        // Every paint colour samples the centre of a single palette texel. A villa,
        // garden, flags and railings can share a single opaque draw and shadow pass.
        private Vector2 Swatch(string hex)
        {
            if (colours.TryGetValue(hex, out var value)) return value;
            int i = colours.Count;
            if (i >= pixels.Length || !ColorUtility.TryParseHtmlString("#" + hex.TrimStart('#'), out var c))
                throw new ArgumentException("Invalid exterior colour " + hex);
            pixels[i] = c;
            value = new Vector2((i % PaletteWidth + .5f) / PaletteWidth, (i / PaletteWidth + .5f) / PaletteWidth);
            colours.Add(hex, value);
            return value;
        }

        private void FinishPalette()
        {
            var texture = new Texture2D(PaletteWidth, PaletteWidth, TextureFormat.RGBA32, false)
            {
                name = "Exterior palette", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp
            };
            own(texture);
            texture.SetPixels32(pixels);
            texture.Apply(false, true);
            paint.SetTexture("_BaseMap", texture);
        }

        private void FlushShapes()
        {
            if (positions.Count == 0) return;
            var mesh = new Mesh { name = "Exterior batch" };
            own(mesh);
            mesh.SetVertices(positions);
            mesh.SetUVs(0, uv);
            mesh.SetTriangles(indices, 0);
            mesh.RecalculateNormals();
            mesh.UploadMeshData(true);
            Draw(mesh, paint, true, "Exterior batch");
            positions.Clear();
            uv.Clear();
            indices.Clear();
        }

        private void Face(Vector3[] vs, int[] ids, string tint)
        {
            if (positions.Count + vs.Length > VertexLimit) FlushShapes();
            int start = positions.Count;
            var colour = Swatch(tint);
            foreach (var v in vs)
            {
                positions.Add(origin + orient * v);
                uv.Add(colour);
            }
            foreach (int id in ids) indices.Add(start + id);
        }

        private void Quad(Vector3 c, Vector3 u, Vector3 v, Vector2 colour)
        {
            int start = positions.Count;
            positions.Add(c - u - v); positions.Add(c + u - v);
            positions.Add(c + u + v); positions.Add(c - u + v);
            for (int j = 0; j < 4; j++) uv.Add(colour);
            indices.Add(start); indices.Add(start + 1); indices.Add(start + 2);
            indices.Add(start); indices.Add(start + 2); indices.Add(start + 3);
        }

        private void Block(Vector3 centre, Vector3 scale, Quaternion rot, string tint)
        {
            if (positions.Count + 24 > VertexLimit) FlushShapes();
            var colour = Swatch(tint);
            var q = orient * rot;
            var c = origin + orient * centre;
            var x = q * P(scale.x * .5f, 0, 0);
            var y = q * P(0, scale.y * .5f, 0);
            var z = q * P(0, 0, scale.z * .5f);
            Quad(c + x, y, z, colour); Quad(c - x, z, y, colour);
            Quad(c + y, z, x, colour); Quad(c - y, x, z, colour);
            Quad(c + z, x, y, colour); Quad(c - z, y, x, colour);
        }

        private static readonly int[] Drum = { 0, 1, 2, 1, 3, 2, 4, 5, 6, 8, 7, 9 };
        private void Disc(float x, float y, float z, float w, float h, string tint)
        {
            int n = w < .5f ? 6 : 12;
            var a = P(x, y - h * .5f, z);
            var b = a + Vector3.up * h;
            var prev = Vector3.forward * (w * .5f);
            for (int i = 1; i <= n; i++)
            {
                float angle = i * 2 * Mathf.PI / n;
                var next = P(Mathf.Sin(angle), 0, Mathf.Cos(angle)) * (w * .5f);
                Face(new[]{a+prev, a+next, b+prev, b+next, b+prev, b+next, b, a+prev, a+next, a}, Drum, tint);
                prev = next;
            }
        }


        private void FootballGoal(Dressing a) {
            float width=a.w-.165f,h=a.h-.125f,lo=.045f,front=-a.d*.42f,rear=a.d*.44f;
            const string white="FEF7E7", net="D2DCD3", teal="308DA0";
            for(int j=-1;j<=1;j+=2) {
                float x=j*width*.5f;
                Beam(P(x,lo,front),P(x,h,front),.16f,white);
                Beam(P(x,lo,rear),P(x,h*.74f,rear),.11f,white);
                Beam(P(x,h*.74f,rear),P(x,h,front),.11f,white);
                Beam(P(x,lo,rear),P(x,lo,front),.095f,white);
                B(x,.28f,front,.174f,.48f,.174f,teal);
                for(int k=1;k<=6;k++) {
                    float v=k/7f,atZ=Mathf.Lerp(front,rear,v);
                    Beam(P(x,lo,atZ),P(x,h*(1-.26f*v),atZ),.028f,net);
                    Beam(P(x,v*h,front),P(x,v*h*.74f,rear),.028f,net);
                }
            }
            Beam(P(-width/2,h,front),P(width/2,h,front),.18f,white);
            Beam(P(-width/2,h*.74f,rear),P(width/2,h*.74f,rear),.095f,white);
            for(int k=1;k<=20;k++) {
                var x=width*(k/21f-.5f);
                Beam(P(x,lo,rear),P(x,h*.74f,rear),.032f,net);
                Beam(P(x,h*.74f,rear),P(x,h,front),.032f,net);
            }
            for(int k=1;k<=6;k++){
                float v=k/7f;
                B(0,v*h*.74f,rear,width,.031f,.031f,net);
                B(0,h*(1-.26f*v),Mathf.Lerp(front,rear,v),width,.031f,.031f,net);
            }
            B(0,lo+.084f,front,width,.02f,.14f,white);
        }
        private void BoardRack(Dressing a) {
            for(int i=0;i<3;i++){
                float x=(i-1)*a.w*.32f, h=a.h*(i==1?1:.83f), w=a.w*.14f,depth=a.d*.34f;
                string hue=new[]{"14B7B3","FA5C36","FFBC26"}[i];
                var heights=new[]{.01f,.04f,.19f,.41f,.61f,.77f,.9f,.965f,1};
                var widths=new[]{.32f,.63f,.9f,1,.96f,.84f,.56f,.31f,.03f};
                for(int j=1;j<heights.Length;j++){
                    float y0=h*heights[j-1],y1=h*heights[j],w0=w*widths[j-1],w1=w*widths[j];
                    var points=new[]{P(x-w0,y0,-depth),P(x+w0,y0,-depth),P(x-w1,y1,-depth),P(x+w1,y1,-depth),P(x-w0,y0,depth),P(x+w0,y0,depth),P(x-w1,y1,depth),P(x+w1,y1,depth)};
                    Face(points,new[]{0,2,1,1,2,3,4,5,6,5,7,6,0,4,2,2,4,6,1,3,5,5,3,7},j==3?"FFF4DC":hue);
                }
                B(x,h*.485f,0,.072f,h*.925f,depth*2+.02f,"FFF4DC");
            }
        }
        private void BeachSeat(Dressing a){
            float w=a.w*.43f, d=a.d*.43f, h=a.h*.68f;
            const string white="FFF1D4",red="ED542D";
            foreach(int side in new[]{-1,1}) {
                float x=side*w;
                Beam(P(x,0,d),P(x*.73f,h,d*.67f),.17f,white);
                Beam(P(x,0,-d),P(x*.73f,h,-d*.67f),.17f,white);
                Beam(P(x*.95f,.34f,d*.91f),P(x*.74f,h*.91f,-d*.69f),.136f,red);
                Beam(P(x*.95f,.34f,-d*.91f),P(x*.74f,h*.91f,d*.69f),.136f,red);
            }
            for(int i=0;i<10;i++){
                float f=.06f+.097f*i;
                B(0,h*f,-d*(1-.33f*f),2*w*(1-.27f*f),.108f,.29f,"BF733A");
            }
            B(0,h,0,a.w,.26f,a.d,red);B(0,h-.18f,0,a.w,.1f,a.d,white);
            for(int s=-1;s<=1;s+=2){
                B(w*s,h+.52f,d,.14f,1.2f,.14f,red);
                B(w*s,h+.52f,-d,.14f,1.2f,.14f,red);
                B(w*s,h+1.13f,0,.18f,.16f,2*d+.2f,white);
            }
            B(0,h+.8f,d,2*w,1.5f,.16f,white);
            B(0,h+.83f,d-.15f,.22f,.92f,.17f,red);
            B(0,h+.83f,d-.15f,.91f,.22f,.17f,red);
            Disc(0,.5f*(a.h+h),0,.096f,a.h-h-.23f,"BF733A");
            FanRoof(10,0,a.h-.62f,0,Mathf.Min(w,d),.62f,red,white);
        }
        private void OakSeat(Dressing a){
            string wood="BF8050",dark="764831";
            for(int i=0;i<5;i++) B(0,a.h*.92f,(i-2)*a.d*.109f,a.w,a.h*.16f,a.d*.103f,wood);
            foreach(int s in new[]{-1,1}){
                float x=s*a.w*.34f;
                B(x,a.h*.42f,0,.2f,.15f,a.d*.94f,dark);
                B(0,a.h*.52f,s*a.d*.41f,a.w,.123f,a.d*.17f,wood);
                Beam(P(x,0,a.d*.31f),P(x,a.h*.86f,-a.d*.2f),.134f,dark);
                Beam(P(x,0,-a.d*.31f),P(x,a.h*.86f,a.d*.2f),.134f,dark);
            }
        }


        private void Taper(float baseY,float topY,float radiusA,float radiusB,string stripe,string accent,int sides=12) {
            Vector3 Ring(int i,float y,float r) {var a=i*2*Mathf.PI/sides; return P(Mathf.Sin(a)*r,y,Mathf.Cos(a)*r);}
            for(int n=0;n<sides;n++) {
                var a=Ring(n,baseY,radiusA); var b=Ring(n+1,baseY,radiusA);
                var c=Ring(n,topY,radiusB); var d=Ring(n+1,topY,radiusB);
                Face(new[]{a,b,c,d,c,d,P(0,topY,0)},new[]{0,1,2,1,3,2,4,5,6},n%2==0?stripe:accent);
            }
        }
        private void Windmill(Dressing a) {
            const string wood="72472C", red="C4492B", dark="174C4B", ivory="FFF1C3";
            Taper(0,3.4f,2.83f,2.24f,"A94F36","C6663B");
            Taper(3.4f,8.53f,2.23f,1.34f,"EAB975","F7D999");
            Taper(8.5f,9.1f,1.6f,1.6f,dark,"22645A");
            FanRoof(12,0,9.1f,0,1.91f,1.61f,"A93421",red);
            Disc(0,10.77f,0,.23f,.38f,"EDC071");
            Disc(0,3.4f,0,5.88f,.27f,wood);
            B(0,1.1f,-2.68f,1.38f,2.2f,.36f,ivory);B(0,1,-2.91f,1.1f,2,.15f,dark);
            B(0,2.11f,-2.89f,1.76f,.18f,.64f,wood);
            for(int j=-1;j<=1;j++){
                float y=j==0?6.68f:5.24f;
                float z=j==0?-1.68f:-1.46f;
                B(j*1.1f,y,z,.71f,.98f,.38f,wood);
                B(j*1.1f,y,z-.19f,.56f,.83f,.055f,"346172");
                B(j*1.1f,y,z-.22f,.58f,.076f,.056f,ivory);
                B(j*1.1f,y,z-.22f,.062f,.86f,.056f,ivory);
            }
            for(int i=0;i<16;i++){
                float seg=2*Mathf.PI/16;
                Vector3 R(int n,float y)=>P(Mathf.Sin(n*seg)*2.78f,y,Mathf.Cos(n*seg)*2.78f);
                Beam(R(i,3.46f),R(i,4.42f),.1f,ivory); Beam(R(i,4.4f),R(i+1,4.4f),.11f,ivory);
                Beam(R(i,3.94f),R(i+1,3.94f),.073f,ivory);
            }
            Vector3 hub=P(0,8.99f,-3.16f);
            B(0,8.96f,-2.21f,.5f,.52f,1.78f,wood);
            for(int n=0;n<4;n++){
                var rot=Quaternion.AngleAxis(n*90+37,Vector3.forward);
                void Slat(float x,float y,float z,float w,float h,float d,string c) {
                    Block(hub+rot*P(x,y,z),P(w,h,d),rot,c);
                }
                Slat(0,2.06f,0,.14f,4.19f,.16f,wood);
                Slat(-.78f,2.66f,0,.096f,3.02f,.15f,wood);
                Slat(-.39f,2.85f,.025f,.73f,2.56f,.07f,ivory);
                Slat(-.39f,3.83f,-.045f,.69f,.46f,.08f,red);
                for(int k=0;k<8;k++)Slat(-.4f,1.15f+.42f*k,-.046f,.88f,.072f,.097f,wood);
            }
            B(0,8.99f,-3.25f,.62f,.62f,.36f,dark);B(0,8.99f,-3.42f,.31f,.31f,.13f,"E8AB5E");
        }
        private void Phone(Dressing a) {
            const string red="E4241D",shade="AF1818",white="FFF7D8",glass="1F3742";
            B(0,.15f,0,1.5f,.3f,1.5f,shade);
            B(0,1.48f,0,1.35f,2.39f,1.35f,glass);
            for(int i=0;i<4;i++){
                var q=Yaw(i*90);
                void Booth(float x,float y,float z,float w,float h,float d,string c)=>Block(q*P(x,y,z),P(w,h,d),q,c);
                Booth(-.65f,1.5f,-.65f,.2f,2.65f,.2f,red);
                Booth(0,2.46f,-.69f,1.45f,.39f,.085f,red);
                Booth(0,2.47f,-.737f,1.08f,.22f,.02f,white);
                for(int j=0;j<5;j++)Booth(0,.37f+.38f*j,-.68f,1.24f,.069f,.075f,red);
                for(int j=-1;j<=1;j+=2)Booth(j*.203f,1.3f,-.68f,.07f,2,.075f,red);
            }
            B(0,2.71f,0,1.6f,.14f,1.6f,shade);
            B(0,2.82f,0,1.51f,.14f,1.51f,red);
            B(0,2.926f,0,1.26f,.085f,1.26f,red);
            B(0,2.987f,0,.87f,.062f,.87f,red);
        }
        private void Water(Dressing a) {
            const string navy="194769",ivory="F1E6C5",red="C64333";
            for(int i=0;i<4;i++){
                var q=Yaw(i*90);
                Beam(q*P(1.28f,0,-1.28f),q*P(1.09f,5.35f,-1.09f),.18f,navy);
                Beam(q*P(-1.26f,.57f,-1.27f),q*P(1.11f,4.81f,-1.1f),.088f,ivory);
                Beam(q*P(1.26f,.57f,-1.27f),q*P(-1.11f,4.81f,-1.1f),.088f,ivory);
            }
            Disc(0,5.18f,0,3.99f,.3f,navy);
            Disc(0,6.72f,0,3.64f,2.84f,ivory);
            for(float y=5.74f;y<8.2f;y+=1.99f)Disc(0,y,0,3.69f,.25f,red);
            Disc(0,8.16f,0,3.94f,.27f,navy);
            FanRoof(16,0,8.25f,0,1.95f,1.27f,red,"D8513D");
        }

        private void B(float x,float y,float z,float w,float h,float d,string tint,float slope=0)
        { Block(P(x,y,z),P(w,h,d),Quaternion.Euler(slope,0,0),tint); }
        private void Beam(Vector3 a,Vector3 b,float w,string tint)
        { Block((a+b)/2,P(w,(b-a).magnitude,w),Quaternion.FromToRotation(Vector3.up,b-a),tint); }

        private void FanRoof(int segments,float x,float y,float z,float radius,float peak,string tint,string alt)
        {
            Vector3 top=P(x,y+peak,z);
            Vector3 Edge(int i)=>P(x+Mathf.Sin(i*2*Mathf.PI/segments)*radius,y,z+Mathf.Cos(i*2*Mathf.PI/segments)*radius);
            for(int i=0;i<segments;i++){
                var a=Edge(i); var b=Edge(i+1);
                var t=i%2==0?tint:alt;
                Face(new[]{top,a,b,a,b,a-Vector3.up*.15f,b-Vector3.up*.15f},new[]{0,1,2,3,5,4,4,5,6},t);
            }
        }
        private void Shade(Dressing item){
            var w=item.w;var d=item.d;var h=item.h;
            if(item.kind=="parasol"){
                Disc(0,h*.48f,0,.095f,h*.96f,"EBD29E");
                Disc(0,.075f,0,.6f,.15f,"B29A76");
                FanRoof(12,0,h-.67f,0,w*.5f,.64f,item.tint,"FFF0CD");
                Disc(0,h,0,.16f,.13f,"FFEAB3");
                Disc(0,.95f,0,1.45f,.13f,"FCE8BE");
                for(int i=0;i<3;i++){
                    float x=Mathf.Sin(i*2.0944f)*1.08f,z=Mathf.Cos(i*2.0944f)*1.08f;
                    Disc(x,.23f,z,.22f,.46f,"956142");Disc(x,.48f,z,.63f,.12f,item.tint);
                }
                return;
            }
            foreach(float x in new[]{-.46f*w,.46f*w}) foreach(float z in new[]{-.46f*d,.46f*d})
            {
                B(x,(h-1)*.5f,z,.108f,h-1,.108f,"FCE7C7"); B(x,.09f,z,.25f,.18f,.26f,"726F68");
            }
            B(0,h-1,0,w,.34f,d,item.tint);
            B(0,h-1.14f,0,w+.015f,.085f,d+.015f,"FFF1D8");
            var corners=new[]{P(-w/2,h-.84f,-d/2),P(-w/2,h-.84f,d/2),P(w/2,h-.84f,d/2),P(w/2,h-.84f,-d/2)};
            for(int i=0;i<4;i++)Face(new[]{P(0,h,0),corners[i],corners[(i+1)%4]},new[]{0,1,2},item.tint);
        }
        private void Gelateria(){
            const string white="FFF3D6",red="EB4935", teal="127777",dark="203943";
            B(0,.13f,0,7.3f,.26f,4.3f,"B57552");B(0,1.7f,0,6.5f,3.2f,3.7f,"54BAAC");
            B(0,.42f,0,6.6f,.46f,3.8f,teal); B(0,2.17f,-1.88f,5.8f,1.92f,.1f,dark);
            B(0,2,-1.965f,5.58f,1.38f,.08f,"467782");
            for(int i=-1;i<=1;i++)B(i*1.43f,2.13f,-2,.085f,1.8f,.15f,white);
            B(0,1.15f,-2.05f,6,.19f,.87f,"F9CD89");
            for(int s=-1;s<=1;s+=2){
                B(3.15f*s,1.65f,-1.86f,.23f,3.28f,.22f,white);
                B(3.26f*s,2.05f,0,.11f,1.65f,2.43f,teal);
                B(3.32f*s,2.05f,0,.05f,1.36f,2.19f,dark);
                for(int j=-1;j<=1;j++) B(s*3.34f,2,j*.6f,.09f,1.48f,.09f,white);
            }
            B(0,3.42f,0,6.94f,.31f,4.1f,teal);B(0,3.64f,0,7.32f,.2f,4.4f,white);
            B(0,3.8f,0,7.27f,.17f,4.35f,red);
            B(0,3.9f,.27f,6.99f,.06f,3.52f,"F29260");
            for(int j=-7;j<=7;j++){
                string c=j%2==0?white:red;
                B(j*.46f,3.12f,-2.58f,.46f,.10f,1.63f,c,-18);
                B(j*.46f,2.78f,-3.34f,.46f,.25f,.10f,c);
            }
            B(0,4.42f,-1.75f,6.55f,1.36f,.32f,"F6C475");
            B(0,4.42f,-1.94f,6.37f,1.18f,.1f,teal);
            int letter=0;
            foreach(var glyph in new[]{"0111/1000/1011/1001/0111","1111/1000/1110/1000/1111","1000/1000/1000/1000/1111","0110/1001/1111/1001/1001","11111/00100/00100/00100/00100","0110/1001/1001/1001/0110"}){
                var rows=glyph.Split('/');
                for(int row=0;row<5;row++)for(int start=0;start<rows[row].Length;start++){
                    if(rows[row][start]=='0')continue;
                    int end=start;while(end+1<rows[row].Length && rows[row][end+1]=='1')end++;
                    B((letter-2.5f)*.946f+((end+start)-(rows[row].Length-1))*.088f,4.42f+(2-row)*.178f,-2.04f,(end-start+1)*.177f,.18f,.12f,white);
                    start=end;
                }
                letter++;
            }
            for(int j=0;j<5;j++){
                string hue=new[]{"E79AA1","F1BC4D","91C2A0","F3D0A8","DF7053"}[j];
                B(-2.21f+j*.48f,1.31f,-2.16f,.41f,.2f,.45f,hue);
            }
            B(2.13f,1.45f,-2.17f,.62f,.43f,.35f,"FDF7D9");
        }
        private void Rail(Dressing a){
            var w=a.w;
            bool fine=a.style==1;
            string color=fine?"5E766F":"985D39", high=fine?"E8E1C8":"C78952";
            for(int i=0;i<=2;i++){
                var x=(i-1)*w*.5f;
                B(x,.75f,0,.18f,1.5f,.19f,color);B(x,1.53f,0,.21f,.09f,.23f,high);
            }
            B(0,1.21f,0,w,.17f,.125f,high);B(0,.56f,0,w,.145f,.12f,color);
            if(!fine){
                Beam(P(-w*.5f,.48f,0),P(0,1.26f,0),.106f,color);
                Beam(P(0,1.26f,0),P(w*.5f,.48f,0),.106f,color);
            } else for(int i=1;i<=15;i++)if(i!=8) B(w*(i/16f-.5f),.88f,0,.059f,.68f,.06f,high);
        }
        private void Pennants(Dressing a){
            var w=a.w;
            Vector3 point(int i)=>P(w*(i/16f-.5f),a.h-.7f*Mathf.Sin(Mathf.PI*i/16),0);
            for(int i=0;i<=16;i+=16){
                var x=point(i).x;
                B(x,a.h/2,0,.11f,a.h+.14f,.11f,"B57043");Disc(x,a.h,0,.19f,.17f,"FAD689");
            }
            for(int i=0;i<16;i++){
                var p=point(i);var q=point(i+1);
                Beam(p,q,.036f,"735241");
                var tip=(p+q)/2+P(.07f,-.52f,.14f);
                var vs=new[]{Vector3.Lerp(p,q,.09f),Vector3.Lerp(p,q,.91f),tip};
                Face(vs.Concat(vs).ToArray(),new[]{0,1,2,5,4,3},new[]{"0B9B77","FFF4CB","F04738","F7BC43"}[i%4]);
            }
        }
        // Short, crossed leaves read at race zoom without individual grass objects.
        private static readonly string[] Gold = { "E5AB51", "DA8B3C", "FFCE65", "F3B74C" };
        private static readonly string[] Green = { "42745A", "6F9859", "83A657", "9EB657" };
        private static readonly int[] Leaf = { 0,1,2, 0,2,3, 6,5,4, 7,6,4 };
        private void Scrub(Dressing item)
        {
            var shades = item.tint == "o" ? Gold : Green;
            for (int i = 0; i < 9; i++)
            {
                float angle = i * 2.39996f + .13f * (item.style % 47);
                var dir = P(Mathf.Sin(angle), 0, Mathf.Cos(angle));
                var across = Vector3.Cross(dir, Vector3.up) * (.09f * item.w);
                float f = (i + 1) / 9f;
                var a = dir * (.21f * item.w * f);
                var b = a + dir * (.23f * item.w * f) + Vector3.up * (item.h * (1 - f * .55f));
                var mid = (a + b) * .5f + Vector3.up * .04f;
                var p = mid + across;
                var q = mid - across;
                Face(new[]{a, p, b, q, a, p, b, q}, Leaf, shades[i % 4]);
            }
        }
        private void Boulder(Dressing item){
            var r=new System.Random(item.style);
            Vector3[] ring=new Vector3[8];
            for(int i=0;i<8;i++){
                float a=i*Mathf.PI/4;
                ring[i]=P(Mathf.Sin(a)*item.w,0,Mathf.Cos(a)*item.d)*(.38f+.12f*(float)r.NextDouble());
            }
            Vector3 q(int i,float scale,float y)=>ring[i%8]*scale+P(y*item.w*.07f,y*item.h,0);
            for(int i=0;i<8;i++){
                Face(new[]{q(i,1,-.08f),q(i+1,1,-.08f),q(i,.88f,.62f),q(i+1,.88f,.62f),q(i,.55f,.94f),q(i+1,.55f,.94f),P(.055f*item.w,item.h,0)},
                    new[]{0,1,2,1,3,2,2,3,4,3,5,4,4,5,6},item.tint);
            }
        }

        // Front is local -Z. Every vertex lives within a 9.4 x 7.6 m site.
        private void Villa(int style, Action<Vector3,Vector3,Quaternion,string> block, Action<Vector3[],int[],string> face)
        {
            const string stone="FCE7BD", white="FFF2D5", glass="253E50", wood="78412E", tile="BC5032";
            string stucco = style==0 ? "F4AD72" : style==1 ? "F4C775" : "EF9380";
            string shutter = style==0 ? "237875" : style==1 ? "466846" : "2C787D";
            string terracotta = style==0 ? "DB623B" : style==1 ? "BB492D" : "CF593D";
            string barrel = style==0 ? "EE8253" : style==1 ? "D5663A" : "E67950";
            if(this.origin.x>-1){stucco=style==2?"EDA44D":"EBB69A";shutter="366776";}
            if(this.origin.x<-41){stucco="FFD072"; shutter="336376";}
            if(this.origin.z < -204){stucco=this.origin.x < -18?"E19E7B":"F4CF9E";shutter="39716E"; terracotta="B64529";}
            void B(float x,float y,float z,float w,float h,float d,string col)
            {
                block(new Vector3(x,y,z),new Vector3(w,h,d),Quaternion.identity,col);
            }
            void House(float x,float z,float w,float h,float d)
            {
                B(x,h/2,z,w,h,d,stucco);
                B(x,.23f,z,w+.09f,.46f,d+.09f,"DBA775");
                B(x,h-.08f,z,w+.22f,.19f,d+.2f,stone);
            }
            void Roof(float x,float y,float z,float width,float depth,float rise,float yaw)
            {
                var origin=new Vector3(x,y,z);
                var turn=Quaternion.Euler(0,yaw,0);
                const float over=.26f;
                float half=depth*.5f, slope=rise/half;
                float run=half+over, span=width+over*2;
                float length=Mathf.Sqrt(1+slope*slope)*run;
                int ribs=Mathf.RoundToInt((span-.2f)/.49f);
                foreach(int sign in new[]{-1,1})
                {
                    float end=sign*width*.5f;
                    face(new[]{origin+turn*new Vector3(end,0,-half),
                               origin+turn*new Vector3(end,rise,0),
                               origin+turn*new Vector3(end,0,half)},
                         sign==1 ? new[]{0,1,2}:new[]{0,2,1},stucco);
                    var rot=turn*Quaternion.Euler(sign*Mathf.Rad2Deg*Mathf.Atan(slope),0,0);
                    var mid=origin+turn*new Vector3(0,rise-run*slope*.5f,sign*run*.5f);
                    block(mid,new Vector3(span,.16f,length),rot,terracotta);
                    for(int k=0;k<=ribs;k++)
                    {
                        float offset=(k/(float)ribs-.5f)*(span-.18f);
                        block(mid+rot*new Vector3(offset,.096f,0),new Vector3(.13f,.09f,length+.04f),
                              rot,k%5==2 ? "E68A58":barrel);
                    }
                    for(int k=1;k<=3;k++)
                        block(mid+rot*new Vector3(0,.077f,sign*length*(k*.25f-.5f)),
                              new Vector3(span,.037f,.049f),rot,tile);
                    block(origin+turn*new Vector3(0,-over*slope-.09f,sign*(run-.07f)),
                          new Vector3(span,.15f,.13f),turn,wood);
                }
                block(origin+Vector3.up*(rise+.09f),new Vector3(span+.05f,.23f,.32f),turn,"EC8754");
            }
            void Chimney(float x,float y,float z)
            {
                B(x,y-.86f,z,.68f,1.72f,.71f,stone);
                B(x,y,z,.82f,.14f,.86f,terracotta);
                B(x,y+.21f,z,.52f,.29f,.54f,wood);
                B(x,y+.43f,z,.93f,.16f,.95f,barrel);
            }
            // A filled spandrel with a recessed curved reveal, open below.
            void Arch(float x,float y,float z,float radius,float rise,float height,float depth,string col)
            {
                var vertices=new Vector3[36];
                var indices=new int[8*18];
                for(int i=0;i<=8;i++)
                {
                    float a=Mathf.PI*i/8;
                    float u=x+radius*Mathf.Cos(a), v=y+rise*Mathf.Sin(a);
                    int j=4*i;
                    vertices[j]=new Vector3(u,v,z);
                    vertices[j+1]=new Vector3(u,y+height,z);
                    vertices[j+2]=new Vector3(u,v,z+depth);
                    vertices[j+3]=new Vector3(u,y+height,z+depth);
                    if(i==8) continue;
                    int n=18*i;
                    foreach(int ix in new[]{0,4,1,1,4,5, 0,2,4,4,2,6, 2,3,6,3,7,6})
                        indices[n++]=ix+j;
                }
                face(vertices,indices,col);
            }
            void Window(float x,float bottom,float z,float yaw,bool tall=false)
            {
                float h=tall ? 2.19f : 1.36f;
                var p=new Vector3(x,bottom,z);
                var q=Quaternion.Euler(0,yaw,0);
                void Panel(float u,float v,float b,float w,float ht,float d,string c)
                {
                    block(p+q*new Vector3(u,v,-b),new Vector3(w,ht,d),q,c);
                }
                Panel(0,h/2,.035f,1.16f,h,.105f,glass);
                Panel(0,h/2,.1f,.073f,h,.05f,stone);
                Panel(0,h*.72f,.104f,1.17f,.068f,.056f,stone);
                Panel(0,-.025f,.076f,1.39f,.14f,.32f,white);
                Panel(0,h+.06f,.05f,1.39f,.15f,.23f,stone);
                foreach(int s in new[]{-1,1})
                    Panel(s*.804f,h*.5f,.075f,.39f,h+.04f,.13f,shutter);
            }
            void Door(float x,float z)
            {
                B(x,1.35f,z-.06f,1.39f,2.62f,.14f,glass);
                B(x,1.11f,z-.14f,1.28f,2.05f,.09f,shutter);
                B(x+.43f,1.18f,z-.21f,.14f,.14f,.13f,"FFBD49");
                B(x,.08f,z-.31f,1.96f,.16f,.78f,stone);
                foreach(int s in new[]{-1,1}) B(x+s*.765f,1.085f,z-.126f,.23f,2.17f,.26f,stone);
                Arch(x,2.17f,z-.256f,.88f,.45f,.58f,.28f,stone);
                B(x,2.76f,z-.129f,1.85f,.1f,.33f,white);
            }
            void Awning(float x,float y,float z,float width,string colour,int count)
            {
                var rot=Quaternion.Euler(-22,0,0);
                float step=width/count;
                for(int i=0;i<count;i++)
                {
                    string c=i%2==0 ? colour:white;
                    float a=x+step*(i+.5f-count*.5f);
                    block(new Vector3(a,y-.262f,z-.65f),new Vector3(step,.085f,1.41f),rot,c);
                    B(a,y-.61f,z-1.275f,step,.225f,.075f,c);
                }
                foreach(int s in new[]{-1,1})
                    B(x+s*(width*.5f-.16f),(y-.54f)*.5f,z-1.24f,.082f,y-.54f,.082f,wood);
            }
            // Eight-sided terracotta pots and clipped rosemary.
            void Pot(float x,float y,float z,float scale)
            {
                void Ring(float bottom,float top,float lo,float hi,string c)
                {
                    var pts=new Vector3[17];
                    var tris=new int[72];
                    var center=new Vector3(x,y,z);
                    pts[16]=center+Vector3.up*(top*scale);
                    for(int i=0;i<8;i++)
                    {
                        float a=Mathf.PI*i/4;
                        var normal=new Vector3(Mathf.Cos(a),0,Mathf.Sin(a));
                        pts[i]=center+scale*(normal*lo+Vector3.up*bottom);
                        pts[i+8]=center+scale*(normal*hi+Vector3.up*top);
                        int j=(i+1)%8,n=i*9;
                        foreach(int k in new[]{i,i+8,j+8,i,j+8,j,16,j+8,i+8}) tris[n++]=k;
                    }
                    face(pts,tris,c);
                }
                Ring(0,.55f,.23f,.35f,tile);
                Ring(.48f,.62f,.395f,.395f,"EB844C");
                Ring(.62f,.94f,.265f,.485f,"49712E");
                Ring(.94f,1.29f,.485f,.195f,"80A540");
            }

            if(style==0)
            {
                House(0,.41f,7.78f,3.47f,4.84f);
                Roof(0,3.47f,.41f,7.78f,4.84f,1.39f,0);
                Chimney(-2.58f,5.37f,1.12f);
                Door(0,-2.01f);
                foreach(int s in new[]{-1,1})
                {
                    Window(2.43f*s,.88f,-2.01f,0);
                    Window(3.89f*s,.88f,.32f,-90*s);
                    Pot(3.93f*s,0,-2.94f,s==1 ? .96f:1.24f);
                }
                Awning(0,3.12f,-2.01f,7.02f,"189489",15);
            }
            else if(style==1)
            {
                House(0,.66f,7.72f,6.58f,5.18f);
                Roof(0,6.58f,.66f,7.72f,5.18f,1.43f,0);
                Chimney(2.61f,8.51f,1.17f);
                Door(0,-1.93f);
                foreach(int s in new[]{-1,1})
                {
                    Window(2.46f*s,.92f,-1.93f,0);
                    foreach(float z in new[]{-.51f,1.94f})
                    {
                        Window(3.86f*s,.92f,z,-90*s);
                        Window(3.86f*s,4.14f,z,-90*s);
                    }
                    Pot(s*3.08f,3.39f,-2.78f,.88f);
                }
                for(int i=-1;i<=1;i++)
                {
                    Window(i*2.42f,3.49f,-1.93f,0,true);
                    Arch(i*2.42f,2.21f,-3.48f,1.21f,.78f,.95f,.33f,stone);
                }
                for(int i=0;i<4;i++)
                {
                    float x=(i-1.5f)*2.42f;
                    B(x,1.11f,-3.315f,.32f,2.22f,.34f,stone);
                    B(x,.21f,-3.315f,.48f,.42f,.49f,"DEAF77");
                    B(x,2.17f,-3.315f,.47f,.19f,.51f,white);
                }
                B(0,3.27f,-2.73f,7.96f,.24f,1.82f,white);
                B(0,4.32f,-3.44f,7.63f,.12f,.13f,shutter);
                B(0,3.56f,-3.44f,7.63f,.085f,.11f,shutter);
                for(int i=-9;i<=9;i++) B(i*.42f,3.85f,-3.44f,.072f,.95f,.08f,shutter);
                foreach(int s in new[]{-1,1}) B(3.78f*s,4.32f,-2.685f,.13f,.12f,1.55f,shutter);
            }
            else
            {
                House(-1.49f,.6f,5.14f,6.75f,5.1f);
                Roof(-1.49f,6.75f,.6f,5.1f,5.14f,1.67f,90);
                Chimney(-2.32f,8.8f,1.89f);
                Door(-2.69f,-1.95f);
                Window(-.24f,.9f,-1.95f,0);
                foreach(float x in new[]{-2.74f,-.24f}) Window(x,4.09f,-1.95f,0);
                foreach(float z in new[]{-.58f,1.93f})
                {
                    Window(-4.06f,.9f,z,90);
                    Window(-4.06f,4.09f,z,90);
                    Window(1.08f,4.09f,z,-90);
                }
                B(-1.49f,3.28f,.6f,5.31f,.17f,5.26f,stone);
                foreach(float offset in new[]{-.22f,0f,.22f}) B(-1.49f,7.19f+offset,-2.016f,.76f,.11f,.14f,wood);
                House(2.58f,.73f,3f,3.31f,4.5f);
                Window(2.58f,.88f,-1.52f,0);
                Window(4.08f,.88f,.69f,-90);
                Awning(2.58f,2.91f,-1.52f,2.96f,"D84C38",7);
                B(2.58f,3.67f,-1.46f,3f,.74f,.22f,stone);
                B(2.58f,3.67f,2.89f,3f,.74f,.22f,stone);
                B(3.97f,3.67f,.73f,.22f,.74f,4.36f,stone);
                foreach(float z in new[]{-1.39f,2.83f})
                {
                    B(3.94f,4.81f,z,.16f,1.77f,.16f,wood);
                    B(2.62f,5.68f,z,3.14f,.16f,.18f,wood);
                }
                for(int i=0;i<7;i++) B(1.27f+.47f*i,5.82f,.72f,.22f,.16f,4.73f,"A65F39");
                Pot(-3.93f,0,-2.7f,1.11f);
                Pot(-1.34f,0,-2.51f,.87f);
                Pot(2.89f,3.32f,-.79f,1.09f);
            }
        }

    }
}
