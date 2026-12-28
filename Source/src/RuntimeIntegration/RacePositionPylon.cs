using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using CircuitSuperExpand.TrackFormat;
using CircuitSuperstars;
using UnityEngine;
using UnityEngine.Rendering;

namespace CircuitSuperExpand.RuntimeIntegration
{
    public sealed partial class ProofSceneGeometry
    {
        private void BuildRacePositionPylon(TrackData data,RoadRibbonMesh road,Shader shader,int layer)
        {
            var pose=PitExitPylonPlacement.Find(data,road);
            if(pose==null){FeatureLog.Source.LogWarning("Pylon omitted: no clear pit-exit location.");return;}
            var root=Child("Race position pylon",Root.transform);root.layer=layer;root.transform.localPosition=Graded(pose.position);
            root.transform.localRotation=Quaternion.Euler(0,pose.yaw,0);
            var display=root.AddComponent<PackageRacePositionPylon>();
            display.Configure(shader,layer,o=>Own(o));
            if(Environment.GetEnvironmentVariable("CSE_DISABLE_POSITION_PYLON_UPDATES")=="1")
            {
                display.enabled=false;
                FeatureLog.Source.LogInfo("Race position pylon live updater disabled for performance comparison; static model retained.");
            }
        }
    }

    public sealed class PackageRacePositionPylon:MonoBehaviour
    {
        private Mesh[] textMeshes; private string[] values; private float nextUpdate;
        private Func<UnityEngine.Object,UnityEngine.Object> own;
        internal void Configure(Shader shader,int layer,Func<UnityEngine.Object,UnityEngine.Object> owner)
        {
            own=owner;
            using(var input=new MemoryStream(Convert.FromBase64String(RacePositionPylonMeshData.Data)))
            using(var zip=new GZipStream(input,CompressionMode.Decompress))
            using(var reader=new BinaryReader(zip,Encoding.UTF8))
            {
                if(reader.ReadInt32()!=1)throw new InvalidDataException("Invalid pylon model.");
                int count=reader.ReadInt32();
                for(int i=0;i<count;i++)
                {
                    var name=Encoding.UTF8.GetString(reader.ReadBytes(reader.ReadInt32()));
                    var color=new Color(reader.ReadSingle(),reader.ReadSingle(),reader.ReadSingle());
                    int nv=reader.ReadInt32(),nt=reader.ReadInt32();var v=new Vector3[nv];var t=new int[nt];
                    // The Blender snapshot's text runs along +X, which reads
                    // backwards when viewed from Unity's +Z display front.
                    // Reflect the complete face, including its baked labels.
                    for(int j=0;j<nv;j++)v[j]=new Vector3(-reader.ReadSingle(),reader.ReadSingle(),reader.ReadSingle());
                    for(int j=0;j<nt;j++)t[j]=reader.ReadInt32();
                    ReverseWinding(t);
                    var mesh=(Mesh)own(new Mesh {name="Pylon "+name,vertices=v,triangles=t});mesh.RecalculateNormals();mesh.RecalculateBounds();
                    var material=(Material)own(new Material(shader){name="Pylon "+name});material.SetColor("_BaseColor",color);if(material.HasProperty("_Color"))material.SetColor("_Color",color);
                    var obj=new GameObject(name);obj.transform.SetParent(transform,false);obj.layer=layer;
                    obj.AddComponent<MeshFilter>().sharedMesh=mesh;var render=obj.AddComponent<MeshRenderer>();render.sharedMaterial=material;render.shadowCastingMode=ShadowCastingMode.Off;
                }
            }
            textMeshes=new Mesh[14];values=new string[14];
            var ink=(Material)own(new Material(shader){name="Pylon live text"});var amber=new Color(1,.38f,.05f);ink.SetColor("_BaseColor",amber);if(ink.HasProperty("_Color"))ink.SetColor("_Color",amber);
            for(int i=0;i<textMeshes.Length;i++)
            {
                var obj=new GameObject("Live pylon text "+i);obj.transform.SetParent(transform,false);obj.layer=layer;
                textMeshes[i]=(Mesh)own(new Mesh{name="Pylon text "+i});obj.AddComponent<MeshFilter>().sharedMesh=textMeshes[i];obj.AddComponent<MeshRenderer>().sharedMaterial=ink;
            }
        }
        private void Update()
        {
            if(Time.unscaledTime<nextUpdate)return;nextUpdate=Time.unscaledTime+.25f;
            using(CircuitSuperExpand.AI.AiRuntimeProfile.Measure(CircuitSuperExpand.AI.AiWorkStage.Pylon))Refresh();
        }
        private void Refresh()
        {
            var race=RaceManager.Instance;
            if(race==null||race.gameObject.scene!=gameObject.scene||race.RacerData==null){Clear();return;}
            int count=Math.Min(12,race.standings.Count);
            for(int i=0;i<12;i++)
            {
                string name="";
                if(i<count)
                {
                    RacingTeamConfiguration config;
                    var id=race.standings[i];
                    int slot=race.RacerData.RacingTeamIDs.IndexOf(id);
                    string display=RacingTeamConfigurationManager.TryGetPlayingConfig(id,out config)&&config.racerName!=null
                        ? config.racerName.Localize() : null;
                    name=PylonLabel.Abbreviate(display, (slot>=0 ? slot : i)+1);
                }
                Set(i,name,.4f,6.42f-i*.49f,.43f);
            }
            RacerLapDatum lap;
            string current=count>0&&race.RacerData.LapData.TryGetValue(race.standings[0],out lap)?lap.currentLapNumber.ToString():"";
            var laps=race.EndCondition as LapRaceEndCondition;
            Set(12,current,.46f,7.08f,.55f);Set(13,laps==null?"":laps.TotalLaps.ToString(),1.16f,7.08f,.27f);
        }
        private void Clear(){if(textMeshes==null)return;for(int i=0;i<values.Length;i++)if(values[i]!=""){values[i]="";textMeshes[i].Clear();}}
        private void Set(int index,string value,float x,float y,float scale)
        {
            if(values[index]==value)return;values[index]=value;var mesh=textMeshes[index];mesh.Clear();
            if(string.IsNullOrEmpty(value))return;
            var part=StartLightGantry.NameBoard(value);var v=new Vector3[part.vertices.Length];
            // NameBoard already lays out glyphs for the +Z viewer. Reflect
            // the position to match the static face, but not the glyphs.
            for(int i=0;i<v.Length;i++){var p=part.vertices[i];v[i]=new Vector3(-x+(p.x-3.2f)*scale,y+(p.y-6.47f)*scale,.245f);}
            mesh.vertices=v;mesh.triangles=part.triangles;mesh.RecalculateNormals();mesh.RecalculateBounds();
        }
        private static void ReverseWinding(int[] triangles)
        {
            // Reflection reverses handedness; retain the original outward face.
            for(int i=0;i<triangles.Length;i+=3)
            {int first=triangles[i];triangles[i]=triangles[i+2];triangles[i+2]=first;}
        }
    }
}
