using CircuitSuperExpand.TrackFormat;
using CircuitSuperstars;
using UnityEngine;
using UnityEngine.Rendering;

namespace CircuitSuperExpand.RuntimeIntegration
{
    public sealed partial class ProofSceneGeometry
    {
        internal MeshCollider ApronCollider { get; private set; }
        private byte[] wearPixels, cleanRoad;
        private int wearStride;
        private bool rubberVisible = true;
        private bool rubberDirty;
        private float nextWearUpload;
        private SurfaceDebris debris;
        private Material groundTracePaint, airborneDustPaint;
        private MarkPixels wearHistory;
        internal int MarkTick;

        // A single non-colliding mesh of low grass tufts or faceted sandstone chips.
        private void BuildVergeDetails(CircuitSuperExpand.TrackFormat.TrackData data, Shader shader, int layer)
        {
            var bounds = data.features?.groundBounds;
            if (waterfront || bounds == null || data.features.roadAppearance?.enabled != true) return;
            var random = new System.Random(3717);
            var vertices = new System.Collections.Generic.List<Vector3>();
            var triangles = new System.Collections.Generic.List<int>();
            float clearance = data.features.roadAppearance.shoulderWidth*1.55f+.4f;
            for(int i=0;i<data.centreline.Length && vertices.Count<6000;i++)
            {
                var p=V(data.centreline[i]);
                var tangent=(V(data.centreline[(i+1)%data.centreline.Length])-p).normalized;
                var right=new Vector3(tangent.z,0,-tangent.x);
                float side=random.Next(2)==0 ? -1 : 1;
                p+=right*side*(data.roadWidth*.5f+clearance+(float)random.NextDouble()*8);
                if(p.x<bounds.minX+.5f || p.x>bounds.maxX-.5f || p.z<bounds.minZ+.5f || p.z>bounds.maxZ-.5f) continue;
                var test=new Point3(p.x,0,p.z);
                if(sceneryRoad.Clearance(test)>-clearance || sceneryPit?.Clearance(test)>-clearance) continue;
                p.y=KerbRampBuilder.RunoffHeight-.005f;
                if(elevation!=null)p.y+=GroundAltitude(p.x,p.z);
                float scale=.14f+.15f*(float)random.NextDouble();
                int start=vertices.Count;
                if(dryCoastalAppearance)
                {
                    vertices.Add(p+Vector3.up*scale*.52f);
                    for(int j=0;j<5;j++)
                    {
                        float angle=j*Mathf.PI*.4f;
                        vertices.Add(p+scale*(right*Mathf.Cos(angle)+tangent*Mathf.Sin(angle)*.7f));
                        triangles.Add(start);triangles.Add(start+1+(j+1)%5);triangles.Add(start+1+j);
                    }
                }
                else for(int j=-1;j<=1;j++)
                {
                    var axis=j==0?tangent:right;
                    int v=vertices.Count;
                    vertices.Add(p-axis*scale*.20f);
                    vertices.Add(p+axis*scale*.20f);
                    vertices.Add(p+scale*(Vector3.up*(j==0?1.25f:.85f)+axis*j*.85f));
                    triangles.Add(v);triangles.Add(v+1);triangles.Add(v+2);
                }
            }
            if(vertices.Count==0) return;
            var mesh=Own(new Mesh { name="CSE verge details" });
            mesh.SetVertices(vertices);
            mesh.SetTriangles(triangles,0);
            if(dryCoastalAppearance) mesh.RecalculateNormals();
            else
            {
                var normals=new Vector3[vertices.Count];
                for(int i=0;i<normals.Length;i++) normals[i]=Vector3.up;
                mesh.normals=normals;
            }
            mesh.UploadMeshData(true);
            var obj=Child(mesh.name,Root.transform);
            obj.layer=layer;
            obj.AddComponent<MeshFilter>().sharedMesh=mesh;
            var renderer=obj.AddComponent<MeshRenderer>();
            renderer.shadowCastingMode=ShadowCastingMode.Off;
            renderer.sharedMaterial=SceneryPaint(shader,new VisualScenerySurface {
                color=dryCoastalAppearance ? new Point3(.72f,.51f,.3f) : new Point3(.29f,.43f,.12f)
            });
            renderer.sharedMaterial.SetFloat("_Cull",(float)CullMode.Off);
        }

        private void BuildSurfaceEffects(Shader shader, int layer)
        {
            cleanRoad=(byte[])wearPixels.Clone();
            wearHistory=new MarkPixels(authoredWear.width);
            var obj = Child("Surface traces and dust", Root.transform);
            obj.layer = layer;
            var mesh = Own(new Mesh { name = "CSE pooled surface traces" });
            obj.AddComponent<MeshFilter>().sharedMesh = mesh;
            var renderer = obj.AddComponent<MeshRenderer>();
            var material = SceneryPaint(shader, new VisualScenerySurface {
                color = new Point3(1,1,1), opacity = .98f
            });
            material.name = "CSE surface traces";
            material.SetTexture("_BaseMap", Own(SurfaceDebris.Atlas(autumnGroundAppearance,dryCoastalAppearance,waterfront)));
            renderer.sharedMaterial = airborneDustPaint = material;
            // The dust and tyre tracks share an atlas. Only the retained tracks
            // need to become dark impressions in the ground after sunset.
            groundTracePaint=Own(new Material(material) { name="CSE ground trace paint" });
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.enabled = false;
            debris = obj.AddComponent<SurfaceDebris>();
            debris.Setup(this, mesh, renderer, groundTracePaint);
        }

        internal float TraceAltitude(float x,float z) => elevation==null ? 0 : elevation.Height(x,z);
        internal MeshRenderer MarkPage(Mesh mesh, Material shared, int layer)
        {
            var page=Child("Ground traces",Root.transform);
            page.layer=layer;
            page.AddComponent<MeshFilter>().sharedMesh=Own(mesh);
            var renderer=page.AddComponent<MeshRenderer>();
            renderer.sharedMaterial=shared;
            renderer.shadowCastingMode=ShadowCastingMode.Off;
            renderer.enabled=false;
            return renderer;
        }

        internal void ClearTraces()
        {
            MarkTick=0;
            wearHistory.Clear();
            System.Array.Copy(cleanRoad,wearPixels,wearPixels.Length);
            rubberDirty=true;
            nextWearUpload=0;
            debris.Clear();
        }

        internal void TraceWheel(ref SurfaceTrace trail, Vector3 point, float now, bool apron, float scrub, bool marks)
        {
            if (!trail.Step(point.x,point.z,now,apron,out float dx,out float dz)) return;
            var delta = new Vector3(dx,0,dz);
            float distance = delta.magnitude;
            var direction = delta / distance;
            // Monaco's paved runoff raises light dust only. Never stamp turf
            // or grit, or transfer a dark trail onto the racing surface.
            if (waterfront && (apron || trail.Dirt > 0))
            {
                if (apron && trail.ReleaseDust(now))
                    debris.Emit(point-WorldOrigin,direction,distance,true,0,true,false,true);
                return;
            }
            if (apron || trail.Dirt > 0)
            {
                debris.Emit(point-WorldOrigin, direction, distance, apron, trail.TransferOpacity,
                    trail.ReleaseDust(now),marks);
                return;
            }
            if (!marks) return;

            // The native skid layer remains independent of accumulated wear.
            int size = authoredWear.width;
            float scale = size/paintSize;
            int samples = Mathf.Clamp(Mathf.CeilToInt(distance*scale),1,5);
            for (int i=0;i<samples;i++)
            {
                var p = point - delta*((i+.5f)/samples);
                float u = (p.x-paintMinimum.x)*scale-.5f, v = (p.z-paintMinimum.y)*scale-.5f;
                int x = Mathf.FloorToInt(u), y = Mathf.FloorToInt(v);
                if (x<0 || x>=size-1 || y<0 || y>=size-1) continue;
                u -= x;
                v -= y;
                int k = y*size+x;
                Deposit(k,(1-u)*(1-v),scrub);
                Deposit(k+1,u*(1-v),scrub);
                Deposit(k+size,(1-u)*v,scrub);
                Deposit(k+size+1,u*v,scrub);
            }
        }

        private void Deposit(int index,float weight,float scrub)
        {
            index *= wearStride;
            byte old = wearPixels[index];
            byte value = SurfaceTrace.Rubber(old,weight,scrub);
            if (value!=old || (old==108 && weight>.125f)) wearHistory.Touch(index/wearStride,MarkTick);
            if (old == value) return;
            wearPixels[index] = value;
            rubberDirty = true;
        }

        internal void FlushWear(float now, bool show)
        {
            int spans=wearHistory.Sweep(MarkTick,2048);
            for(int n=0;n<spans;n++)
            {
                var span=wearHistory.Changes[n];
                for(int i=span.Start*wearStride;i<span.End*wearStride;i+=wearStride)
                    wearPixels[i]=(byte)(cleanRoad[i]+(wearPixels[i]-cleanRoad[i])*(1-span.Erase)+.5f);
            }
            if(spans!=0) rubberDirty=true;
            if (rubberVisible == show && (!show || !rubberDirty || now < nextWearUpload)) return;
            rubberVisible = show;
            authoredWear.LoadRawTextureData(show ? wearPixels : cleanRoad);
            authoredWear.Apply(false,false);
            rubberDirty = false;
            nextWearUpload = now + .5f;
        }
    }

    // Dust is a short, independent animation. Ground batches reuse its atlas and
    // stay on the GPU untouched until a tyre visits or the lap clock ages them.
    internal sealed class SurfaceDebris : MonoBehaviour
    {
        private const int Air=96, Batch=GroundMarks.Batch;
        private const int Turf = 0, Grit = 1, Dust = 2;
        private const int Tiles = 3, Levels = 16, Tile = 48;
        private struct Stamp
        {
            internal Vector3 center, forward;
            internal float birth, life, width, length, alpha;
            internal int kind;
        }
        private readonly Stamp[] stamps=new Stamp[Air];
        private readonly GroundMarks ground=new GroundMarks();
        private readonly Mesh[] pages=new Mesh[GroundMarks.Pages];
        private readonly MeshRenderer[] displays=new MeshRenderer[GroundMarks.Pages];
        private readonly Vector3[] vertices=new Vector3[Batch*4], normals=new Vector3[Batch*4];
        private readonly Vector2[] uv=new Vector2[Batch*4];
        private readonly int[] indices=new int[Batch*6];
        private bool visible=true;
        private int groundIndex, airIndex, lastCount;
        private float nextUpdate;
        private bool dirty;
        private int roadMarks, roadPuffs;
        private Mesh mesh;
        private MeshRenderer target;
        private ProofSceneGeometry owner;

        internal void Setup(ProofSceneGeometry geometry, Mesh model, MeshRenderer display, Material groundPaint)
        {
            owner = geometry;
            target = display;
            mesh = model;
            mesh.MarkDynamic();
            // Create the renderer pool before the grid goes live. Only populated
            // pages receive vertex buffers, and the atlas stays shared.
            for(int i=0;i<pages.Length;i++)
            {
                pages[i]=new Mesh {name="CSE retained ground traces"};
                pages[i].MarkDynamic();
                displays[i]=owner.MarkPage(pages[i],groundPaint,gameObject.layer);
            }
            for (int i=0;i<Batch;i++)
            {
                int t=i*6, v=i*4;
                indices[t]=indices[t+3]=v;
                indices[t+1]=v+1;
                indices[t+2]=indices[t+4]=v+2;
                indices[t+5]=v+3;
                for(int j=0;j<4;j++) normals[v+j]=Vector3.up;
            }
        }

        internal static Texture2D Atlas(bool autumn,bool sand,bool pavement=false)
        {
            var palette = new[] {
                sand ? new Color32(162,106,55,255) : autumn ? new Color32(84,43,24,255) : new Color32(172,108,49,255),
                sand ? new Color32(227,174,98,255) : autumn ? new Color32(90,51,32,255) : new Color32(134,71,37,255),
                pavement ? new Color32(205,196,179,255) : sand ? new Color32(255,223,155,255) : autumn ? new Color32(236,173,104,255) : new Color32(240,193,120,255)
            };
            int width=Tiles*Tile;
            var texture=new Texture2D(width,Levels*Tile,TextureFormat.RGBA32,false) {
                name="CSE soil and dust", wrapMode=TextureWrapMode.Clamp, filterMode=FilterMode.Bilinear
            };
            var pixels=new Color32[width*texture.height];
            var random=new System.Random(132);
            for(int y=0;y<Tile;y++) for(int x=0;x<Tile;x++)
            {
                float u=2*(x+.5f)/Tile-1, v=2*(y+.5f)/Tile-1;
                float soft=Mathf.Clamp01(1-u*u-v*v);
                float noise=Mathf.PerlinNoise(x*.14f,y*.15f);
                float grain=Mathf.PerlinNoise(x*.39f,y*.39f);
                for(int kind=0;kind<Tiles;kind++)
                {
                    float mask;
                    if(kind==Dust) mask=soft*soft*(.6f+.6f*noise);
                    else if(kind==Grit)
                    {
                        // Single-pixel grains vanish at driving distance. Give each
                        // tyre a broken, darker core under the scattered grit.
                        float core=Mathf.Clamp01(1.15f-2.2f*Mathf.Abs(u))*(.38f+.55f*noise);
                        mask=soft<.04f ? 0 : grain>.59f || random.NextDouble()<.06 ? 1 : core;
                    }
                    else mask=Mathf.Clamp01(soft*4)*Mathf.Clamp01((noise+.24f*grain-(sand?.32f:.52f))*5);
                    var color=palette[kind];
                    for(int row=0;row<Levels;row++)
                    {
                        color.a=(byte)(255*mask*(row+1)/Levels);
                        pixels[(row*Tile+y)*width+kind*Tile+x]=color;
                    }
                }
            }
            texture.SetPixels32(pixels);
            texture.Apply(false,true);
            return texture;
        }

        internal void Emit(Vector3 point, Vector3 forward, float distance, bool apron, float dirt, bool puff, bool marks, bool pavement=false)
        {
            if(!marks && !puff) return;
            float now=Time.time;
            point.y=apron ? -.005f : .012f; // Above shoulder paint, below white lines and kerbs.
            if(marks)
            {
                float variation=Mathf.PerlinNoise(point.x*2.3f,point.z*2.3f);
                var center=point-forward*(distance*.46f);
                ground.Add(new GroundMarks.Mark {
                    X=center.x,Z=center.z,DX=forward.x,DZ=forward.z,Length=distance*(apron?1.3f:1.5f),
                    Width=apron?.32f+.16f*variation:.64f,Alpha=apron?.55f+.4f*variation:dirt
                },apron,owner.MarkTick);
                groundIndex++;
                if(!apron) roadMarks++;
            }
            if(!puff) return;
            dirty=true;
            point.y+=owner.TraceAltitude(point.x,point.z);
            if(!apron) roadPuffs++;
            stamps[airIndex++%Air]=new Stamp {
                center=point,forward=forward,birth=now,kind=Dust,life=pavement ? .36f : .55f,
                width=.88f,length=1.15f,alpha=pavement ? .20f : apron?.58f:.53f*dirt
            };
        }

        private void OnDisable()
        {
            if(owner!=null) FeatureLog.Source.LogInfo("Surface effects: ground stamps="+groundIndex+
                ", dust puffs="+airIndex+", re-entry stamps="+roadMarks+", re-entry puffs="+roadPuffs+
                ", peak stored="+ground.Peak+", full cache skips="+ground.Dropped+", lap tick="+owner.MarkTick);
        }

        internal void Clear()
        {
            ground.Clear();
            for(int i=0;i<displays.Length;i++) if(displays[i]) displays[i].enabled=false;
            System.Array.Clear(stamps,0,Air);
            target.enabled=false;
            lastCount=0;
        }

        private void LateUpdate()
        {
            float now=Time.time;
            bool show=AppSettings.DrawTireMarks.Value;
            owner.FlushWear(now,show);
            if(visible!=show)
            {
                visible=show;
                for(int i=0;i<displays.Length;i++)
                    if(displays[i]) displays[i].enabled=show && ground.Used(i)>0;
            }
            if(now<nextUpdate) return;
            nextUpdate=now+1f/40;
            for(int i=0;i<4;i++)
            {
                int page=ground.Take(owner.MarkTick);
                if(page<0) break;
                DrawPage(page);
            }
            if(!dirty && lastCount==0) return;
            dirty=false;
            int count=0;
            for(int i=0;i<Air;i++)
            {
                var s=stamps[i];
                float age=now-s.birth;
                if(age>=s.life || age<0) continue;
                float t=age/s.life;
                s.center-=s.forward*(t*1.2f);
                s.alpha*=1-t;
                s.center.y+=.18f+t*.46f;
                s.width+=t*1.5f;
                s.length+=t*2;
                s.forward.y=-.28f;
                Quad(s,ref count);
            }
            lastCount=count;
            target.enabled=count>0;
            if(count>0) Upload(mesh,count);
        }

        private void DrawPage(int page)
        {
            int count=0;
            int end=page*Batch+ground.Used(page);
            for(int j=page*Batch;j<end;j++)
            {
                var mark=ground.Items[j];
                float remaining=1-MarkLife.Fade(mark.Due,owner.MarkTick)/(float)MarkLife.FadeSteps;
                Quad(new Stamp {
                    center=new Vector3(mark.X,mark.Apron?-.005f:.012f,mark.Z),
                    forward=new Vector3(mark.DX,0,mark.DZ),
                    width=mark.Width,length=mark.Length,alpha=mark.Alpha*remaining,kind=mark.Apron?Turf:Grit
                },ref count);
            }
            if(count>0) Upload(pages[page],count);
            displays[page].enabled=visible && count>0;
        }

        private void Upload(Mesh model,int count)
        {
            bool resize=model.vertexCount!=count*4;
            if(resize) model.Clear();
            model.SetVertices(vertices,0,count*4);
            model.SetUVs(0,uv,0,count*4);
            if(resize)
            {
                model.SetNormals(normals,0,count*4);
                model.SetTriangles(indices,0,count*6,0,true);
            }
            else model.RecalculateBounds();
        }

        private void Quad(Stamp s,ref int count)
        {
            int level=Mathf.RoundToInt(s.alpha*Levels);
            if(level<=0) return;
            int k=count++*4;
            var a=s.forward*(s.length*.5f);
            var b=new Vector3(s.forward.z,0,-s.forward.x)*(s.width*.5f);
            vertices[k]=s.center-a-b;
            vertices[k+1]=s.center+a-b;
            vertices[k+2]=s.center+a+b;
            vertices[k+3]=s.center-a+b;
            // Dust was emitted at the wheel height and rises independently.
            // Conform retained impressions to the grade at all four corners.
            if(s.kind!=Dust)
                for(int i=k;i<k+4;++i)
                    vertices[i].y+=owner.TraceAltitude(vertices[i].x,vertices[i].z);
            float u=(s.kind+.02f)/Tiles, v=(level-.98f)/Levels;
            uv[k]=new Vector2(u,v);
            uv[k+1]=new Vector2(u,v+.96f/Levels);
            uv[k+2]=new Vector2(u+.96f/Tiles,v+.96f/Levels);
            uv[k+3]=new Vector2(u+.96f/Tiles,v);
        }
    }
}
