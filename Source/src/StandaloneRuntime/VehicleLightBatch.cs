using System;
using System.Collections.Generic;
using CircuitSuperstars;
using UnityEngine;
using UnityEngine.Rendering;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public sealed partial class StandalonePlugin
    {
        private VehicleLightBatch vehicleLights;
        private RaceManager lightRace;
        internal static float LampMinutes => instance?.daylightView?.Minutes ?? -1;

        private void UpdateVehicleLights()
        {
            if (context == null || IsPrivateLiveServer || Application.isBatchMode || context.privateHeadlessClient) return;
            var race = RaceManager.Instance;
            if (!race || !ReferenceEquals(lightRace, race)) ReleaseVehicleLights();
            if (!race || race.EndCondition == null) return;
            try
            {
                if (ReferenceEquals(lightRace, null))
                {
                    lightRace = race;
                    string mode = Environment.GetEnvironmentVariable("CSE_VEHICLE_LIGHTS");
                    if (mode == "off") return;
                    var shader = Shader.Find("Hidden/Internal-Colored");
                    if (!shader || !shader.isSupported) return;
                    vehicleLights = new VehicleLightBatch(shader, mode == "profile");
                }
                vehicleLights?.Draw();
            }
            catch (Exception e)
            {
                ReleaseVehicleLights();
                lightRace = race;
                Logger.LogWarning("Vehicle lights disabled for this race: " + e.Message);
            }
        }

        private void ReleaseVehicleLights()
        {
            lightRace = null;
            if (vehicleLights == null) return;
            var batch = vehicleLights;
            vehicleLights = null;
            batch.Release();
            if (batch.Frames > 0) Logger.LogInfo(batch.Report());
        }
    }

    // One world-space mesh, additive lenses and surface-coloured beams.
    // Neither pass needs Light components, physics queries or shadow maps.
    internal sealed class VehicleLightBatch
    {
        private readonly struct Mount
        {
            internal readonly Vector3 Front, Rear;
            internal Mount(float x, float y, float z, float rx, float ry, float rz)
            {
                Front = new Vector3(x,y,z);
                Rear = new Vector3(rx,ry,rz);
            }
        }

        // Positive-X lens centres in the driving prefab's local space, mirrored
        // across the centreline. Leave single-seaters and unknown models alone.
        private static Mount Lookup(string id)
        {
            switch (id)
            {
                case "gt-panther": return new Mount(.73f,.68f,1.42f, .74f,.77f,-1.49f);
                case "gt-hyper": return new Mount(.75f,.64f,1.46f, .76f,.77f,-1.63f);
                case "prototype-conquest": return new Mount(.78f,.52f,1.37f, .77f,.53f,-1.78f);
                case "eurotruck-geiger": return new Mount(.94f,.65f,2.08f, .91f,.52f,-2.13f);
                case "eurotruck-camione": return new Mount(.93f,.68f,2.47f, .89f,.54f,-1.80f);
                case "4x4-agitator": return new Mount(.76f,1.13f,1.76f, .78f,1.06f,-1.89f);
                case "50s-gt-brusso": return new Mount(.62f,.60f,1.41f, .61f,.58f,-1.53f);
                case "bambino-cup-bambino": return new Mount(.68f,.82f,1.33f, .72f,.86f,-1.25f);
                case "rally-vost": return new Mount(.70f,.80f,1.27f, .74f,.82f,-1.34f);
                case "stock-car": return new Mount(.72f,.73f,1.66f, .74f,.80f,-1.97f);
                case "superlights-feather": return new Mount(.32f,.53f,1.12f, .69f,.51f,-1.24f);
                case "touring-road-rebel": return new Mount(.71f,.72f,1.52f, .72f,.76f,-1.65f);
                case "trans-am-generic": return new Mount(.71f,.69f,1.76f, .70f,.78f,-1.85f);
                case "top-gear-vehicle-nugget": return new Mount(.54f,.71f,1.22f, .55f,.76f,-1.44f);
                case "top-gear-vehicle-pickup": return new Mount(.68f,1.07f,1.12f, .68f,1.07f,-1.69f);
                default: return default;
            }
        }

        private static readonly int Power = Shader.PropertyToID("_CSETrackLightPower");
        private static readonly int FrontEmission = Shader.PropertyToID("_EmissionColor");
        private sealed class CarLights
        {
            internal Mount mount;
            internal Renderer[] bodies;
            internal bool dark;
        }
        private readonly Dictionary<AutomobilePipeline, CarLights> mounts = new Dictionary<AutomobilePipeline, CarLights>(24);
        private readonly Dictionary<Renderer, MaterialPropertyBlock> originals = new Dictionary<Renderer, MaterialPropertyBlock>(48);
        private readonly MaterialPropertyBlock dimmed = new MaterialPropertyBlock();
        private readonly List<Vector3> vertices = new List<Vector3>(300 * 24);
        // Float colours preserve the 30% front lens boost above white.
        private static readonly Color Headlight = new Color(1.30f, .94f * 1.30f, .78f * 1.30f, 1);
        private readonly List<Color> colors = new List<Color>(300 * 24);
        private readonly List<int> indices = new List<int>(1440 * 24);
        private readonly List<int> roadIndices = new List<int>(960 * 24);
        private readonly HeadlightSignals<AutomobilePipeline> switches = new HeadlightSignals<AutomobilePipeline>();
        // Cache topology across frames even when different lamp types are visible.
        private enum Block { Rear, Front, Beam }
        private readonly List<Block> blocks = new List<Block>(6 * 24);
        private int blockCount;
        private readonly Component circuit;
        private readonly Vector4[] origins = new Vector4[24], axes = new Vector4[24];
        private int uploadedBlocks;
        private bool layoutChanged;
        private readonly Mesh mesh = new Mesh { name = "Vehicle lamps and road beams" };
        private readonly GameObject root = new GameObject("CSE vehicle lights");
        private readonly MeshRenderer renderer;
        private readonly Material material, roadMaterial;
        private readonly bool profile;
        private long ticks, peak;
        private int activeFrames, maxVertices;
        internal int Frames { get; private set; }

        internal VehicleLightBatch(Shader shader, bool profile)
        {
            this.profile = profile;
            var lifetime = Type.GetType("CircuitSuperExpand.RuntimeIntegration.ProofSceneGeometryLifetime, CircuitSuperExpand.RuntimeIntegration");
            if (lifetime != null) circuit = UnityEngine.Object.FindObjectOfType(lifetime) as Component;
            mesh.MarkDynamic();
            material = new Material(shader) { renderQueue = (int)RenderQueue.Transparent + 2 };
            material.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
            material.SetInt("_DstBlend", (int)BlendMode.One);
            material.SetInt("_ZWrite", 0);
            material.SetInt("_ZTest", (int)CompareFunction.LessEqual);
            material.SetInt("_Cull", (int)CullMode.Off);
            root.AddComponent<MeshFilter>().sharedMesh = mesh;
            renderer = root.AddComponent<MeshRenderer>();
            // Destination + destination * beam. Preserve the grass texture
            // and hue even when the nose is on tarmac and the beam is not.
            roadMaterial = new Material(material);
            roadMaterial.SetInt("_SrcBlend", (int)BlendMode.DstColor);
            renderer.sharedMaterials = new[] { roadMaterial, material };
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            renderer.lightProbeUsage = LightProbeUsage.Off;
            renderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
            renderer.enabled = false;
        }

        internal void Release()
        {
            Shader.SetGlobalInt("_CSEBeamCount",0);
            foreach (var pair in originals)
                if (pair.Key) pair.Key.SetPropertyBlock(pair.Value);
            originals.Clear();
            UnityEngine.Object.Destroy(root);
            UnityEngine.Object.Destroy(mesh);
            UnityEngine.Object.Destroy(material);
            UnityEngine.Object.Destroy(roadMaterial);
        }

        // The native livery emits light independently of the added lens mesh.
        // Override only the front channel on this renderer, never the shared
        // livery, red _EmissionColor2 or the game's animated _BrakeLights.
        private void SetFrontEmission(CarLights lights, Renderer[] bodies, bool on)
        {
            if (lights.dark == !on && ReferenceEquals(lights.bodies, bodies)) return;
            if (lights.dark)
            {
                foreach (var body in lights.bodies)
                    if (body && originals.TryGetValue(body, out var previous))
                    {
                        body.SetPropertyBlock(previous);
                        originals.Remove(body);
                    }
            }
            lights.bodies = bodies;
            lights.dark = !on;
            if (on) return;
            foreach (var body in bodies)
            {
                if (!body || originals.ContainsKey(body)) continue;
                var native = body.sharedMaterial;
                if (!native || !native.HasProperty(FrontEmission) ||
                    !native.HasProperty(AutomobileRendererController.BrakeLightsID)) continue;
                body.GetPropertyBlock(dimmed);
                MaterialPropertyBlock previous = null;
                if (!dimmed.isEmpty)
                {
                    previous = new MaterialPropertyBlock();
                    body.GetPropertyBlock(previous);
                }
                originals.Add(body, previous);
                dimmed.SetColor(FrontEmission, Color.black);
                body.SetPropertyBlock(dimmed);
            }
        }

        internal byte Toggle(AutomobilePipeline car)
        {
            switches.Sync(StandalonePlugin.LampMinutes,Time.unscaledTime);
            return switches.Toggle(car);
        }

        internal void Flash(AutomobilePipeline car)
        {
            switches.Flash(car,Time.unscaledTime);
        }

        internal void SetRemote(AutomobilePipeline car, byte signal)
        {
            float now = Time.unscaledTime;
            switches.Sync(StandalonePlugin.LampMinutes,now);
            switches.Receive(car,signal,now);
        }

        internal string Report() => $"Vehicle lights: frames={Frames} drawn={activeFrames} maxVertices={maxVertices} " +
            $"meanCPU={ticks * 1000.0 / Stopwatch.Frequency / Frames:F4}ms peakCPU={peak * 1000.0 / Stopwatch.Frequency:F4}ms";

        internal void Draw()
        {
            long start = profile ? Stopwatch.GetTimestamp() : 0;
            float night = Mathf.Clamp01(Shader.GetGlobalFloat(Power));
            bool city = Shader.GetGlobalFloat("_CSECityReceivers") > .5f;
            int count = 0;
            float now=Time.unscaledTime;
            switches.Sync(StandalonePlugin.LampMinutes,now);
            bool circuitOn=switches.Automatic;
            vertices.Clear();
            colors.Clear();
            blockCount = 0;
            foreach (var pair in RacingTeamIDComponent.AutomobileRegistry)
            {
                var car = pair.Value;
                if (!car) continue;
                if (!mounts.TryGetValue(car, out var lights))
                {
                    if (!RacingTeamConfigurationManager.TryGetPlayingConfig(pair.Key, out var config)) continue;
                    mounts[car] = lights = new CarLights { mount = Lookup(config.vehicleDescriptorID) };
                }
                var mount = lights.mount;
                if (mount.Front.z == 0 || !car.rendererController) continue;
                var bodies = car.rendererController.carBodyRenderers;
                if (bodies == null) continue;
                // A brake lamp is a switch. Even a light pedal touch must
                // give the full daytime signal above the steady night tail.
                bool braking = car.playerInput && Mathf.Abs(car.playerInput.Brake) > 0f;
                bool headlights = switches.Read(car,now);
                SetFrontEmission(lights, bodies, headlights);
                if (!circuitOn && !headlights && !braking) continue;
                if (!Visible(bodies)) continue;
                var pose = car.transform.localToWorldMatrix;
                var right = pose.MultiplyVector(Vector3.right);
                var up = pose.MultiplyVector(Vector3.up);
                var forward = pose.MultiplyVector(Vector3.forward);
                var rear = new Color(1,.035f,.012f, braking ? 1f : .22f);
                for (int side = -1; side <= 1; side += 2)
                {
                    if (circuitOn || braking)
                    {
                        var tail = mount.Rear;
                        tail.x *= side;
                        Lens(pose.MultiplyPoint3x4(tail), right, up - forward * .65f, rear, braking);
                    }
                    if (!headlights) continue;
                    var pos = mount.Front;
                    pos.x *= side;
                    FrontLens(pose.MultiplyPoint3x4(pos), right, up + forward * .65f, Headlight);
                }
                if (headlights && car.wheelsSetup)
                {
                    var wheels = car.wheelsSetup.frontWheels;
                    float strength = .35f + .65f * night;
                    if (!city) Beams(wheels, pose, mount.Front, strength);
                    else if (count < origins.Length && wheels != null && wheels.Length >= 2 && wheels[0] && wheels[1])
                    {
                        bool a=wheels[0].IsGrounded, b=wheels[1].IsGrounded;
                        if (!a && !b) continue;
                        var ground = a && b ? (wheels[0].HitPoint + wheels[1].HitPoint)*.5f : wheels[a?0:1].HitPoint;
                        var nose = pose.MultiplyPoint3x4(new Vector3(0,0,mount.Front.z));
                        var axis = forward.normalized;
                        nose.y = ground.y + Vector3.Dot(nose-ground,axis)*axis.y;
                        origins[count] = new Vector4(nose.x,nose.y,nose.z,Mathf.Abs(mount.Front.x));
                        axes[count++] = new Vector4(axis.x,axis.y,axis.z,strength);
                    }
                }
            }
            if (count>0)
            {
                Shader.SetGlobalVectorArray("_CSEBeamOrigin",origins);
                Shader.SetGlobalVectorArray("_CSEBeamAxis",axes);
            }
            Shader.SetGlobalInt("_CSEBeamCount",count);
            bool draw = vertices.Count != 0;
            if (renderer.enabled != draw) renderer.enabled = draw;
            if (draw)
            {
                if (blockCount != uploadedBlocks || layoutChanged) mesh.Clear();
                mesh.SetVertices(vertices);
                mesh.SetColors(colors);
                if (blockCount != uploadedBlocks || layoutChanged)
                {
                    indices.Clear();
                    roadIndices.Clear();
                    int offset = 0;
                    for (int i = 0; i < blockCount; i++) offset += AddIndices(offset, blocks[i]);
                    // A faint additive component keeps very dark paint visible.
                    // Reuse the existing additive lens pass, including its depth test.
                    indices.AddRange(roadIndices);
                    mesh.subMeshCount = 2;
                    mesh.SetTriangles(roadIndices, 0, false);
                    mesh.SetTriangles(indices, 1, true);
                    uploadedBlocks = blockCount;
                    layoutChanged = false;
                }
                else mesh.RecalculateBounds();
            }
            if (!profile) return;
            long elapsed = Stopwatch.GetTimestamp() - start;
            ticks += elapsed;
            peak = Math.Max(peak, elapsed);
            Frames++;
            if (draw) activeFrames++;
            maxVertices = Math.Max(maxVertices, vertices.Count);
        }

        private static bool Visible(Renderer[] bodies)
        {
            if (bodies != null)
                foreach (var body in bodies)
                    if (body && body.enabled && body.isVisible) return true;
            return false;
        }

        private void Vertex(Vector3 point, Color color)
        {
            vertices.Add(point);
            colors.Add(color);
        }

        private static void Quad(List<int> indices, int a, int b, int c, int d)
        {
            indices.Add(a); indices.Add(b); indices.Add(c);
            indices.Add(a); indices.Add(c); indices.Add(d);
        }

        private void BeginBlock(Block type)
        {
            int i = blockCount++;
            if (i == blocks.Count) blocks.Add(type);
            else if (blocks[i] != type)
            {
                blocks[i] = type;
                layoutChanged = true;
            }
        }

        private int AddIndices(int i, Block type)
        {
            if (type == Block.Beam)
            {
                for (int row = 0; row < distances.Length - 1; row++)
                    for (int column = 0; column < Columns - 1; column++)
                    {
                        int j = i + row * Columns + column;
                        // Mirror diagonals so neither beam leans to one side.
                        if (column < Columns / 2)
                            Quad(roadIndices,j,j+1,j+Columns+1,j+Columns);
                        else Quad(roadIndices,j+1,j+Columns+1,j+Columns,j);
                    }
                return distances.Length * Columns;
            }
            if (type == Block.Front)
            {
                for (int k = 0; k < Sides; k++)
                {
                    int a = i+1+k, b = i+1+(k+1)%Sides;
                    indices.Add(i); indices.Add(a); indices.Add(b);
                    for (int ring = 0; ring < 2; ring++, a+=Sides, b+=Sides)
                        Quad(indices,a,b,b+Sides,a+Sides);
                }
                return 1 + 3 * Sides;
            }
            Quad(indices,i,i+1,i+2,i+3);
            for (int k = 0; k < 8; k++)
            {
                int a = i+k, b = k%4 == 3 ? a-3 : a+1;
                Quad(indices,a,b,b+4,a+4);
            }
            return 12;
        }

        private void Lens(Vector3 p, Vector3 x, Vector3 y, Color color, bool braking = false)
        {
            BeginBlock(Block.Rear);
            Ring(p, x * .112f, y * .055f, color);
            color.a *= braking ? .50f : .24f;
            Ring(p, x * .145f, y * .08f, color);
            color.a = 0;
            Ring(p, x * .37f, y * .26f, color);
        }

        private void Ring(Vector3 p, Vector3 x, Vector3 y, Color color)
        {
            Vertex(p-x-y,color); Vertex(p+x-y,color);
            Vertex(p+x+y,color); Vertex(p-x+y,color);
        }

        private const int Sides = 12;
        private static readonly Vector2[] circle = MakeCircle();
        private static Vector2[] MakeCircle()
        {
            var points = new Vector2[Sides];
            for (int i = 0; i < Sides; i++)
            {
                float angle = 2 * Mathf.PI * i / Sides;
                points[i] = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));
            }
            return points;
        }

        private void FrontLens(Vector3 p, Vector3 x, Vector3 y, Color color)
        {
            BeginBlock(Block.Front);
            Vertex(p, color);
            Oval(p, x*.112f, y*.055f, color);
            color.a = .24f;
            Oval(p, x*.145f, y*.08f, color);
            color.a = 0;
            Oval(p, x*.37f, y*.26f, color);
        }

        private void Oval(Vector3 p, Vector3 x, Vector3 y, Color color)
        {
            foreach (var v in circle) Vertex(p + x*v.x + y*v.y, color);
        }

        // Sample the longitudinal hotspot and lateral falloff once per profile.
        private static readonly float[] distances = { 0, .4f, .8f, 1.2f, 1.56f, 2.4f, 3.6f, 5, 6.5f, 8.5f, 10 };
        private static readonly float[] intensity = { 0, .16f, .52f, .87f, 1, .96f, .79f, .52f, .26f, .07f, 0 };
        private const int Columns = 9;
        private static readonly float[] falloff = { 0, .17f, .48f, .83f, 1, .83f, .48f, .17f, 0 };

        private void Beams(AutomobileWheel[] wheels, Matrix4x4 pose, Vector3 front, float strength)
        {
            if (wheels == null || wheels.Length < 2 || !wheels[0] || !wheels[1]) return;
            bool left = wheels[0].IsGrounded, rightContact = wheels[1].IsGrounded;
            if (!left && !rightContact) return;
            Vector3 normal, ground;
            float clearance;
            if (circuit)
            {
                // Package roads are flat at the circuit origin. Runoff is -10 cm,
                // patches +3 cm, and raised kerbs can tilt a wheel normal sharply.
                // Keep the whole footprint above these layers, even from grass.
                normal = Vector3.up;
                ground = circuit.transform.position;
                clearance = .135f;
            }
            else
            {
                normal = left && rightContact ? (wheels[0].HitNormal + wheels[1].HitNormal).normalized
                    : wheels[left ? 0 : 1].HitNormal;
                if (normal.y < .9f) return;
                ground = left && rightContact ? (wheels[0].HitPoint + wheels[1].HitPoint) * .5f
                    : wheels[left ? 0 : 1].HitPoint;
                clearance = .125f;
            }
            var ahead = Vector3.ProjectOnPlane(pose.MultiplyVector(Vector3.forward), normal).normalized;
            var right = Vector3.Cross(normal,ahead);
            float spacing = front.x;
            front.x = 0;
            Vector3 nose = pose.MultiplyPoint3x4(front);
            nose += normal * (clearance - Vector3.Dot(nose-ground,normal));
            for (int side = -1; side <= 1; side += 2)
            {
                BeginBlock(Block.Beam);
                var start = nose + right * (side * spacing);
                for (int row = 0; row < distances.Length; row++)
                {
                    float d = distances[row];
                    float width = .34f + d * (.21f - .005f * d);
                    var center = start + ahead * d;
                    var step = right * (width / (Columns / 2));
                    float power = strength * intensity[row];
                    for (int j = 0; j < Columns; j++)
                    {
                        float v = power * falloff[j];
                        Vertex(center + step * (j - Columns / 2), new Color(v,.97f*v,.85f*v,.025f));
                    }
                }
            }
        }
    }
}
