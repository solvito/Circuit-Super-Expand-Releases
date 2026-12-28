using System.Linq;
using CircuitSuperExpand.TrackFormat;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    public sealed partial class ProofSceneGeometry
    {
        private void BuildRampedKerb(GameObject obj,PrimitivePlacement placement)
        {
            var source=KerbRampBuilder.Build(placement) ?? KerbRampBuilder.Build(new PrimitivePlacement {
                kind="kerb",kerbProfile=new KerbProfile {enabled=true,startHeight=1,endHeight=1}
            });
            var vertices=source.vertices.Select(V).ToArray();
            if(elevation!=null)GradePrimitive(obj,placement,vertices);
            var mesh=Own(new Mesh {name="CSE flush-entry kerb"});mesh.vertices=vertices;mesh.triangles=source.triangles;
            mesh.uv=source.vertices.Select(p=>new Vector2(p.x+.5f,p.z+.5f)).ToArray();mesh.RecalculateNormals();mesh.RecalculateBounds();
            obj.GetComponent<MeshFilter>().sharedMesh=mesh;
            var box=obj.GetComponent<Collider>();box.enabled=false;UnityEngine.Object.Destroy(box);
            // These are static track surfaces. A triangle collider preserves the
            // exact zero-height entry instead of inflating a convex wedge hull.
            obj.AddComponent<MeshCollider>().sharedMesh=mesh;
        }
    }
}
