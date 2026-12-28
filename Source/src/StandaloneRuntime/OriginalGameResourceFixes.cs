using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using FMOD;
using CircuitSuperstars;
using CircuitSuperstars.ImpactExt;
using CircuitSuperstars.ImpactExt.Interactions;
using FMOD.Studio;
using HarmonyLib;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    // Installed only after StandalonePlugin has verified the original assembly's
    // SHA-256 and live MVID. These hooks repair ownership, not simulation rules.
    internal static class OriginalGameResourceFixes
    {
        private static readonly AccessTools.FieldRef<VehicleEngineEffects, EventInstance> Backfire =
            AccessTools.FieldRefAccess<VehicleEngineEffects, EventInstance>("backFireEventInstance");
        private static readonly AccessTools.FieldRef<VehicleEngineEffects, bool> PlayingBackfire =
            AccessTools.FieldRefAccess<VehicleEngineEffects, bool>("playingBackFire");
        private static readonly AccessTools.FieldRef<RaceUI, EventInstance> RaceMusic =
            AccessTools.FieldRefAccess<RaceUI, EventInstance>("musicEventInstance");
        private static readonly AccessTools.FieldRef<PreviewRenderBase, RenderTexture> PreviewTexture =
            AccessTools.FieldRefAccess<PreviewRenderBase, RenderTexture>("renderTexture");
        private static readonly AccessTools.FieldRef<PreviewRenderBase, bool> PreviewInitialized =
            AccessTools.FieldRefAccess<PreviewRenderBase, bool>("isInitialized");
        private static readonly AccessTools.FieldRef<CommentaryPlaybackManager, EventInstance> Commentary =
            AccessTools.FieldRefAccess<CommentaryPlaybackManager, EventInstance>("eventInstance");
        private static readonly AccessTools.FieldRef<VehicleEngineEffects, bool> DamageEnabled =
            AccessTools.FieldRefAccess<VehicleEngineEffects, bool>("damageParticleEnabled");
        private static readonly FieldInfo ReplayBuilder = AccessTools.Field(typeof(RecordedRace), "fileStringBuilder");
        private sealed class DamageDrain { public DamageDrain() { } internal IEnumerator Routine; }
        private static readonly ConditionalWeakTable<VehicleEngineEffects, DamageDrain> DamageDrains =
            new ConditionalWeakTable<VehicleEngineEffects, DamageDrain>();

        internal static void Install(Harmony harmony)
        {
            PatchIterator(harmony, typeof(VehicleEngineEffects), "BackFireCoroutine", nameof(BackfireCompletion));
            PatchIterator(harmony, typeof(RaceUI), "PreRaceCoroutine", nameof(ReplaceMusicStores));
            PatchIterator(harmony, typeof(RaceUI), "PostRaceDisplayCoroutine", nameof(ReplaceMusicStores));
            var skipSurfacePainting = AllowSurfacePainting() ? null : Hook(nameof(SkipSurfacePainting));
            harmony.Patch(RequiredMethod(typeof(PaintSurfaceManager), "CreateClearTexture"),
                prefix: skipSurfacePainting, finalizer: Hook(nameof(ReleaseClearTexture)));
            if (skipSurfacePainting != null)
                harmony.Patch(RequiredMethod(typeof(AutomobileSkidmarks), nameof(AutomobileSkidmarks.AutomobilePhysicsUpdate)),
                    prefix: skipSurfacePainting);
            harmony.Patch(RequiredMethod(typeof(PaintSurfaceManager), "OnDisable"),
                prefix: Hook(nameof(DisablePaintSurface)));
            harmony.Patch(RequiredMethod(typeof(PreviewRenderBase), "Init"),
                prefix: Hook(nameof(BeforePreviewInit)), postfix: Hook(nameof(AfterPreviewInit)));
            harmony.Patch(RequiredMethod(typeof(CommentaryPlaybackManager), "Play"),
                postfix: Hook(nameof(AfterCommentaryPlay)));
            harmony.Patch(RequiredMethod(typeof(VehicleEngineEffects), "DamageParticle"),
                prefix: Hook(nameof(UpdateDamageParticles)));
            harmony.Patch(RequiredMethod(typeof(VehicleEngineEffects), "AutomobileOnDisable"),
                postfix: Hook(nameof(DisableDamageParticles)));
            harmony.Patch(RequiredMethod(typeof(FMODInteractionResult), nameof(FMODInteractionResult.Process)),
                transpiler: Hook(nameof(ReleaseImpactOneShotAfterSetup)));
            harmony.Patch(RequiredMethod(typeof(RecordedRace), nameof(RecordedRace.ToFileStrings)),
                transpiler: Hook(nameof(SeparateReplayBuilders)), finalizer: Hook(nameof(ClearReplayBuilder)));
            PatchIterator(harmony, typeof(PitMember), "AttendGasolineAndDamage", nameof(ClearReleasedRefuel));
            harmony.Patch(RequiredMethod(typeof(PitMember), "AttendGasolineAndDamage"),
                postfix: Hook(nameof(CaptureRefuelIterator)));
            foreach (string method in new[] { "OnDisable", "DisablePitMember", "Attend", "SurroundCar", "StandBy", "BackToIdle" })
                harmony.Patch(RequiredMethod(typeof(PitMember), method), transpiler: Hook(nameof(CleanupBeforePitCancellation)));
        }

        private static HarmonyMethod Hook(string name)
        { return new HarmonyMethod(typeof(OriginalGameResourceFixes), name); }

        private static MethodInfo RequiredMethod(Type type, string name)
        { return AccessTools.DeclaredMethod(type, name) ?? throw new MissingMethodException(type.FullName, name); }

        private static void PatchIterator(Harmony harmony, Type type, string factory, string transpiler)
        {
            var attribute = RequiredMethod(type, factory).GetCustomAttribute<IteratorStateMachineAttribute>();
            if (attribute == null) throw new InvalidOperationException("Missing native iterator: " + factory);
            harmony.Patch(RequiredMethod(attribute.StateMachineType, "MoveNext"), transpiler: Hook(transpiler));
        }

        internal static IEnumerable<CodeInstruction> BackfireCompletion(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            var flag = AccessTools.Field(typeof(VehicleEngineEffects), "playingBackFire");
            int replaced = 0;
            for (int i = 1; i < code.Count; i++)
            {
                if (code[i].opcode != OpCodes.Stfld || !Equals(code[i].operand, flag)
                    || code[i - 1].opcode != OpCodes.Ldc_I4_0) continue;
                // Keep this instruction's branch labels and exception markers.
                code[i].opcode = OpCodes.Call;
                code[i].operand = RequiredMethod(typeof(OriginalGameResourceFixes), nameof(FinishBackfire));
                replaced++;
            }
            if (replaced != 1) throw new InvalidOperationException("Unexpected backfire completion IL: " + replaced);
            return code;
        }

        internal static IEnumerable<CodeInstruction> ReplaceMusicStores(IEnumerable<CodeInstruction> instructions,
            MethodBase __originalMethod)
        {
            var code = new List<CodeInstruction>(instructions);
            var field = AccessTools.Field(typeof(RaceUI), "musicEventInstance");
            int expected = __originalMethod.DeclaringType.Name.StartsWith("<PreRaceCoroutine>", StringComparison.Ordinal) ? 2
                : __originalMethod.DeclaringType.Name.StartsWith("<PostRaceDisplayCoroutine>", StringComparison.Ordinal) ? 6 : 0;
            int replaced = 0;
            foreach (var instruction in code)
            {
                if (instruction.opcode != OpCodes.Stfld || !Equals(instruction.operand, field)) continue;
                instruction.opcode = OpCodes.Call;
                instruction.operand = RequiredMethod(typeof(OriginalGameResourceFixes), nameof(ReplaceRaceMusic));
                replaced++;
            }
            if (expected == 0 || replaced != expected)
                throw new InvalidOperationException("Unexpected race music IL: " + replaced + "/" + expected);
            return code;
        }

        internal static void FinishBackfire(VehicleEngineEffects owner, bool playing)
        {
            // Native code yields one more frame AFTER setting this flag false.
            // Releasing on MoveNext=false would risk releasing the NEXT backfire.
            ref EventInstance sound = ref Backfire(owner);
            if (sound.isValid()) sound.release();
            sound.clearHandle();
            PlayingBackfire(owner) = playing;
        }

        internal static void ReplaceRaceMusic(RaceUI owner, EventInstance next)
        {
            ref EventInstance previous = ref RaceMusic(owner);
            StopAndRelease(ref previous);
            previous = next;
        }

        internal static void StopAndRelease(ref EventInstance sound)
        {
            if (sound.isValid())
            {
                sound.stop(STOP_MODE.ALLOWFADEOUT);
                sound.release();
            }
            sound.clearHandle();
        }

        internal static IEnumerable<CodeInstruction> ReleaseImpactOneShotAfterSetup(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            var setParameter = RequiredMethod(typeof(EventInstance), "setParameterByID");
            var sound = AccessTools.Field(typeof(FMODInteractionResult), "eventInstance");
            var data = AccessTools.Field(typeof(FMODInteractionResult), nameof(FMODInteractionResult.OriginalCSupData));
            int setup = -1;
            for (int i = 0; i < code.Count; i++)
            {
                if (!code[i].Calls(setParameter)) continue;
                if (setup != -1) throw new InvalidOperationException("Multiple native impact audio setup sites.");
                setup = i;
            }
            if (sound?.FieldType != typeof(EventInstance) || data?.FieldType != typeof(CSupInteractionData?)
                || setup < 0 || setup + 2 >= code.Count || code[setup + 1].opcode != OpCodes.Pop
                || code[setup + 2].opcode != OpCodes.Ret)
                throw new InvalidOperationException("Unexpected native impact audio setup.");

            // Process is a value-type instance method. These field addresses refer
            // to the original receiver, including when ImpactManager calls a boxed result.
            code.InsertRange(setup + 2, new[] {
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldflda, sound),
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldflda, data),
                new CodeInstruction(OpCodes.Call, RequiredMethod(typeof(OriginalGameResourceFixes), nameof(ReleaseImpactOneShot)))
            });
            return code;
        }

        internal static void ReleaseImpactOneShot(ref EventInstance sound, in CSupInteractionData? data)
        {
            // ImpactManager never disposes collision one-shots (type 0). FMOD
            // plays a released one-shot to completion. Slide/roll keep their owner.
            if (data?.InteractionType != 0) return;
            if (sound.isValid()) sound.release();
            sound.clearHandle();
        }

        internal static IEnumerable<CodeInstruction> SeparateReplayBuilders(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            var constructor = typeof(StringBuilder).GetConstructor(Type.EmptyTypes);
            var clear = RequiredMethod(typeof(StringBuilder), nameof(StringBuilder.Clear));
            if (ReplayBuilder?.FieldType != typeof(StringBuilder) || !ReplayBuilder.IsStatic
                || !ReplayBuilder.IsDefined(typeof(ThreadStaticAttribute), false) || code.Count < 5
                || code[0].opcode != OpCodes.Ldsfld || !Equals(code[0].operand, ReplayBuilder)
                || (code[1].opcode != OpCodes.Brtrue && code[1].opcode != OpCodes.Brtrue_S)
                || code[1].operand == null
                || code[2].opcode != OpCodes.Newobj || !Equals(code[2].operand, constructor)
                || code[3].opcode != OpCodes.Stsfld || !Equals(code[3].operand, ReplayBuilder))
                throw new InvalidOperationException("Unexpected native replay builder initialization.");

            int loads = 0, clears = 0, header = -1;
            for (int i = 0; i < code.Count; i++)
            {
                if (Equals(code[i].operand, ReplayBuilder))
                {
                    if (code[i].opcode == OpCodes.Ldsfld) loads++;
                    else if (i != 3) throw new InvalidOperationException("Unexpected native replay builder field access.");
                }
                if (!code[i].Calls(clear)) continue;
                if (i == 0 || i + 1 >= code.Count || code[i - 1].opcode != OpCodes.Ldsfld
                    || !Equals(code[i - 1].operand, ReplayBuilder) || code[i + 1].opcode != OpCodes.Pop)
                    throw new InvalidOperationException("Unexpected native replay builder clear.");
                if (++clears == 2) header = i - 1;
            }
            if (loads != 10 || clears != 3) throw new InvalidOperationException("Unexpected native replay builder layout.");

            // Mono's StringBuilder.Clear preserves capacity and can allocate
            // another full-sized array. Replace the body buffer before writing the header.
            code[header].opcode = OpCodes.Newobj;
            code[header].operand = constructor;
            code[header + 1].opcode = OpCodes.Stsfld;
            code[header + 1].operand = ReplayBuilder;
            code[header + 2].opcode = OpCodes.Nop;
            code[header + 2].operand = null;
            return code;
        }

        internal static void ClearReplayBuilder()
        { ReplayBuilder.SetValue(null, null); }

        internal static bool AllowSurfacePainting()
        {
            // Headless physics still queues native tyre marks. Drawing them
            // repeatedly retries the unavailable paint texture allocation.
            return !Application.isBatchMode || SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Null;
        }

        private static bool SkipSurfacePainting() { return false; }

        private static void ReleaseClearTexture(ref Texture2D ___whiteMap)
        {
            var texture = ___whiteMap;
            ___whiteMap = null;
            if (texture != null) UnityEngine.Object.Destroy(texture);
        }

        internal static bool DisablePaintSurface(PaintSurfaceManager __instance)
        {
            // The original method only calls Release, including when the native
            // asset was already destroyed during scene/application teardown.
            if (__instance.paintTexture != null) __instance.paintTexture.Release();
            return false;
        }

        private static void BeforePreviewInit(PreviewRenderBase __instance, out bool __state)
        { __state = PreviewInitialized(__instance); }

        private static void AfterPreviewInit(PreviewRenderBase __instance, bool __state)
        {
            if (__state || !PreviewInitialized(__instance)) return;
            var texture = PreviewTexture(__instance);
            if (texture == null) return;
            // A component owns the native texture for exactly the preview's
            // lifetime; no static dictionary can retain a destroyed scene.
            var lifetime = __instance.gameObject.AddComponent<OriginalGamePreviewTextureLifetime>();
            lifetime.Owner = __instance;
            lifetime.Texture = texture;
        }

        internal static void DestroyPreviewTexture(PreviewRenderBase owner, ref RenderTexture owned)
        {
            var texture = owned;
            owned = null;
            if (texture == null) return;
            if (RenderTexture.active == texture) RenderTexture.active = null;
            // A Unity-destroyed component can still own these managed fields.
            if (!ReferenceEquals(owner, null))
            {
                if (owner.previewCamera != null && owner.previewCamera.targetTexture == texture)
                    owner.previewCamera.targetTexture = null;
                if (owner.previewRenderDisplay != null && owner.previewRenderDisplay.texture == texture)
                    owner.previewRenderDisplay.texture = null;
                if (PreviewTexture(owner) == texture)
                {
                    PreviewTexture(owner) = null;
                    PreviewInitialized(owner) = false;
                }
            }
            texture.Release();
            UnityEngine.Object.Destroy(texture);
        }

        private static void AfterCommentaryPlay(CommentaryPlaybackManager __instance)
        {
            if (Commentary(__instance).isValid()
                && __instance.GetComponent<OriginalGameCommentaryLifetime>() == null)
                __instance.gameObject.AddComponent<OriginalGameCommentaryLifetime>().Owner = __instance;
        }

        internal static void DestroyCommentary(CommentaryPlaybackManager owner)
        {
            if (!ReferenceEquals(owner, null)) StopAndRelease(ref Commentary(owner));
        }

        internal static bool UpdateDamageParticles(VehicleEngineEffects __instance, AutomobileCondition condition,
            ParticleController ___damageParticleController, int ___damageParamHash, ref bool ___damageParticleEnabled)
        {
            var controller = ___damageParticleController;
            if (controller == null || controller.particle == null) return false;
            var drain = DamageDrains.GetOrCreateValue(__instance);
            float amount = 1f - condition.BodyHealth;
            if (amount > 0f)
            {
                if (drain.Routine != null)
                {
                    __instance.StopCoroutine(drain.Routine);
                    drain.Routine = null;
                    controller.particle.Play();
                }
                if (!___damageParticleEnabled)
                {
                    controller.gameObject.SetActive(true);
                    controller.particle.Play();
                    ___damageParticleEnabled = true;
                }
                controller.SetParameter(___damageParamHash, amount);
            }
            else if (___damageParticleEnabled && drain.Routine == null)
            {
                drain.Routine = DrainDamageParticles(__instance, controller, drain);
                // Store the IEnumerator BEFORE StartCoroutine, which may run it
                // to completion synchronously when no particles remain alive.
                __instance.StartCoroutine(drain.Routine);
            }
            return false;
        }

        private static IEnumerator DrainDamageParticles(VehicleEngineEffects owner, ParticleController controller, DamageDrain drain)
        {
            controller.particle.Stop();
            while (controller != null && controller.particle != null && controller.particle.IsAlive())
                yield return null;
            if (controller != null) controller.gameObject.SetActive(false);
            DamageEnabled(owner) = false;
            drain.Routine = null;
        }

        internal static void DisableDamageParticles(VehicleEngineEffects __instance,
            ParticleController ___damageParticleController, ref bool ___damageParticleEnabled)
        {
            DamageDrain drain;
            if (DamageDrains.TryGetValue(__instance, out drain) && drain.Routine != null)
            {
                __instance.StopCoroutine(drain.Routine);
                drain.Routine = null;
            }
            ___damageParticleEnabled = false;
            if (___damageParticleController != null) ___damageParticleController.gameObject.SetActive(false);
        }

        private static void CaptureRefuelIterator(PitMember __instance, IEnumerator __result)
        {
            var lifetime = __instance.GetComponent<OriginalGameRefuelLifetime>()
                ?? __instance.gameObject.AddComponent<OriginalGameRefuelLifetime>();
            lifetime.ReleaseCurrent();
            lifetime.Iterator = __result;
            FieldInfo found = null;
            foreach (var field in __result.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                if (field.FieldType == typeof(EventInstance) && field.Name.StartsWith("<refuelSound>", StringComparison.Ordinal))
                {
                    if (found != null) throw new InvalidOperationException("Ambiguous native refuel handle.");
                    found = field;
                }
            lifetime.SoundField = found ?? throw new MissingFieldException("Native refuel iterator sound.");
        }

        internal static IEnumerable<CodeInstruction> ClearReleasedRefuel(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            var release = RequiredMethod(typeof(EventInstance), "release");
            int replaced = 0;
            foreach (var instruction in code)
                if (instruction.Calls(release))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = RequiredMethod(typeof(OriginalGameResourceFixes), nameof(ReleaseRefuel));
                    replaced++;
                }
            if (replaced != 2) throw new InvalidOperationException("Unexpected native refuel releases: " + replaced);
            return code;
        }

        internal static RESULT ReleaseRefuel(ref EventInstance sound)
        {
            RESULT result = sound.release();
            sound.clearHandle();
            return result;
        }

        internal static IEnumerable<CodeInstruction> CleanupBeforePitCancellation(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            var stop = RequiredMethod(typeof(MonoBehaviour), "StopAllCoroutines");
            int replaced = 0;
            foreach (var instruction in code)
                if (instruction.Calls(stop))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = RequiredMethod(typeof(OriginalGameResourceFixes), nameof(StopPitCoroutines));
                    replaced++;
                }
            if (replaced != 1) throw new InvalidOperationException("Unexpected native pit cancellation sites: " + replaced);
            return code;
        }

        internal static void StopPitCoroutines(MonoBehaviour owner)
        {
            var lifetime = owner.GetComponent<OriginalGameRefuelLifetime>();
            if (lifetime != null) lifetime.ReleaseCurrent();
            owner.StopAllCoroutines();
        }
    }

    internal sealed class OriginalGamePreviewTextureLifetime : MonoBehaviour
    {
        internal PreviewRenderBase Owner;
        internal RenderTexture Texture;
        private void OnDestroy()
        { OriginalGameResourceFixes.DestroyPreviewTexture(Owner, ref Texture); Owner = null; }
    }

    internal sealed class OriginalGameCommentaryLifetime : MonoBehaviour
    {
        internal CommentaryPlaybackManager Owner;
        private void OnDestroy()
        { OriginalGameResourceFixes.DestroyCommentary(Owner); Owner = null; }
    }

    internal sealed class OriginalGameRefuelLifetime : MonoBehaviour
    {
        internal object Iterator;
        internal FieldInfo SoundField;
        internal void ReleaseCurrent()
        {
            if (Iterator == null || SoundField == null) return;
            var sound = (EventInstance)SoundField.GetValue(Iterator);
            // Clear the REAL iterator field first: native drive-away code calls
            // SurroundCar (cancelling itself) before checking this handle again.
            SoundField.SetValue(Iterator, default(EventInstance));
            OriginalGameResourceFixes.StopAndRelease(ref sound);
            Iterator = null;
            SoundField = null;
        }
        private void OnDestroy() { ReleaseCurrent(); }
    }
}
