using System.Linq;
using CircuitSuperExpand.TrackFormat;
using UnityEngine;
using UnityEngine.Rendering;

namespace CircuitSuperExpand.RuntimeIntegration
{
    public sealed partial class ProofSceneGeometry
    {
        private void BuildVisualScenery(VisualScenery scenery, Shader shader, int layer, int groundLayer, string circuitId, float cameraYaw)
        {
            var fixtures = scenery.meshes.Select(CircuitFloodlights.Match).ToArray();
            CircuitFloodlights lighting = waterfront ? Root.AddComponent<CircuitFloodlights>() : null;
            var registered = waterfront ? new bool[scenery.meshes.Length] : null;
            if(waterfront) lighting.City=true;
            var meshes = new Mesh[scenery.meshes.Length];
            var vertices = new Vector3[meshes.Length][];
            var paints = new Material[meshes.Length][];
            for (int asset = 0; asset < meshes.Length; asset++)
            {
                LoadSceneryAsset(scenery.meshes[asset], shader, obj => Own(obj),
                    out meshes[asset], out vertices[asset], out paints[asset], waterfront);
            }

            PitGarageDriverNames signs = null;
            var cameraForward = Quaternion.Euler(0, cameraYaw, 0) * Vector3.forward;
            foreach (var placement in WithCircuitLights(scenery, fixtures, circuitId))
            {
                var visual = Child("CSE authored scenery prefab", Root.transform);
                visual.layer = layer;
                visual.transform.localRotation = Quaternion.Euler(V(placement.rotation));
                visual.transform.localScale = V(placement.scale);
                // Baked scenery can have its origin above or below its feet.
                // Resolve the lowest vertex after the authored rotation and scale.
                var vertical = Vector3.Scale(Quaternion.Inverse(visual.transform.localRotation) * Vector3.up,
                    visual.transform.localScale);
                var mesh = meshes[placement.mesh];
                float bottom = vertical.x == 0 && vertical.z == 0 && vertical.y >= 0
                    ? mesh.bounds.min.y * vertical.y
                    : vertices[placement.mesh].Min(v => Vector3.Dot(vertical, v));
                visual.transform.localPosition = SceneryPosition(placement.position) - Vector3.up * bottom;
                if (waterfront && fixtures[placement.mesh] == null && placement.pitStall == 0)
                {
                    AdaptWaterfront(visual.transform, placement, mesh, vertices[placement.mesh], shader, layer);
                    bool paving=At(placement.position,195,80) && mesh.bounds.size.x>1200;
                    if(paving)
                    {
                        visual.name="CSE street paving";
                        visual.layer=groundLayer;
                    }
                    if(!registered[placement.mesh])
                    {
                        registered[placement.mesh]=true;
                        CityWindows(lighting,mesh,ref paints[placement.mesh],paving,placement.mesh);
                    }
                }
                visual.AddComponent<MeshFilter>().sharedMesh = mesh;
                var renderer = visual.AddComponent<MeshRenderer>();
                renderer.sharedMaterials = paints[placement.mesh];
                // Let towers, tunnel spans and garages occlude the moving sun.
                // Keep sea, distant terraces and roadway decals out of the shadow atlas.
                bool solid=elevation!=null && fixtures[placement.mesh]==null &&
                    mesh.bounds.size.y*placement.scale.y>2f && mesh.bounds.size.x<450 && mesh.bounds.size.z<450;
                renderer.shadowCastingMode=solid ? ShadowCastingMode.On : ShadowCastingMode.Off;
                if(elevation!=null) renderer.receiveShadows=true;
                var fixture = fixtures[placement.mesh];
                if (fixture != null)
                {
                    if (!lighting) lighting = Root.AddComponent<CircuitFloodlights>();
                    lighting.RoadProfile=elevation;
                    float scale = FitCircuitLight(visual.transform, fixture, circuitId, cameraForward);
                    lighting.AddBank(fixture, visual.transform, paints[placement.mesh], groundLayer, circuitId, cameraScale: scale);
                }
                if (placement.pitStall > 0)
                {
                    if (signs == null) signs = Root.AddComponent<PitGarageDriverNames>();
                    signs.Add(visual.transform, placement.pitStall - 1, V(placement.pitNameAnchor), layer);
                }
            }
        }

        // Split only vertical glazing. The same triangles keep their daytime paint.
        private void CityWindows(CircuitFloodlights lights,Mesh mesh,ref Material[] paints,bool paving,int seed)
        {
            int slots=paints.Length;
            Vector3[] points=null;
            for(int slot=0;slot<slots;slot++)
            {
                var paint=paints[slot];
                lights.CityPaint(paint,paving && slot==0);
                Color c=paint.GetColor("_BaseColor");
                if(c.b<c.r*1.19f || c.g<c.r*1.12f || c.r>.61f || c.a<.99f ||
                   (!paving && (mesh.bounds.size.y<4 || mesh.bounds.size.x>110)) ||
                   paint.IsKeywordEnabled("_EMISSION")) continue;
                if(points==null) points=mesh.vertices;
                var indices=mesh.GetTriangles(slot);
                var dark=new System.Collections.Generic.List<int>();
                var lit=new System.Collections.Generic.List<int>();
                for(int i=0;i<indices.Length;i+=3)
                {
                    var a=points[indices[i]];
                    var b=points[indices[i+1]];
                    var d=points[indices[i+2]];
                    var mid=(Vector3.Min(a,Vector3.Min(b,d))+Vector3.Max(a,Vector3.Max(b,d)))*.5f;
                    int floor=Mathf.FloorToInt(mid.y/3.4f);
                    int block=Mathf.FloorToInt((mid.x+mid.z)*.09f);
                    bool on=mid.y>1.7f && Mathf.Abs(Vector3.Cross(b-a,d-a).normalized.y)<.1f
                        && Mathf.Abs(floor*3+block+seed)%7<2;
                    var dest=on ? lit : dark;
                    dest.Add(indices[i]); dest.Add(indices[i+1]); dest.Add(indices[i+2]);
                }
                if(lit.Count==0) continue;
                int extra=paints.Length;
                var rooms=Own(new Material(paint));
                rooms.EnableKeyword("_EMISSION");
                rooms.SetColor("_EmissionColor",Color.black);
                lights.CityPaint(rooms,window:true);
                System.Array.Resize(ref paints,extra+1);
                paints[extra]=rooms;
                mesh.subMeshCount=extra+1;
                mesh.SetTriangles(dark.ToArray(),slot,false);
                mesh.SetTriangles(lit.ToArray(),extra,false);
            }
        }

        internal static void LoadSceneryAsset(string encoded, Shader shader, System.Action<Object> own,
            out Mesh mesh, out Vector3[] positions, out Material[] materials, bool readable = false)
        {
            var geometry = VisualSceneryCodec.Decode(encoded);
            mesh = new Mesh { name = "CSE authored scenery" };
            own(mesh);
            positions = geometry.vertices.Select(V).ToArray();
            mesh.vertices = positions;
            mesh.normals = geometry.normals.Select(p => V(p).normalized).ToArray();
            mesh.subMeshCount = geometry.surfaces.Length;
            for (int slot = 0; slot < geometry.surfaces.Length; slot++)
                mesh.SetTriangles(geometry.surfaces[slot].triangles, slot, false);
            mesh.RecalculateBounds();
            if (!readable) mesh.UploadMeshData(true);
            materials = geometry.surfaces.Select(surface => MakeSceneryPaint(shader, surface)).ToArray();
            foreach (var material in materials) own(material);
        }

        private Material SceneryPaint(Shader shader, VisualScenerySurface surface) => Own(MakeSceneryPaint(shader, surface));

        private static Material MakeSceneryPaint(Shader shader, VisualScenerySurface surface)
        {
            var material = new Material(shader) { name = "CSE authored scenery paint" };
            material.SetColor("_BaseColor", new Color(surface.color.x, surface.color.y, surface.color.z, surface.opacity));
            material.SetFloat("_Metallic", surface.metallic);
            material.SetFloat("_Smoothness", surface.smoothness);
            if (surface.opacity < 1)
            {
                material.SetOverrideTag("RenderType", "Transparent");
                material.SetFloat("_Surface", 1);
                material.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
                material.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
                material.SetFloat("_ZWrite", 0);
                material.SetFloat("_Cull", (float)CullMode.Off);
                material.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                material.SetShaderPassEnabled("ShadowCaster", false);
                material.renderQueue = (int)RenderQueue.Transparent;
            }
            var emission = V(surface.emission);
            if (emission.sqrMagnitude > 0)
            {
                material.EnableKeyword("_EMISSION");
                material.SetColor("_EmissionColor", new Color(emission.x, emission.y, emission.z, 1));
            }
            return material;
        }
    }
}
