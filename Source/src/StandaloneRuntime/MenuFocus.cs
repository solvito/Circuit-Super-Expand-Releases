using System.Collections.Generic;

namespace CircuitSuperExpand.StandaloneRuntime
{
    // Only enabled controls on the current page or topmost dialog are registered.
    internal sealed class MenuFocus
    {
        private readonly List<int> order = new List<int>();
        private readonly HashSet<int> choices = new HashSet<int>();
        internal bool Ready => order.Count != 0;
        internal void Clear() { order.Clear(); choices.Clear(); }
        internal void Add(int index, bool choice)
        {
            if (index < 0) return;
            order.Add(index);
            if (choice) choices.Add(index);
        }
        internal bool AdjustsValue(int index) => choices.Contains(index);
        internal int Restore(int index) => !Ready || order.Contains(index) ? index : order[0];
        internal int Move(int index, int step)
        {
            if (!Ready) return index;
            int i = order.IndexOf(index);
            if (i < 0) i = step > 0 ? -1 : 0;
            return order[(i + step + order.Count) % order.Count];
        }

        internal static float Reveal(float offset, float top, float bottom, float height)
            => System.Math.Max(0, System.Math.Min(top, System.Math.Max(offset, bottom - height)));

        internal const int InviteRows = 12;

        // Refresh and Back follow the list. Reaching either keeps its scroll position.
        internal static int InviteTop(int first, int focus, int count)
        {
            int last = System.Math.Max(0, count - InviteRows);
            if (focus >= 0 && focus < count)
                first = (int)Reveal(first,focus,focus+1,InviteRows);
            return System.Math.Max(0,System.Math.Min(first,last));
        }

        // Four basic choices, qualifying, five race rules, four coefficients and two preset actions.
        internal const int DifficultyRowHeight = 64;
        internal static int SettingsHeight(bool customAi, bool qualifiers, bool catchup)
            => 40 * (16 + (qualifiers ? 3 : 0) + (catchup ? 1 : 0)) + (customAi ? 2 * DifficultyRowHeight : 0);

        // FireUI stores one choice per point, including both endpoints.
        internal const int DifficultyMaximum = 120;
        internal static int DifficultyPoint(float x, float left, float right)
        {
            if (x <= left) return 0;
            if (x >= right) return DifficultyMaximum;
            return (int)System.Math.Floor((x - left) * DifficultyMaximum / (right - left) + .5f);
        }

        internal static int GridMove(int key, int horizontal, int vertical)
        {
            if (horizontal != 0) return (key + horizontal + 57) % 57;
            if (vertical < 0) return key < 10 ? 50 + System.Math.Min(6,key) : key - 10;
            return key >= 50 ? key - 50 : System.Math.Min(56,key + 10);
        }
    }
}
