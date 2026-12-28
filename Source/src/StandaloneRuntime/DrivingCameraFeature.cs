using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Cinemachine;
using CircuitSuperstars;
using FireUI;
using FireUI.Localization;
using HarmonyLib;
using Rewired;
using UnityEngine;
using UnityEngine.UI;

namespace CircuitSuperExpand.StandaloneRuntime
{
    // Presentation only. Native viewport creation, physics, inputs and race flow
    // continue to own their objects. An absent preference always means Original.
    internal static class DrivingCameraFeature
    {
        private static readonly ConditionalWeakTable<PlayerVehicleCamera, DrivingView> cameras = new ConditionalWeakTable<PlayerVehicleCamera, DrivingView>();
        private static readonly ConditionalWeakTable<Rigidbody, DrivingView> targets = new ConditionalWeakTable<Rigidbody, DrivingView>();
        private static readonly ConditionalWeakTable<CinemachineVirtualCameraBase, DrivingView> virtualCameras = new ConditionalWeakTable<CinemachineVirtualCameraBase, DrivingView>();
        private static readonly ConditionalWeakTable<Collider, BoundOwner> boundOwners = new ConditionalWeakTable<Collider, BoundOwner>();
        private static readonly ConditionalWeakTable<ScreenSpaceControl, OriginalSteering> steering = new ConditionalWeakTable<ScreenSpaceControl, OriginalSteering>();
        private static DrivingCameraPreferenceStore preferences;
        private static Action<string> log;
        private static DrivingCameraMode[] playerModes = new DrivingCameraMode[DrivingCameraPreferenceStore.PlayerCount];

        internal static void Install(Harmony harmony, string profileDirectory, Action<string> logger)
        {
            log = logger;
            preferences = new DrivingCameraPreferenceStore(profileDirectory);
            playerModes = new DrivingCameraMode[DrivingCameraPreferenceStore.PlayerCount];
            try { playerModes = preferences.LoadModes(); }
            catch (Exception error) { log?.Invoke("Camera preference could not be read; using Original. " + error.Message); }
            Patch(harmony, typeof(SettingsPanel), "OnEnable", nameof(BindVideoSetting), false);
            Patch(harmony, typeof(ViewportManager), "CreateViewport", nameof(RegisterViewport), false);
            harmony.Patch(AccessTools.Method(typeof(PlayerVehicleCamera), nameof(PlayerVehicleCamera.PositionCamera)),
                prefix: new HarmonyMethod(typeof(DrivingCameraFeature), nameof(PositionCamera)),
                postfix: new HarmonyMethod(typeof(DrivingCameraFeature), nameof(WidenOriginalView)),
                finalizer: new HarmonyMethod(typeof(DrivingCameraFeature), nameof(RestoreOriginalPitch)));
            Patch(harmony, typeof(PlayerVehicleCamera), "SetTarget", nameof(ResetDrivingView), false);
            Patch(harmony, typeof(PlayerVehicleCamera), "ResetCamera", nameof(ResetDrivingView), false);
            harmony.Patch(AccessTools.Method(typeof(PlayerNameIndicator), "LateUpdate"),
                postfix: new HarmonyMethod(typeof(DrivingCameraFeature), nameof(FadeDistantNames)),
                transpiler: new HarmonyMethod(typeof(DrivingCameraFeature), nameof(ClampNameScale)));
            // Online human drivers use ScoreCard during RaceUI's grid flyover.
            harmony.Patch(AccessTools.Method(typeof(ScoreCard), "LateUpdate"),
                postfix: new HarmonyMethod(typeof(DrivingCameraFeature), nameof(HidePassedCard)),
                transpiler: new HarmonyMethod(typeof(DrivingCameraFeature), nameof(ClampNameScale)));
            Patch(harmony, typeof(ScreenSpaceControl), "CalculateInputs", nameof(UpdateScreenSpaceDirection), true);
            Patch(harmony, typeof(CinemachineConfiner), "PostPipelineStageCallback", nameof(ConfineCamera), true);
            Patch(harmony, typeof(RespawnManagerClient), "UserCode_TargetFinishRespawn", nameof(ResetAfterRecovery), false);
            Patch(harmony, typeof(RaceUI), "Start", nameof(AddPauseBindings), false);
            Patch(harmony, typeof(RaceUI), "OnDestroy", nameof(EndRaceAudio), false);
            Patch(harmony, typeof(RaceUI), "Update", nameof(PollCameraInput), false);
            log?.Invoke("Driving camera for Player 1: " + ModeLabel(GetPlayerMode(0)) + ". See Pause for per-player keys.");
        }

        // Distant cars can exceed the indicator's distanceScaleFactor during grid views
        // and first-person racing. Extrapolating past the far size can negate both axes.
        private static IEnumerable<CodeInstruction> ClampNameScale(IEnumerable<CodeInstruction> instructions) =>
            Transpilers.MethodReplacer(instructions,
                AccessTools.Method(typeof(Mathf), nameof(Mathf.LerpUnclamped)),
                AccessTools.Method(typeof(Mathf), nameof(Mathf.Lerp)));

        private static void HidePassedCard(ScoreCard __instance)
        {
            // WorldToScreenPoint mirrors targets behind the lens. Native LateUpdate
            // reapplies the regular scale when they come back into view.
            if (!__instance.AttachesToTransform || !__instance.targetCamera || !__instance.targetTransform) return;
            var camera = __instance.targetCamera.transform;
            if (Vector3.Dot(camera.forward, __instance.targetTransform.position - camera.position) <= 0f)
                __instance.transform.localScale = Vector3.zero;
        }

        private static void FadeDistantNames(PlayerNameIndicator __instance)
        {
            if (__instance.IsViewportPlayer || __instance.isPodium || !__instance.onScreenIndicator.gameObject.activeSelf ||
                !__instance.targetCamera.TryGetComponent<CinemachineBrain>(out var brain)) return;

            // LateUpdate refreshes the native edge fade every frame for visible opponents.
            float opacity = NameOpacity(brain.ActiveVirtualCamera, __instance.automobilePipeline.cachedTransform.position);
            if (opacity < 1f) __instance.onScreenIndicatorCanvasGroup.alpha *= opacity;
        }

        internal static float NameOpacity(ICinemachineCamera liveCamera, Vector3 opponent)
        {
            // The same output camera also shows the grid and course overview.
            if (!(liveCamera is CinemachineVirtualCameraBase camera) ||
                !virtualCameras.TryGetValue(camera, out var view)) return 1f;

            // Measure from the car even when the native overhead camera is high above it.
            var car = view.Owner.GetTarget();
            if (!car) return 1f;
            float distance = Vector3.Distance(car.transform.position, opponent);
            return Mathf.InverseLerp(40f, 34f, distance);
        }

        private static void Patch(Harmony harmony, Type type, string name, string hook, bool prefix)
        {
            var method = AccessTools.Method(type, name);
            if (method == null) throw new MissingMethodException(type.FullName, name);
            var patch = new HarmonyMethod(typeof(DrivingCameraFeature), hook);
            harmony.Patch(method, prefix: prefix ? patch : null, postfix: prefix ? null : patch);
        }

        internal static DrivingCameraMode GetPlayerMode(int playerIndex) => playerModes[playerIndex];

        internal static void ChooseMode(int index) => ChoosePlayerMode(0, (DrivingCameraMode)index);

        internal static void ChoosePlayerMode(int playerIndex, DrivingCameraMode mode)
        {
            if (playerModes[playerIndex] == mode) return; // SetChoices also invokes its callback during binding.
            // Apply first: a preference-storage failure must never cancel the
            // actual camera switch or make reopening Video reset its selection.
            playerModes[playerIndex] = mode;
            try { preferences.SaveModes(playerModes); }
            catch (Exception error) { log?.Invoke("Camera changed, but its preference could not be saved: " + error.Message); }
            log?.Invoke("Player " + (playerIndex + 1) + " camera changed to " + ModeLabel(mode) + ".");
        }

        private static string ModeLabel(DrivingCameraMode mode) =>
            mode == DrivingCameraMode.FirstPerson ? "First Person" : mode.ToString();

        private static void BindVideoSetting(SettingsPanel __instance)
        {
            var template = __instance.fullscreenChooser;
            if (template == null || template.transform.parent == null) return;
            var parent = template.transform.parent;
            var existing = parent.Find("CSE Camera Chooser");
            FireUIChooser chooser;
            if (existing == null)
            {
                var row = UnityEngine.Object.Instantiate(template.gameObject, parent, false);
                row.name = "CSE Camera Chooser";
                row.transform.SetSiblingIndex(template.transform.GetSiblingIndex() + 1);
                chooser = row.GetComponent<FireUIChooser>();
                // The native chooser's root binder is its caption; the native
                // transitioner owns the separate choice displays. Do not let
                // the cloned Fullscreen localization replace the new caption.
                foreach (var component in row.GetComponents<Behaviour>())
                    if (component.GetType().FullName == "I2.Loc.Localize") component.enabled = false;
                chooser.labelDisplay.SetText("Camera");
                chooser.PollForChoices = null;
                chooser.PollForLabelAt = null;
                chooser.IsSelected = false;
                chooser.IsAvailableSelf = true;
                var tip = row.GetComponent<SetTipOnSelected>();
                if (tip == null) tip = row.AddComponent<SetTipOnSelected>();
                tip.TipOverride = LocText.NonLocalized("Each driver can use Xbox View or their camera key. See Pause for per-player keys.");
                row.SetActive(true);
                var layout = parent.GetComponent<CameraVideoSettingsLayout>();
                if (layout == null) layout = parent.gameObject.AddComponent<CameraVideoSettingsLayout>();
                layout.Arrange();
                parent.GetComponent<FireUISelector>()?.RequestRebuildNeighbourLookup();
            }
            else chooser = existing.GetComponent<FireUIChooser>();
            chooser.SetChoices(3, (int)GetPlayerMode(0), ChooseMode,
                i => LocText.NonLocalized(ModeLabel((DrivingCameraMode)i)));
        }

        private static void RegisterViewport(RacingTeamID racingTeamID, Rigidbody target, PlayerVehicleCamera __result, HUDModel hudModel)
        {
            if (__result == null || hudModel == null) return;
            var player = LocalPlayerManager.FindStateForRacingTeamID(racingTeamID);
            if (player != null) RegisterPlayerCamera(__result, player.PlayerIndex, hudModel, target);
        }

        internal static void RegisterPlayerCamera(PlayerVehicleCamera camera, int playerIndex, HUDModel hud = null, Rigidbody playerCar = null)
        {
            var state = cameras.GetValue(camera, owner => new DrivingView(owner, playerIndex));
            state.BindPitView(hud, playerCar);
            if (camera.virtualCamera != null)
            {
                virtualCameras.Remove(camera.virtualCamera);
                virtualCameras.Add(camera.virtualCamera, state);
            }
        }

        internal static IControllerTemplateButton CameraButton(Joystick joystick) =>
            joystick.GetTemplate<IGamepadTemplate>()?.back;

        private static void EndRaceAudio()
        {
            PitControls.Restore();
            StandalonePlugin.EndRaceHorns();
        }

        private static void AddPauseBindings(RaceUI __instance)
        {
            if (Application.isBatchMode) return;
            StandalonePlugin.PrepareHorns();
            AccessoryKeys.Load();
            foreach (var driver in ControllerAssignments.RewiredPlayers) PitControls.Reserve(driver);
            if (!__instance.pausePanel) return;
            try { PauseDrivingBindings.Attach(__instance.pausePanel); }
            catch (Exception error) { log?.Invoke("Could not add pause controls: " + error.Message); }
        }

        internal static bool CanReadDrivingInput(RaceUI ui)
        {
            if (!ui || !ui.isActiveAndEnabled || !Application.isFocused || !ReInput.isReady ||
                !ui.IsSelected || LoadingScreen.IsActive || ui.parentStack == null || ui.parentStack.IsTransitioning) return false;
            var race = GameStateManager.Instance;
            return race != null && !race.IsTransitioning && race.GameState == GameState.Racing;
        }

        private static void PollCameraInput(RaceUI __instance)
        {
            var manager = ViewportManager.Instance;
            if (manager == null || !CanReadDrivingInput(__instance)) { PitControls.Suspend(); return; }
            foreach (var player in LocalPlayerManager.States)
            {
                if (player?.Mode != LocalPlayerMode.Joined || player.RewiredPlayer == null
                    || !manager.TryFindViewport(player.RacingTeamID, out var viewport)) continue;
                var controllers = player.RewiredPlayer.controllers;
                int seat = player.PlayerIndex;
                if ((uint)seat >= 4) continue;
                // Rewired can assign the keyboard exclusively to one seat.
                // Only read these distinct shortcuts globally, never driving axes.
                bool pressed = Input.GetKeyDown(AccessoryKeys.Camera(seat));
                bool lights = Input.GetKeyDown(AccessoryKeys.Lights(seat));
                bool horn = Input.GetKey(AccessoryKeys.Horn(seat));
                foreach (var joystick in controllers.Joysticks)
                {
                    pressed |= PitControls.CameraTap(player.RewiredPlayer,joystick);
                }
                if (viewport.hudModel != null && !viewport.hudModel.IsFinished.Value)
                    PitControls.Read(player.RewiredPlayer, player.RacingTeamID, seat, ref horn, ref lights);
                if ((lights || horn) && viewport.hudModel != null && !viewport.hudModel.IsFinished.Value)
                {
                    if (lights) StandalonePlugin.ToggleHeadlights(player.RacingTeamID);
                    if (horn) StandalonePlugin.HoldHorn(seat, player.RacingTeamID);
                }
                if (pressed) CyclePlayerCamera(viewport);
            }
        }

        internal static bool CyclePlayerCamera(ViewportManager.Viewport viewport)
        {
            var player = viewport.localPlayerState;
            var camera = viewport.playerVehicleCamera;
            if (player?.Mode != LocalPlayerMode.Joined || viewport.hudModel == null || viewport.hudModel.IsFinished.Value
                || camera == null || !camera.isActiveAndEnabled || camera.GetTarget() == null
                || !cameras.TryGetValue(camera, out var state) || state.PlayerIndex != player.PlayerIndex) return false;
            var next = state.Mode == DrivingCameraMode.FirstPerson ? DrivingCameraMode.Original : state.Mode + 1;
            ChoosePlayerMode(player.PlayerIndex, next);
            return true;
        }

        private sealed class BoundOwner
        {
            internal readonly bool Authored;
            internal BoundOwner(Collider volume)
            { Authored = volume.GetComponent("CircuitSuperExpand.RuntimeIntegration.PackageCameraBounds") != null; }
        }
        private static bool ConfineCamera(CinemachineConfiner __instance, CinemachineVirtualCameraBase __0, CinemachineCore.Stage __1)
        {
            var volume = __instance.m_BoundingVolume;
            // Bypass only the authored isometric position bound, and only for
            // an active car-relative viewport. No enabled flags change;
            // newly attached bounds are covered on their very first frame.
            return __1 != CinemachineCore.Stage.Body || __0 == null || volume == null
                || !virtualCameras.TryGetValue(__0, out var state) || !state.Active
                || state.Mode == DrivingCameraMode.Original
                || !boundOwners.GetValue(volume, v => new BoundOwner(v)).Authored;
        }

        private static bool PositionCamera(PlayerVehicleCamera __instance, float deltaTime, out float? __state)
        {
            __state = null;
            // Only native driving viewports are registered. Grid/start cameras,
            // garage cameras, directors and menus retain their native ownership.
            if (!cameras.TryGetValue(__instance, out var state)) return true;
            if (state.Mode == DrivingCameraMode.Original)
            {
                state.Release();
                __state = state.ApplyOriginalFraming(deltaTime);
                return true;
            }
            state.ClearOriginalFraming();
            if (__instance.GetTarget() == null || state.Failed)
            {
                state.Release();
                return true;
            }
            try { state.Step(deltaTime); return false; }
            catch (Exception error)
            {
                state.Failed = true;
                state.Release();
                log?.Invoke("Player " + (state.PlayerIndex + 1) + " camera returned to native positioning: " + error);
                return true;
            }
        }

        private static void WidenOriginalView(PlayerVehicleCamera __instance, Vector3 ___finalTarget)
        {
            if (!cameras.TryGetValue(__instance, out var state) || state.Zoom.Extra <= 0f) return;
            // Native positioning just rebuilt this orbit from its own distance
            // and look-ahead. Never feed the extra distance back into that history.
            var pose = __instance.transform;
            var position = pose.position;
            pose.position = position + (position - ___finalTarget) * state.Zoom.Extra;
        }

        private static void RestoreOriginalPitch(PlayerVehicleCamera __instance, float? __state)
        {
            if (__state.HasValue) __instance.pitchAngle = __state.Value;
        }

        private static void ResetDrivingView(PlayerVehicleCamera __instance)
        {
            if (!cameras.TryGetValue(__instance, out var state)) return;
            state.SnapNext = true;
            state.Zoom = default;
            if (__instance.GetTarget() == null) state.Release();
            else if (state.Mode != DrivingCameraMode.Original && !state.Failed) PositionCamera(__instance, 0, out _);
        }

        private static void ResetAfterRecovery(RacingTeamID racingTeamId)
        {
            if (ViewportManager.Instance == null) return;
            ViewportManager.Viewport viewport;
            if (ViewportManager.Instance.TryFindViewport(racingTeamId, out viewport) && viewport.playerVehicleCamera != null)
                ResetDrivingView(viewport.playerVehicleCamera);
        }

        private sealed class OriginalSteering { internal Quaternion Rotation; }
        private static void UpdateScreenSpaceDirection(ScreenSpaceControl __instance, Transform carTransform, ref Quaternion ___cameraRotation)
        {
            var body = carTransform != null ? carTransform.GetComponent<Rigidbody>() : null;
            if (body != null && targets.TryGetValue(body, out var state) && state.Active && state.Mode != DrivingCameraMode.Original
                && state.Owner != null && state.Owner.gameObject.activeInHierarchy)
            {
                if (!steering.TryGetValue(__instance, out var original))
                {
                    original = new OriginalSteering { Rotation = ___cameraRotation };
                    steering.Add(__instance, original);
                }
                ___cameraRotation = Quaternion.Euler(0, state.Owner.transform.eulerAngles.y, 0);
            }
            else if (steering.TryGetValue(__instance, out var original))
            {
                ___cameraRotation = original.Rotation;
                steering.Remove(__instance);
            }
        }

        private sealed class DrivingView
        {
            private const float PitPitch = 80f;
            private const float PitLiftSeconds = .35f;
            private const float PitLowerSeconds = .50f;
            internal readonly PlayerVehicleCamera Owner;
            internal readonly int PlayerIndex;
            internal DrivingCameraMode Mode => GetPlayerMode(PlayerIndex);
            internal bool Active, SnapNext = true, Failed;
            private Rigidbody target;
            private DrivingCameraMode lastMode;
            private Vector3 anchor, lastPosition, firstPersonMount;
            private float yaw, yawVelocity, speed, fov;
            private float originalNearClip;
            private bool ownsNearClip;
            private readonly RaycastHit[] obstructionHits = new RaycastHit[32];
            private HUDModel pitHud;
            private Rigidbody pitCar;
            private float pitLift;
            internal OriginalCameraZoom Zoom;
            private float referenceSpeed;

            internal DrivingView(PlayerVehicleCamera owner, int playerIndex) { Owner = owner; PlayerIndex = playerIndex; }

            internal void BindPitView(HUDModel hud, Rigidbody playerCar)
            {
                pitHud = hud;
                pitCar = playerCar;
                // The native per-model straight speed is also present on human
                // cars. Use the camera's own 40 m/s lens limit as a fallback.
                var car = playerCar ? playerCar.GetComponent<AutomobilePipeline>() : null;
                referenceSpeed = car && car.aiSettings && car.aiSettings.targetSpeed > 0f
                    ? car.aiSettings.targetSpeed : 40f;
                ClearOriginalFraming();
            }

            internal void ClearOriginalFraming()
            {
                pitLift = 0f;
                Zoom = default;
            }

            internal float? ApplyOriginalFraming(float deltaTime)
            {
                var race = GameStateManager.Instance;
                if (pitHud == null || pitCar == null || Owner.GetTarget() != pitCar || pitHud.IsFinished.Value
                    || race == null || race.IsTransitioning || race.GameState != GameState.Racing)
                {
                    ClearOriginalFraming();
                    return null;
                }

                var pits = PitManager.Instance;
                bool inPitLane = pits != null && pits.IsRacerInPitLane(pitHud.RacingTeamId);
                var velocity = pitCar.velocity;
                velocity.y = 0;
                Zoom.Step(inPitLane ? 0f : velocity.magnitude, referenceSpeed, deltaTime);
                float duration = inPitLane ? PitLiftSeconds : PitLowerSeconds;
                pitLift = Mathf.MoveTowards(pitLift, inPitLane ? 1f : 0f, Mathf.Max(0f, deltaTime) / duration);
                float pitch = Owner.pitchAngle;
                if (pitLift == 0f || pitch >= PitPitch) return null;

                // Let the native orbit raise and tilt around its own look-ahead target.
                Owner.pitchAngle = Mathf.SmoothStep(pitch, PitPitch, pitLift);
                return pitch;
            }

            private static float Blend(float rate, float dt) { return 1 - Mathf.Exp(-rate * dt); }
            internal void Step(float deltaTime)
            {
                var body = Owner.GetTarget();
                if (!ownsNearClip)
                {
                    originalNearClip = Owner.virtualCamera.m_Lens.NearClipPlane;
                    ownsNearClip = true;
                }
                // Native isometric driving uses a 15m near plane. At chase
                // distance that slices through the car and foreground ground.
                Owner.virtualCamera.m_Lens.NearClipPlane = .1f;
                var pose = body.transform;
                var position = pose.position; // interpolated rendering pose, not a physics write
                var mode = Mode;
                float dt = Mathf.Clamp(deltaTime, 0, .1f);
                bool targetChanged = body != target;
                bool snap = !Active || SnapNext || targetChanged || mode != lastMode || deltaTime > .5f
                    || (position - lastPosition).sqrMagnitude > 144;
                if (targetChanged)
                {
                    ForgetTarget();
                    target = body;
                    targets.Remove(body);
                    targets.Add(body, this);
                }
                Vector3 forward = Vector3.ProjectOnPlane(pose.forward, Vector3.up);
                if (forward.sqrMagnitude < .001f) forward = Quaternion.Euler(0, yaw, 0) * Vector3.forward;
                forward.Normalize();
                if (mode == DrivingCameraMode.FirstPerson)
                {
                    if (targetChanged || mode != lastMode) firstPersonMount = FindFirstPersonMount(body);
                    var heading = Quaternion.LookRotation(forward, Vector3.up);
                    Owner.transform.SetPositionAndRotation(position + heading * firstPersonMount, heading);
                    Owner.virtualCamera.m_Lens.FieldOfView = 65f;
                }
                else StepChase(body, position, forward, dt, snap);
                lastPosition = position;
                lastMode = mode;
                Active = true;
                SnapNext = false;
            }

            private static Vector3 FindFirstPersonMount(Rigidbody body)
            {
                // The stock cars have exterior meshes and no common cockpit.
                // Place the forward view just ahead of each car's own body.
                var automobile = body.GetComponent<AutomobilePipeline>();
                float front = automobile != null ? automobile.localSize2d.x : 1.5f;
                float top = .75f;
                var renderers = automobile?.rendererController?.carBodyRenderers;
                if (renderers != null)
                {
                    foreach (var renderer in renderers)
                    {
                        if (renderer == null || !renderer.TryGetComponent<MeshFilter>(out var filter) || filter.sharedMesh == null) continue;
                        var bounds = filter.sharedMesh.bounds;
                        var toBody = body.transform.worldToLocalMatrix * filter.transform.localToWorldMatrix;
                        for (int corner = 0; corner < 8; corner++)
                        {
                            var point = toBody.MultiplyPoint3x4(bounds.center + Vector3.Scale(bounds.extents,
                                new Vector3((corner & 1) == 0 ? -1 : 1, (corner & 2) == 0 ? -1 : 1, (corner & 4) == 0 ? -1 : 1)));
                            front = Mathf.Max(front, point.z);
                            top = Mathf.Max(top, point.y);
                        }
                    }
                }
                return new Vector3(0, top + .15f, front + .2f);
            }

            private void StepChase(Rigidbody body, Vector3 position, Vector3 forward, float dt, bool snap)
            {
                Vector3 velocity = Vector3.ProjectOnPlane(body.velocity, Vector3.up);
                float desiredSpeed = velocity.magnitude;
                // Follow the path as well as the nose: the car can turn/slip
                // within the frame instead of dragging the whole view with it.
                // Fade travel support in at speed; never follow reverse motion.
                float desiredYaw = Mathf.Atan2(forward.x, forward.z) * Mathf.Rad2Deg;
                if (desiredSpeed > 3 && Vector3.Dot(forward, velocity.normalized) > .3f)
                {
                    float velocityYaw = Mathf.Atan2(velocity.x, velocity.z) * Mathf.Rad2Deg;
                    float travelWeight = .6f * Mathf.InverseLerp(3, 12, desiredSpeed);
                    desiredYaw += Mathf.Clamp(Mathf.DeltaAngle(desiredYaw, velocityYaw), -45, 45) * travelWeight;
                }
                if (snap) { yaw = desiredYaw; yawVelocity = 0; speed = desiredSpeed; anchor = position; }
                else if (dt > 0)
                {
                    // A critically damped spring eases both into and out of a
                    // turn. Unlike a tight heading lock it preserves a little
                    // lateral view of the car, without oscillation on exit.
                    yaw = Mathf.SmoothDampAngle(yaw, desiredYaw, ref yawVelocity, .4f, 180, dt);
                    speed = Mathf.Lerp(speed, desiredSpeed, Blend(5, dt));
                    anchor = Vector3.Lerp(anchor, position, Blend(24, dt));
                }
                var heading = Quaternion.Euler(0, yaw, 0) * Vector3.forward;
                float speedFraction = Mathf.Clamp01(speed / 40);
                float distance = Mathf.Lerp(11, 13, speedFraction);
                float height = Mathf.Lerp(4, 5.2f, speedFraction);
                Vector3 desiredPosition = anchor - heading * distance + Vector3.up * height;
                var focus = anchor + Vector3.up * 1.1f;
                desiredPosition = AvoidObstructions(focus, desiredPosition);
                var lookAt = anchor + Vector3.up * .1f;
                // Trim the foreground to frame the car lower while keeping the same upper sightline.
                const float framingTilt = 3.5f;
                var rotation = Quaternion.LookRotation(lookAt - desiredPosition, Vector3.up)
                    * Quaternion.AngleAxis(-framingTilt, Vector3.right);
                Owner.transform.SetPositionAndRotation(desiredPosition, rotation);
                float desiredFov = Mathf.Lerp(46, 47, speedFraction) - 2 * framingTilt;
                fov = snap ? desiredFov : Mathf.Lerp(fov, desiredFov, Blend(5, dt));
                Owner.virtualCamera.m_Lens.FieldOfView = fov;
            }

            private Vector3 AvoidObstructions(Vector3 focus, Vector3 desired)
            {
                var displacement = desired - focus;
                float distance = displacement.magnitude;
                var direction = displacement / distance;
                int count = Physics.SphereCastNonAlloc(focus, .3f, direction, obstructionHits, distance,
                    Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
                // NonAlloc results have no distance order. A full buffer must not
                // silently drop a nearer barrier in a complex scene.
                var hits = count == obstructionHits.Length
                    ? Physics.SphereCastAll(focus, .3f, direction, distance, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore)
                    : obstructionHits;
                if (hits != obstructionHits) count = hits.Length;
                float clear = distance;
                for (int i = 0; i < count; i++)
                {
                    var collider = hits[i].collider;
                    // Cars and movable props must not make the view pump during
                    // side-by-side racing. Penalty/recovery triggers are ignored.
                    if (collider == null || collider.attachedRigidbody != null) continue;
                    clear = Mathf.Min(clear, Mathf.Max(.35f, hits[i].distance - .2f));
                }
                return focus + direction * clear;
            }

            internal void Release()
            {
                bool reset = Active;
                Active = false; SnapNext = true;
                ForgetTarget();
                if (ownsNearClip && Owner != null && Owner.virtualCamera != null)
                    Owner.virtualCamera.m_Lens.NearClipPlane = originalNearClip;
                ownsNearClip = false;
                // No native angle/distance fields were changed. Native reset
                // restores FOV and clears velocity history when switching back.
                if (reset && Owner != null && Owner.GetTarget() != null) Owner.ResetCamera();
            }

            private void ForgetTarget()
            {
                if (target != null && targets.TryGetValue(target, out var state) && state == this)
                    targets.Remove(target);
                target = null;
            }
        }
    }

    // Native menus strip LayoutGroups after their initial layout. Keep the ten
    // video rows in the existing 450px panel, including after that strip and
    // resolution changes. This component is active only while Video is open.
    public sealed class CameraVideoSettingsLayout : MonoBehaviour
    {
        private void LateUpdate() { Arrange(); }
        internal void Arrange()
        {
            var panel = transform as RectTransform;
            if (panel == null) return;
            var layout = GetComponent<VerticalLayoutGroup>();
            if (layout != null) layout.enabled = false;
            int count = 0;
            for (int i = 0; i < transform.childCount; i++)
                if (transform.GetChild(i).gameObject.activeSelf && transform.GetChild(i).GetComponent<FireUIChooser>() != null) count++;
            float height = Mathf.Min(45, panel.rect.height / Mathf.Max(1, count));
            int row = 0;
            for (int i = 0; i < transform.childCount; i++)
            {
                var child = transform.GetChild(i) as RectTransform;
                if (child == null || !child.gameObject.activeSelf || child.GetComponent<FireUIChooser>() == null) continue;
                child.anchorMin = new Vector2(0, 1); child.anchorMax = Vector2.one;
                child.pivot = new Vector2(.5f, 1);
                child.sizeDelta = new Vector2(0, height);
                child.anchoredPosition = new Vector2(0, -row++ * height);
            }
        }
    }
}
