using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // Use the same triangles as the opaque ground pass. A height grid can
    // interpolate irradiance, but cannot reproduce raised kerbs and verges.
    internal sealed class OriginalGroundLight
    {
        private struct Surface
        {
            public MeshRenderer source;
            public Transform batch;
            public Mesh mesh;
            public int index;
            public bool day;
            public MaterialPropertyBlock data;
        }

        private readonly List<Surface> surfaces = new List<Surface>();
        private readonly Material material;
        private readonly Material windows;
        private readonly MeshRenderer skyline;
        private readonly Mesh skylineMesh;

        // The painted Monaco wrap uses the Interlagos tower palette. Generate a
        // stable, mipmapped half-height mask once, leaving the original RGB intact.
        private static Texture2D WindowMask(Texture2D art)
        {
            int width=art.width;
            var pixels=art.GetPixels32();
            var mask=new byte[width*128];
            var random=new System.Random(815);
            for(int x=2;x<width-3;x+=3)
            {
                int phase=random.Next(4);
                for(int y=35+phase;y<107;y+=4)
                {
                    int i=y*width+x;
                    if(!Facade(pixels[i]) || !Facade(pixels[i+1]) ||
                       !Facade(pixels[i-width]) || !Facade(pixels[i+width]) || random.Next(100)>=39) continue;
                    byte glow=(byte)random.Next(95,240);
                    mask[i]=glow;
                    mask[i+1]=(byte)(glow*.83f);
                    mask[i-width]=mask[i+width]=(byte)(glow*.31f);
                    mask[i-1]=(byte)(glow*.16f);
                }
            }
            art.Apply(false,true);
            var map=new Texture2D(width,128,TextureFormat.R8,true,true)
                {name="Monaco skyline windows",wrapModeU=TextureWrapMode.Repeat,
                 wrapModeV=TextureWrapMode.Clamp,filterMode=FilterMode.Trilinear};
            map.SetPixelData(mask,0);
            map.Apply(true,true);
            return map;
        }

        private static bool Facade(Color32 p)
        {
            switch((p.r<<16)|(p.g<<8)|p.b)
            {
                case 0x67798B: case 0x747F8B: case 0x78878A:
                case 0x967976: case 0x917671: case 0x99A9B4:
                case 0x7A8B9A: case 0xF7DDAD: case 0xE5BAA2:
                case 0xE6C090: case 0xEAD5BB: case 0xF0DBC2: return true;
                default: return false;
            }
        }
        private readonly bool daylight;
        private static readonly int Power = Shader.PropertyToID("_CSETrackLightPower");

        private static Shader LoadShader(Action<Object> own)
        {
            const string resource = "CircuitSuperExpand.OriginalGround.bundle";
            AssetBundle bundle;
            using(var stream = typeof(OriginalGroundLight).Assembly.GetManifestResourceStream(resource))
            {
                if(stream == null) throw new InvalidDataException(resource);
                using(var buffer = new MemoryStream())
                {
                    stream.CopyTo(buffer);
                    bundle = AssetBundle.LoadFromMemory(buffer.ToArray());
                }
            }
            if (!bundle) throw new InvalidDataException("Cannot open " + resource);
            try
            {
                var shader = bundle.LoadAsset<Shader>("Assets/OriginalGround.shader");
                if(!shader || !shader.isSupported)
                    throw new InvalidOperationException("Unsupported original circuit lighting shader.");
                own(shader);
                return shader;
            }
            finally { bundle.Unload(false); }
        }

        internal OriginalGroundLight(GameObject owner, Vector2 min, float size, int width,
            Color32[] direct, float[] indirect, Action<Object> own, Color[] precise = null, bool graded = false, bool city = false)
        {
            bool package = precise != null;
            material = new Material(LoadShader(own)) {name="CSE original ground illumination"};
            own(material);
            daylight = package && graded && material.HasProperty("_CSEGradeReceiver");
            if (daylight)
            {
                material.EnableKeyword("CSE_GRADED_ROAD");
                if (city)
                {
                    material.SetFloat("_CityReceiver",.54f);
                    Shader.SetGlobalFloat("_CSECityReceivers",1);
                }
                material.SetFloat("_CSEDstBlend", (float)BlendMode.OneMinusSrcAlpha);
            }
            var format = package && SystemInfo.SupportsTextureFormat(TextureFormat.RGBAHalf)
                ? TextureFormat.RGBAHalf : TextureFormat.RGBA32;
            var texture = new Texture2D(width, width, format, false, true)
            {
                name="CSE ground irradiance", wrapMode=TextureWrapMode.Clamp, filterMode=FilterMode.Bilinear
            };
            own(texture);
            var texels = package ? null : new Color32[direct.Length];
            var reflected = new Color(.81f,.91f,1);
            for(int i=0;i<direct.Length;i++)
            {
                Color c=package ? precise[i] : (Color)direct[i];
                // Store premultiplied light so bilinear filtering fades to
                // black without pulling in a discoloured edge at zero flux.
                Color light=c*(c.a*(.68f+.32f*c.a)) + reflected*indirect[i];
                if(package) precise[i]=light;
                else texels[i]=light;
            }
            if(package) texture.SetPixels(precise);
            else texture.SetPixels32(texels);
            texture.Apply(false,true);
            material.SetTexture("_Field",texture);
            material.SetVector("_Map",new Vector4(min.x,min.y,1/size,1/size));

            var blocks = new Dictionary<Material,MaterialPropertyBlock>();
            // Patches can share a material with the road. Keep a distinct
            // block for the two actual road meshes to avoid double shading.
            var roads = daylight ? new Dictionary<Material,MaterialPropertyBlock>() : null;
            // Package geometry is built under an inactive root. Only that root
            // belongs to the track, never the native bootstrap scene underneath.
            var kerbs = new Dictionary<Color32,List<CombineInstance>>();
            foreach(var root in package ? new[] {owner} : owner.scene.GetRootGameObjects())
            foreach(var r in root.GetComponentsInChildren<MeshRenderer>(package))
            {
                if(!r.enabled) continue;
                if(city && r.name=="Distant landscape and cloudy sky" &&
                   r.sharedMaterial.GetTexture("_BaseMap") is Texture2D art &&
                   art.name=="cse.monaco panorama" && art.isReadable)
                {
                    skyline=r;
                    skylineMesh=r.GetComponent<MeshFilter>().sharedMesh;
                    var map=WindowMask(art);
                    own(map);
                    windows=new Material(material.shader){name="Monaco distant apartments"};
                    own(windows);
                    windows.EnableKeyword("CSE_SKY_WINDOWS");
                    windows.SetTexture("_Field",map);
                    continue;
                }
                if(city && r.name.StartsWith("Grass apron",StringComparison.Ordinal)) continue;
                if(city && r.name=="CSE street paving")
                {
                    // RaisePaving replaces submesh zero with the actual draped apron.
                    var paving = new MaterialPropertyBlock();
                    paving.SetVector("_Reflectance",new Vector4(.14f,.135f,.126f,1));
                    surfaces.Add(new Surface {source=r,mesh=r.GetComponent<MeshFilter>().sharedMesh,data=paving});
                    continue;
                }
                if(package && (r.name.EndsWith(" - kerb",StringComparison.Ordinal)
                    || city && r.name.EndsWith(" - barrier",StringComparison.Ordinal)))
                {
                    var kerb = r.GetComponent<MeshFilter>()?.sharedMesh;
                    if(kerb && kerb.isReadable && r.sharedMaterial)
                    {
                        Color32 paint = r.sharedMaterial.GetColor("_BaseColor");
                        if(!kerbs.TryGetValue(paint,out var list))
                            kerbs.Add(paint,list=new List<CombineInstance>());
                        list.Add(new CombineInstance {mesh=kerb,
                            transform=owner.transform.worldToLocalMatrix*r.localToWorldMatrix});
                    }
                    continue;
                }
                var paints=r.sharedMaterials;
                for(int j=0;j<paints.Length;j++)
                {
                    // Some native road markings and aprons use the wall or
                    // default layer. Exclude alpha-cutout signage and pit crews.
                    if(!paints[j] || paints[j].shader.name!="CustomShaders/Ground/PaintableGround") continue;
                    var mesh=r.GetComponent<MeshFilter>()?.sharedMesh;
                    int index=r.subMeshStartIndex+j;
                    if(!mesh || index>=mesh.subMeshCount) continue;
                    Material m=paints[j];
                    bool road = daylight && (r.name.StartsWith("Road - ",StringComparison.Ordinal)
                        || r.name == "Continuous pit tarmac");
                    var cache = road ? roads : blocks;
                    if(!cache.TryGetValue(m,out var block))
                    {
                        block = new MaterialPropertyBlock();
                        block.SetVector("_Reflectance",package ? PackageReflectance(m) : Reflectance(m));
                        if (road)
                        {
                            // Leave enabled native shadow receivers alone.
                            bool native = r.receiveShadows && m.HasProperty("_ReceiveShadows")
                                && m.GetFloat("_ReceiveShadows") > .5f && !m.IsKeywordEnabled("_RECEIVE_SHADOWS_OFF");
                            block.SetFloat("_CSEGradeReceiver", native ? -1f : .25f);
                        }
                        cache.Add(m,block);
                    }
                    surfaces.Add(new Surface {source=r,mesh=mesh,index=index,data=block,day=road});
                }
            }
            // Hundreds of static kerb blocks share a few colours. Combine only
            // the illumination pass, leaving the ramp geometry and colliders alone.
            foreach(var group in kerbs)
            {
                var mesh=new Mesh {name="CSE kerb light receivers",indexFormat=IndexFormat.UInt32};
                own(mesh);
                mesh.CombineMeshes(group.Value.ToArray(),true,true);
                mesh.UploadMeshData(true);
                var block=new MaterialPropertyBlock();
                Color paint=group.Key;
                block.SetVector("_Reflectance",paint.linear*.14f);
                surfaces.Add(new Surface {batch=owner.transform,mesh=mesh,data=block});
            }
            FeatureLog.Source.LogInfo((package?"Added":"Original")+" circuit ground receivers: "+surfaces.Count);
        }

        private static Vector4 PackageReflectance(Material paint)
        {
            if(paint.name.EndsWith("tarmac",StringComparison.Ordinal))
                return new Vector4(.18f,.185f,.19f,1);
            if(paint.name.IndexOf("grass",StringComparison.OrdinalIgnoreCase)>=0)
            {
                var tint=paint.GetColor("_BaseColor").linear;
                return tint.g>tint.r ? new Vector4(.034f,.074f,.031f,1) : new Vector4(.10f,.059f,.025f,1);
            }
            return Reflectance(paint);
        }

        // The built-in ground colours already contain a blue night grade.
        // Balance the added diffuse light in linear space. The graded base
        // retains the track grain, tyre marks and original painted pattern.
        private static Vector4 Reflectance(Material paint)
        {
            var label=paint.name.ToLowerInvariant();
            if(label.Contains("kerb") || label.Contains("curb")) return new Vector4(.066f,.062f,.045f,1);
            if(label.Contains("line") && !label.Contains("black")) return new Vector4(.175f,.166f,.112f,1);
            var tint=paint.HasProperty("_BaseColor") ? paint.GetColor("_BaseColor").linear : Color.white;
            if(label.Contains("grass") || tint.g>tint.r*1.18f && tint.g>tint.b)
                return new Vector4(.021f,.054f,.023f,1);
            if(label.Contains("dirt") || label.Contains("sand") || tint.r>tint.g*1.32f && tint.r>tint.b)
                return new Vector4(.087f,.061f,.036f,1);
            return new Vector4(.094f,.091f,.04f,1);
        }

        internal void Draw()
        {
            // Static batches have world vertices and share a mesh. Use the
            // renderer matrix and its own submesh range, never the entire batch.
            bool dayOnly = daylight && Shader.GetGlobalFloat(Power) <= 0;
            if(!dayOnly && windows && skyline && skyline.enabled && skyline.gameObject.activeInHierarchy)
                Graphics.DrawMesh(skylineMesh,skyline.localToWorldMatrix,windows,skyline.gameObject.layer,null,0,
                    null,ShadowCastingMode.Off,false,null,LightProbeUsage.Off);
            foreach(var s in surfaces)
            {
                if(dayOnly && !s.day) continue;
                if(s.batch)
                {
                    Graphics.DrawMesh(s.mesh,s.batch.localToWorldMatrix,material,8,null,0,
                        s.data,ShadowCastingMode.Off,true,null,LightProbeUsage.Off);
                    continue;
                }
                var r=s.source;
                if(!r || !r.enabled || !r.gameObject.activeInHierarchy) continue;
                Graphics.DrawMesh(s.mesh,r.localToWorldMatrix,material,r.gameObject.layer,null,s.index,
                    s.data,ShadowCastingMode.Off,true,null,LightProbeUsage.Off);
            }
        }
    }
}
