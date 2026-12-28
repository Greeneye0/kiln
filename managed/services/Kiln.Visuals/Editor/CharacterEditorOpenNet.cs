// SPDX-License-Identifier: MIT
// CharacterEditor.Open(player): the server asks one player's client over the channel kiln:character_editor v1 (1.0). Not
// required: a client without it (no Kiln, or 33.x) is refused with NoKiln here and never sent anything. A hosting player's
// own game is asked in process.
// Messages (integers little-endian):
//   1 server -> client  open:    u64 id (the server's), str the id of the mod that asks
//   2 client -> server  answer:  u64 id, u32 refusal (CharacterEditorOpenRefusal, 0 = the screen shows), str reason
//   3 to 5  a barber draft on a joined server: CharacterEditorDraftNet.cs
using System.Reflection;
using System.Text;

namespace Kiln;

internal sealed record CharacterEditorOpenAsk(ulong Id, string Opener)
{
    internal const int OpenerBytes = 127;
    internal static void Encode(CharacterEditorOpenAsk m, NetWriter w) =>
        w.UInt64(m.Id).String(CharacterEditorOpenNet.Clip(m.Opener, OpenerBytes));
    internal static CharacterEditorOpenAsk Decode(ref NetReader r) => new(r.UInt64(), r.String(OpenerBytes));
}

internal sealed record CharacterEditorOpenAnswer(ulong Id, uint Refusal, string Reason)
{
    internal const int ReasonBytes = 255;
    internal static void Encode(CharacterEditorOpenAnswer m, NetWriter w) =>
        w.UInt64(m.Id).UInt32(m.Refusal).String(CharacterEditorOpenNet.Clip(m.Reason, ReasonBytes));
    internal static CharacterEditorOpenAnswer Decode(ref NetReader r) => new(r.UInt64(), r.UInt32(), r.String(ReasonBytes));
}

internal static class CharacterEditorOpenNet
{
    internal const string ChannelName = "kiln:character_editor";
    internal const long AnswerMs = 10_000;

    private sealed record Asked(CharacterEditorOpening.Request Request, NetPeer Peer, long Until);

    private static readonly object Sync = new();
    private static readonly Dictionary<ulong, Asked> Waiting = [];
    private static ulong _next;
    private static NetChannel? _channel;
    internal static NetChannel? Channel => _channel;
    private static IDisposable? _tick;  // only while something waits

    // Test seams.
    internal static Func<EntityId, NetPeer?> PeerOf = LivePeerOf;
    internal static Func<NetPeer?> Server = static () => Network.Server;
    internal static Func<NetPeer, CharacterEditorOpenAsk, bool> SendAsk = LiveSendAsk;
    internal static Func<CharacterEditorOpenAnswer, bool> SendAnswer = LiveSendAnswer;
    internal static Func<long> Now = static () => Environment.TickCount64;

    private static NetPeer? LivePeerOf(EntityId player) => Network.Available ? Network.PeerOf(player) : null;
    internal static NetPeer? ReadyPeer(EntityId player) =>
        PeerOf(player) is { State: NetPeerState.Ready, IsServer: false } peer && peer.Player == player && peer.HasChannel(ChannelName) ? peer : null;
    private static bool CurrentServer(NetPeer peer) => peer.IsServer && ReferenceEquals(peer, Server()) &&
        peer.State == NetPeerState.Ready && peer.HasChannel(ChannelName);
    private static bool LiveSendAsk(NetPeer peer, CharacterEditorOpenAsk m) => _channel?.SendTo(peer, m) == true;
    private static bool LiveSendAnswer(CharacterEditorOpenAnswer m) => _channel?.SendToServer(m) == true;

    internal static int WaitingCount { get { lock (Sync) return Waiting.Count; } }

    /// <summary>Both sides at Kiln.Visuals' start, before any hello (a hello lists the channels).</summary>
    internal static void OpenChannel()
    {
        if (_channel is not null) return;
        _channel = CharacterEditorDraftNet.Register(Network.Channel(ChannelName, "1", required: false))
            .Register<CharacterEditorOpenAsk>(1, CharacterEditorOpenAsk.Encode,
                static (ref NetReader r) => CharacterEditorOpenAsk.Decode(ref r),
                static (m, ctx) => { if (!ctx.OverHiddenLines) OnAsk(ctx.Sender, m); }, NetDirection.ToClient)
            .Register<CharacterEditorOpenAnswer>(2, CharacterEditorOpenAnswer.Encode,
                static (ref NetReader r) => CharacterEditorOpenAnswer.Decode(ref r),
                static (m, ctx) => OnAnswer(ctx.Sender, m), NetDirection.ToServer);
    }

    // ---- Server ----

    private static bool IsOwnPlayer(EntityId player)
    {
        var host = CharacterEditorRuntime.Host;
        return !player.IsNone && host.IsHosting && host.LocalPlayer == player;
    }

    internal static bool CanOpenFor(EntityId player)
    {
        VisualsRuntime.RequireServerTick("CharacterEditor.CanOpenFor");
        VisualsRuntime.EnsureStarted();
        return IsOwnPlayer(player) ? CharacterEditorOpening.CanOpen(out _) : ReadyPeer(player) is not null;
    }

    internal static Task<CharacterEditorOpenResult> Open(EntityId player, Assembly caller, CancellationToken ct)
    {
        const string api = "CharacterEditor.Open";
        if (!ModContext.TryCaller(api, caller, out _)) return CharacterEditorOpening.Unloaded(player);
        VisualsRuntime.RequireServerTick(api);
        if (!player.IsPlayer) throw new ArgumentException($"{api}: {player} is not a player", nameof(player));
        VisualsRuntime.EnsureStarted();
        var owner = CharacterEditorRuntime.RequireOwner(api, caller, out var mod);
        if (CharacterEditorRuntime.Unloaded(api, mod) || !CharacterEditorRuntime.WatchMod(mod)) return CharacterEditorOpening.Unloaded(player);
        if (IsOwnPlayer(player)) return CharacterEditorOpening.Open(mod, owner, player, ct);
        if (ct.IsCancellationRequested) return Task.FromCanceled<CharacterEditorOpenResult>(ct);

        var request = new CharacterEditorOpening.Request(owner, CharacterEditorOpening.OpenerOf(mod), player);
        if (CharacterEditorRuntime.Host.IsDead(player))
            Refuse(request, CharacterEditorOpenRefusal.Dead);
        else if (ReadyPeer(player) is not { } peer)
            Refuse(request, CharacterEditorOpenRefusal.NoKiln);
        else
        {
            var until = Now() + AnswerMs;
            bool sent;
            lock (Sync)
            {
                if (mod is { Gone: true }) return CharacterEditorOpening.Unloaded(player);
                if (ct.IsCancellationRequested) return Task.FromCanceled<CharacterEditorOpenResult>(ct);
                request.Id = ++_next;
                Waiting[request.Id] = new Asked(request, peer, until);
                // Enqueue this one message before retirement can remove the wait. No reply is awaited under Sync.
                sent = SendAsk(peer, new CharacterEditorOpenAsk(request.Id, request.Opener));
                if (!sent) Waiting.Remove(request.Id);
                else if (Waiting.Count != 0) _tick ??= ServiceTick.Add("kiln character editor open", static (in TickInfo _) => Expire());
            }
            if (!sent)
                request.End(CharacterEditorOpenRefusal.NoAnswer, "the question could not be sent to the player's game");
            // The question is on its way: the client's screen is not taken back, only the answer no longer waited for.
            request.Watch(ct, () => { if (Take(request.Id) is not null) request.Cancel(ct); });
            if (mod is { Gone: true }) OnOwnerUnloaded(owner);  // the unload ran while the request was made
        }
        return request.Tcs.Task;
    }

    private static void Refuse(CharacterEditorOpening.Request request, CharacterEditorOpenRefusal why, string? message = null) =>
        request.End(why, message ?? CharacterEditorOpening.Words(why));

    private static Asked? Take(ulong id, NetPeer? from = null)
    {
        lock (Sync)
        {
            if (!Waiting.TryGetValue(id, out var asked) || (from is not null && !ReferenceEquals(asked.Peer, from))) return null;
            Waiting.Remove(id);
            QuietLocked();
            return asked;
        }
    }

    private static List<CharacterEditorOpening.Request> TakeWhere(Func<Asked, bool> which)
    {
        List<CharacterEditorOpening.Request> taken = [];
        lock (Sync)
        {
            foreach (var (id, asked) in Waiting.ToArray())
            {
                if (!which(asked)) continue;
                Waiting.Remove(id);
                taken.Add(asked.Request);
            }
            QuietLocked();
        }
        return taken;
    }

    private static void QuietLocked()
    {
        if (Waiting.Count != 0) return;
        _tick?.Dispose();
        _tick = null;
    }

    /// <summary>A client's answer: only from the client that was asked.</summary>
    internal static void OnAnswer(NetPeer from, CharacterEditorOpenAnswer m)
    {
        if (Take(m.Id, from) is not { } asked) return;
        if (Now() >= asked.Until)
        {
            Refuse(asked.Request, CharacterEditorOpenRefusal.NoAnswer);
            return;
        }
        // What a client can say; a number a newer Kiln added is a refusal this one has no name for.
        var why = m.Refusal <= (uint)CharacterEditorOpenRefusal.Dead ? (CharacterEditorOpenRefusal)m.Refusal : CharacterEditorOpenRefusal.Unavailable;
        // Only an unavailable feature needs the client's detail. Keep the result a single line in server logs.
        Refuse(asked.Request, why, why == CharacterEditorOpenRefusal.Unavailable && SingleLine(m.Reason) ? m.Reason : null);
    }

    internal static void Expire()
    {
        var now = Now();
        foreach (var request in TakeWhere(a => a.Until <= now)) Refuse(request, CharacterEditorOpenRefusal.NoAnswer);
    }

    internal static void OnPeerLeft(NetPeer peer)
    {
        CharacterEditorDraftNet.OnPeerLeft(peer);
        foreach (var request in TakeWhere(a => ReferenceEquals(a.Peer, peer)))
            Refuse(request, CharacterEditorOpenRefusal.NoAnswer, "the player left");
    }

    internal static void OnServerStopping()
    {
        CharacterEditorDraftNet.OnServerStopping();
        foreach (var request in TakeWhere(static _ => true))
            Refuse(request, CharacterEditorOpenRefusal.NoAnswer, "the server is stopping");
    }

    internal static void OnOwnerUnloaded(ulong owner)
    {
        foreach (var request in TakeWhere(a => a.Request.Owner == owner)) request.Cancel();
    }

    // ---- Client ----

    /// <summary>A server's mod asks for this player's screen: Kiln's own request, answered once.</summary>
    internal static void OnAsk(NetPeer from, CharacterEditorOpenAsk m)
    {
        if (!CurrentServer(from) || CharacterEditorRuntime.Host.IsHosting || CharacterEditorRuntime.Host.IsDedicatedServer) return;
        CharacterEditorRuntime.EnsureStarted();
        CharacterEditorOpening.Ask(new CharacterEditorOpening.Request(CharacterEditorRuntime.GetDraftOverlayOwner(),
            SingleLine(m.Opener) ? m.Opener : "unknown", CharacterEditorRuntime.Host.LocalPlayer,
            r =>
            {
                if (CurrentServer(from)) SendAnswer(new CharacterEditorOpenAnswer(m.Id, (uint)r.Refusal, r.Reason ?? ""));
            }));
    }

    private static bool SingleLine(string text) =>
        !string.IsNullOrWhiteSpace(text) && !text.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029');

    internal static string Clip(string text, int bytes)
    {
        if (Encoding.UTF8.GetByteCount(text) <= bytes) return text;
        Span<byte> room = stackalloc byte[bytes];
        Encoding.UTF8.GetEncoder().Convert(text, room, flush: false, out var chars, out _, out _);
        if (chars > 0 && char.IsHighSurrogate(text[chars - 1])) chars--;
        return text[..chars];
    }

    /// <summary>The server's requests and the channel go (TestKit between harnesses).</summary>
    internal static void Reset()
    {
        OnServerStopping();
        try { _channel?.Dispose(); } catch { /* closing on reset */ }
        _channel = null;
    }

    internal static void ResetForTests()
    {
        lock (Sync)
        {
            Waiting.Clear();
            QuietLocked();
        }
        CharacterEditorDraftNet.ResetForTests();
        PeerOf = LivePeerOf;
        Server = static () => Network.Server;
        SendAsk = LiveSendAsk;
        SendAnswer = LiveSendAnswer;
        Now = static () => Environment.TickCount64;
    }
}
