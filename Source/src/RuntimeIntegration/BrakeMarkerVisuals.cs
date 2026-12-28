using System;
using System.Linq;
using CircuitSuperExpand.TrackFormat;
using UnityEngine;
using UnityEngine.Rendering;

namespace CircuitSuperExpand.Visuals
{
    // Shared actual mesh construction for runtime, editor preview and saved prefabs.
    public static class BrakeMarkerVisuals
    {
        public static Material[] Materials(Shader shader)
        {
            return BrakeMarkerMeshBuilder.Palette.Select((p,i)=> {
                var m=new Material(shader) {name="CSE brake marker paint "+i};
                m.SetColor("_BaseColor",new Color(p.x,p.y,p.z,1));
                if(m.HasProperty("_Color"))m.SetColor("_Color",new Color(p.x,p.y,p.z,1));
                if(m.HasProperty("_Smoothness"))m.SetFloat("_Smoothness",.08f);
                if(m.HasProperty("_Metallic"))m.SetFloat("_Metallic",0);
                return m;
            }).ToArray();
        }
        public static Mesh Mesh(BrakeMarkerMesh data,string name)
        {
            var mesh=new Mesh {name=name,vertices=data.vertices.Select(p=>new Vector3(p.x,p.y,p.z)).ToArray(),subMeshCount=data.triangles.Length};
            for(int i=0;i<data.triangles.Length;i++)mesh.SetTriangles(data.triangles[i],i);
            mesh.RecalculateNormals();mesh.RecalculateBounds();return mesh;
        }
        public static GameObject Part(string name,Transform parent,Mesh mesh,Material[] materials,int layer)
        {
            var obj=new GameObject(name);obj.transform.SetParent(parent,false);obj.layer=layer;
            obj.AddComponent<MeshFilter>().sharedMesh=mesh;
            var renderer=obj.AddComponent<MeshRenderer>();renderer.sharedMaterials=materials;
            renderer.shadowCastingMode=ShadowCastingMode.Off;renderer.receiveShadows=false;
            return obj;
        }
        public static Quaternion Facing(Camera camera,Vector3 position)
        {
            // Align to each rendering camera (including split-screen/overview),
            // keeping text upright on screen. The real block clamp never moves.
            var normal=camera.orthographic?-camera.transform.forward:camera.transform.position-position;
            return normal.sqrMagnitude<.001f?Quaternion.identity:Quaternion.LookRotation(-normal,camera.transform.up);
        }
    }
}
