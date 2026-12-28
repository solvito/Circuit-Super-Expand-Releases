using System;
using System.Collections.Generic;
using System.Linq;

namespace CircuitSuperExpand.StandaloneRuntime
{
    [Serializable]
    internal sealed class ChampionshipTeam
    {
        public string name;
        public int colour;
        // Native entrant IDs in seat order. An empty seat in setup requests an automatic AI.
        public string[] drivers = new string[2];
    }

    [Serializable]
    internal sealed class ChampionshipTeams
    {
        public const int Maximum = 12;
        public const string OpenHuman = "Open";
        public int count;
        public ChampionshipTeam[] teams;
        public string scenario;
        private static readonly string[] first = { "Copper", "Crimson", "Silver", "Cobalt", "Ember", "Alpine", "Golden", "Midnight", "Jade", "Scarlet", "Amber", "Polar", "Azure", "Iron", "Indigo", "Coral" };
        private static readonly string[] last = { "Falcon", "Apex", "Comet", "Arrow", "Kestrel", "Meridian", "Crest", "Vortex", "Summit", "Orion", "Horizon", "Condor", "Pinnacle", "Lynx", "Tempest", "Stratos" };
        private static readonly Random random = new Random();

        internal static ChampionshipTeams Create(int count)
        {
            if (count < 1 || count > Maximum)
                throw new ArgumentOutOfRangeException(nameof(count), "Choose between one and twelve teams.");
            var grid = new ChampionshipTeams { count = count, teams = new ChampionshipTeam[Maximum] };
            var colours = Enumerable.Range(0, Maximum).OrderBy(i => random.Next()).ToArray();
            for (int i = 0; i < Maximum; i++)
                grid.teams[i] = new ChampionshipTeam { name = grid.NewName(), colour = colours[i] };
            return grid;
        }

        internal string NewName()
        {
            int start = random.Next(first.Length * last.Length);
            for (int i = 0; i < first.Length * last.Length; i++)
            {
                int n = (i + start) % (first.Length * last.Length);
                string name = first[n / last.Length] + " " + last[n % last.Length];
                if (!teams.Any(t => t != null && string.Equals(t.name, name, StringComparison.OrdinalIgnoreCase))) return name;
            }
            throw new InvalidOperationException("No unused team names remain.");
        }

        internal string Captain(int team) => teams[team].drivers.FirstOrDefault(
            id => id != null && id.StartsWith("H", StringComparison.Ordinal));

        internal bool CanEditKit(int team, bool host, IEnumerable<string> localDrivers)
        {
            string captain = Captain(team);
            return captain == null ? host : localDrivers.Contains(captain);
        }

        internal const int NameLimit = 32;
        internal static bool ValidName(string name) => !string.IsNullOrWhiteSpace(name) &&
            name.Length <= NameLimit && name.All(c => char.IsLetterOrDigit(c) || c == ' ' || c == '-');

        internal string PreferredName(int team, string preferred)
        {
            if (!ValidName(preferred)) return null;
            string candidate = preferred;
            for (int n = 2; NameError(team, candidate) != null; n++)
            {
                string suffix = " " + n;
                candidate = preferred.Substring(0, Math.Min(preferred.Length, NameLimit - suffix.Length)).TrimEnd() + suffix;
            }
            return candidate;
        }

        internal string NameError(int team, string name)
        {
            if (!ValidName(name)) return "Use 1–32 letters, numbers, spaces or hyphens.";
            if (teams.Take(count).Any(t => t != teams[team] && string.Equals(t.name, name, StringComparison.OrdinalIgnoreCase)))
                return "Another team already uses that name.";
            return null;
        }

        internal bool Rename(int team, string name, bool host, IEnumerable<string> localDrivers)
        {
            name = name?.Trim();
            if (!CanEditKit(team, host, localDrivers) || NameError(team, name) != null) return false;
            teams[team].name = name;
            // Inactive teams are absent from guest previews. Avoid a collision if the grid grows.
            foreach (var hidden in teams.Skip(count))
                if (string.Equals(hidden.name, name, StringComparison.OrdinalIgnoreCase)) hidden.name = NewName();
            return true;
        }

        internal string Driver(int seat) => teams[seat / 2].drivers[seat % 2];
        internal void SetDriver(int seat, string id) => teams[seat / 2].drivers[seat % 2] = id;
        internal int Find(string id)
        {
            if (!string.IsNullOrEmpty(id))
                for (int seat = 0; seat < count * 2; seat++)
                    if (Driver(seat) == id) return seat;
            return -1;
        }

        internal void Assign(int seat, string id)
        {
            int old = Find(id);
            if (old >= 0) SetDriver(old, Driver(seat));
            SetDriver(seat, id);
        }

        internal void SeatHumans(IEnumerable<string> humans, bool online)
        {
            foreach (string id in humans)
            {
                if (Find(id) >= 0) continue;
                int seat = AvailableSeat(online, false);
                if (seat < 0) throw new InvalidOperationException("Make a seat available for every connected human driver.");
                SetDriver(seat, id);
            }
        }

        private int AvailableSeat(bool online, bool allowReplacement)
        {
            int best = -1, bestRank = int.MaxValue;
            for (int seat = 0; seat < count * 2; seat++)
            {
                string occupant = Driver(seat);
                if (allowReplacement && occupant == OpenHuman) return seat;
                int rank = string.IsNullOrEmpty(occupant) ? 0 : 1;
                if (rank == 1 && (!allowReplacement || !occupant.StartsWith("A", StringComparison.Ordinal))) continue;
                // Prefer a captaincy even if the other team already has two named AI.
                if (online && Captain(seat / 2) != null) rank += 2;
                if (rank < bestRank) { best = seat; bestRank = rank; }
            }
            return best;
        }

        internal bool UpdateLobbyMembers(string[] humans, bool online = false)
        {
            bool changed = false;
            for (int seat = 0; seat < count * 2; seat++)
            {
                string id = Driver(seat);
                if (id != null && id.StartsWith("H", StringComparison.Ordinal) && !humans.Contains(id))
                {
                    SetDriver(seat, OpenHuman);
                    changed = true;
                }
            }
            foreach (string id in humans)
            {
                if (Find(id) >= 0) continue;
                int available = AvailableSeat(online, true);
                if (available < 0) break;
                SetDriver(available, id);
                changed = true;
            }
            return changed;
        }

        internal string StartIssue(int humanCount)
        {
            if (humanCount > 2 * count) return "Add a team to seat every connected driver.";
            for (int seat = 0; seat < 2 * count; seat++)
                if (Driver(seat) == OpenHuman)
                    return "Team " + (seat / 2 + 1) + " is waiting for a human. Join that seat or choose an AI.";
            return null;
        }

        internal ChampionshipTeams Preview(string scenarioId) =>
            new ChampionshipTeams { count = count, scenario = scenarioId, teams = teams.Take(count)
                .Select(t => new ChampionshipTeam { name = t.name, colour = t.colour, drivers = (string[])t.drivers.Clone() }).ToArray() };

        internal ChampionshipTeams Lock(string scenarioId, string[] humans, string[] ai, bool online = false)
        {
            var result = Preview(scenarioId);
            string issue = result.StartIssue(humans.Length);
            if (issue != null) throw new InvalidOperationException(issue);
            result.SeatHumans(humans, online);
            var remaining = new Queue<string>(ai.Where(id => result.Find(id) < 0).OrderBy(id => random.Next()));
            for (int seat = 0; seat < count * 2; seat++)
                if (string.IsNullOrEmpty(result.Driver(seat)))
                {
                    if (remaining.Count == 0) throw new InvalidOperationException("The selected car class has too few distinct AI drivers for this grid.");
                    result.SetDriver(seat, remaining.Dequeue());
                }
            result.Validate(count * 2, humans, ai);
            return result;
        }

        internal void Validate(int cars, string[] humans, string[] ai, bool draft=false)
        {
            if (count < 1 || count > Maximum || count * 2 != cars || teams?.Length != count)
                throw new InvalidOperationException("Every team needs exactly two cars.");
            var seats = new HashSet<string>(StringComparer.Ordinal);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in teams)
            {
                if (t == null || t.drivers?.Length != 2 || !ValidName(t.name) || !names.Add(t.name) ||
                    t.colour < 0 || t.colour >= Maximum)
                    throw new InvalidOperationException("Choose a distinct team name and a valid team colour.");
                foreach (var id in t.drivers)
                {
                    if(draft && (string.IsNullOrEmpty(id) || id==OpenHuman))continue;
                    if (id == null || !seats.Add(id) || (!humans.Contains(id) && !ai.Contains(id)))
                        throw new InvalidOperationException("Choose each driver once. Check the connected humans and eligible AI.");
                }
            }
            if (!draft && humans.Any(id => !seats.Contains(id))) throw new InvalidOperationException("Every connected human needs a seat.");
        }

    }
}
