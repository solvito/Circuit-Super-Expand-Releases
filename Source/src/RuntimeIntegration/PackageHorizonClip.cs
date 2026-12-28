using System.Collections.Generic;
using Cinemachine;
using CircuitSuperstars;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // Exists only on a custom-circuit scene root. Cinemachine reapplies its
    // virtual lens to the output camera, so both lenses need the same range.
    // Never change stock tracks, near clipping, field of view or physics.
    public sealed class PackageHorizonClip : MonoBehaviour
    {
        internal float RequiredDistance;
        private readonly Dictionary<CinemachineVirtualCamera,float> virtualOriginals=new Dictionary<CinemachineVirtualCamera,float>();
        private readonly Dictionary<Camera,float> cameraOriginals=new Dictionary<Camera,float>();
        private float nextPoll;
        private void OnEnable() { nextPoll=0; Refresh(); }
        private void Update()
        {
            if(Time.unscaledTime<nextPoll)return;
            nextPoll=Time.unscaledTime+.25f;Refresh();
        }
        private void Refresh()
        {
            if(RequiredDistance<=0)return;
            // This includes the custom grid overview and the native viewport
            // cameras, even while a virtual camera is temporarily inactive.
            foreach(var vcam in GetComponentsInChildren<CinemachineVirtualCamera>(true)) Extend(vcam);
            var manager=ViewportManager.Instance;
            if(manager!=null)
            {
                foreach(var vcam in manager.GetComponentsInChildren<CinemachineVirtualCamera>(true)) Extend(vcam);
                var progress=RacerProgressManager.Instance;
                if(progress!=null && progress.racingTeamIds!=null) foreach(var team in progress.racingTeamIds)
                {
                    ViewportManager.Viewport viewport;
                    if(manager.TryFindViewport(team,out viewport) && viewport.playerVehicleCamera!=null)
                        Extend(viewport.playerVehicleCamera.virtualCamera);
                }
            }
            foreach(var camera in Camera.allCameras)
                if(camera!=null && camera.GetComponent<CinemachineBrain>()!=null) Extend(camera);
        }
        internal void Extend(CinemachineVirtualCamera camera)
        {
            if(camera==null || camera.m_Lens.FarClipPlane>=RequiredDistance)return;
            if(!virtualOriginals.ContainsKey(camera))virtualOriginals.Add(camera,camera.m_Lens.FarClipPlane);
            camera.m_Lens.FarClipPlane=RequiredDistance;
        }
        internal void Extend(Camera camera)
        {
            if(camera==null || camera.farClipPlane>=RequiredDistance)return;
            if(!cameraOriginals.ContainsKey(camera))cameraOriginals.Add(camera,camera.farClipPlane);
            camera.farClipPlane=RequiredDistance;
        }
        private void OnDisable()
        {
            // Only undo a value still owned by this component. Another system
            // may have deliberately changed its camera while the scene was live.
            foreach(var item in virtualOriginals)
                if(item.Key!=null && Mathf.Approximately(item.Key.m_Lens.FarClipPlane,RequiredDistance)) item.Key.m_Lens.FarClipPlane=item.Value;
            foreach(var item in cameraOriginals)
                if(item.Key!=null && Mathf.Approximately(item.Key.farClipPlane,RequiredDistance)) item.Key.farClipPlane=item.Value;
            virtualOriginals.Clear();cameraOriginals.Clear();
        }
    }
}
