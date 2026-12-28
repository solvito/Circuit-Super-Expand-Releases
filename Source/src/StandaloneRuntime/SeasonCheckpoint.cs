using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace CircuitSuperExpand.StandaloneRuntime
{
    // A lobby preview needs only the classification, never the save payload.
    internal sealed class SeasonLobbyRow
    {
        public string id,name;
        public int points;
        public bool ai;

        internal static void Validate(SeasonLobbyRow[] rows)
        {
            if (rows.Length<1 || rows.Length>24 ||
                rows.Any(r=>r==null || !PrivateRoomTicket.IsHex(r.id,32) || string.IsNullOrEmpty(r.name) || r.name.Length>128) ||
                rows.Select(r=>r.id).Distinct().Count()!=rows.Length || rows.Count(r=>!r.ai)>12 || rows.All(r=>r.ai))
                throw new InvalidDataException("Invalid online season standings.");
        }

        internal static Dictionary<string,string> Assignments(SeasonLobbyRow[] rows, IEnumerable<string> players)
        {
            var drivers=new HashSet<string>(rows.Where(r=>!r.ai).Select(r=>r.id));
            var opponents=new HashSet<string>(rows.Where(r=>r.ai).Select(r=>r.id));
            var arrivals=players.Distinct().Where(id=>!drivers.Contains(id)).OrderBy(id=>id,StringComparer.Ordinal).ToArray();
            var vacant=SeasonCheckpoint.Midfield(rows.Select(r=>r.id).ToArray(),opponents);
            if (arrivals.Length>vacant.Length || arrivals.Any(opponents.Contains) || drivers.Count+arrivals.Length>12) return null;
            return arrivals.Select((id,i)=>new { car=vacant[i],id }).ToDictionary(p=>p.car,p=>p.id);
        }
    }

    // The host and its dedicated server share a private session directory.
    // Only the small start request crosses Mirror. Never put invitations,
    // transport keys or connection objects in a permanent season file.
    internal sealed class SeasonCheckpoint
    {
        internal const int Limit = 8 * 1024 * 1024;
        public int version, next, total, restarts;
        public string scenario, owner;
        public byte[] setup, results;
        public TeamScorebook scores;
        public Dictionary<string,string> drivers, circuits;
        public Dictionary<string,byte[]> opponents, driverCars;
        public string[] standings;

        internal static bool OfferBreak(int index, int count, bool qualifying)
            => !qualifying && index >= 0 && index + 1 < count;

        internal void CheckRoster(HashSet<string> lockedDrivers)
        {
            if (!drivers.ContainsKey(owner) || (lockedDrivers != null && !lockedDrivers.SetEquals(drivers.Keys)))
                throw new InvalidDataException("Championship grid changed.");
        }

        // Rank the entire championship, including human cars. Only an unowned
        // interior position may be offered. On an even grid prefer the lower half.
        internal static string[] Midfield(string[] order, IEnumerable<string> available)
        {
            var eligible = new HashSet<string>(available,StringComparer.Ordinal);
            return Enumerable.Range(1,Math.Max(0,order.Length-2))
                .Where(i => eligible.Contains(order[i]))
                .OrderBy(i => Math.Abs(2*i-(order.Length-1))).ThenByDescending(i => i)
                .Select(i => order[i]).ToArray();
        }

        internal Dictionary<string,string> Assignments(IEnumerable<string> players)
        {
            return SeasonLobbyRow.Assignments(standings.Select(id=>new SeasonLobbyRow {
                id=id,ai=opponents.ContainsKey(id)
            }).ToArray(),players);
        }

        internal void Validate()
        {
            if (version != 1 || !PrivateRoomTicket.IsHex(scenario,32) || !PrivateRoomTicket.IsHex(owner,32)
                || next < 1 || next >= total || total > PrivateRaceSchedule.MaximumEvents || restarts < 0
                || setup == null || setup.Length == 0 || setup.Length > PrivateScenarioProof.MaximumBytes
                || results == null || results.Length == 0 || drivers == null || !drivers.ContainsKey(owner)
                || drivers.Count > 12 || drivers.Any(p => !PrivateRoomTicket.IsHex(p.Key,32) || p.Value == null)
                || opponents == null || opponents.Count + drivers.Count > 24
                || opponents.Any(p => !PrivateRoomTicket.IsHex(p.Key,32) || drivers.ContainsKey(p.Key) || !(p.Value?.Length > 0))
                || driverCars == null || !new HashSet<string>(driverCars.Keys).SetEquals(drivers.Keys)
                || driverCars.Values.Any(c => !(c?.Length > 0))
                || standings == null || standings.Length != drivers.Count + opponents.Count
                || !new HashSet<string>(standings).SetEquals(drivers.Keys.Concat(opponents.Keys))
                || circuits == null || circuits.Count > total || circuits.Any(p => !PrivateRoomTicket.IsHex(p.Value,64)))
                throw new InvalidDataException("Incomplete or incompatible online season.");
            var settings = RaceSetupEnvelope.Read(setup);
            if (!settings.season || settings.resume != null || (settings.teamGrid == null) != (scores == null))
                throw new InvalidDataException("Season settings do not match the standings.");
            if (scores != null)
            {
                if (settings.teamGrid.scenario != scenario || scores.rounds?.Length != next)
                    throw new InvalidDataException("Incomplete team standings.");
                TeamSidecar.Standings(JsonConvert.SerializeObject(scores),scenario,settings.teamGrid.count*2,next);
            }
        }

        internal static string Digest(string text)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-","").ToLowerInvariant();
        }

        internal string Encode()
        {
            Validate();
            var json = JsonConvert.SerializeObject(this);
            if (Encoding.UTF8.GetByteCount(json) + 65 > Limit)
                throw new InvalidDataException("Season exceeds the save size limit.");
            return Digest(json) + "\n" + json;
        }

        internal static SeasonCheckpoint Decode(string text, string expected = null)
        {
            if (text == null || text.Length < 67 || text.Length > Limit || text[64] != '\n'
                || text.Substring(0,64) != Digest(text.Substring(65)) || (expected != null && expected != Digest(text)))
                throw new InvalidDataException("Season file is damaged or has changed.");
            var data = JsonConvert.DeserializeObject<SeasonCheckpoint>(text.Substring(65));
            if (data == null) throw new InvalidDataException("Empty season.");
            data.Validate();
            return data;
        }
    }
}
