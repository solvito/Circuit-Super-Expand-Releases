using System;
using System.IO;
using System.Runtime.CompilerServices;
using CircuitSuperstars;
using HarmonyLib;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // Replace the stock rolling and slide submissions on authored tarmac. The
    // native painter bakes these stamps into its existing fixed-size texture.
    internal sealed class PackageTyreMarks
    {
        private const int StampsPerFrame = 96;
        private const float StampSpacing = 0.40f;
        private const float MaxTrailStep = 2.6f;
        private const float BrushOpacity = 0.52f;
        private static readonly int PaintMapId = Shader.PropertyToID("_PaintMap");
        private static readonly int BrushOpacityId = Shader.PropertyToID("_Opacity");

        private static PackageTyreMarks active;
        private readonly PaintSurfaceManager painter;
        private readonly Collider road, pitRoad;
        private readonly ProofSceneGeometry geometry;
        private readonly Material originalBrush, skidBrush;
        private readonly Material fadeMaterial;
        private readonly Texture previousPaintMap;
        private readonly float originalBrushWidth;
        private ConditionalWeakTable<AutomobileSkidmarks, CarTrail> trails =
            new ConditionalWeakTable<AutomobileSkidmarks, CarTrail>();

        private int paintFrame = -1, frameStamps, peakStamps, totalStamps, cappedStamps;
        private int brakingSamples, slidingSamples;
        private int fadePasses;
        private readonly MarkPixels skids;
        private readonly float minX,maxZ,scale,radius;
        private RaceManager observed;
        private float lastClock,nextSample;
        private bool running;

        private PackageTyreMarks(PaintSurfaceManager painter, ProofSceneGeometry geometry)
        {
            this.painter = painter;
            this.geometry = geometry;
            road = geometry.RoadCollider;
            pitRoad = geometry.PitRoadCollider;
            originalBrush = painter.brushMaterial;
            skidBrush = new Material(originalBrush) { name = "CSE skid-mark brush" };
            skidBrush.SetFloat(BrushOpacityId, BrushOpacity);
            painter.brushMaterial = skidBrush;
            originalBrushWidth = painter.brushWorldSize;
            painter.brushWorldSize = 1.02f;
            AccessTools.DeclaredMethod(typeof(PaintSurfaceManager), "SetDimensions").Invoke(painter, null);
            previousPaintMap = Shader.GetGlobalTexture(PaintMapId);
            Shader.SetGlobalTexture(PaintMapId, painter.paintTexture);
            var fadeShader = Shader.Find("Hidden/Internal-Colored");
            if (fadeShader != null && fadeShader.isSupported)
            {
                fadeMaterial = new Material(fadeShader) { name = "CSE skid-mark fade" };
                fadeMaterial.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
                fadeMaterial.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                fadeMaterial.SetInt("_ZWrite", 0);
                fadeMaterial.SetInt("_ZTest", (int)UnityEngine.Rendering.CompareFunction.Always);
                fadeMaterial.SetInt("_Cull", (int)UnityEngine.Rendering.CullMode.Off);
            }
            int size=painter.paintTexture.width;
            skids=new MarkPixels(size);
            scale=size/painter.dimensions;
            radius=painter.brushWorldSize*scale*.5f;
            minX=painter.transform.position.x-painter.dimensions*.5f;
            maxZ=painter.transform.position.z+painter.dimensions*.5f;
        }

        internal static void Begin(ProofSceneGeometry geometry)
        {
            var painter = geometry.GroundPainter;
            active = painter != null && painter.brushMaterial != null && geometry.UsesTarmac
                ? new PackageTyreMarks(painter, geometry) : null;
        }

        internal static void End()
        {
            var current = active;
            active = null;
            if (current == null) return;
            FeatureLog.Source.LogInfo("Skid history: hold="+MarkLife.Hold+" laps, pixels="+current.skids.Count+
                ", fade batches="+current.fadePasses+", skipped submissions="+current.cappedStamps);
            if (current.painter != null)
            {
                if (current.painter.brushMaterial == current.skidBrush)
                {
                    current.painter.brushMaterial = current.originalBrush;
                    current.painter.brushWorldSize = current.originalBrushWidth;
                }
                if (Shader.GetGlobalTexture(PaintMapId) == current.painter.paintTexture)
                    Shader.SetGlobalTexture(PaintMapId, current.previousPaintMap);
            }
            UnityEngine.Object.Destroy(current.skidBrush);
            UnityEngine.Object.Destroy(current.fadeMaterial);
        }

        internal static object BenchmarkSummary()
        {
            var current = active;
            var texture = current?.painter != null ? current.painter.paintTexture : null;
            return texture == null ? null : new
            {
                current.totalStamps, current.peakStamps, current.cappedStamps,
                current.brakingSamples, current.slidingSamples, limitPerFrame = StampsPerFrame,
                current.fadePasses, brushWidth = current.painter.brushWorldSize,
                holdLaps=MarkLife.Hold, skidPixels=current.skids.Count, markTick=current.geometry.MarkTick,
                enabled = AppSettings.DrawTireMarks.Value, brushOpacity = BrushOpacity,
                paintMapBound = Shader.GetGlobalTexture(PaintMapId) == texture,
                textureWidth = texture.width, textureHeight = texture.height
            };
        }

        internal static void CaptureBenchmarkTexture(string path)
        {
            var current = active;
            var texture = current?.painter != null ? current.painter.paintTexture : null;
            if (texture == null || !texture.IsCreated()) return;

            var previous = RenderTexture.active;
            var capture = RenderTexture.GetTemporary(texture.width, texture.height, 0,
                RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            Texture2D pixels = null;
            try
            {
                Graphics.Blit(texture, capture);
                RenderTexture.active = capture;
                pixels = new Texture2D(capture.width, capture.height, TextureFormat.RGB24, false, true);
                pixels.ReadPixels(new Rect(0, 0, texture.width, texture.height), 0, 0, false);
                File.WriteAllBytes(path, pixels.EncodeToPNG());
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(capture);
                UnityEngine.Object.Destroy(pixels);
            }
        }

        [HarmonyPatch(typeof(AutomobileSkidmarks), nameof(AutomobileSkidmarks.AutomobilePhysicsUpdate))]
        internal static class WheelPaintPatch
        {
            private static bool Prefix(AutomobileSkidmarks __instance, float timeStep,
                AutomobileWheelsSetup wheelsSetup, bool isOptimizedPlayer)
            {
                var current = active;
                if (current == null) return true;
                // Native sand has no wheel emitter. Keep airborne dust independent
                // of the player's switch for painted tyre marks.
                bool marks=AppSettings.DrawTireMarks.Value;
                if ((marks || !isOptimizedPlayer) && current.painter != null)
                    current.Sample(__instance,wheelsSetup,isOptimizedPlayer,timeStep,marks && current.painter.isActiveAndEnabled);
                return false;
            }
        }

        [HarmonyPatch(typeof(PaintSurfaceManager), "DrawOnSurface")]
        internal static class FadePatch
        {
            private static void Prefix(PaintSurfaceManager __instance)
            {
                var current = active;
                if (current != null && ReferenceEquals(current.painter, __instance))
                    current.FadeOldMarks();
            }
        }

        private void UpdateLap()
        {
            var race=RaceManager.Instance;
            if(!race || race.LocalStageId==RaceStageID.Replay) return;
            float seconds=race.TimeSinceRaceStart;
            if(running && (observed!=race || seconds<lastClock-.5f || race.LocalStageId==RaceStageID.Countdown ||
                race.LocalStageId==RaceStageID.RaceOpening))
            {
                running=false;
                nextSample=0;
                trails=new ConditionalWeakTable<AutomobileSkidmarks,CarTrail>();
                skids.Clear();
                geometry.ClearTraces();
                var old=RenderTexture.active;
                RenderTexture.active=painter.paintTexture;
                GL.Clear(false,true,Color.black);
                RenderTexture.active=old;
            }
            if((race.LocalStageId!=RaceStageID.Racing && race.LocalStageId!=RaceStageID.RaceFinalizing)
                || seconds<nextSample) return;
            nextSample=seconds+.05f;
            lastClock=seconds;
            observed=race;
            running=true;
            var progress=RacerProgressManager.Instance;
            var gates=CircuitSuperstars.TrackData.DynamicTrackData.Checkpoints;
            if(!progress || gates==null || gates.Length==0 || gates[0]==null) return;
            int index=-1;
            foreach(var player in LocalPlayerManager.States)
            {
                if(player==null || player.Mode!=LocalPlayerMode.Joined) continue;
                index=progress.racingTeamIds.IndexOf(player.RacingTeamID);
                if(index>=0) break;
            }
            if(index<0) index=0; // Spectator or camera-only test.
            if(index>=progress.lapAdjustedCheckpoints.Count || index>=progress.timesOnProgressPath.Count) return;
            int gate=progress.lapAdjustedCheckpoints[index];
            if(gate<0) return;
            int i=gate%gates.Length;
            var last=gates[i];
            var next=gates[(i+1)%gates.Length];
            if(last==null || next==null) return;
            float lap=MarkLife.Progress(gate,gates.Length,gates[0].TimeOnProgressPath,
                last.TimeOnProgressPath,next.TimeOnProgressPath,progress.timesOnProgressPath[index].clampedTime);
            geometry.MarkTick=Math.Max(geometry.MarkTick,MarkLife.Tick(lap));
        }

        private void FadeOldMarks()
        {
            UpdateLap();
            if(skids.Count==0 || !fadeMaterial) return;
            var target=painter.paintTexture;
            if(!target || !target.IsCreated()) return;
            int count=skids.Sweep(geometry.MarkTick,8192);
            if(count==0) return;
            var previous=RenderTexture.active;
            RenderTexture.active=target;
            GL.PushMatrix();
            try
            {
                int size=target.width;
                GL.LoadPixelMatrix(0,size,size,0);
                if(!fadeMaterial.SetPass(0)) return;
                GL.Begin(GL.QUADS);
                for(int i=0;i<count;i++)
                {
                    var span=skids.Changes[i];
                    int x=span.Start%size,y=span.Start/size,end=x+span.End-span.Start;
                    GL.Color(new Color(0,0,0,span.Erase));
                    GL.Vertex3(x,y,0); GL.Vertex3(end,y,0);
                    GL.Vertex3(end,y+1,0); GL.Vertex3(x,y+1,0);
                }
                GL.End();
                fadePasses++;
            }
            finally
            {
                GL.PopMatrix();
                RenderTexture.active=previous;
            }
        }

        private void Sample(AutomobileSkidmarks car, AutomobileWheelsSetup setup, bool reducedEffects, float timeStep, bool marks)
        {
            int frame = Time.frameCount;
            if (frame != paintFrame)
            {
                paintFrame = frame;
                frameStamps = 0;
            }

            var trail = trails.GetOrCreateValue(car);
            float now = Time.fixedTime;
            if (marks && !reducedEffects)
                SampleAxle(setup.frontWheels, trail.Front, now, timeStep, true, true);
            SampleAxle(setup.rearWheels, trail.Rear, now, timeStep, false, marks);
        }

        private void SampleAxle(AutomobileWheel[] wheels, WheelTrail[] history, float now, float timeStep, bool front, bool marks)
        {
            for (int i = 0; i < wheels.Length && i < history.Length; i++)
            {
                var wheel = wheels[i];
                ref WheelTrail previous = ref history[i];
                var contact = wheel.HitCollider;
                if (!front && wheel.IsGrounded && contact != null)
                {
                    bool apron = ReferenceEquals(contact,geometry.ApronCollider);
                    bool paved = ReferenceEquals(contact,road) || ReferenceEquals(contact,pitRoad);
                    if ((apron || (paved && (marks || previous.Surface.Dirt>0))) && wheel.WheelLoadOverMass >= .35f)
                        geometry.TraceWheel(ref previous.Surface, wheel.HitPoint, now, apron, wheel.SlipAngle,marks);
                    else if (!apron && !paved && previous.Surface.Dirt > 0 && geometry.KerbRoot != null &&
                        contact.transform.parent == geometry.KerbRoot.transform)
                        previous.Surface.CrossKerb(wheel.HitPoint.x,wheel.HitPoint.z,now);
                }
                if (!marks || !wheel.IsGrounded || wheel.WheelLoadOverMass < 0.35f || ReferenceEquals(contact, null)
                    || (!ReferenceEquals(contact, road) && !ReferenceEquals(contact, pitRoad)))
                {
                    previous.Active = false;
                    previous.Contact = false;
                    continue;
                }

                float speed = Mathf.Abs(wheel.HitPointForwardSpeed);
                float brakeInput = wheel.inputs.brakeInput;
                float braking = 0f;
                if (brakeInput >= 0.65f && speed >= 8f)
                {
                    float underRotation = speed - Mathf.Abs(wheel.AngularVelocity * wheel.Radius);
                    braking = Mathf.InverseLerp(Mathf.Max(1.4f, speed * 0.12f), Mathf.Max(4f, speed * 0.36f), underRotation);
                    if (front && brakeInput >= 0.88f && previous.Contact && now - previous.ContactTime <= timeStep * 1.5f
                        && Mathf.Abs(wheel.SlipAngle) < 0.18f)
                    {
                        // Sustained heavy braking can scrub speed without a full lock.
                        float deceleration = (previous.Speed - speed) / timeStep;
                        previous.BrakeDeceleration = Mathf.Lerp(previous.BrakeDeceleration, deceleration, 0.25f);
                        braking = Mathf.Max(braking, Mathf.InverseLerp(12f, 22f, previous.BrakeDeceleration));
                    }
                    else previous.BrakeDeceleration = 0f;
                }
                else previous.BrakeDeceleration = 0f;
                previous.Contact = true;
                previous.Speed = speed;
                previous.ContactTime = now;

                float sliding = 0f;
                if (!front && Mathf.Abs(wheel.SlipAngle) >= 0.23f)
                {
                    float sidewaysSpeed = Mathf.Abs(Vector3.Dot(wheel.HitPointVelocity, wheel.HitPointSidewaysDir));
                    sliding = Mathf.InverseLerp(3.5f, 8f, sidewaysSpeed);
                }
                float intensity = Mathf.Max(braking, sliding) * Mathf.Clamp01(wheel.WheelLoadOverMass * 0.45f);
                if (!(intensity >= 0.12f))
                {
                    previous.Active = false;
                    continue;
                }

                Vector3 point = wheel.HitPoint;
                float opacity = braking >= sliding
                    ? Mathf.Lerp(0.55f, 1f, intensity) : Mathf.Lerp(0.28f, 0.72f, intensity);
                int count = 1;
                if (previous.Active && now - previous.Time <= timeStep * 1.5f)
                {
                    float dx = point.x - previous.Point.x, dz = point.z - previous.Point.z;
                    float distanceSquared = dx * dx + dz * dz;
                    if (distanceSquared < StampSpacing * StampSpacing)
                    {
                        previous.Time = now;
                        continue;
                    }
                    if (distanceSquared <= MaxTrailStep * MaxTrailStep)
                        count = Mathf.Min(3, Mathf.CeilToInt(Mathf.Sqrt(distanceSquared) / StampSpacing));
                }

                int emitted = Mathf.Min(count, StampsPerFrame - frameStamps);
                for (int stamp = 1; stamp <= emitted; stamp++)
                {
                    Vector3 position = count == 1 ? point : Vector3.Lerp(previous.Point, point, (float)stamp / count);
                    painter.AddStroke(position.x, position.z, opacity);
                    skids.Brush((position.x-minX)*scale,(maxZ-position.z)*scale,radius,geometry.MarkTick);
                }

                totalStamps += emitted;
                cappedStamps += count - emitted;
                frameStamps += emitted;
                if (frameStamps > peakStamps) peakStamps = frameStamps;
                if (emitted > 0)
                {
                    if (braking >= sliding) brakingSamples++;
                    else slidingSamples++;
                }
                // A dropped stroke, a lost contact or a teleport must break the trail.
                previous.Active = emitted == count;
                previous.Point = point;
                previous.Time = now;
            }
        }

        private sealed class CarTrail
        {
            public CarTrail() { }
            internal readonly WheelTrail[] Front = new WheelTrail[2];
            internal readonly WheelTrail[] Rear = new WheelTrail[2];
        }

        private struct WheelTrail
        {
            internal SurfaceTrace Surface;
            internal bool Active;
            internal bool Contact;
            internal Vector3 Point;
            internal float Time;
            internal float ContactTime, Speed, BrakeDeceleration;
        }
    }
}
