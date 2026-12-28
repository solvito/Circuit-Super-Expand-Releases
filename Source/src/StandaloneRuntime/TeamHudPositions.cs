using System;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal static class TeamHudPositions
    {
        // Slot and result are one-based. The native compact tower has four rows.
        internal static int Compact(int slot, int field, int player, int mate)
        {
            if (slot == 1 || field <= 4) return slot;
            int start = Math.Max(2, Math.Min(player - 1, field - 2));
            if (mate == 1 || (mate >= start && mate <= start + 2)) return start + slot - 2;
            if (mate < start)
            {
                int first = Math.Min(start + 1, Math.Max(start, player - 1));
                return slot == 2 ? mate : first + slot - 3;
            }
            int kept = Math.Min(start + 1, Math.Max(start, player));
            return slot == 4 ? mate : kept + slot - 2;
        }
    }
}
