using System.Collections.Generic;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // Diagnostic evidence only: never a package cache or an admission decision.
    internal static class StartupPackageDiagnostics
    {
        internal sealed class Summary
        {
            internal readonly string TrackId, ContentSha256, Error;
            internal readonly int CentrelinePoints;
            internal Summary(string id, string content, int points, string error)
            { TrackId = id; ContentSha256 = content; CentrelinePoints = points; Error = error; }
        }
        private static readonly Dictionary<string, Summary> summaries = new Dictionary<string, Summary>(System.StringComparer.Ordinal);
        internal static void Reset() { summaries.Clear(); }
        internal static void Record(string id, string content, int points, string error)
        { summaries[id] = new Summary(id, content, points, error); }
        internal static bool TryGet(string id, out Summary summary) { return summaries.TryGetValue(id, out summary); }
    }
}
