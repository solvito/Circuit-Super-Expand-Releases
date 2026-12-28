namespace CircuitSuperExpand.StandaloneRuntime
{
    // Display the choice the player made, before a random start is resolved.
    // A guest has no settings until the room's first accepted draft arrives.
    internal static class RaceSetupSummary
    {
        internal static readonly string[] StartNames =
            {"Random","Sunrise","Morning","Afternoon","Evening","Sundown","Night","Specific time"};

        internal static string Teams(ChampionshipTeams grid, bool ready = true) =>
            !ready ? "Waiting…" : grid == null ? "Off" : "On";

        // A host edit can shorten the schedule while a guest is reading it.
        internal static int EventIndex(int selected, int count, int step) =>
            (System.Math.Max(0, System.Math.Min(selected, count - 1)) + count + step) % count;

        internal static string EventHeading(int selected, bool mixed) =>
            "Event " + (selected + 1) + (mixed ? " · Wear varies" : " settings");

        internal static string PitFormat(bool? hasPitLane, bool enhanced) =>
            hasPitLane == false ? "No pit lane" : enhanced ? "Enhanced" : "Original";

        internal static string TimeOfDay(DaySettings day)
        {
            if (day == null) return "Waiting…";
            if (day.mode == DayMode.Original) return "Original lighting";
            if (day.mode == DayMode.Night) return StartNames[(int)DayStart.Night];
            var choice = day.StartChoice;
            string name = StartNames[(int)choice];
            return choice == DayStart.Specific
                ? name + " (" + (day.start / 60 % 24).ToString("00") + ":" + (day.start % 60).ToString("00") + ")"
                : name;
        }
    }
}
