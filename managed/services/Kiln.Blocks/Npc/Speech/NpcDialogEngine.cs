// SPDX-License-Identifier: MIT
// Kiln.Npcs since 0.2.0-dev.32 (NPC dialogue for mods, Marshall/Ryrin's requests): how a Replace picks per greeting,
// farewells, the dialogue menu's own line and talk-page topics, on their own channel kiln:npcdialog v1 (required: false),
// so 31.16-31.21 clients keep kiln:npcspeech v1 exactly as they know it. docs/kiln/services/npc-speech.md.
//   1 Lines   ToClient  u32 npc, u8 kind, u8 mode, u8 pick, u32 seed, u8 n, n x string (text JSON): the effective override
//   2 Next    ToClient  u32 npc, u8 kind, i32 line: a host-picked line (SpeechPick.By) for this player's next open
//   3 Topics  ToClient  u32 npc, u8 n, n x {u32 id, string label, string reply ("" none), u8 hint, bool close}: the host's page
//   4 MenuSay ToClient  u32 npc, string (text JSON): a host's reply to this player in that NPC's menu (Npcs.MenuSay)
//   5 Reset   ToClient  bool: forget everything this channel sent (the snapshot's first message)
//   6 Opened  ToServer  u32 npc, u8 kind, i32 line, u32 opens: a host-picked line showed on this player's screen
//   7 Picked  ToServer  u32 npc, u32 id: this player picked one of the host's topics
//   8 SnapshotEnd ToClient u32 seq, u32 speech, u32 dialog (since 0.2.0-dev.33.4): the last message of a confirmed snapshot round;
//             speech and dialog count the messages the round sent on kiln:npcspeech and kiln:npcdialog, each Reset included
//   9 SnapshotAck ToServer u32 seq (since 0.2.0-dev.33.4): the client holds the round with that seq whole
//             Both go only between 0.2.0-dev.33.4 games, which tell each other in the handshake property
//             kiln.npc.snapshot_ack = 1 (an older game neither sends nor reads them); the channel's version stays 1.
// A dev.32 client whose server has this channel takes greetings from Lines (with their pick) and ignores v1 Speech.
// SpeechPick.By runs where its override lives (the host for the host's mods, a client for its own mods) on the tick
// thread, one greeting ahead: for every Kiln player when the override begins or Refresh() asks, then after each open.
using System.Collections.Concurrent;

namespace Kiln;

internal sealed record LinesMsg(uint Npc, NpcLineKind Kind, SpeechMode Mode, byte Pick, uint Seed, string[] Lines);
internal sealed record NextMsg(uint Npc, NpcLineKind Kind, int Line);
internal sealed record OpenedMsg(uint Npc, NpcLineKind Kind, int Line, uint Opens);
internal sealed record DialogResetMsg(bool All);
internal sealed record MenuSayMsg(uint Npc, string Text);
internal sealed record TopicWire(uint Id, string Label, string Reply, byte Hint, bool Close);
internal sealed record TopicsMsg(uint Npc, TopicWire[] Topics);
internal sealed record PickedMsg(uint Npc, uint Id);
internal sealed record SnapshotEndMsg(uint Seq, uint Speech, uint Dialog);
internal sealed record SnapshotAckMsg(uint Seq);

/// <summary>A Kiln client as the host sees it: its peer id, its player, whether it has kiln:npcdialog (Local: this
/// process's own player, whose picks go to kiln.npcspeech here). Confirms: its game confirms snapshot rounds (SnapshotAck,
/// since 0.2.0-dev.33.4). CreatureTalk: 1.0 client supporting creature speech bubbles and creature talk windows.</summary>
internal sealed record SpeechPeer(uint Id, EntityId Player, bool Dialog, object? Net = null, bool Local = false, bool Confirms = false, bool CreatureTalk = false);

internal static partial class NpcSpeechEngine
{
    public const string DialogChannel = "kiln:npcdialog";
    public const string DialogVersion = "1";
    public const ushort MsgLines = 1, MsgNext = 2, MsgTopics = 3, MsgMenuSay = 4, MsgDialogReset = 5, MsgOpened = 6, MsgPicked = 7,
        MsgSnapshotEnd = 8, MsgSnapshotAck = 9;

    /// <summary>Test seams: per-peer sends, the host's Kiln clients, whether the server has kiln:npcdialog, the local player.</summary>
    internal static Func<SpeechPeer, object, bool>? SendToHook;
    internal static Func<IReadOnlyList<SpeechPeer>>? PeersHook;
    internal static Func<bool>? ServerDialogHook;
    internal static Func<EntityId>? LocalPlayerHook;
    /// <summary>Test seam: a peer's player now (production: the NetPeer's, which the network fills in once the
    /// client's character exists).</summary>
    internal static Func<SpeechPeer, EntityId>? PlayerOfHook;
    /// <summary>Kiln.TestKit: where Npcs.MenuSay goes in a kit (the kit is the host and has no players' games).</summary>
    internal static Action<uint, EntityId, UiText>? ReplyHook;

    private static NetChannel? _dialog;
    private static IDisposable? _tick;
    // what this process's menu and bubbles were told per (npc, kind) other than greetings (those are in Applied)
    private static readonly Dictionary<(uint, NpcLineKind), SpeechEffect> AppliedLines = new();
    // what the Kiln clients were sent on kiln:npcdialog per (npc, kind) (host)
    private static readonly Dictionary<(uint, NpcLineKind), SpeechEffect> SentLines = new();
    // the By overrides this process decides, and each player's opens of them
    private static readonly Dictionary<(uint, NpcLineKind), SpeechEffect> Deciding = new();
    private static readonly Dictionary<(uint, NpcLineKind, uint), (int Opens, int Last)> ByState = new();
    private static readonly ConcurrentQueue<(uint Npc, NpcLineKind Kind, SpeechPeer? To)> ByWork = new();
    // host picks for a ready client whose character does not exist yet: asked once it does, given up after WaitMs
    private static readonly List<(uint Npc, NpcLineKind Kind, SpeechPeer To, long Until)> Waiting = new();
    private const long WaitMs = 60_000;
    private static readonly SpeechPeer LocalTarget = new(0, EntityId.None, false, null, Local: true);
    // talk pages: what this process's menu and the clients were told per NPC, and the picks due on the tick
    private static readonly Dictionary<uint, TopicWire[]> AppliedTopics = new();
    private static readonly Dictionary<uint, TopicWire[]> SentTopics = new();
    private static readonly ConcurrentQueue<(uint Npc, uint Id, EntityId Player)> PickWork = new();
    private static int _byWarned;
    // What a player's game reports (Opened, Picked) is its word: each player has a budget a real game stays far under
    // (a greeting needs 1 s hidden, a topic's reply box is dismissed before the next pick), and the rest is dropped, so a
    // modified game cannot run a mod's By callback or OnPick once per message (the network allows 200 a second).
    internal const int OpenedPerSecond = 10, OpenedBurst = 20, PicksPerSecond = 4, PickBurst = 8;
    private static readonly Dictionary<(ulong Player, bool Pick), Budget> Budgets = new();
    private static int _floodWarned;
    // Host: the peers whose snapshots went again once they had a player (peer id -> that player), and the tick count
    // the sweep runs on. A 31.33-31.35 or dev.32 beta client drops what arrives at Ready while it is still loading.
    private static readonly Dictionary<uint, (object? Connection, uint Player)> Resent = new();
    private static ulong _ticks;
    internal const int ResendEvery = 25;

    // Host, since 0.2.0-dev.33.4 (kiln#284's pattern for the join snapshot): a client whose game confirms snapshot rounds
    // (SpeechPeer.Confirms) is not sent the two snapshots once and left to chance. A round is both snapshots and a
    // SnapshotEnd; the client acks it when every message of it arrived, and until it does the round goes again, built from
    // the state of then, 2 s after, doubling up to every 30 s. One record per connection; the sweep drives it.
    internal const long SnapAgainMs = 2_000, SnapAgainMaxMs = 30_000;
    private static readonly Dictionary<uint, SnapPeer> Snaps = new();
    private static int _snapNoted;

    private sealed class SnapPeer(object? connection)
    {
        public readonly object? Connection = connection;
        /// <summary>The ids given out, the seq of the round that went out whole (0: none, or the last one did not go out whole),
        /// the seq the game confirmed (0: none) and the rounds that went out.</summary>
        public uint Ids, Seq, Held, Rounds;
        public long Every, AgainAt;
        public bool FailNoted, AgainNoted;
    }

    /// <summary>What one round sent on each channel, and whether all of it went out.</summary>
    internal sealed class Tally
    {
        public uint Speech, Dialog;
        public bool Ok = true;
    }

    // Client: the messages of kiln:npcspeech's and kiln:npcdialog's snapshots that arrived since each channel's last Reset
    // (the Reset counts; a round whose Reset was lost has none, and is never confirmed). A SnapshotEnd says how many each
    // had; the game confirms only when it holds them all, and starts counting again after it.
    private static uint _inSpeech, _inDialog;
    private static bool _speechReset, _dialogReset;
    private static int _incompleteNoted;

    private sealed class Budget(int perSecond, int burst, long now)
    {
        private double _tokens = burst;
        private long _at = now;

        public bool Take(long now)
        {
            if (now > _at)
            {
                _tokens = Math.Min(burst, _tokens + (now - _at) * perSecond / 1000.0);
                _at = now;
            }
            if (_tokens < 1) return false;
            _tokens -= 1;
            return true;
        }
    }

    /// <summary>Host: one more Opened (or Picked) of this player's game fits its budget; else it is dropped (logged).</summary>
    private static bool Within(EntityId player, bool pick)
    {
        bool ok;
        lock (Gate)
        {
            var now = Clock();
            if (!Budgets.TryGetValue((player.Value, pick), out var b))
                Budgets[(player.Value, pick)] = b = pick ? new Budget(PicksPerSecond, PickBurst, now) : new Budget(OpenedPerSecond, OpenedBurst, now);
            ok = b.Take(now);
        }
        if (!ok && Interlocked.Increment(ref _floodWarned) <= 5)
            ModLog.Warn($"kiln.npcspeech: player {player}'s game reports {(pick ? "topic picks" : "dialogue opens")} faster than a player can " +
                        $"({(pick ? PicksPerSecond : OpenedPerSecond)} a second): the rest are dropped");
        return ok;
    }

    internal static bool ServerHasDialog
    {
        get
        {
            if (ServerDialogHook is { } hook) return hook();
            try { return Network.Server is { } s && s.HasChannel(DialogChannel); }
            catch (Exception) { return false; }
        }
    }

    private static EntityId LocalPlayer()
    {
        if (LocalPlayerHook is { } hook) return hook();
        try { return Client.HasLocalPlayer ? Client.LocalPlayer : EntityId.None; }
        catch (Exception) { return EntityId.None; }
    }

    /// <summary>The host's ready Kiln clients (Dialog: they have kiln:npcdialog).</summary>
    private static IReadOnlyList<SpeechPeer> DialogPeers()
    {
        if (PeersHook is { } hook) return hook();
        if (!IsHost) return [];
        try
        {
            return Network.Peers.Where(p => p.State == NetPeerState.Ready && (p.HasChannel(DialogChannel) || p.HasChannel(ChannelName)))
                .Select(PeerOf).ToArray();
        }
        catch (Exception) { return []; }
    }

    internal static SpeechPeer PeerOf(NetPeer p)
    {
        var dialog = p.HasChannel(DialogChannel);
        return new(p.Id, p.Player, dialog, p,
            Confirms: dialog && p.Properties.GetValueOrDefault(SnapshotAckProperty) == "1",
            CreatureTalk: dialog && p.Properties.GetValueOrDefault(CreatureTalkProperty) == "1");
    }

    /// <summary>The peer's player now (EntityId.None until its character exists, and for a lab peer); this game's own
    /// player for <see cref="LocalTarget"/>.</summary>
    private static EntityId PlayerOf(SpeechPeer p) =>
        p.Local ? LocalPlayer() : PlayerOfHook?.Invoke(p) ?? (p.Net is NetPeer np ? np.Player : p.Player);

    /// <summary>Tests: host picks waiting for a client's character.</summary>
    internal static int WaitingForPlayers
    {
        get { lock (Gate) return Waiting.Count; }
    }

    private static NetChannel? RegisterDialog()
    {
        var ch = RegisterDialogCore();
        if (ch is not null) RegisterCreatureTalkMessages(ch);
        return ch;
    }

    private static NetChannel? RegisterDialogCore() =>
        Network.Channel(DialogChannel, DialogVersion, required: false, maxMessageBytes: 96 * 1024)
            .Register<LinesMsg>(MsgLines, EncodeLines, DecodeLines, static (m, _) => Received(m), NetDirection.ToClient)
            .Register<NextMsg>(MsgNext, static (m, w) => w.UInt32(m.Npc).Byte((byte)m.Kind).Int32(m.Line),
                static (ref NetReader r) => new NextMsg(r.UInt32(), Kind(r.Byte()), r.Int32()), static (m, _) => Received(m), NetDirection.ToClient)
            .Register<TopicsMsg>(MsgTopics, EncodeTopics, DecodeTopics, static (m, _) => Received(m), NetDirection.ToClient)
            .Register<MenuSayMsg>(MsgMenuSay, EncodeMenuSay, DecodeMenuSay, static (m, _) => Received(m), NetDirection.ToClient)
            .Register<PickedMsg>(MsgPicked, static (m, w) => w.UInt32(m.Npc).UInt32(m.Id), static (ref NetReader r) => new PickedMsg(r.UInt32(), r.UInt32()),
                static (m, ctx) => Received(m, PeerOf(ctx.Sender)), NetDirection.ToServer)
            .Register<DialogResetMsg>(MsgDialogReset, static (m, w) => w.Bool(m.All), static (ref NetReader r) => new DialogResetMsg(r.Bool()),
                static (_, _) => ReceivedDialogReset(), NetDirection.ToClient)
            .Register<OpenedMsg>(MsgOpened, static (m, w) => w.UInt32(m.Npc).Byte((byte)m.Kind).Int32(m.Line).UInt32(m.Opens),
                static (ref NetReader r) => new OpenedMsg(r.UInt32(), Kind(r.Byte()), r.Int32(), r.UInt32()),
                static (m, ctx) => Received(m, PeerOf(ctx.Sender)), NetDirection.ToServer)
            // since 0.2.0-dev.33.4: an older peer has no type under these ids, and kiln.net drops them there unread
            .Register<SnapshotEndMsg>(MsgSnapshotEnd, EncodeEnd, DecodeEnd, static (m, _) => Received(m), NetDirection.ToClient)
            .Register<SnapshotAckMsg>(MsgSnapshotAck, EncodeAck, DecodeAck, static (m, ctx) => Received(m, PeerOf(ctx.Sender)), NetDirection.ToServer);

    private static NpcLineKind Kind(byte b) => b <= (byte)NpcLineKind.MenuLine ? (NpcLineKind)b : throw new NetFormatException($"unknown line kind {b}");

    private static void StartTick()
    {
        lock (Gate)
        {
            if (_tick is not null) return;
            try { _tick = BlocksBridge.AddTick("kiln npc speech", _ => Tick()); }
            catch (Exception) { _tick = null; }
        }
    }

    private static int SendDialog(object m)
    {
        if (_dialog is null) return 0;
        return m switch
        {
            LinesMsg s => _dialog.SendToAll(s),
            TopicsMsg s => _dialog.SendToAll(s),
            DialogResetMsg s => _dialog.SendToAll(s),
            OpenedMsg s => _dialog.SendToServer(s) ? 1 : 0,
            PickedMsg s => _dialog.SendToServer(s) ? 1 : 0,
            SnapshotAckMsg s => _dialog.SendToServer(s) ? 1 : 0,
            _ => 0,
        };
    }

    /// <summary>One message to one client; false when it did not go out (no channel, a full queue, an error).</summary>
    private static bool SendToPeer(SpeechPeer peer, object m)
    {
        if (SendToHook is { } hook) return hook(peer, m);
        if (_dialog is null || peer.Net is not NetPeer np) return false;
        try
        {
            return m switch
            {
                LinesMsg s => _dialog.SendTo(np, s),
                NextMsg s => _dialog.SendTo(np, s),
                MenuSayMsg s => _dialog.SendTo(np, s),
                TopicsMsg s => _dialog.SendTo(np, s),
                DialogResetMsg s => _dialog.SendTo(np, s),
                SnapshotEndMsg s => _dialog.SendTo(np, s),
                _ => false,
            };
        }
        catch (Exception e) when (e is InvalidOperationException or KilnUnavailableException or ArgumentException)
        {
            if (Interlocked.Increment(ref _warned) <= 3) ModLog.Warn($"kiln.npcspeech: could not send to {np}: {e.Message}");
            return false;
        }
    }

    // ---------------------------------------------------------------------------------------- lines of a kind ----

    /// <summary>Every kind of the NPC (an owner went, a layer was dropped).</summary>
    private static void ChangedAll(uint npc)
    {
        Changed(npc);
        ChangedLines(npc, NpcLineKind.Farewell);
        ChangedLines(npc, NpcLineKind.MenuLine);
        ChangedTopics(npc);
    }

    /// <summary>The NPC's farewell or menu line changed (maybe): this process's menu follows, and as the host the clients.</summary>
    internal static SpeechResult ChangedLines(uint npc, NpcLineKind kind)
    {
        lock (Order)
        {
            var eff = Book.Effective(npc, kind, Clock());
            var note = ApplyLines(npc, kind, eff);
            if (IsHost) BroadcastLines(npc, kind, eff);
            NotePick(npc, kind, eff);
            if (!IsHost && !SpeechNative.Loaded) return SpeechResult.No(note ?? "kiln.npcspeech is not here: this game shows no Kiln speech");
            return note is null ? SpeechResult.Yes : new SpeechResult(true, note);
        }
    }

    private static string? ApplyLines(uint npc, NpcLineKind kind, SpeechEffect eff)
    {
        if (IsKnownCreature(npc)) return null;
        var key = (npc, kind);
        lock (Gate)
            if (AppliedLines.TryGetValue(key, out var was) ? was.SameLines(eff) && was.Pick.SameAs(eff.Pick) : eff.Mode == SpeechMode.Game)
                return null;
        if (!SpeechNative.Loaded) return null;  // a dedicated server: its clients show it
        string? note = null;
        var tags = new List<uint>();
        var mode = eff.Mode;
        if (mode == SpeechMode.Replace)
            foreach (var line in eff.Lines)
            {
                if (Register(line, ref note) is not { } tag)
                {
                    tags.Clear();
                    mode = SpeechMode.Game;
                    break;
                }
                tags.Add(tag);
            }
        var rc = SpeechNative.SetLines(npc, kind, mode, tags.ToArray(), eff.Pick.Code, eff.Pick.Seed);
        var whole = mode == eff.Mode && rc == SpeechNative.Ok;
        if (rc != SpeechNative.Ok)
            note ??= Capabilities.Why(kind == NpcLineKind.Farewell ? SpeechNative.FarewellCapability : SpeechNative.MenuLineCapability);
        lock (Gate)
        {
            if (whole && eff.Mode != SpeechMode.Game) AppliedLines[key] = eff;
            else AppliedLines.Remove(key);
        }
        if (note is not null && Interlocked.Increment(ref _warned) <= 3) ModLog.Warn($"kiln.npcspeech: {note}");
        return note;
    }

    /// <summary>Host: the NPC's effective line of <paramref name="kind"/> to every client with kiln:npcdialog.</summary>
    private static void BroadcastLines(uint npc, NpcLineKind kind, SpeechEffect eff)
    {
        if (IsKnownCreature(npc) || IsPendingClassification(npc)) return;
        var key = (npc, kind);
        lock (Gate)
        {
            var was = SentLines.TryGetValue(key, out var w) ? w : SpeechEffect.None;
            // what goes on the wire: mode, lines, the pick's kind and seed (another By callback is the same message)
            if (was.SameLines(eff) && (eff.Mode == SpeechMode.Game || (was.Pick.Code == eff.Pick.Code && was.Pick.Seed == eff.Pick.Seed))) return;
            if (eff.Mode == SpeechMode.Game) SentLines.Remove(key);
            else SentLines[key] = eff;
        }
        Send(LinesOf(npc, kind, eff));
    }

    private static LinesMsg LinesOf(uint npc, NpcLineKind kind, SpeechEffect eff) =>
        new(npc, kind, eff.Mode, eff.Mode == SpeechMode.Game ? (byte)0 : eff.Pick.Code, eff.Mode == SpeechMode.Game ? 0 : eff.Pick.Seed,
            eff.Lines.Select(SpeechText.Json).ToArray());

    // ---------------------------------------------------------------------------------------- the host's picks ----

    /// <summary>A By override this process decides began, changed or ended: ask its callback for every player.</summary>
    private static void NotePick(uint npc, NpcLineKind kind, SpeechEffect eff)
    {
        var key = (npc, kind);
        var decide = eff.Mode == SpeechMode.Replace && eff.Pick.Choose is not null && eff.Layer == SpeechLayer.Local;
        lock (Gate)
        {
            if (!decide)
            {
                if (Deciding.Remove(key)) DropState(key);
                return;
            }
            if (Deciding.TryGetValue(key, out var was) && was.SameLines(eff) && was.Pick.SameAs(eff.Pick)) return;
            Deciding[key] = eff;
            DropState(key);  // a new override: each player's opens count from 0
        }
        ByWork.Enqueue((npc, kind, null));
    }

    private static void DropState((uint, NpcLineKind) key)
    {
        foreach (var k in ByState.Keys.Where(k => k.Item1 == key.Item1 && k.Item2 == key.Item2).ToArray()) ByState.Remove(k);
    }

    internal static void Refresh(uint npc, NpcLineKind kind)
    {
        lock (Gate)
            if (!Deciding.ContainsKey((npc, kind))) return;
        ByWork.Enqueue((npc, kind, null));
    }

    /// <summary>Kiln's service tick: what the game reported, then the callbacks that are due.</summary>
    internal static void Tick()
    {
        if (IsHost && Book.Count != 0) SweepReusedEverySecond(Clock());
        if (SpeechNative.Loaded)
            foreach (var e in SpeechNative.DrainEvents())
            {
                if (e.Type == SpeechNative.EventOpen && e.Kind <= (byte)NpcLineKind.MenuLine) Opened(e.Npc, (NpcLineKind)e.Kind, e.Line, e.Value);
                else if (e.Type == SpeechNative.EventTopic) TopicPicked(e.Npc, e.Value);
            }
        List<(uint Npc, NpcLineKind Kind, SpeechPeer To, long Until)> due;
        lock (Gate)
        {
            var now = Clock();
            due = Waiting.Where(x => !PlayerOf(x.To).IsNone).ToList();
            Waiting.RemoveAll(x => due.Contains(x) || now > x.Until);
        }
        foreach (var d in due) ByWork.Enqueue((d.Npc, d.Kind, d.To));
        if (++_ticks % ResendEvery == 0) ResendSweep();
        TickCreatureTalk();
        while (ByWork.TryDequeue(out var w)) Decide(w.Npc, w.Kind, w.To);
        while (PickWork.TryDequeue(out var p)) RunPick(p.Npc, p.Id, p.Player);
    }

    /// <summary>Host: both snapshots once more to each ready Kiln client once it has a player (the Ready ones can land
    /// in a client's loading screen and be lost there), once per peer and player like ActionSpeedRelay.Due. Both start
    /// with a Reset, so a client that kept the first applies the same state again. A client that confirms rounds
    /// (0.2.0-dev.33.4) is not part of that: its round goes again until it confirms (<see cref="SnapRound"/>).</summary>
    internal static void ResendSweep()
    {
        if (!IsHost) return;
        IReadOnlyList<SpeechPeer> peers = DialogPeers();
        var due = new List<SpeechPeer>();
        var rounds = new List<SpeechPeer>();
        lock (Gate)
        {
            if (peers.Count == 0 && Resent.Count == 0 && Snaps.Count == 0) return;
            var now = Clock();
            var present = new HashSet<uint>();
            foreach (var peer in peers)
            {
                present.Add(peer.Id);
                if (peer.Confirms)
                {
                    if (RoundDue(peer, now)) rounds.Add(peer);
                    continue;
                }
                var player = (uint)PlayerOf(peer).Value;
                if (player == 0 || (Resent.TryGetValue(peer.Id, out var was) &&
                    ReferenceEquals(was.Connection, peer.Net) && was.Player == player)) continue;
                Resent[peer.Id] = (peer.Net, player);
                due.Add(peer);
            }
            foreach (var gone in Resent.Keys.Where(k => !present.Contains(k)).ToList()) Resent.Remove(gone);
            foreach (var gone in Snaps.Keys.Where(k => !present.Contains(k)).ToList()) Snaps.Remove(gone);
        }
        foreach (var peer in due) Resend(peer);
        foreach (var peer in rounds) SnapRound(peer);
    }

    private static void Resend(SpeechPeer peer)
    {
        if (SendToHook is { } hook) SnapshotCore(m => hook(peer, m), creatureTalk: peer.CreatureTalk);
        else if (peer.Net is NetPeer np) Snapshot(np);
        if (peer.Dialog) DialogSnapshot(peer);
    }

    /// <summary>Host: the peer joined (Ready). A game that confirms rounds gets its first one, every other game the two
    /// snapshots as before (and the sweep's one more when it has a player).</summary>
    internal static void JoinSnapshot(SpeechPeer peer)
    {
        if (!IsHost) return;
        if (peer.Confirms)
        {
            SnapRound(peer);
            return;
        }
        if (peer.Net is NetPeer np) Snapshot(np);
        else if (SendToHook is { } hook) SnapshotCore(m => hook(peer, m), creatureTalk: peer.CreatureTalk);
        if (peer.Dialog) DialogSnapshot(peer);
    }

    // The peer's record, made new for a new connection of the same peer id. Called with Gate held.
    private static SnapPeer SnapOf(SpeechPeer peer)
    {
        if (!Snaps.TryGetValue(peer.Id, out var rec) || !ReferenceEquals(rec.Connection, peer.Net))
            Snaps[peer.Id] = rec = new SnapPeer(peer.Net);
        return rec;
    }

    // A round is due when none went out whole yet or the last was not confirmed, once its wait is over. Called with Gate held.
    private static bool RoundDue(SpeechPeer peer, long now)
    {
        var rec = SnapOf(peer);
        return (rec.Seq == 0 || rec.Held != rec.Seq) && now >= rec.AgainAt;
    }

    /// <summary>Host: a round for a game that confirms rounds: both snapshots, then a SnapshotEnd under a new seq, built
    /// from the state of now (a change after the last round is in it; it also goes out as it happens, to every game).
    /// Recorded when all of it went out; a message that could not be sent makes the whole round go again, without an End,
    /// so the game confirms nothing of it. The wait before the next round, whether this one went out whole or not: 2 s,
    /// doubling to 30 s while none is confirmed.</summary>
    internal static void SnapRound(SpeechPeer peer)
    {
        if (!IsHost || !peer.Confirms) return;
        lock (Order)
        {
            var now = Clock();
            SnapPeer rec;
            uint seq;
            bool again;
            lock (Gate)
            {
                rec = SnapOf(peer);
                again = rec.Seq != 0 && rec.Held != rec.Seq;
                seq = ++rec.Ids;
                if (seq == 0) seq = ++rec.Ids;
                // the seq is the round's before its End leaves: the game's confirm can come back on another thread at once
                rec.Seq = seq;
                rec.Held = 0;
            }
            var tally = new Tally();
            SnapshotCore(m => SendSpeechTo(peer, m), tally, creatureTalk: peer.CreatureTalk);
            DialogSnapshot(peer, tally);
            var ok = tally.Ok && SendToPeer(peer, new SnapshotEndMsg(seq, tally.Speech, tally.Dialog));
            long wait;
            lock (Gate)
            {
                // the wait before the next round: 2 s after the first, doubling to every 30 s until one is confirmed, also when
                // this one could not go out whole (a queue that stays full is not handed the whole snapshot again every 2 s,
                // nor are the game's NPCs reset that often)
                wait = rec.Every = rec.Every == 0 ? SnapAgainMs : Math.Min(rec.Every * 2, SnapAgainMaxMs);
                rec.AgainAt = now + wait;
                if (ok) rec.Rounds++;
                else rec.Seq = 0;  // a late confirm of an earlier round says nothing about what this one's Reset did to the game
            }
            if (!ok) SnapNote(ref rec.FailNoted, $"kiln.npcspeech: the NPC snapshot for {Describe(peer)} could not be sent whole: sent again in {wait / 1000} s (until it goes, at most every {SnapAgainMaxMs / 1000} s)");
            else if (again) SnapNote(ref rec.AgainNoted, $"kiln.npcspeech: the game of {Describe(peer)} did not confirm its NPC snapshot: sent again (until it does, at most every {SnapAgainMaxMs / 1000} s)");
        }
    }

    // At most one line of each kind per connection, and 100 in all.
    private static void SnapNote(ref bool noted, string text)
    {
        if (noted || Interlocked.Increment(ref _snapNoted) > 100) return;
        noted = true;
        ModLog.Info(text);
    }

    private static string Describe(SpeechPeer peer) => peer.Net?.ToString() ?? $"peer {peer.Id}";

    /// <summary>Host: a game says it holds the round with this seq whole. Only the latest round counts. Sends nothing.</summary>
    internal static void Received(SnapshotAckMsg m, SpeechPeer from)
    {
        if (!IsHost) return;
        lock (Gate)
            if (Snaps.TryGetValue(from.Id, out var rec) && ReferenceEquals(rec.Connection, from.Net) && rec.Seq != 0 && m.Seq == rec.Seq)
                rec.Held = m.Seq;
    }

    /// <summary>This game showed a host-picked line: decide the next one here, or tell the host.</summary>
    private static void Opened(uint npc, NpcLineKind kind, int line, uint opens)
    {
        bool mine;
        lock (Gate) mine = Deciding.ContainsKey((npc, kind));
        if (mine)
        {
            var player = LocalPlayer();
            lock (Gate) ByState[(npc, kind, player.Value)] = ((int)Math.Min(opens, int.MaxValue), line);
            ByWork.Enqueue((npc, kind, LocalTarget));
            return;
        }
        if (!IsHost && Book.Effective(npc, kind, Clock()) is { Mode: SpeechMode.Replace, Layer: SpeechLayer.Remote } eff &&
            eff.Pick.Code == SpeechNative.PickHost)
            Send(new OpenedMsg(npc, kind, line, opens));
    }

    /// <summary>Host: a client showed a host-picked line.</summary>
    internal static void Received(OpenedMsg m, SpeechPeer from)
    {
        if (!IsHost || from.Player.IsNone) return;
        lock (Gate)
            if (!Deciding.ContainsKey((m.Npc, m.Kind))) return;
        if (!Within(from.Player, pick: false)) return;
        lock (Gate)
        {
            if (!Deciding.TryGetValue((m.Npc, m.Kind), out var eff)) return;
            // the line the game says it showed: one of the override's, else none (ctx.Last's promise to the callback)
            var last = m.Line >= 0 && m.Line < eff.Lines.Count ? m.Line : -1;
            ByState[(m.Npc, m.Kind, from.Player.Value)] = ((int)Math.Min(m.Opens, int.MaxValue), last);
        }
        ByWork.Enqueue((m.Npc, m.Kind, from));
    }

    /// <summary>Runs the callback of a By override for one player (<paramref name="to"/>), or every player (null).</summary>
    private static void Decide(uint npc, NpcLineKind kind, SpeechPeer? to)
    {
        SpeechEffect eff;
        lock (Gate)
            if (!Deciding.TryGetValue((npc, kind), out eff!)) return;
        if (eff.Pick.Choose is not { } choose) return;
        var targets = new List<SpeechPeer>();
        // this game's own player (a hosted world's host, single player, a joined client's own mod), when this game shows
        // lines; then the host's Kiln clients
        IEnumerable<SpeechPeer> peers = to is null ? DialogPeers().Where(p => p.Dialog) : to.Local ? [] : [to];
        if ((to is null || to.Local) && SpeechNative.Loaded) peers = peers.Prepend(LocalTarget);
        foreach (var peer in peers)
        {
            var player = PlayerOf(peer);
            if (player.IsNone)
            {
                // a client that became ready before its character exists (or this game's own player, still loading): ask
                // once it does (never for no one), also when the override began or a Refresh asked while it had none
                lock (Gate)
                    if (!Waiting.Any(x => x.Npc == npc && x.Kind == kind && x.To.Id == peer.Id && x.To.Local == peer.Local))
                        Waiting.Add((npc, kind, peer, Clock() + WaitMs));
            }
            else targets.Add(peer with { Player = player });
        }
        foreach (var t in targets)
        {
            (int Opens, int Last) st;
            lock (Gate) st = ByState.TryGetValue((npc, kind, t.Player.Value), out var s) ? s : (0, -1);
            var ctx = new NpcLineContext(new EntityId(npc), t.Player, kind, st.Opens, st.Last, eff.Lines.Count);
            var line = Choose(choose, ctx);
            if (t.Local) SpeechNative.Next(npc, kind, line);
            else SendToPeer(t, new NextMsg(npc, kind, line));
        }
    }

    private static int Choose(Func<NpcLineContext, int> choose, NpcLineContext ctx)
    {
        var outer = ModAttribution.Capture();
        try
        {
            var owner = ModContext.OwnerOf(choose);
            using var admission = ModAttribution.Admit(owner);
            if (admission.Refused) return -1;
            outer.SwitchTo(owner);
            var i = choose(ctx);
            return i >= -1 && i < ctx.Lines ? i : -1;
        }
        catch (Exception e)
        {
            if (Interlocked.Increment(ref _byWarned) <= 5)
                ModLog.Warn($"kiln.npcspeech: a SpeechPick.By callback for {ctx.Npc} ({ctx.Kind}, player {ctx.Player}) threw; the game's line shows: {e.Message}");
            return -1;
        }
        finally
        {
            outer.Restore();
        }
    }

    // ---------------------------------------------------------------------------------------- replies ----

    /// <summary>A reply in one player's dialogue menu with the NPC: this game's own player through kiln.npcspeech, a
    /// joined player's Kiln (with kiln:npcdialog) through a MenuSay message.</summary>
    internal static SpeechResult MenuSay(EntityId npc, EntityId player, UiText text)
    {
        Start();
        if (ReplyHook is { } hook)
        {
            hook(npc.Value, player, text);
            return SpeechResult.Yes;
        }
        if (LocalPlayer() is { IsNone: false } local && local == player)
        {
            if (CreatureTalkWindow.TryShowReply(npc.Value, text)) return SpeechResult.Yes;
            if (SpeechNative.Loaded)
            {
                string? note = null;
                if (Register(text, ref note) is not { } tag) return new SpeechResult(true, note);
                return SpeechNative.MenuSay(npc.Value, tag) == SpeechNative.Ok
                    ? SpeechResult.Yes
                    : SpeechResult.No(Capabilities.Why(SpeechNative.MenuLineCapability) ?? "npcspeech.menu_line is off here");
            }
        }
        if (!IsHost) return SpeechResult.No($"{player} is not this game's player: a joined client's reply shows on its own screen only");
        var peer = DialogPeers().FirstOrDefault(p => p.Player == player);
        if (peer is null) return SpeechResult.No($"{player} has no Kiln client on this server: the game's menu stays as it is");
        if (!peer.Dialog)
            return SpeechResult.No($"{player}'s Kiln has no {DialogChannel} (0.2.0-dev.31.21 or older): the game's menu stays as it is");
        if (IsKnownCreature(npc.Value) && !peer.CreatureTalk)
            return SpeechResult.No($"{player}'s Kiln does not support creature talk (1.0 required)");
        SendToPeer(peer, new MenuSayMsg(npc.Value, SpeechText.Json(text)));
        return SpeechResult.Yes;
    }

    internal static void Received(MenuSayMsg m)
    {
        if (IsHost) return;
        UiText text;
        try { text = SpeechText.FromJson(m.Text); }
        catch (Exception e) when (e is FormatException or System.Text.Json.JsonException) { return; }
        if (CreatureTalkWindow.TryShowReply(m.Npc, text)) return;
        string? note = null;
        if (Register(text, ref note) is { } tag) SpeechNative.MenuSay(m.Npc, tag);
        else if (Interlocked.Increment(ref _warned) <= 3) ModLog.Warn($"kiln.npcspeech: {note}");
    }

    internal static void EncodeMenuSay(MenuSayMsg m, NetWriter w) => w.UInt32(m.Npc).String(m.Text);

    internal static MenuSayMsg DecodeMenuSay(ref NetReader r) => new(r.UInt32(), r.String(MaxLineBytes));

    // ---------------------------------------------------------------------------------------- talk pages ----

    /// <summary>The line id a topic shows with on Kiln clients: FNV-1a-32 of "kiln.npctopic", the mod and the topic's id
    /// (never 0 or 1, the game's farewell and missing-requirement ids).</summary>
    internal static uint TopicId(string owner, string id)
    {
        var h = 2166136261u;
        foreach (var b in System.Text.Encoding.UTF8.GetBytes("kiln.npctopic\n" + owner + "\n" + id))
        {
            h ^= b;
            h *= 16777619u;
        }
        return h <= 1 ? h + 2 : h;
    }

    internal static SpeechResult SetTopics(EntityId npc, string owner, NpcTopic[] topics)
    {
        if (npc.IsNone) throw new ArgumentException("no NPC (EntityId.None)", nameof(npc));
        if (topics.Length > NpcTopics.MaxTopics)
            throw new ArgumentException($"an NPC's page holds {NpcTopics.MaxTopics} topics, not {topics.Length}", nameof(topics));
        foreach (var t in topics) (t ?? throw new ArgumentNullException(nameof(topics))).Check();
        if (topics.Select(t => t.Id).Distinct(StringComparer.Ordinal).Count() != topics.Length)
            throw new ArgumentException("two topics with one id", nameof(topics));
        Start();
        Claim(npc);
        Book.SetTopics(SpeechLayer.Local, npc.Value, owner, topics.Select(t => (t, TopicId(owner, t.Id))).ToArray());
        var r = ChangedTopics(npc.Value);
        // a page holds 16 with every mod's: say which of this owner's are left out (they come on when room frees up)
        var shown = Book.EffectiveTopics(npc.Value, SpeechLayer.Local).Count(e => e.Owner == owner);
        if (!r.Ok || shown >= topics.Length) return r;
        var cut = $"{topics.Length - shown} of its {topics.Length} topics are not on {npc}'s page: other mods' topics fill it " +
                  $"({NpcTopics.MaxTopics} at most); they show when there is room";
        return new SpeechResult(true, r.Reason is null ? cut : $"{r.Reason}; {cut}");
    }

    private static TopicWire[] WireOf(IEnumerable<SpeechBook.TopicEntry> page) =>
        page.Select(e => new TopicWire(e.Wire, SpeechText.Json(e.Topic.Label), e.Topic.Reply is { } r ? SpeechText.Json(r) : "", (byte)e.Topic.Hint,
            e.Topic.Close)).ToArray();

    /// <summary>The NPC's page changed (maybe): this process's menu follows, and as the host the clients.</summary>
    internal static SpeechResult ChangedTopics(uint npc)
    {
        lock (Order)
        {
            var note = ApplyTopics(npc);
            if (IsHost) BroadcastTopics(npc);
            if (!IsHost && !SpeechNative.Loaded) return SpeechResult.No(note ?? "kiln.npcspeech is not here: this game shows no Kiln speech");
            return note is null ? SpeechResult.Yes : new SpeechResult(true, note);
        }
    }

    private static string? ApplyTopics(uint npc)
    {
        if (IsKnownCreature(npc)) return null;
        var page = WireOf(Book.EffectiveTopics(npc));
        lock (Gate)
            if (AppliedTopics.TryGetValue(npc, out var was) ? was.SequenceEqual(page) : page.Length == 0) return null;
        if (!SpeechNative.Loaded) return null;
        string? note = null;
        var rows = new List<SpeechNative.Topic>();
        foreach (var t in page)
        {
            if (Register(SpeechText.FromJson(t.Label), ref note) is not { } label) continue;
            uint reply = 0;
            if (t.Reply.Length > 0 && Register(SpeechText.FromJson(t.Reply), ref note) is { } r) reply = r;
            if (t.Reply.Length > 0 && reply == 0) continue;  // a reply that cannot show: leave the row out, not an empty box
            rows.Add(new SpeechNative.Topic { Id = t.Id, Label = label, Reply = reply, Hint = t.Hint, Close = (byte)(t.Close ? 1 : 0) });
        }
        var rc = SpeechNative.Topics(npc, rows.ToArray());
        if (rc != SpeechNative.Ok) note ??= Capabilities.Why(SpeechNative.TopicsCapability) ?? "npcspeech.topics is off here";
        lock (Gate)
        {
            if (rc == SpeechNative.Ok && note is null && page.Length > 0) AppliedTopics[npc] = page;
            else if (rc == SpeechNative.Ok && page.Length == 0) AppliedTopics.Remove(npc);
            else AppliedTopics.Remove(npc);
        }
        if (note is not null && Interlocked.Increment(ref _warned) <= 3) ModLog.Warn($"kiln.npcspeech: {note}");
        return note;
    }

    private static void BroadcastTopics(uint npc)
    {
        if (IsKnownCreature(npc) || IsPendingClassification(npc)) return;
        var page = WireOf(Book.EffectiveTopics(npc, SpeechLayer.Local));
        lock (Gate)
        {
            if (SentTopics.TryGetValue(npc, out var was) ? was.SequenceEqual(page) : page.Length == 0) return;
            if (page.Length == 0) SentTopics.Remove(npc);
            else SentTopics[npc] = page;
        }
        Send(new TopicsMsg(npc, page));
    }

    /// <summary>This game's menu reported a pick of a Kiln topic: run it here (its own topic), or tell the host.</summary>
    private static void TopicPicked(uint npc, uint id)
    {
        var e = Book.EffectiveTopics(npc).FirstOrDefault(t => t.Wire == id);
        if (e is null) return;
        if (e.Layer == SpeechLayer.Local)
        {
            if (LocalPlayer() is { IsNone: false } player) PickWork.Enqueue((npc, id, player));
        }
        else if (!IsHost) Send(new PickedMsg(npc, id));
    }

    /// <summary>Host: a client picked one of the host's topics.</summary>
    internal static void Received(PickedMsg m, SpeechPeer from)
    {
        if (!IsHost || from.Player.IsNone) return;
        if (!ValidateCreaturePickOnReceive(m.Npc, from)) return;
        if (Book.EffectiveTopics(m.Npc, SpeechLayer.Local).Any(t => t.Wire == m.Id) && Within(from.Player, pick: true))
            PickWork.Enqueue((m.Npc, m.Id, from.Player));
    }

    /// <summary>Runs a pick's OnPick on the tick thread, as the mod that set the topic.</summary>
    private static void RunPick(uint npc, uint id, EntityId player, bool talking = true)
    {
        var e = Book.EffectiveTopics(npc, SpeechLayer.Local).FirstOrDefault(t => t.Wire == id);
        if (e is null) return;
        if (talking && !ValidateAndAdvanceCreaturePickOnTick(npc, player, e.Topic)) return;
        if (e.Topic.OnPick is not { } onPick) return;
        var outer = ModAttribution.Capture();
        try
        {
            var owner = ModContext.OwnerOf(onPick);
            using var admission = ModAttribution.Admit(owner);
            if (admission.Refused) return;
            outer.SwitchTo(owner);
            onPick(new NpcTopicContext(new EntityId(npc), player, e.Topic, e.Owner));
        }
        catch (Exception ex)
        {
            if (Interlocked.Increment(ref _byWarned) <= 5)
                ModLog.Warn($"kiln.npcspeech: topic {e.Owner}/{e.Topic.Id} of {npc} threw in OnPick (player {player}): {ex.Message}");
        }
        finally
        {
            outer.Restore();
        }
    }

    /// <summary>Kiln.TestKit: a pick of the topic <paramref name="topicId"/> (any mod's) by a player, run now.</summary>
    internal static bool PickLocal(EntityId npc, string topicId, EntityId player)
    {
        var e = Book.EffectiveTopics(npc.Value, SpeechLayer.Local).FirstOrDefault(t => t.Topic.Id == topicId);
        if (e is null) return false;
        RunPick(npc.Value, e.Wire, player, talking: false);  // the kit opens no talk window with a creature first
        return true;
    }

    internal static void Received(TopicsMsg m)
    {
        if (IsHost) return;
        lock (Gate) _inDialog++;
        var list = new List<(NpcTopic, uint)>();
        try
        {
            foreach (var t in m.Topics)
                list.Add((new NpcTopic($"server:{t.Id:x8}", SpeechText.FromJson(t.Label))
                {
                    Reply = t.Reply.Length > 0 ? SpeechText.FromJson(t.Reply) : null,
                    Hint = (NpcTopicHint)t.Hint,
                    Close = t.Close,
                }, t.Id));
        }
        catch (Exception e) when (e is FormatException or System.Text.Json.JsonException or ArgumentException) { return; }
        Book.SetTopics(SpeechLayer.Remote, m.Npc, "server", list);
        ChangedTopics(m.Npc);
    }

    internal static void EncodeTopics(TopicsMsg m, NetWriter w)
    {
        if (m.Topics.Length > NpcTopics.MaxTopics) throw new NetFormatException("too many topics");
        w.UInt32(m.Npc).Byte((byte)m.Topics.Length);
        foreach (var t in m.Topics) w.UInt32(t.Id).String(t.Label).String(t.Reply).Byte(t.Hint).Bool(t.Close);
    }

    internal static TopicsMsg DecodeTopics(ref NetReader r)
    {
        var npc = r.UInt32();
        var n = r.Byte();
        if (n > NpcTopics.MaxTopics) throw new NetFormatException($"{n} topics");
        var topics = new TopicWire[n];
        for (var i = 0; i < n; i++)
        {
            var id = r.UInt32();
            var label = r.String(MaxLineBytes);
            var reply = r.String(MaxLineBytes);
            var hint = r.Byte();
            if (hint > (byte)NpcTopicHint.MainQuest) throw new NetFormatException($"topic hint {hint}");
            topics[i] = new TopicWire(id, label, reply, hint, r.Bool());
        }
        return new TopicsMsg(npc, topics);
    }

    // ---------------------------------------------------------------------------------------- client side ----

    internal static void Received(LinesMsg m)
    {
        if (IsHost) return;
        lock (Gate) _inDialog++;
        UiText[] lines;
        SpeechPick pick;
        try
        {
            lines = m.Lines.Select(SpeechText.FromJson).ToArray();
            pick = m.Mode == SpeechMode.Game ? SpeechPick.Random : SpeechPick.FromWire(m.Pick, m.Seed);
        }
        catch (Exception e) when (e is FormatException or System.Text.Json.JsonException or ArgumentOutOfRangeException) { return; }
        if (m.Mode == SpeechMode.Replace && lines.Length == 0) return;
        Book.Set(SpeechLayer.Remote, m.Npc, "server", m.Kind, m.Mode, lines, 0, pick);
        if (m.Kind == NpcLineKind.Greeting) Changed(m.Npc);
        else ChangedLines(m.Npc, m.Kind);
    }

    internal static void Received(NextMsg m)
    {
        if (IsHost) return;
        SpeechNative.Next(m.Npc, m.Kind, m.Line);
    }

    internal static void ReceivedDialogReset()
    {
        if (IsHost) return;
        lock (Gate) (_inDialog, _dialogReset) = (1, true);
        foreach (var npc in Book.DropLayer(SpeechLayer.Remote, _ => true, says: false, topics: true)) ChangedAll(npc);
    }

    /// <summary>Host: everything of kiln:npcdialog to one client that just became ready (a Reset first).
    /// <paramref name="tally"/>: a round's count of what went out here, and whether it all did.</summary>
    internal static void DialogSnapshot(SpeechPeer peer, Tally? tally = null)
    {
        if (!IsHost) return;
        lock (Order)
        {
            var now = Clock();
            void Put(object m)
            {
                var ok = SendToPeer(peer, m);
                if (tally is null) return;
                tally.Dialog++;
                tally.Ok &= ok;
            }
            Put(new DialogResetMsg(true));
            foreach (var npc in Book.Npcs())
            {
                if (IsKnownCreature(npc) || IsPendingClassification(npc)) continue;
                foreach (var kind in new[] { NpcLineKind.Greeting, NpcLineKind.Farewell, NpcLineKind.MenuLine })
                {
                    var eff = Book.Effective(npc, kind, now);
                    if (eff.Mode == SpeechMode.Game) continue;
                    Put(LinesOf(npc, kind, eff));
                    if (eff.Pick.Choose is not null) ByWork.Enqueue((npc, kind, peer));
                }
            }
            foreach (var npc in Book.Npcs())
            {
                if (IsKnownCreature(npc) || IsPendingClassification(npc)) continue;
                if (WireOf(Book.EffectiveTopics(npc, SpeechLayer.Local)) is { Length: > 0 } page) Put(new TopicsMsg(npc, page));
            }
        }
    }

    private static void ForgetDialog()
    {
        lock (Gate)
        {
            AppliedLines.Clear();
            SentLines.Clear();
            Deciding.Clear();
            ByState.Clear();
            AppliedTopics.Clear();
            SentTopics.Clear();
            Waiting.Clear();
            Budgets.Clear();
            Resent.Clear();
            Snaps.Clear();
            _inSpeech = _inDialog = 0;
            _speechReset = _dialogReset = false;
            _ticks = 0;
        }
        while (ByWork.TryDequeue(out _)) { }
        while (PickWork.TryDequeue(out _)) { }
        ForgetCreatureTalk();
    }

    /// <summary>Client: the end of a confirmed round. The game confirms it when every message the server counted arrived on
    /// both channels; a round that lost one is not confirmed, and the server sends it again.</summary>
    internal static void Received(SnapshotEndMsg m)
    {
        if (IsHost) return;
        uint speech, dialog;
        bool whole;
        lock (Gate)
        {
            (speech, dialog) = (_inSpeech, _inDialog);
            whole = _speechReset && _dialogReset && speech == m.Speech && dialog == m.Dialog;
            (_inSpeech, _inDialog, _speechReset, _dialogReset) = (0, 0, false, false);
        }
        if (whole)
        {
            Send(new SnapshotAckMsg(m.Seq));
            return;
        }
        if (Interlocked.Increment(ref _incompleteNoted) <= 3)
            ModLog.Info($"kiln.npcspeech: the server's NPC snapshot came with {speech} of {m.Speech} speech and {dialog} of {m.Dialog} dialogue messages: not confirmed, the server sends it again");
    }

    internal static void EncodeEnd(SnapshotEndMsg m, NetWriter w) => w.UInt32(m.Seq).UInt32(m.Speech).UInt32(m.Dialog);

    internal static SnapshotEndMsg DecodeEnd(ref NetReader r) => new(r.UInt32(), r.UInt32(), r.UInt32());

    internal static void EncodeAck(SnapshotAckMsg m, NetWriter w) => w.UInt32(m.Seq);

    internal static SnapshotAckMsg DecodeAck(ref NetReader r) => new(r.UInt32());

    internal static void EncodeLines(LinesMsg m, NetWriter w)
    {
        if (m.Lines.Length > SpeechText.MaxLines) throw new NetFormatException("too many lines");
        w.UInt32(m.Npc).Byte((byte)m.Kind).Byte((byte)m.Mode).Byte(m.Pick).UInt32(m.Seed).Byte((byte)m.Lines.Length);
        foreach (var l in m.Lines) w.String(l);
    }

    internal static LinesMsg DecodeLines(ref NetReader r)
    {
        var npc = r.UInt32();
        var kind = Kind(r.Byte());
        var mode = r.Byte();
        if (mode > (byte)SpeechMode.Replace) throw new NetFormatException($"unknown speech mode {mode}");
        if (kind != NpcLineKind.Greeting && mode == (byte)SpeechMode.Suppress) throw new NetFormatException($"a {kind} is replaced or the game's");
        var pick = r.Byte();
        if (pick > SpeechNative.PickHost) throw new NetFormatException($"unknown pick {pick}");
        var seed = r.UInt32();
        var n = r.Byte();
        if (n > SpeechText.MaxLines) throw new NetFormatException($"{n} lines");
        var lines = new string[n];
        for (var i = 0; i < n; i++) lines[i] = r.String(MaxLineBytes);
        return new LinesMsg(npc, kind, (SpeechMode)mode, pick, seed, lines);
    }
}
