using System;
using System.Linq;
using CircuitSuperExpand.TrackFormat;
using UnityEngine;
using UnityEngine.Rendering;

namespace CircuitSuperExpand.Visuals
{
    // This exact visual constructor is also used by the authoring preview.
    // All mesh bytes come from the owned reference model, with no native prefab
    // scripts or extra colliders. Displays remain attached to the cantilever.
    public static class StartLightGantryVisuals
    {
        public static GameObject Create(Transform parent,TrackData track,string circuitName,Shader shader,int layer,Func<UnityEngine.Object,UnityEngine.Object> own)
        {
            var placement=StartLightGantry.Place(track);
            var root=new GameObject("Start-light gantry - "+circuitName);root.transform.SetParent(parent,false);root.layer=layer;
            root.transform.localPosition=V(placement.position);root.transform.localRotation=Quaternion.Euler(0,placement.yaw,0);
            // Change horizontal span only; retain the original tower height.
            // The support remains 1.7m outside the road's start edge.
            var names=new GameObject("Circuit display");names.transform.SetParent(root.transform,false);
            var lights=new GameObject("Countdown display");lights.transform.SetParent(root.transform,false);
            names.layer=lights.layer=layer;
            var namePivot=new Vector3(3.2f*placement.spanScale,6.47f,.75f);
            var lightPivot=new Vector3(8*placement.spanScale,6.68f,.75f);
            bool interlagos=string.Equals(circuitName,"Interlagos",StringComparison.OrdinalIgnoreCase);
            // Put the countdown above the near half of the road. At Interlagos's
            // side-on camera angle the original far-side position projects off
            // the road and out of the grid view. Swap the two complete displays.
            names.transform.localPosition=interlagos?new Vector3(lightPivot.x,namePivot.y,namePivot.z):namePivot;
            lights.transform.localPosition=interlagos?new Vector3(namePivot.x,lightPivot.y,lightPivot.z):lightPivot;
            var parts=StartLightGantry.ReadModel().Concat(new[]{StartLightGantry.NameBoard(circuitName)});
            if(interlagos)parts=parts.Concat(new[]{DisplayMount(2),DisplayMount(4.4f),DisplayMount(6.8f),DisplayMount(9.2f)});
            foreach(var part in parts)
            {
                bool nameDisplay=part.name.StartsWith("NameDisplay|",StringComparison.Ordinal)||part.name.StartsWith("Circuit name",StringComparison.Ordinal);
                bool lightDisplay=part.name.StartsWith("LightDisplay|",StringComparison.Ordinal)||part.name.StartsWith("Lamp_",StringComparison.Ordinal);
                var vertices=part.vertices.Select(V).ToArray();
                for(int i=0;i<vertices.Length;i++)
                {
                    vertices[i]=Vector3.Scale(vertices[i],new Vector3(placement.spanScale,1,1));
                    if(nameDisplay)vertices[i]-=namePivot;
                    else if(lightDisplay)vertices[i]-=lightPivot;
                }
                var mesh=(Mesh)own(new Mesh {name="CSE gantry "+part.name,vertices=vertices,triangles=part.triangles});mesh.RecalculateNormals();mesh.RecalculateBounds();
                var paint=(Material)own(Paint(shader,part.color,part.name));
                var obj=new GameObject(part.name);obj.transform.SetParent(nameDisplay?names.transform:lightDisplay?lights.transform:root.transform,false);obj.layer=layer;
                obj.AddComponent<MeshFilter>().sharedMesh=mesh;
                var renderer=obj.AddComponent<MeshRenderer>();renderer.sharedMaterial=paint;
                renderer.shadowCastingMode=ShadowCastingMode.Off;renderer.receiveShadows=false;
            }
            names.transform.localRotation=Quaternion.Euler(15,0,0);
            // Keep the lights facing the approaching grid, with the same
            // slight downward pitch as the circuit display.
            lights.transform.localRotation=Quaternion.Euler(15f,0,0);
            return root;
        }
        private static GantryMeshPart DisplayMount(float x)
        {
            // Short rigid standoffs from the front arm chord to each display.
            return new GantryMeshPart {name="Structure|Display mount",color=new Point3(.065f,.08f,.082f),
                vertices=new[]{new Point3(x-.06f,6.4f,.25f),new Point3(x+.06f,6.4f,.25f),new Point3(x+.06f,6.7f,.25f),new Point3(x-.06f,6.7f,.25f),
                    new Point3(x-.06f,6.4f,.85f),new Point3(x+.06f,6.4f,.85f),new Point3(x+.06f,6.7f,.85f),new Point3(x-.06f,6.7f,.85f)},
                triangles=new[]{0,2,1,0,3,2,4,5,6,4,6,7,0,1,5,0,5,4,3,7,6,3,6,2,0,4,7,0,7,3,1,2,6,1,6,5}};
        }
        public static Material Paint(Shader shader,Point3 color,string name)
        {
            var paint=new Material(shader){name="CSE gantry paint - "+name};
            var c=new Color(color.x,color.y,color.z,1);paint.SetColor("_BaseColor",c);
            if(paint.HasProperty("_Color"))paint.SetColor("_Color",c);
            if(paint.HasProperty("_Smoothness"))paint.SetFloat("_Smoothness",.18f);
            if(paint.HasProperty("_Metallic"))paint.SetFloat("_Metallic",.2f);
            return paint;
        }
        private static Vector3 V(Point3 p){return new Vector3(p.x,p.y,p.z);}
    }

}
