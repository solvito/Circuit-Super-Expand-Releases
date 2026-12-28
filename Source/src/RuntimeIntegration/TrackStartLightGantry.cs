using System;
using System.Collections.Generic;
using System.Linq;
using CircuitSuperExpand.TrackFormat;
using CircuitSuperExpand.Visuals;
using CircuitSuperstars;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    public sealed partial class ProofSceneGeometry
    {
        private void BuildStartLightGantry(CircuitSuperExpand.TrackFormat.TrackData data,string circuitName,Shader shader,int layer)
        {
            if(string.IsNullOrWhiteSpace(circuitName))throw new InvalidOperationException("The package circuit name is required for its gantry.");
            var root=StartLightGantryVisuals.Create(Root.transform,data,circuitName,shader,layer,o=>Own(o));
            if (elevation != null)
            {
                var point = root.transform.localPosition;
                root.transform.localPosition += Vector3.up * elevation.Height(point.x,point.z);
            }
            root.AddComponent<PackageStartLightGantry>().Configure();
            var p=StartLightGantry.Place(data);
            FeatureLog.Source.LogInfo("Prepared named start-light gantry for "+circuitName+" at "+p.source+"; visual-only native countdown follower.");
        }
    }

    // Scene-owned visual follower: it reads the same local native stage clock
    // on local/host/joining clients and does not drive race time, physics or RPCs.
    public sealed class PackageStartLightGantry:MonoBehaviour
    {
        private sealed class Lamp {internal Material paint;internal string row;internal int column;}
        private Lamp[] lamps;
        private int previous=-1;
        internal void Configure()
        {
            var list=new List<Lamp>();
            foreach(var renderer in GetComponentsInChildren<MeshRenderer>(true))
            {
                if(!renderer.name.StartsWith("Lamp_",StringComparison.Ordinal))continue;
                var name=renderer.name.Split('_');int column;
                if(name.Length!=3||!int.TryParse(name[2],out column))throw new InvalidOperationException("Unexpected gantry lamp: "+renderer.name);
                list.Add(new Lamp{paint=renderer.sharedMaterial,row=name[1],column=column});
            }
            if(list.Count!=20)throw new InvalidOperationException("The gantry requires its twenty reference lamps.");
            lamps=list.ToArray();Apply(0,false);
        }
        private void LateUpdate()
        {
            var race=RaceManager.Instance;
            // Ignore stale singleton instances from a scene being unloaded.
            if(race==null||race.gameObject.scene!=gameObject.scene){Apply(0,false);return;}
            var stage=race.LocalStageId;
            if(stage==RaceStageID.Countdown)Apply(StartLightGantry.RedColumns(race.TimeInCurrentStage),false);
            else Apply(0,stage==RaceStageID.Racing&&race.TimeSinceRaceStart<5f);
        }
        private void OnDisable(){Apply(0,false);}
        private void Apply(int reds,bool green)
        {
            if(lamps==null)return;int state=reds+(green?10:0);if(state==previous)return;previous=state;
            foreach(var lamp in lamps)
            {
                bool red=lamp.row.StartsWith("Red",StringComparison.Ordinal),lit=red?StartLightGantry.RedColumnLit(lamp.column,reds):lamp.row=="Amber"&&green;
                var color=lit?(red?new Color(1,.015f,.005f):new Color(.015f,1,.12f)):new Color(.025f,.03f,.025f);
                lamp.paint.SetColor("_BaseColor",color);if(lamp.paint.HasProperty("_Color"))lamp.paint.SetColor("_Color",color);
                if(lit){lamp.paint.EnableKeyword("_EMISSION");lamp.paint.SetColor("_EmissionColor",color*3f);}
                else {lamp.paint.SetColor("_EmissionColor",Color.black);lamp.paint.DisableKeyword("_EMISSION");}
            }
        }
    }
}
