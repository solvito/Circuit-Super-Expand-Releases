using System;

namespace CircuitSuperExpand.StandaloneRuntime
{
    // Only the server timestamps probes. A reply retires all older tickets, even
    // when the movement channel lost or reordered them.
    internal sealed class LagProbeWindow
    {
        private const int IntervalMs = 60, ThresholdMs = 250, GraceMs = 5000;
        private const int HealthyMs = 190, RecoveryEchoes = 3;
        // Hold collision protection briefly at the threshold. Only highSince
        // controls slowdown, so a low sample always restores full motor power.
        private int recoveryRemaining;
        private struct Probe { internal ulong ticket; internal long sent; }
        private readonly Probe[] outstanding = new Probe[128];
        private int first, count;
        private long lastSend = -1, lastResponse = -1, highSince = -1;

        internal bool TrySend(long nowMs, ulong ticket)
        {
            if (lastSend >= 0 && nowMs - lastSend < IntervalMs) return false;
            if (lastResponse < 0) lastResponse = nowMs;
            lastSend = nowMs;
            if (count == outstanding.Length) Retire(1);
            outstanding[(first + count++) % outstanding.Length] = new Probe { ticket = ticket, sent = nowMs };
            return true;
        }

        private void Retire(int number)
        {
            first = (first + number) % outstanding.Length;
            count -= number;
        }

        internal bool Receive(long nowMs, ulong ticket)
        {
            for (int i = 0; i < count; i++)
            {
                var probe = outstanding[(first + i) % outstanding.Length];
                if (probe.ticket != ticket) continue;
                long rtt = nowMs - probe.sent;
                if (rtt < ThresholdMs)
                {
                    highSince = -1;
                    if (rtt <= HealthyMs) recoveryRemaining = 0;
                    else if (recoveryRemaining > 0) recoveryRemaining--;
                }
                else
                {
                    CheckSilence(nowMs);
                    if (highSince < 0) highSince = nowMs;
                    recoveryRemaining = RecoveryEchoes;
                }
                Retire(i + 1);
                lastResponse = nowMs;
                return true;
            }
            return false;
        }

        private void CheckSilence(long nowMs)
        {
            // Require both silence and an overdue probe. A healthy jump from
            // 10 to 190 ms can itself space two replies over 250 ms apart.
            if (highSince >= 0 || count == 0) return;
            long deadline = Math.Max(lastResponse, outstanding[first].sent) + ThresholdMs;
            if (nowMs >= deadline)
            {
                highSince = deadline;
                recoveryRemaining = RecoveryEchoes;
            }
        }

        internal bool Ghosted(long nowMs)
        {
            CheckSilence(nowMs);
            return recoveryRemaining != 0;
        }

        internal bool Limited(long nowMs) => Ghosted(nowMs) && highSince >= 0 && nowMs - highSince >= GraceMs;

        internal void BeginRacing(long nowMs)
        {
            // A driver already lagging on the grid ghosts at the green light.
            // Time spent on the countdown never consumes the racing grace period.
            CheckSilence(nowMs);
            if (highSince >= 0) highSince = nowMs;
        }

        internal void DiscardAcrossServerStall(long gapMs)
        {
            // These RTTs include time the server could not service the network.
            // Freeze any grace timer until the server can observe the peer again.
            if (highSince >= 0) highSince += gapMs;
            if (recoveryRemaining > 0) recoveryRemaining = RecoveryEchoes;
            first = count = 0;
            lastSend = lastResponse = -1;
        }
    }

    internal struct LagLimiter
    {
        private bool held;

        internal int Update(int count, bool requested)
        {
            if (held == requested) return count;
            held = requested;
            return held ? count + 1 : Math.Max(0, count - 1);
        }
    }
}
