using System;
using CircuitSuperExpand.TrackFormat;
using CircuitSuperstars;
using UnityEngine;

namespace CircuitSuperExpand.AI
{
    // Only our per-car copies are mutable. Native module factory/controls stay in use.
    internal sealed class NativeAiKnowledgeCar
    {
        internal readonly AutomobilePipeline Car;
        internal readonly RacingTeamID Team;
        internal readonly RacerAIDescriptor Descriptor;
        internal readonly PidAiControlModuleDescriptor Control;
        internal readonly RacerAIDescriptor Original;
        internal readonly RaceManager Race;
        internal AiProfileSample LastSample;
        internal Vector2 LastThrottleTarget;
        internal long Updates;
        private readonly AiSpeedProfile profile;
        private readonly PidAiControlModuleDescriptor originalControl;
        private readonly Vector3 origin;

        internal NativeAiKnowledgeCar(AutomobilePipeline car,RacerAIDescriptor original,AiTrackKnowledge knowledge,Vector3 origin)
        {
            Car=car;Team=car.cachedRacingTeamIDComponent.RacingTeamId;Original=original;Race=RaceManager.Instance;
            this.origin=origin;profile=new AiSpeedProfile(knowledge);
            originalControl=(PidAiControlModuleDescriptor)original.controlModuleDescriptor;
            Control=UnityEngine.Object.Instantiate(originalControl);
            Control.name="cse-owned-cruise-control-"+car.GetInstanceID();Control.hideFlags=HideFlags.HideAndDontSave;
            Descriptor=UnityEngine.Object.Instantiate(original);Descriptor.name="cse-owned-cruise-ai-"+car.GetInstanceID();
            Descriptor.hideFlags=HideFlags.HideAndDontSave;Descriptor.controlModuleDescriptor=Control;
            Control.targetSpeed=15;LastSample.maximumSpeed=15;
        }
        internal void Apply(RacerAiManager manager,int index)
        {
            if(Car==null || Race!=RaceManager.Instance || manager.IndexOfAi(Team)!=index
                || !ReferenceEquals(manager.GetAiDescriptor(index),Descriptor))
                throw new InvalidOperationException("Owned speed-profile car/scene/descriptor identity changed.");
            if(originalControl.targetSpeed!=15 || originalControl.throttleLowTargetSpeed!=5 || !Control.overrideTargetSpeed || !Control.overridePIDs || Control.throttleLowTargetSpeed!=5)
                throw new InvalidOperationException("Native original or owned cruise profile invariants changed.");
            // This hook is inside native CalcControlValues, AFTER native lookahead
            // jobs complete and BEFORE the descriptor maximum is read by PID.
            LastThrottleTarget=manager.GetDriveTarget(index).targetThrottlePosition;
            LastSample=profile.Project(new Point3(LastThrottleTarget.x-origin.x,0,LastThrottleTarget.y-origin.z));
            Control.targetSpeed=LastSample.maximumSpeed;Updates++;
        }
        internal void DestroyOwned()
        {
            // The caller proves no native module still references Control first.
            UnityEngine.Object.Destroy(Descriptor);UnityEngine.Object.Destroy(Control);
        }
    }
}
