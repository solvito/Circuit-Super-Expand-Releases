using System;
using CircuitSuperExpand.TrackFormat;
using CircuitSuperExpand.NativeAssets;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    public sealed partial class ProofSceneGeometry
    {
        private Material originalMarkingPaint;
        private PhysicMaterial originalConePhysics;
        private void BuildNativeProp(PrimitivePlacement placement,int wallLayer)
        {
            var definition=NativePropCatalog.Find(placement.kind);
            var root=Child(placement.id+" - "+definition.label,Root.transform);
            root.transform.localPosition=FeaturePosition(placement);root.transform.localRotation=Quaternion.Euler(0,placement.yaw,0);
            if (elevation != null && definition.roadMarking)
                root.transform.localRotation = SlopeRotation(root.transform.localPosition,placement.yaw);
            GameObject cone=null;
            var physics = FeatureRules.EffectivePropPhysics(placement);
            if(physics==PropPhysics.Movable)
            {
                if(originalConePhysics==null)originalConePhysics=Own(new PhysicMaterial("CSE native InteractiveConeMaterial")
                {dynamicFriction=.8f,staticFriction=.8f,bounciness=.4f,frictionCombine=PhysicMaterialCombine.Average,bounceCombine=PhysicMaterialCombine.Average});
                cone=NativeConePhysics.Attach(root,placement.size,originalConePhysics);
                if(!physicsOnly)AttachConeImpact(cone);
            }
            if(physics==PropPhysics.Solid)
            {
                AddPropCollider(root,placement,wallLayer);
                if(placement.kind.StartsWith("native-armco-",StringComparison.Ordinal)||definition.category=="Barriers")ApplyBarrierContact(root, placement.kind);
            }
            if(physicsOnly)return;
            Func<Material,Material> materialAdapter=definition.roadMarking?(Func<Material,Material>)MarkingPaint:null;
            if(NativePropCatalog.HasBodyPaintOverride(placement))
            {
                var paint=new Color(placement.color.x,placement.color.y,placement.color.z,1);
                materialAdapter=source=>ParkedCarPaint(source,paint);
            }
            var visual=NativePropVisuals.Create(definition,root.transform,placement.size,materialAdapter);
            if(cone!=null)visual.transform.SetParent(cone.transform,true);
            foreach(var t in visual.GetComponentsInChildren<Transform>(true)){t.gameObject.layer=cone!=null?root.layer:wallLayer;t.gameObject.tag="Untagged";}
            if(definition.roadMarking)foreach(var r in visual.GetComponentsInChildren<MeshRenderer>(true)){r.shadowCastingMode=UnityEngine.Rendering.ShadowCastingMode.Off;r.receiveShadows=true;}
            if (placement.id.StartsWith("buenos-aires-autumn-grove-background-",StringComparison.Ordinal) ||
                placement.id.StartsWith("road-america-lush-background-tree-",StringComparison.Ordinal) ||
                placement.id.StartsWith("indianapolis-road-lush-background-tree-",StringComparison.Ordinal) ||
                placement.id.StartsWith("zandvoort-lush-background-tree-",StringComparison.Ordinal))
                foreach (var renderer in visual.GetComponentsInChildren<MeshRenderer>(true))
                    renderer.shadowCastingMode=UnityEngine.Rendering.ShadowCastingMode.Off;
        }
        private Material ParkedCarPaint(Material source,Color paint)
        {
            if(source.shader==null||source.shader.name!="CircuitSuperstars/Cars/Livery")return source;
            var material=Own(new Material(source){name=source.name+" (parked car paint)"});
            material.SetColor("_Color1",paint);
            material.SetColor("_Color2",paint);
            material.SetColor("_Color3",paint);
            return material;
        }
        private static void AddPropCollider(GameObject root,PrimitivePlacement placement,int wallLayer)
        {
            root.layer=wallLayer;root.tag="HardEnvironment";
            root.AddComponent<BoxCollider>().size=V(placement.size);
        }
        private void AttachConeImpact(GameObject root)
        {
            var material=GetNativeImpactMaterial("b00869511cef8e349a76dffc7ebd76eb");
            if(material==null)throw new InvalidOperationException("Installed native Plastic Cone impact material is unavailable.");
            AttachMovingImpact(root, material);
        }
        private Material MarkingPaint(Material source)
        {
            if(originalMarkingPaint!=null)return originalMarkingPaint;
            originalMarkingPaint=Own(new Material(source){name="CSE original white grid paint"});
            originalMarkingPaint.SetColor("_BaseColor",new Color(.95f,.93f,.85f,1));originalMarkingPaint.SetColor("_BaseColor2",new Color(.90f,.88f,.80f,1));
            if(originalMarkingPaint.HasProperty("_DecalColor"))originalMarkingPaint.SetColor("_DecalColor",Color.white);
            if(originalMarkingPaint.HasProperty("_DetailsMap"))originalMarkingPaint.SetTexture("_DetailsMap",Texture2D.whiteTexture);
            return originalMarkingPaint;
        }
    }
}
