using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CircuitSuperstars;
using Newtonsoft.Json;
using UnityEngine;
using UnityEngine.Rendering;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // One real spotlight per housing for cars and scenery. Project each individual
    // lens into a shared field for the road, pit and verge. A single road renderer
    // cannot receive a whole lap of additional lights in forward rendering.
    internal sealed class CircuitFloodlights : MonoBehaviour
    {
        internal sealed class Model
        {
            public string name {get;set;}
            public string mesh {get;set;}
            public float[] axes {get;set;}
        }
        private sealed class Library { public Model[] models {get;set;} }
        private static Model[] models;
        internal static Model Match(string mesh) => Models.FirstOrDefault(m => m.mesh == mesh)
            ?? Models.FirstOrDefault(m => TrackFormat.VisualSceneryCodec.SameMeshPayload(m.mesh, mesh));

        internal static Model[] Models
        {
            get
            {
                if (models==null)
                {
                    using(var stream=typeof(CircuitFloodlights).Assembly.GetManifestResourceStream("CircuitSuperExpand.TrackLightModels.json"))
                    using(var reader=new StreamReader(stream))
                        models=JsonConvert.DeserializeObject<Library>(reader.ReadToEnd()).models;
                }
                return models;
            }
        }

        private struct Beam
        {
            internal Vector3 origin,direction,panelNormal;
            internal float range,angle,weight,halfWidth,halfHeight;
            internal bool warm;
        }
        private struct Bank { internal Light spot; internal float intensity; internal int first,count; internal bool tower; }
        private readonly List<Beam> beams=new List<Beam>();
        private readonly List<Bank> banks=new List<Bank>();
        private readonly Dictionary<Material,Color> lenses=new Dictionary<Material,Color>();
        private struct Surface
        {
            internal Material material;
            internal Color primary,secondary,shade,painted,window;
            internal bool twoColours,hasPaint;
        }
        private readonly List<Surface> surfaces=new List<Surface>();
        private readonly PitCrewLighting crewLighting=new PitCrewLighting();
        internal void RegisterCrew(PitCrew crew)
        {
            try
            {
                // The crew root is the assigned service marker, even for a
                // shared team box. Sample once across the car's footprint.
                var p=transform.InverseTransformPoint(crew.transform.position);
                var samples=Bake(new Vector2(p.x-1.5f,p.z-1.5f),3,3,null,terrainFollowing?p.y:0);
                crewLighting.Register(crew,PitLightSample.Average(samples));
            }
            catch(Exception e)
            {
                FeatureLog.Source.LogWarning("Pit crew lighting unavailable: "+e.Message);
            }
        }
        internal MeshRenderer glow;
        internal Material field;
        internal bool City;

        internal void CityPaint(Material m,bool paving=false,bool window=false)
        {
            surfaces.Add(new Surface {material=m,primary=m.GetColor("_BaseColor"),
                shade=paving ? new Color(.32f,.36f,.46f) : new Color(.135f,.17f,.27f),
                window=window ? new Color(.43f,.235f,.084f,1) : Color.clear});
        }
        internal void RegisterGround(Material m,bool tarmac=false)
        {
            if(!m.HasProperty("_BaseColor") || !m.HasProperty("_BaseColor2")) return;
            bool paint=m.HasProperty("_PaintedColor");
            // Retain the native grass, sand and dirt colours in moonlight.
            // Tarmac still uses the original dark base under the lamp pools.
            surfaces.Add(new Surface {material=m,primary=m.GetColor("_BaseColor"),secondary=m.GetColor("_BaseColor2"),
                hasPaint=paint,painted=paint?m.GetColor("_PaintedColor"):Color.black,
                shade=tarmac?new Color(.12f,.16f,.245f):new Color(.34f,.43f,.52f),twoColours=true});
        }
        internal void RegisterTraces(Material marks, Material dust)
        {
            if(!marks || !dust) return;
            // At night the stamp only attenuates the existing surface. The
            // light field draws after all pages, so tyre trails in shadow
            // cannot add their own bright soil colour. Day restores the atlas.
            surfaces.Add(new Surface {material=marks,primary=marks.GetColor("_BaseColor"),
                shade=new Color(0,0,0,.56f)});
            surfaces.Add(new Surface {material=dust,primary=dust.GetColor("_BaseColor"),
                shade=new Color(.12f,.16f,.245f)});
        }
        private float lastPower=-1;
        private readonly bool profileFade=!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CSE_TEST_LIGHT_TRANSITION"));
        private long fadeTicks, peakTicks;
        private int updates,peakFrame;
        private static readonly int Power=Shader.PropertyToID("_CSETrackLightPower");

        internal void AddBank(Model model,Transform mount,Material[] paints,int groundLayer,string circuit,
            Vector3? focus=null,float? cameraScale=null)
        {
            bool tower=model.name=="02_Stadium", pit=model.name=="04_Pit";
            bool longThrow=circuit=="cse.monaco" || circuit=="cse.monza-2" || circuit=="cse.track.20b4c410cb60" || circuit=="cse.nurburgring-gp";
            float range=tower?(longThrow?34:30):pit?15:23;
            float angle=tower?74:pit?84:72;
            if(cameraScale.HasValue && !pit)
            {
                // Overlap adjacent banks at the edges of the racing line. Astra's
                // wider runoff needs extra reach even for the lower twin heads.
                bool wideAim=circuit=="cse.astra-circuit" || circuit=="cse.monaco";
                range=tower?(longThrow||wideAim?39:33):(wideAim?31:26);
                angle=tower?(longThrow||wideAim?90:84):(wideAim?91:83);
            }
            var lens=paints[tower?4:5];
            var tint=tower?new Color(1,.92f,.78f):new Color(.78f,.91f,1);
            lenses[lens]=lens.GetColor("_BaseColor");
            var a=model.axes;
            int count=a.Length/6;
            Vector3 centre=Vector3.zero,axis=Vector3.zero;
            // Original tracks sometimes need a longer throw to clear stands.
            // Aim the optical centre, keeping the lens spread and housing fixed.
            Quaternion steering=Quaternion.identity;
            float gain=1;
            if(focus.HasValue || cameraScale.GetValueOrDefault(1)<1 || (RoadProfile!=null && !pit))
            {
                Vector3 pivot=Vector3.zero, forward=Vector3.zero;
                for(int i=0;i<a.Length;i+=6)
                {
                    pivot+=new Vector3(a[i],a[i+2],a[i+1]);
                    forward+=new Vector3(a[i+3],a[i+5],a[i+4]);
                }
                if(focus.HasValue)
                {
                    Vector3 aimLocal=Quaternion.Inverse(mount.rotation)*(focus.Value-mount.TransformPoint(pivot/count));
                    steering=Quaternion.FromToRotation(forward,aimLocal);
                    float desired=aimLocal.magnitude*1.74f;
                    if (desired>44) angle=Mathf.Max(43f,angle*44f/desired);
                    gain=Mathf.Clamp(desired/range,1,2.8f);
                    range=Mathf.Max(range,desired);
                }
                else
                {
                    // A shorter mast must still aim at the same point on the ground.
                    var offset=mount.localRotation*Vector3.Scale(pivot/count,mount.localScale);
                    var before=mount.localPosition+offset/cameraScale.GetValueOrDefault(1);
                    var dir=mount.localRotation*forward;
                    if(dir.y<-.001f)
                    {
                        var target=before-dir*(before.y/dir.y);
                        if (RoadProfile!=null)
                        {
                            // Aim at the patch illuminated by this bank on level
                            // ground, then allow for the patch's actual altitude.
                            float ground=RoadProfile.Height(mount.localPosition.x,mount.localPosition.z);
                            target=before-dir*((before.y-ground)/dir.y);
                            target.y=RoadProfile.Height(target.x,target.z);
                        }
                        steering=Quaternion.FromToRotation(forward,Quaternion.Inverse(mount.localRotation)*
                            (target-mount.localPosition-offset));
                    }
                }
            }
            for(int i=0;i<a.Length;i+=6)
            {
                var local=new Vector3(a[i],a[i+2],a[i+1]);
                var aim=new Vector3(a[i+3],a[i+5],a[i+4]);
                centre+=local;
                axis+=steering*aim;
                beams.Add(new Beam {
                    origin=mount.localPosition+mount.localRotation*Vector3.Scale(local,mount.localScale),
                    panelNormal=mount.localRotation*aim.normalized,
                    direction=mount.localRotation*(steering*aim.normalized),range=range,angle=angle,
                    weight=(tower?(cameraScale.HasValue?1.22f:1.25f):1f)/count,warm=tower,
                    halfWidth=(tower?.39f:pit?.89f:.94f)*(focus.HasValue?mount.localScale.x:cameraScale??1),
                    halfHeight=(tower?.37f:pit?.22f:.47f)*(cameraScale??1)
                });
            }
            var lamp=new GameObject("CSE floodlight "+model.name);
            lamp.transform.SetParent(mount,false);
            lamp.transform.localPosition=centre/count;
            lamp.transform.localRotation=Quaternion.LookRotation(axis.normalized);
            var spot=lamp.AddComponent<Light>();
            spot.enabled=false;
            spot.type=LightType.Spot;
            spot.color=tint;
            spot.range=range;
            spot.spotAngle=angle+(pit?24:20);
            spot.innerSpotAngle=angle*.72f;
            spot.shadows=LightShadows.None;
            spot.cullingMask=~(1<<groundLayer);
            banks.Add(new Bank {spot=spot,first=beams.Count-count,count=count,tower=tower,intensity=(tower?260:pit?38:132)*gain*gain});
        }

        // Sample the actual tilted cones on the driving plane. Smooth the edges
        // and compress overlap to avoid hot white patches on the starting grid.
        internal Color32[] Bake(Vector2 min,float size,int width,float[] elevations=null,float plane=0,Color[] precise=null)
        {
            float step=size/width;
            var flux=new Vector2[width*width];
            foreach(var b in beams)
            {
                var o=b.origin;
                float radius=b.range*1.06f;
                int left=Math.Max(0,(int)((o.x-min.x-radius)/step));
                int right=Math.Min(width-1,(int)((o.x-min.x+radius)/step));
                int first=Math.Max(0,(int)((o.z-min.y-radius)/step));
                int last=Math.Min(width-1,(int)((o.z-min.y+radius)/step));
                float outer=Mathf.Cos((b.angle*.5f+4)*Mathf.Deg2Rad);
                float inner=Mathf.Cos(b.angle*.15f*Mathf.Deg2Rad);
                float peak=b.range*.52f;
                for(int z=first;z<=last;z++)
                {
                    float dz=min.y+(z+.5f)*step-o.z;

                    for(int x=left;x<=right;x++)
                    {
                        float dx=min.x+(x+.5f)*step-o.x;
                        float y=elevations==null?plane:elevations[z*width+x];
                        if(float.IsNaN(y)) continue;
                        float dy=y-o.y;
                        float yz=dz*b.direction.z+dy*b.direction.y;
                        float dist=(float)Math.Sqrt(dx*dx+dz*dz+dy*dy);
                        if(dist>=radius || dist<.01f) continue;
                        float cosine=(yz+dx*b.direction.x)/dist;
                        if(cosine<=outer) continue;
                        float falloff=Fade((radius-dist)/(b.range*.37f));
                        float lux=b.weight*Fade((cosine-outer)/(inner-outer))*falloff*
                            (1.6f/(.6f+dist*dist/(peak*peak)));
                        if(RoadProfile!=null && elevations!=null && x>0 && x+1<width && z>0 && z+1<width)
                        {
                            // Grade changes both the distance to a lamp and its
                            // incidence. Limit spill on the back side of a crest.
                            int c=z*width+x;
                            float sx=(elevations[c+1]-elevations[c-1])/(2*step);
                            float sz=(elevations[c+width]-elevations[c-width])/(2*step);
                            if (!float.IsNaN(sx+sz))
                            {
                                float projected=(sx*dx+sz*dz-dy)/Mathf.Sqrt(1+sx*sx+sz*sz);
                                lux*=Mathf.Clamp(projected/Mathf.Max(1,-dy),.28f,1.4f);
                            }
                        }
                        if(b.warm) flux[z*width+x].y+=lux;
                        else flux[z*width+x].x+=lux;
                    }
                }
            }
            var pixels=new Color32[flux.Length];
            for(int i=0;i<flux.Length;i++)
            {
                float sum=flux[i].x+flux[i].y;
                if(sum<=0) continue;
                float warm=flux[i].y/sum;
                float strength=sum*sum/(.65f+sum*sum);
                var light=new Color(.71f+.29f*warm,.86f,1-.31f*warm,strength);
                pixels[i]=light;
                if(precise!=null) precise[i]=light;
            }
            return pixels;
        }

        // A physical bank can cover a second section in front of it.
        // Widen a clear cone instead of spawning an unsupported light.
        internal bool Spread(Vector3 target,OriginalLampSites sites)
        {
            int selected=-1;
            float best=float.PositiveInfinity,reach=0,aperture=0;
            for(int i=0;i<banks.Count;i++)
            {
                var bank=banks[i];
                var lamp=bank.spot;
                Vector3 delta=target-lamp.transform.position;
                float distance=delta.magnitude;
                if(distance<1 || distance>(bank.tower?65:31)) continue;
                float deviation=Vector3.Angle(delta,lamp.transform.forward);
                if(deviation>46) continue;
                float angle=Mathf.Max(lamp.spotAngle-20,Mathf.Min(116,2*deviation+28));
                float range=Mathf.Max(lamp.range,distance*1.57f);
                float cost=deviation+distance*.65f;
                if(cost>=best || (range<=lamp.range && angle<=lamp.spotAngle-20)) continue;
                if(!sites.ClearBeam(lamp.transform.position,target+Vector3.up*.45f)) continue;
                best=cost; selected=i; reach=range; aperture=angle;
            }
            if(selected<0) return false;
            var source=banks[selected];
            source.spot.range=reach;
            source.spot.spotAngle=aperture+20;
            source.spot.innerSpotAngle=aperture*.72f;
            for(int k=source.first;k<source.first+source.count;k++)
            {
                var beam=beams[k];
                beam.angle=aperture;
                beam.range=reach;
                beams[k]=beam;
            }
            return true;
        }

        // A single-point form of the same attenuation used by Bake. Reject
        // distant sources before evaluating the angular terms.
        internal float Strength(Vector3 point)
        {
            float sum=0;
            foreach(var b in beams)
            {
                var delta=point-b.origin;
                float r=b.range*1.06f;
                float squared=delta.sqrMagnitude;
                if(squared>=r*r || squared<.0001f) continue;
                float distance=Mathf.Sqrt(squared);
                float outer=Mathf.Cos((b.angle*.5f+4)*Mathf.Deg2Rad);
                float cosine=Vector3.Dot(delta,b.direction)/distance;
                if(cosine<=outer) continue;
                float inner=Mathf.Cos(b.angle*.15f*Mathf.Deg2Rad);
                float peak=b.range*.52f;
                sum+=b.weight*Fade((cosine-outer)/(inner-outer))*Fade((r-distance)/(b.range*.37f))*
                    (1.6f/(.6f+squared/(peak*peak)));
            }
            return sum*sum/(.65f+sum*sum);
        }

        private static float Fade(float t) => t<=0?0:t>=1?1:t*t*(3-2*t);

        // The shipped race quality presets can disable additional lights. Only
        // change that switch while a floodlit circuit owns the active view.
        private readonly SpotlightQuality spotQuality=new SpotlightQuality();
        private readonly GradeShadowRange shadowRange=new GradeShadowRange();

        private void LateUpdate()
        {
            float power=Shader.GetGlobalFloat(Power);
            if(power>0)
            {
                spotQuality.Sync(GraphicsSettings.currentRenderPipeline,QualitySettings.GetQualityLevel());
            }
            if (RoadProfile!=null && QualitySettings.shadows!=ShadowQuality.Disable)
                shadowRange.Sync(GraphicsSettings.currentRenderPipeline,QualitySettings.GetQualityLevel());
            else shadowRange.Release();
            if(power>0 || RoadProfile!=null) originalGround?.Draw();
            if(power==lastPower && !crewLighting.Dirty) return;
            crewLighting.Apply(power);
            if(power==lastPower) return;
            long start=profileFade?System.Diagnostics.Stopwatch.GetTimestamp():0;
            bool switchState=lastPower<0 || (power>0)!=(lastPower>0);
            if(power>0 && lastPower<=0)
            {
                FeatureLog.Source.LogInfo("Circuit lights on: "+banks.Count+" banks, "+beams.Count+
                    " lenses, power="+power+", additional lights="+spotQuality.Mode);
            }
            if(power<=0 && lastPower>0) spotQuality.Release();
            foreach(var bank in banks)
            {
                bank.spot.intensity=power*bank.intensity*(City ? .52f : 1f);
                if(switchState) bank.spot.enabled=power>0;
            }
            foreach(var lens in lenses)
            {
                var color=lens.Value*(1+power*5);
                color.a=1;
                lens.Key.SetColor("_BaseColor",color);
            }
            foreach(var surface in surfaces)
            {
                // The native tarmac and grass include their own baked daylight.
                var shade=Color.Lerp(Color.white,surface.shade,power);
                surface.material.SetColor("_BaseColor",surface.primary*shade);
                if(surface.window.a>0)
                {
                    // Players with stripped emission variants still show warm glazing.
                    surface.material.SetColor("_BaseColor",Color.Lerp(surface.primary,new Color(1,.74f,.42f),power));
                    surface.material.SetColor("_EmissionColor",surface.window*power);
                }
                if(surface.twoColours) surface.material.SetColor("_BaseColor2",surface.secondary*shade);
                if(surface.hasPaint) surface.material.SetColor("_PaintedColor",surface.painted*shade);
            }
            if(glow)
            {
                if(switchState) glow.enabled=power>0;
                field.SetColor("_Color",new Color(1,1,1,power));
            }
            if(profileFade && (power>0 || lastPower>0))
            {
                long ticks=System.Diagnostics.Stopwatch.GetTimestamp()-start;
                fadeTicks+=ticks;updates++;
                if(ticks>peakTicks) { peakTicks=ticks; peakFrame=Time.frameCount; }
                if((int)(power*4)!=(int)(lastPower*4) || lastPower<=0 || power==0)
                {
                    double ms=1000d/System.Diagnostics.Stopwatch.Frequency;
                    FeatureLog.Source.LogInfo($"Light transition power={power:F4} frame={Time.frameCount} updates={updates} meanCPU={fadeTicks*ms/updates:F3}ms peakCPU={peakTicks*ms:F3}ms peakFrame={peakFrame}");
                }
            }
            lastPower=power;
        }
        private void OnDisable()
        {
            if(City)
            {
                Shader.SetGlobalFloat("_CSECityReceivers",0);
                Shader.SetGlobalInt("_CSEBeamCount",0);
            }
            shadowRange.Release();
            crewLighting.Apply(0);
            spotQuality.Release();
            lastPower=-1;
        }
        // Draw just in front of each panel. Lens highlights must stay visible even
        // in players that stripped the Lit shader's emission and bloom variants.
        internal void BuildLensMesh(Mesh mesh)
        {
            var verts=new List<Vector3>();
            var colors=new List<Color>();
            var indices=new List<int>();
            foreach(var b in beams)
            {
                var right=Vector3.Cross(b.panelNormal,Vector3.up).normalized;
                var up=Vector3.Cross(right,b.panelNormal);
                var center=b.origin+b.panelNormal*.018f;
                var tint=b.warm?new Color(1,.84f,.55f):new Color(.58f,.84f,1);
                int columns=b.warm?1:b.halfHeight<.3f?2:3;
                int rows=columns==3?2:1;
                for(int j=0;j<rows;j++)
                for(int i=0;i<columns;i++)
                {
                    var dx=right*(b.halfWidth/columns);
                    var dy=up*(b.halfHeight/rows);
                    var mid=center+dx*(2*i+1-columns)+dy*(2*j+1-rows);
                    dx*=.93f;dy*=.91f;
                    int k=verts.Count;
                    verts.Add(mid-dx-dy);verts.Add(mid+dx-dy);
                    verts.Add(mid+dx+dy);verts.Add(mid-dx+dy);
                    for(int v=0;v<4;v++) colors.Add(Color.Lerp(Color.white,tint,.21f));
                    indices.AddRange(new[]{k,k+1,k+2,k,k+2,k+3});
                }

                // A small core and soft outer glow follow the tilted housing.
                // No camera overlay. Normal depth testing occludes these behind scenery.
                const int segments=18;
                int first=verts.Count;
                for(int r=0;r<5;r++)
                {
                    float radius=r==0?0:r==1?.42f:r==2?.78f:r==3?1.32f:2.1f;
                    tint.a=(r==0?.75f:r==1?.48f:r==2?.17f:r==3?.039f:0)*(b.warm?.61f:1);
                    for(int s=0;s<segments;s++)
                    {
                        float a=2*Mathf.PI*s/segments;
                        var offset=right*(Mathf.Cos(a)*(b.halfWidth+.7f))+up*(Mathf.Sin(a)*(b.halfHeight+.68f));
                        int k=verts.Count;
                        verts.Add(center+b.panelNormal*.16f+offset*radius);
                        colors.Add(tint);
                        if(r==0) continue;
                        int next=first+r*segments+(s+1)%segments;
                        indices.Add(k-segments); indices.Add(k); indices.Add(next);
                        indices.Add(k-segments); indices.Add(next); indices.Add(next-segments);
                    }
                }
            }
            mesh.indexFormat=IndexFormat.UInt32;
            mesh.SetVertices(verts); mesh.SetColors(colors); mesh.SetTriangles(indices,0);
            mesh.UploadMeshData(true);
        }

        // Road bounce for the original venues. Dense foliage can leave a
        // short bend in shadow even after all unobstructed sites are filled.
        // Carry reflected light from the adjoining pools along the road, never
        // from an unrelated parallel straight on the other side of a wall.
        internal Vector2[] OriginalRoad { private get; set; }
        private void RoadSpill(Vector2 min,float step,int width,Color32[] direct,float[] indirect,float[] levels)
        {
            var path=OriginalRoad;
            if(path==null || path.Length<2 || levels==null) return;
            var rows=new List<Vector2>();
            float carry=0;
            for(int i=1;i<path.Length;i++)
            {
                var v=path[i]-path[i-1];
                float length=v.magnitude;
                if(length<.001f) continue;
                for(;carry<length;carry+=2)
                    rows.Add(path[i-1]+v*(carry/length));
                carry-=length;
            }
            int n=rows.Count;
            if(n==0) return;
            var origin=new int[n];
            var source=new float[n];
            for(int j=0;j<n;j++)
            {
                var local=(rows[j]-min)/step;
                int x=Mathf.Clamp(Mathf.FloorToInt(local.x),0,width-1);
                int z=Mathf.Clamp(Mathf.FloorToInt(local.y),0,width-1);
                origin[j]=z*width+x;
                source[j]=direct[origin[j]].a/255f;
            }
            // Only direct light contributes. Bound the reach to 54 metres
            // along the route and taper both directions and both verges.
            int reach=Mathf.CeilToInt(9/step);
            for(int j=0;j<n;j++)
            {
                float spill=0;
                for(int k=-27;k<=27;k++)
                {
                    float neighbour=source[((j+k)%n+n)%n];
                    spill=Mathf.Max(spill,neighbour*Fade(1-Mathf.Abs(k)/28f));
                }
                if(spill<.01f) continue;
                int c=origin[j],cx=c%width,cz=c/width;
                for(int z=Math.Max(0,cz-reach);z<=Math.Min(width-1,cz+reach);z++)
                for(int x=Math.Max(0,cx-reach);x<=Math.Min(width-1,cx+reach);x++)
                {
                    int index=z*width+x;
                    if(float.IsNaN(levels[index]) || float.IsNaN(levels[c]) ||
                        Mathf.Abs(levels[index]-levels[c])>2f) continue;
                    float lit=direct[index].a/255f;
                    if(lit>=.5f) continue;
                    var p=min+new Vector2(x+.5f,z+.5f)*step;
                    float across=Fade((9f-Vector2.Distance(rows[j],p))/6);
                    float received=.40f*spill*across*(1-Fade(lit*2));
                    indirect[index]=Mathf.Max(indirect[index],received);
                }
            }
            if (RoadProfile!=null || Environment.GetEnvironmentVariable("CSE_TEST_FULL_NIGHT")=="1")
            {
                int missed=0,unlit=0;
                float lowest=1;
                foreach(int cell in origin)
                {
                    if(float.IsNaN(levels[cell])) { missed++; continue; }
                    float total=direct[cell].a/255f+indirect[cell];
                    lowest=Mathf.Min(lowest,total);
                    if(total<.08f) unlit++;
                }
                FeatureLog.Source.LogInfo($"Road spill check: samples={n}, no ground={missed}, below 0.08={unlit}, minimum={lowest:F4}");
            }
            OriginalRoad=null;
        }

        private bool terrainFollowing;
        private OriginalGroundLight originalGround;
        private void BuildOriginalField(Vector2 min,float size,Func<float,float,float> height,Action<UnityEngine.Object> own)
        {
            terrainFollowing=true;
            int width=Mathf.Clamp(Mathf.CeilToInt(size),128,1024);
            float step=size/width;
            var elevations=new float[width*width];
            for(int i=0;i<elevations.Length;i++) elevations[i]=float.NaN;
            foreach(var bank in banks)
            {
                var p=transform.InverseTransformPoint(bank.spot.transform.position);
                int x0=Mathf.FloorToInt((p.x-min.x)/step), z0=Mathf.FloorToInt((p.z-min.y)/step);
                int radius=Mathf.CeilToInt(bank.spot.range*1.1f/step)+3;
                for(int z=Math.Max(0,z0-radius);z<=Math.Min(width-1,z0+radius);z++)
                for(int x=Math.Max(0,x0-radius);x<=Math.Min(width-1,x0+radius);x++)
                {
                    int cell=z*width+x;
                    if(float.IsNaN(elevations[cell]))
                        elevations[cell]=height(min.x+(x+.5f)*step,min.y+(z+.5f)*step);
                }
            }
            var pixels=Bake(min,size,width,elevations);
            var bounce=IndirectGroundLight.Bake(pixels,width,step);
            RoadSpill(min,step,width,pixels,bounce,elevations);
            originalGround=new OriginalGroundLight(gameObject,min,size,width,pixels,bounce,own);
        }

        internal CircuitSuperExpand.TrackFormat.RoadElevation RoadProfile;
        private void BuildPackageField(Vector2 min,float size,Action<UnityEngine.Object> own)
        {
            // Grade-aware light samples use the same local coordinates as the road.
            int width=Mathf.Clamp(Mathf.CeilToInt(size*1.35f),192,1024);
            float step=size/width;
            var precise=new Color[width*width];
            float[] grade = null;
            if (RoadProfile != null)
            {
                terrainFollowing = true;
                grade = new float[width*width];
                for (int i=0; i<grade.Length; i++) grade[i]=float.NaN;
                foreach (var b in beams)
                {
                    int x0=Mathf.FloorToInt((b.origin.x-min.x)/step), z0=Mathf.FloorToInt((b.origin.z-min.y)/step);
                    int radius=Mathf.CeilToInt(b.range*1.06f/step)+2;
                    for (int z=Math.Max(0,z0-radius); z<=Math.Min(width-1,z0+radius); z++)
                    for (int x=Math.Max(0,x0-radius); x<=Math.Min(width-1,x0+radius); x++)
                    {
                        int i=z*width+x;
                        if (float.IsNaN(grade[i])) grade[i]=RoadProfile.Height(min.x+(x+.5f)*step,min.y+(z+.5f)*step);
                    }
                }
            }
            var pixels=Bake(min,size,width,grade,precise:precise);
            var bounce=IndirectGroundLight.Bake(pixels,width,step);
            if (RoadProfile!=null) RoadSpill(min,step,width,pixels,bounce,grade);
            // Concrete blocks have individual, scene-owned paints. Sample the
            // adjacent spill once so unlit walls don't stay bright white.
            foreach(var renderer in GetComponentsInChildren<MeshRenderer>(true))
            {
                if(!renderer.name.EndsWith(" - barrier",StringComparison.Ordinal)) continue;
                var m=renderer.sharedMaterial;
                if(!m || m.name!="CSE primitive material") continue;
                var p=transform.InverseTransformPoint(renderer.transform.position);
                int x=Mathf.Clamp((int)((p.x-min.x)/step),0,width-1);
                int z=Mathf.Clamp((int)((p.z-min.y)/step),0,width-1);
                int index=z*width+x;
                float spill=pixels[index].a/255f+bounce[index];
                surfaces.Add(new Surface {material=m,primary=m.GetColor("_BaseColor"),
                    shade=Color.Lerp(new Color(.19f,.23f,.34f),Color.white,City ? spill*.48f : spill)});
            }
            // Texture coordinates in the receiver shader use world space.
            var origin=transform.position;
            originalGround=new OriginalGroundLight(gameObject,min+new Vector2(origin.x,origin.z),
                size,width,pixels,bounce,own,precise,graded:RoadProfile!=null,city:City);
        }

        internal void BuildField(int groundLayer,int wallLayer,Vector2 min,float size,
            Action<UnityEngine.Object> own,Func<float,float,float> height=null)
        {
            var shader=Shader.Find("Hidden/Internal-Colored");
            if(!shader || !shader.isSupported)
                throw new InvalidOperationException("Missing circuit light vertex colour shader.");
            var mat=field=new Material(shader) {name="CSE additive circuit lighting"};
            own(mat);
            mat.SetInt("_SrcBlend",(int)BlendMode.SrcAlpha);
            mat.SetInt("_DstBlend",(int)BlendMode.One);
            mat.SetInt("_ZWrite",0);
            mat.SetInt("_ZTest",(int)CompareFunction.LessEqual);
            mat.SetInt("_Cull",(int)CullMode.Off);
            mat.renderQueue=(int)RenderQueue.Transparent+1;
            MeshRenderer Add(Mesh mesh,int layer)
            {
                var obj=new GameObject(mesh.name);
                obj.transform.SetParent(transform,false);
                obj.layer=layer;
                obj.AddComponent<MeshFilter>().sharedMesh=mesh;
                var renderer=obj.AddComponent<MeshRenderer>();
                renderer.sharedMaterial=mat;
                renderer.shadowCastingMode=ShadowCastingMode.Off;
                renderer.receiveShadows=false;
                renderer.enabled=false;
                return renderer;
            }
            if(height!=null) BuildOriginalField(min,size,height,own);
            else BuildPackageField(min,size,own);
            var glowMesh=new Mesh {name="CSE luminous panels"};
            own(glowMesh);
            BuildLensMesh(glowMesh);
            glow=Add(glowMesh,wallLayer);
            FeatureLog.Source.LogInfo("Circuit lighting ready: surface receivers, lens vertices="+
                glowMesh.vertexCount+", space="+QualitySettings.activeColorSpace);
        }
    }

    public sealed partial class ProofSceneGeometry
    {
        private void BuildFloodlightMap(CircuitFloodlights lights,int groundLayer,int wallLayer)
        {
            foreach(var surface in surfaceMaterials)
                lights.RegisterGround(surface.Value,surface.Key.EndsWith("tarmac",StringComparison.Ordinal));
            lights.RoadProfile=elevation;
            if(elevation!=null)
            {
                var vertices=RoadMesh.vertices;
                var path=new Vector2[vertices.Length/2+1];
                for (int i=0;i<path.Length-1;i++)
                {
                    var c=(vertices[i*2]+vertices[i*2+1])*.5f;
                    path[i]=new Vector2(c.x,c.z);
                }
                path[path.Length-1]=path[0];
                lights.OriginalRoad=path;
            }
            lights.RegisterTraces(groundTracePaint,airborneDustPaint);
            lights.BuildField(groundLayer,wallLayer,paintMinimum-new Vector2(WorldOrigin.x,WorldOrigin.z),paintSize,obj=>Own(obj));
            var service=Root.GetComponent<PackagePitServiceArea>();
            if(service) service.CrewSpawned=lights.RegisterCrew;
        }
    }
}
