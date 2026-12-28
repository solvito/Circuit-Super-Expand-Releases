using CircuitSuperExpand.TrackFormat;
using UnityEngine;
using UnityEngine.Rendering;

namespace CircuitSuperExpand.RuntimeIntegration
{
    public sealed partial class ProofSceneGeometry
    {
        private void BuildAutumnLeafLitter(TrackData data,Shader shader,int layer)
        {
            var leaves=AutumnGroundLayout.Build(data);
            if (leaves.Length==0) return;
            var palette=new[] {
                new Color32(141,83,43,255),new Color32(172,105,48,255),
                new Color32(175,127,62,255),new Color32(121,63,40,255),
                new Color32(145,102,64,255)
            };
            var texture=Own(new Texture2D(palette.Length,1,TextureFormat.RGBA32,false) {
                name="CSE autumn leaf palette",filterMode=FilterMode.Point,wrapMode=TextureWrapMode.Clamp
            });
            texture.SetPixels32(palette);
            texture.Apply(false,true);
            var material=Own(new Material(shader) {name="CSE autumn leaf litter"});
            material.SetTexture("_BaseMap",texture);
            material.SetColor("_BaseColor",Color.white);
            material.SetFloat("_Smoothness",0);

            var vertices=new Vector3[leaves.Length*4];
            var uv=new Vector2[vertices.Length];
            var indices=new int[leaves.Length*6];
            const float aboveGrass=-.085f;
            for (int i=0;i<leaves.Length;i++)
            {
                var leaf=leaves[i];
                var axis=new Vector3(Mathf.Cos(leaf.yaw),0,Mathf.Sin(leaf.yaw));
                var side=new Vector3(-axis.z,0,axis.x);
                var centre=new Vector3(leaf.x,aboveGrass,leaf.z);
                int v=i*4,t=i*6;
                vertices[v]=centre-axis*(leaf.length*.56f);
                vertices[v+1]=centre+side*(leaf.width*.46f);
                vertices[v+2]=centre+axis*(leaf.length*.44f);
                vertices[v+3]=centre-side*(leaf.width*.54f);
                for (int k=0;k<4;k++) uv[v+k]=new Vector2((leaf.palette+.5f)/palette.Length,.5f);
                indices[t]=v;indices[t+1]=v+1;indices[t+2]=v+2;
                indices[t+3]=v;indices[t+4]=v+2;indices[t+5]=v+3;
            }

            var mesh=Own(new Mesh {name="CSE combined autumn leaf litter"});
            mesh.vertices=vertices;mesh.uv=uv;mesh.triangles=indices;
            mesh.RecalculateNormals();mesh.RecalculateBounds();mesh.UploadMeshData(true);
            var obj=Child("Autumn leaf litter - visual only",Root.transform);
            obj.layer=layer;
            obj.AddComponent<MeshFilter>().sharedMesh=mesh;
            var renderer=obj.AddComponent<MeshRenderer>();
            renderer.sharedMaterial=material;
            renderer.shadowCastingMode=ShadowCastingMode.Off;
            FeatureLog.Source.LogInfo("Autumn ground: one visual leaf mesh, "+leaves.Length+" leaves.");
        }
    }
}
