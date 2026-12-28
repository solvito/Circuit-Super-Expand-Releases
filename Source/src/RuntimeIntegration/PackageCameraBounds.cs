using System.Collections.Generic;
using CircuitSuperstars;
using Cinemachine;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // Own extension only; native PlayerVehicleCamera and physics remain intact.
    public sealed class PackageCameraBounds : MonoBehaviour
    {
        internal BoxCollider Volume;
        private readonly List<CinemachineConfiner> owned = new List<CinemachineConfiner>();
        private readonly HashSet<int> refused = new HashSet<int>();
        private float nextPoll, nextLog;
        private void Update()
        {
            if (Time.unscaledTime < nextPoll) return; nextPoll = Time.unscaledTime + .5f;
            var progress = RacerProgressManager.Instance; var manager = ViewportManager.Instance;
            if (progress == null || manager == null) return;
            foreach (var team in progress.racingTeamIds)
                AttachLocalViewport(manager, team);
        }
        private void AttachLocalViewport(ViewportManager manager, RacingTeamID team)
        {
            ViewportManager.Viewport viewport;
            if (!manager.TryFindViewport(team, out viewport) || viewport.playerVehicleCamera == null) return;
            var camera = viewport.playerVehicleCamera;
            if (camera.GetTarget() == null || camera.GetTarget().gameObject.scene != gameObject.scene || camera.virtualCamera == null) return;
            var vcam = camera.virtualCamera;
            var confiners = vcam.GetComponents<CinemachineConfiner>();
            if (confiners.Length == 0)
            {
                var confiner = vcam.gameObject.AddComponent<CinemachineConfiner>();
                confiner.m_ConfineMode = CinemachineConfiner.Mode.Confine3D;
                confiner.m_BoundingVolume = Volume; confiner.m_Damping = 0; owned.Add(confiner);
                FeatureLog.Source.LogInfo("Camera-position confiner attached: " + vcam.name + "; valid=" + confiner.IsValid);
            }
            else foreach (var existing in confiners)
                if (!owned.Contains(existing) && refused.Add(vcam.GetInstanceID())) FeatureLog.Source.LogError("Camera-position adapter refused: existing confiner on " + vcam.name);
            if (Time.unscaledTime < nextLog || viewport.brain == null) return; nextLog = Time.unscaledTime + 2;
            Vector3 p = viewport.brain.transform.position, closest = Volume.ClosestPoint(p);
            float displacement = 0;
            foreach (var extension in owned)
                if (extension != null && extension.gameObject == vcam.gameObject)
                    displacement = extension.GetCameraDisplacementDistance(vcam);
            FeatureLog.Source.LogInfo("Camera-position observation: xyz=" + p.ToString("F3") + "; outside distance=" + Vector3.Distance(p, closest).ToString("F3")
                + "; confiner displacement=" + displacement.ToString("F3") + "; realtime=" + Time.realtimeSinceStartup.ToString("F3"));
        }
        private void OnDestroy()
        { foreach (var extension in owned) if (extension != null) { extension.enabled = false; Destroy(extension); } owned.Clear(); }
    }
}
