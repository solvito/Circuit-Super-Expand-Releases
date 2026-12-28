using System;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal enum OnlinePage { Home, Host, Rooms, Code, SteamInvite }

    // A search may still be in progress when Back is pressed or the network changes.
    // Page changes invalidate old requests independently of the room shutdown lifecycle.
    internal sealed class OnlineRoomBrowser
    {
        internal const int RowsPerPage = 5;
        internal int Generation { get; private set; }
        internal bool Searching { get; private set; }
        internal int Page { get; private set; }
        internal int Pages { get; private set; } = 1;
        internal int First => Page * RowsPerPage;
        private bool refresh;
        private double next;
        private string[] buttons = Array.Empty<string>();

        internal void Reset()
        {
            Generation++;
            Page = 0;
            Pages = 1;
            buttons = Array.Empty<string>();
            Refresh();
        }

        internal void Refresh()
        {
            refresh = Searching = true;
            next = 0;
        }

        internal string Request(double now, bool steam)
        {
            if (now < next) return null;
            string path = steam ? "rooms/steam" : "rooms/lan";
            if (refresh || !Searching) path += "/refresh";
            refresh = false;
            Searching = true;
            next = now + 2;
            return path;
        }

        internal void Receive(double now, bool steam, bool pending, int count)
        {
            Searching = pending;
            next = now + (pending ? .35 : steam ? 20 : 10);
            Pages = Math.Max(1, (count + RowsPerPage - 1) / RowsPerPage);
            Page = Math.Min(Page, Pages - 1);
        }

        internal void Move(int delta) { Page = (Page + Pages + delta) % Pages; }

        // The first action is always Refresh. Bind every other action, including
        // each compatible room, by identity rather than the previous row index.
        internal int FollowSelection(int index, string[] actions)
        {
            string selected = index >= 0 && index < buttons.Length ? buttons[index] : null;
            buttons = actions;
            return selected == null ? 0 : Math.Max(0,Array.IndexOf(actions,selected));
        }

        internal static string JoinIssue(string reason, int players, int capacity, int localSeats)
        {
            if (reason == "version") return "Different version";
            if (reason == "content") return "Different files";
            if (reason != null || players >= capacity) return "Full";
            return players + localSeats > capacity ? "Too few seats" : null;
        }
    }
}
