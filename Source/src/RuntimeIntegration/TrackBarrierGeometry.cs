using System;
using System.Collections.Generic;
using System.Linq;
using CircuitSuperExpand.TrackFormat;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    public sealed partial class ProofSceneGeometry
    {
        private void BuildMiteredBarrier(GameObject obj,PrimitivePlacement placement)
        {
            var vertices=new List<Vector3>();var visible=new List<int>();var closed=new List<int>();
            var p=placement.barrierProfile;
            bool joined=p!=null && p.Length==4;
            if(!joined) p=new[] {new Point3(-.5f,0,-.5f),new Point3(.5f,0,-.5f),
                                  new Point3(.5f,0,.5f),new Point3(-.5f,0,.5f)};
            var low=p.Select(v=>new Vector3(v.x,-.5f,v.z)).ToArray();
            var high=p.Select(v=>new Vector3(v.x,.5f,v.z)).ToArray();
            if(elevation!=null)
            {
                // Match both panels at their shared endpoints, including the
                // inside and outside of each mitre. Keep wall faces vertical.
                GradePrimitive(obj,placement,high);
                for(int i=0;i<4;++i)
                    low[i]=high[i]-Vector3.up*(1+.14f/placement.size.y);
            }
            // CCW XZ order: bottom points down, top points up.
            Action<Vector3,Vector3,Vector3,Vector3,bool> face=(a,b,c,d,show)=>{
                int n=vertices.Count;vertices.AddRange(new[]{a,b,c,d});var t=new[]{n,n+1,n+2,n,n+2,n+3};closed.AddRange(t);if(show)visible.AddRange(t);
            };
            face(low[0],low[1],low[2],low[3],false);
            face(high[3],high[2],high[1],high[0],true);
            for(int i=0;i<4;i++){int j=(i+1)%4;face(low[j],low[i],high[i],high[j],!joined||i==1||i==3);}
            // Shared end faces are collision-only: no coplanar render surfaces at seams.
            var mesh=Own(new Mesh {name="CSE mitered barrier faces"});mesh.vertices=vertices.ToArray();mesh.triangles=visible.ToArray();mesh.RecalculateNormals();mesh.RecalculateBounds();
            var uv=new Vector2[vertices.Count];for(int i=0;i<uv.Length;i++)uv[i]=new Vector2(vertices[i].z,vertices[i].y);mesh.uv=uv;
            obj.GetComponent<MeshFilter>().sharedMesh=mesh;
            var box=obj.GetComponent<Collider>();box.enabled=false;UnityEngine.Object.Destroy(box);
            var collision=Own(new Mesh {name="CSE closed barrier collision"});collision.vertices=vertices.ToArray();collision.triangles=closed.ToArray();collision.RecalculateBounds();
            var collider=obj.AddComponent<MeshCollider>();collider.sharedMesh=collision;collider.convex=true;
        }
    }
}
