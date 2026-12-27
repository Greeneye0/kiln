// SPDX-License-Identifier: MIT
namespace Kiln;

// The server sends a complete replacement on change and on a late join. The host's
// two mappings already share the server overlay. Only remote clients consume a copy.
internal static class ShroudSync
{
    private static NetChannel? _channel;
    private static byte[]? _last;
    private static uint _joined;

    internal static void Start()
    {
        if (!Network.Available) return;
        try
        {
            _channel = Network.Channel("kiln:shroud-patches", "1", required: false, maxMessageBytes: 128)
                .Register<byte[]>(1, Encode, Decode, static (votes, _) =>
                {
                    if (!Client.IsRemote) return;
                    _joined = Client.ClientWorldSession;
                    if (!ShroudMapping.Replace(2, _joined, votes))
                        QuestsInternals.Warn("Shroud patches are unavailable in this client world.");
                }, NetDirection.ToClient);
            _channel.Ready += static peer =>
            {
                if (!peer.IsServer && _last is { } votes) _channel!.SendTo(peer, votes);
            };
            Network.Disconnected += static peer =>
            {
                if (!peer.IsServer || _joined == 0) return;
                ShroudMapping.Replace(2, _joined, []);
                _joined = 0;
            };
        }
        catch (Exception ex) { QuestsInternals.Warn($"Shroud patch sync is unavailable: {ex.Message}"); }
    }

    internal static void Reset() => _last = null;

    internal static void Send(byte[] votes)
    {
        if (_last != null && votes.AsSpan().SequenceEqual(_last)) return;
        _last = votes;
        QuestsInternals.RunAs(null, () => _channel?.SendToAll(votes));
    }

    internal static void Encode(byte[] votes, NetWriter w)
    {
        foreach (byte vote in votes) w.Byte(vote);
    }

    internal static byte[] Decode(ref NetReader r)
    {
        byte[] votes = new byte[ShroudMapping.Roots.Length];
        for (int i = 0; i < votes.Length; ++i)
        {
            votes[i] = r.Byte();
            if (votes[i] > 2) throw new NetFormatException("invalid Shroud choice");
        }
        // Same rule as Kiln.Network.TransportPadding (internal to that assembly).
        var rest = r.Rest();
        if (rest.Length > 3 || rest.IndexOfAnyExcept((byte)0) >= 0) throw new NetFormatException("invalid Shroud message length");
        return votes;
    }
}
