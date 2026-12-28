using System;
using System.IO;
using CircuitSuperExpand.TrackFormat;
using UnityEngine;
using UnityEngine.Rendering;

namespace CircuitSuperExpand.RuntimeIntegration
{
    public sealed partial class ProofSceneGeometry
    {
        // Presentation only: no collider, physics or per-circuit package data.
        // The visual ground extends under the horizon; the original apron and
        // its invisible perimeter continue to own all driving physics.
        private void BuildDistantLandscape(float minX, float maxX, float minZ, float maxZ, int layer, Shader fallbackShader, string circuitId, TrackData data)
        {
            float cx=(minX+maxX)*.5f, cz=(minZ+maxZ)*.5f;
            float halfX=(maxX-minX)*.5f, halfZ=(maxZ-minZ)*.5f;
            bool hockenheim = circuitId == "cse.hockenheim";
            float offset;
            bool approved = TryPanoramaOffset(circuitId, out offset);
            var painted = approved ? LoadPanorama(circuitId, hockenheim ? 8192 : 4096) : null;
            // Keep every chord outside the whole apron, with room for authored scenery.
            // Move the painted wrap in as one unit to avoid shearing the lower hedges.
            float radius=Mathf.Sqrt(halfX*halfX+halfZ*halfZ)+(painted != null ? 95f : 600f);
            float bottom=-120f, top=radius*.9f;
            // The native driving camera clips at 500m. The panorama and its
            // overhead cap must both fit from anywhere inside the circuit.
            Root.AddComponent<PackageHorizonClip>().RequiredDistance=radius*1.6f+Mathf.Sqrt(halfX*halfX+halfZ*halfZ)+100f;
            var unlit=Shader.Find("Universal Render Pipeline/Unlit");
            if(unlit==null||!unlit.isSupported) unlit=fallbackShader;
            var texture = Own(painted ?? CreateHorizonTexture(dryCoastalAppearance, autumnGroundAppearance));
            var material=Own(new Material(unlit){name="CSE distant landscape material"});
            material.SetTexture("_BaseMap",texture);material.SetColor("_BaseColor",Color.white);
            var dome=Child("Distant landscape and cloudy sky",Root.transform);dome.layer=layer;
            var mesh=Own(CreateHorizonMesh(cx, cz, radius, bottom, top, painted, offset));
            if (painted != null && unlit == fallbackShader)
            {
                // Player builds can strip URP/Unlit. Keep the matte evenly lit at
                // every azimuth instead of applying the sun around the cylinder.
                var normals = new Vector3[mesh.vertexCount];
                for (int i = 0; i < normals.Length; i++) normals[i] = Vector3.up;
                mesh.normals = normals;
                material.SetFloat("_Smoothness", 0);
                material.SetOverrideTag("CSEPaintedSky", "Lit");
                material.SetColor("_BaseColor", new Color(.65f, .65f, .65f));
            }
            dome.AddComponent<MeshFilter>().sharedMesh=mesh;
            var renderer=dome.AddComponent<MeshRenderer>();renderer.sharedMaterial=material;
            renderer.shadowCastingMode=ShadowCastingMode.Off;renderer.receiveShadows=false;

            // Meet the colliding apron at its edge and height.
            // Four adjoining strips start outside the authored apron so they
            // cannot z-fight with its colliding surface.
            var ground=Child("Distant grass continuation",Root.transform);ground.layer=layer;
            var floor=Own(new Mesh{name="CSE visual ground continuation"});
            float left=cx-radius,right=cx+radius,near=cz-radius,far=cz+radius;
            const float grassY = KerbRampBuilder.RunoffHeight;
            floor.vertices=new[]{
                new Vector3(left,grassY,near),new Vector3(left,grassY,far),new Vector3(minX,grassY,far),new Vector3(minX,grassY,near),
                new Vector3(maxX,grassY,near),new Vector3(maxX,grassY,far),new Vector3(right,grassY,far),new Vector3(right,grassY,near),
                new Vector3(minX,grassY,near),new Vector3(minX,grassY,minZ),new Vector3(maxX,grassY,minZ),new Vector3(maxX,grassY,near),
                new Vector3(minX,grassY,maxZ),new Vector3(minX,grassY,far),new Vector3(maxX,grassY,far),new Vector3(maxX,grassY,maxZ)};
            floor.triangles=new[]{0,1,2,0,2,3,4,5,6,4,6,7,8,9,10,8,10,11,12,13,14,12,14,15};
            ground.AddComponent<MeshFilter>().sharedMesh=floor;
            var groundRenderer = ground.AddComponent<MeshRenderer>();
            Material field;
            if (painted != null && circuitId != "cse.monaco") // Monaco has its own paved waterfront.
            {
                var landscape = new MiddleDistance(circuitId, data, new Vector3(cx,grassY,cz), radius);
                var palette = Own(new Texture2D(MiddleDistance.AtlasSize,MiddleDistance.AtlasSize,TextureFormat.RGBA32,true)
                {
                    name="CSE field palette", wrapMode=TextureWrapMode.Clamp, filterMode=FilterMode.Trilinear
                });
                landscape.Build(floor,palette);
                field = Own(new Material(fallbackShader) { name = circuitId + " distant fields" });
                // Only this private material can fade independently of drivable grass.
                field.SetOverrideTag("CSEMiddleDistance", "Exterior");
                field.SetTexture("_BaseMap",palette);
                field.SetColor("_BaseColor",Color.white);
                field.SetFloat("_Smoothness",0);
            }
            else
            {
                floor.RecalculateNormals();floor.RecalculateBounds();SurfaceMeshChannels(floor);
                field=SurfaceMaterial("drivingsurfacematerial-grass");
            }
            groundRenderer.sharedMaterial = field;
            groundRenderer.shadowCastingMode=ShadowCastingMode.Off;groundRenderer.receiveShadows=false;
        }

        // Only explicitly approved tracks use a painting. Angle runs from +X towards
        // +Z. The new landscapes read left to right when viewed from inside the ring.
        private static float Bearing(float degrees, float artworkX) =>
            degrees * Mathf.Deg2Rad + 2 * Mathf.PI * artworkX / 4096f;

        private static bool TryPanoramaOffset(string id, out float offset)
        {
            switch (id)
            {
                case "cse.hockenheim": offset = .264f; break; // Existing T2 alignment
                case "cse.phillip-island": offset = Bearing(96, 625); break; // Southern pasture
                case "cse.zandvoort": offset = Bearing(174, 425); break; // Behind the strand
                case "cse.monaco": offset = Bearing(144, 2900); break; // Skyline above the Casino district
                case "cse.astra-circuit": offset = Bearing(183, 288); break; // Observatory bay
                case "cse.barcelona": offset = Bearing(250, 500); break; // VallÃ¨s farmsteads
                case "cse.buenos-aires": offset = Bearing(260, 508); break; // Southern neighbourhoods
                case "cse.hungaroring": offset = Bearing(55, 512); break; // Sunflower slopes
                case "cse.indianapolis-road": offset = Bearing(213, 520); break; // City beyond the oval
                case "cse.interlagos": offset = Bearing(168, 381); break; // SÃ£o Paulo hills
                case "cse.jmg-faenza": offset = Bearing(27, 512); break; // Oriolo vineyards
                case "cse.monza-2":
                case "cse.track.20b4c410cb60": offset = Bearing(132, 530); break; // Brianza foothills
                case "cse.nurburgring-gp": offset = Bearing(173, 515); break; // Eifel valley
                case "cse.road-america": offset = Bearing(254, 500); break; // Dairy country
                case "cse.silverstone": offset = Bearing(163, 500); break; // Airfield edge
                case "cse.watkins-glen": offset = Bearing(48, 526); break; // Seneca Lake
                default: offset = 0; return false;
            }
            return true;
        }

        // The off-line painting wraps once. Keep the existing single draw, time-of-day
        // tint and lifetime, and discard the CPU pixels once the mip chain is uploaded.
        private static Texture2D LoadPanorama(string circuitId, int width)
        {
            Texture2D result = null;
            try
            {
                string artwork = circuitId == "cse.monaco" ? "cse.interlagos" :
                    circuitId == "cse.monza-2" ? "cse.track.20b4c410cb60" : circuitId;
                string resource = "CircuitSuperExpand.Horizon." + artwork + ".png";
                using (var input = typeof(ProofSceneGeometry).Assembly.GetManifestResourceStream(resource))
                using (var bytes = new MemoryStream())
                {
                    if (input == null || SystemInfo.maxTextureSize < width)
                        throw new InvalidDataException("Missing or unsupported panorama.");
                    input.CopyTo(bytes);
                    result = new Texture2D(2, 2, TextureFormat.RGBA32, true);
                    if (!ImageConversion.LoadImage(result, bytes.ToArray(), circuitId!="cse.monaco")
                        || result.width != width || result.height != 256)
                        throw new InvalidDataException("Invalid panorama dimensions or encoding.");
                    result.name = circuitId + " panorama";
                    result.wrapModeU = TextureWrapMode.Repeat;
                    result.wrapModeV = TextureWrapMode.Clamp;
                    result.filterMode = FilterMode.Trilinear;
                    return result;
                }
            }
            catch (Exception error)
            {
                if (result) UnityEngine.Object.Destroy(result);
                Debug.LogWarning("Using the standard countryside for " + circuitId + ". " + error.Message);
                return null;
            }
        }

        private static Mesh CreateHorizonMesh(float cx, float cz, float radius, float bottom, float top, Texture2D painted, float offset)
        {
            const int segments = 96;
            // Store the skyline at high density, reserving the top band for clear
            // sky. The original 8K artwork uses its own ground band and U direction.
            bool original = painted != null && painted.width == 8192;
            bool reverseU = painted != null && !original;
            float[] heights = { bottom, top };
            float[] v = { 0, 1 };
            if (painted != null)
            {
                float scale = 2 * Mathf.PI * radius / painted.width;
                heights = original
                    ? new[] { -3 * scale, 10 * scale, 112 * scale, top }
                    : new[] { -1.6f * scale, 4 * scale, 106 * scale, top };
                v = original ? new[] { 0f, 43f / 256, 156f / 256, 1f }
                             : new[] { 0f, 12f / 256, 160f / 256, 1f };
            }
            int rows = heights.Length;
            var vertices = new Vector3[(segments + 1) * rows + 1];
            var uv = new Vector2[vertices.Length];
            var triangles = new int[segments * (6 * (rows - 1) + 3)];
            int centre = vertices.Length - 1, t = 0;
            vertices[centre] = new Vector3(cx, top, cz);
            uv[centre] = new Vector2(.5f, 1);
            for (int i = 0; i <= segments; i++)
            {
                // Duplicate the seam vertices at the identical position with u=0/1.
                float angle = 2 * Mathf.PI * (i % segments) / segments + (painted != null ? offset : 0f);
                float u = (float)i / segments;
                float x = cx + radius * Mathf.Cos(angle), z = cz + radius * Mathf.Sin(angle);
                for (int j = 0; j < rows; j++)
                {
                    int b = i * rows + j;
                    vertices[b] = new Vector3(x, heights[j], z);
                    uv[b] = new Vector2(reverseU ? 1f - u : u, v[j]);
                    if (i == 0) continue;
                    int a = b - rows;
                    if (j == rows - 1)
                    {
                        triangles[t++] = centre; triangles[t++] = a; triangles[t++] = b;
                        continue;
                    }
                    triangles[t++] = a; triangles[t++] = b; triangles[t++] = a + 1;
                    triangles[t++] = b; triangles[t++] = b + 1; triangles[t++] = a + 1;
                }
            }
            var mesh = new Mesh { name = "CSE horizon cylinder", vertices = vertices, uv = uv, triangles = triangles };
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }

        // Seamless, deliberately soft painted landscape: distant rolling green
        // fields below a blue sky and broad white clouds. No external assets or
        // texture reads, and no per-frame work.
        private static Texture2D CreateHorizonTexture(bool dryCoastal = false,bool autumn = false)
        {
            const int width=1024,height=256;var pixels=new Color32[width*height];
            var lowSky=dryCoastal?new Color(.84f,.85f,.79f):new Color(.77f,.85f,.88f);
            var highSky=dryCoastal?new Color(.38f,.64f,.80f):new Color(.31f,.57f,.78f);
            var fieldLight=new Color(.46f,.56f,.40f);
            var fieldDark=new Color(.27f,.42f,.24f);
            if (dryCoastal) { fieldLight=new Color(.65f,.62f,.43f); fieldDark=new Color(.47f,.48f,.28f); }
            if (autumn) { fieldLight=new Color(.50f,.55f,.34f); fieldDark=new Color(.38f,.30f,.20f); }
            for(int x=0;x<width;x++)
            {
                float u=(float)x/(width-1),a=u*2*Mathf.PI;
                float hill=.165f+.012f*Mathf.Sin(a*3+.8f)+.006f*Mathf.Sin(a*7-1.4f)+.003f*Mathf.Sin(a*13);
                for(int y=0;y<height;y++)
                {
                    float v=(float)y/(height-1);Color color;
                    if(v<hill)
                    {
                        float variation=.5f+.5f*Mathf.Sin(a*19+Mathf.Sin(a*5));
                        float depth=Mathf.Clamp01((hill-v)/.08f);
                        color=Color.Lerp(fieldLight,fieldDark,depth*.7f+variation*.12f);
                    }
                    else
                    {
                        color=Color.Lerp(lowSky,highSky,Mathf.Clamp01((v-.16f)/.72f));
                        float wx=10+Mathf.Cos(a)*2.4f,wz=10+Mathf.Sin(a)*2.4f;
                        float n=Mathf.PerlinNoise(wx+v*2.1f,wz+v*4.4f);
                        float fine=Mathf.PerlinNoise(wx*2.1f+v*3,wz*2.1f+v*6);
                        float cloud=Mathf.Clamp01((n*.72f+fine*.28f-.52f)*4.2f);
                        float band=Mathf.Clamp01((v-.20f)*16)*Mathf.Clamp01((.83f-v)*5);
                        color=Color.Lerp(color,new Color(.96f,.97f,.96f),cloud*band*(dryCoastal?.48f:.82f));
                        float haze=Mathf.Clamp01((v-hill)*40);color=Color.Lerp(new Color(.65f,.72f,.65f),color,haze);
                    }
                    pixels[y*width+x]=color;
                }
            }
            var texture=new Texture2D(width,height,TextureFormat.RGBA32,false){name="CSE cloudy countryside horizon",wrapMode=TextureWrapMode.Clamp,filterMode=FilterMode.Bilinear};
            texture.SetPixels32(pixels);texture.Apply(false,true);return texture;
        }
    }
}
