using System;
using System.Collections.Generic;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // The native red shaft and white bands share an albedo map. Use that
    // texture as a diffuse fill in the shaded faces, preserving both colours.
    // No changes to the scene material, joints, colliders or penalty rules.
    internal sealed class OriginalPostLighting : MonoBehaviour
    {
        private sealed class Post
        {
            internal MeshRenderer renderer;
            internal Material day, night;
            internal float spill;
        }

        private readonly List<Post> posts = new List<Post>();
        private static readonly int Power = Shader.PropertyToID("_CSETrackLightPower");
        private static readonly int Emission = Shader.PropertyToID("_EmissionColor");
        private float previous = -1;

        internal void Register(List<MeshRenderer> renderers, CircuitFloodlights lights, Action<UnityEngine.Object> own)
        {
            foreach (var r in renderers)
            {
                var day=r.sharedMaterial;
                if (!day.HasProperty("_BaseMap") || !day.HasProperty("_EmissionMap") || !day.HasProperty(Emission)) continue;
                var p=r.bounds.center;
                p.y=r.bounds.min.y+.05f;
                float spill=lights.Strength(p);
                var night=new Material(day) { name="CSE reflective slowdown marker" };
                own(night);
                night.SetTexture("_EmissionMap",day.GetTexture("_BaseMap"));
                night.EnableKeyword("_EMISSION");
                posts.Add(new Post {renderer=r,day=day,night=night,spill=spill});
            }
            FeatureLog.Source.LogInfo($"Original slowdown lighting: {posts.Count}/{renderers.Count} markers");
        }

        private void LateUpdate()
        {
            float power=Shader.GetGlobalFloat(Power);
            if (previous==power) return;
            foreach (var p in posts)
            {
                if (!p.renderer || !p.night) continue;
                if (power>0)
                {
                    if (previous<=0) p.renderer.sharedMaterial=p.night;
                    // A small retroreflective floor keeps the bands readable
                    // between pools. Brightness follows the actual local field.
                    float level=power*(.055f+.27f*p.spill);
                    p.night.SetColor(Emission,new Color(level,level,level,1));
                }
                else if (previous>0) p.renderer.sharedMaterial=p.day;
            }
            previous=power;
        }

        private void OnDisable()
        {
            foreach (var p in posts)
                if (p.renderer && p.renderer.sharedMaterial==p.night) p.renderer.sharedMaterial=p.day;
            previous=-1;
        }
    }
}
