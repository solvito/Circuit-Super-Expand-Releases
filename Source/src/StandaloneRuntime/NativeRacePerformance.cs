using System;
using System.Collections.Generic;
using System.Diagnostics;
using CircuitSuperstars;
using HarmonyLib;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal static class NativeRacePerformance
    {
        private static readonly TimingWindow physics = new TimingWindow();
        private static readonly TimingWindow replayCapture = new TimingWindow();
        private static readonly TimingWindow replaySave = new TimingWindow();
        private static readonly TimingWindow fullCollection = new TimingWindow();

        internal static void Install(Harmony harmony)
        {
            PatchTiming(harmony, typeof(CSup_PhysicsUpdate), "ExecuteInternal", nameof(AfterPhysics));
            PatchTiming(harmony, typeof(RaceRecorderManager), nameof(RaceRecorderManager.PhysicsUpdate), nameof(AfterReplayCapture));
            PatchTiming(harmony, typeof(RecordedRaceDatabase), nameof(RecordedRaceDatabase.SaveRecording), nameof(AfterReplaySave));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(CSup_Update_BeforeMonoBehaviours), nameof(CSup_Update_BeforeMonoBehaviours.Execute)),
                transpiler: Hook(nameof(TimeFullCollection)));
        }

        private static HarmonyMethod Hook(string name)
        { return new HarmonyMethod(typeof(NativeRacePerformance), name); }

        private static void PatchTiming(Harmony harmony, Type owner, string method, string finish)
        {
            harmony.Patch(AccessTools.DeclaredMethod(owner, method), prefix: Hook(nameof(Start)), finalizer: Hook(finish));
        }

        private static void Start(out long __state) { __state = Stopwatch.GetTimestamp(); }
        private static void AfterPhysics(long __state) { physics.Observe(__state); }
        private static void AfterReplayCapture(long __state) { replayCapture.Observe(__state); }
        private static void AfterReplaySave(long __state) { replaySave.Observe(__state); }

        private static IEnumerable<CodeInstruction> TimeFullCollection(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            var collect = AccessTools.DeclaredMethod(typeof(GC), nameof(GC.Collect), Type.EmptyTypes);
            int calls = 0;
            foreach (var instruction in code)
                if (instruction.Calls(collect))
                {
                    instruction.operand = AccessTools.DeclaredMethod(typeof(NativeRacePerformance), nameof(CollectAndMeasure));
                    calls++;
                }
            if (calls != 1) throw new InvalidOperationException("Unexpected native full-collection call count: " + calls);
            return code;
        }

        private static void CollectAndMeasure()
        {
            long start = Stopwatch.GetTimestamp();
            try { GC.Collect(); }
            finally { fullCollection.Observe(start); }
        }

        internal static object TakeSample()
        {
            return new { physics = physics.TakeSample(), replayCapture = replayCapture.TakeSample(),
                replaySave = replaySave.TakeSample(), requestedFullGc = fullCollection.TakeSample() };
        }

        private sealed class TimingWindow
        {
            private int calls, peakFrame;
            private long totalTicks, peakTicks;

            internal void Observe(long start)
            {
                long elapsed = Stopwatch.GetTimestamp() - start;
                calls++;
                totalTicks += elapsed;
                if (elapsed <= peakTicks) return;
                peakTicks = elapsed;
                peakFrame = Time.frameCount;
            }

            internal object TakeSample()
            {
                var result = new { calls, totalMs = totalTicks * 1000d / Stopwatch.Frequency,
                    peakMs = peakTicks * 1000d / Stopwatch.Frequency, peakFrame = peakTicks == 0 ? (int?)null : peakFrame };
                calls = peakFrame = 0;
                totalTicks = peakTicks = 0;
                return result;
            }
        }
    }
}
