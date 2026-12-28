using System.Collections.Generic;
using CircuitSuperstars;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // CustomShaders/PitCrew reads the main light but has no additional-light
    // inputs. Override just that vector on each crew renderer, leaving the
    // native uniform, skin, hair and animation controllers in charge.
    internal sealed class PitCrewLighting
    {
        private static readonly int KeyLight = Shader.PropertyToID("_CSETrackKeyLight");
        private static readonly int MainLight = Shader.PropertyToID("_MainLightColor");
        private sealed class Member
        {
            internal SkinnedMeshRenderer renderer;
            internal PitLightSample light;
            internal MaterialPropertyBlock original;
            internal bool applied;
        }

        private readonly List<Member> members = new List<Member>();
        private MaterialPropertyBlock scratch;
        internal bool Dirty { get; private set; }

        internal void Register(PitCrew crew, PitLightSample light)
        {
            if (light.red + light.green + light.blue <= 0) return;
            foreach (var renderer in crew.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                var material = renderer.sharedMaterial;
                if (!material || !material.shader || material.shader.name != "CustomShaders/PitCrew") continue;
                members.Add(new Member { renderer = renderer, light = light });
                Dirty = true;
            }
        }

        internal void Apply(float power)
        {
            Dirty = false;
            if (members.Count == 0) return;
            var key = Shader.GetGlobalVector(KeyLight);
            for (int i = members.Count - 1; i >= 0; --i)
            {
                var member = members[i];
                var renderer = member.renderer;
                if (!renderer) { members.RemoveAt(i); continue; }
                if (power <= 0)
                {
                    if (member.applied) renderer.SetPropertyBlock(member.original);
                    member.applied = false;
                    member.original = null;
                    continue;
                }
                if (!member.applied && renderer.HasPropertyBlock())
                {
                    member.original = new MaterialPropertyBlock();
                    renderer.GetPropertyBlock(member.original);
                }
                if (scratch == null) scratch = new MaterialPropertyBlock();
                renderer.GetPropertyBlock(scratch);
                scratch.SetVector(MainLight, member.light.WithDaylight(key, power));
                renderer.SetPropertyBlock(scratch);
                member.applied = true;
            }
        }
    }
}
