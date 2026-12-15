// SPDX-License-Identifier: MIT
namespace Kiln;

// Client half of the controlled two-role transport. Only the client frame pump enters
// these methods. The server half observes it through ordinary protocol frames.
internal sealed partial class NetLibrarySession
{
    private NetPeer? _link;
    private LibraryClientProof? _client;
    private ushort? _mapped;

    internal bool AttachClient(LibraryProtocol protocol, LibraryPeerEvidence inventory)
    {
        if (NetEngine.ServerLink is not { } link || NetNative.TestTransport is null ||
            inventory.Role != (NetEngine.HostingHere ? LibraryEndpoint.HostedClient : LibraryEndpoint.JoinedClient) ||
            !inventory.Current ||
            inventory.Selection != protocol.Agreement.ClientDigest || NetModCalls.Caller is not null) return false;
        CloseClient();
        _client = new(protocol, inventory);
        _link = link;
        if (link.State == NetPeerState.Ready) NetEngine.RefreshHandshake();
        return true;
    }

    internal void DeclareClient(Dictionary<string, string> props)
    {
        if (_link is null || _link != NetEngine.ServerLink || _client is null) return;
        props.Remove(LibraryProtocol.Property);
        if (_client.Declare() is { } value) props[LibraryProtocol.Property] = value;
    }

    internal void CheckClient()
    {
        if (_client is not { Lost: true }) return;
        // The hello omits the lost evidence. Enforce the same rule even if the
        // channel table has not changed or the world does not tick.
        NetEngine.RefreshHandshake();
        CloseClient();
    }

    internal void MappedClient(NetPeer link)
    {
        if (_link != link) return;
        if (!link.Channels.TryGetValue(LibraryProtocol.Channel, out var id) || _mapped is { } old && old != id)
            CloseClient();
        else _mapped = id;
    }

    internal void CloseClient()
    {
        _client?.Close();
        _client = null;
        _link = null;
        _mapped = null;
    }

    private bool ToServer(ushort id, byte[] body) =>
        _link is { State: NetPeerState.Ready } link && NetEngine.ServerLink == link &&
        NetNative.MaxFrame >= body.Length + Wire.HeaderSize + 4 && _channel.SendRaw(link, id, body);

    private void ReceiveClient(NetPeer link, ushort id, ReadOnlySpan<byte> body)
    {
        if (link == _link) _client?.Receive(id, body, ToServer);
    }

    internal bool ClientAdmitted => _client is { Active: true };
    internal bool Request(ReadOnlySpan<byte> message) => _client?.Send(message, ToServer) == true;
    internal LibraryTraffic.Delivery? TakeReply() => _client?.Take();
}
