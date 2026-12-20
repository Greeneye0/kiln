// SPDX-License-Identifier: MIT
// The owner's game orders its own pets (19d §4.8: "client commands require an explicit user action ... and a reliable
// channel; rendering itself never sends or awaits"). A Kiln client sends one command on kiln:pets v1 (message 2, fixed
// size); the server takes it from that peer's own player only, rate-limited, asks the mods (PetCommandRequestedEvent: the
// mod's veto), runs it through the same Pets requests a mod calls (the roster checks the owner, the revision, the target
// rule, the broker's leases), and answers that peer alone (message 3). A request id makes a resend the same request.
// A server without this sends no answer: the client's task ends NoAnswer. Nothing here is a policy of Kiln's: whether a
// player may order a pet from their game is the mods' (the event), and every rule of the pet still holds.
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;

namespace Kiln;

/// <summary>What an owner's game asks of one of its pets (<see cref="PetsClient.Send"/>). Since 0.2.0-dev.32.</summary>
public enum PetCommandKind : byte
{
    /// <summary><see cref="Pets.Summon"/>: a body (or a downed pet's recovery anchor) next to its owner.</summary>
    Summon = 0,
    /// <summary><see cref="Pets.Dismiss"/>.</summary>
    Dismiss = 1,
    /// <summary><see cref="Pets.Command"/> with <see cref="PetOrder.Follow"/>.</summary>
    Follow = 2,
    /// <summary><see cref="Pets.Command"/> with <see cref="PetOrder.Stay"/>.</summary>
    Stay = 3,
    /// <summary><see cref="Pets.Command"/> with <see cref="PetOrder.Attack"/> on <see cref="PetCommand.Target"/>.</summary>
    Attack = 4,
    /// <summary><see cref="Pets.Revive"/> (the cost from the owner's first slot that holds it whole).</summary>
    Revive = 5,
    /// <summary><see cref="Pets.CancelRevive"/> of <see cref="PetCommand.ReviveRequest"/>.</summary>
    CancelRevive = 6,
    /// <summary><see cref="Pets.Release"/>.</summary>
    Release = 7,
}

/// <summary>One command an owner's game sends for one of its pets. Since 0.2.0-dev.32.</summary>
/// <param name="Kind">What to do.</param>
/// <param name="Pet">The pet (from <see cref="PetsClient.Snapshot"/>).</param>
public sealed record PetCommand(PetCommandKind Kind, PetId Pet)
{
    /// <summary>The request's id: a new one per intended action, the same one for a resend (the server gives its first
    /// answer again for 10 minutes).</summary>
    public Guid RequestId { get; init; } = Guid.NewGuid();
    /// <summary>0: any; else the pet's state revision the command was made on (<see cref="PetViewEntry.StateRevision"/>):
    /// <c>StaleRevision</c> when the pet moved on.</summary>
    public ulong ExpectedStateRevision { get; init; }
    /// <summary>The target of <see cref="PetCommandKind.Attack"/> (the server's entity id, as this game sees it); none
    /// otherwise.</summary>
    public EntityId Target { get; init; }
    /// <summary>The revive channel <see cref="PetCommandKind.CancelRevive"/> cancels (<see cref="PetViewEntry.ReviveRequest"/>).</summary>
    public Guid ReviveRequest { get; init; }
}

/// <summary>The server's answer to a <see cref="PetCommand"/>. Since 0.2.0-dev.32.</summary>
/// <param name="Ok">True when the pet did what was asked (or had: an idempotent repeat).</param>
/// <param name="Reason">Why not: the request's own refusal (<c>NotOwner</c>, <c>Busy</c>, <c>StaleRevision</c>,
/// <c>TargetProtected</c>, ...), <c>RefusedByMod</c> (a mod's <see cref="PetCommandRequestedEvent"/>), <c>RateLimited</c>,
/// <c>NotInGame</c>, <c>Unavailable</c> (the server has no pets here), <c>NoAnswer</c> (none in 10 s: a server without
/// it), <c>Disconnected</c>, or <c>NotSent</c>.</param>
/// <param name="RequestId">The command's request id (<see cref="PetCommand.RequestId"/>).</param>
/// <param name="StateRevision">The pet's state revision after it (0 when unknown).</param>
public sealed record PetCommandAnswer(bool Ok, string? Reason, Guid RequestId, ulong StateRevision) : IKilnResult
{
    /// <summary>Why not, as a value (<see cref="PetRefusal.RateLimited"/>, <see cref="PetRefusal.RefusedByMod"/>, ...):
    /// <see cref="PetRefusal.None"/> when <see cref="Ok"/>. Decide on this; <see cref="Reason"/> is for logs.</summary>
    public PetRefusal Refusal => RefusalWords.Of(Ok, Reason, PetRefusal.None, PetRefusal.Other);
}

/// <summary>An owner's game sent a command for a pet (<see cref="PetsClient.Send"/>). Cancel it to refuse (the game gets
/// <c>RefusedByMod</c> with <see cref="Reason"/>; nothing changes). Whether players may order their pets from their own
/// game, and which orders, is the mods' choice; a command no handler cancels runs as the same request a mod makes, with
/// every rule of the pet (its owner, its target rule, its revive cost). Posted on the server tick thread before anything
/// runs. Since 0.2.0-dev.32.</summary>
[ServerOnly]
public sealed class PetCommandRequestedEvent : CancelableEvent
{
    internal PetCommandRequestedEvent(PlayerRef player, PetCommand command, PetSnapshot? pet) => (Player, Command, Pet) = (player, command, pet);
    /// <summary>The player whose game sent it.</summary>
    public PlayerRef Player { get; }
    /// <summary>The command.</summary>
    public PetCommand Command { get; }
    /// <summary>The pet as the server has it now; null when the server does not know it (the request then refuses).</summary>
    public PetSnapshot? Pet { get; }
    /// <summary>The reason the game is told when a handler cancels; default "a mod refused it".</summary>
    public string Reason { get; set; } = "a mod refused it";
}

/// <summary>kiln:pets v1, messages 2 (a command, client to server) and 3 (its answer, server to that client). Fixed or
/// bounded sizes, checked before anything is allocated.</summary>
internal static class PetCommandCodec
{
    public const ushort CommandMessage = 2, AnswerMessage = 3;
    public const int CommandBytes = 1 + 16 + 16 + 1 + 8 + 4 + 16, MaxReasonBytes = 200, MaxAnswerBytes = 1 + 16 + 1 + 8 + 1 + MaxReasonBytes;

    public static byte[] Write(PetCommand c)
    {
        if (c.RequestId == Guid.Empty) throw new ArgumentException("a command needs a request id");
        var b = new byte[CommandBytes];
        b[0] = PetViewCodec.Protocol;
        c.RequestId.TryWriteBytes(b.AsSpan(1, 16));
        c.Pet.Value.TryWriteBytes(b.AsSpan(17, 16));
        b[33] = (byte)c.Kind;
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(34), c.ExpectedStateRevision);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(42), c.Target.Value);
        c.ReviveRequest.TryWriteBytes(b.AsSpan(46, 16));
        return b;
    }

    /// <summary>A command, or null with why it was refused.</summary>
    public static PetCommand? Read(ReadOnlySpan<byte> data, out string? error)
    {
        error = null;
        if (data.Length != CommandBytes) { error = data.Length > CommandBytes ? "oversized" : "truncated"; return null; }
        if (data[0] != PetViewCodec.Protocol) { error = "protocol"; return null; }
        var op = new Guid(data.Slice(1, 16));
        var pet = new Guid(data.Slice(17, 16));
        var kind = data[33];
        if (op == Guid.Empty) { error = "no operation id"; return null; }
        if (pet == Guid.Empty) { error = "no pet"; return null; }
        if (kind > (byte)PetCommandKind.Release) { error = "unknown command"; return null; }
        var target = new EntityId(BinaryPrimitives.ReadUInt32LittleEndian(data[42..]));
        var revive = new Guid(data.Slice(46, 16));
        var c = new PetCommand((PetCommandKind)kind, new PetId(pet))
        {
            RequestId = op, ExpectedStateRevision = BinaryPrimitives.ReadUInt64LittleEndian(data[34..]), Target = target, ReviveRequest = revive,
        };
        if (c.Kind == PetCommandKind.Attack && target.IsNone) { error = "an attack needs a target"; return null; }
        if (c.Kind == PetCommandKind.CancelRevive && revive == Guid.Empty) { error = "no revive operation"; return null; }
        return c;
    }

    public static byte[] WriteAnswer(PetCommandAnswer a)
    {
        var reason = Encoding.UTF8.GetBytes(a.Reason ?? "");
        if (reason.Length > MaxReasonBytes)
        {
            var n = MaxReasonBytes;
            while (n > 0 && (reason[n] & 0xC0) == 0x80) n--;   // never inside a UTF-8 sequence
            reason = reason[..n];
        }
        var b = new byte[1 + 16 + 1 + 8 + 1 + reason.Length];
        b[0] = PetViewCodec.Protocol;
        a.RequestId.TryWriteBytes(b.AsSpan(1, 16));
        b[17] = a.Ok ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(18), a.StateRevision);
        b[26] = (byte)reason.Length;
        reason.CopyTo(b.AsSpan(27));
        return b;
    }

    public static PetCommandAnswer? ReadAnswer(ReadOnlySpan<byte> data, out string? error)
    {
        error = null;
        if (data.Length > MaxAnswerBytes) { error = "oversized"; return null; }
        if (data.Length < 27) { error = "truncated"; return null; }
        if (data[0] != PetViewCodec.Protocol) { error = "protocol"; return null; }
        if (data[17] > 1) { error = "value out of range"; return null; }
        var n = data[26];
        if (n > MaxReasonBytes) { error = "reason too long"; return null; }
        if (data.Length != 27 + n) { error = data.Length < 27 + n ? "truncated" : "trailing bytes"; return null; }
        var ok = data[17] == 1;
        var reason = n == 0 ? null : Encoding.UTF8.GetString(data.Slice(27, n));
        return new PetCommandAnswer(ok, reason, new Guid(data.Slice(1, 16)), BinaryPrimitives.ReadUInt64LittleEndian(data[18..]));
    }
}

/// <summary>The server's side of owners' commands (tick thread): one peer's commands come only from that peer's own player,
/// at most <see cref="Rate"/> a second (a burst of <see cref="Burst"/>); the mods may refuse; the request runs as
/// <see cref="Pets"/> runs a mod's; the answer goes back to that peer alone, at the next pets tick after it settles.</summary>
internal sealed class PetCommandHost
{
    public const double Rate = 8, Burst = 16;

    /// <summary>A command's sender: the peer's id and its player's entity (none: the peer has no player in game).</summary>
    internal readonly record struct Sender(uint Peer, EntityId Player);

    // the seams a game fills (tests replace them)
    internal Func<EntityId, PlayerRef> PlayerOf { get; init; } = DefaultPlayer;
    internal Func<PetId, PetSnapshot?> PetOf { get; init; } = DefaultPet;
    internal Func<PetCommandRequestedEvent, PetCommandRequestedEvent> Ask { get; init; } = e => Events.Post(e);
    internal Func<PlayerRef, PetCommand, Task<PetResult>> Run { get; init; } = DefaultRun;

    private readonly Dictionary<uint, (double Tokens, double At)> _buckets = [];
    private readonly ConcurrentQueue<(uint Peer, PetCommandAnswer Answer)> _answers = new();

    /// <summary>Answers waiting for <see cref="Flush"/>.</summary>
    internal int Waiting => _answers.Count;

    /// <summary>A command arrived from <paramref name="from"/> (tick thread). The answer is queued for <see cref="Flush"/>,
    /// at once for a refusal, when its request settles otherwise. A malformed command gets no answer (nothing in it can be
    /// trusted to name the request).</summary>
    public void Receive(Sender from, ReadOnlySpan<byte> body, double now)
    {
        var c = PetCommandCodec.Read(body, out var error);
        if (c is null)
        {
            PetsRuntime.Log(LogLevel.Debug, $"Kiln.Pets: a pet command from peer 0x{from.Peer:x} was refused: {error}");
            return;
        }
        Receive(from, c, now);
    }

    public void Receive(Sender from, PetCommand c, double now)
    {
        if (from.Player.IsNone)
        {
            Answer(from.Peer, c, false, "NotInGame: the game that sent it has no player in this world");
            return;
        }
        if (!Take(from.Peer, now))
        {
            Answer(from.Peer, c, false, $"RateLimited: at most {Rate:0} pet commands a second from one game");
            return;
        }
        var who = PlayerOf(from.Player);
        PetSnapshot? pet = null;
        try { pet = PetOf(c.Pet); }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException) { }
        var asked = Ask(new PetCommandRequestedEvent(who, c, pet));
        if (asked.Canceled)
        {
            Answer(from.Peer, c, false, $"RefusedByMod: {asked.Reason}");
            return;
        }
        Task<PetResult> t;
        try { t = Run(who, c); }
        catch (KilnUnavailableException e)
        {
            Answer(from.Peer, c, false, $"Unavailable: {e.Message}");
            return;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            Answer(from.Peer, c, false, $"Refused: {e.Message}");
            return;
        }
        var peer = from.Peer;
        if (t.IsCompleted) Settle(peer, c, t);
        else t.ContinueWith(done => Settle(peer, c, done), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void Settle(uint peer, PetCommand c, Task<PetResult> t)
    {
        if (t.IsCompletedSuccessfully) _answers.Enqueue((peer, new PetCommandAnswer(t.Result.Ok, t.Result.Reason, c.RequestId, t.Result.Pet?.StateRevision ?? 0)));
        else Answer(peer, c, false, $"Failed: {t.Exception?.GetBaseException().Message ?? "the request did not settle"}");
    }

    private void Answer(uint peer, PetCommand c, bool ok, string reason) => _answers.Enqueue((peer, new PetCommandAnswer(ok, reason, c.RequestId, 0)));

    // a token bucket per peer: Burst at first, Rate a second after
    private bool Take(uint peer, double now)
    {
        var (tokens, at) = _buckets.TryGetValue(peer, out var b) ? b : (Burst, now);
        tokens = Math.Min(Burst, tokens + Math.Max(0, now - at) * Rate);
        if (tokens < 1)
        {
            _buckets[peer] = (tokens, now);
            return false;
        }
        _buckets[peer] = (tokens - 1, now);
        return true;
    }

    /// <summary>Sends the settled answers through <paramref name="send"/> (false: the peer is gone; the answer is dropped).
    /// Tick thread. Returns how many were sent.</summary>
    public int Flush(Func<uint, byte[], bool> send)
    {
        var n = 0;
        while (_answers.TryDequeue(out var a))
        {
            bool sent;
            try { sent = send(a.Peer, PetCommandCodec.WriteAnswer(a.Answer)); }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException) { sent = false; }
            if (sent) n++;
        }
        return n;
    }

    /// <summary>A peer left: its rate state goes.</summary>
    public void Forget(uint peer) => _buckets.Remove(peer);

    private static PlayerRef DefaultPlayer(EntityId player)
    {
        try { return PlayerRef.Of(player); }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException) { return new PlayerRef(0, Guid.Empty, new EntityRef(player, 0)); }
    }

    private static PetSnapshot? DefaultPet(PetId pet) => PetsRuntime.Roster?.Get(pet);

    private static Task<PetResult> DefaultRun(PlayerRef who, PetCommand c)
    {
        var request = new PetRequest(c.RequestId, c.ExpectedStateRevision);
        return c.Kind switch
        {
            PetCommandKind.Summon => Pets.Summon(who, c.Pet, request),
            PetCommandKind.Dismiss => Pets.Dismiss(who, c.Pet, request),
            PetCommandKind.Follow => Pets.Command(who, c.Pet, PetOrder.Follow, EntityRef.None, request),
            PetCommandKind.Stay => Pets.Command(who, c.Pet, PetOrder.Stay, EntityRef.None, request),
            PetCommandKind.Attack => Pets.Command(who, c.Pet, PetOrder.Attack, TargetOf(c.Target), request),
            PetCommandKind.Revive => Pets.Revive(who, c.Pet, request),
            PetCommandKind.CancelRevive => Pets.CancelRevive(who, c.Pet, c.ReviveRequest, request),
            PetCommandKind.Release => Pets.Release(who, c.Pet, request),
            _ => Task.FromResult(new PetResult(false, $"Unsupported: {c.Kind} is not a pet command", null, c.RequestId, [])),
        };
    }

    internal static EntityRef TargetOf(EntityId e)
    {
        try { return EntityRef.Of(e) is { IsNone: false } r ? r : new EntityRef(e, 0); }
        catch (Exception x) when (x is KilnUnavailableException or InvalidOperationException or NotSupportedException) { return new EntityRef(e, 0); }
    }
}

/// <summary>The client's side: commands sent and not yet answered, by operation id. An answer completes its task (client
/// main thread); none within <see cref="TimeoutSeconds"/> completes it NoAnswer; a disconnect completes every one
/// Disconnected.</summary>
internal sealed class PetCommandClient
{
    public const double TimeoutSeconds = 10;
    private readonly Dictionary<Guid, TaskCompletionSource<PetCommandAnswer>> _pending = [];
    private readonly object _gate = new();

    internal int Pending
    {
        get { lock (_gate) return _pending.Count; }
    }

    /// <summary>Sends <paramref name="c"/> through <paramref name="send"/> (false: not sent: NotSent at once). The same
    /// operation id while one is pending gives that one's task.</summary>
    public Task<PetCommandAnswer> Send(PetCommand c, Func<byte[], bool> send, Func<double, Task>? delay = null)
    {
        TaskCompletionSource<PetCommandAnswer> tcs;
        lock (_gate)
        {
            if (_pending.TryGetValue(c.RequestId, out var have)) return have.Task;
            tcs = new TaskCompletionSource<PetCommandAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[c.RequestId] = tcs;
        }
        bool sent;
        try { sent = send(PetCommandCodec.Write(c)); }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException) { sent = false; }
        if (!sent)
        {
            End(new PetCommandAnswer(false, "NotSent: no Kiln server to send it to (kiln:pets)", c.RequestId, 0), tcs);
            return tcs.Task;
        }
        var op = c.RequestId;
        (delay ?? (s => Task.Delay(TimeSpan.FromSeconds(s))))(TimeoutSeconds).ContinueWith(
            _ => End(new PetCommandAnswer(false, $"NoAnswer: the server did not answer in {TimeoutSeconds:0} s (no Kiln.Pets commands there?)", op, 0), tcs),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return tcs.Task;
    }

    /// <summary>An answer from the server: true when it completed a pending command.</summary>
    public bool Answer(PetCommandAnswer a) => End(a);

    /// <summary>The connection ended: every pending command ends Disconnected.</summary>
    public void Disconnected()
    {
        List<(Guid Op, TaskCompletionSource<PetCommandAnswer> Source)> all;
        lock (_gate)
        {
            all = _pending.Select(kv => (kv.Key, kv.Value)).ToList();
            _pending.Clear();
        }
        foreach (var (op, source) in all) source.TrySetResult(new PetCommandAnswer(false, "Disconnected: the connection to the server ended", op, 0));
    }

    private bool End(PetCommandAnswer answer, TaskCompletionSource<PetCommandAnswer>? sending = null)
    {
        TaskCompletionSource<PetCommandAnswer>? tcs;
        lock (_gate)
        {
            if (!_pending.TryGetValue(answer.RequestId, out tcs) || (sending is not null && sending != tcs))
                return false;
            _pending.Remove(answer.RequestId);
        }
        return tcs.TrySetResult(answer);
    }
}
