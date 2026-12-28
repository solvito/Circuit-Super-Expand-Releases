using System;
using System.Linq;
using CircuitSuperExpand.TrackFormat;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    public sealed partial class ProofSceneGeometry
    {
        private Material roadLinePaint;
        private bool pavedApron;

        private void BuildRoadAppearance(CircuitSuperExpand.TrackFormat.TrackData data)
        {
            if(physicsOnly||data.features==null||data.features.roadAppearance==null||!data.features.roadAppearance.enabled)return;
            var details=CatalogueExperimentPlugin.CompiledRoadEdges(data) ?? RoadEdgeBuilder.Build(data);
            // A continuous city paving mesh already covers the shoulders.
            // Even a recessed second layer of soil can break through a grade
            // transition wherever the two triangulations differ.
            if (pavedApron)
            {
                DetailObject("White tarmac edge lines",details.lines,RoadLinePaint());
                FeatureLog.Source.LogInfo("Paved road edges: "+details.loops.Length+" connected tarmac/pit outlines");
                return;
            }
            var dirt=Own(new Material(OriginalMaterial("0f0d50e6358c82242a222298754a33ae","Dirt Mat Copperwood")) {name="CSE original dirt transition"});
            if(dirt.HasProperty("_DetailsMap"))dirt.SetTexture("_DetailsMap",grassDetail);
            if(dirt.HasProperty("_ExtraColor"))dirt.SetTexture("_ExtraColor",transparentOverlay);
            if(dirt.HasProperty("_DetailsMapTiling"))dirt.SetFloat("_DetailsMapTiling",1);
            var soil=dryCoastalAppearance?new Color(.77f,.51f,.28f):
                autumnGroundAppearance?new Color(.45f,.27f,.15f):new Color(.65f,.44f,.25f);
            if(dirt.HasProperty("_BaseColor"))dirt.SetColor("_BaseColor",soil*1.1f);
            if(dirt.HasProperty("_BaseColor2"))dirt.SetColor("_BaseColor2",soil*.85f);
            Root.GetComponent<CircuitFloodlights>()?.RegisterGround(dirt);
            DetailObject("White tarmac edge lines",details.lines,RoadLinePaint());
            DetailObject("Dirt transitions to grass",details.shoulders,dirt);
            FeatureLog.Source.LogInfo("Original road detailing: "+details.loops.Length+" connected tarmac/pit outlines; white edge width="+data.features.roadAppearance.edgeLineWidth+"; dirt shoulder="+data.features.roadAppearance.shoulderWidth);
        }

        private Material RoadLinePaint()
        {
            if (roadLinePaint != null) return roadLinePaint;
            roadLinePaint = Own(new Material(OriginalMaterial("65363dab515aea54392b5db2425aab65","PaintLines_Default")) {name="CSE road-line paint"});
            // The meshes define paint coverage, so use a solid mask in place of the native decal texture.
            roadLinePaint.SetTexture("_MainTexture", Texture2D.whiteTexture);
            return roadLinePaint;
        }

        private static Material OriginalMaterial(string key,string name)
        {
            foreach(var bundle in AssetBundle.GetAllLoadedAssetBundles())if(bundle.Contains(key))
            {var material=bundle.LoadAsset<Material>(key);if(material!=null&&material.name==name)return material;}
            throw new InvalidOperationException("Original track material is unavailable: "+name);
        }
        private void DetailObject(string name,RoadDetailMesh source,Material material)
        {
            var mesh=Own(new Mesh {name="CSE "+name});mesh.vertices=source.vertices.Select(V).ToArray();mesh.triangles=source.triangles;mesh.RecalculateNormals();mesh.RecalculateBounds();SurfaceMeshChannels(mesh);
            var obj=Child(name,Root.transform);obj.AddComponent<MeshFilter>().sharedMesh=mesh;
            var renderer=obj.AddComponent<MeshRenderer>();renderer.sharedMaterial=material;renderer.shadowCastingMode=UnityEngine.Rendering.ShadowCastingMode.Off;
            // Visual layers only: driving surfaces and collision remain the authored road/grass.
        }
    }
}
