using System;
using CircuitSuperExpand.TrackFormat;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    public sealed partial class ProofSceneGeometry
    {
        private RoadElevation elevation;
        private bool waterfront;
        private Vector3 Graded(Point3 p) => V(elevation == null ? p : elevation.Lift(p));

        private Quaternion SlopeRotation(Vector3 p, float yaw)
        {
            var f = Quaternion.Euler(0,yaw,0)*Vector3.forward;
            var right = Vector3.Cross(Vector3.up,f);
            float Pitch(Vector3 v)
            {
                var a=p-v*.5f; var b=p+v*.5f;
                return elevation.Height(b.x,b.z)-elevation.Height(a.x,a.z);
            }
            f.y=Pitch(f); right.y=Pitch(right);
            return Quaternion.LookRotation(f,Vector3.Cross(f,right));
        }

        // The harbour uses a fixed waterline. This is the edge of the actual
        // Port Hercule mesh, in the same local space as the authoring recipe.
        private static readonly Vector2[] Quay = {
            new Vector2(550.00000f,731.00000f), new Vector2(550.00000f,539.00000f), new Vector2(380.00000f,345.00000f), new Vector2(369.00000f,311.00000f),
            new Vector2(352.00000f,280.00000f), new Vector2(345.00000f,242.00000f), new Vector2(359.00000f,238.00000f), new Vector2(355.00000f,223.00000f),
            new Vector2(341.00000f,227.00000f), new Vector2(334.00000f,200.00000f), new Vector2(348.00000f,196.00000f), new Vector2(344.00000f,180.00000f),
            new Vector2(330.00000f,184.00000f), new Vector2(324.00000f,161.00000f), new Vector2(313.00000f,139.00000f), new Vector2(298.00000f,118.00000f),
            new Vector2(276.00000f,100.00000f), new Vector2(258.00000f,91.00000f), new Vector2(247.00000f,87.00000f), new Vector2(232.51000f,72.88000f),
            new Vector2(219.42000f,65.95000f), new Vector2(220.96000f,59.02000f), new Vector2(231.74000f,53.63000f), new Vector2(237.90000f,-13.36000f),
            new Vector2(230.20000f,-13.36000f), new Vector2(224.81000f,12.05000f), new Vector2(217.11000f,29.76000f), new Vector2(206.33000f,41.31000f),
            new Vector2(190.16000f,45.16000f), new Vector2(166.29000f,49.01000f), new Vector2(104.69000f,40.54000f), new Vector2(97.76000f,32.84000f),
            new Vector2(96.99000f,10.51000f), new Vector2(119.32000f,2.04000f), new Vector2(123.17000f,-8.74000f), new Vector2(123.17000f,-57.25000f),
            new Vector2(100.07000f,-69.57000f), new Vector2(100.84000f,-78.81000f), new Vector2(105.46000f,-87.28000f), new Vector2(131.64000f,-102.68000f),
            new Vector2(147.81000f,-102.68000f), new Vector2(204.02000f,-83.43000f), new Vector2(217.11000f,-78.81000f), new Vector2(220.19000f,-85.74000f),
            new Vector2(200.94000f,-94.98000f), new Vector2(147.81000f,-116.54000f), new Vector2(134.72000f,-125.01000f), new Vector2(118.55000f,-145.80000f),
            new Vector2(110.85000f,-160.43000f), new Vector2(90.06000f,-175.06000f), new Vector2(96.22000f,-185.84000f), new Vector2(66.96000f,-214.33000f),
            new Vector2(60.03000f,-235.89000f), new Vector2(43.09000f,-247.44000f), new Vector2(-1.57000f,-266.69000f), new Vector2(-23.90000f,-289.02000f),
            new Vector2(-321.00000f,-364.00000f), new Vector2(-321.00000f,-558.00000f), new Vector2(770.00000f,-558.00000f), new Vector2(770.00000f,731.00000f)
        };

        private static float Coast(float x, float z, out bool sea)
        {
            // Positive ray along X crosses the closed sea polygon an odd number of times.
            var prev=Quay[Quay.Length-1];
            float best=float.MaxValue;
            sea=false;
            foreach (var b in Quay)
            {
                float dx=b.x-prev.x, dz=b.y-prev.y, px=x-prev.x, pz=z-prev.y;
                if ((prev.y>z)!=(b.y>z) && px<dx*pz/dz) sea=!sea;
                float t=Mathf.Clamp01((px*dx+pz*dz)/(dx*dx+dz*dz));
                float ex=px-t*dx, ez=pz-t*dz;
                best=Math.Min(best,ex*ex+ez*ez);
                prev=b;
            }
            return Mathf.Sqrt(best);
        }

        private bool NearShore(float x,float z,float extent) =>
            waterfront && Coast(x,z,out _) <= extent+3f;

        private float GroundAltitude(float x,float z)
        {
            if (elevation == null) return 0;
            float height=elevation.Height(x,z);
            if (!waterfront || height==0) return height;
            float distance=Coast(x,z,out bool sea);
            if (sea) return 0;
            // Leave a level footing for the original quay. The short retaining
            // slope stays outside the walls even alongside the Nouvelle chicane.
            return distance>=2.5f ? height : Mathf.SmoothStep(0,height,Mathf.InverseLerp(.9f,2.5f,distance));
        }

        private Mesh foundationMesh;
        private Material foundationPaint;
        private void AdaptWaterfront(Transform tr, VisualSceneryPlacement placement, Mesh mesh,
            Vector3[] source, Shader shader, int layer)
        {
            Vector3 p=tr.localPosition;
            // Only the two large, unique civil meshes bend. Reused architecture,
            // trees, floodlights and seagoing vessels remain rigid.
            bool pavement = At(placement.position,195,80) && mesh.bounds.size.x>1200;
            bool tunnel = At(placement.position,370,231) && mesh.bounds.size.z>55;
            if (pavement || tunnel)
            {
                p.y = placement.position.y + KerbRampBuilder.RunoffHeight - mesh.bounds.min.y;
                tr.localPosition=p;
                var v=(Vector3[])source.Clone();
                for(int i=pavement?4:0;i<v.Length;i++)
                {
                    float x=p.x+v[i].x, z=p.z+v[i].z;
                    v[i].y+=pavement ? GroundAltitude(x,z) : elevation.Height(x,z);
                }
                mesh.vertices=v;
                if(pavement) RaisePaving(mesh,p);
                mesh.RecalculateNormals();
                mesh.RecalculateBounds();
                return;
            }
            // Keep the harbour, its piers and vessels horizontal at the sea datum.
            Coast(p.x,p.z,out bool sea);
            if (sea || At(placement.position,244,0))
            {
                p.y=placement.position.y+KerbRampBuilder.RunoffHeight-mesh.bounds.min.y*tr.localScale.y;
                tr.localPosition=p;
                return;
            }
            var size=Vector3.Scale(mesh.bounds.size,tr.localScale);
            if (size.y<3 || size.x<5 || size.z<5) return;
            // A building on a hill is level, with a plinth stepped into the hillside.
            var centre=p+tr.localRotation*Vector3.Scale(mesh.bounds.center,tr.localScale);
            float low=GroundAltitude(centre.x,centre.z), high=low;
            for (int i=-1;i<=1;i++)
            for (int j=-1;j<=1;j++)
            {
                var corner=centre+tr.localRotation*new Vector3(i*size.x*.5f,0,j*size.z*.5f);
                float foot=GroundAltitude(corner.x,corner.z);
                low=Math.Min(low,foot); high=Math.Max(high,foot);
            }
            if(high-low<.3f) return;
            float baseY=Mathf.Lerp(GroundAltitude(p.x,p.z),high,.65f);
            tr.localPosition+=Vector3.up*(baseY+.12f-(centre.y-size.y*.5f));
            if (foundationMesh==null)
            {
                var block=GameObject.CreatePrimitive(PrimitiveType.Cube);
                foundationMesh=block.GetComponent<MeshFilter>().sharedMesh;
                block.SetActive(false);
                UnityEngine.Object.Destroy(block);
                foundationPaint=Own(new Material(shader){name="Monaco cut stone foundations"});
                foundationPaint.SetColor("_BaseColor",new Color(.44f,.39f,.34f));
            }
            var wall=Child("Hillside plinth",Root.transform);
            wall.layer=layer;
            wall.transform.localPosition=new Vector3(centre.x,(baseY+low-.68f)*.5f,centre.z);
            wall.transform.localRotation=tr.localRotation;
            wall.transform.localScale=new Vector3(size.x*.96f,baseY-low+1f,size.z*.96f);
            wall.AddComponent<MeshFilter>().sharedMesh=foundationMesh;
            wall.AddComponent<MeshRenderer>().sharedMaterial=foundationPaint;
        }
    }
}
