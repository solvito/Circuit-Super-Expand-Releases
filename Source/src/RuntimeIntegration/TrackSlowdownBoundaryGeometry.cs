using System;
using CircuitSuperExpand.TrackFormat;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    public sealed partial class ProofSceneGeometry
    {
        // One upward-facing mesh without colliders, just inside the trigger.
        private void PaintSlowdownEdges(Shader shader, int layer)
        {
            var edges = slowdownBoundaryLayout.boundaries;
            if (edges.Length == 0) return;
            var vertices = new Vector3[edges.Length * 4];
            var triangles = new int[edges.Length * 6];
            for (int i = 0; i < edges.Length; i++)
            {
                var a = SceneryPosition(edges[i].begin) + Vector3.up * .025f;
                var b = SceneryPosition(edges[i].end) + Vector3.up * .025f;
                var delta = b - a;
                float scale = edges[i].stripeWidth /
                    (float)Math.Sqrt(delta.x * delta.x + delta.z * delta.z);
                var inward = new Vector3(-delta.z, 0, delta.x) * scale;
                int v = i * 4, t = i * 6;
                vertices[v] = a;
                vertices[v + 1] = b;
                vertices[v + 2] = a + inward;
                vertices[v + 3] = b + inward;
                triangles[t] = v; triangles[t + 1] = v + 2; triangles[t + 2] = v + 1;
                triangles[t + 3] = v + 1; triangles[t + 4] = v + 2; triangles[t + 5] = v + 3;
            }
            var mesh = Own(new Mesh { name = "Slowdown edge paint", vertices = vertices, triangles = triangles });
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            var paint = Own(new Material(shader) { name = "Slowdown ivory" });
            paint.SetColor("_BaseColor", new Color(1f, .98f, .89f));
            var obj = Child("Slowdown edge paint", Root.transform);
            obj.layer = layer;
            obj.AddComponent<MeshFilter>().sharedMesh = mesh;
            obj.AddComponent<MeshRenderer>().sharedMaterial = paint;
        }

        private void BuildSlowdownBoundaryVisuals(int visualLayer)
        {
            if(slowdownBoundaryLayout==null||slowdownBoundaryLayout.poles.Length==0)return;
            GameObject prefab=null;
            Bounds bounds=default(Bounds);
            Vector3 scale=Vector3.one;
            Impact.Materials.ImpactMaterialBase impact = null;
            if(!physicsOnly)
            {
                impact = GetNativeImpactMaterial(PoleImpact);
                prefab=DecorationPrefab(pole);
                bounds=DecorationBounds(prefab,prefab.transform);
                if(bounds.size.x<=.001f||bounds.size.y<=.001f||bounds.size.z<=.001f)
                    throw new InvalidOperationException("Slowdown boundary pole has empty visual bounds.");
                scale=new Vector3(.35f/bounds.size.x,1.6f/bounds.size.y,.35f/bounds.size.z);
            }
            var group=Child("Slowdown boundary poles ("+slowdownBoundaryLayout.poles.Length+")",Root.transform);
            group.layer=visualLayer;
            for(int i=0;i<slowdownBoundaryLayout.poles.Length;i++)
            {
                var container=Child("Slowdown boundary pole "+i,group.transform);
                container.transform.localPosition=SceneryPosition(slowdownBoundaryLayout.poles[i]);
                NativeBoundaryPolePhysics.Attach(container);
                // Every peer builds the capsule, body and joint.
                if(physicsOnly)continue;
                if (impact != null) AttachMovingImpact(container, impact);
                var support=Child("Pole model",container.transform);
                support.transform.localPosition=Vector3.up*.8f;
                support.transform.localScale=scale;
                var visual=UnityEngine.Object.Instantiate(prefab,support.transform,false);
                visual.name="Installed visual - "+pole.name;
                visual.transform.localPosition=-bounds.center;
                visual.transform.localRotation=Quaternion.identity;
                foreach(var renderer in visual.GetComponentsInChildren<MeshRenderer>(true))
                    renderer.sharedMaterial=DecorationPoleMaterial();
                foreach(var transform in visual.GetComponentsInChildren<Transform>(true))
                {transform.gameObject.layer=visualLayer;transform.gameObject.tag="Untagged";}
            }
            // The moving native-style poles do not change penalty trigger geometry.
            FeatureLog.Source.LogInfo("Prepared track-facing slowdown boundary: "+slowdownBoundaryLayout.poles.Length+" spring-mounted native poles; penalty geometry unchanged.");
        }

    }
}
