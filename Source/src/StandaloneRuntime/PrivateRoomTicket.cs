using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace CircuitSuperExpand.StandaloneRuntime
{
    // An invitation grants self-named local drivers admission, bound to the
    // selected content and room. It does not assert a platform account.
    public sealed class PrivateRoomTicket
    {
        public string RoomId { get; private set; }
        public string PlayerId { get; private set; }
        public PrivateRoomRoster Roster { get; private set; }
        public string ClientNonce { get; private set; }
        public long ExpiresAt { get; private set; }
        public string ContentFingerprint { get; private set; }
        public string AdmissionId { get; private set; }
        private string payload;

        public static string Issue(string signingKey, string roomId, string playerId, string nonce, long expires, string content)
        {
            return IssueRoster(signingKey, roomId, PrivateRoomRoster.Single(playerId), nonce, expires, content);
        }

        public static string IssueRoster(string signingKey, string roomId, PrivateRoomRoster roster, string nonce, long expires, string content)
        {
            if (!IsHex(signingKey, 64) || !IsHex(roomId, 32) || roster == null
                || !IsHex(nonce, 32) || !IsHex(content, 64) || expires <= 0)
                throw new ArgumentException("Invalid private ticket fields.");
            bool single = roster.Count == 1;
            string body = string.Join("\n", single ? "CSE-ROOM-1" : "CSE-ROOM-2", roomId,
                single ? roster.Primary : roster.Encode(), nonce,
                expires.ToString(CultureInfo.InvariantCulture), content);
            return Convert.ToBase64String(Encoding.ASCII.GetBytes(body)).TrimEnd('=').Replace('+', '-').Replace('/', '_') + "." + Mac(signingKey, body);
        }

        public static string ClockProof(string signingKey, string roomId, long timestamp, string nonce)
        {
            if (!IsHex(signingKey, 64) || !IsHex(roomId, 32) || !IsHex(nonce, 64) || timestamp <= 0)
                throw new ArgumentException("Invalid private server clock fields.");
            return Mac(signingKey, "CSE-CLOCK-1\n" + roomId + "\n" + timestamp.ToString(CultureInfo.InvariantCulture) + "\n" + nonce);
        }

        public static bool IsHex(string value, int length)
        {
            if (value == null || value.Length != length) return false;
            foreach (char c in value)
                if (!(c >= '0' && c <= '9') && !(c >= 'a' && c <= 'f')) return false;
            return true;
        }

        public static bool TryValidate(string ticket, string signingKey, string roomId,
            string contentFingerprint, long now, out PrivateRoomTicket result)
        {
            result = null;
            if (ticket == null || ticket.Length > 512 || !IsHex(signingKey, 64)
                || !IsHex(roomId, 32) || !IsHex(contentFingerprint, 64)) return false;
            string[] envelope = ticket.Split('.');
            if (envelope.Length != 2 || !IsHex(envelope[1], 64)) return false;
            string body;
            try
            {
                string encoded = envelope[0].Replace('-', '+').Replace('_', '/');
                encoded = encoded.PadRight((encoded.Length + 3) / 4 * 4, '=');
                byte[] bytes = Convert.FromBase64String(encoded);
                if (Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_') != envelope[0]) return false;
                foreach (byte b in bytes) if (b > 127) return false;
                body = Encoding.ASCII.GetString(bytes);
            }
            catch (FormatException) { return false; }
            if (!EqualHex(Mac(signingKey, body), envelope[1])) return false;
            string[] fields = body.Split('\n');
            long expires;
            if (fields.Length != 6 || fields[1] != roomId
                || !IsHex(fields[3], 32) || fields[5] != contentFingerprint
                || !long.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out expires)
                || fields[4] != expires.ToString(CultureInfo.InvariantCulture)
                || expires <= now || expires - now > 35) return false;
            PrivateRoomRoster roster;
            if (fields[0] == "CSE-ROOM-1" && PrivatePlayerId.TryDecode(fields[2], out _, out _))
                roster = PrivateRoomRoster.Single(fields[2]);
            else if (fields[0] != "CSE-ROOM-2" || !PrivateRoomRoster.TryParse(fields[2], out roster) || roster.Count < 2)
                return false;
            result = new PrivateRoomTicket { RoomId = fields[1], PlayerId = roster.Primary, Roster = roster,
                ClientNonce = fields[3], ExpiresAt = expires, ContentFingerprint = fields[5],
                AdmissionId = envelope[1], payload = body };
            return true;
        }

        public string DeriveProofKey(string signingKey)
        {
            if (!IsHex(signingKey, 64)) throw new ArgumentException("Invalid signing key.");
            return Mac(signingKey, "CSE-PROOF-1\n" + payload);
        }

        // Distinct directions stop a client proof being reflected as a server
        // proof. Both endpoints bind the ticket nonce and a fresh server challenge.
        public static string CreateProof(string proofKey, string challenge, string nonce, bool server)
        {
            if (!IsHex(proofKey, 64) || !IsHex(challenge, 64) || !IsHex(nonce, 32))
                throw new ArgumentException("Invalid proof fields.");
            return Mac(proofKey, (server ? "CSE-SERVER-1\n" : "CSE-CLIENT-1\n") + challenge + "\n" + nonce);
        }

        public static string NewChallenge()
        {
            byte[] bytes = new byte[32];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return Hex(bytes);
        }

        public static string AcceptanceProof(string proofKey, string challenge, string nonce)
        {
            if (!IsHex(proofKey, 64) || !IsHex(challenge, 64) || !IsHex(nonce, 32))
                throw new ArgumentException("Invalid proof fields.");
            return Mac(proofKey, "CSE-ACCEPT-1\n" + challenge + "\n" + nonce);
        }

        public static string WatchProof(string proofKey, string challenge, string nonce)
        {
            if (!IsHex(proofKey, 64) || !IsHex(challenge, 64) || !IsHex(nonce, 32))
                throw new ArgumentException("Invalid proof fields.");
            return Mac(proofKey, "CSE-WATCH-1\n" + challenge + "\n" + nonce);
        }

        public static bool EqualHex(string expected, string received)
        {
            if (!IsHex(expected, 64) || !IsHex(received, 64)) return false;
            int different = 0;
            for (int i = 0; i < 64; i++) different |= expected[i] ^ received[i];
            return different == 0;
        }

        private static string Mac(string key, string value)
        {
            byte[] bytes = new byte[32];
            for (int i = 0; i < bytes.Length; i++) bytes[i] = byte.Parse(key.Substring(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            using (var hmac = new HMACSHA256(bytes)) return Hex(hmac.ComputeHash(Encoding.ASCII.GetBytes(value)));
        }

        private static string Hex(byte[] bytes) { return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant(); }
    }

    public sealed class PrivateRoomRoster
    {
        public const int MaxSeats = 4;
        private readonly string[] seats;
        public string Primary => seats[0];
        public int Count { get; }

        private PrivateRoomRoster(string[] seats, int count)
        { this.seats = seats; Count = count; }

        public static PrivateRoomRoster Single(string player)
        {
            if (!PrivatePlayerId.TryDecode(player, out _, out _)) throw new ArgumentException("Invalid private player ID.");
            return new PrivateRoomRoster(new[] { player, "", "", "" }, 1);
        }

        // The four positions correspond to native RacerInputSource 1 through 4.
        // Keep empty slots so joining with controllers 1 and 3 retains routing.
        public string Encode() => string.Join(",", seats);

        public static bool TryParse(string encoded, out PrivateRoomRoster roster)
        {
            roster = null;
            if (encoded == null || encoded.Length > MaxSeats * 32 + MaxSeats - 1) return false;
            var seats = encoded.Split(',');
            if (seats.Length != MaxSeats || seats[0].Length == 0) return false;
            var players = new HashSet<string>(StringComparer.Ordinal);
            for (int index = 0; index < seats.Length; index++)
            {
                string player = seats[index];
                if (player.Length == 0) continue;
                if (!PrivatePlayerId.TryDecode(player, out _, out ulong back) || !players.Add(player)
                    || (index != 0 && back == 0)) return false;
            }
            roster = new PrivateRoomRoster(seats, players.Count);
            return true;
        }

        public bool Contains(string player) => !string.IsNullOrEmpty(player) && Array.IndexOf(seats, player) >= 0;
        public bool MatchesSeat(int inputSource, string player) => inputSource >= 1 && inputSource <= MaxSeats
            && !string.IsNullOrEmpty(player) && seats[inputSource - 1] == player;

        public bool Overlaps(PrivateRoomRoster other)
        {
            foreach (string player in seats)
                if (other.Contains(player)) return true;
            return false;
        }
    }

    public sealed class PrivateAdmissionLedger
    {
        private readonly Dictionary<string, long> used = new Dictionary<string, long>();
        // Call only after successful proof and capacity/identity checks. The
        // owning Mirror server thread serializes acceptance and player binding.
        public bool Consume(PrivateRoomTicket ticket, long now)
        {
            if (ticket == null || ticket.ExpiresAt <= now) return false;
            var expired = new List<string>();
            foreach (var item in used) if (item.Value <= now) expired.Add(item.Key);
            foreach (string key in expired) used.Remove(key);
            // Key the complete verified grant, never a caller-selected nonce.
            string id = ticket.RoomId + ":" + ticket.AdmissionId;
            if (used.Count >= 128 || used.ContainsKey(id)) return false;
            used.Add(id, ticket.ExpiresAt);
            return true;
        }
    }
}
