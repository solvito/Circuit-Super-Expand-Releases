using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // Copperwood Plastic_Pole_Red: light free body with a spring-driven base.
    // The pole has its own physical collider; slowdown triggers remain separate.
    internal static class NativeBoundaryPolePhysics
    {
        internal static void Attach(GameObject pole)
        {
            int layer=LayerMask.NameToLayer("Dynamic Environment");
            // The game may configure its collision matrix later during race
            // bootstrap; do not reject the scene based on that transient state.
            if(layer!=12)
                throw new System.InvalidOperationException("Native moving-pole collision layer is unavailable.");
            pole.layer=layer;
            var body=pole.AddComponent<Rigidbody>();body.mass=1;body.drag=0;body.angularDrag=.05f;body.useGravity=false;
            var capsule=pole.AddComponent<CapsuleCollider>();capsule.direction=1;capsule.radius=.175f;capsule.height=1.28f;capsule.center=new Vector3(0,.8f,0);
            var joint=pole.AddComponent<ConfigurableJoint>();joint.autoConfigureConnectedAnchor=false;
            joint.anchor=new Vector3(0,.08f,0);joint.connectedAnchor=pole.transform.TransformPoint(joint.anchor);
            joint.axis=new Vector3(1,0,1);joint.secondaryAxis=Vector3.up;
            joint.xMotion=joint.yMotion=joint.zMotion=ConfigurableJointMotion.Locked;
            joint.angularXMotion=ConfigurableJointMotion.Free;joint.angularYMotion=ConfigurableJointMotion.Locked;joint.angularZMotion=ConfigurableJointMotion.Free;
            var drive=new JointDrive {positionSpring=200,positionDamper=1,maximumForce=100};
            joint.angularXDrive=drive;joint.angularYZDrive=drive;joint.enablePreprocessing=false;joint.enableCollision=false;
        }
    }
}
