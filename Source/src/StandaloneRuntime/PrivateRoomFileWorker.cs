using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace CircuitSuperExpand.StandaloneRuntime
{
    [Flags]
    internal enum PrivateRoomCommand { None = 0, Stop = 1, Abort = 2, StartRace = 4 }

    // One worker per attached session. All paths and role information used by its
    // delegates belong to that session. Only detached config/status data crosses threads.
    internal sealed class PrivateRoomFileWorker<T> where T : class
    {
        private readonly object gate = new object();
        private readonly Thread worker;
        private readonly Func<T, T> readConfig;
        private readonly Func<PrivateRoomCommand> readCommands;
        private readonly Action<object> writeStatus, writePit;
        private object pendingStatus, pendingPit;
        // Unlike a status update, a completed race must not supersede a
        // previous race whose receipt is still being retried.
        private readonly Queue<Action> completions = new Queue<Action>();
        private int written, failed;
        private PrivateRoomCommand commands;
        private bool completing;
        private volatile T configuration;
        private volatile Exception failure;
        private long statusRetries, pitWriteFailures;

        internal PrivateRoomFileWorker(T initial, Func<T, T> readConfig, Func<PrivateRoomCommand> readCommands,
            Action<object> writeStatus, Action<object> writePit)
        {
            configuration = initial;
            this.readConfig = readConfig;
            this.readCommands = readCommands;
            this.writeStatus = writeStatus;
            this.writePit = writePit;
            worker = new Thread(Run) { IsBackground = true, Name = "CSE private room files" };
            worker.Start();
        }

        internal T Configuration => configuration;
        internal Exception Failure => failure;
        internal long StatusRetries => Interlocked.Read(ref statusRetries);
        internal long PitWriteFailures => Interlocked.Read(ref pitWriteFailures);

        internal PrivateRoomCommand TakeCommands()
        {
            lock (gate)
            {
                var result = commands;
                commands = PrivateRoomCommand.None;
                return result;
            }
        }

        internal void PublishStatus(object value) { Submit(ref pendingStatus, value); }
        internal void PublishPit(object value) { Submit(ref pendingPit, value); }

        internal void PublishCompletion(Action write)
        {
            lock (gate)
            {
                if (completing || failure != null || completions.Count >= 8)
                {
                    failed++;
                    return;
                }
                completions.Enqueue(write);
                Monitor.Pulse(gate);
            }
        }

        internal string CompletionState(int races)
        {
            lock (gate)
                return failed > 0 || failure != null && written < races ? "incomplete" :
                    written < races ? "pending" : "complete";
        }

        private void Submit(ref object pending, object value)
        {
            lock (gate)
            {
                if (completing || failure != null) return;
                pending = value;
                Monitor.Pulse(gate);
            }
        }

        // The Unity update calls this with zero while waiting for the last
        // publication. Once true, a terminal receipt cannot be overwritten.
        internal bool Complete(int waitMilliseconds = 0)
        {
            lock (gate)
            {
                completing = true;
                Monitor.Pulse(gate);
            }
            return worker.Join(waitMilliseconds);
        }

        private void Run()
        {
            var clock = Stopwatch.StartNew();
            long nextPoll = 0, nextConfig = 0, nextStatusAttempt = 0;
            long nextCompletionAttempt = 0;
            int attempts = 0;
            try
            {
                while (true)
                {
                    object status, pit;
                    Action completion;
                    bool poll;
                    long now;
                    lock (gate)
                    {
                        now = clock.ElapsedMilliseconds;
                        poll = !completing && now >= nextPoll;
                        status = completing || now >= nextStatusAttempt ? pendingStatus : null;
                        pit = pendingPit;
                        completion = completions.Count > 0 && (completing || now >= nextCompletionAttempt)
                            ? completions.Peek() : null;
                        if (!poll && status == null && pit == null && completion == null)
                        {
                            if (completing) return;
                            Monitor.Wait(gate, (int)(nextPoll - now));
                            continue;
                        }
                        if (status != null) pendingStatus = null;
                        pendingPit = null;
                    }
                    if (poll)
                    {
                        if (now >= nextConfig)
                        {
                            var previous = configuration;
                            var updated = readConfig(previous);
                            if (updated == null && previous != null)
                                throw new InvalidOperationException("Private room supervisor configuration disappeared.");
                            configuration = updated;
                            nextConfig = now + (updated == null ? 100 : 2000);
                        }
                        var observed = readCommands();
                        if (observed != PrivateRoomCommand.None)
                            lock (gate) commands |= observed;
                        nextPoll = now + 100;
                    }
                    if (status != null)
                    {
                        try { writeStatus(status); }
                        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                        {
                            Interlocked.Increment(ref statusRetries);
                            lock (gate)
                            {
                                if (!completing && pendingStatus == null) pendingStatus = status;
                            }
                            nextStatusAttempt = clock.ElapsedMilliseconds + 250;
                        }
                    }
                    if (pit != null)
                    {
                        try { writePit(pit); }
                        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                        { Interlocked.Increment(ref pitWriteFailures); }
                    }
                    if (completion != null)
                    {
                        try
                        {
                            completion();
                            lock (gate) { completions.Dequeue(); written++; }
                        }
                        catch (Exception e)
                        {
                            // Never let diagnostic storage end a working race.
                            // Leave time for commands and lease renewal between attempts.
                            if ((e is IOException || e is UnauthorizedAccessException) && ++attempts < 3)
                            {
                                nextCompletionAttempt = clock.ElapsedMilliseconds + 250;
                                continue;
                            }
                            lock (gate) { completions.Dequeue(); failed++; }
                        }
                        attempts = 0;
                        nextCompletionAttempt = 0;
                    }
                }
            }
            catch (Exception error) { failure = error; }
        }
    }
}
