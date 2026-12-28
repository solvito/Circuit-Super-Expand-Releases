using System;
using System.Collections.Generic;
using System.Linq;

namespace CircuitSuperExpand.StandaloneRuntime
{
    // Reserve full rosters. In team mode only returning drivers can use vacant human seats.
    internal sealed class PrivateGridEntry
    {
        private readonly HashSet<PrivateRoomRoster> selected = new HashSet<PrivateRoomRoster>();
        internal readonly List<string> Returns = new List<string>();
        internal readonly List<string> Replacements = new List<string>();
        internal int Drivers { get; private set; }
        internal int DropPadding { get; }
        internal bool Includes(PrivateRoomRoster roster) => selected.Contains(roster);

        internal PrivateGridEntry(IEnumerable<PrivateRoomRoster> queued, int maximum, int target, int playing,
            int replaceable, ISet<string> lockedHumans, ISet<string> covered = null)
        {
            int free = maximum - playing + replaceable;
            foreach (var roster in queued)
            {
                var members = roster.Encode().Split(',').Where(id => id.Length > 0).ToArray();
                var returning = members.Where(id => covered?.Contains(id) == true).ToArray();
                var needed = members.Except(returning).ToArray();
                if (needed.Length > free) continue;
                var newcomers = needed.Where(id => lockedHumans == null || !lockedHumans.Contains(id)).ToArray();
                if (lockedHumans != null && Replacements.Count + newcomers.Length > replaceable) continue;
                Returns.AddRange(returning);
                Replacements.AddRange(newcomers);
                selected.Add(roster);
                Drivers += roster.Count;
                free -= needed.Length;
            }
            int goal = Math.Min(maximum, Math.Max(playing, target));
            DropPadding = lockedHumans != null ? Replacements.Count : Math.Min(replaceable, Math.Max(0, playing + Drivers - Returns.Count - goal));
        }

    }
}
