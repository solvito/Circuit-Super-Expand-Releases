using System;
using System.Collections.Generic;
using System.Linq;
using CircuitSuperExpand.TrackFormat;
using UnityEngine;
using UnityEngine.Rendering;

namespace CircuitSuperExpand.RuntimeIntegration
{
    public sealed partial class ProofSceneGeometry
    {
        private static bool IsGrandstandPart(PrimitivePlacement item)
        {return item.kind=="scenery-box"&&item.physics!=PropPhysics.Solid&&item.id.StartsWith("monza-venue-stand-",StringComparison.Ordinal);}

        // Ordinary editable scenery boxes in the package. Combine only our
        // stand pieces at runtime, retaining separate culling for the two stands.
        private void BuildGrandstands(PrimitivePlacement[] placements,Shader shader,int layer)
        {
            var materials=new Dictionary<Point3,Material>();
            foreach(var stand in placements.Where(IsGrandstandPart).GroupBy(p=>string.Join("-",p.id.Split('-').Take(4))))
            foreach(var palette in stand.GroupBy(p=>p.color))
            {
                var vertices=new List<Vector3>();var triangles=new List<int>();var uv=new List<Vector2>();
                foreach(var part in palette)
                {
                    var transform=Matrix4x4.TRS(FeaturePosition(part),Quaternion.Euler(0,part.yaw,0),V(part.size));
                    for(int face=0;face<6;face++)
                    {
                        int index=vertices.Count;
                        for(int corner=0;corner<4;corner++)
                        {
                            vertices.Add(transform.MultiplyPoint3x4(StandCube[face*4+corner]));
                            uv.Add(new Vector2(corner==1||corner==2?1:0,corner>=2?1:0));
                        }
                        triangles.AddRange(new[]{index,index+1,index+2,index,index+2,index+3});
                    }
                }
                var mesh=Own(new Mesh {name=stand.Key+" static seating batch"});
                mesh.SetVertices(vertices);mesh.SetTriangles(triangles,0);mesh.SetUVs(0,uv);mesh.RecalculateNormals();mesh.RecalculateBounds();
                Material material;
                if(!materials.TryGetValue(palette.Key,out material))
                {
                    material=Own(new Material(shader) {name="CSE static grandstand palette"});
                    material.SetColor("_BaseColor",new Color(palette.Key.x,palette.Key.y,palette.Key.z,1));
                    if(material.HasProperty("_Smoothness"))material.SetFloat("_Smoothness",.08f);
                    materials.Add(palette.Key,material);
                }
                var obj=Child(stand.Key+" - static colour batch",Root.transform);obj.layer=layer;
                obj.AddComponent<MeshFilter>().sharedMesh=mesh;
                var renderer=obj.AddComponent<MeshRenderer>();renderer.sharedMaterial=material;
                renderer.shadowCastingMode=ShadowCastingMode.Off;renderer.receiveShadows=false;
                // No Collider, Animator, Update or network component.
            }
        }
        private static readonly Vector3[] StandCube={
            new Vector3(-.5f,-.5f,.5f),new Vector3(.5f,-.5f,.5f),new Vector3(.5f,.5f,.5f),new Vector3(-.5f,.5f,.5f),
            new Vector3(.5f,-.5f,-.5f),new Vector3(-.5f,-.5f,-.5f),new Vector3(-.5f,.5f,-.5f),new Vector3(.5f,.5f,-.5f),
            new Vector3(.5f,-.5f,.5f),new Vector3(.5f,-.5f,-.5f),new Vector3(.5f,.5f,-.5f),new Vector3(.5f,.5f,.5f),
            new Vector3(-.5f,-.5f,-.5f),new Vector3(-.5f,-.5f,.5f),new Vector3(-.5f,.5f,.5f),new Vector3(-.5f,.5f,-.5f),
            new Vector3(-.5f,.5f,.5f),new Vector3(.5f,.5f,.5f),new Vector3(.5f,.5f,-.5f),new Vector3(-.5f,.5f,-.5f),
            new Vector3(-.5f,-.5f,-.5f),new Vector3(.5f,-.5f,-.5f),new Vector3(.5f,-.5f,.5f),new Vector3(-.5f,-.5f,.5f)};
    }
}
