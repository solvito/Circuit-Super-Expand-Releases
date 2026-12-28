namespace CircuitSuperExpand.StandaloneRuntime
{
    // Native disconnect and the controller's owned-server shutdown complete
    // independently. Neither a late HTTP response nor the first completion may
    // authorize a fresh attachment to the old room.
    internal sealed class PrivateOnlineLifecycle
    {
        internal int Generation { get; private set; }
        internal bool Closing { get; private set; }
        internal bool LocalDetached { get; private set; }
        internal bool ControllerClosed { get; private set; }
        internal bool Recovering { get; private set; }
        private double releaseAt;

        internal bool BeginExit(double now = 0)
        {
            if (Closing || Recovering) return false;
            Generation++;
            Closing = true;
            releaseAt = now + 15;
            LocalDetached = ControllerClosed = false;
            return true;
        }
        // The offline menu can recover even if the helper has exited, but a
        // room must not be reused until the controller confirms shutdown.
        internal bool ReleaseOfflineMenu(double now)
        {
            if (!Closing || !LocalDetached || now < releaseAt) return false;
            Closing = false;
            Recovering = true;
            Generation++;
            return true;
        }
        internal bool AcceptResponse(int generation) { return generation == Generation; }
        internal bool AllowOperation(string operation)
        { return (!Closing && !Recovering) || operation == "close-room" || operation == "status" || operation == "circuits"; }
        internal static bool IsTerminal(string state)
        { return state == "closed" || state == "failed" || state == "idle"; }
        internal void MarkLocalDetached() { LocalDetached = true; FinishIfClosed(); }
        internal void ObserveControllerState(string state)
        {
            if (!Closing && !Recovering) return;
            if (IsTerminal(state)) ControllerClosed = true;
            FinishIfClosed();
        }
        private void FinishIfClosed()
        {
            if ((Closing || Recovering) && LocalDetached && ControllerClosed)
            {
                Closing = Recovering = false;
                // Discard any request still carrying the closing generation too.
                Generation++;
            }
        }
    }
}
