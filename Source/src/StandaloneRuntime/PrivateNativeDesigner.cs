using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using CircuitSuperstars;
using CircuitSuperstars.ScenarioSetupUi;
using FireUI;
using HarmonyLib;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public sealed partial class StandalonePlugin
    {
        private bool privateNativeDesignerVisible;
        private NormalRaceScenarioDesigner privateNativeDesigner;
        private TrackDescriptor[] privateNativeOriginalTracks;
        private int privateNativeOriginalMaxRaces;

        private bool PrivateNativeDesignerVisible { get { return privateNativeDesignerVisible&&!privateLobbyEditing; } }

        public static GameFlow ResolveNativeTournamentFlow(out int vehicleNodeIndex)
        {
            // Read the same descriptor wired to the game's normal Free Play
            // connection panel. No invented flow, event loop or podium order.
            var descriptors=Resources.FindObjectsOfTypeAll<TransitionToGameModeOnMainMenuLoad>()
                .Where(t=>t!=null&&t.gameObject.scene.IsValid()&&t.gameObject.scene.isLoaded
                    &&t.freePlay.connectionPanel!=null&&t.freePlay.connectionPanel.gameFlowDescriptor!=null)
                .Select(t=>t.freePlay.connectionPanel.gameFlowDescriptor).Distinct().ToArray();
            if(descriptors.Length!=1)
                throw new InvalidOperationException("The native Free Play tournament flow is unavailable or ambiguous.");
            var flow=descriptors[0].ToGameFlow();
            if(flow==null||flow.nodes==null||flow.nodes.Count==0)
                throw new InvalidOperationException("The native Free Play tournament flow is empty.");
            int designer=-1;
            for(int i=0;i<flow.nodes.Count;i++)
            {
                var node=flow.nodes[i];RaceScenarioDesignerType kind;
                if(node.nodeType==GameFlowNodeType.DesignRaceScenario&&node.nodeData!=null
                    &&node.TryGetEnum("designerType",out kind)&&kind==RaceScenarioDesignerType.Normal)
                {designer=i;break;}
            }
            vehicleNodeIndex=-1;
            if(designer>=0)
                for(int i=designer+1;i<flow.nodes.Count;i++)
                    if(flow.nodes[i].nodeType==GameFlowNodeType.VehicleSelect){vehicleNodeIndex=i;break;}
            if(vehicleNodeIndex<0||!flow.nodes.Skip(vehicleNodeIndex+1).Any(n=>n.nodeType==GameFlowNodeType.Race))
                throw new InvalidOperationException("The native tournament flow has no car selection followed by racing.");
            return flow;
        }

        private static void InstallPrivateNativeDesignerPatches(Harmony harmony)
        {
            Patch(harmony,typeof(NormalRaceScenarioDesigner),"OnEnable",nameof(PreparePrivateNativeDesigner));
            harmony.Patch(AccessTools.Method(typeof(NormalRaceScenarioDesigner),"OnDisable"),
                postfix:new HarmonyMethod(typeof(StandalonePlugin),nameof(RestorePrivateNativeDesignerTracks)));
            Patch(harmony,typeof(NormalRaceScenarioDesigner),"OnPlayerActivateFinalTrackSelectionAdvanceButton",nameof(SubmitPrivateNativeDesigner));
            Patch(harmony,typeof(RaceScenarioDesignerInjectedHandler),"TryConsumeInput",nameof(HandlePrivateNativeDesignerBack));
        }

        private void OpenPrivateNativeDesigner()
        {
            var state=GameStateManager.Instance;
            if(!IsPrivateNativeHost||!context.privateNativeSetup||!onlineAttached||liveStopping
                ||state==null||state.IsTransitioning||!state.IsGameStateValid
                ||state.GameState!=GameState.FrontEndDesignRaceScenario||RaceManager.Instance!=null)
            { OnlineError="The host can configure the tournament while the private room is ready.";return; }
            var navigator=FrontEndNavigator.Instance;
            if(navigator==null||navigator.designNormalRaceScenario==null)
            { OnlineError="The game's race setup screen is unavailable.";return; }
            if(LocalPlayerManager.States[0].Mode!=LocalPlayerMode.Joined)
            { OnlineError="Join a local driver before opening race setup.";return; }
            OnlineError=null;
            LocalPlayerManager.SetProfileContextPlayer(1);
            privateNativeDesignerVisible=true;OnlineMenuVisible=privateLobbyEditing;
            if(!privateLobbyEditing)ReleaseOnlinePresentation();
            navigator.NavigateToDesignNormalRaceScenario(true);
        }

        private static bool PreparePrivateNativeDesigner(NormalRaceScenarioDesigner __instance)
        {
            if(instance==null||!instance.privateNativeDesignerVisible)return true;
            if(!instance.IsPrivateNativeHost||!context.privateNativeSetup)
            { instance.OnlineError="Only this room's host can change race settings.";instance.ClosePrivateNativeDesigner();return false; }
            try
            {
                // The outgoing FireUI panel may clear its profile scope. Bind
                // after that clear, before native preset loading runs.
                LocalPlayerManager.SetProfileContextPlayer(1);
                var type=Type.GetType("CircuitSuperExpand.RuntimeIntegration.CatalogueExperimentPlugin, CircuitSuperExpand.RuntimeIntegration",true);
                var method=type.GetMethod("GetPrivateDesignerTracks",BindingFlags.Public|BindingFlags.Static);
                if(method==null)throw new MissingMethodException("The circuit runtime does not expose the private tournament catalogue.");
                var tracks=method.Invoke(null,null) as TrackDescriptor[];
                if(tracks==null||tracks.Length==0)throw new InvalidOperationException("No compatible race circuits are available.");
                if(instance.privateNativeDesigner!=__instance)
                {
                    instance.privateNativeDesigner=__instance;
                    instance.privateLobbyPanels=null;
                    instance.privateLobbyDirty=true;
                    instance.privateNativeOriginalTracks=__instance.availableTracks;
                    instance.privateNativeOriginalMaxRaces=__instance.maxNumRaces;
                }
                // BindChoosers uses this limit on initial load and every preset change.
                __instance.maxNumRaces=PrivateRaceSchedule.MaximumRaces;
                __instance.availableTracks=tracks;
                return true;
            }
            catch(Exception error)
            {
                instance.OnlineError=error is TargetInvocationException&&error.InnerException!=null?error.InnerException.Message:error.Message;
                instance.ClosePrivateNativeDesigner();return false;
            }
        }

        private static void RestorePrivateNativeDesignerTracks(NormalRaceScenarioDesigner __instance)
        {
            if(instance==null||instance.privateNativeDesigner!=__instance)return;
            __instance.maxNumRaces=instance.privateNativeOriginalMaxRaces;
            __instance.availableTracks=instance.privateNativeOriginalTracks;
            instance.privateNativeOriginalTracks=null;instance.privateNativeDesigner=null;
            instance.privateLobbyPanels=null;
            instance.privateNativeDesignerVisible=false;
        }

        private static bool SubmitPrivateNativeDesigner(NormalRaceScenarioDesigner __instance)
        {
            if(instance==null||!context.privateLive||!context.privateNativeSetup)return true;
            // This callback is the native last-track confirmation. Its normal
            // ChooseRaceScenario is server-only, and AdvanceFlow on a remote
            // client would advance without setting the authoritative scenario.
            if(!instance.privateNativeDesignerVisible||!instance.IsPrivateNativeHost)
            { instance.OnlineError="Only the host may submit the tournament setup.";return false; }
            try
            {
                var scenario=__instance.CreateRaceScenario();
                if(scenario==null)throw new InvalidOperationException("The native race setup did not produce a tournament.");
                // Preserve native presets and every native scenario field.
                AccessTools.Method(typeof(NormalRaceScenarioDesigner),"SaveLatestPreset").Invoke(__instance,null);
                // Editing/confirming settings never starts the race. Only the
                // lobby's explicit Start racing button submits a start proposal.
                instance.privateLobbyDirty=true;
                instance.privateLobbyEditing=true;instance.OnlineMenuVisible=true;
            }
            catch(Exception error)
            {
                instance.OnlineError=error is TargetInvocationException&&error.InnerException!=null?error.InnerException.Message:error.Message;
            }
            return false;
        }

        private static bool HandlePrivateNativeDesignerBack(InputEvent e,ref FireUIStackOperation stackOperation,ref bool __result)
        {
            if(instance==null||!instance.privateNativeDesignerVisible||!instance.IsPrivateNativeHost
                ||!context.privateNativeSetup||e.type!=InputEventType.Back)return true;
            // Native designer Back otherwise CmdRemoveAllPlayers(). Keep the
            // private room membership and return to the existing room controls.
            stackOperation=FireUIStackOperation.None();__result=true;
            if(e.subtype==InputEventSubtype.Begin)instance.ClosePrivateNativeDesigner();
            return false;
        }

        private void ClosePrivateNativeDesigner()
        {
            bool wasVisible=privateNativeDesignerVisible;
            privateNativeDesignerVisible=false;OnlineMenuVisible=true;
            if(wasVisible)StartCoroutine(ReturnFromPrivateNativeDesigner());
        }
        private IEnumerator ReturnFromPrivateNativeDesigner()
        {
            // Do not compete with the native button's stack operation or the
            // navigator's current update; preserve the current network flow.
            yield return null;
            var state=GameStateManager.Instance;
            if(state!=null&&state.GameState==GameState.FrontEndDesignRaceScenario
                &&FrontEndNavigator.Instance!=null)FrontEndNavigator.Instance.NavigateToTopLevel();
        }
    }
}
