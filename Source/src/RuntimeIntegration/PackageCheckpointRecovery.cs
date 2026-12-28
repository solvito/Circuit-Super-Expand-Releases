using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using CircuitSuperExpand.TrackFormat;
using CircuitSuperstars;
using CircuitSuperstars.TrackData;
using HarmonyLib;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // Applies to every constructed package, including existing exports. The
    // scene registry keeps original circuits and explicit race restarts native.
    public sealed class PackageCheckpointRecovery : MonoBehaviour
    {
        private static readonly Dictionary<int,PackageCheckpointRecovery> scenes=new Dictionary<int,PackageCheckpointRecovery>();
        private static readonly ConditionalWeakTable<object,PendingRecovery> pending=new ConditionalWeakTable<object,PendingRecovery>();
        private sealed class PendingRecovery {internal PackageCheckpointRecovery owner;}
        internal static Func<AutomobilePipeline, PitAiApproach> CommittedApproach;
        private CheckpointRecoveryRoute route;
        private Vector3 origin;
        internal void Configure(TrackData data,Vector3 worldOrigin){route=new CheckpointRecoveryRoute(data);origin=worldOrigin;}
        private void OnEnable(){if(route!=null)scenes[gameObject.scene.handle]=this;}
        private void OnDisable()
        {PackageCheckpointRecovery current;if(scenes.TryGetValue(gameObject.scene.handle,out current)&&ReferenceEquals(current,this))scenes.Remove(gameObject.scene.handle);}

        internal static MethodInfo CalculateMethod {get{return AccessTools.DeclaredMethod(typeof(RespawnManagerServer),"CalcRespawnPositionAndForward");}}
        internal static MethodInfo CoroutineMethod {get{return AccessTools.DeclaredMethod(typeof(RespawnManagerServer),"RespawnVehicle");}}
        private static FieldInfo automobileField,checkpointField,lastGoodTimeField;
        internal static void Install(Harmony harmony)
        {
            ValidateNativeContract();
            harmony.CreateClassProcessor(typeof(PackageCheckpointTargetPatch)).Patch();
            harmony.CreateClassProcessor(typeof(PackageCheckpointCoroutinePatch)).Patch();
        }
        internal static void ValidateNativeContract()
        {
            var calculate=CalculateMethod;var coroutine=CoroutineMethod;
            if(calculate==null||coroutine==null)throw new InvalidOperationException("Native checkpoint recovery methods are unavailable.");
            var p=calculate.GetParameters();var c=coroutine.GetParameters();
            if(!calculate.IsStatic||calculate.ReturnType!=typeof(void)||p.Length!=5||p[0].ParameterType!=typeof(bool)||p[2].ParameterType!=typeof(LayerMask)
                ||p[3].ParameterType!=typeof(Vector3).MakeByRefType()||p[4].ParameterType!=typeof(Quaternion).MakeByRefType()
                ||coroutine.IsStatic||coroutine.ReturnType!=typeof(IEnumerator)||c.Length!=6||c[0].ParameterType!=typeof(bool)||c[2].ParameterType!=p[1].ParameterType||c[3].ParameterType!=typeof(AutomobilePipeline))
                throw new InvalidOperationException("Native checkpoint recovery signatures changed.");
            automobileField=AccessTools.Field(p[1].ParameterType,"automobile");checkpointField=AccessTools.Field(p[1].ParameterType,"lastCheckpoint");lastGoodTimeField=AccessTools.Field(p[1].ParameterType,"lastGoodTimeOnTrackSpline");
            if(automobileField==null||automobileField.FieldType!=typeof(AutomobilePipeline)||checkpointField==null||checkpointField.FieldType!=typeof(ProgressCheckpoint)||lastGoodTimeField==null||lastGoodTimeField.FieldType!=typeof(float))
                throw new InvalidOperationException("Native registered recovery state changed.");
        }
        internal static bool TryCalculate(object registered,LayerMask mask,out Vector3 position,out Quaternion rotation)
        {
            position=default(Vector3);rotation=Quaternion.identity;
            if(registered==null||automobileField==null)return false;
            pending.Remove(registered);
            var car=automobileField.GetValue(registered) as AutomobilePipeline;PackageCheckpointRecovery owner;
            if(car==null||!scenes.TryGetValue(car.gameObject.scene.handle,out owner)||owner==null||!owner.isActiveAndEnabled)return false;
            var checkpoint=checkpointField.GetValue(registered) as ProgressCheckpoint;
            int index=checkpoint==null?-1:checkpoint.CheckpointIndex;
            if(checkpoint!=null&&(checkpoint.gameObject.scene!=car.gameObject.scene||checkpoint.CheckpointId!=index+1))return false;
            Spawn pose;if(!owner.route.TryGet(index,out pose))return false;
            if(checkpoint!=null&&(!PackageRules.Finite(checkpoint.TimeOnProgressPath)||Math.Abs(checkpoint.TimeOnProgressPath-owner.route.TimeAt(index))>.0001f))return false;
            var target=owner.origin+new Vector3(pose.position.x,pose.position.y,pose.position.z);var forward=Quaternion.Euler(0,pose.yaw,0)*Vector3.forward;
            string source=index<0?"initial marker":"main checkpoint";
            // A checkpoint inside the currently occupied pit section retains its
            // pit route. Outside that interval, return to the main checkpoint.
            var pits=PitManager.Instance;
            if(checkpoint!=null&&pits!=null&&car.cachedRacingTeamIDComponent!=null&&pits.IsRacerInPitLane(car.cachedRacingTeamIDComponent.RacingTeamId))
            {
                var spline=DynamicTrackData.PitLaneData==null?null:DynamicTrackData.PitLaneData.PitLaneProgressSpline;
                if(spline!=null)
                {
                    float time;
                    if(CheckpointRecoveryRoute.TryPitTime(checkpoint.TimeOnProgressPath,spline.BeginTime,spline.EndTime,out time))
                    {Vector2 p,d;spline.EvaluateAt(time,out p,out d);target.x=p.x;target.z=p.y;forward=new Vector3(d.x,0,d.y).normalized;source="pit checkpoint";}
                }
            }
            else if (checkpoint != null && pits != null && car.cachedRacingTeamIDComponent != null)
            {
                var approach = CommittedApproach?.Invoke(car);
                if (approach != null && approach.TryRecoveryPose(checkpoint.TimeOnProgressPath, out var retry))
                {
                    var candidate = owner.origin + new Vector3(retry.position.x, 0, retry.position.z);
                    if (Physics.Raycast(new Vector3(candidate.x,200,candidate.z), Vector3.down, out var ground, 250, mask, QueryTriggerInteraction.Ignore)
                        && ground.transform.IsChildOf(owner.transform) && ground.collider.GetComponent<DrivingSurfaceMaterialComponent>() != null)
                    {
                        target = candidate;
                        forward = Quaternion.Euler(0,retry.yaw,0)*Vector3.forward;
                        source = "AI pit approach";
                    }
                }
            }
            RaycastHit hit;
            if(forward.sqrMagnitude<.5f||!Physics.Raycast(new Vector3(target.x,200,target.z),Vector3.down,out hit,250,mask,QueryTriggerInteraction.Ignore)
                ||!hit.transform.IsChildOf(owner.transform)||hit.collider.GetComponent<DrivingSurfaceMaterialComponent>()==null)return false;
            position=hit.point;rotation=Quaternion.LookRotation(forward,hit.normal);
            lastGoodTimeField.SetValue(registered,checkpoint==null?0:checkpoint.TimeOnProgressPath);
            pending.Add(registered,new PendingRecovery {owner=owner});
            FeatureLog.Source.LogInfo("Checkpoint recovery: car="+car.name+"; checkpoint="+index+"; source="+source+"; local="+(position-owner.origin).ToString("F3")+"; native lap restart suppressed");
            return true;
        }
        internal static bool Consume(object registered,AutomobilePipeline car)
        {
            PendingRecovery value;if(registered==null||!pending.TryGetValue(registered,out value))return false;
            pending.Remove(registered);
            return car!=null&&value.owner!=null&&value.owner.isActiveAndEnabled&&value.owner.gameObject.scene==car.gameObject.scene;
        }
    }
    [HarmonyPatch] internal static class PackageCheckpointTargetPatch
    {
        private static MethodBase TargetMethod(){return PackageCheckpointRecovery.CalculateMethod;}
        private static bool Prefix(object __1,LayerMask __2,ref Vector3 __3,ref Quaternion __4)
        {Vector3 position;Quaternion rotation;if(!PackageCheckpointRecovery.TryCalculate(__1,__2,out position,out rotation))return true;__3=position;__4=rotation;return false;}
    }
    [HarmonyPatch] internal static class PackageCheckpointCoroutinePatch
    {
        private static MethodBase TargetMethod(){return PackageCheckpointRecovery.CoroutineMethod;}
        private static void Prefix(ref bool __0,object __2,AutomobilePipeline __3)
        {if(PackageCheckpointRecovery.Consume(__2,__3))__0=false;}
    }
}
