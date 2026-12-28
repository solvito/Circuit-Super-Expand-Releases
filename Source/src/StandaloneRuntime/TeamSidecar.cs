using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal static class TeamSidecar
    {
        private static JObject Parse(string text)
        {
            if (string.IsNullOrEmpty(text) || text.Length > 32768) throw new InvalidDataException("Invalid team data size.");
            using (var input = new StringReader(text))
            using (var reader = new JsonTextReader(input) { MaxDepth = 8, DateParseHandling = DateParseHandling.None })
            {
                var data = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
                if (reader.Read()) throw new InvalidDataException("Trailing team data.");
                return data;
            }
        }

        internal static ChampionshipTeams Roster(string text, string key)
        {
            // The original, unversioned roster has exactly these three fields.
            var data = Parse(text);
            if (data.Count != 3 || data["scenario"]?.Type != JTokenType.String || (string)data["scenario"] != key ||
                data["count"]?.Type != JTokenType.Integer || !(data["teams"] is JArray teams) ||
                teams.Count != (int)data["count"] || teams.Count < 1 || teams.Count > ChampionshipTeams.Maximum)
                throw new InvalidDataException("Mismatched championship roster.");
            foreach (var row in teams)
                if (!(row is JObject team) || team.Count != 3 || team["name"]?.Type != JTokenType.String ||
                    team["colour"]?.Type != JTokenType.Integer || !(team["drivers"] is JArray drivers) ||
                    drivers.Count != 2 || drivers.Any(d => d.Type != JTokenType.String))
                    throw new InvalidDataException("Invalid team seats.");
            return data.ToObject<ChampionshipTeams>();
        }

        internal static TeamScorebook Standings(string text, string key, int seats, int maxRounds)
        {
            var data = Parse(text);
            if (data.Count != 2 || data["scenario"]?.Type != JTokenType.String || (string)data["scenario"] != key ||
                !(data["rounds"] is JArray rounds) || rounds.Count < 1 || rounds.Count > maxRounds)
                throw new InvalidDataException("Mismatched championship standings.");
            for (int i = 0; i < rounds.Count; i++)
                if (!(rounds[i] is JObject row) || row.Count != 2 || row["round"]?.Type != JTokenType.Integer ||
                    (int)row["round"] != i || !(row["seats"] is JArray points) || points.Count != seats ||
                    points.Any(p => p.Type != JTokenType.Integer))
                    throw new InvalidDataException("Invalid championship timeline.");
            return data.ToObject<TeamScorebook>();
        }
    }
}
