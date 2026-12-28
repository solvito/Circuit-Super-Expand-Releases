using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace CircuitSuperExpand.StandaloneRuntime
{
    // Pure admission state machine. The Mirror adapter must disconnect rejected
    // peers, bind the signed roster to connection.authenticationData, and check
    // the seat binding before accepting a native add-player command.
    public sealed class PrivateRoomAdmission
    {
        public sealed class Challenge
        {
            public string Nonce { get; internal set; }
            public string ServerProof { get; internal set; }
        }
        private sealed class Pending
        {
            public PrivateRoomTicket Ticket;
            public string Nonce;
            public string ProofKey;
            public long Deadline;
        }
        private readonly string roomId, signingKey, content;
        private readonly int capacity;
        private readonly bool allowCouch;
        private readonly Dictionary<int, Pending> pending = new Dictionary<int, Pending>();
        private readonly Dictionary<int, PrivateRoomRoster> admitted = new Dictionary<int, PrivateRoomRoster>();
        // A verified watch reservation consumes room seats and identities without
        // granting a native player binding, commands or a place on the current grid.
        private readonly Dictionary<int, PrivateRoomRoster> watching = new Dictionary<int, PrivateRoomRoster>();
        private readonly PrivateAdmissionLedger ledger = new PrivateAdmissionLedger();
        private readonly Func<long?> readSupervisorLease;
        private long leaseExpires;
        private bool closed;
        public int AdmittedCount { get { return admitted.Count; } }
        public int AdmittedDriverCount => admitted.Values.Sum(roster => roster.Count);
        public int WaitingDriverCount => watching.Values.Sum(roster => roster.Count);

        public PrivateRoomAdmission(string roomId, string signingKey, string content, int capacity, long leaseExpires, long now,
            bool allowCouch = false, Func<long?> readSupervisorLease = null)
        {
            if (!PrivateRoomTicket.IsHex(roomId, 32) || !PrivateRoomTicket.IsHex(signingKey, 64)
                || !PrivateRoomTicket.IsHex(content, 64) || capacity < 1 || capacity > 12
                || leaseExpires <= now || leaseExpires - now > 60)
                throw new ArgumentException("Invalid private room configuration.");
            this.roomId = roomId; this.signingKey = signingKey; this.content = content;
            this.capacity = capacity; this.leaseExpires = leaseExpires; this.allowCouch = allowCouch;
            this.readSupervisorLease = readSupervisorLease;
        }

        public bool IsOpen(long now)
        {
            if (!closed && now >= leaseExpires)
            {
                // The supervisor renews independently of the Unity thread.
                // After a long load, consult its current grant before closing.
                long renewed = readSupervisorLease?.Invoke() ?? 0;
                if (renewed <= now) Close();
                else leaseExpires = Math.Min(renewed, now + 60);
            }
            return !closed;
        }

        public bool Renew(long expires, long now)
        {
            if (!IsOpen(now) || expires <= now || expires - now > 60) return false;
            leaseExpires = Math.Max(leaseExpires, expires);
            return true;
        }

        public bool Begin(int connectionId, string encoded, long now, out Challenge challenge)
        {
            challenge = null;
            ExpirePending(now);
            // KCP derives remote connection IDs from an endpoint hash; negative
            // IDs are valid. Only zero is reserved for Mirror's local client.
            if (!IsOpen(now) || connectionId == 0 || pending.ContainsKey(connectionId)
                || admitted.ContainsKey(connectionId) || watching.ContainsKey(connectionId) || pending.Count >= 16)
                return false;
            if (!PrivateRoomTicket.TryValidate(encoded, signingKey, roomId, content, now, out var ticket)
                || !CanReserve(ticket.Roster)) return false;
            var attempt = new Pending { Ticket = ticket, Nonce = PrivateRoomTicket.NewChallenge(),
                ProofKey = ticket.DeriveProofKey(signingKey), Deadline = Math.Min(now + 10, ticket.ExpiresAt) };
            pending.Add(connectionId, attempt);
            challenge = new Challenge { Nonce = attempt.Nonce,
                ServerProof = PrivateRoomTicket.CreateProof(attempt.ProofKey, attempt.Nonce, ticket.ClientNonce, true) };
            return true;
        }

        public bool Complete(int connectionId, string proof, long now, out string playerId)
        {
            bool accepted = CompleteRoster(connectionId, proof, now, out var roster);
            playerId = roster?.Primary;
            return accepted;
        }

        public bool CompleteRoster(int connectionId, string proof, long now, out PrivateRoomRoster roster, bool watch = false)
        {
            roster = null;
            if (!IsOpen(now) || !pending.TryGetValue(connectionId, out var attempt)) return false;
            pending.Remove(connectionId); // One answer per challenge, including a wrong answer.
            if (attempt.Deadline <= now || !CanReserve(attempt.Ticket.Roster)
                || !PrivateRoomTicket.EqualHex(PrivateRoomTicket.CreateProof(attempt.ProofKey, attempt.Nonce,
                    attempt.Ticket.ClientNonce, false), proof)
                || !ledger.Consume(attempt.Ticket, now)) return false;
            // Single owner thread: reserve every seat and consume the proof together.
            roster = attempt.Ticket.Roster;
            (watch ? watching : admitted).Add(connectionId, roster);
            return true;
        }

        public bool Promote(int connectionId, long now)
        {
            if (!IsOpen(now) || !watching.TryGetValue(connectionId, out var roster)) return false;
            watching.Remove(connectionId);
            admitted.Add(connectionId, roster);
            return true;
        }

        private bool CanReserve(PrivateRoomRoster roster) => (allowCouch || roster.Count == 1)
            && AdmittedDriverCount + WaitingDriverCount + roster.Count <= capacity
            && !admitted.Values.Any(existing => existing.Overlaps(roster))
            && !watching.Values.Any(existing => existing.Overlaps(roster));

        public bool MatchesPlayer(int connectionId, string playerId, long now)
        {
            return IsOpen(now) && admitted.TryGetValue(connectionId, out var bound) && bound.Primary == playerId;
        }

        public bool MatchesSeat(int connectionId, int inputSource, string playerId, long now) => IsOpen(now)
            && admitted.TryGetValue(connectionId, out var bound) && bound.MatchesSeat(inputSource, playerId);

        public void Disconnect(int connectionId)
        {
            pending.Remove(connectionId);
            admitted.Remove(connectionId);
            watching.Remove(connectionId);
        }

        public void Close()
        {
            closed = true;
            pending.Clear();
            admitted.Clear();
            watching.Clear();
        }

        private void ExpirePending(long now)
        {
            var expired = new List<int>();
            foreach (var item in pending) if (item.Value.Deadline <= now) expired.Add(item.Key);
            foreach (int id in expired) pending.Remove(id);
        }
    }

    public static class PrivatePlayerId
    {
        // FireGuid's front and back are distinct ulong fields, not Guid byte
        // order and not a zero-padded PlayFab cache string. Keep both halves.
        public static string Encode(ulong front, ulong back)
        { return front.ToString("x16", CultureInfo.InvariantCulture) + back.ToString("x16", CultureInfo.InvariantCulture); }

        public static bool TryDecode(string encoded, out ulong front, out ulong back)
        {
            front = back = 0;
            return PrivateRoomTicket.IsHex(encoded, 32)
                && ulong.TryParse(encoded.Substring(0, 16), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out front)
                && ulong.TryParse(encoded.Substring(16, 16), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out back)
                && (front != 0 || back != 0);
        }
    }
}
