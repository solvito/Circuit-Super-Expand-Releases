using System.Collections.Generic;
using System.Runtime.CompilerServices;
using CircuitSuperstars;
using HarmonyLib;
using Rewired;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal static class PitControls
    {
        // View/Back is otherwise free during driving. A short tap changes
        // camera on release, a hold invokes the normal respawn timer.
        private static readonly Dictionary<Joystick, ViewGesture> gestures = new Dictionary<Joystick, ViewGesture>();
        internal static void Suspend() => gestures.Clear();

        internal static bool CameraTap(Player player, Joystick stick)
        {
            var button = DrivingCameraFeature.CameraButton(stick);
            if (button == null) { gestures.Remove(stick); return false; }
            gestures.TryGetValue(stick,out var view);
            bool tap=view.Sample(player,Time.frameCount,Time.unscaledTime,button.value,button.justPressed,button.justReleased);
            gestures[stick]=view;
            return tap;
        }

        private static readonly HashSet<ActionElementMap> suppressed = new HashSet<ActionElementMap>();
        private static readonly List<ActionElementMap> maps = new List<ActionElementMap>();
        private static readonly List<ControllerTemplateElementTarget> targets = new List<ControllerTemplateElementTarget>();
        private static readonly string[] Actions = { "Throttle", "Brake", "Handbrake", "Respawn", "Clutch", "Steer", "Steer2" };
        private sealed class Assignment
        {
            internal Player owner;
            internal int seat;
            internal readonly List<Joystick> sticks=new List<Joystick>(1);
        }

        private static readonly ConditionalWeakTable<AutomobilePlayerInput, Assignment> assignments =
            new ConditionalWeakTable<AutomobilePlayerInput, Assignment>();

        // The native scheme is normally selected only at car creation or on a settings change.
        // Read the actual assignment immediately before native input, after any hot-plug callbacks.
        private static void RefreshScheme(AutomobilePlayerInput __instance, ref IAutomobileControlScheme ___controlScheme)
        {
            if (!ReInput.isReady || __instance.cpiID==0) return;
            var cpi=__instance.CPI;
            var player=cpi ? cpi.RewiredPlayer : null;
            if (player==null) return;
            int seat=System.Array.IndexOf(ControllerAssignments.RewiredPlayers,player);
            var devices=player.controllers.Joysticks;
            var state=assignments.GetOrCreateValue(__instance);
            bool changed=state.owner!=player || state.seat!=seat || state.sticks.Count!=devices.Count;
            for (int i=0; !changed && i<devices.Count; i++) changed=state.sticks[i]!=devices[i];
            if (changed)
            {
                foreach (var old in state.sticks) gestures.Remove(old);
                state.sticks.Clear();
                for(int i=0;i<devices.Count;i++) state.sticks.Add(devices[i]);
                state.owner=player;
                state.seat=seat;
            }
            bool screen=DrivingAccessories.NeedsScreenSpace(seat,devices.Count,
                (uint)seat<4 && devices.Count>0 && ScreenSpaceControl.PlayerHasScreenSpaceEnabled(seat));
            // A fresh car-space instance also starts fresh progressive steering history.
            if (screen)
            {
                if (changed || !(___controlScheme is ScreenSpaceControl)) ___controlScheme=new ScreenSpaceControl();
            }
            else if (changed || !(___controlScheme is CarSpaceControl)) ___controlScheme=new CarSpaceControl();
        }

        internal static void Install(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(AutomobilePlayerInput), nameof(AutomobilePlayerInput.AutomobilePhysicsUpdate)),
                prefix: new HarmonyMethod(typeof(PitControls), nameof(RefreshScheme)));
            // Screen-space driving also calls the car-space helper, then reads Respawn again.
            harmony.Patch(AccessTools.Method(typeof(CarSpaceControl), "CalculateInputsImpl"),
                prefix: new HarmonyMethod(typeof(PitControls), nameof(Reserve)),
                postfix: new HarmonyMethod(typeof(PitControls), nameof(Pedals)));
            harmony.Patch(AccessTools.Method(typeof(ScreenSpaceControl), "CalculateInputs"),
                postfix: new HarmonyMethod(typeof(PitControls), nameof(Pedals)));
        }

        internal static void Restore()
        {
            foreach (var map in suppressed) map.enabled = true;
            suppressed.Clear();
            maps.Clear();
            targets.Clear();
            Suspend();
        }

        // Suppress only conflicting driving actions, never UI navigation or the saved map.
        // Revisit assignments after hot-plugging or rebinding in the pause menu.
        internal static void Reserve(Player rewiredPlayer)
        {
            if (rewiredPlayer == null || !ReInput.isReady) return;
            // Rewired can replace enabled action maps without replacing a Player or Joystick.
            // Reuse the buffers and check before every native sample, including the first one.
            foreach (var stick in rewiredPlayer.controllers.Joysticks)
            {
                var pad = stick.GetTemplate<IGamepadTemplate>();
                if (pad == null) continue;
                foreach (var action in Actions)
                {
                    maps.Clear();
                    rewiredPlayer.controllers.maps.GetElementMapsWithAction(ControllerType.Joystick, stick.id, action, false, maps);
                    foreach (var map in maps)
                    {
                        if (!map.enabled) continue;
                        targets.Clear();
                        pad.GetElementTargets(new ControllerElementTarget(map), targets);
                        foreach (var target in targets)
                        {
                            int id = target.element.id;
                            if (id != GamepadTemplate.elementId_a && id != GamepadTemplate.elementId_b &&
                                id != GamepadTemplate.elementId_x && id != GamepadTemplate.elementId_y &&
                                id != GamepadTemplate.elementId_back && id != GamepadTemplate.elementId_dPad &&
                                (id < GamepadTemplate.elementId_dPadUp || id > GamepadTemplate.elementId_dPadLeft)) continue;
                            map.enabled = false;
                            suppressed.Add(map);
                            break;
                        }
                    }
                }
            }
        }

        private static void Pedals(Player rewiredPlayer, ref AutomobileInputs __result)
        {
            if (rewiredPlayer==null || !ReInput.isReady || !Application.isFocused) { Suspend(); return; }
            var manager=ViewportManager.Instance;
            bool driving=manager && DrivingCameraFeature.CanReadDrivingInput(manager.raceUI);
            if (!driving) Suspend();
            foreach (var stick in rewiredPlayer.controllers.Joysticks)
            {
                var pad = stick.GetTemplate<IGamepadTemplate>();
                if (pad == null) continue;
                float y = pad.rightStick?.vertical?.value ?? 0;
                float gas = Mathf.Max(pad.rightTrigger?.value ?? 0, y);
                float brake = Mathf.Max(pad.leftTrigger?.value ?? 0, -y);
                if (gas > .05f) __result.throttle.AsFloat = Mathf.Max(__result.throttle.AsFloat, gas);
                if (brake > .05f) __result.brake.AsFloat = Mathf.Max(__result.brake.AsFloat, brake);
                if (driving && pad.back?.value == true && gestures.TryGetValue(stick,out var view)
                    && view.Respawn(rewiredPlayer,Time.frameCount,Time.unscaledTime)) __result.respawn = true;
            }
        }

        internal static void Read(Player player, RacingTeamID id, int seat, ref bool horn, ref bool lights)
        {
            bool flash = false;
            bool left = AccessoryKeys.Pit(seat);
            foreach (var stick in player.controllers.Joysticks)
            {
                var pad = stick.GetTemplate<IGamepadTemplate>();
                if (pad == null) continue;
                lights |= pad.b?.justPressed == true;
                flash |= pad.y?.justPressed == true;
                horn |= pad.a?.value == true || pad.x?.justPressed == true;
                var d = pad.dPad;
                left |= d?.left?.value == true;
            }
            if (flash && !lights) StandalonePlugin.FlashHeadlights(id);
            if (StandalonePlugin.EnhancedPits)
                PitStrategyHud.InputFor(id, left);
        }
    }

    public sealed partial class StandalonePlugin
    {
        private void OnApplicationFocus(bool focused) { if(!focused) PitControls.Suspend(); }
        private void OnApplicationPause(bool paused) { if(paused) PitControls.Suspend(); }

        internal static void FlashHeadlights(RacingTeamID id)
        {
            if (!instance || instance.vehicleLights == null || !instance.lightRace ||
                instance.lightRace != RaceManager.Instance ||
                !RacingTeamIDComponent.AutomobileRegistry.TryGetValue(id, out var car) || !car) return;
            ToggleHeadlights(id);
            ToggleHeadlights(id);
            instance.vehicleLights.Flash(car);
        }
    }
}
