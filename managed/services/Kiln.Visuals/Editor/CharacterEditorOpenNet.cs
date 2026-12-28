// SPDX-License-Identifier: MIT
// The channel kiln:character_editor v1 (0.2.0-dev.33.42), not required: a server or client without it is never sent anything.
// Messages (integers little-endian):
//   1 server -> client  open:    1.0's CharacterEditor.Open. This Kiln can't open the screen and says so at once
//   2 client -> server  answer:  u64 id (the server's), u32 refusal, str reason
//   3 to 5  a barber draft on a joined server: CharacterEditorDraftNet.cs
namespace Kiln;

internal sealed record CharacterEditorOpenAsk(ulong Id, string Opener)
{
    internal static void Encode(CharacterEditorOpenAsk m, NetWriter w) => w.UInt64(m.Id).String(m.Opener);
    internal static CharacterEditorOpenAsk Decode(ref NetReader r) => new(r.UInt64(), r.String(127));
}

internal sealed record CharacterEditorOpenAnswer(ulong Id, uint Refusal, string Reason)
{
    /// <summary>1.0's CharacterEditorOpenRefusal.Unavailable: the one its server takes a client's own reason with.</summary>
    internal const uint Unavailable = 6;
    internal static void Encode(CharacterEditorOpenAnswer m, NetWriter w) => w.UInt64(m.Id).UInt32(m.Refusal).String(m.Reason);
    internal static CharacterEditorOpenAnswer Decode(ref NetReader r) => new(r.UInt64(), r.UInt32(), r.String(255));
}

internal static class CharacterEditorOpenNet
{
    internal const string ChannelName = "kiln:character_editor";

    private static NetChannel? _channel;
    internal static NetChannel? Channel => _channel;

    // Test seams.
    internal static Func<EntityId, NetPeer?> PeerOf = LivePeerOf;
    internal static Func<NetPeer?> Server = static () => Network.Server;
    internal static Func<CharacterEditorOpenAnswer, bool> SendAnswer = LiveSendAnswer;
    internal static Func<long> Now = static () => Environment.TickCount64;

    private static NetPeer? LivePeerOf(EntityId player) => Network.Available ? Network.PeerOf(player) : null;
    internal static NetPeer? ReadyPeer(EntityId player) =>
        PeerOf(player) is { State: NetPeerState.Ready, IsServer: false } peer && peer.Player == player && peer.HasChannel(ChannelName) ? peer : null;
    private static bool CurrentServer(NetPeer peer) => peer.IsServer && ReferenceEquals(peer, Server()) &&
        peer.State == NetPeerState.Ready && peer.HasChannel(ChannelName);
    private static bool LiveSendAnswer(CharacterEditorOpenAnswer m) => _channel?.SendToServer(m) == true;

    /// <summary>Both sides at Kiln.Visuals' start, before any hello (a hello lists the channels).</summary>
    internal static void OpenChannel()
    {
        if (_channel is not null) return;
        _channel = CharacterEditorDraftNet.Register(Network.Channel(ChannelName, "1", required: false))
            .Register<CharacterEditorOpenAsk>(1, CharacterEditorOpenAsk.Encode,
                static (ref NetReader r) => CharacterEditorOpenAsk.Decode(ref r),
                static (m, ctx) => OnAsk(ctx.Sender, m), NetDirection.ToClient)
            .Register<CharacterEditorOpenAnswer>(2, CharacterEditorOpenAnswer.Encode,
                static (ref NetReader r) => CharacterEditorOpenAnswer.Decode(ref r), null, NetDirection.ToServer);
    }

    /// <summary>Client: a 1.0 server's mod asks for this player's barber screen. It is told at once, instead of waiting for an
    /// answer that never comes.</summary>
    internal static void OnAsk(NetPeer from, CharacterEditorOpenAsk m)
    {
        if (CurrentServer(from))
            SendAnswer(new CharacterEditorOpenAnswer(m.Id, CharacterEditorOpenAnswer.Unavailable, "the player's Kiln can't open the barber screen for a mod"));
    }

    internal static void OnPeerLeft(NetPeer peer) => CharacterEditorDraftNet.OnPeerLeft(peer);

    internal static void OnServerStopping() => CharacterEditorDraftNet.OnServerStopping();

    /// <summary>The channel goes (TestKit between harnesses).</summary>
    internal static void Reset()
    {
        OnServerStopping();
        try { _channel?.Dispose(); } catch { /* closing on reset */ }
        _channel = null;
    }

    internal static void ResetForTests()
    {
        CharacterEditorDraftNet.ResetForTests();
        PeerOf = LivePeerOf;
        Server = static () => Network.Server;
        SendAnswer = LiveSendAnswer;
        Now = static () => Environment.TickCount64;
    }
}
