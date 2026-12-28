using System.Collections.Generic;
using CircuitSuperstars;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // Local presentation only. Native ownership decides which box is ours;
    // distance, service state and the native gizmo fade do not hide the paint.
    public sealed class PackagePitBoxHighlight:MonoBehaviour
    {
        private sealed class Marker{internal PitCrew crew;internal PitBoxHighlightVisual visual;internal Matrix4x4 footprint;}
        private readonly Dictionary<RacingTeamID,Marker> markers=new Dictionary<RacingTeamID,Marker>();
        private readonly HashSet<RacingTeamID> visible=new HashSet<RacingTeamID>();
        private readonly List<RacingTeamID> removed=new List<RacingTeamID>();
        private float next;
        private void LateUpdate()
        {
            if(Time.unscaledTime<next)return;next=Time.unscaledTime+.25f;
            var state=GameStateManager.Instance;var pits=PitManager.Instance;var viewports=ViewportManager.Instance;
            visible.Clear();
            if(state!=null&&state.GameState==GameState.Racing&&!state.IsTransitioning&&pits!=null&&viewports!=null)
                foreach(var entry in pits.PitCrewsByRacingTeamID)
                {
                    var crew=entry.Value;ViewportManager.Viewport viewport;
                    if(crew==null||(!CatalogueExperimentPlugin.UsesSharedRaceBoxes&&crew.racingTeamID!=entry.Key)||crew.gameObject.scene!=gameObject.scene||!crew.isActiveAndEnabled
                        ||LocalPlayerManager.FindStateForRacingTeamID(entry.Key)==null
                        ||!viewports.TryFindViewport(entry.Key,out viewport)||viewport.playerVehicleCamera==null)continue;
                    Marker marker;
                    if(markers.TryGetValue(entry.Key,out marker)&&marker.crew!=crew)
                    {marker.visual.Dispose();markers.Remove(entry.Key);marker=null;}
                    if(marker==null)
                    {
                        Matrix4x4 footprint;Vector2 center;float width,height;
                        if(!PackagePitServiceArea.ReadFootprint(crew,out footprint,out center,out width,out height))continue;
                        marker=new Marker{crew=crew,footprint=footprint,visual=new PitBoxHighlightVisual(transform,width,height,center)};
                        markers.Add(entry.Key,marker);
                    }
                    var gizmo=crew.pitcrewGizmo;var color=gizmo.waitingColor;
                    if(crew.racingTeamID==entry.Key)
                    {
                        if(gizmo.State==PitcrewGizmo.GizmoState.complete)color=gizmo.completeColor;
                        else if(gizmo.State==PitcrewGizmo.GizmoState.attending)color=gizmo.attendingColor;
                        else if(gizmo.State==PitcrewGizmo.GizmoState.surround)color=gizmo.standByColor;
                    }
                    marker.visual.Apply(transform.worldToLocalMatrix*crew.transform.localToWorldMatrix*marker.footprint,
                        viewport.playerVehicleCamera.gameObject.layer,color);
                    visible.Add(entry.Key);
                }
            removed.Clear();foreach(var entry in markers)if(!visible.Contains(entry.Key))removed.Add(entry.Key);
            foreach(var key in removed){markers[key].visual.Dispose();markers.Remove(key);}
        }
        private void OnDisable(){foreach(var marker in markers.Values)marker.visual.Dispose();markers.Clear();next=0;}
    }
}
