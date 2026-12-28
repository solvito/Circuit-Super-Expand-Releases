using CircuitSuperExpand.TrackFormat;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // Road_Cone_Red in the shipped Copperwood/Faenza scenes. The model-only
    // addressable prefab deliberately contains none of these components.
    internal static class NativeConePhysics
    {
        internal static GameObject Attach(GameObject root,Point3 size,PhysicMaterial material)
        {
            int layer=LayerMask.NameToLayer("Dynamic Environment");
            if(layer!=12)throw new System.InvalidOperationException("Native cone collision layer is unavailable.");
            root.layer=layer;
            var shapes=new GameObject("Native cone collision");shapes.transform.SetParent(root.transform,false);shapes.layer=layer;
            // Placements are mesh-centred; the native cone pivot is at its foot.
            shapes.transform.localPosition=new Vector3(0,-size.y*.5f,0);
            shapes.transform.localScale=new Vector3(size.x/.781105518f,size.y/1.085442781f,size.z/.781105578f);
            var foot=shapes.AddComponent<BoxCollider>();foot.size=new Vector3(.781105518f,.2f,.781105578f);
            foot.center=new Vector3(0,.1f,0);foot.sharedMaterial=material;
            var cone=shapes.AddComponent<CapsuleCollider>();cone.direction=1;cone.radius=.2f;cone.height=.9f;
            cone.center=new Vector3(0,.65f,0);cone.sharedMaterial=material;
            // Keep the body on the native foot-pivot/scaled object as well as
            // its colliders, preserving Unity's native mass/inertia calculation.
            var body=shapes.AddComponent<Rigidbody>();body.mass=1;body.drag=.2f;body.angularDrag=.05f;
            body.useGravity=true;body.isKinematic=false;body.interpolation=RigidbodyInterpolation.Interpolate;
            body.constraints=RigidbodyConstraints.None;body.collisionDetectionMode=CollisionDetectionMode.Discrete;
            return shapes;
        }
    }
}
