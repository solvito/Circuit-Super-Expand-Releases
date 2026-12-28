#if CSE_GAME_CAMERA_CHECKS
using System;
using System.Collections.Generic;
using System.IO;
using Cinemachine;
using CircuitSuperExpand.StandaloneRuntime;
using CircuitSuperstars;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using Object = UnityEngine.Object;

// GPU projection regression, using the real PlayerVehicleCamera and its actual
// 15m native near plane. Geometry is an isolated car/road fixture, not a driven
// race. The ordinary user installation and scene are never involved.
internal static class DrivingCameraRenderChecks
{
    private static Action completed;
    private static readonly List<Object> owned = new List<Object>();
    private static readonly Harmony harmony = new Harmony("local.cse.camera-render-checks");
    private static string directory;
    private static Camera camera, kick;
    private static PlayerVehicleCamera pvc;
    private static bool kickPending;
    private static readonly Vector3 origin = new Vector3(10000, 0, 10000);
    internal static void Begin(Action done)
    {
        completed = done;
        directory = StandalonePlugin.EvidenceDirectory;
        Setup();
        RenderPipelineManager.beginFrameRendering += Render;
        // Batch mode does not present ordinary camera frames. An explicit
        // offscreen render supplies a real SRP context on the GPU.
        kick = Root("Offscreen GPU render request").AddComponent<Camera>();
        kick.enabled = false; kick.cullingMask = 0;
        var target = new RenderTexture(8, 8, 16); target.Create(); owned.Add(target);
        kick.targetTexture = target;
        Debug.Log("Camera GPU check pipeline: " + GraphicsSettings.currentRenderPipeline + "; device=" + SystemInfo.graphicsDeviceType);
        kickPending = true;
    }
    internal static void Tick()
    {
        if (!kickPending) return;
        kickPending = false;
        kick.Render();
    }
    private static void Setup()
    {
        Require(SystemInfo.graphicsDeviceType != GraphicsDeviceType.Null, "GPU renderer must be enabled.");
        DrivingCameraFeature.Install(harmony, Path.Combine(directory, "render-preferences"), Debug.Log);
        DrivingCameraFeature.ChooseMode(1);
        var shader = Shader.Find("Universal Render Pipeline/Unlit") ?? Shader.Find("Universal Render Pipeline/Lit");
        Require(shader != null && shader.isSupported, "A native URP fixture shader must be available.");
        var light = Root("Fixture light").AddComponent<Light>(); light.type = LightType.Directional;
        light.cullingMask = 1 << 8; light.intensity = 1; light.shadows = LightShadows.None;
        light.transform.rotation = Quaternion.Euler(60, 30, 0);
        var green = Paint(shader, new Color(.15f, .55f, .12f));
        var grey = Paint(shader, new Color(.35f, .35f, .35f));
        var red = Paint(shader, new Color(.9f, .06f, .03f));
        Part("Isolated ground", new Vector3(0, -.15f, 0), new Vector3(1000, .2f, 1000), green);
        Part("Isolated road", new Vector3(0, -.025f, 80), new Vector3(8, .05f, 300), grey);
        var car = Part("Car visibility envelope", new Vector3(0, .6f, 0), new Vector3(2, 1.2f, 4), red);
        var body = car.AddComponent<Rigidbody>(); body.useGravity = false; body.isKinematic = true;
        // Target at the car's base; the fixture mesh has its own height.
        var target = Root("Native camera target"); target.transform.position = origin;
        var targetBody = target.AddComponent<Rigidbody>(); targetBody.useGravity = false; targetBody.isKinematic = true;
        var rig = Root("Native driving camera rig"); rig.SetActive(false);
        pvc = rig.AddComponent<PlayerVehicleCamera>();
        var virtualObject = Root("Native virtual camera"); virtualObject.transform.SetParent(rig.transform, false);
        pvc.virtualCamera = virtualObject.AddComponent<CinemachineVirtualCamera>();
        pvc.virtualCamera.m_Lens.NearClipPlane = 15;
        pvc.baseDistance = 35; pvc.minFov = 30; pvc.maxFov = 32.5f; pvc.pitchAngle = 45;
        DrivingCameraFeature.RegisterPlayerCamera(pvc, 0);
        pvc.SetTarget(targetBody);
        var renderObject = Root("Isolated render camera");
        camera = renderObject.AddComponent<Camera>(); camera.enabled = false;
        camera.cullingMask = 1 << 8; camera.clearFlags = CameraClearFlags.SolidColor;
        camera.backgroundColor = new Color(.52f, .72f, .7f); camera.farClipPlane = 500;
        var cameraData = renderObject.AddComponent<UniversalAdditionalCameraData>(); cameraData.renderPostProcessing = false;
        Physics.SyncTransforms();
        Debug.Log("GPU fixture target=" + target.transform.position + "; bounds=" + car.GetComponent<Renderer>().bounds + "; camera=" + pvc.transform.position);
        var rendererData = AccessTools.Field(typeof(UniversalRenderPipelineAsset), "m_RendererDataList")?.GetValue(UniversalRenderPipeline.asset) as Array;
        if (rendererData != null) foreach (var data in rendererData)
        {
            var property = data == null ? null : AccessTools.Property(data.GetType(), "opaqueLayerMask");
            if (property != null) Debug.Log("GPU renderer opaque mask=" + ((LayerMask)property.GetValue(data, null)).value);
        }
    }
    private static void Render(ScriptableRenderContext context, Camera[] ignored)
    {
        RenderPipelineManager.beginFrameRendering -= Render;
        try
        {
            var results = new JArray();
            foreach (var size in new[] { new Vector2Int(1280, 720), new Vector2Int(2560, 1080), new Vector2Int(3289, 1298) })
            {
                pvc.PositionCamera(0);
                Require(pvc.virtualCamera.m_Lens.NearClipPlane == .1f, "Chase applies its close near plane.");
                // Reproduce the reported defect by retaining the old native lens
                // at the exact same chase pose. Then render the corrected lens.
                pvc.virtualCamera.m_Lens.NearClipPlane = 15;
                var before = Frame(context, camera, pvc, size, "native-clip");
                pvc.PositionCamera(0);
                var after = Frame(context, camera, pvc, size, "chase-fixed");
                File.WriteAllText(Path.Combine(directory, "camera-render-progress.json"), new JObject { ["before"] = before, ["after"] = after }.ToString());
                Require((float)before["bottomClearFraction"] > .8f, "Native 15m clip reproduces the teal foreground band.");
                Require((float)after["bottomClearFraction"] < .03f, "Corrected foreground renders all the way to the bottom.");
                Require((int)after["carPixels"] > 250, "The complete car envelope renders in the chase view.");
                DrivingCameraFeature.ChooseMode(0); pvc.PositionCamera(0);
                Require(pvc.virtualCamera.m_Lens.NearClipPlane == 15, "Original restores its exact native clip plane.");
                results.Add(new JObject { ["width"] = size.x, ["height"] = size.y, ["before"] = before, ["after"] = after, ["originalNearClipRestored"] = true });
                DrivingCameraFeature.ChooseMode(1);
            }
            File.WriteAllText(Path.Combine(directory, "camera-render-checks.json"), new JObject {
                ["status"] = "passed", ["graphicsDevice"] = SystemInfo.graphicsDeviceType.ToString(),
                ["fixture"] = "Native PlayerVehicleCamera and Cinemachine lens; isolated ground and car envelope; not a driving session",
                ["results"] = results }.ToString(Formatting.Indented));
            Debug.Log("PASS GPU camera projection: native 15m clipping reproduced; foreground/car restored at 16:9 and ultrawide aspects; Original clip restored.");
        }
        catch (Exception error)
        {
            File.WriteAllText(Path.Combine(directory, "camera-render-checks.json"), new JObject { ["status"] = "failed", ["error"] = error.ToString() }.ToString());
            Debug.LogException(error); Application.Quit(1);
        }
        finally
        {
            DrivingCameraFeature.ChooseMode(0); harmony.UnpatchSelf();
            foreach (var item in owned) if (item != null) Object.Destroy(item);
            completed?.Invoke();
        }
    }
    private static JObject Frame(ScriptableRenderContext context, Camera camera, PlayerVehicleCamera pvc, Vector2Int size, string name)
    {
        camera.transform.SetPositionAndRotation(pvc.transform.position, pvc.transform.rotation);
        camera.fieldOfView = pvc.virtualCamera.m_Lens.FieldOfView;
        camera.nearClipPlane = pvc.virtualCamera.m_Lens.NearClipPlane;
        camera.aspect = (float)size.x / size.y;
        var texture = new RenderTexture(size.x, size.y, 24, RenderTextureFormat.ARGB32); texture.Create();
        var image = new Texture2D(size.x, size.y, TextureFormat.RGB24, false);
        var previous = RenderTexture.active;
        try
        {
            camera.targetTexture = texture;
            UniversalRenderPipeline.RenderSingleCamera(context, camera);
            context.Submit();
            RenderTexture.active = texture;
            image.ReadPixels(new Rect(0, 0, size.x, size.y), 0, 0); image.Apply();
            string filename = name + "-" + size.x + "x" + size.y + ".png";
            File.WriteAllBytes(Path.Combine(directory, filename), image.EncodeToPNG());
            var pixels = image.GetPixels32();
            var clearColor = (Color32)camera.backgroundColor;
            int clear = 0, bottom = size.x * (size.y / 5), red = 0;
            for (int i = 0; i < pixels.Length; i++)
            {
                var p = pixels[i];
                if (i < bottom && Math.Abs(p.r - clearColor.r) + Math.Abs(p.g - clearColor.g) + Math.Abs(p.b - clearColor.b) < 12) clear++;
                if (p.r > p.g * 1.8f && p.r > p.b * 1.8f && p.r > 80) red++;
            }
            return new JObject { ["image"] = filename, ["nearClip"] = camera.nearClipPlane, ["bottomClearFraction"] = (float)clear / bottom, ["carPixels"] = red };
        }
        finally { camera.targetTexture = null; RenderTexture.active = previous; texture.Release(); Object.Destroy(texture); Object.Destroy(image); }
    }
    private static GameObject Root(string name) { var result = new GameObject(name); result.layer = 8; owned.Add(result); return result; }
    private static GameObject Part(string name, Vector3 position, Vector3 size, Material material)
    {
        var result = GameObject.CreatePrimitive(PrimitiveType.Cube); result.name = name; result.layer = 8;
        result.transform.position = origin + position; result.transform.localScale = size;
        result.GetComponent<Renderer>().sharedMaterial = material; owned.Add(result); return result;
    }
    private static Material Paint(Shader shader, Color color)
    {
        var material = new Material(shader); material.SetColor("_BaseColor", color);
        if (material.HasProperty("_Smoothness")) material.SetFloat("_Smoothness", 0);
        if (material.HasProperty("_EmissionColor")) { material.EnableKeyword("_EMISSION"); material.SetColor("_EmissionColor", color * .5f); }
        owned.Add(material); return material;
    }
    private static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
}
#endif
