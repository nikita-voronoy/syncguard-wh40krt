using System;
using System.Collections.Generic;
using System.Globalization;

namespace SyncGuard.Logic
{
    /// <summary>
    /// A decision travels inside the same reliable LoadSave event as the invitation.
    /// A download may only use the packet from the sender the game actually selected.
    /// Nothing is applied until the transfer succeeds and the game loads the save.
    /// </summary>
    public sealed class FixSchedule
    {
        public const string Capability = "load.fixes/2";
        public const int MaxBytes = 4096;
        private readonly Dictionary<int, byte[]> _packets = new Dictionary<int, byte[]>();
        private readonly Dictionary<int, int> _accepted = new Dictionary<int, int>();
        private List<string>? _sending;
        private List<string>? _selected;

        public FixSchedule(int lastSequence = 0)
        {
            LastSequence = lastSequence;
        }

        public int LastSequence { get; private set; }

        public bool HasDecision => _selected != null;

        // Older hosts intersect literal IDs. Advertising only namespaced IDs keeps their
        // negotiated set empty in mixed rooms, matching our empty-packet fallback.
        public static string Advertise(string id) => "load2/" + id;

        public byte[] PrepareUpload(int sender, int[] actors, IReadOnlyList<PeerCaps?> peers, List<string> offered)
        {
            _selected = null;
            _sending = new List<string>();
            string? roster = Roster(sender, actors);
            if (roster == null || actors.Length != peers.Count || actors.Length < 2)
            {
                return Array.Empty<byte>();
            }

            foreach (PeerCaps? peer in peers)
            {
                if (peer == null || peer.Protocol != PeerCaps.CurrentProtocol || !peer.Has(Capability))
                {
                    return Array.Empty<byte>();
                }
            }

            var common = Negotiation.CommonFeatures(peers);
            foreach (string id in offered)
            {
                if (common.Contains(Advertise(id)) && !_sending.Contains(id))
                {
                    _sending.Add(id);
                }
            }
            _sending.Sort(StringComparer.Ordinal);
            var ids = new List<string>(_sending) { roster + "/" + _sending.Count.ToString(CultureInfo.InvariantCulture) };
            byte[] packet = new FixSetMessage(checked(++LastSequence), ids).Encode();
            if (packet.Length > MaxBytes)
            {
                _sending.Clear();
                return Array.Empty<byte>();
            }
            return packet;
        }

        public void Sent(bool success)
        {
            _selected = success ? _sending : null;
            _sending = null;
        }

        public void Observe(int sender, ReadOnlySpan<byte> packet)
        {
            _packets.Remove(sender);
            if (sender > 0 && packet.Length <= MaxBytes)
            {
                // Photon owns this buffer only until OnMessage returns.
                _packets[sender] = packet.ToArray();
            }
        }

        public bool BeginDownload(int sender, int[] actors, List<string> offered)
        {
            _selected = null;
            _sending = null;
            if (!_packets.TryGetValue(sender, out byte[]? packet))
            {
                return false;
            }
            _packets.Remove(sender);
            if (packet.Length == 0)
            {
                // The sender may have no mod, or a player without this protocol.
                _selected = new List<string>();
                return true;
            }

            string? roster = Roster(sender, actors);
            if (roster == null || !FixSetMessage.TryDecode(packet, packet.Length, out var msg)
                || msg!.Epoch <= 0 || msg.Ids.Count == 0
                || !new ReadOnlySpan<byte>(packet).SequenceEqual(msg.Encode())
                || (_accepted.TryGetValue(sender, out int last) && msg.Epoch <= last))
            {
                return false;
            }

            // The roster marker starts with @ and sorts before every lowercase fix ID.
            var set = FixSetMessage.Intersect(msg.Ids, offered);
            string tag = roster + "/" + set.Count.ToString(CultureInfo.InvariantCulture);
            if (msg.Ids.Count != set.Count + 1 || msg.Ids[0] != tag)
            {
                return false;
            }

            _accepted[sender] = msg.Epoch;
            _selected = set;
            return true;
        }

        public List<string>? Commit()
        {
            var decision = _selected;
            if (decision != null)
            {
                Cancel();
            }
            return decision;
        }

        public void Cancel()
        {
            _packets.Clear();
            _selected = null;
            _sending = null;
        }

        public void Reset()
        {
            Cancel();
            _accepted.Clear();
            // Keep the local sequence across rooms. A reconnect may preserve the actor ID.
        }

        private static string? Roster(int sender, int[] actors)
        {
            if (sender <= 0 || Array.IndexOf(actors, sender) < 0)
            {
                return null;
            }
            int[] sorted = (int[])actors.Clone();
            Array.Sort(sorted);
            var parts = new List<string>();
            int previous = 0;
            foreach (int actor in sorted)
            {
                if (actor <= previous)
                {
                    return null;
                }
                previous = actor;
                parts.Add(actor.ToString(CultureInfo.InvariantCulture));
            }
            return "@" + sender.ToString(CultureInfo.InvariantCulture) + "/" + string.Join(".", parts);
        }
    }
}
