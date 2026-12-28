using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using CircuitSuperExpand.TrackFormat;
using CircuitSuperstars;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    public sealed partial class ProofSceneGeometry
    {
        private readonly Dictionary<string,Material> surfaceMaterials=new Dictionary<string,Material>();
        private Texture2D roadDetail,grassDetail,authoredWear,transparentOverlay;
        private Vector2 paintMinimum;
        private float paintSize;
        private GroundPaintSnapshot groundPaint;
        internal PaintSurfaceManager GroundPainter => groundPaint?.Painter;

        // Only the last clean CPU map survives a restart (at most 3 MiB of pixels).
        // The scene owns its Unity textures and its own mutable copy of the rubber.
        private static SurfacePixels lastSurface;
        private sealed class SurfacePixels
        {
            internal readonly SurfacePaintRaster raster;
            internal readonly Color32[] asphalt, grass;
            internal readonly byte[] initialWear;
            internal readonly int stride;
            internal SurfacePixels(SurfacePaintRaster raster, int stride)
            {
                this.raster = raster;
                this.stride = stride;
                asphalt = new Color32[SurfacePaintRaster.Resolution * SurfacePaintRaster.Resolution];
                grass = new Color32[asphalt.Length];
                initialWear = new byte[asphalt.Length * stride];
            }
        }

        private void PrepareSurfaceRendering(CircuitSuperExpand.TrackFormat.TrackData data,RoadRibbonMesh road)
        {
            if(physicsOnly) return;
            var bounds=data.features!=null?data.features.groundBounds:new RectXZ {
                minX=road.Vertices.Min(p=>p.x)-30,maxX=road.Vertices.Max(p=>p.x)+30,
                minZ=road.Vertices.Min(p=>p.z)-30,maxZ=road.Vertices.Max(p=>p.z)+30};
            paintSize=Mathf.Max(bounds.maxX-bounds.minX,bounds.maxZ-bounds.minZ)+4;
            paintMinimum=new Vector2(WorldOrigin.x+(bounds.minX+bounds.maxX-paintSize)/2,WorldOrigin.z+(bounds.minZ+bounds.maxZ-paintSize)/2);
            const int resolution=SurfacePaintRaster.Resolution;
            // The shader samples only red. Keep full map resolution while
            // reducing each dynamic upload to 256 KiB on R8-capable devices.
            wearStride = SystemInfo.SupportsTextureFormat(TextureFormat.R8) ? 1 : 4;
            var pixels = lastSurface;
            if (pixels == null || pixels.stride != wearStride ||
                !pixels.raster.Matches(data, paintMinimum.x, paintMinimum.y, paintSize, WorldOrigin.x, WorldOrigin.z))
            {
                var raster = new SurfacePaintRaster(data, paintMinimum.x, paintMinimum.y, paintSize, WorldOrigin.x, WorldOrigin.z);
                pixels = new SurfacePixels(raster, wearStride);
                DrawSurfacePixels(pixels, data.roadWidth);
                lastSurface = pixels;
            }
            wearPixels = (byte[])pixels.initialWear.Clone();
            roadDetail=Map("CSE own asphalt variation",resolution,pixels.asphalt);
            grassDetail=Map("CSE own grass variation",resolution,pixels.grass);
            authoredWear = Own(new Texture2D(resolution,resolution,wearStride == 1 ? TextureFormat.R8 : TextureFormat.RGBA32,false,true)
                {name="CSE accumulated rubber",wrapMode=TextureWrapMode.Clamp,filterMode=FilterMode.Bilinear});
            authoredWear.LoadRawTextureData(wearPixels);
            authoredWear.Apply(false,false);
            transparentOverlay=Map("CSE empty colour overlay",1,new[]{new Color32(0,0,0,0)});
        }

        private static void DrawSurfacePixels(SurfacePixels pixels, float roadWidth)
        {
            const int resolution = SurfacePaintRaster.Resolution;
            var distances = pixels.raster.Distances();
            for(int z=0;z<resolution;z++) for(int x=0;x<resolution;x++)
            {
                int i=z*resolution+x;
                float px=pixels.raster.X(x), pz=pixels.raster.Z(z);
                float distance=distances[i];
                float broad=Mathf.PerlinNoise(px*.027f+73,pz*.027f+31),fine=Mathf.PerlinNoise(px*.16f+11,pz*.16f+23);
                float edge=Mathf.Clamp01((distance-roadWidth*.3f)/(roadWidth*.2f));
                byte roadTone=(byte)Mathf.RoundToInt(Mathf.Clamp01(.34f+.2f*broad+.1f*edge)*255);
                float patch=.72f*broad+.28f*fine;
                float grassShade=.09f+.82f*Mathf.SmoothStep(0,1,Mathf.InverseLerp(.39f,.61f,patch));
                byte grassTone=(byte)Mathf.RoundToInt(Mathf.Clamp01(grassShade)*255);
                byte rubber=(byte)Mathf.RoundToInt(.035f*Mathf.Clamp01(1-distance/(roadWidth*.22f))*255);
                pixels.asphalt[i]=new Color32(roadTone,roadTone,roadTone,255);
                pixels.grass[i]=new Color32(grassTone,grassTone,grassTone,255);
                pixels.initialWear[i * pixels.stride] = rubber;
                if (pixels.stride == 4) pixels.initialWear[i * pixels.stride + 3] = 255;
            }
        }
        private Texture2D Map(string name,int resolution,Color32[] pixels)
        {
            var texture=Own(new Texture2D(resolution,resolution,TextureFormat.RGBA32,false,true) {name=name,wrapMode=TextureWrapMode.Clamp,filterMode=FilterMode.Bilinear});
            texture.SetPixels32(pixels);texture.Apply(false,true);return texture;
        }
        private Material SurfaceMaterial(string surface)
        {
            // In the physics-only path the shared road/pit builders assign this
            // only to disabled renderers. Native driving-surface descriptors are
            // still assigned independently to every physical ground collider.
            if(physicsOnly) return null;
            Material existing;if(surfaceMaterials.TryGetValue(surface,out existing)) return existing;
            bool tarmac=surface.EndsWith("tarmac",StringComparison.Ordinal);
            var source=InstalledMaterial(tarmac?"Tarmac Dirt Oval":"Grass Mat Dirt Oval");
            if(source.shader==null || source.shader.name!="CustomShaders/Ground/PaintableGround" || !source.shader.isSupported || source.GetTexture("_MainTexture")==null)
                throw new InvalidOperationException("Installed native ground shader/texture is unavailable: "+source.name);
            var material=Own(new Material(source) {name="CSE native surface - "+surface});
            material.SetTexture("_DetailsMap",tarmac?roadDetail:grassDetail);
            material.SetTexture("_ExtraColor",transparentOverlay);material.SetFloat("_DetailsMapTiling",1);
            if(tarmac)
            {
                material.SetColor("_BaseColor",new Color(.40f,.42f,.45f,1));material.SetColor("_BaseColor2",new Color(.24f,.26f,.29f,1));
                material.SetColor("_PaintedColor",new Color(.10f,.105f,.115f,1));material.SetFloat("_BaseSmoothness",.32f);material.SetFloat("_WearSmoothness",.45f);
            }
            else if(autumnGroundAppearance && surface.EndsWith("grass",StringComparison.Ordinal))
            {
                material.SetColor("_BaseColor",new Color(.62f,.395f,.205f,1));
                material.SetColor("_BaseColor2",new Color(.36f,.255f,.16f,1));
                material.SetColor("_PaintedColor",new Color(.23f,.15f,.09f,1));
                material.SetFloat("_BaseSmoothness",.04f);
            }
            else if(dryCoastalAppearance && surface.EndsWith("grass",StringComparison.Ordinal))
            {
                material.SetColor("_BaseColor",new Color(.91f,.76f,.49f));
                material.SetColor("_BaseColor2",new Color(.73f,.54f,.30f));
                material.SetColor("_PaintedColor",new Color(.54f,.36f,.18f));
                material.SetFloat("_BaseSmoothness",0);
            }
            else if(surface.EndsWith("grass",StringComparison.Ordinal))
            {
                material.SetColor("_BaseColor",lushGroundAppearance?new Color(.49f,.64f,.24f):new Color(.62f,.64f,.27f));
                material.SetColor("_BaseColor2",lushGroundAppearance?new Color(.25f,.45f,.16f):new Color(.31f,.47f,.18f));
                material.SetColor("_PaintedColor",new Color(.27f,.22f,.13f,1));
                material.SetFloat("_BaseSmoothness",0);
            }
            else
            {
                var color=SurfaceColor(surface);
                material.SetColor("_BaseColor",color*1.12f);material.SetColor("_BaseColor2",color*.76f);
                material.SetColor("_PaintedColor",color*.65f);
                material.SetFloat("_BaseSmoothness",surface.EndsWith("ice",StringComparison.Ordinal)?.7f:0);
            }
            surfaceMaterials.Add(surface,material);
            FeatureLog.Source.LogInfo("Native surface material: "+surface+"; shader="+material.shader.name+"; texture="+material.GetTexture("_MainTexture").name+"; own detail map="+material.GetTexture("_DetailsMap").name);
            return material;
        }
        private static Material InstalledMaterial(string name)
        {
            var found=Resources.FindObjectsOfTypeAll<Material>().FirstOrDefault(m=>m!=null&&m.name==name);
            if(found!=null) return found;
            // The pinned Addressables bundle uses GUID keys, not source file paths.
            string address=name=="Tarmac Dirt Oval"?"0b04f72fc4c6e5e4e83cc32fe1ce708d":name=="Grass Mat Dirt Oval"?"55c6700a960afda4b970b0746c99ff7b":null;
            foreach(var bundle in AssetBundle.GetAllLoadedAssetBundles())
            {
                if(address!=null&&bundle.Contains(address))
                {
                    found=bundle.LoadAsset<Material>(address);
                    if(found!=null&&found.name==name)return found;
                }
                string key=bundle.GetAllAssetNames().FirstOrDefault(p=>string.Equals(Path.GetFileNameWithoutExtension(p),name,StringComparison.OrdinalIgnoreCase));
                if(key!=null) {found=bundle.LoadAsset<Material>(key);if(found!=null) return found;}
            }
            throw new InvalidOperationException("Required installed track material is not loaded: "+name);
        }
        private static void SurfaceMeshChannels(Mesh mesh)
        {
            var vertices=mesh.vertices;mesh.colors=Enumerable.Repeat(Color.white,vertices.Length).ToArray();
            mesh.tangents=Enumerable.Repeat(new Vector4(1,0,0,1),vertices.Length).ToArray();mesh.uv=vertices.Select(p=>new Vector2(p.x,p.z)).ToArray();
        }
        // Elevated patches, like the apron, keep one shared collider and
        // render mesh. The top must stay 30 mm above the local road along
        // the whole painted rectangle, even on a change of gradient.
        private Mesh GradedPatch(GameObject obj)
        {
            var transform = obj.transform;
            var position = transform.localPosition;
            var scale = transform.localScale;
            var rotation = transform.localRotation;
            int nx = Mathf.Clamp(Mathf.CeilToInt(scale.x),1,96);
            int nz = Mathf.Clamp(Mathf.CeilToInt(scale.z),1,96);
            var points = new Vector3[(nx+1)*(nz+1)];
            var triangles = new int[6*nx*nz];
            for(int z=0;z<=nz;++z)
                for(int x=0;x<=nx;++x)
                {
                    var p = new Vector3(x/(float)nx-.5f,.5f,z/(float)nz-.5f);
                    var q = position + rotation*Vector3.Scale(p,scale);
                    p.y += elevation.Height(q.x,q.z)/scale.y;
                    int i = z*(nx+1)+x;
                    points[i] = p;
                    if(x==nx || z==nz) continue;
                    int j=i+nx+1, t=(z*nx+x)*6;
                    triangles[t]=i;triangles[t+1]=j;triangles[t+2]=j+1;
                    triangles[t+3]=i;triangles[t+4]=j+1;triangles[t+5]=i+1;
                }
            var mesh=Own(new Mesh {name="CSE graded surface patch",vertices=points,triangles=triangles});
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            var box = obj.GetComponent<Collider>();
            box.enabled=false;
            UnityEngine.Object.Destroy(box);
            obj.AddComponent<MeshCollider>().sharedMesh=mesh;
            obj.GetComponent<MeshFilter>().sharedMesh=mesh;
            return mesh;
        }

        private void ApplySurfaceMaterial(GameObject obj,string surface)
        {
            var graded = elevation==null ? null : GradedPatch(obj);
            if(physicsOnly) return;
            var filter=obj.GetComponent<MeshFilter>();
            var mesh=graded ?? Own(UnityEngine.Object.Instantiate(filter.sharedMesh));mesh.name="CSE native surface channels";
            SurfaceMeshChannels(mesh);filter.sharedMesh=mesh;obj.GetComponent<Renderer>().sharedMaterial=SurfaceMaterial(surface);
        }
        private void ConfigureGroundPaint()
        {
            if(physicsOnly) return;
            var managers=SceneComponents<PaintSurfaceManager>(scene).Where(m=>m.isActiveAndEnabled).ToArray();
            if(managers.Length!=1 || managers[0].paintTexture==null) throw new InvalidOperationException("Expected one native tyre-mark painter for custom ground materials.");
            groundPaint=new GroundPaintSnapshot(managers[0]);groundPaint.Apply(paintMinimum,paintSize,authoredWear);
            Root.GetComponent<ProofSceneGeometryLifetime>().BeforeRelease=groundPaint.Restore;
        }
        private sealed class GroundPaintSnapshot
        {
            private readonly PaintSurfaceManager manager;
            internal PaintSurfaceManager Painter => manager;
            private readonly Vector3 position;
            private readonly float dimensions;
            private readonly Texture wear,globalWear;
            private readonly Vector4 minimum,size;
            private Texture installedWear;
            private bool restored;
            private static readonly MethodInfo SetDimensions=typeof(PaintSurfaceManager).GetMethod("SetDimensions",BindingFlags.Instance|BindingFlags.NonPublic);
            internal GroundPaintSnapshot(PaintSurfaceManager manager)
            {
                this.manager=manager;position=manager.transform.position;dimensions=manager.dimensions;wear=manager.preWearMap;
                globalWear=Shader.GetGlobalTexture("_ExtraWearMap");minimum=Shader.GetGlobalVector("GroundPaintSpaceUVMin");size=Shader.GetGlobalVector("GroundPaintSpaceUVMax");
            }
            internal void Apply(Vector2 minimum,float size,Texture wear)
            {
                if(SetDimensions==null) throw new MissingMethodException("PaintSurfaceManager.SetDimensions");
                installedWear=wear;manager.transform.position=new Vector3(minimum.x+size/2,position.y,minimum.y+size/2);
                manager.dimensions=size;manager.preWearMap=wear;SetDimensions.Invoke(manager,null);Shader.SetGlobalTexture("_ExtraWearMap",wear);
                FeatureLog.Source.LogInfo("Native tyre-mark painter fitted to authored ground: dimensions="+size+"; original track wear map replaced by own map.");
            }
            internal void Restore()
            {
                if(restored)return;restored=true;
                bool ownsGlobals=Shader.GetGlobalTexture("_ExtraWearMap")==installedWear;
                if(manager!=null)
                {
                    manager.transform.position=position;manager.dimensions=dimensions;manager.preWearMap=wear;
                    if(ownsGlobals&&SetDimensions!=null)SetDimensions.Invoke(manager,null);
                }
                if(!ownsGlobals)return;
                Shader.SetGlobalTexture("_ExtraWearMap",globalWear);Shader.SetGlobalVector("GroundPaintSpaceUVMin",minimum);Shader.SetGlobalVector("GroundPaintSpaceUVMax",size);
            }
        }
    }
}
