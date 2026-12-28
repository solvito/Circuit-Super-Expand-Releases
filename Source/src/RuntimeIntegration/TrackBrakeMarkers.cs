using System.Collections.Generic;
using System.Linq;
using CircuitSuperExpand.TrackFormat;
using CircuitSuperExpand.Visuals;
using UnityEngine;
using UnityEngine.Rendering;

namespace CircuitSuperExpand.RuntimeIntegration
{
    public sealed partial class ProofSceneGeometry
    {
        private void BuildBrakeMarkers(CircuitSuperExpand.TrackFormat.TrackData data,Shader shader,int layer)
        {
            if(!BrakeMarkerRules.HasMarkers(data))return;
            var paints=BrakeMarkerVisuals.Materials(shader);foreach(var paint in paints)Own(paint);
            var mounts=new Dictionary<string,Mesh>();var boards=new Dictionary<string,Mesh>();var pivots=new List<Transform>();
            foreach(var marker in data.features.brakeMarkers)
            {
                var host=data.features.objects.Single(o=>o.id==marker.barrierId&&o.kind=="barrier");
                float scale=BrakeMarkerRules.VisualScale(marker.style);
                var root=Child("Brake marker - "+marker.id,Root.transform);root.layer=layer;
                root.transform.localPosition=Graded(marker.position);
                root.transform.localRotation=Quaternion.Euler(0,host.yaw,0);
                string mountKey=marker.style+"/"+host.size.x.ToString("R",System.Globalization.CultureInfo.InvariantCulture);Mesh mount;
                if(!mounts.TryGetValue(mountKey,out mount)) {mount=Own(BrakeMarkerVisuals.Mesh(BrakeMarkerMeshBuilder.Mount(host.size.x,marker.style,scale),"CSE barrier saddle "+mountKey));mounts.Add(mountKey,mount);}
                BrakeMarkerVisuals.Part("Fixed block clamp",root.transform,mount,paints,layer);
                string boardKey=marker.style+"/"+marker.distanceMetres+"/T"+marker.targetTurn;Mesh board;
                if(!boards.TryGetValue(boardKey,out board)) {board=Own(BrakeMarkerVisuals.Mesh(BrakeMarkerMeshBuilder.Board(marker.style,marker.distanceMetres,marker.targetTurn),"CSE "+boardKey));boards.Add(boardKey,board);}
                var panel=BrakeMarkerVisuals.Part("Camera-facing number panel",root.transform,board,paints,layer).transform;
                panel.localPosition=new Vector3(0,.62f*scale,0);
                panel.localScale=Vector3.one*scale;
                panel.rotation=Quaternion.Euler(55,data.playerCameraYaw,0);
                pivots.Add(panel);
            }
            Root.AddComponent<PackageBrakeMarkerFacing>().Panels=pivots.ToArray();
            FeatureLog.Source.LogInfo("Prepared "+pivots.Count+" measured barrier brake markers; camera-facing visual panels, no colliders.");
        }
    }
    [ExecuteAlways]
    public sealed class PackageBrakeMarkerFacing:MonoBehaviour
    {
        internal Transform[] Panels;
        private void OnEnable(){Camera.onPreCull+=Face;RenderPipelineManager.beginCameraRendering+=FacePipeline;}
        private void OnDisable(){Camera.onPreCull-=Face;RenderPipelineManager.beginCameraRendering-=FacePipeline;}
        private void FacePipeline(ScriptableRenderContext context,Camera camera){Face(camera);}
        private void Face(Camera camera)
        {
            if(camera==null||Panels==null||camera.cameraType==CameraType.Reflection||camera.cameraType==CameraType.Preview)return;
            foreach(var panel in Panels)if(panel!=null&&((1<<panel.gameObject.layer)&camera.cullingMask)!=0)
                panel.rotation=BrakeMarkerVisuals.Facing(camera,panel.position);
        }
    }
}
