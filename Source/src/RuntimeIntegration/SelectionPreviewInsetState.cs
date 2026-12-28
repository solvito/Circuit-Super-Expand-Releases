using System.Collections.Generic;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // Restore each native panel's own visibility when returning to a built-in map.
    public sealed class SelectionPreviewInsetState
    {
        private readonly Dictionary<Behaviour,bool> snapshots=new Dictionary<Behaviour,bool>();
        public void Apply(Behaviour inset,bool customPreview)
        {
            if(inset==null)return;
            if(customPreview)
            {
                if(!snapshots.ContainsKey(inset))snapshots.Add(inset,inset.enabled);
                inset.enabled=false;
            }
            else
            {
                bool enabled;
                if(snapshots.TryGetValue(inset,out enabled)){inset.enabled=enabled;snapshots.Remove(inset);}
            }
        }
        public void Restore()
        {
            foreach(var pair in snapshots)if(pair.Key!=null)pair.Key.enabled=pair.Value;
            snapshots.Clear();
        }
    }
}
