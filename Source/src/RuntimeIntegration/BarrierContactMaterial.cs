using System;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    internal static class BarrierContactMaterial
    {
        // Shipped hard-pm, used by native track walls. A null collider material
        // instead uses Unity's much stickier default, with no rebound.
        internal static PhysicMaterial Create()
        {
            return new PhysicMaterial("CSE native hard-wall contact")
            {
                staticFriction=.1f,dynamicFriction=.1f,bounciness=.25f,
                frictionCombine=PhysicMaterialCombine.Average,bounceCombine=PhysicMaterialCombine.Average
            };
        }
    }
    public sealed partial class ProofSceneGeometry
    {
        // Keys from the shipped impactmat_assets_all bundle. The native car
        // reads this component on the collider to select its hit and scrape effects.
        private const string MetalBarrierImpact = "57db9a25e693b0a4bb25fd875126ff66";
        private const string ConcreteBarrierImpact = "e0c4c961054f808499edf73b0f116a3d";
        private const string WoodBarrierImpact = "61041a2d852f0424ab48df34fdfa1f12";
        private const string SoftBarrierImpact = "52d195aeb6466d34eb23938185d55cee";
        private PhysicMaterial barrierContactMaterial;

        private void ApplyBarrierContact(GameObject wall, string kind = "")
        {
            if(barrierContactMaterial==null)barrierContactMaterial=Own(BarrierContactMaterial.Create());
            // Miter construction disables/destroys the primitive box first.
            // Destroy is deferred in the player; assign the live replacement
            // mesh collider as well, rather than finding the obsolete box.
            foreach(var collider in wall.GetComponents<Collider>())
                if(collider.enabled&&!collider.isTrigger)collider.sharedMaterial=barrierContactMaterial;

            AttachStaticImpact(wall, BarrierImpactKey(kind));
        }

        private static string BarrierImpactKey(string kind)
        {
            if (kind.StartsWith("native-recovered-concrete-barrier-", StringComparison.Ordinal)
                || kind == "native-recovered-jersey-barrier-flat" || kind == "native-recovered-jersey-barrier-one-sided")
                return ConcreteBarrierImpact;
            if (kind.StartsWith("native-recovered-wood-", StringComparison.Ordinal) || kind == "native-recovered-armco-post-wood-single")
                return WoodBarrierImpact;
            if (kind.StartsWith("native-recovered-jersey-barrier-plastic-", StringComparison.Ordinal)
                || kind == "native-recovered-sunktyre" || kind == "native-recovered-tire-pile-x3" || kind == "native-recovered-wall-protector")
                return SoftBarrierImpact;
            return MetalBarrierImpact;
        }
    }
}
