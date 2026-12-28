using System;
using System.Linq;
using CircuitSuperExpand.TrackFormat;
using UnityEngine;

namespace CircuitSuperExpand.NativeAssets
{
    // Shared editor/runtime reader. Never instantiates the source prefab, so its
    // native scripts, joints, rigidbodies, audio and respawn hooks cannot execute.
    public static class NativePropVisuals
    {
        public static GameObject Source(NativePropDefinition definition)
        {
            foreach(var bundle in AssetBundle.GetAllLoadedAssetBundles())if(bundle.Contains(definition.key))
            {
                var prefab=bundle.LoadAsset<GameObject>(definition.key);
                if(prefab!=null&&prefab.name==definition.name)return prefab;
            }
            throw new InvalidOperationException("Installed original model is unavailable: "+definition.label);
        }
        public static GameObject Create(NativePropDefinition definition,Transform parent,Point3 dimensions,Func<Material,Material> materialAdapter=null)
        {
            var source=Source(definition);
            var visual=new GameObject("Original visual - "+definition.name);visual.transform.SetParent(parent,false);
            if(definition.hayStack)
            {
                for(int i=0;i<3;i++)
                {
                    var bale=Copy(source.transform,visual.transform,materialAdapter,definition);var b=BoundsOf(bale.transform,visual.transform);
                    bale.transform.localPosition-=b.center;
                    bale.transform.localPosition+=new Vector3(i==0?-b.size.x*.51f:i==1?b.size.x*.51f:0,i==2?b.size.y*.87f:0,0);
                }
            }
            else
            {
                var model=Copy(source.transform,visual.transform,materialAdapter,definition);
                if(definition.kind=="native-spectator-female")model.transform.localRotation*=Quaternion.Euler(0,180,0);
            }
            var bounds=BoundsOf(visual.transform,parent);
            if(bounds.size.x<=.001f||bounds.size.z<=.001f||(!definition.roadMarking&&bounds.size.y<=.001f))throw new InvalidOperationException("Original model has invalid bounds: "+definition.name);
            var scale=new Vector3(dimensions.x/bounds.size.x,definition.roadMarking?1:dimensions.y/bounds.size.y,dimensions.z/bounds.size.z);
            visual.transform.localPosition=-Vector3.Scale(bounds.center,scale);visual.transform.localScale=scale;
            return visual;
        }
        private static GameObject Copy(Transform source,Transform parent,Func<Material,Material> adapter,NativePropDefinition definition)
        {
            var result=new GameObject(source.name);result.transform.SetParent(parent,false);
            result.transform.localPosition=source.localPosition;result.transform.localRotation=source.localRotation;result.transform.localScale=source.localScale;
            var filter=source.GetComponent<MeshFilter>();var renderer=source.GetComponent<MeshRenderer>();
            if(filter!=null&&renderer!=null&&filter.sharedMesh!=null&&renderer.enabled)
            {
                if(renderer.sharedMaterials.Any(m=>m==null))throw new InvalidOperationException("Original prop has a missing material: "+source.name);
                result.AddComponent<MeshFilter>().sharedMesh=filter.sharedMesh;
                var target=result.AddComponent<MeshRenderer>();
                var originals=renderer.sharedMaterials;
                var selected=Enumerable.Range(0,filter.sharedMesh.subMeshCount).Select(i=>ResolveMaterial(definition,i,originals[Math.Min(i,originals.Length-1)])).ToArray();
                target.sharedMaterials=adapter==null?selected:selected.Select(adapter).ToArray();
                target.shadowCastingMode=renderer.shadowCastingMode;target.receiveShadows=renderer.receiveShadows;
            }
            foreach(Transform child in source)
            {
                if(definition.promoted&&!child.gameObject.activeSelf)continue;
                if(definition.parkedCar&&IsVehicleOverlay(child.name))continue;
                Copy(child,result.transform,adapter,definition);
            }
            return result;
        }
        private static bool IsVehicleOverlay(string name)
        {
            return name.IndexOf("shadow",StringComparison.OrdinalIgnoreCase)>=0
                || name.Equals("number",StringComparison.OrdinalIgnoreCase)
                || name.Equals("number_panel",StringComparison.OrdinalIgnoreCase);
        }
        private static Material ResolveMaterial(NativePropDefinition definition,int slot,Material fallback)
        {
            string key=null;
            switch(definition.kind)
            {
                case "native-hay-bale":case "native-hay-stack":key="8f4d4083566f1d34fb96c0f5d6fdea30";break;
                case "native-armco-end":key="f2b7dc164b13e7e46b97c1983c642f4c";break;
                case "native-awning":case "native-awning-2":case "native-awning-3":key="822f32861bf78bc48acc69b0dee8799f";break;
                case "native-caravan":case "native-caravan-short":key="2dfae485995c83e4885c9b477fd08e52";break;
                case "native-rv":key="373a2ad6cbc57314a90029241e09555b";break;
                case "native-van":key="39e3d00119bb5b04ca4a8a1ae3e3b74b";break;
                case "native-tent":key="6eb0164c0b68803489d849fdcc961e41";break;
                case "native-cone":key="e16bed647bdd47c4cb4b8db43f0a57bd";break;
                case "native-speakers":key="bf9263b78c2f51a41bc959f4a767033b";break;
                case "native-grandstand":key="f744e63d454800641803aa9c9f1a6e88";break;
                case "native-start-finish":case "native-grid-slot":key="562f27496d6b417459f05c8bb8493c62";break;
                case "native-sponsor-flag":case "native-sponsor-flag-curved":if(slot>0)key="0e381962a655d884994a0a27a7e69084";break;
            }
            if(key==null)return fallback;
            foreach(var bundle in AssetBundle.GetAllLoadedAssetBundles())if(bundle.Contains(key)){var material=bundle.LoadAsset<Material>(key);if(material!=null)return material;}
            throw new InvalidOperationException("Original prop material is unavailable: "+definition.label);
        }
        public static Bounds BoundsOf(Transform root,Transform space)
        {
            bool first=true;var result=new Bounds();
            foreach(var filter in root.GetComponentsInChildren<MeshFilter>(true))
            {
                if(filter.sharedMesh==null)continue;var bounds=filter.sharedMesh.bounds;
                for(int i=0;i<8;i++)
                {
                    var corner=bounds.center+Vector3.Scale(bounds.extents,new Vector3((i&1)==0?-1:1,(i&2)==0?-1:1,(i&4)==0?-1:1));
                    var p=space.InverseTransformPoint(filter.transform.TransformPoint(corner));
                    if(first){result=new Bounds(p,Vector3.zero);first=false;}else result.Encapsulate(p);
                }
            }
            if(first)throw new InvalidOperationException("Original prop has no static mesh.");return result;
        }
    }
}
