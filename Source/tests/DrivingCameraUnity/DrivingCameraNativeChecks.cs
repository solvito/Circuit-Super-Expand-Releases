#if UNITY_EDITOR || CSE_GAME_CAMERA_CHECKS
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using Cinemachine;
using CircuitSuperExpand.StandaloneRuntime;
using CircuitSuperstars;
using FireUI;
using HarmonyLib;
#if UNITY_EDITOR
using UnityEditor;
#endif
#if CSE_GAME_CAMERA_CHECKS
using CircuitSuperExpand.RuntimeIntegration;
#endif
using UnityEngine;
using UnityEngine.Events;
using Object = UnityEngine.Object;

// Gives the isolated test volume the same component identity used to recognize
// scene-owned custom-circuit camera bounds, without loading track construction.
#if UNITY_EDITOR
namespace CircuitSuperExpand.RuntimeIntegration
{ public sealed class PackageCameraBounds : MonoBehaviour { } }
#endif

public sealed class CameraCheckTransitioner : FireUIChooserTransitioner
{
    public string LastChoice;
    public override void InstantChangeChoice(FireUIChooser c, string value) { LastChoice = value; }
    public override void OnChoiceChanged(FireUIChooser c, string value, int direction) { LastChoice = value; }
    public override void TransitionTo(FireUIChooser c, bool a, bool s) { }
    public override void TransitionIn(FireUIChooser c, Action done) { done?.Invoke(); }
    public override void TransitionOut(FireUIChooser c, Action done) { done?.Invoke(); }
    public override void PreTransitionIn(FireUIChooser c) { }
}

public static class DrivingCameraNativeChecks
{
    private static readonly List<GameObject> objects = new List<GameObject>();
#if CSE_GAME_CAMERA_CHECKS
    private static readonly string profile = Path.Combine(StandalonePlugin.EvidenceDirectory, "cse-camera-regression-" + Guid.NewGuid().ToString("N"));
#else
    private static readonly string profile = Path.Combine(Path.GetFullPath(Path.Combine(Application.dataPath, "..")), "evidence", "cse-camera-regression-" + Guid.NewGuid().ToString("N"));
#endif
    private static readonly string key = Path.Combine(profile, "camera-settings.json");
    private static int checks;
    private static Harmony harmony;
    private static void Check(bool value, string message)
    { if (!value) throw new Exception(message); checks++; }
    private static GameObject Go(string name, bool active = false)
    { var go = new GameObject(name); go.SetActive(active); objects.Add(go); return go; }
    private static object Hook(string name, params object[] args)
    { return AccessTools.Method(typeof(DrivingCameraFeature), name).Invoke(null, args); }

    private static void CheckNameScale()
    {
        var indicator = Go("Name indicator").AddComponent<PlayerNameIndicator>();
        indicator.targetCamera = Go("Indicator camera").AddComponent<Camera>();
        indicator.targetCamera.pixelRect = new Rect(0, 0, 800, 600);
        indicator.onScreenIndicator = Go("Label").AddComponent<RectTransform>();
        // Exercise the shared projection path without a live race or standings.
        indicator.isPodium = true;
        indicator.podiumTransform = Go("Target").transform;
        indicator.onScreenIndicatorCanvasGroup = indicator.onScreenIndicator.gameObject.AddComponent<CanvasGroup>();
        var fields = Traverse.Create(indicator);
        fields.Field("layoutInitialized").SetValue(true);
        fields.Field("alphaCurve").SetValue(AnimationCurve.Linear(0, 1, 1, 0));
        fields.Field("maxScale").SetValue(1f);
        fields.Field("scalingFactor").SetValue(.5f);
        fields.Field("distanceScaleFactor").SetValue(40f);
        var card = Go("Online grid card").AddComponent<ScoreCard>();
        card.AttachesToTransform = true;
        card.targetCamera = indicator.targetCamera;
        card.targetTransform = indicator.podiumTransform;
        var online = Traverse.Create(card);
        online.Field("maxScale").SetValue(1f);
        online.Field("scalingFactor").SetValue(.5f);
        online.Field("distanceScaleFactor").SetValue(40f);
        foreach (float depth in new[] { 20f, 40f, 80f, 200f, -10f, 20f })
        {
            indicator.podiumTransform.position = Vector3.forward * depth;
            online.Method("LateUpdate").GetValue();
            var size = card.transform.localScale;
            Check(Mathf.Approximately(size.x, depth < 0 ? 0 : depth == 20f ? .75f : .5f) && size.x == size.y,
                "Online grid name projection at " + depth + " was " + size);
            fields.Method("LateUpdate").GetValue();
            Check(indicator.onScreenIndicator.gameObject.activeSelf == (depth > 0), "Name visibility at " + depth);
            if (depth < 0) continue;
            Vector3 scale = indicator.onScreenIndicator.localScale;
            Check(Mathf.Approximately(scale.x, depth == 20f ? .75f : .5f) && scale.y == scale.x,
                "Name scale at " + depth + " was " + scale);
        }
    }

    public static void Run()
    {
        harmony = new Harmony("local.cse.driving-camera-native-checks");
        try
        {
            if (File.Exists(key)) File.Delete(key);
            // In the optional standalone test build, replace just the camera
            // feature's production hooks with the same methods under our test
            // owner. The rest of the private platform remains installed.
            var nativeTypes = new[] { typeof(SettingsPanel), typeof(ViewportManager), typeof(PlayerVehicleCamera), typeof(PlayerVehicleCamera), typeof(PlayerVehicleCamera), typeof(ScreenSpaceControl), typeof(CinemachineConfiner), typeof(RespawnManagerClient), typeof(RaceUI), typeof(PlayerNameIndicator), typeof(ScoreCard) };
            var nativeNames = new[] { "OnEnable", "CreateViewport", "PositionCamera", "ResetCamera", "SetTarget", "CalculateInputs", "PostPipelineStageCallback", "UserCode_TargetFinishRespawn", "Update", "LateUpdate", "LateUpdate" };
            for (int i = 0; i < nativeTypes.Length; i++)
                harmony.Unpatch(AccessTools.Method(nativeTypes[i], nativeNames[i]), HarmonyPatchType.All, "local.circuitsuperexpand.standalone");
            DrivingCameraFeature.Install(harmony, profile, Debug.Log);
            CheckNameScale();
            Check(DrivingCameraFeature.GetPlayerMode(0) == DrivingCameraMode.Original, "Missing preference must default to Original.");
            foreach (var pair in new[] { new[] { "CircuitSuperstars.SettingsPanel", "OnEnable" }, new[] { "CircuitSuperstars.ViewportManager", "CreateViewport" },
                new[] { "CircuitSuperstars.PlayerVehicleCamera", "PositionCamera" }, new[] { "CircuitSuperstars.PlayerVehicleCamera", "ResetCamera" },
                new[] { "CircuitSuperstars.PlayerVehicleCamera", "SetTarget" }, new[] { "CircuitSuperstars.ScreenSpaceControl", "CalculateInputs" },
                new[] { "CircuitSuperstars.RaceUI", "Update" } })
            {
                var method = AccessTools.Method(typeof(PlayerVehicleCamera).Assembly.GetType(pair[0], true), pair[1]);
                Check(Harmony.GetPatchInfo(method).Owners.Contains(harmony.Id), "Native patch installed: " + pair[0] + "." + pair[1]);
            }
            OriginalIsNative();
#if CSE_GAME_CAMERA_CHECKS
            NativeVideoPanel();
#endif
            VideoSettings();
            CheckDrivingNames();
#if CSE_GAME_CAMERA_CHECKS
            OriginalPitLaneLift();
            QualifyingCameraHandoff();
#endif
            ChaseMotion();
            NaturalCornering();
            ObstructionsAndConfiners();
            ScreenSpaceDirection();
            NativeViewportLayouts();
            LocalPlayerCameras();
            FailedSaveStillSwitchesCamera();
            DrivingCameraFeature.ChooseMode(1);
            harmony.UnpatchSelf();
            DrivingCameraFeature.Install(harmony, profile, Debug.Log);
            Check(DrivingCameraFeature.GetPlayerMode(0) == DrivingCameraMode.Chase
                && new DrivingCameraPreferenceStore(profile).LoadModes()[0] == DrivingCameraMode.Chase, "Chase choice survives feature reinitialization.");
            Check(DrivingCameraFeature.GetPlayerMode(2) == DrivingCameraMode.Chase
                && DrivingCameraFeature.GetPlayerMode(3) == DrivingCameraMode.FirstPerson, "Other players' choices survive feature reinitialization.");
            DrivingCameraFeature.ChooseMode(0);
#if CSE_GAME_CAMERA_CHECKS
            string resultPath = Path.Combine(StandalonePlugin.EvidenceDirectory, "driving-camera-checks.json");
#else
            string resultPath = Path.Combine(Path.GetFullPath(Path.Combine(Application.dataPath, "..")), "evidence/result.json");
#endif
            File.WriteAllText(resultPath, "{\"status\":\"passed\",\"assertions\":" + checks
                + ",\"nativeHarmonyMethods\":true,\"originalCameraParity\":true,\"videoChooserAndNavigation\":true,\"savedChoice\":true,\"preferenceStorage\":\"profile-json\",\"switchSurvivesSaveFailure\":true,\"steeringRestoration\":true,\"obstructionPhysics\":true,\"individualLocalCameraModes\":true,\"renderedDrivingSession\":false}\n");
            Debug.Log("PASS driving camera: " + checks + " native Harmony, Original parity, Video navigation, four local camera choices, persistence, motion, recovery, obstruction and steering checks.");
            Cleanup(); Finish(0);
        }
        catch (Exception error) { Debug.LogException(error); Cleanup(); Finish(1); }
    }
    private static void Finish(int code)
    {
#if CSE_GAME_CAMERA_CHECKS
        if (code != 0) Application.Quit(code); // success uses the normal boot-probe receipt/exit
#else
        EditorApplication.Exit(code);
#endif
    }
    private static void Cleanup()
    {
        harmony.UnpatchSelf();
        if (File.Exists(key)) File.Delete(key);
        if (Directory.Exists(profile)) Directory.Delete(profile);
        foreach (var go in objects) if (go != null) Object.DestroyImmediate(go);
    }
    private static Rigidbody Car(string name, Vector3 position)
    {
        var go = Go(name); go.transform.position = position;
        var body = go.AddComponent<Rigidbody>(); body.useGravity = false;
        return body;
    }
    private static PlayerVehicleCamera Camera(Rigidbody target, bool register = true, int playerIndex = 0)
    {
        var go = Go("Native driving camera");
        var c = go.AddComponent<PlayerVehicleCamera>();
        var virtualObject = Go("Native virtual camera"); virtualObject.transform.SetParent(go.transform, false);
        c.virtualCamera = virtualObject.AddComponent<CinemachineVirtualCamera>();
        c.virtualCamera.m_Lens.NearClipPlane = 15; // actual native driving prefab, not Cinemachine's default
        c.baseDistance = 25; c.distanceMultiplier = .9f; c.maxDistance = 100;
        c.minFov = 40; c.maxFov = 50; c.pitchAngle = 45; c.yawAngle = 71;
        c.minimumResetDistance = 1000;
        if (register) DrivingCameraFeature.RegisterPlayerCamera(c, playerIndex);
        c.SetTarget(target);
        return c;
    }
    private static void CheckDrivingNames()
    {
        var origin = new Vector3(45, 0, 60);
        var car = Car("Local driver", origin);
        var driver = Camera(car);
        var grid = Camera(car, false);
        var other = Camera(Car("Second driver", origin + Vector3.forward * 50), true, 1);
        other.PositionCamera(0);
        float Opacity(float distance) => DrivingCameraFeature.NameOpacity(driver.virtualCamera, origin + Vector3.forward * distance);
        foreach (var mode in new[] { DrivingCameraMode.FirstPerson, DrivingCameraMode.Chase, DrivingCameraMode.Original })
        {
            DrivingCameraFeature.ChoosePlayerMode(0, mode);
            driver.PositionCamera(0);
            Check(Opacity(5) == 1 && Opacity(18) == 1 && Opacity(34) == 1, mode + " keeps nearby names visible.");
            Check(Mathf.Approximately(Opacity(37), .5f), mode + " fades names halfway at 37 metres.");
            Check(Opacity(40) == 0 && Opacity(250) == 0, mode + " hides distant names.");
            Check(DrivingCameraFeature.NameOpacity(driver.virtualCamera, origin + new Vector3(30, 0, 30)) == 0,
                mode + " includes lateral separation around corners.");
            Check(DrivingCameraFeature.NameOpacity(other.virtualCamera, origin + Vector3.forward * 55) == 1 &&
                DrivingCameraFeature.NameOpacity(other.virtualCamera, origin) == 0,
                "Each local view measures from its own car.");
        }
        Check(DrivingCameraFeature.NameOpacity(grid.virtualCamera, origin + Vector3.forward * 250) == 1,
            "Grid overview retains distant names.");
        Debug.Log("PASS player name scale and visibility in all three driving views.");
    }

    private static void OriginalIsNative()
    {
        var body = Car("Human car", new Vector3(40, 0, 25));
        var native = Camera(body, false); var registered = Camera(body);
        for (int i = 0; i < 120; i++)
        {
            body.transform.position += new Vector3(.03f, 0, .2f);
            body.velocity = new Vector3(3, 0, 20);
            native.PositionCamera(1f / 60); registered.PositionCamera(1f / 60);
            Check(Vector3.Distance(native.transform.position, registered.transform.position) < .00001f, "Original position equals untouched native camera, frame " + i);
            Check(native.transform.rotation.Equals(registered.transform.rotation), "Original rotation parity.");
            Check(native.virtualCamera.m_Lens.FieldOfView == registered.virtualCamera.m_Lens.FieldOfView, "Original lens parity.");
            Check(registered.virtualCamera.m_Lens.NearClipPlane == 15, "Original retains its native clipping plane.");
        }
        Check(!File.Exists(key), "Opening/using Original does not rewrite absent preference.");
    }
#if CSE_GAME_CAMERA_CHECKS
    private static void QualifyingCameraHandoff()
    {
        const int layer = 31;
        var screen = Go("Qualifying viewport");
        screen.layer = layer;
        var output = screen.AddComponent<UnityEngine.Camera>();
        output.cullingMask = 1 << layer;
        output.aspect = 4f / 3f;
        var brain = screen.AddComponent<CinemachineBrain>();
        brain.m_UpdateMethod = CinemachineBrain.UpdateMethod.ManualUpdate;
        brain.m_DefaultBlend = new CinemachineBlendDefinition(CinemachineBlendDefinition.Style.Cut, 0f);
        screen.SetActive(true);

        var grid = Go("Starting grid view");
        grid.layer = layer;
        // Match BuildGridOverview. A camera on the rig itself would make
        // the course shot a nested virtual camera instead of a separate shot.
        var dolly = Go("Grid overview dolly");
        dolly.transform.SetParent(grid.transform, false);
        dolly.SetActive(true);
        var shot = Go("Grid overview camera");
        shot.transform.SetParent(dolly.transform, false);
        shot.layer = layer;
        shot.SetActive(true);
        var gridCamera = shot.AddComponent<CinemachineVirtualCamera>();
        gridCamera.Priority = 100;
        var rig = grid.AddComponent<GridCameraRig>();
        rig.cart = dolly.AddComponent<CinemachineDollyCart>();
        var overview = grid.AddComponent<PackageGridOverviewLifetime>();
        var line = new[] { Vector3.zero, new Vector3(100,0,0),
            new Vector3(0,0,100 * Mathf.Sqrt(3f)), new Vector3(-100,0,0) };
        var cumulative = new[] { 0f, 100f, 300f, 500f, 600f };
        void Invoke(string name, params object[] parameters) => AccessTools.DeclaredMethod(typeof(PackageGridOverviewLifetime), name).Invoke(overview, parameters);
        Invoke("Configure", rig, gridCamera, line, cumulative, 10f, 71f);
        grid.SetActive(true);
        brain.ManualUpdate();
        Check(ReferenceEquals(brain.ActiveVirtualCamera, gridCamera), "The authored grid view is initially live.");

        var slots = new Vector3[24];
        var headings = new float[24];
        gridCamera.m_Lens.FieldOfView = 42f;
        foreach (float yaw in new[] { 0f, -85f, 90f })
        {
            for (int i=0; i<slots.Length; i++)
            {
                headings[i] = yaw;
                slots[i] = Quaternion.Euler(0,yaw,0) * new Vector3(i%2==0 ? -2.1f : 2.1f, .5f, -7f - 6.5f*(i/2) - 2*(i%2));
            }
            Invoke("SetGrid", slots, headings);
            foreach (int count in new[] { 1, 2, 5, 6, 12, 24 })
            {
                Invoke("StartGrid", count);
                var start = gridCamera.transform.position;
                for (int i=0; i<count; i++)
                {
                    float t = count <= 2 ? .5f : 1f - (float)(i/2) / ((count-1)/2);
                    Invoke("PositionGrid", .09f + .75f*t);
                    gridCamera.UpdateCameraState(Vector3.up, -1f);
                    brain.ManualUpdate();
                    var pos = output.WorldToViewportPoint(slots[i]);
                    Check(pos.z > 0 && pos.x > .1f && pos.x < .9f && pos.y > .1f && pos.y < .9f,
                        "Flyover missed car " + i + "/" + count + " at " + yaw + ": " + pos);
                }
                Invoke("PositionGrid", .84f);
                Check(Mathf.Abs(Vector3.Distance(start,gridCamera.transform.position) - (4f+6.5f*((count-1)/2))) < .01f,
                    "Flyover covers only the occupied rows");
            }
        }
        var ordinaryRace = new object[] { false, 5d, rig };
        Invoke("BeginWelcome", ordinaryRace);
        Check(ReferenceEquals(ordinaryRace[2], rig) && gridCamera.enabled &&
            grid.GetComponentsInChildren<CinemachineVirtualCamera>(true).Length == 1,
            "A race without a stadium keeps its original grid view.");

        Invoke("BeginCoursePan", 5d);
        var course = grid.transform.Find("Qualifying circuit overview").GetComponent<CinemachineVirtualCamera>();
        brain.ManualUpdate();
        var firstAngle = course.transform.rotation;
        Check(!gridCamera.enabled && ReferenceEquals(brain.ActiveVirtualCamera, course), "The qualifying intro uses the scenic camera.");
        foreach (float progress in new[] { 0f, .32f, .34f, .5f, .66f, .67f, 1f })
        {
            Invoke("PositionCourseCamera", progress);
            // All seven samples run in a single Unity frame. Force a fresh pose
            // so Cinemachine's frame cache cannot reuse the preceding bend.
            course.UpdateCameraState(Vector3.up, -1f);
            brain.ManualUpdate();
            var focus = output.transform.position + output.transform.forward * 36f;
            var expected = progress < 1f/3f ? line[1] : progress < 2f/3f ? line[2] : line[3];
            Check(Vector3.Distance(focus, expected) < .1f, "Each shot stays close to a bend in its third of the lap.");
            var point = output.WorldToViewportPoint(expected);
            Check(point.z > 0 && Mathf.Abs(point.x - .5f) < .3f && Mathf.Abs(point.y - .5f) < .3f,
                "The selected bend stays in the central area of the view.");
            Check(output.transform.forward.y < -.7f, "The qualifying shot looks down away from the horizon.");
        }
        Check(Quaternion.Angle(firstAngle, course.transform.rotation) > 60f, "The intro pans between distinct views.");

        var car = Car("Player at the qualifying start", new Vector3(300f, 8f, 460f));
        car.gameObject.SetActive(true);
        var driver = Camera(car, false);
        driver.virtualCamera.Priority = 10;
        driver.virtualCamera.gameObject.layer = layer;
        driver.gameObject.SetActive(true);
        driver.virtualCamera.gameObject.SetActive(true);
        Invoke("Finish");
        brain.ManualUpdate();
        var center = output.WorldToViewportPoint(car.transform.position);
        Check(!grid.activeSelf && !course.gameObject.activeSelf && ReferenceEquals(brain.ActiveVirtualCamera, driver.virtualCamera)
            && center.z > 0f && Mathf.Abs(center.x - .5f) < .001f && Mathf.Abs(center.y - .5f) < .001f,
            "The camera handoff leaves the native driving view centered on the car before the countdown.");

        grid.SetActive(true);
        Invoke("Finish");
        brain.ManualUpdate();
        Check(!grid.activeSelf && ReferenceEquals(brain.ActiveVirtualCamera, driver.virtualCamera),
            "The handoff also releases the grid if no intro pan ran.");
    }

    private static void OriginalPitLaneLift()
    {
        var game = GameStateManager.Instance;
        var gameState = AccessTools.PropertySetter(typeof(GameStateManager), nameof(GameStateManager.GameState));
        var pitInstance = AccessTools.PropertySetter(typeof(PitManager), nameof(PitManager.Instance));
        var previousState = game.GameState;
        var previousPits = PitManager.Instance;
        var pits = Go("Native pit lane counter fixture").AddComponent<PitManager>();
        var counters = (IDictionary<RacingTeamID, int>)AccessTools.Field(typeof(PitManager), "pitLaneAreaCounterByRacingTeamID").GetValue(pits);
        var body = Car("Pitting driver", Vector3.zero);
        var otherBody = Car("Driver on track", Vector3.zero);
        var camera = Camera(body, false);
        var otherCamera = Camera(otherBody, false);
        var replay = Camera(body, false);
        var team = RacingTeamID.MakeUnique();
        DrivingCameraFeature.RegisterPlayerCamera(camera, 0, new HUDModel(team), body);
        DrivingCameraFeature.RegisterPlayerCamera(otherCamera, 1, new HUDModel(RacingTeamID.MakeUnique()), otherBody);
        const float frame = 1f / 60f;
        void StepCameras()
        {
            camera.PositionCamera(frame);
            replay.PositionCamera(frame);
        }
        try
        {
            gameState.Invoke(game, new object[] { GameState.Racing });
            pitInstance.Invoke(null, new object[] { pits });
            StepCameras();
            var baseline = camera.transform.position;
            var facing = camera.transform.rotation;
            counters[team] = 1;
            StepCameras();
            Check(camera.transform.position.y > baseline.y && camera.transform.eulerAngles.x < 80f,
                "Original starts to lift smoothly on native pit entry.");
            for (int i = 0; i < 30; i++) StepCameras();
            Check(camera.transform.position.y > baseline.y + 6f && Mathf.Abs(camera.transform.eulerAngles.x - 80f) < .01f,
                "Original reaches a higher, steeper angle and stays there while the car is in the lane.");
            Check(Mathf.Abs(Mathf.DeltaAngle(camera.transform.eulerAngles.y, 71f)) < .01f && camera.pitchAngle == 45f
                && camera.virtualCamera.m_Lens.NearClipPlane == 15f, "The pit lift preserves native heading, base pitch and lens.");
            camera.PositionCamera(0);
            var raisedPosition = camera.transform.position;
            camera.pitchAngle = 80f;
            camera.PositionCamera(0);
            Check(Vector3.Distance(camera.transform.position, raisedPosition) < .001f,
                "The raised camera matches native framing at the same pitch.");
            camera.pitchAngle = 45f;
            otherCamera.PositionCamera(frame);
            Check(otherCamera.transform.rotation.Equals(facing) && replay.transform.rotation.Equals(facing),
                "An entering driver cannot lift another viewport or a replay camera.");

            counters[team] = 0;
            StepCameras();
            Check(camera.transform.eulerAngles.x > 45f && camera.transform.eulerAngles.x < 80f,
                "Original starts lowering on pit exit.");
            for (int i = 0; i < 31; i++) StepCameras();
            Check(camera.transform.rotation.Equals(replay.transform.rotation)
                && Vector3.Distance(camera.transform.position, replay.transform.position) < .001f,
                "Pit exit restores the native view with the same follow history.");

            // Compare two native cameras on the same body. Only the local
            // driving viewport receives the additional high-speed framing.
            body.velocity = Vector3.forward * 40f;
            for (int i = 0; i < 120; i++) StepCameras();
            var focus = (Vector3)AccessTools.Field(typeof(PlayerVehicleCamera), "finalTarget").GetValue(replay);
            var expected = focus + (replay.transform.position - focus) * 1.2f;
            Check(Vector3.Distance(camera.transform.position, expected) < .001f,
                "Top speed adds exactly 20% to the native orbit without compounding.");
            Check(camera.transform.rotation.Equals(replay.transform.rotation)
                && camera.virtualCamera.m_Lens.FieldOfView == replay.virtualCamera.m_Lens.FieldOfView,
                "Speed zoom leaves the native lens and angle alone.");
            body.velocity = Vector3.zero;
            StepCameras();
            Check(Vector3.Distance(camera.transform.position, replay.transform.position) > 1f,
                "Braking retains a wider view during turn-in.");
            for (int i = 0; i < 300; i++) StepCameras();
            Check(Vector3.Distance(camera.transform.position, replay.transform.position) < .001f,
                "Returning to low speed restores native distance.");

            counters[team] = 1;
            DrivingCameraFeature.ChooseMode(1);
            camera.PositionCamera(frame);
            Check(camera.virtualCamera.m_Lens.NearClipPlane == .1f && camera.transform.eulerAngles.x < 40f,
                "Chase positioning remains in control while the driver is in the pits.");
            DrivingCameraFeature.ChooseMode(2);
            camera.PositionCamera(frame);
            Check(camera.transform.eulerAngles.x < 1f, "First Person stays level while the driver is in the pits.");
            DrivingCameraFeature.ChooseMode(0);
            for (int i = 0; i < 30; i++) camera.PositionCamera(frame);
            camera.SetTarget(otherBody);
            camera.PositionCamera(frame);
            Check(camera.transform.rotation.Equals(facing), "Retargeting clears the previous driver's pit lift.");
        }
        finally
        {
            DrivingCameraFeature.ChooseMode(0);
            pitInstance.Invoke(null, new object[] { previousPits });
            gameState.Invoke(game, new object[] { previousState });
        }
    }
#endif
    private static void VideoSettings()
    {
        var root = Go("SettingsPanel"); root.AddComponent<RectTransform>();
        var panel = root.AddComponent<SettingsPanel>();
        panel.enabled = false;
        var video = Go("VideoSettings"); video.transform.SetParent(root.transform, false);
        var rect = video.AddComponent<RectTransform>(); rect.sizeDelta = new Vector2(850, 450);
        var selector = video.AddComponent<FireUISelector>(); selector.navigationSelectElementEvent = new UnityEvent();
        for (int i = 0; i < 9; i++)
        {
            var row = Go("Video chooser " + i, true); row.transform.SetParent(video.transform, false);
            row.AddComponent<RectTransform>().sizeDelta = new Vector2(850, 50);
            row.AddComponent<CameraCheckTransitioner>();
            var binder = row.AddComponent<TextBinder>(); binder.SetText(i == 2 ? "Fullscreen" : "Setting " + i);
            var chooser = row.AddComponent<FireUIChooser>(); chooser.labelDisplay = binder;
            chooser.choiceChangedEvent = new UnityEvent(); chooser.choiceLimitedEvent = new UnityEvent();
            if (i == 2) panel.fullscreenChooser = chooser;
        }
        Hook("BindVideoSetting", panel); Hook("BindVideoSetting", panel);
        Check(video.transform.childCount == 10, "Video setting is inserted once, including repeated opening.");
        var cameraRow = video.transform.Find("CSE Camera Chooser");
        var cameraChooser = cameraRow.GetComponent<FireUIChooser>();
        Check(cameraRow.GetSiblingIndex() == 3 && cameraChooser.labelDisplay.Text == "Camera", "Camera row follows Fullscreen with its own caption.");
        Check(cameraChooser.NumChoices == 3 && cameraChooser.ChoiceIndex == 0, "Video chooser offers three modes and starts at Original.");
        Check(!File.Exists(key), "Binding the Video chooser does not write a preference.");
        cameraChooser.OverrideChoice(1);
        Check(DrivingCameraFeature.GetPlayerMode(0) == DrivingCameraMode.Chase
            && new DrivingCameraPreferenceStore(profile).LoadModes()[0] == DrivingCameraMode.Chase, "Native chooser selects and saves Chase.");
        FireUIStackOperation op;
        cameraChooser.TryConsumeInput(new InputEvent { type = InputEventType.PrimaryHorizontal, subtype = InputEventSubtype.Begin, inputValue = -1 }, out op);
        Check(DrivingCameraFeature.GetPlayerMode(0) == DrivingCameraMode.Original
            && new DrivingCameraPreferenceStore(profile).LoadModes()[0] == DrivingCameraMode.Original, "Native left input restores and saves Original.");
        cameraChooser.OverrideChoice(2);
        Check(DrivingCameraFeature.GetPlayerMode(0) == DrivingCameraMode.FirstPerson
            && new DrivingCameraPreferenceStore(profile).LoadModes()[0] == DrivingCameraMode.FirstPerson, "Video chooser selects and saves First Person for player one.");
        cameraChooser.OverrideChoice(0);
        root.SetActive(true); video.SetActive(true);
        // Avoid invoking SettingsPanel.OnEnable and unrelated native app settings.
        // Its postfix hook and native patch ownership were checked above.
        video.GetComponent<CameraVideoSettingsLayout>().Arrange();
        var lookup = new FireUINeighbourLookup(); lookup.BuildNeighbourLookup(video.transform);
        Check(lookup.Count == 10, "Native keyboard/controller neighbour lookup contains Camera plus all nine existing settings.");
        FireUINeighbourLookup.ElementWithNeighbours neighbours;
        Check(lookup.TryFindElementWithNeighbours(cameraChooser, out neighbours) && neighbours.up != null && neighbours.down != null, "Camera is reachable between neighbouring Video rows.");
        for (int i = 0; i < 10; i++)
        {
            var row = (RectTransform)video.transform.GetChild(i);
            Check(row.rect.height >= 44 && -row.anchoredPosition.y + row.rect.height <= rect.rect.height + .01f, "Every video row fits the existing panel.");
        }
        Check(panel.fullscreenChooser.labelDisplay.Text == "Fullscreen", "Existing Fullscreen caption and binding remain separate.");
        root.SetActive(false);
    }
#if CSE_GAME_CAMERA_CHECKS
    internal static void SteeringMenu()
    {
        var owner = new Harmony("local.cse.steering-checks");
        SteeringFeature.Install(owner, profile, Debug.Log);
        SettingsPanel panel = null;
        foreach (var candidate in Resources.FindObjectsOfTypeAll<SettingsPanel>())
            if (candidate.gameObject.scene.IsValid() && candidate.player1ScreenSpaceChooser != null)
            { panel = candidate; break; }
        Check(panel != null, "The native controller panel is present.");
        var player = ControllerAssignments.RewiredPlayers[0];
        int arrows = 0;
        foreach (var map in player.controllers.maps.ElementMapsWithAction(Rewired.ControllerType.Keyboard, "Steer", false))
        {
            Check(!SteeringFeature.FreeKey(map.controllerMap, map.keyCode), "A bound key cannot become an alias.");
            if (map.keyCode == KeyCode.LeftArrow && SteeringFeature.FreeKey(map.controllerMap, KeyCode.A)) arrows++;
            if (map.keyCode == KeyCode.RightArrow && SteeringFeature.FreeKey(map.controllerMap, KeyCode.D)) arrows++;
        }
        Check(arrows == 2, "The default arrow mappings also allow A/D steering.");
        var parent = panel.player1ScreenSpaceChooser.transform.parent;
        int previous = parent.childCount;
        void Reopen() => AccessTools.Method(typeof(SettingsPanel), "BindControllerExtras").Invoke(panel, new object[] { GeneralLoc.Instance });
        Reopen();
        FireUIButton category = null;
        foreach (var button in panel.categoryButtons)
            if (button != null && button.name == "ControllerExtrasButton") category = button;
        Check(category != null && category.labelDisplayBinder.Text == SteeringFeature.Category, "Controller category has its new label.");
        var mode = parent.GetChild(0).GetComponent<FireUIChooser>();
        var keys = parent.GetChild(1).GetComponent<FireUIChooser>();
        Check(mode.labelDisplay.Text == "Steering" && keys.labelDisplay.Text == "Keyboard Response", "Steering labels in native controller panel.");
        Check(mode.NumChoices == 2 && mode.ChoiceIndex == 1 && keys.NumChoices == 3 && keys.ChoiceIndex == 1, "Progressive Sport defaults.");
        Check(!File.Exists(Path.Combine(profile, "steering-settings.json")), "Opening settings must not create preferences.");
        var original = CarSpaceControl.CalculateInputsImpl(player, null);
        var controls = new CarSpaceControl();
        Check(Harmony.GetPatchInfo(AccessTools.Method(typeof(CarSpaceControl), "CalculateInputs")).Owners.Contains(owner.Id), "Local driving hook installed.");
        keys.OverrideChoice(2);
        mode.OverrideChoice(0);
        Check(!SteeringFeature.Settings.Progressive && !keys.IsAvailableSelf && SteeringFeature.Settings.Response == KeyboardResponse.Smooth, "Original disables keyboard presets.");
        Check(controls.CalculateInputs(player, null).Equals(original), "Original passes the full native input through.");
        var saved = new SteeringSettings(profile);
        saved.Load();
        Check(!saved.Progressive && saved.Response == KeyboardResponse.Smooth, "Both choices saved.");
        Reopen();
        Check(parent.childCount == previous + 2 && mode.ChoiceIndex == 0 && keys.ChoiceIndex == 2, "Reopening retains choices without duplicates.");
        mode.OverrideChoice(1);
        keys.OverrideChoice(0);
        Check(keys.IsAvailableSelf && SteeringFeature.Settings.Progressive && SteeringFeature.Settings.Response == KeyboardResponse.Aggressive, "Progressive re-enables keyboard settings.");
        Check(parent.GetComponent<FireUISelector>() != null && mode.GetComponent<TUIChooserTweenController>() != null, "Native navigation and transitioner retained.");
        Check(controls.CalculateInputs(player, null).throttle.data == original.throttle.data, "Progressive keeps native throttle.");
        File.WriteAllText(Path.Combine(StandalonePlugin.EvidenceDirectory, "steering-checks.txt"), "passed");
    }

    private static void NativeVideoPanel()
    {
        SettingsPanel panel = null;
        foreach (var candidate in Resources.FindObjectsOfTypeAll<SettingsPanel>())
            if (candidate.gameObject.scene.IsValid() && candidate.fullscreenChooser != null)
            { panel = candidate; break; }
        Check(panel != null, "The shipped main menu's actual Video settings panel is loaded.");
        var parent = panel.fullscreenChooser.transform.parent;
        Hook("BindVideoSetting", panel); Hook("BindVideoSetting", panel);
        var row = parent.Find("CSE Camera Chooser");
        Check(row != null && parent.gameObject.name == "VideoSettings", "Camera chooser belongs to the shipped Video settings category.");
        var chooser = row.GetComponent<FireUIChooser>();
        Check(chooser.GetComponent<TUIChooserTweenController>() != null && chooser.labelDisplay.Text == "Camera",
            "Shipped chooser styling is retained and Fullscreen localization does not overwrite Camera.");
        chooser.OverrideChoice(1);
        Check(DrivingCameraFeature.GetPlayerMode(0) == DrivingCameraMode.Chase && chooser.ChoiceIndex == 1 && chooser.labelDisplay.Text == "Camera",
            "The actual native Video chooser selects Chase through its own transitioner.");
        Hook("BindVideoSetting", panel);
        Check(chooser.ChoiceIndex == 1 && DrivingCameraFeature.GetPlayerMode(0) == DrivingCameraMode.Chase, "Reopening the actual Video menu retains Chase.");
        chooser.OverrideChoice(0);
        Check(DrivingCameraFeature.GetPlayerMode(0) == DrivingCameraMode.Original && chooser.ChoiceIndex == 0, "The actual native Video chooser returns to Original.");
        File.Delete(key);
    }
#endif
    private static void ChaseMotion()
    {
        DrivingCameraFeature.ChooseMode(1);
        var car = Car("Chase human", Vector3.zero);
        var camera = Camera(car);
        camera.PositionCamera(1f / 165);
        foreach (float speed in new[] { 0f, 40f })
        {
            car.velocity = Vector3.forward * speed;
            camera.ResetCamera();
            var position = camera.transform.position;
            Check(position.z >= -13.01f && position.z <= -10.99f && position.y >= 3.99f && position.y <= 5.21f,
                "Chase stays low and behind the car at " + speed + " m/s.");
            float pitch = camera.transform.eulerAngles.x;
            Check(pitch > 15.5f && pitch < 18.5f, "Chase stays aimed down toward the car at " + speed + " m/s.");
            float halfFov = camera.virtualCamera.m_Lens.FieldOfView * .5f;
            Check(halfFov >= 19.5f && halfFov <= 20f, "Chase retains a 39Ã¢â‚¬â€œ40-degree vertical field of view.");
            var carCenter = camera.transform.InverseTransformPoint(car.transform.position + Vector3.up * .6f);
            float viewportY = .5f + carCenter.y / (2 * carCenter.z * Mathf.Tan(halfFov * Mathf.Deg2Rad));
            Check(viewportY > .45f && viewportY < .495f, "Chase frames the car slightly below center at " + speed + " m/s.");
        }
        car.velocity = Vector3.zero;
        camera.ResetCamera();
        Check(camera.virtualCamera.m_Lens.NearClipPlane == .1f, "Chase replaces the native 15m near plane so the car and foreground remain visible.");
        Check(camera.baseDistance == 25 && camera.pitchAngle == 45 && camera.yawAngle == 71, "Chase does not edit native camera settings.");
        car.transform.rotation = Quaternion.Euler(0, 90, 0); camera.PositionCamera(1f / 165);
        Check(camera.transform.eulerAngles.y < 5, "Corner entry rotation is damped rather than snapped.");
        for (int i = 0; i < 330; i++) camera.PositionCamera(1f / 165);
        Check(Mathf.Abs(Mathf.DeltaAngle(camera.transform.eulerAngles.y, 90)) < .1f, "Camera settles behind the new heading.");
        car.velocity = -car.transform.forward * 20;
        for (int i = 0; i < 60; i++) camera.PositionCamera(1f / 60);
        Check(Mathf.Abs(Mathf.DeltaAngle(camera.transform.eulerAngles.y, 90)) < .1f, "Reversing does not flip the view.");
        car.transform.position = new Vector3(180, 0, 80); camera.PositionCamera(1f / 60);
        Check(Vector3.Distance(camera.transform.position, car.transform.position) < 20, "Checkpoint teleport resets follow history immediately.");
        car.transform.rotation = Quaternion.Euler(0, 180, 35); camera.ResetCamera();
        Check(Mathf.Abs(Mathf.DeltaAngle(camera.transform.eulerAngles.y, 180)) < .1f, "Native reset immediately repositions Chase.");
        Check(Mathf.Abs(Mathf.DeltaAngle(camera.transform.eulerAngles.z, 0)) < .1f, "Body roll does not roll the horizon.");
        var other = Car("Replacement target", new Vector3(-100, 0, 70));
        other.transform.rotation = Quaternion.Euler(0, 270, 0); camera.SetTarget(other);
        Check(Vector3.Distance(camera.transform.position, other.transform.position) < 20 && Mathf.Abs(Mathf.DeltaAngle(camera.transform.eulerAngles.y, 270)) < .1f, "Native target changes reset position and heading.");
        float min = float.MaxValue, max = float.MinValue;
        foreach (int fps in new[] { 30, 60, 165 })
        {
            other.transform.rotation = Quaternion.identity; other.velocity = Vector3.zero; camera.ResetCamera();
            other.transform.rotation = Quaternion.Euler(0, 90, 0);
            for (int i = 0; i < fps; i++) camera.PositionCamera(1f / fps);
            float yaw = camera.transform.eulerAngles.y; min = Mathf.Min(min, yaw); max = Mathf.Max(max, yaw);
        }
        Check(max - min < .5f, "Follow response remains consistent at 30/60/165 FPS.");
        var grid = Camera(other, false); grid.PositionCamera(1f / 60);
        Check(Mathf.Abs(Mathf.DeltaAngle(grid.transform.eulerAngles.y, 71)) < .1f, "Unregistered grid/cinematic camera stays native even with Chase selected.");
        DrivingCameraFeature.ChooseMode(0); camera.PositionCamera(1f / 60);
        Check(Mathf.Abs(Mathf.DeltaAngle(camera.transform.eulerAngles.y, 71)) < .1f && camera.virtualCamera.m_Lens.FieldOfView <= 50, "Switching back restores original angle and native lens.");
        Check(camera.virtualCamera.m_Lens.NearClipPlane == 15, "Returning to Original restores the exact native clipping plane.");
        camera.SetTarget(null); camera.PositionCamera(1f / 60);
        Check(!camera.gameObject.activeSelf, "Native missing-target handling remains available.");
    }
    private static void NaturalCornering()
    {
        DrivingCameraFeature.ChooseMode(1);
        var car = Car("Cornering camera car", new Vector3(5000, 0, 0));
        var camera = Camera(car);
        float minLag = float.MaxValue, maxLag = float.MinValue;
        foreach (int fps in new[] { 30, 60, 165 })
        {
            car.transform.position = new Vector3(5000, 0, 0);
            car.transform.rotation = Quaternion.identity; car.velocity = Vector3.forward * 20;
            camera.ResetCamera();
            for (int i = 1; i <= fps; i++)
            {
                car.transform.rotation = Quaternion.Euler(0, 60f * i / fps, 0);
                car.velocity = car.transform.forward * 20;
                car.transform.position += car.velocity / fps;
                camera.PositionCamera(1f / fps);
            }
            float lag = Mathf.DeltaAngle(camera.transform.eulerAngles.y, 60);
            minLag = Mathf.Min(minLag, lag); maxLag = Mathf.Max(maxLag, lag);
            Check(lag > 15 && lag < 30, "Sustained turn leaves a gentle trailing view rather than locking to the nose at " + fps + " FPS.");
            Check(camera.transform.position.y > 4 && camera.transform.position.y < 5,
                "Chase stays low through a moving turn.");
            float previousYaw = camera.transform.eulerAngles.y;
            for (int i = 0; i < fps * 3; i++)
            {
                car.transform.position += car.velocity / fps;
                camera.PositionCamera(1f / fps);
                float currentYaw = camera.transform.eulerAngles.y;
                Check(Mathf.DeltaAngle(previousYaw, currentYaw) >= -.01f && currentYaw <= 60.01f,
                    "Corner exit settles without oscillating or overshooting.");
                previousYaw = currentYaw;
            }
            Check(Mathf.Abs(Mathf.DeltaAngle(previousYaw, 60)) < .1f, "Camera recentres after a turn.");
        }
        Check(maxLag - minLag < 1, "Moving-corner lag stays consistent across supported frame rates.");
        car.transform.rotation = Quaternion.Euler(0, 30, 0);
        car.velocity = Vector3.forward * 20; camera.ResetCamera();
        Check(Mathf.Abs(Mathf.DeltaAngle(camera.transform.eulerAngles.y, 12)) < .1f,
            "At speed the view favours the direction of travel during a slide.");
        car.velocity = -car.transform.forward * 20; camera.ResetCamera();
        Check(Mathf.Abs(Mathf.DeltaAngle(camera.transform.eulerAngles.y, 30)) < .1f,
            "Reverse travel never drags the view around to the front.");
        car.velocity = Vector3.forward; camera.ResetCamera();
        Check(Mathf.Abs(Mathf.DeltaAngle(camera.transform.eulerAngles.y, 30)) < .1f,
            "Slow manoeuvres retain a predictable heading without velocity jitter.");
        car.transform.rotation = Quaternion.Euler(0, 350, 0); car.velocity = Vector3.zero; camera.ResetCamera();
        car.transform.rotation = Quaternion.Euler(0, 10, 0);
        for (int i = 0; i < 120; i++) camera.PositionCamera(1f / 60);
        Check(Mathf.Abs(Mathf.DeltaAngle(camera.transform.eulerAngles.y, 10)) < .1f,
            "Spring takes the short route across the heading wrap.");
        camera.ResetCamera();
        Check(Mathf.Abs(Mathf.DeltaAngle(camera.transform.eulerAngles.y, 10)) < .1f,
            "Recovery clears turn momentum immediately.");
        DrivingCameraFeature.ChooseMode(0); camera.PositionCamera(1f / 60);
    }
    private static void ObstructionsAndConfiners()
    {
        DrivingCameraFeature.ChooseMode(1);
        var body = Car("Obstruction car", new Vector3(1000, 0, 0));
        var camera = Camera(body);
        var volume = Go("Authored camera bounds", true); volume.transform.position = body.transform.position;
        volume.AddComponent<CircuitSuperExpand.RuntimeIntegration.PackageCameraBounds>();
        var box = volume.AddComponent<BoxCollider>(); box.isTrigger = true; box.size = new Vector3(200, 100, 200);
        var confiner = camera.virtualCamera.gameObject.AddComponent<CinemachineConfiner>(); confiner.m_BoundingVolume = box;
        camera.PositionCamera(1f / 60);
        DrivingCameraFeature.ChooseMode(0); camera.PositionCamera(1f / 60);
        DrivingCameraFeature.ChooseMode(1); camera.PositionCamera(1f / 60);
        var unobstructed = camera.transform.position;
        Check(!(bool)Hook("ConfineCamera", confiner, camera.virtualCamera, CinemachineCore.Stage.Body)
            && confiner.enabled, "Authored isometric bound is bypassed immediately without changing enabled state.");
        var wall = Go("Static obstruction", true); wall.transform.position = body.transform.position + new Vector3(0, 4, -5);
        wall.AddComponent<BoxCollider>().size = new Vector3(10, 8, .3f); Physics.SyncTransforms();
        camera.PositionCamera(1f / 60);
        Check(camera.transform.position.z > -4.6f && camera.transform.position.z < -1, "Sphere cast keeps the camera in front of a static barrier.");
        wall.SetActive(false);
        var moving = Go("Racing traffic", true); moving.transform.position = body.transform.position + new Vector3(0, 3, -3);
        moving.AddComponent<BoxCollider>().size = new Vector3(10, 5, 1); moving.AddComponent<Rigidbody>().isKinematic = true;
        Physics.SyncTransforms(); camera.PositionCamera(1f / 60);
        Check(Vector3.Distance(camera.transform.position, unobstructed) < .01f, "Nearby moving cars do not shorten the chase view.");
        moving.GetComponent<BoxCollider>().isTrigger = true; Physics.SyncTransforms(); camera.PositionCamera(1f / 60);
        Check(Vector3.Distance(camera.transform.position, unobstructed) < .01f, "Penalty/recovery triggers do not obstruct the camera.");
        DrivingCameraFeature.ChooseMode(0); camera.PositionCamera(1f / 60);
        Check((bool)Hook("ConfineCamera", confiner, camera.virtualCamera, CinemachineCore.Stage.Body)
            && confiner.enabled, "Switching back restores native authored confinement without changing its enabled state.");
        moving.SetActive(false); volume.SetActive(false);
    }
    private static void ScreenSpaceDirection()
    {
        DrivingCameraFeature.ChooseMode(1);
        var body = Car("Screen-space player", new Vector3(2000, 0, 0)); body.transform.rotation = Quaternion.Euler(0, 110, 0);
        var camera = Camera(body); camera.PositionCamera(1f / 60);
        camera.gameObject.SetActive(true);
        var control = (ScreenSpaceControl)FormatterServices.GetUninitializedObject(typeof(ScreenSpaceControl));
        var original = Quaternion.Euler(0, 71, 0);
        var args = new object[] { control, body.transform, original };
        AccessTools.Method(typeof(DrivingCameraFeature), "UpdateScreenSpaceDirection").Invoke(null, args);
        Check(Quaternion.Angle((Quaternion)args[2], Quaternion.Euler(0, camera.transform.eulerAngles.y, 0)) < .1f, "Screen-space steering uses its displayed camera direction.");
        DrivingCameraFeature.ChooseMode(0);
        AccessTools.Method(typeof(DrivingCameraFeature), "UpdateScreenSpaceDirection").Invoke(null, args);
        Check(Quaternion.Angle((Quaternion)args[2], original) < .1f, "Original cached screen-space direction is restored.");
    }
    private static void LocalPlayerCameras()
    {
        var firstCar = Car("Player 1", new Vector3(6000, 0, 0));
        var secondCar = Car("Player 2", new Vector3(6200, 0, 0));
        var thirdCar = Car("Player 3", new Vector3(6400, 0, 0));
        var fourthCar = Car("Player 4", new Vector3(6600, 0, 0));
        fourthCar.transform.rotation = Quaternion.Euler(0, 135, 0);
        var first = Camera(firstCar, false);
        var second = Camera(secondCar, false);
        var third = Camera(thirdCar, false);
        var fourth = Camera(fourthCar, false);
        var replay = Camera(fourthCar, false);
        var originalPlayers = (LocalPlayerState[])LocalPlayerManager.States.Clone();
        LocalPlayerState secondPlayer = null, fourthPlayer = null;
        try
        {
            for (int i = 0; i < originalPlayers.Length; i++)
                LocalPlayerManager.States[i] = new LocalPlayerState(null, i, null) { Mode = LocalPlayerMode.Joined };
            var cameras = new[] { first, second, third, fourth };
            // Native cameras may be created out of player order. The hook uses
            // the RacingTeamID from CreateViewport to look up the real seat.
            foreach (int i in new[] { 2, 0, 3, 1 })
            {
                var team = LocalPlayerManager.States[i].RacingTeamID;
                Hook("RegisterViewport", team, cameras[i].GetTarget(), cameras[i], new HUDModel(team));
            }
            Hook("RegisterViewport", LocalPlayerManager.States[3].RacingTeamID, replay.GetTarget(), replay, null);
            secondPlayer = LocalPlayerManager.States[1];
            fourthPlayer = LocalPlayerManager.States[3];
        }
        finally { Array.Copy(originalPlayers, LocalPlayerManager.States, originalPlayers.Length); }

        DrivingCameraFeature.ChoosePlayerMode(1, DrivingCameraMode.Chase);
        DrivingCameraFeature.ChoosePlayerMode(2, DrivingCameraMode.Chase);
        DrivingCameraFeature.ChoosePlayerMode(3, DrivingCameraMode.FirstPerson);
        foreach (var camera in new[] { first, second, third, fourth }) camera.PositionCamera(1f / 60);
        Check(first.virtualCamera.m_Lens.NearClipPlane == 15
            && Mathf.Abs(Mathf.DeltaAngle(first.transform.eulerAngles.y, 71)) < .1f, "Player one keeps the native camera while other seats change mode.");
        var stoppedChaseOffset = new Vector3(0, 4, -11);
        Check(Vector3.Distance(second.transform.position, secondCar.transform.position + stoppedChaseOffset) < .01f
            && second.virtualCamera.m_Lens.NearClipPlane == .1f, "Player two gets Chase on its own vehicle.");
        Check(Vector3.Distance(third.transform.position, thirdCar.transform.position + stoppedChaseOffset) < .01f,
            "Player three follows its own vehicle, even when another seat selects Chase.");
        Check(Vector3.Distance(fourth.transform.position, fourthCar.transform.position) < 5
            && Mathf.Abs(Mathf.DeltaAngle(fourth.transform.eulerAngles.y, 135)) < .1f
            && fourth.virtualCamera.m_Lens.NearClipPlane < 1, "Player four gets a near-car forward view on its own heading.");
        replay.PositionCamera(1f / 60);
        Check(replay.virtualCamera.m_Lens.NearClipPlane == 15, "A native replay viewport retains its original lens even for a local player's car.");

        DrivingCameraFeature.ChoosePlayerMode(1, DrivingCameraMode.Original);
        second.PositionCamera(1f / 60);
        third.PositionCamera(1f / 60);
        fourth.PositionCamera(1f / 60);
        Check(second.virtualCamera.m_Lens.NearClipPlane == 15, "Only the returning player's native lens is restored.");
        Check(third.virtualCamera.m_Lens.NearClipPlane == .1f
            && fourth.virtualCamera.m_Lens.NearClipPlane < 1, "Other active views keep their own lenses after a mode switch.");
        Check(DrivingCameraFeature.GetPlayerMode(0) == DrivingCameraMode.Original
            && DrivingCameraFeature.GetPlayerMode(2) == DrivingCameraMode.Chase
            && DrivingCameraFeature.GetPlayerMode(3) == DrivingCameraMode.FirstPerson, "Changing player two leaves the other players' selections intact.");

        var viewport = new ViewportManager.Viewport { racingTeamID = secondPlayer.RacingTeamID, localPlayerState = secondPlayer,
            playerVehicleCamera = second, hudModel = new HUDModel(secondPlayer.RacingTeamID) };
        Check(!DrivingCameraFeature.CyclePlayerCamera(viewport), "A player cannot cycle an inactive driving camera.");
        second.gameObject.SetActive(true);
        second.SetTarget(secondCar);
        var wrongViewport = viewport;
        wrongViewport.localPlayerState = fourthPlayer;
        wrongViewport.racingTeamID = fourthPlayer.RacingTeamID;
        wrongViewport.hudModel = new HUDModel(fourthPlayer.RacingTeamID);
        Check(!DrivingCameraFeature.CyclePlayerCamera(wrongViewport), "Camera cycle rejects a viewport bound to a different seat.");
        Check(DrivingCameraFeature.CyclePlayerCamera(viewport) && DrivingCameraFeature.GetPlayerMode(1) == DrivingCameraMode.Chase, "The active player's camera cycles from Original to Chase.");
        Check(DrivingCameraFeature.CyclePlayerCamera(viewport) && DrivingCameraFeature.GetPlayerMode(1) == DrivingCameraMode.FirstPerson, "The active player's camera cycles from Chase to First Person.");
        Check(DrivingCameraFeature.CyclePlayerCamera(viewport) && DrivingCameraFeature.GetPlayerMode(1) == DrivingCameraMode.Original, "The active player's camera cycles back to Original.");
        Check(DrivingCameraFeature.GetPlayerMode(0) == DrivingCameraMode.Original && DrivingCameraFeature.GetPlayerMode(2) == DrivingCameraMode.Chase
            && DrivingCameraFeature.GetPlayerMode(3) == DrivingCameraMode.FirstPerson, "Cycling an active viewport leaves every other seat untouched.");
        viewport.hudModel.IsFinished.Value = true;
        Check(!DrivingCameraFeature.CyclePlayerCamera(viewport), "Camera cycle preserves native ownership after the driver finishes.");
        second.gameObject.SetActive(false);
    }
    private static void NativeViewportLayouts()
    {
        var arrange = AccessTools.Method(typeof(ViewportManager), "ArrangeViewports");
        var rectangles = AccessTools.Field(arrange.ReturnType, "viewportRects");
        var minimap = AccessTools.Field(arrange.ReturnType, "minimapTransform");
        float aspect = (float)Screen.width / Screen.height;
        for (int playerCount = 2; playerCount <= 4; playerCount++)
        {
            var layout = arrange.Invoke(null, new object[] { 1920, 1080, playerCount });
            var rects = (Rect[])rectangles.GetValue(layout);
            bool threePlayerGrid = playerCount == 3 && !(aspect >= 3);
            Check(rects.Length == (threePlayerGrid ? 4 : playerCount), "Native layout has one distinct viewport per joined player.");
            Check((minimap.GetValue(layout) != null) == threePlayerGrid, "Native three-player grid leaves the remaining quadrant for the minimap.");
            for (int i = 0; i < rects.Length; i++)
            {
                Check(rects[i].xMin >= -.001f && rects[i].yMin >= -.001f
                    && rects[i].xMax <= 1.001f && rects[i].yMax <= 1.001f, "Native split-screen region fits on the display.");
                for (int j = 0; j < i; j++)
                    Check(!rects[i].Overlaps(rects[j]), "Native split-screen regions do not overlap.");
            }
        }
    }
    private static void FailedSaveStillSwitchesCamera()
    {
        DrivingCameraFeature.ChooseMode(0);
        string blocked = Path.Combine(profile, "blocked-directory"); File.WriteAllText(blocked, "blocked");
        var field = AccessTools.Field(typeof(DrivingCameraFeature), "preferences");
        var originalStore = field.GetValue(null);
        try
        {
            field.SetValue(null, new DrivingCameraPreferenceStore(blocked));
            DrivingCameraFeature.ChooseMode(1);
            Check(DrivingCameraFeature.GetPlayerMode(0) == DrivingCameraMode.Chase, "Failed persistence cannot cancel a selected Chase mode.");
            var body = Car("Camera after failed save", new Vector3(3000, 0, 0));
            var camera = Camera(body); camera.PositionCamera(1f / 60);
            Check(camera.virtualCamera.m_Lens.NearClipPlane == .1f, "Native camera changes even when saving is unavailable.");
            Check(File.ReadAllText(blocked) == "blocked", "Failed saving preserves other profile files.");
        }
        finally
        {
            field.SetValue(null, originalStore);
            File.Delete(blocked);
            DrivingCameraFeature.ChooseMode(0);
        }
    }
}
#endif
