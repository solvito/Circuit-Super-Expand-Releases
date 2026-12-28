using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using CircuitSuperstars;
using FMOD;
using FMODUnity;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.SceneManagement;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public sealed partial class StandalonePlugin
    {
        private const int AudioEventLimit = 16;
        private const int AudioInstanceLimit = 256;
        private const int AudioPlaybackQueryLimit = 1024;
        private readonly PerformanceSampleHistory performanceHistory = new PerformanceSampleHistory();
        private readonly FrameTimingWindow performanceFrames = new FrameTimingWindow();
        private readonly FrameTimingWindow performanceRacingFrames = new FrameTimingWindow();
        private readonly FrameTimingWindow daylightFrames = new FrameTimingWindow();
        private readonly FrameTimingWindow fadeUpdateFrames = new FrameTimingWindow();
        private readonly FrameTimingWindow fadeSteadyFrames = new FrameTimingWindow();
        private readonly FrameTimingWindow poweredFrames = new FrameTimingWindow();
        private FrameTimingWindow previousLightWindow;
        private float previousLightPower;
        private readonly IntPtr[] audioInstances = new IntPtr[AudioInstanceLimit];
        private double performanceNextSample, performancePreviousFrame;
        private int performancePreviousGc0, performancePreviousGc1, performancePreviousGc2;
        private RaceManager performancePreviousFocusedRace;
        private LatestSnapshotWriter<PerformanceSampleHistory.PerformanceReport> performanceWriter;
        private volatile string performanceWriteError;
        private bool performanceObservationFailed;
        private static readonly FieldInfo ClockEstimator = AccessTools.Field(typeof(Mirror.NetworkTime), "_offset");
        private static readonly FieldInfo ClockOffsetMin = AccessTools.Field(typeof(Mirror.NetworkTime), "offsetMin");
        private static readonly FieldInfo ClockOffsetMax = AccessTools.Field(typeof(Mirror.NetworkTime), "offsetMax");
        private static int clockPongs, clockEstimatorReplacements, clockInvertedIntervals;

        private static void InstallPerformanceObservation(Harmony harmony)
        {
            if (ClockEstimator == null || ClockOffsetMin == null || ClockOffsetMax == null)
                throw new MissingFieldException("Unsupported native network clock fields.");
            var target = AccessTools.Method(typeof(Mirror.NetworkTime), "OnClientPong");
            if (target == null) throw new MissingMethodException("Native network clock pong handler.");
            // Observe estimator replacement without changing inputs, clock values,
            // packet contents, sample admission or smoothing.
            harmony.Patch(target, prefix: new HarmonyMethod(typeof(StandalonePlugin), nameof(BeforeClockPong)),
                postfix: new HarmonyMethod(typeof(StandalonePlugin), nameof(AfterClockPong)));
            try { NativeRacePerformance.Install(harmony); }
            catch (Exception error) { instance.Logger.LogWarning("Native race timing could not be fully installed: " + error.GetType().Name); }
        }

        private static void BeforeClockPong(out object __state)
        { __state = ClockEstimator.GetValue(null); }
        private static void AfterClockPong(object __state)
        {
            clockPongs++;
            if (!ReferenceEquals(__state, ClockEstimator.GetValue(null))) clockEstimatorReplacements++;
            if ((double)ClockOffsetMin.GetValue(null) > (double)ClockOffsetMax.GetValue(null)) clockInvertedIntervals++;
        }

        private sealed class FrameTimingWindow
        {
            private const int BucketsPerMillisecond = 4;
            private const int LastBucket = 64 * BucketsPerMillisecond;
            private readonly int[] buckets = new int[LastBucket + 1];
            public int Count { get; private set; }
            public double TotalMs { get; private set; }
            public double WorstMs { get; private set; }
            public int WorstIntervalEndingFrame { get; private set; }

            public void Add(double milliseconds, int endingFrame)
            {
                int bucket = (int)Math.Min(LastBucket, milliseconds * BucketsPerMillisecond);
                buckets[bucket]++;
                Count++;
                TotalMs += milliseconds;
                if (milliseconds <= WorstMs) return;
                WorstMs = milliseconds;
                WorstIntervalEndingFrame = endingFrame;
            }

            private int FramesAtLeast(int milliseconds)
            {
                int count = 0;
                for (int i = milliseconds * BucketsPerMillisecond; i <= LastBucket; i++) count += buckets[i];
                return count;
            }

            private double? Percentile(double fraction)
            {
                if (Count == 0) return null;
                int rank = (int)Math.Ceiling(Count * fraction), count = 0;
                for (int i = 0; i < LastBucket; i++)
                {
                    count += buckets[i];
                    if (count >= rank) return Math.Min(WorstMs, (i + 1d) / BucketsPerMillisecond);
                }
                return LastBucket / (double)BucketsPerMillisecond;
            }

            public object Snapshot()
            {
                return new {
                    frames = Count, seconds = TotalMs / 1000, meanMs = Count == 0 ? (double?)null : TotalMs / Count,
                    p50Ms = Percentile(0.50), p95Ms = Percentile(0.95), p99Ms = Percentile(0.99), worstMs = WorstMs,
                    worstIntervalEndingFrame = Count == 0 ? (int?)null : WorstIntervalEndingFrame,
                    framesAtLeast8Ms = FramesAtLeast(8), framesAtLeast12Ms = FramesAtLeast(12),
                    framesAtLeast16Ms = FramesAtLeast(16), framesAtLeast25Ms = FramesAtLeast(25), framesAtLeast50Ms = FramesAtLeast(50)
                };
            }

            public int SlowFrames { get { return FramesAtLeast(50); } }

            public void Reset()
            {
                Array.Clear(buckets, 0, buckets.Length);
                Count = 0;
                WorstIntervalEndingFrame = 0;
                TotalMs = WorstMs = 0;
            }
        }

        private struct AudioEventCount
        {
            public FMOD.Studio.EventDescription Description;
            public int Count;
        }

        private object ObserveAudio()
        {
            if (!RuntimeManager.IsInitialized) return null;
            FMOD.Studio.Bank[] banks;
            RESULT bankResult = RuntimeManager.StudioSystem.getBankList(out banks);
            int eventCount = 0, instanceCount = 0, uniqueInstanceCount = 0, failedQueries = 0;
            var liveEvents = new List<AudioEventCount>();
            var seen = new HashSet<IntPtr>();
            if (bankResult == RESULT.OK && banks != null)
                foreach (var bank in banks)
                {
                    FMOD.Studio.EventDescription[] events;
                    if (bank.getEventList(out events) != RESULT.OK || events == null) { failedQueries++; continue; }
                    eventCount += events.Length;
                    foreach (var description in events)
                    {
                        int count;
                        if (description.getInstanceCount(out count) != RESULT.OK) { failedQueries++; continue; }
                        instanceCount += count;
                        if (count > 0 && seen.Add(description.handle))
                        {
                            uniqueInstanceCount += count;
                            liveEvents.Add(new AudioEventCount { Description = description, Count = count });
                        }
                    }
                }
            liveEvents.Sort((a, b) => b.Count.CompareTo(a.Count));
            int totalBudget = AudioPlaybackQueryLimit;
            int detailCount = Math.Min(liveEvents.Count, AudioEventLimit);
            var details = new object[detailCount];
            for (int i = 0; i < detailCount; i++) details[i] = ObserveAudioEvent(liveEvents[i], ref totalBudget);
            int allocated, peak;
            RESULT memoryResult = FMOD.Memory.GetStats(out allocated, out peak);
            return new { bankResult = bankResult.ToString(), loadedBanks = banks == null ? 0 : banks.Length,
                eventCount, instanceCount, uniqueInstanceCount, failedQueries, memoryResult = memoryResult.ToString(),
                allocatedBytes = memoryResult == RESULT.OK ? (int?)allocated : null,
                peakAllocatedBytes = memoryResult == RESULT.OK ? (int?)peak : null,
                liveEventDescriptions = liveEvents.Count, liveEventsOmitted = liveEvents.Count - detailCount,
                playbackQueryLimit = AudioPlaybackQueryLimit, perEventPlaybackQueryLimit = AudioInstanceLimit, topEvents = details };
        }

        private object ObserveAudioEvent(AudioEventCount entry, ref int totalBudget)
        {
            string path;
            if (entry.Description.getPath(out path) != RESULT.OK)
            {
                GUID id;
                if (entry.Description.getID(out id) == RESULT.OK) path = ((Guid)id).ToString();
            }
            int count = 0, stopped = 0, nonStopped = 0, failedPlaybackQueries = 0;
            int capacity = Math.Min(totalBudget, Math.Min(entry.Count, audioInstances.Length));
            RESULT? listResult = null;
            if (capacity > 0)
            {
                Array.Clear(audioInstances, 0, capacity);
                int returned;
                listResult = GetAudioInstanceList(entry.Description.handle, audioInstances, capacity, out returned);
                if (listResult == RESULT.OK || listResult == RESULT.ERR_TRUNCATED)
                {
                    count = Math.Min(Math.Max(returned, 0), capacity);
                    totalBudget -= count;
                    for (int i = 0; i < count; i++)
                    {
                        var instance = new FMOD.Studio.EventInstance { handle = audioInstances[i] };
                        FMOD.Studio.PLAYBACK_STATE state;
                        if (instance.handle == IntPtr.Zero || instance.getPlaybackState(out state) != RESULT.OK) failedPlaybackQueries++;
                        else if (state == FMOD.Studio.PLAYBACK_STATE.STOPPED) stopped++;
                        else nonStopped++;
                    }
                }
            }
            return new { path, instances = entry.Count, playbackStatesSampled = count, stopped, nonStopped, failedPlaybackQueries,
                playbackStatesOmitted = Math.Max(0, entry.Count - count), listResult = listResult?.ToString() };
        }

        private void ObservePerformance()
        {
            if (performanceObservationFailed || !initialized || !AppBoot.IsBootComplete) return;
            if (performanceWriteError != null)
            {
                performanceObservationFailed = true;
                Logger.LogWarning("Performance sample writer disabled: " + performanceWriteError);
                return;
            }
            double now = clock.Elapsed.TotalSeconds;
            var state = GameStateManager.Instance;
            var focusedRace = state != null && state.GameState == GameState.Racing && !state.IsTransitioning && Application.isFocused
                ? RaceManager.Instance : null;
            if (focusedRace != null && focusedRace.LocalStageId != RaceStageID.Racing) focusedRace = null;
            if (performancePreviousFrame > 0)
            {
                double durationMs = (now - performancePreviousFrame) * 1000;
                int endingFrame = Time.frameCount;
                performanceFrames.Add(durationMs, endingFrame);
                if (focusedRace != null && ReferenceEquals(focusedRace, performancePreviousFocusedRace))
                {
                    performanceRacingFrames.Add(durationMs, endingFrame);
                    previousLightWindow?.Add(durationMs, endingFrame);
                }
            }
            // The interval ending now includes the preceding frame's LateUpdate
            // and render. Separate actual lamp updates from intervening frames.
            previousLightWindow=null;
            if(measureLightTransition && focusedRace && daylightView!=null)
            {
                float power=DayPlan.FloodlightPower(daylightView.Minutes);
                previousLightWindow=power<=0 ? daylightFrames : power>=1 ? poweredFrames :
                    power!=previousLightPower ? fadeUpdateFrames : fadeSteadyFrames;
                previousLightPower=power;
            }
            performancePreviousFrame = now;
            performancePreviousFocusedRace = focusedRace;
            if (now < performanceNextSample) return;
            performanceNextSample = now + PerformanceSampleHistory.IntervalSeconds;
            CapturePerformanceSample(now, state, "interval");
        }

        private void CapturePerformanceSample(double now, GameStateManager state, string reason)
        {
            long started = Stopwatch.GetTimestamp();
            try
            {
                long? privateBytes = null, workingSet = null;
                double cpuSeconds;
                uint? handles = null;
                // Unity's bundled Mono returns zero for Process memory/handle
                // properties here. Query this Windows process directly instead
                // of reporting those unsupported zeros as measured values.
                var processHandle = GetCurrentProcess();
                var counters = new ProcessMemoryCounters();
                uint counterSize = (uint)Marshal.SizeOf(typeof(ProcessMemoryCounters));
                counters.Size = counterSize;
                if (GetProcessMemoryInfo(processHandle, out counters, counterSize))
                {
                    privateBytes = (long)counters.PrivateUsage.ToUInt64();
                    workingSet = (long)counters.WorkingSetSize.ToUInt64();
                }
                uint handleCount;
                if (GetProcessHandleCount(processHandle, out handleCount)) handles = handleCount;
                using (var process = Process.GetCurrentProcess())
                {
                    cpuSeconds = process.TotalProcessorTime.TotalSeconds;
                }
                int gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2);
                bool havePreviousSample = performanceHistory.Count > 0;
                object sample = new {
                    utc = DateTime.UtcNow.ToString("o"), processSeconds = now, frame = Time.frameCount, reason,
                    gameState = state == null ? null : state.GameState.ToString(),
                    activeScene = SceneManager.GetActiveScene().name, race = ObserveRace(state),
                    privateBytes, workingSetBytes = workingSet, processCpuSeconds = cpuSeconds, handles,
                    managedBytes = GC.GetTotalMemory(false), unityAllocatedBytes = Profiler.GetTotalAllocatedMemoryLong(),
                    monoUsedBytes = Profiler.GetMonoUsedSizeLong(), monoHeapBytes = Profiler.GetMonoHeapSizeLong(),
                    gc0, gc1, gc2, gc0Delta = havePreviousSample ? gc0 - performancePreviousGc0 : (int?)null,
                    gc1Delta = havePreviousSample ? gc1 - performancePreviousGc1 : (int?)null,
                    gc2Delta = havePreviousSample ? gc2 - performancePreviousGc2 : (int?)null,
                    windowFrames = performanceFrames.Count, windowSeconds = performanceFrames.TotalMs / 1000,
                    worstFrameMs = performanceFrames.WorstMs, framesOver50Ms = performanceFrames.SlowFrames,
                    frameTiming = performanceFrames.Snapshot(), focusedRacingFrameTiming = performanceRacingFrames.Snapshot(),
                    lightTransitionTiming = measureLightTransition ? new {
                        minute=daylightView?.Minutes, daylight=daylightFrames.Snapshot(),
                        rampUpdates=fadeUpdateFrames.Snapshot(), rampSteady=fadeSteadyFrames.Snapshot(),
                        fullPower=poweredFrames.Snapshot()
                    } : null,
                    nativeWork = NativeRacePerformance.TakeSample(),
                    focused = Application.isFocused, audio = ObserveAudio(),
                    network = new { serverActive = Mirror.NetworkServer.active, clientActive = Mirror.NetworkClient.active,
                        rttSeconds = Mirror.NetworkTime.rtt, offsetSeconds = Mirror.NetworkTime.offset,
                        clockPongs, clockEstimatorReplacements, clockInvertedIntervals,
                        intervalInverted = (double)ClockOffsetMin.GetValue(null) > (double)ClockOffsetMax.GetValue(null) },
                    nativeGameExceptions, observationMs = (Stopwatch.GetTimestamp() - started) * 1000d / Stopwatch.Frequency
                };
                QueuePerformanceReport(performanceHistory.Add(sample));
                performancePreviousGc0 = gc0;
                performancePreviousGc1 = gc1;
                performancePreviousGc2 = gc2;
                performanceFrames.Reset();
                performanceRacingFrames.Reset();
                daylightFrames.Reset();
                fadeUpdateFrames.Reset();
                fadeSteadyFrames.Reset();
                poweredFrames.Reset();
            }
            catch (Exception error)
            {
                // A diagnostic failure must not terminate a user's race or fill
                // logs every frame. Preserve all previously written samples.
                performanceObservationFailed = true;
                Logger.LogWarning("Performance sampling disabled: " + error.GetType().Name);
            }
        }

        private static object ObserveRace(GameStateManager state)
        {
            var race = RaceManager.Instance;
            if (race == null || state == null || !state.ActiveRaceConfiguration.HasValue) return null;
            var data = race.RacerData;
            RacerLapDatum lap;
            int? leaderLap = data != null && race.standings.Count > 0 && data.LapData.TryGetValue(race.standings[0], out lap)
                ? lap.currentLapNumber : (int?)null;
            return new { instance = race.GetInstanceID(), scene = race.gameObject.scene.name,
                trackId = state.ActiveTrackDescriptorID, pathIndex = state.ActiveTrackPathIndex,
                scenarioId = state.ChosenRaceScenario?.id.ToString(), eventIndex = state.IndexInRaceScenario,
                stage = race.LocalStageId.ToString(), raceSeconds = race.TimeSinceRaceStart,
                racers = data == null ? (int?)null : data.NumRacers, leaderLap };
        }

        private void QueuePerformanceReport(PerformanceSampleHistory.PerformanceReport report)
        {
            if (performanceWriter == null)
            {
                string destination = Path.Combine(evidence, "performance-samples.json");
                performanceWriter = new LatestSnapshotWriter<PerformanceSampleHistory.PerformanceReport>(snapshot => WritePerformanceReport(destination, snapshot),
                    error => performanceWriteError = error, "CSE performance observation");
                Application.quitting += FinishPerformanceObservation;
            }
            performanceWriter.Submit(report);
        }

        private void FinishPerformanceObservation()
        {
            Application.quitting -= FinishPerformanceObservation;
            try
            {
                if (TelemetryEnabled && !performanceObservationFailed && performanceWriteError == null && performanceFrames.Count > 0)
                    CapturePerformanceSample(clock.Elapsed.TotalSeconds, GameStateManager.Instance, "quit");
            }
            finally
            {
                performanceWriter.Complete(250);
            }
        }

        private static void WritePerformanceReport(string destination, PerformanceSampleHistory.PerformanceReport report)
        {
            string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            NoLinks(destination);
            NoLinks(temporary);
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 16384))
                    report.WriteTo(stream);
                for (int attempt = 0; ; attempt++)
                {
                    if (MoveReceiptFile(temporary, destination, 1 | 8)) return;
                    if (attempt == 4) throw new IOException("Atomic performance receipt rename failed: " + Marshal.GetLastWin32Error());
                    System.Threading.Thread.Sleep(25);
                }
            }
            finally
            {
                File.Delete(temporary);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessMemoryCounters
        {
            public uint Size, PageFaultCount;
            public UIntPtr PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
                QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage;
        }
        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();
        [DllImport("psapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetProcessMemoryInfo(IntPtr process, out ProcessMemoryCounters counters, uint size);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetProcessHandleCount(IntPtr process, out uint count);
        // The bundled managed wrapper allocates storage for every live instance.
        [DllImport("fmodstudio", EntryPoint = "FMOD_Studio_EventDescription_GetInstanceList")]
        private static extern RESULT GetAudioInstanceList(IntPtr description, [Out] IntPtr[] instances, int capacity, out int count);
    }
}
