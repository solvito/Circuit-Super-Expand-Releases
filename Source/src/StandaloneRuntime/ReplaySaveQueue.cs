using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CircuitSuperstars;
using FireCore.Json;
using HarmonyLib;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    // StopRecording detaches the completed recording before SaveRecording.
    // Allow only one outstanding race, shared by split-screen recipients.
    internal static class ReplaySaveQueue
    {
        private sealed class Job
        {
            internal RecordedRace Race;
            internal readonly List<string> Users = new List<string>(4);
            internal readonly Dictionary<RacerRecording, JsonValue> Rows = new Dictionary<RacerRecording, JsonValue>();
            internal int Next;
            internal Task<ReplayEncoding> Work;
            internal ReplayEncoding Ready;
        }
        private static Job pending, committing;
        private static bool assembling;

        internal static void Install(Harmony harmony)
        {
            Prefix(harmony, typeof(RecordedRaceDatabase), nameof(RecordedRaceDatabase.SaveRecording), nameof(Enqueue));
            Prefix(harmony, typeof(RecordedRaceDatabase), nameof(RecordedRaceDatabase.OnPlayFabPlayerLogout), nameof(Flush));
            Prefix(harmony, typeof(RecordedRaceDatabase), nameof(RecordedRaceDatabase.GatherRecordingNames), nameof(Flush));
            Prefix(harmony, typeof(RecordedRace), nameof(RecordedRace.ToFileStrings), nameof(UseEncoding));
            Prefix(harmony, typeof(RacerRecording), nameof(RacerRecording.ToJson), nameof(UseRow));
        }

        private static void Prefix(Harmony harmony, Type type, string method, string hook) =>
            harmony.Patch(AccessTools.DeclaredMethod(type, method), prefix: new HarmonyMethod(typeof(ReplaySaveQueue), hook));

        private static bool Enqueue(string __0, RecordedRace __1)
        {
            if (committing != null || __1 == null || __1.racerRecordings == null) return true;
            if (pending != null && !ReferenceEquals(pending.Race, __1)) Flush();
            if (pending == null) pending = new Job { Race = __1 };
            if (!pending.Users.Contains(__0)) pending.Users.Add(__0);
            return false;
        }

        internal static void Pump()
        {
            var job = pending;
            if (job == null) return;
            try
            {
                if (job.Work == null)
                {
                    // Native per-racer encoding touches descriptors and a shared
                    // NetworkWriter pool. Limit that work to one racer per frame.
                    if (job.Next < job.Race.racerRecordings.Count)
                    {
                        var row = job.Race.racerRecordings[job.Next++];
                        job.Rows[row] = row.ToJson();
                        return;
                    }
                    assembling = true;
                    try
                    {
                        job.Race.ToJson(out var fields, out var body);
                        job.Work = Task.Run(() => ReplayEncoding.Encode(fields, body));
                    }
                    finally { assembling = false; job.Rows.Clear(); }
                }
                if (!job.Work.IsCompleted) return;
            }
            catch (Exception error) { Debug.LogException(error); }
            Flush();
        }

        private static bool UseRow(RacerRecording __instance, ref JsonValue __result) =>
            !assembling || !pending.Rows.TryGetValue(__instance, out __result);

        internal static void Flush()
        {
            var job = pending;
            if (job == null) return;
            pending = null;
            committing = job;
            try
            {
                // Early quit, browser open or encoding failure falls back to
                // synchronous native serialization if the body isn't ready.
                if (job.Work != null)
                {
                    try { job.Ready = job.Work.GetAwaiter().GetResult(); }
                    catch (Exception error) { Debug.LogException(error); }
                }
                foreach (string user in job.Users)
                {
                    try { RecordedRaceDatabase.SaveRecording(user, job.Race); }
                    catch (Exception error) { Debug.LogException(error); }
                }
            }
            finally { committing = null; }
        }

        // Leave native retention, naming, header validation and ordered file IO
        // on the main thread, including the original failed-write recovery.
        private static bool UseEncoding(RecordedRace __instance, bool __0, ref JsonValue __1, ref byte[] __2,
            ref byte[] __3, ref uint __4)
        {
            if (__0 || committing?.Ready == null || !ReferenceEquals(committing.Race, __instance)) return true;
            var value = committing.Ready;
            __1 = value.Header;
            __2 = value.HeaderBytes;
            __3 = value.BodyBytes;
            __4 = value.Length;
            return false;
        }
    }
}
