// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>The client side runs on the connection's frame pump. Never wait for a client
/// world tick to answer an admission challenge. No mod code or wire-selected callback runs here.</summary>
internal sealed class LibraryClientProof(LibraryProtocol protocol, LibraryPeerEvidence inventory)
{
    private Guid _nonce;
    private byte[]? _challenge;
    private byte[]? _grant;
    private LibraryTraffic? _traffic;
    private bool Available => inventory.Role is LibraryEndpoint.JoinedClient or LibraryEndpoint.HostedClient &&
        inventory.World != 0 && inventory.Selection == protocol.Agreement.ClientDigest && inventory.Current;
    internal bool Lost => _nonce != Guid.Empty && !Available;

    internal string? Declare()
    {
        Close();
        if (!Available) return null;
        _nonce = Guid.NewGuid();
        return $"{_nonce:N}.{protocol.Commitment}";
    }

    internal void Close()
    {
        _traffic?.Close();
        _traffic = null;
        _nonce = default;
        _challenge = null;
        _grant = null;
    }

    internal bool Active => _traffic is { Current: true };
    internal LibraryTraffic.Delivery? Take() => _traffic?.Take();
    internal bool Send(ReadOnlySpan<byte> bytes, Func<ushort, byte[], bool> send) =>
        _traffic?.Send(bytes, send) == true;

    // Never accept a second challenge/grant for one declaration. A new declaration gets
    // a new nonce even on the same socket, for identical bytes and the same channel ID.
    internal bool Receive(ushort id, ReadOnlySpan<byte> frame, Func<ushort, byte[], bool> send)
    {
        if (!Available) { Close(); return false; }
        if (_nonce == default) return false;
        if (id == LibraryProtocol.Reply) return _traffic?.Accept(id, frame) == true;
        if (id is LibraryProtocol.Start or LibraryProtocol.Revoke)
        {
            if (_grant is null || !frame.SequenceEqual(_grant)) return false;
            if (id == LibraryProtocol.Revoke) { Close(); return true; }
            if (_traffic is not null) return false;
            _traffic = new(_grant, false, () => Available);
            return true;
        }
        if (id == LibraryProtocol.Challenge && _challenge is null && protocol.Matches(frame, _nonce))
        {
            _challenge = frame.ToArray();
            if (send(LibraryProtocol.Response, frame.ToArray())) return true;
        }
        else if (id == LibraryProtocol.Grant && _challenge is not null && _grant is null &&
            frame.Length == LibraryProtocol.GrantBytes && frame[..LibraryProtocol.ChallengeBytes].SequenceEqual(_challenge) &&
            new Guid(frame[LibraryProtocol.ChallengeBytes..]) != Guid.Empty)
        {
            _grant = frame.ToArray();
            if (send(LibraryProtocol.Receipt, frame.ToArray())) return true;
        }
        else return false;
        Close();
        return false;
    }
}
