namespace CircuitSuperExpand.StandaloneRuntime
{
    // The first four controls on Host a race form two independent pairs.
    // Keep their indices stable even when Steam Internet is unavailable.
    internal sealed class OnlineHostOptions
    {
        internal const int Internet = 0, Lan = 1, PrivateRoom = 2, PublicRoom = 3;
        internal bool SteamAvailable { get; private set; }
        internal bool Steam { get; private set; }
        internal bool Public { get; private set; }
        internal int Network => Steam ? Internet : Lan;
        internal int Visibility => Public ? PublicRoom : PrivateRoom;
        internal string NetworkMode => Steam ? "steam" : "lan";
        internal string VisibilityMode => Public ? "public" : "private";

        internal void BeginSession(bool steamAvailable)
        {
            SteamAvailable = Steam = steamAvailable;
            Public = false;
        }

        internal void BeginHost() => Public = false;

        internal void Choose(int option)
        {
            switch (option)
            {
                case Internet: Steam = SteamAvailable; break;
                case Lan: Steam = false; break;
                case PrivateRoom: Public = false; break;
                case PublicRoom: Public = true; break;
            }
        }

        internal int Adjust(int index, int delta)
        {
            if (index == Internet || index == Lan)
            {
                Choose(delta < 0 ? Internet : Lan);
                return Network;
            }
            Choose(delta < 0 ? PrivateRoom : PublicRoom);
            return Visibility;
        }

        // Up/down traverses rows. Tab can still visit each individual button.
        internal int MoveRow(MenuFocus focus, int index, int delta)
        {
            if (index == Internet || index == Lan)
                return delta > 0 ? Visibility : focus.Move(SteamAvailable ? Internet : Lan, -1);
            if (index == PrivateRoom || index == PublicRoom)
                return delta < 0 ? Network : focus.Move(PublicRoom, 1);
            int next = focus.Move(index, delta);
            if (next == Internet || next == Lan) return Network;
            if (next == PrivateRoom || next == PublicRoom) return Visibility;
            return next;
        }
    }
}
