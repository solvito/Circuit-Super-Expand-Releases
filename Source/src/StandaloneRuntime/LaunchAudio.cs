using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection.Emit;
using FMOD;
using FMODUnity;
using HarmonyLib;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public sealed partial class StandalonePlugin
    {
        private bool launchAudioApplied;
        private bool benchmarkAudioVerified;
        private float nextLaunchAudioAttempt;

        public static bool IsBenchmarkAudioVerified() => instance?.benchmarkAudioVerified == true;

        private static bool DedicatedServerAudio => context.mode == "private-server"
            || context.mode == "admission-server" || context.mode == "server-probe";

        private static void InstallDedicatedServerAudio(Harmony harmony)
        {
            if (!DedicatedServerAudio) return;
            if (RuntimeManager.IsInitialized)
                throw new InvalidOperationException("FMOD initialized before dedicated server audio could be disabled.");

            harmony.Patch(AccessTools.Method(typeof(RuntimeManager), "Initialize"),
                transpiler: new HarmonyMethod(typeof(StandalonePlugin), nameof(UseSilentFmodOutput)));
        }

        private static IEnumerable<CodeInstruction> UseSilentFmodOutput(IEnumerable<CodeInstruction> instructions)
        {
            var platformOutput = AccessTools.Method(typeof(Platform), nameof(Platform.GetOutputType));
            bool replaced = false;
            foreach (var instruction in instructions)
            {
                if (!instruction.Calls(platformOutput))
                {
                    yield return instruction;
                    continue;
                }

                // Replace the platform output before Studio initializes its Core mixer.
                instruction.opcode = OpCodes.Pop;
                instruction.operand = null;
                yield return instruction;
                yield return new CodeInstruction(OpCodes.Ldc_I4, (int)OUTPUTTYPE.NOSOUND);
                replaced = true;
            }

            if (!replaced)
                throw new InvalidOperationException("Could not select silent FMOD output for the dedicated server.");
        }

        private static bool MuteCoreAudio(out float volume)
        {
            volume = -1f;
            FMOD.ChannelGroup group;
            bool muted;
            return RuntimeManager.CoreSystem.getMasterChannelGroup(out group) == RESULT.OK
                && group.setMute(true) == RESULT.OK && group.setVolume(0f) == RESULT.OK
                && group.getMute(out muted) == RESULT.OK && muted
                && group.getVolume(out volume) == RESULT.OK && volume == 0f;
        }

        private void ApplyLaunchAudio()
        {
            if (DedicatedServerAudio)
            {
                if (!launchAudioApplied && RuntimeManager.IsInitialized)
                {
                    if (RuntimeManager.CoreSystem.getOutput(out var output) != RESULT.OK || output != OUTPUTTYPE.NOSOUND)
                        throw new InvalidOperationException("Dedicated server FMOD output is not silent.");
                    Logger.LogInfo("Dedicated server audio disabled at startup (FMOD NOSOUND).");
                    launchAudioApplied = true;
                }
                return;
            }
            if((launchAudioApplied&&!context.aiBenchmarkMuted)||Application.isBatchMode||Time.unscaledTime<nextLaunchAudioAttempt)return;
            nextLaunchAudioAttempt=Time.unscaledTime+.25f;
            if (context.aiBenchmarkMuted)
            {
                // The verified standalone game's AudioManager disables Unity audio.
                // FMOD's Core master covers both the Studio mix and raw Core channels.
                benchmarkAudioVerified = MuteCoreAudio(out float coreVolume);
                if (!benchmarkAudioVerified)
                    throw new System.InvalidOperationException("Could not verify zero benchmark master volume.");
                if (launchAudioApplied) return;
                WriteAdmissionFile(Path.Combine(evidence,"launch-audio.json"),new{benchmarkMuted=true,masterVolume=coreVolume,
                    fmodCoreMasterMuted=true,musicVolumeIndex=0});
                Logger.LogInfo("Benchmark audio verified at zero on the FMOD Core master.");
                launchAudioApplied = true;
                return;
            }
            if(!RuntimeManager.IsInitialized)return;
            FMOD.Studio.Bus master;
            if(RuntimeManager.StudioSystem.getBus("bus:/",out master)!=RESULT.OK)return;
            float volume,finalVolume;
            if(master.setVolume(.25f)!=RESULT.OK)return;
            if(master.getVolume(out volume,out finalVolume)!=RESULT.OK)return;
            WriteAdmissionFile(Path.Combine(evidence,"launch-audio.json"),new{masterVolume=volume,finalMasterVolume=finalVolume,
                musicVolumeIndex=0,scope="Startup master volume 25%; native launch argument mutes music."});
            Logger.LogInfo("Startup master volume set to 25%; music muted by native launch preference.");
            launchAudioApplied=true;
        }
    }
}
