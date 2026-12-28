using System;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal static class PrivateLoadingTimeout
    {
        private const float MinimumHandshakeSeconds = 120f;
        private const uint LoadingSilenceMilliseconds = 150000u;

        // Local players can still be loading circuits when the probe deadline
        // expires. Only unattended startup checks need a wall-clock cutoff.
        internal static bool BootExpired(string mode, bool benchmark, double elapsedSeconds)
        {
            if (benchmark) return elapsedSeconds > 180;
            return mode != "local" && elapsedSeconds > 75;
        }

        // Both native waiters read the same server allowance. The client then
        // adds its native margin so the server has time to answer.
        internal static float HandshakeSeconds(bool privateLive, float nativeSeconds)
        { return privateLive ? Math.Max(nativeSeconds, MinimumHandshakeSeconds) : nativeSeconds; }

        internal static bool Defer(bool privateLive, bool transitioning, uint now, uint lastReceive)
        { return Defer(privateLive, transitioning, false, now, lastReceive); }

        internal static bool Defer(bool privateLive, bool transitioning, bool handshake, uint now, uint lastReceive)
        { return Defer(privateLive, transitioning, handshake, false, now, lastReceive); }

        internal static bool Defer(bool privateLive, bool transitioning, bool handshake, bool preparingCars, uint now, uint lastReceive)
        { return Defer(privateLive && (transitioning || handshake || preparingCars), now, lastReceive); }

        internal static bool Defer(bool privateLoading, uint now, uint lastReceive)
        {
            // Leave room for silence that starts before the native scene waiter,
            // including a network pump blocked by local scene or AI preparation.
            return privateLoading && unchecked(now - lastReceive) >= 10000u && WithinGrace(now, lastReceive);
        }

        internal static bool WithinGrace(uint now, uint lastReceive)
        { return unchecked(now - lastReceive) < LoadingSilenceMilliseconds; }
    }
}
