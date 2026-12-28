#if CSE_GAME_CAMERA_CHECKS
using System;
using System.Collections;
using System.IO;
using System.Linq;
using CircuitSuperExpand.RuntimeIntegration;
using CircuitSuperExpand.StandaloneRuntime;
using CircuitSuperstars;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using Object = UnityEngine.Object;

// Offscreen artwork capture. Only included in the isolated diagnostics build.
internal static class CircuitPreviewCapture
{
    private static readonly Harmony Hooks = new Harmony("local.cse.selection-preview-capture");
    internal static bool Finished { get; private set; }

    internal static IEnumerator Run()
    {
        // The offline capture can run alongside a live race. Keep shared gamepad
        // events from opening menu screens in this process while no race exists.
        FireUI.FireUIRootInputReceiver.IgnoreInputPredicates.Add(() => !Finished);
        var destination = StandalonePlugin.EvidenceDirectory;
        var result = new JObject();
        var receipts = new JObject();
        try
        {
            if (AppConnectivity.IsConnectedToInternet)
                throw new InvalidOperationException("The capture process must stay offline.");
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                throw new InvalidOperationException("Preview capture requires a graphics device.");
            CheckSelector(destination);
            if (Environment.GetEnvironmentVariable("CSE_SELECTION_PREVIEW_VERIFY_ONLY") == "1")
            {
                Finished = true;
                yield break;
            }
            Hooks.Patch(AccessTools.Method(typeof(TrackBootstrapper), "Start"),
                prefix: new HarmonyMethod(typeof(CircuitPreviewCapture), nameof(SkipNativeRaceBootstrap)));
        }
        catch (Exception error)
        {
            Fail(destination, error);
            yield break;
        }

        // Allow the front end to finish activating its camera-bound blur components
        // before switching to the additive scene and its offscreen cameras.
        yield return new WaitForSecondsRealtime(3f);
        var operation = Addressables.LoadSceneAsync("Dirt Oval", LoadSceneMode.Additive);
        yield return operation;
        if (operation.Status != UnityEngine.ResourceManagement.AsyncOperations.AsyncOperationStatus.Succeeded)
        {
            Fail(destination, operation.OperationException);
            yield break;
        }

        var scene = operation.Result.Scene;
        var frontEnd = SceneManager.GetActiveScene();
        SceneManager.SetActiveScene(scene);
        var ids = Environment.GetEnvironmentVariable("CSE_SELECTION_PREVIEW_TRACKS");
        if (string.IsNullOrEmpty(ids))
        {
            Fail(destination, new InvalidOperationException("No circuits requested."));
            yield break;
        }
        foreach (string id in ids.Split(','))
        {
            ProofSceneGeometry geometry = null;
            try
            {
                var package = TrackPackageReader.ReadInstalled(id);
                var build = AccessTools.Method(typeof(ProofSceneGeometry), "BuildScene");
                geometry = (ProofSceneGeometry)build.Invoke(null,
                    new object[] { package.Data, scene, false, package.Manifest.displayName, id, "Path-A", false });
                var files = new JArray();
                CheckExterior(destination, id, geometry, package.Data, files);
                var grid = package.Data.spawns[0];
                var profile = CircuitSuperExpand.TrackFormat.RoadElevation.Create(package.Data);
                var start = new Vector3(grid.position.x, grid.position.y + (profile?.Height(grid.position) ?? 0), grid.position.z) + geometry.WorldOrigin;
                var forward = Quaternion.Euler(0, grid.yaw, 0) * Vector3.forward;
                string name = id + "-grid.png";
                WriteFrame(Path.Combine(destination, name), start + forward * 16, forward, 58);
                files.Add(name);

                var line = package.Data.centreline;
                int index = line.Length * 2 / 5;
                var point = line[index];
                var after = line[(index + 4) % line.Length];
                var direction = new Vector3(after.x - point.x, 0, after.z - point.z).normalized;
                var focus = geometry.WorldOrigin + new Vector3(point.x, point.y + (profile?.Height(point) ?? 0), point.z);
                name = id + "-track.png";
                WriteFrame(Path.Combine(destination, name), focus, direction, 67);
                files.Add(name);
                receipts[id] = new JObject { ["contentSha256"] = package.Manifest.contentSha256, ["images"] = files };
            }
            catch (Exception error)
            {
                Fail(destination, new InvalidOperationException("Capture failed for " + id, error));
                yield break;
            }
            finally
            {
                if (geometry != null) geometry.Dispose();
            }
            yield return null; // Let scene-owned geometry and camera resources be destroyed.
        }
        SceneManager.SetActiveScene(frontEnd);
        var unload = Addressables.UnloadSceneAsync(operation, false);
        yield return unload;
        bool unloaded = unload.Status == UnityEngine.ResourceManagement.AsyncOperations.AsyncOperationStatus.Succeeded;
        var unloadError = unload.OperationException;
        Addressables.Release(unload);
        if (!unloaded)
        {
            Fail(destination, unloadError);
            yield break;
        }
        Hooks.UnpatchSelf();
        result["status"] = "passed";
        result["graphicsDevice"] = SystemInfo.graphicsDeviceType.ToString();
        result["nativeInternetAvailable"] = AppConnectivity.IsConnectedToInternet;
        result["circuits"] = receipts;
        File.WriteAllText(Path.Combine(destination, "circuit-preview-capture.json"), result.ToString());
        Finished = true;
    }

    // An optional renderer can fail without aborting a race. Exercise the real player
    // assembly and fail the preview check if an embedded exterior was dropped.
    private static void CheckExterior(string directory, string id, ProofSceneGeometry geometry,
        CircuitSuperExpand.TrackFormat.TrackData data, JArray files)
    {
        using (var stream = typeof(ProofSceneGeometry).Assembly.GetManifestResourceStream(
            "CircuitSuperExpand.Exterior." + id + ".json"))
        {
            // Monaco's waterfront is part of the exported scenery, independent of the exterior layer.
            if (stream == null && id != "cse.monaco") return;
            var site = geometry.Root.transform.Find("Circuit exterior");
            if (stream != null)
            {
                Require(site && site.gameObject.activeInHierarchy, "Missing circuit exterior for " + id);
                Require(site.GetComponentsInChildren<MeshRenderer>().Any(r => r.enabled), "No exterior renderer for " + id);
                Require(site.GetComponentsInChildren<Collider>(true).Length == 0 &&
                        site.GetComponentsInChildren<Rigidbody>(true).Length == 0 &&
                        site.GetComponentsInChildren<Behaviour>(true).Length == 0, "Non-visual exterior for " + id);
            }
            // Dirt Oval is loaded additively over the menu in this diagnostic. Its front-end
            // backdrop and lighting must not cover the edge of a larger custom circuit.
            var others = Object.FindObjectsOfType<Renderer>().Where(r => r.enabled &&
                !r.transform.IsChildOf(geometry.Root.transform)).ToArray();
            var lights = Object.FindObjectsOfType<Light>().Where(l => l.enabled &&
                l.gameObject.scene != geometry.Root.scene).ToArray();
            try
            {
                foreach (var r in others) r.enabled = false;
                foreach (var light in lights) light.enabled = false;
                CheckHorizon(directory, id, geometry, data);
                if (id == "cse.buenos-aires") CheckStadiumPreview(directory, geometry);
                if (stream == null)
                {
                    if (Environment.GetEnvironmentVariable("CSE_SELECTION_SCENIC") == "1")
                        CaptureScenery(directory, id, geometry, data, null, files);
                    return;
                }
                using (var reader = new StreamReader(stream))
                {
                    var groups = (JArray)JObject.Parse(reader.ReadToEnd())["groups"];
                    if (Environment.GetEnvironmentVariable("CSE_SELECTION_SCENIC") == "1")
                        CaptureScenery(directory, id, geometry, data, groups, files);
                    int i = 0;
                    foreach (var group in groups.Take(id == "cse.jmg-faenza" ? 4 : 3))
                    {
                        var outward = Quaternion.Euler(0, (float)group["yaw"], 0) * Vector3.forward;
                        var target = new Vector3((float)group["x"], 0, (float)group["z"]);
                        var focus = geometry.WorldOrigin + target + outward * 6;
                        var forward = Quaternion.Euler(0, 44, 0) * outward;
                        var name = Path.Combine(directory, id + "-exterior-" + (++i));
                        site.gameObject.SetActive(false);
                        WriteFrame(name + "-off.png", focus, forward, 46);
                        site.gameObject.SetActive(true);
                        WriteFrame(name + ".png", focus, forward, 46);
                        Require(!File.ReadAllBytes(name + ".png").SequenceEqual(File.ReadAllBytes(name + "-off.png")),
                            "The exterior is invisible from " + name);
                    }
                }
            }
            finally
            {
                if (site) site.gameObject.SetActive(true);
                foreach (var light in lights) light.enabled = true;
                foreach (var r in others) r.enabled = true;
            }
        }
    }

    // Probe the actual player ground colliders, including triangle interiors
    // away from the route knots and both lateral driving lines.
    private static void CheckGrade(string directory, ProofSceneGeometry geometry,
        CircuitSuperExpand.TrackFormat.TrackData data, CircuitSuperExpand.TrackFormat.RoadElevation surface)
    {
        var report = new JArray();
        int n=0, wrong=0;
        float residual=0, top=-1e4f, bottom=1e4f;
        var road=geometry.RoadMesh;
        var line=data.centreline;
        Vector3 Point(int i) => new Vector3(line[i%line.Length].x,0,line[i%line.Length].z);
        Physics.SyncTransforms();
        for (int i=0;i<line.Length;i++)
        {
            var f=Point(i+1)-Point(i);
            var side=Vector3.Cross(Vector3.up,f.normalized);
            var row=new JArray();
            for (int j=0;j<3;j++)
            for (int k=-1;k<=1;k++)
            {
                var sample=Point(i)+(j+.37f)/3*f+side*(data.roadWidth*.34f*k);
                float y=surface.Height(sample.x,sample.z);
                var origin=sample+geometry.WorldOrigin+Vector3.up*(y+3);
                n++;
                if (!Physics.Raycast(origin, Vector3.down, out var hit, 6, 1<<LayerMask.NameToLayer("Ground"),
                     QueryTriggerInteraction.Ignore) || !(hit.collider is MeshCollider col) || col.sharedMesh!=road)
                {
                    wrong++;
                    if(wrong<10) Debug.LogWarning("Bad elevation sample at "+sample+", "+hit.collider);
                    continue;
                }
                float measured=hit.point.y-geometry.WorldOrigin.y;
                top=Math.Max(top,measured); bottom=Math.Min(bottom,measured);
                residual=Math.Max(residual,Math.Abs(measured-y));
                if(j==1 && k==0)
                {
                    row.Add(i);row.Add(sample.x);row.Add(sample.z);row.Add(measured);
                    row.Add(hit.normal.x);row.Add(hit.normal.y);row.Add(hit.normal.z);
                }
            }
            report.Add(row);
        }
        var verdict=new JObject {["probes"]=n,["misses"]=wrong,["peak"]=top,["minimum"]=bottom,
            ["verticalError"]=residual,["samples"]=report};
        File.WriteAllText(Path.Combine(directory,"driving-surface.json"),verdict.ToString(Newtonsoft.Json.Formatting.None));
        Require(wrong==0 && residual<.003f, "Road ground raycast check failed: "+wrong+" misses, error="+residual);
    }

    // Use the same shot throughout the day. Group indices refer to authored exterior landmarks.
    private static void CaptureScenery(string directory, string id, ProofSceneGeometry geometry,
        CircuitSuperExpand.TrackFormat.TrackData data, JArray groups, JArray files)
    {
        if (id == "cse.monaco")
        {
            var surface = CircuitSuperExpand.TrackFormat.RoadElevation.Create(data);
            if (surface!=null) CheckGrade(directory,geometry,data,surface);
            // Sightlines measured clockwise from track +Z. Compensate for
            // WriteFrame's lateral offset so the camera faces the harbour.
            Vector3 Sightline(float azimuth) =>
                Quaternion.Euler(0, azimuth + Mathf.Atan2(.53f,.54f) * Mathf.Rad2Deg, 0) * Vector3.forward;
            void Inspect(string label, Vector3 aim, float azimuth, float range)
            {
                var file = id + "-" + label + ".png";
                if (surface!=null) aim.y+=surface.Height(aim.x,aim.z);
                WriteFrame(Path.Combine(directory, file), geometry.WorldOrigin + aim,
                    Sightline(azimuth), range, supersample: true);
                files.Add(file);
            }
            Inspect("quay", new Vector3(91, 0, 2), 223, 80);
            Inspect("swimming-pool", new Vector3(103, 0, -33), 43, 94);
            Inspect("port", new Vector3(99, 0, 29), 206, 163);
            Inspect("sainte-devote", new Vector3(4, 0, 93), 30, 57);
            Inspect("massenet", new Vector3(210, 0, 145), 12, 92);
            Inspect("casino", new Vector3(202, 0, 197), 38, 71);
            Inspect("fairmont", new Vector3(292, 0, 219), 328, 66);
            Inspect("mirabeau", new Vector3(251, 0, 256), 120, 72);
            Inspect("portier", new Vector3(327, 0, 262), 257, 79);
            Inspect("tunnel-entry", new Vector3(317, 0, 197), 207, 69);
            Inspect("tunnel-exit", new Vector3(278, 0, 123), 356, 74);
            Inspect("nouvelle", new Vector3(190, 0, 78), 219, 80);
            Inspect("tabac", new Vector3(80, 0, 49), 216, 69);
            Inspect("rascasse", new Vector3(100, 0, -120), 177, 66);
            Inspect("pit-entry", new Vector3(12, 0, -62), 35, 53);
            Inspect("pit-exit", new Vector3(12, 0, 62), 151, 53);
            Inspect("pit-boxes", new Vector3(23, 0, 0), 84, 61);
            if(surface!=null)
            {
                Inspect("beau-rivage", new Vector3(81, 0, 103), 82, 103);
                Inspect("rise", new Vector3(119, 0, 115), 131, 167);
                Inspect("casino-descent", new Vector3(228, 0, 242), 188, 106);
                Inspect("casino-square", new Vector3(222, 0, 193), 69, 54);
                Inspect("west-boulevard", new Vector3(-51, 0, 24), 216, 173);
                Inspect("grandstand-street", new Vector3(-31, 0, 88), 207, 105);
                Inspect("upper-terrace", new Vector3(137, 0, 193), 354, 134);
                Inspect("harbour-slope", new Vector3(186, 0, 109), 357, 121);
                Inspect("hotel-gardens", new Vector3(218, 0, 239), 45, 125);
                Inspect("chapel", new Vector3(6, 0, 123), 19, 114);
                Inspect("skyline", new Vector3(184, 0, 95), 338, 294);
                Inspect("tunnel-braking", new Vector3(229, 0, 102), 249, 100);
                void Along(string label,int station,int look,float height,float pitch)
                {
                    Vector3 Over(int j) {
                        var pt=data.centreline[j];
                        return new Vector3(pt.x,surface.Height(pt.x,pt.z),pt.z);
                    }
                    var a=Over(station);
                    var b=Over(station+look);
                    var aim=(b-a).normalized+Vector3.up*pitch;
                    var file=id+"-"+label+".png";
                    WriteFrame(Path.Combine(directory,file),geometry.WorldOrigin+a+Vector3.up*height,aim,0,65,supersample:true);
                    files.Add(file);
                }
                Inspect("pit-straight", new Vector3(0, 0, 0), 38, 172);
                Inspect("tunnel-run", new Vector3(279, 0, 129), 315, 185);
                Along("main-approach",501,16,4.5f,-.065f);
                Along("climb",34,21,5.0f,-.095f);
                Along("mirabeau-drop",124,10,4.6f,-.11f);
                Along("to-portier",185,10,6.5f,-.175f);
                Along("inside-gallery",240,10,2.7f,-.052f);
                Along("to-nouvelle",274,13,3.5f,-.07f);
            }
            var pool = new Vector3(95.74f, surface?.Height(95.74f,-7.79f) ?? 0, -7.79f);
            CaptureLightSamples(directory, id, geometry, files, geometry.WorldOrigin + pool, Sightline(146), 81);
            return;
        }
        int index;
        switch (id)
        {
            case "cse.astra-circuit": case "cse.buenos-aires": case "cse.nurburgring-gp":
            case "cse.silverstone": index = 1; break;
            case "cse.hungaroring": case "cse.indianapolis-road": index = 2; break;
            case "cse.jmg-faenza": index = 3; break;
            case "cse.interlagos": index = 9; break;
            default: index = 0; break;
        }
        bool stadium = id == "cse.buenos-aires";
        var group = groups[index];
        if (stadium) Require((string)group["title"] == "La Diez", "Expected the La Diez stadium turn.");
        var outward = Quaternion.Euler(0, (float)group["yaw"], 0) * Vector3.forward;
        var target = new Vector3((float)group["x"], 0, (float)group["z"]);
        var road = data.centreline.Select(p => new Vector3(p.x, p.y, p.z)).OrderBy(p => (p - target).sqrMagnitude).First();
        var focus = geometry.WorldOrigin + Vector3.Lerp(road, target + outward * 6, stadium ? .48f : .34f);
        // Keep the stadium and hairpin inside the narrow vehicle picker as well as the wide selector.
        var heading = Quaternion.Euler(0, stadium ? 62 : index % 2 == 0 ? 12 : 79, 0) * outward;
        float distance = stadium ? 61 : index < 3 ? 57 : 49;
        if (id == "cse.monza-2")
        {
            // Frame the historic banking from the Serraglio approach. Anchor to
            // both abutments so future edits carry the camera with the crossing.
            var left = data.features.objects.Single(p => p.id == "serraglio-l-abutment");
            var right = data.features.objects.Single(p => p.id == "serraglio-r-abutment");
            var centre = new Vector3((left.position.x + right.position.x) * .5f, 0,
                (left.position.z + right.position.z) * .5f);
            var approach = Quaternion.Euler(0, left.yaw, 0) * Vector3.forward;
            focus = geometry.WorldOrigin + centre + approach * 3;
            heading = Quaternion.Euler(0, 21, 0) * approach;
            distance = 54;
            // Inspect both portals together and check the lower side of the bank.
            var west = data.features.objects.Single(p => p.id == "biassono-l-abutment");
            var east = data.features.objects.Single(p => p.id == "biassono-r-abutment");
            var outbound = new Vector3((west.position.x + east.position.x) * .5f, 0,
                (west.position.z + east.position.z) * .5f);
            void InspectScenery(string label, Vector3 point, float yaw, float range)
            {
                var file = id + "-" + label + ".png";
                WriteFrame(Path.Combine(directory,file), geometry.WorldOrigin + point,
                    Quaternion.Euler(0,yaw,0)*Vector3.forward,range,supersample:true);
                files.Add(file);
            }
            InspectScenery("biassono",outbound,65,50);
            InspectScenery("north-banking",Vector3.Lerp(outbound,centre,.48f),18,152);
            InspectScenery("south-banking",new Vector3(37,0,-172),53,178);
            InspectScenery("pit-entry",new Vector3(24,0,-52),69,40);
            InspectScenery("pit-boxes",new Vector3(25,0,0),122,33);
            InspectScenery("pit-exit",new Vector3(24,0,54),175,40);
        }
        CaptureLightSamples(directory, id, geometry, files, focus, heading, distance);
    }

    private static void CaptureLightSamples(string directory, string id, ProofSceneGeometry geometry,
        JArray files, Vector3 focus, Vector3 heading, float distance)
    {
        void Shoot(string label, float exposure = 0)
        {
            var file = id + "-" + label + ".png";
            WriteFrame(Path.Combine(directory, file), focus, heading, distance, supersample: true, exposure: exposure);
            files.Add(file);
        }
        Shoot("default");
        // Some circuits have no authored lamp banks. Keep their actual moonlit scene.
        var lights = geometry.Root.GetComponents<MonoBehaviour>().SingleOrDefault(b => b && b.GetType().Name == "CircuitFloodlights");
        var update = lights ? AccessTools.Method(lights.GetType(), "LateUpdate") : null;
        var view = new RaceDaylightView(default, 3, 0, id);
        var grade = AccessTools.Method(typeof(RaceDaylightView), "Grade");
        var key = Shader.GetGlobalVector("_CSETrackKeyLight");
        var power = Shader.GetGlobalFloat("_CSETrackLightPower");
        try
        {
            foreach (int minute in DaySettings.PreviewTimes)
            {
                grade.Invoke(view, new object[] { (float)minute });
                update?.Invoke(lights, null);
                Shoot("time-" + minute, 2.4f * DayPlan.FloodlightPower(minute));
                if(id=="cse.monaco" && (minute==0 || minute==330 || minute==540 || minute==720 || minute==1050 || minute==1110))
                {
                    var lamp=UnityEngine.Object.FindObjectsOfType<Light>().FirstOrDefault(l=>l.type==LightType.Directional && l.isActiveAndEnabled);
                    if(lamp) Debug.Log("Monaco lighting "+minute+" sun="+lamp.transform.eulerAngles+" shadow mode="+lamp.shadows+
                        " strength="+lamp.shadowStrength+" quality="+QualitySettings.shadows);
                    var surface=CircuitSuperExpand.TrackFormat.RoadElevation.Create(TrackPackageReader.ReadInstalled(id).Data);
                    if(surface==null) continue;
                    void Frame(string name, float x,float z, float azimuth, float range)
                    {
                        var file=id+"-lighting-"+name+"-"+minute+".png";
                        var aim=geometry.WorldOrigin+new Vector3(x,surface.Height(x,z),z);
                        var look=Quaternion.Euler(0,azimuth+Mathf.Atan2(.53f,.54f)*Mathf.Rad2Deg,0)*Vector3.forward;
                        WriteFrame(Path.Combine(directory,file),aim,look,range,supersample:true,exposure:minute==0 ? 0f : 2.4f*DayPlan.FloodlightPower(minute));
                        files.Add(file);
                    }
                    var pipeline = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
                    if(pipeline) Debug.Log("Graded light range "+pipeline.shadowDistance);
                    Frame("hill",75,102,74,35);
                    Frame("crest",202,192,334,36);
                    Frame("hairpin",290,218,324,40);
                    Frame("portal",313,181,215,36);
                    Frame("descent",235,103,252,35);
                    if(minute==0)
                    {
                        Frame("city",235,196,334,100);
                        var wrap=geometry.Root.transform.Find("Distant landscape and cloudy sky");
                        if(wrap)
                        {
                            var centre=wrap.GetComponent<MeshRenderer>().bounds.center;
                            var pos=new Vector3(centre.x,geometry.WorldOrigin.y+90,centre.z);
                            foreach(int angle in new[]{144,0,300})
                            {
                                var file=id+"-sky-"+angle+".png";
                                float a=angle*Mathf.Deg2Rad;
                                WriteFrame(Path.Combine(directory,file),pos,new Vector3(Mathf.Cos(a),-.045f,Mathf.Sin(a)),0,24,supersample:true);
                                files.Add(file);
                            }
                        }
                        Frame("portier",327,265,128,29);
                        var origins=new Vector4[24];
                        var axes=new Vector4[24];
                        var point=geometry.WorldOrigin+new Vector3(322,surface.Height(322,268),268);
                        origins[0]=new Vector4(point.x,point.y,point.z,.52f);
                        axes[0]=new Vector4(.98f,0,-.2f,1);
                        Shader.SetGlobalVectorArray("_CSEBeamOrigin",origins);
                        Shader.SetGlobalVectorArray("_CSEBeamAxis",axes);
                        Shader.SetGlobalInt("_CSEBeamCount",1);
                        try
                        {
                            Frame("beam",327,265,128,29);
                            axes[0]=new Vector4(.97f,0,.24f,1);
                            Shader.SetGlobalVectorArray("_CSEBeamAxis",axes);
                            Frame("wall",327,265,128,29);
                        }
                        finally { Shader.SetGlobalInt("_CSEBeamCount",0); }
                    }
                }
            }
        }
        finally
        {
            view.Restore();
            Shader.SetGlobalVector("_CSETrackKeyLight", key);
            Shader.SetGlobalFloat("_CSETrackLightPower", power);
            update?.Invoke(lights, null);
        }
    }
    private static void CheckStadiumPreview(string directory, ProofSceneGeometry geometry)
    {
        var overview = geometry.Root.GetComponentInChildren<PackageGridOverviewLifetime>(true);
        Require(overview, "Missing Buenos Aires intro rig.");
        var rig = overview.GetComponent<GridCameraRig>();
        var grid = rig.cart.GetComponentInChildren<Cinemachine.CinemachineVirtualCamera>(true);
        var marker = geometry.Root.transform.Find("Circuit exterior/La Diez centre spot");
        Require(marker, "La Diez is missing its camera reference.");
        var position = AccessTools.DeclaredMethod(typeof(PackageGridOverviewLifetime), "PositionCourseCamera");
        var welcome = AccessTools.DeclaredMethod(typeof(PackageGridOverviewLifetime), "BeginWelcome");
        var finish = AccessTools.DeclaredMethod(typeof(PackageGridOverviewLifetime), "Finish");
        var args = new object[] { false, 5d, rig };
        try
        {
            welcome.Invoke(overview, args);
            var shot = overview.GetComponentsInChildren<Cinemachine.CinemachineVirtualCamera>(true).Single(c => c != grid);
            Require(ReferenceEquals(args[2], rig) && !grid.enabled && shot.isActiveAndEnabled, "Race welcome must retain its grid.");
            // Sample the actual scene camera, including both ends of its sweep.
            int steps = Environment.GetEnvironmentVariable("CSE_CAPTURE_STADIUM_SWEEP") == "1" ? 120 : 4;
            var start = shot.transform.position;
            for (int i = 0; i <= steps; i++)
            {
                position.Invoke(overview, new object[] { (float)i / steps });
                var focus = shot.transform.InverseTransformPoint(marker.position + Vector3.up * 3.5f);
                Require(focus.z > 0 && Mathf.Abs(focus.x) < .02f && Mathf.Abs(focus.y) < .02f,
                    "The welcome shot lost the pitch centre.");
                WriteFrame(Path.Combine(directory, "la-diez-" + i.ToString("D3") + ".png"),
                    Vector3.zero, Vector3.zero, 0, preview: shot);
            }
            Require(Vector3.Distance(start, shot.transform.position) > 25f, "The stadium pan is stationary.");
            // Simulate an early skip. Play must switch immediately, independent of elapsed time.
            position.Invoke(overview, new object[] { .18f });
            rig.Play();
            Require(!shot.isActiveAndEnabled && grid.isActiveAndEnabled, "Stadium camera did not release the grid.");
            rig.Stop();

            args[0] = true;
            welcome.Invoke(overview, args);
            Require(args[2] == null && shot.isActiveAndEnabled, "Qualifying should skip the starting grid.");
            position.Invoke(overview, new object[] { .5f });
            var centre = shot.transform.InverseTransformPoint(marker.position + Vector3.up * 3.5f);
            Require(centre.z > 0 && Mathf.Abs(centre.x) < .02f && Mathf.Abs(centre.y) < .02f,
                "The middle qualifying shot missed La Diez.");
        }
        finally { finish.Invoke(overview, null); }
        Require(!rig.gameObject.activeSelf && grid.enabled, "Stadium camera did not release the driving view.");
    }

    private static void CheckMiddleDistance(string id, ProofSceneGeometry geometry,
        CircuitSuperExpand.TrackFormat.TrackData data)
    {
        var bounds = data.features.groundBounds;
        var field = geometry.Root.transform.Find("Distant grass continuation");
        Require(field && field.gameObject.activeInHierarchy, id + " missing visual field.");
        var filters = geometry.Root.GetComponentsInChildren<MeshFilter>(true)
            .Where(f => f.sharedMesh && f.sharedMesh.name == "CSE middle distance").ToArray();
        Require(filters.Length == 1 && filters[0].transform == field &&
            field.parent == geometry.Root.transform && field.localPosition == Vector3.zero &&
            field.localRotation == Quaternion.identity && field.localScale == Vector3.one,
            id + " expected a single middle-distance mesh in track coordinates.");
        var renderer = field.GetComponent<MeshRenderer>();
        Require(renderer && renderer.enabled && field.GetComponentsInChildren<Renderer>(true).Length == 1 &&
            renderer.shadowCastingMode == ShadowCastingMode.Off && !renderer.receiveShadows,
            id + " visual field must have one active renderer and no shadow pass.");
        Require(field.GetComponentsInChildren<Collider>(true).Length == 0 &&
            field.GetComponentsInChildren<Rigidbody>(true).Length == 0 &&
            field.GetComponentsInChildren<Behaviour>(true).Length == 0,
            id + " visual field must contain no physics, lights or behaviours.");
        var material = renderer.sharedMaterial;
        Require(renderer.sharedMaterials.Length == 1 && material && material.shader &&
            material.shader.isSupported && material.HasProperty("_BaseMap") && material.GetTexture("_BaseMap"),
            id + " missing or unsupported middle-distance material.");
        var mesh = filters[0].sharedMesh;
        Require(mesh.isReadable && mesh.subMeshCount == 1 && mesh.GetTopology(0) == MeshTopology.Triangles,
            id + " preview requires one readable triangle submesh.");
        var vertices = mesh.vertices;
        var triangles = mesh.triangles;
        var box = mesh.bounds;
        Require(triangles.Length > 8 * 3 && triangles.Length <= 18000 * 3 &&
            mesh.uv.Length == vertices.Length && box.size.y > 0 &&
            box.min.x < bounds.minX && box.min.z < bounds.minZ &&
            box.max.x > bounds.maxX && box.max.z > bounds.maxZ,
            id + " invalid visual field coverage, UVs or triangle budget.");
        box.Expand(.01f); // Allow for roundoff when reconstructing extrema from centre and size.
        foreach (var p in vertices)
        {
            if (float.IsNaN(p.x) || float.IsNaN(p.y) || float.IsNaN(p.z) ||
                float.IsInfinity(p.x) || float.IsInfinity(p.y) || float.IsInfinity(p.z) ||
                !box.Contains(p))
                throw new InvalidOperationException(id + " invalid field vertex " + p);
        }

        // Rebuild the course envelope from the installed package, independent of the generator.
        var pit = data.raceFeatures?.pitLane;
        var normals = new Vector3[32];
        var limit = new float[normals.Length];
        for (int k = 0; k < normals.Length; k++)
        {
            float angle = 2f * Mathf.PI * k / normals.Length;
            var n = normals[k] = new Vector3(Mathf.Cos(angle), 0, Mathf.Sin(angle));
            float Project(CircuitSuperExpand.TrackFormat.Point3 p) => p.x * n.x + p.z * n.z;
            float edge = data.centreline.Max(Project) + data.roadWidth * .5f;
            if (pit != null && pit.enabled)
                edge = Mathf.Max(edge, pit.points.Max(Project) + pit.width * .5f);
            if (data.features.objects != null)
                foreach (var prop in data.features.objects)
                    if (prop?.kind == "barrier") edge = Mathf.Max(edge, Project(prop.position));
            if (data.features.recoveryLoops != null)
                foreach (var loop in data.features.recoveryLoops)
                    foreach (var point in loop.points) edge = Mathf.Max(edge, Project(point));
            limit[k] = edge + 5f;
        }
        for (int i = 0; i < triangles.Length; i += 3)
        {
            var a = vertices[triangles[i]];
            var b = vertices[triangles[i + 1]];
            var c = vertices[triangles[i + 2]];
            // The four original ground strips must stay entirely off the colliding apron.
            if (i < 8 * 3)
            {
                bool outside = (a.x <= bounds.minX && b.x <= bounds.minX && c.x <= bounds.minX) ||
                    (a.x >= bounds.maxX && b.x >= bounds.maxX && c.x >= bounds.maxX) ||
                    (a.z <= bounds.minZ && b.z <= bounds.minZ && c.z <= bounds.minZ) ||
                    (a.z >= bounds.maxZ && b.z >= bounds.maxZ && c.z >= bounds.maxZ);
                Require(outside, id + " base field overlaps the apron at triangle " + i / 3);
                continue;
            }
            // Prove separation for the whole triangle, not just the three vertices independently.
            bool separated = false;
            for (int k = 0; k < normals.Length; k++)
            {
                var n = normals[k];
                if (Vector3.Dot(a, n) >= limit[k] && Vector3.Dot(b, n) >= limit[k] &&
                    Vector3.Dot(c, n) >= limit[k])
                {
                    separated = true;
                    break;
                }
            }
            if (!separated)
                throw new InvalidOperationException(id + " field triangle " + i / 3 +
                    " violates the 5 m course clearance: " + a + ", " + b + ", " + c);
        }
        Debug.Log(id + " middle distance: " + vertices.Length + " vertices, " +
            triangles.Length / 3 + " triangles, one submesh, " + material.shader.name);
    }

    private static void CheckHorizon(string directory, string id, ProofSceneGeometry geometry,
        CircuitSuperExpand.TrackFormat.TrackData data)
    {
        // Camera locations are only used by this offline diagnostic.
        Vector3 position;
        float yaw;
        switch (id)
        {
            case "cse.hockenheim": position = new Vector3(3.2f, 4.08f, 83.58f); yaw = 21.35f; break;
            case "cse.phillip-island": position = new Vector3(2f, 6.5f, 126.9f); yaw = 2.5f; break;
            case "cse.zandvoort": position = new Vector3(3.6f, 6.5f, -113f); yaw = -73.5f; break;
            case "cse.astra-circuit": position = new Vector3(-228f, 4.2f, 143f); yaw = 271f; break;
            case "cse.barcelona": position = new Vector3(33f, 4.2f, -34f); yaw = 206f; break;
            case "cse.buenos-aires": position = new Vector3(24f, 4.2f, -60f); yaw = 185f; break;
            case "cse.hungaroring": position = new Vector3(205f, 4.2f, 129f); yaw = 27f; break;
            case "cse.indianapolis-road": position = new Vector3(74f, 4.2f, -123f); yaw = 262f; break;
            case "cse.interlagos": position = new Vector3(-146.4f, 6.5f, -132.4f); yaw = -70.9f; break;
            case "cse.jmg-faenza": position = new Vector3(10f, 4.2f, -152f); yaw = 36f; break;
            case "cse.monza-2": position = new Vector3(130f, 4.2f, 168f); yaw = 224f; break;
            case "cse.track.20b4c410cb60": position = new Vector3(-149f, 4.2f, -55f); yaw = 343f; break;
            case "cse.nurburgring-gp": position = new Vector3(-35f, 4.2f, 203f); yaw = 261f; break;
            case "cse.road-america": position = new Vector3(136f, 4.2f, -93f); yaw = 211f; break;
            case "cse.silverstone": position = new Vector3(-37f, 4.2f, 159f); yaw = 273f; break;
            case "cse.watkins-glen": position = new Vector3(21.3f, 6.5f, 79.1f); yaw = 54.9f; break;
            default: return;
        }
        CheckMiddleDistance(id, geometry, data);
        var bounds = data.features.groundBounds;
        bool originalArt = id == "cse.hockenheim";
        string prefix = Path.Combine(directory, id + "-horizon-");
        var dome = geometry.Root.transform.Find("Distant landscape and cloudy sky");
        Require(dome && dome.gameObject.activeInHierarchy && !dome.GetComponent<Collider>(), "No visual horizon.");
        var renderer = dome.GetComponent<MeshRenderer>();
        var atlas = renderer.sharedMaterial.GetTexture("_BaseMap") as Texture2D;
        Require(atlas && atlas.name == id + " panorama" && !atlas.isReadable
            && atlas.width == (originalArt ? 8192 : 4096) && atlas.height == 256
            && atlas.wrapModeU == TextureWrapMode.Repeat && atlas.wrapModeV == TextureWrapMode.Clamp
            && atlas.mipmapCount > 1, id + " panorama missing or incorrectly sampled.");
        var mesh = dome.GetComponent<MeshFilter>().sharedMesh;
        var p = mesh.vertices;
        var uv = mesh.uv;
        Require(renderer.shadowCastingMode == ShadowCastingMode.Off && !renderer.receiveShadows &&
            dome.GetComponentsInChildren<Light>().Length == 0, "Backdrop must not light or shadow the circuit.");
        for (int row = 0; row < 4; row++)
        {
            int end = p.Length - 5 + row;
            Require(p[row] == p[end] && uv[row].x == (originalArt ? 0 : 1) && uv[end].x == (originalArt ? 1 : 0) &&
                    uv[row].y == uv[end].y, "Open panorama seam.");
        }
        var centre = new Vector3((bounds.minX + bounds.maxX) * .5f, 0, (bounds.minZ + bounds.maxZ) * .5f);
        float clearance = Vector2.Distance(new Vector2(bounds.minX, bounds.minZ),
            new Vector2(centre.x, centre.z)) + 90f;
        for (int i = 0; i < p.Length - 5; i += 4)
        {
            var mid = (p[i] + p[i+4]) * .5f - centre;
            Require(mid.x*mid.x + mid.z*mid.z > clearance*clearance && p[i].y < 0 && p[i+1].y > 0,
                id + " panorama clearance.");
        }
        Debug.Log(id + " panorama " + atlas.width + "x" + atlas.height + ", " +
            atlas.mipmapCount + " levels, " + renderer.sharedMaterial.shader.name);
        var origin = geometry.WorldOrigin;
        // Eight overlapping views from inside the circuit.
        for (int i = 0; i < 8; i++)
        {
            var heading = Quaternion.Euler(0, 45 * i, 0) * Vector3.forward;
            WriteFrame(prefix + i + ".png", origin + centre + Vector3.up * 14, heading, 0, 36);
        }
        position += origin;
        var direction = Quaternion.Euler(0, yaw, 0) * Vector3.forward;
        Action<ScriptableRenderContext, Camera> benchmark = null;
        if (Environment.GetEnvironmentVariable("CSE_FIELD_BENCHMARK") == "1" &&
            (id == "cse.buenos-aires" || id == "cse.hockenheim" ||
             id == "cse.phillip-island" || id == "cse.hungaroring"))
            benchmark = (context, camera) => BenchmarkField(id, geometry, context, camera);
        WriteFrame(prefix + "approach.png", position, direction, 0, 18, benchmark: benchmark);
        var original = renderer.sharedMaterial.GetColor("_BaseColor");
        var field = geometry.Root.transform.Find("Distant grass continuation").GetComponent<MeshRenderer>().sharedMaterial;
        var apron = geometry.Root.transform.Find("Grass apron - proof only").GetComponent<MeshRenderer>().sharedMaterial;
        var day = field.GetColor("_BaseColor");
        var apronDay = apron.GetColor("_BaseColor");
        Require(field != apron && field.GetTag("CSEMiddleDistance", false, "") == "Exterior",
            id + " expected an independent exterior material.");
        var lighting = new RaceDaylightView(default, 3, 0, id);
        var grade = AccessTools.Method(typeof(RaceDaylightView), "Grade");
        var key = Shader.GetGlobalVector("_CSETrackKeyLight");
        var power = Shader.GetGlobalFloat("_CSETrackLightPower");
        try
        {
            foreach (int hour in new[] { 8, 12, 18, 22 })
            {
                grade.Invoke(lighting, new object[] { hour * 60f });
                if (hour <= 18) Require(field.GetColor("_BaseColor") == day, id + " changed daytime field.");
                WriteFrame(prefix + "hour-" + hour + ".png", position, direction, 0, 18);
            }
            var night = field.GetColor("_BaseColor");
            Require(night.r < .40f && night.g < .50f && night.b < .75f && night.b > night.g && night.g > night.r
                && night.r > .05f && night.a == day.a, id + " exterior should be dim and cool at night.");
            foreach (float minute in new[] { 1140f, 1200f, 1440f, 1770f, 1830f, 1890f, 2160f, 2760f })
            {
                grade.Invoke(lighting, new object[] { minute });
                float fade = DayPlan.FloodlightPower(minute);
                Require(field.GetColor("_BaseColor") == Color.Lerp(day, night, fade)
                    && Shader.GetGlobalFloat("_CSETrackLightPower") == fade && apron.GetColor("_BaseColor") == apronDay,
                    id + " incorrect exterior transition or changed apron at minute " + minute);
            }
            if (id == "cse.barcelona")
            {
                // The synchronous preview never yields to LateUpdate between grading and rendering.
                // Run the actual lamp controller at midnight for matched views towards T10.
                var lamps = geometry.Root.GetComponents<MonoBehaviour>()
                    .Single(b => b && b.GetType().Name == "CircuitFloodlights");
                var sync = AccessTools.Method(lamps.GetType(), "LateUpdate");
                try
                {
                    grade.Invoke(lighting, new object[] { 0f });
                    sync.Invoke(lamps, null);
                    Require(field.GetColor("_BaseColor") == night && geometry.Root.GetComponentsInChildren<Light>()
                        .Any(l => l.enabled && l.type == LightType.Spot && l.intensity > 0),
                        "Barcelona midnight requires active floodlights and a dark exterior.");
                    var eye = origin + new Vector3(91.4f, 3.4f, 64.9f);
                    var look = Quaternion.Euler(7, 207, 0) * Vector3.forward;
                    foreach (bool updated in new[] { false, true })
                    {
                        field.SetColor("_BaseColor", updated ? night : day);
                        var label = updated ? "after" : "before";
                        WriteFrame(prefix + "t10-" + label + ".png", eye, look, 0, 58);
                        WriteFrame(prefix + "floodlit-" + label + ".png", position, direction, 0, 18);
                    }
                }
                finally
                {
                    Shader.SetGlobalFloat("_CSETrackLightPower", 0);
                    sync.Invoke(lamps, null);
                }
            }
        }
        finally
        {
            lighting.Restore();
            Shader.SetGlobalVector("_CSETrackKeyLight", key);
            Shader.SetGlobalFloat("_CSETrackLightPower", power);
        }
        Require(renderer.sharedMaterial.GetColor("_BaseColor") == original, "Panorama tint was not restored.");
        Require(field.GetColor("_BaseColor") == day && apron.GetColor("_BaseColor") == apronDay,
            id + " exterior or apron was not restored.");
        Debug.Log(id + " exterior daylight checks passed.");
    }

    // Time the same offscreen scene and camera with each version of the exterior field.
    // Synchronous readback includes driver/GPU wait, so these are paired render costs, not race FPS.
    private static void BenchmarkField(string id, ProofSceneGeometry geometry,
        ScriptableRenderContext context, Camera camera)
    {
        var field = geometry.Root.transform.Find("Distant grass continuation");
        var filter = field.GetComponent<MeshFilter>();
        var renderer = field.GetComponent<MeshRenderer>();
        var currentMesh = filter.sharedMesh;
        var currentMaterial = renderer.sharedMaterial;
        var apron = geometry.Root.transform.Find("Grass apron - proof only").GetComponent<MeshRenderer>();
        var previous = RenderTexture.active;
        var target = camera.targetTexture;
        Mesh baseline = null;
        Material paint = null;
        Texture2D pixel = null;
        try
        {
            // Recreate the prior four outer strips, including the original grass shader channels.
            baseline = new Mesh();
            var positions = currentMesh.vertices.Take(16).ToArray();
            baseline.vertices = positions;
            baseline.triangles = currentMesh.triangles.Take(24).ToArray();
            baseline.colors = Enumerable.Repeat(Color.white, positions.Length).ToArray();
            baseline.tangents = Enumerable.Repeat(new Vector4(1, 0, 0, 1), positions.Length).ToArray();
            baseline.uv = positions.Select(p => new Vector2(p.x, p.z)).ToArray();
            baseline.RecalculateNormals();
            baseline.RecalculateBounds();
            paint = new Material(apron.sharedMaterial);
            if (id == "cse.hockenheim")
            {
                paint.SetColor("_BaseColor", new Color(.515f, .316f, .183f));
                paint.SetColor("_BaseColor2", new Color(.464f, .290f, .172f));
            }
            else
            {
                var light = paint.GetColor("_BaseColor");
                var dark = paint.GetColor("_BaseColor2");
                paint.SetColor("_BaseColor", Color.Lerp(dark, light, .60f));
                paint.SetColor("_BaseColor2", Color.Lerp(dark, light, .40f));
            }
            pixel = new Texture2D(1, 1, TextureFormat.RGB24, false);
            var sample = new Rect(target.width / 2, target.height / 2, 1, 1);
            const int warmups = 4, count = 16;
            var prior = new double[count];
            var current = new double[count];
            double Measure(bool useCurrent)
            {
                filter.sharedMesh = useCurrent ? currentMesh : baseline;
                renderer.sharedMaterial = useCurrent ? currentMaterial : paint;
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                UniversalRenderPipeline.RenderSingleCamera(context, camera);
                context.Submit();
                RenderTexture.active = target;
                pixel.ReadPixels(sample, 0, 0, false);
                return (System.Diagnostics.Stopwatch.GetTimestamp() - start) *
                    1000d / System.Diagnostics.Stopwatch.Frequency;
            }
            // Alternate which version renders first in each pair to balance order effects.
            for (int i = -warmups; i < count; i++)
            {
                bool currentFirst = (i & 1) != 0;
                double first = Measure(currentFirst);
                double second = Measure(!currentFirst);
                if (i < 0) continue;
                prior[i] = currentFirst ? second : first;
                current[i] = currentFirst ? first : second;
            }
            double Median(double[] times)
            {
                Array.Sort(times);
                return (times[count / 2 - 1] + times[count / 2]) * .5d;
            }
            double before = Median(prior), after = Median(current);
            Debug.Log(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "CSE field benchmark {0} {1}x{2} warmupPairs={3} samplePairs={4} " +
                "baselineMedianMs={5:F4} currentMedianMs={6:F4} deltaMs={7:F4} syncPixels=1",
                id, target.width, target.height, warmups, count, before, after, after - before));
        }
        finally
        {
            filter.sharedMesh = currentMesh;
            renderer.sharedMaterial = currentMaterial;
            RenderTexture.active = previous;
            if (pixel) Object.Destroy(pixel);
            if (paint) Object.Destroy(paint);
            if (baseline) Object.Destroy(baseline);
        }
    }

    private static bool SkipNativeRaceBootstrap(ref IEnumerator __result)
    {
        __result = Enumerable.Empty<object>().GetEnumerator();
        return false;
    }

    private static void CheckSelector(string directory)
    {
        var catalogue = Object.FindObjectOfType<CatalogueExperimentPlugin>();
        // Match the production catalogue. The installation can retain test ovals
        // which are never registered for player selection or given map previews.
        var retired = AccessTools.Method(typeof(CatalogueExperimentPlugin), "IsRetiredCircuit");
        var ids = TrackPackageReader.InstalledIds()
            .Where(id => !(bool)retired.Invoke(null, new object[] { id })).ToArray();
        var stock = TrackDescriptors.All.Single(track => track.name == "dirt-oval-track");
        var root = new GameObject("Native screenshot connector check", typeof(RectTransform));
        var connector = root.AddComponent<TrackScreenshotDisplayConnector>();
        connector.screenshotImage = root.AddComponent<Image>();
        connector.cyclePeriod = 3f;
        var dayField = AccessTools.Field(typeof(StandalonePlugin), "localDay");
        var originalDay = dayField.GetValue(null);
        try
        {
            AccessTools.Method(typeof(CatalogueExperimentPlugin), "RegisterAliases").Invoke(catalogue, new object[] { ids, false });
            var custom = TrackDescriptors.All.Where(track => ids.Contains(track.name)).ToArray();
            var preview = connector.screenshotImage;
            var native = new GameObject("Native inset", typeof(RectTransform), typeof(Image), typeof(MinimapDisplayConnector));
            native.transform.SetParent(root.transform, false);
            var map = native.GetComponent<MinimapDisplayConnector>();
            map.minimapImage = native.GetComponent<Image>();
            var race = new GameObject("Practice and GP event", typeof(RectTransform), typeof(Image), typeof(RaceConfigurationDisplayConnector));
            race.transform.SetParent(root.transform, false);
            var eventPanel = race.GetComponent<RaceConfigurationDisplayConnector>();
            eventPanel.trackThumbnail = race.GetComponent<Image>();
            var day = DaySettings.MenuDefaults(null);
            dayField.SetValue(null, day);
            foreach (var track in custom)
            {
                var frames = track.namedPaths[0].showcaseImages;
                if (frames.Length == 1) continue;
                Require(frames[0].texture.name.EndsWith(track.name + ".jpg") &&
                    (frames[1].texture.name.EndsWith(track.name + ".map.png") || frames[1] == track.namedPaths[0].minimapImage),
                    "Expected a photograph followed by a route card for " + track.name);
                connector.Display(track, 0);
                map.Display(track, 0);
                eventPanel.Display(new RaceConfigurationWithRoute { track = track });
                Require(!map.minimapImage.enabled, "Do not show two outline layers.");
                foreach (var panel in new[] { preview, eventPanel.trackThumbnail })
                {
                    var inset = panel.transform.Find("Circuit outline").GetComponent<Image>();
                    Require(panel.overrideSprite == frames[0] && inset.enabled && !inset.raycastTarget &&
                        inset.sprite == track.namedPaths[0].minimapImage, "Photo and plain route first for " + track.name);
                    TickPreview(panel, 2.9f);
                    Require(panel.overrideSprite == frames[0], "Keep the photo for three seconds.");
                    TickPreview(panel, .2f);
                    Require(panel.overrideSprite == frames[1] && !inset.enabled, "Full map without duplicate inset.");
                    TickPreview(panel, 3f);
                    Require(panel.overrideSprite == frames[0] && inset.enabled, "Return to the photo.");
                    TickPreview(panel, 3f);
                }
                bool review = track.name == "cse.buenos-aires" || track.name == "cse.monza-2" || track.name == "cse.monaco";
                foreach (int time in review ? DaySettings.PreviewTimes : new[] { 0 })
                {
                    day.start = time;
                    TickPreview(preview, 0f);
                    Require(preview.overrideSprite.texture.name.EndsWith(track.name + "." + time + ".jpg"),
                        "Time change must immediately show " + track.name + " at " + time);
                }
                day.start = -1;
                TickPreview(preview, 0f);
                Require(preview.overrideSprite == frames[0], "Random restores the default shot.");
                TickPreview(preview, 3f);
                if (review && Environment.GetEnvironmentVariable("CSE_SELECTION_PREVIEW_VERIFY_ONLY") == "1")
                {
                    if (track.name == "cse.monaco")
                        Require(frames[1].texture.name.EndsWith("cse.monaco.map.png"), "Expected the numbered Monaco card.");
                    var panels = track.name == "cse.buenos-aires" ? directory : Path.Combine(directory, track.name);
                    Directory.CreateDirectory(panels);
                    CaptureMenuFrames(panels, track, day);
                }
            }
            eventPanel.Display(new RaceConfigurationWithRoute { track = stock });
            map.Display(stock, 0);
            Require(map.minimapImage.enabled && eventPanel.trackThumbnail.sprite == stock.namedPaths[0].showcaseImages[0],
                "Stock inset and event artwork restored.");
            int count = custom.Count(track => track.namedPaths[0].showcaseImages.Length == 2);
            if (count != 0)
            {
                CheckPreviewBounds(connector, custom.First(track => track.namedPaths[0].showcaseImages.Length == 2), stock);
                connector.Display(stock, 0);
                Require(connector.cyclePeriod == 3f && !connector.screenshotImage.preserveAspect,
                    "Stock selection restores native preview settings.");
            }
            File.WriteAllText(Path.Combine(directory, "circuit-preview-selector.json"), new JObject
            {
                ["status"] = "passed",
                ["circuitsWithTwoFrames"] = count, ["slideSeconds"] = 3,
                ["clockSamples"] = new JArray(DaySettings.PreviewTimes),
                ["fitAspectRatios"] = count == 0 ? new JArray() : new JArray("4:3", "16:9", "21:9", "32:9", "screen edges")
            }.ToString());
        }
        finally
        {
            AccessTools.Method(typeof(CatalogueExperimentPlugin), "RemoveAlias").Invoke(catalogue, null);
            dayField.SetValue(null, originalDay);
            Object.Destroy(root);
        }
    }

    // Exercise the real event connector, including the oversized image behind the
    // vehicle screen's portrait mask. Save the rendered artwork for visual review.
    private static void CaptureMenuFrames(string directory, TrackDescriptor track, DaySettings day)
    {
        var root = new GameObject("Selection camera canvas", typeof(Canvas));
        root.GetComponent<Canvas>().renderMode = RenderMode.ScreenSpaceOverlay;
        var mask = new GameObject("Track frame", typeof(RectTransform), typeof(RectMask2D));
        var viewport = (RectTransform)mask.transform;
        viewport.SetParent(root.transform, false);
        var panel = new GameObject("Track thumbnail", typeof(RectTransform), typeof(Image), typeof(RaceConfigurationDisplayConnector));
        panel.transform.SetParent(viewport, false);
        var connector = panel.GetComponent<RaceConfigurationDisplayConnector>();
        var image = connector.trackThumbnail = panel.GetComponent<Image>();
        try
        {
            connector.Display(new RaceConfigurationWithRoute { track = track });
            foreach (int time in new[] { -1, 540, 840, 1050, 1110, 0 })
            {
                day.start = time;
                bool narrow = time == -1 || time == 0;
                viewport.sizeDelta = narrow ? new Vector2(520, 550) : new Vector2(860, 588);
                image.rectTransform.sizeDelta = narrow ? new Vector2(885, 605) : viewport.sizeDelta;
                Canvas.ForceUpdateCanvases();
                TickPreview(image, 0);
                SavePanel(viewport, Path.Combine(directory, time < 0 ? "preview-default.png" : $"preview-{time}.png"));
            }
            TickPreview(image, 3.1f);
            SavePanel(viewport, Path.Combine(directory, "preview-map.png"));
        }
        finally
        {
            day.start = -1;
            root.SetActive(false);
            Object.Destroy(root);
        }
    }

    // Batch-mode camera rendering skips overlay canvases. Draw the actual UI meshes
    // and their modifiers into a target the size of the masked area instead.
    private static void SavePanel(RectTransform viewport, string filename)
    {
        Canvas.ForceUpdateCanvases();
        int w = (int)viewport.rect.width, h = (int)viewport.rect.height;
        var target = RenderTexture.GetTemporary(w, h, 24, RenderTextureFormat.ARGB32);
        var output = new Texture2D(w, h, TextureFormat.RGB24, false);
        var previous = RenderTexture.active;
        var mesh = new Mesh();
        var material = new Material(Graphic.defaultGraphicMaterial);
        var populate = AccessTools.Method(typeof(Image), "OnPopulateMesh", new[] { typeof(VertexHelper) });
        GL.PushMatrix();
        try
        {
            RenderTexture.active = target;
            GL.Clear(true, true, new Color(.04f,.06f,.12f));
            GL.LoadPixelMatrix(-w / 2f, w / 2f, -h / 2f, h / 2f);
            foreach (var layer in viewport.GetComponentsInChildren<Image>().Where(i => i.enabled))
            {
                using (var vertices = new VertexHelper())
                {
                    populate.Invoke(layer, new object[] { vertices });
                    foreach (var effect in layer.GetComponents<MonoBehaviour>().OfType<IMeshModifier>())
                        if (((Behaviour)effect).enabled) effect.ModifyMesh(vertices);
                    vertices.FillMesh(mesh);
                }
                material.mainTexture = layer.mainTexture;
                material.SetPass(0);
                Graphics.DrawMeshNow(mesh, viewport.worldToLocalMatrix * layer.transform.localToWorldMatrix);
            }
            output.ReadPixels(new Rect(0, 0, w, h), 0, 0);
            var pixels = output.GetPixels32();
            Require(pixels.Any(c => c.r > 100), "No visible preview in " + filename);
            File.WriteAllBytes(filename, output.EncodeToPNG());
        }
        finally
        {
            GL.PopMatrix();
            RenderTexture.active = previous;
            RenderTexture.ReleaseTemporary(target);
            Object.Destroy(mesh);
            Object.Destroy(material);
            Object.Destroy(output);
        }
    }
    private static void TickPreview(Image image, float seconds)
    {
        var fit = image.GetComponents<MonoBehaviour>().Single(b => b.enabled && b.GetType().Name == "SelectionPreviewFit");
        AccessTools.Method(fit.GetType(), "Refresh").Invoke(fit, new object[] { seconds });
    }

    private static void CheckPreviewBounds(TrackScreenshotDisplayConnector connector, TrackDescriptor custom, TrackDescriptor stock)
    {
        var canvasObject = new GameObject("Preview fit regression canvas", typeof(Canvas));
        var canvas = canvasObject.GetComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        var frame = new GameObject("Clipped preview frame", typeof(RectTransform), typeof(Image), typeof(Mask));
        var frameRect = (RectTransform)frame.transform;
        frameRect.SetParent(canvas.transform, false);
        var viewport = new GameObject("Padded preview viewport", typeof(RectTransform), typeof(RectMask2D));
        var viewportRect = (RectTransform)viewport.transform;
        viewportRect.SetParent(frameRect, false);
        viewport.GetComponent<RectMask2D>().padding = new Vector4(7, 9, 11, 13);
        var image = connector.screenshotImage;
        var imageRect = image.rectTransform;
        imageRect.SetParent(viewportRect, false);
        imageRect.sizeDelta = new Vector2(600, 400);

        try
        {
            connector.Display(stock, 0);
            connector.Display(custom, 0);
            var fit = image.GetComponents<MonoBehaviour>().OfType<IMeshModifier>().Single(effect => ((Behaviour)effect).enabled);
            var populate = AccessTools.Method(typeof(Image), "OnPopulateMesh", new[] { typeof(VertexHelper) });
            foreach (var width in new[] { 240f, 320f, 420f, 640f })
            {
                frameRect.sizeDelta = new Vector2(width, 180);
                viewportRect.sizeDelta = frameRect.sizeDelta;
                imageRect.anchoredPosition = new Vector2(34, -51);
                Canvas.ForceUpdateCanvases();
                TickPreview(image, 0f);
                // A just-released stock/custom transition can leave a disabled child
                // waiting for Unity's end-of-frame destruction.
                var outline = image.GetComponentsInChildren<Image>().Single(i => i.name == "Circuit outline"
                    && i.enabled && i.transform.parent == image.transform).rectTransform;
                var edge = viewportRect.InverseTransformPoint(outline.TransformPoint(outline.rect.xMax, outline.rect.yMin, 0));
                Require(edge.x <= viewportRect.rect.xMax - 11 && edge.y >= viewportRect.rect.yMin + 9
                    && edge.x > 0 && edge.y < 0, $"Route inset outside lower right: {edge} in {viewportRect.rect}.");
                TickPreview(image, 3f);
                CheckMesh(false);
                TickPreview(image, 3f);
            }
            frameRect.sizeDelta = new Vector2(480, 360);
            viewportRect.sizeDelta = frameRect.sizeDelta;
            // Keep the image partly visible while moving its right and top
            // edges beyond the display. This can happen after a window resize.
            frameRect.anchoredPosition = new Vector2(canvas.pixelRect.width * .5f - 100f, canvas.pixelRect.height * .5f - 100f);
            Canvas.ForceUpdateCanvases();
            TickPreview(image, 3f);
            CheckMesh(true);

            void CheckMesh(bool testScreen)
            {
                using (var mesh = new VertexHelper())
                {
                    populate.Invoke(image, new object[] { mesh });
                    var original = new UIVertex();
                    mesh.PopulateUIVertex(ref original, 0);
                    fit.ModifyMesh(mesh);
                    Require(mesh.currentVertCount == 4, "The full preview quad remains visible.");
                    var vertex = new UIVertex();
                    var min = new Vector2(float.PositiveInfinity, float.PositiveInfinity);
                    var max = new Vector2(float.NegativeInfinity, float.NegativeInfinity);
                    for (int i = 0; i < mesh.currentVertCount; i++)
                    {
                        mesh.PopulateUIVertex(ref vertex, i);
                        min = Vector2.Min(min, vertex.position);
                        max = Vector2.Max(max, vertex.position);
                        var world = imageRect.TransformPoint(vertex.position);
                        var local = viewportRect.InverseTransformPoint(world);
                        var bounds = viewportRect.rect;
                        Require(local.x >= bounds.xMin + 7f && local.y >= bounds.yMin + 9f
                            && local.x <= bounds.xMax - 11f && local.y <= bounds.yMax - 13f,
                            "All preview corners fit inside the padded native mask.");
                        if (testScreen)
                            Require(canvas.pixelRect.Contains(RectTransformUtility.WorldToScreenPoint(null, world)),
                                "All preview corners fit inside the visible screen.");
                    }
                    mesh.PopulateUIVertex(ref vertex, 0);
                    Require(vertex.uv0 == original.uv0 && Mathf.Abs((max.x - min.x) / (max.y - min.y) - 1.5f) < .001f,
                        "Fitting retains the original image UVs and aspect ratio.");
                }
            }
        }
        finally
        {
            imageRect.SetParent(null, false);
            Object.Destroy(canvasObject);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Fail(string directory, Exception error)
    {
        Debug.LogError(error);
        File.WriteAllText(Path.Combine(directory, "circuit-preview-capture.json"),
            new JObject { ["status"] = "failed", ["error"] = error?.ToString() }.ToString());
        Hooks.UnpatchSelf();
        Application.Quit(1);
    }

    private static void WriteFrame(string path, Vector3 focus, Vector3 forward, float distance, float horizonFov = 0,
        Cinemachine.CinemachineVirtualCamera preview = null, Action<ScriptableRenderContext, Camera> benchmark = null,
        bool supersample = false, float exposure = 0)
    {
        var root = new GameObject("Offscreen circuit showcase camera");
        var camera = root.AddComponent<Camera>();
        var request = new GameObject("Offscreen render request");
        var kick = request.AddComponent<Camera>();
        camera.enabled = false;
        kick.enabled = false;
        kick.cullingMask = 0;
        camera.cullingMask &= ~(1 << LayerMask.NameToLayer("Minimap"));
        int width = preview ? 1280 : 1200, height = preview ? 720 : 800;
        camera.aspect = (float)width / height;
        camera.fieldOfView = 46;
        camera.nearClipPlane = .3f;
        camera.farClipPlane = 1100f;
        camera.clearFlags = CameraClearFlags.Skybox;
        camera.backgroundColor = new Color(.37f, .62f, .77f);
        if (preview)
        {
            camera.transform.SetPositionAndRotation(preview.transform.position, preview.transform.rotation);
            camera.fieldOfView = preview.m_Lens.FieldOfView;
            camera.farClipPlane = preview.m_Lens.FarClipPlane;
        }
        else if (horizonFov > 0)
        {
            camera.transform.position = focus;
            camera.transform.rotation = Quaternion.LookRotation(forward) * Quaternion.Euler(1, 0, 0);
            camera.farClipPlane = 2000;
            camera.fieldOfView = horizonFov;
        }
        else
        {
            var side = Vector3.Cross(Vector3.up, forward);
            camera.transform.position = focus + distance * (-forward * .54f + side * .53f + Vector3.up * .66f);
            camera.transform.LookAt(focus + Vector3.up * 2);
        }
        var settings = root.AddComponent<UniversalAdditionalCameraData>();
        settings.renderPostProcessing = false;
        int scale = supersample ? 2 : 1;
        var target = RenderTexture.GetTemporary(width * scale, height * scale, 24, RenderTextureFormat.ARGB32);
        var resolved = supersample ? RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32) : null;
        var kickTarget = RenderTexture.GetTemporary(8, 8, 16);
        var image = new Texture2D(width, height, exposure > 0 ? TextureFormat.RGBA32 : TextureFormat.RGB24, false);
        var previous = RenderTexture.active;
        camera.targetTexture = target;
        kick.targetTexture = kickTarget;
        bool rendered = false;
        Exception failure = null;
        void Render(ScriptableRenderContext context, Camera[] cameras)
        {
            RenderPipelineManager.beginFrameRendering -= Render;
            try
            {
                UniversalRenderPipeline.RenderSingleCamera(context, camera);
                context.Submit();
                if (resolved) Graphics.Blit(target, resolved);
                RenderTexture.active = resolved ? resolved : target;
                image.ReadPixels(new Rect(0, 0, width, height), 0, 0);
                // A longer exposure for dark thumbnails, with a shoulder to retain
                // bright lamp highlights. This only touches the offline camera buffer.
                if (exposure > 0)
                {
                    var curve = new byte[256];
                    for (int i = 0; i < curve.Length; i++)
                        curve[i] = (byte)Mathf.RoundToInt(i * (1 + exposure) / (1 + exposure * i / 255f));
                    var pixels = image.GetPixels32();
                    for (int i = 0; i < pixels.Length; i++)
                    {
                        var c = pixels[i];
                        pixels[i] = new Color32(curve[c.r], curve[c.g], curve[c.b], 255);
                    }
                    image.SetPixels32(pixels);
                }
                File.WriteAllBytes(path, image.EncodeToPNG());
                // The frame callback is already detached. Reuse its context without calling Camera.Render again.
                benchmark?.Invoke(context, camera);
                rendered = true;
            }
            catch (Exception error) { failure = error; }
        }
        RenderPipelineManager.beginFrameRendering += Render;
        try
        {
            kick.Render();
            if (!rendered) throw new InvalidOperationException("Native scene camera did not render.", failure);
        }
        finally
        {
            RenderPipelineManager.beginFrameRendering -= Render;
            RenderTexture.active = previous;
            camera.targetTexture = null;
            kick.targetTexture = null;
            RenderTexture.ReleaseTemporary(target);
            if (resolved) RenderTexture.ReleaseTemporary(resolved);
            RenderTexture.ReleaseTemporary(kickTarget);
            Object.Destroy(image);
            Object.Destroy(root);
            Object.Destroy(request);
        }
    }
}
#endif
