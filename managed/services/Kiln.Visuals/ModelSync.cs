// SPDX-License-Identifier: MIT
// The list of entities drawn with another model, one instance for creatures (CreatureModelSync, since 0.2.0-dev.33.28)
// and one for placed pieces (PropModelSync, since 1.0.0): the server's rows, what a joined client received, this game's
// native table, and what is really drawn, read back from the game. What the two do differently is in ModelSyncKind.
using System.Diagnostics;

namespace Kiln;

/// <summary>What creatures and placed pieces do differently in <see cref="ModelSync"/>.</summary>
internal sealed record ModelSyncKind
{
    public required string Channel { get; init; }
    /// <summary>The native owner of this game's rows.</summary>
    public required string Owner { get; init; }
    public required string Capability { get; init; }
    /// <summary>"creature model": what log lines start with.</summary>
    public required string Log { get; init; }
    /// <summary>"creature", and more than one.</summary>
    public required string Thing { get; init; }
    public required string Things { get; init; }
    /// <summary>What else can be in a row, for the message that the list is full.</summary>
    public string OrMore { get; init; } = "";
    public required int MaxRows { get; init; }
    /// <summary>Flags every native call for this kind has.</summary>
    public uint NativeFlags { get; init; }
    /// <summary>Changes are collected and go out once per step: a base full of pieces is chosen in one.</summary>
    public bool Batched { get; init; }
    /// <summary>Rows looked at in one step (what is drawn) and in one second (is the entity still there).</summary>
    public int PollAtOnce { get; init; } = 256;
    public int PruneAtOnce { get; init; } = int.MaxValue;
    public required Func<Guid, string?> TemplateName { get; init; }
    public required Action<ICreatureModelHost, EntityId, GameModelRef, GameModelRef> Changed { get; init; }
}

/// <summary>One entity's look as <see cref="ModelSync.TryGet"/> found it.</summary>
internal readonly record struct ModelLook(Guid Template, string TemplateName, Guid Drawn, Guid Own, Guid? Chosen,
    CreatureModelState State, string Reason, string? Variant);

internal sealed class ModelSync(ModelSyncKind kind)
{
    private const int Ok = VisualsNative.Ok;
    private const uint UnknownModel = 1, Skeleton = 2, NoOwnModel = 6;  // KILN_VISUALS_MODEL_REASON_*
    private const int WaitingLogMs = 5000, PruneEveryMs = 1000, TidyAfterMs = 2000;
    private const int DrawnInFull = 20;  // changed creatures whose line also says what met them: a herd needs it once
    private const int PieceFrame = 16 * 1024;  // a whole base of 300 still fits in one step

    private sealed class Joining(uint[] entities)
    {
        public uint[] Entities = entities;
        public int Next, Failures;
    }

    /// <summary>What a game watches for one creature it draws.</summary>
    private sealed class Watch
    {
        public Guid Template;     // whose look this is: the id can be given to another creature
        public Guid? Drawn;       // the model last seen drawn
        public long Since;        // when the row came to this game
        public long? InView;      // since when the creature has been in the client world, still waiting for its change
        public bool ToldWaiting, ToldRefused, ToldDrawn;
    }

    private readonly object Gate = new();
    private ICreatureModelHost? _set;
    private ModelLiveHost? _live;
    /// <summary>The game itself, for this kind.</summary>
    internal ModelLiveHost Live => _live ??= new ModelLiveHost(this, kind);
    private ICreatureModelHost _host => _set ?? Live;
    internal NetChannel? Channel => _channel;
    /// <summary>Server: every changed creature, by entity.</summary>
    private readonly Dictionary<uint, CreatureModelRow> Rows = new();
    /// <summary>Joined client: what the server sent.</summary>
    private readonly Dictionary<uint, CreatureModelRow> Received = new();
    private readonly Dictionary<uint, Watch> Watches = new();
    /// <summary>Watched creatures whose drawn model isn't yet what their row says.</summary>
    private readonly HashSet<uint> Unsettled = new();
    private readonly Dictionary<uint, int> Misses = new();
    // server: the serial of the creature a row was set for (only those whose serial was known): the template alone
    // can't tell a horse from the next horse that gets the id
    private readonly Dictionary<uint, ulong> Serials = new();
    private readonly HashSet<uint> _unsent = new();  // server, batched kinds: changed since the last step
    private readonly Queue<uint> _order = new();
    private readonly HashSet<uint> _clears = new();
    private readonly Dictionary<object, Joining> _joining = new();
    private int _pruneAt;  // where the next check of more than kind.PruneAtOnce rows goes on
    private bool _dirty;  // this game's native table lags its rows
    private bool _dropDue;  // native refused to forget the last world's rows: before any new row
    private bool _nativeOn;  // native took rows at the last step
    private uint _clientSession, _serverSession;
    private int _pollAt;   // where the next poll of more than PollAtOnce creatures goes on
    private long? _tidyAt; // when native kiln.visuals is asked to take its draw link out, if nothing needs it
    private long _pruned;
    private int _badFrames, _nativeFaults, _drawnTold, _refusedTold, _waitingTold;
    private bool _started;
    private int _startGeneration = -1;
    private NetChannel? _channel;
    private bool _clientHooked;
    private IDisposable? _serverTick;

    /// <summary>The server's world changed or ended: every row went (its layers are dropped too).</summary>
    internal event Action? ServerReset;

    /// <summary>The creature of this template is gone and its row went (its layers are dropped too).</summary>
    internal event Action<EntityId, Guid>? Gone;

    internal void Reset(ICreatureModelHost? host = null)
    {
        lock (Gate)
        {
            _set = host;
            Rows.Clear();
            Received.Clear();
            Watches.Clear();
            Unsettled.Clear();
            Misses.Clear();
            Serials.Clear();
            _unsent.Clear();
            _order.Clear();
            _clears.Clear();
            _joining.Clear();
            _pruneAt = 0;
            _dirty = _dropDue = _nativeOn = false;
            _clientSession = _serverSession = 0;
            _pollAt = 0;
            _tidyAt = null;
            _pruned = 0;
            _badFrames = _nativeFaults = _drawnTold = _refusedTold = _waitingTold = 0;
            _started = false;
            _startGeneration = -1;
            _serverTick?.Dispose();
            _serverTick = null;
            try { _channel?.Dispose(); } catch { /* closing on reset */ }
            _channel = null;
        }
    }

    internal bool Available => _host.Available;

    /// <summary>This game holds the list and sends it: a dedicated server, or a host.</summary>
    internal bool IsServer => _host.IsServer;

    /// <summary>The entity's template and serial now (0: not known); null when nothing has the id.</summary>
    internal (Guid Template, ulong Serial)? Identity(EntityId entity) =>
        _host.Template(entity) is { } template ? (template, _host.Serial(entity)) : null;

    /// <summary>Throws <see cref="KilnUnavailableException"/> while creature models are off.</summary>
    internal void Require()
    {
        if (!_host.Available) throw ServiceCaps.Unavailable(kind.Capability, $"{kind.Log}s can't be changed here");
    }

    /// <summary>The model GUID <paramref name="model"/> names in this game.</summary>
    /// <exception cref="ArgumentException">A live visual, or a reference that names no model here.</exception>
    internal Guid ModelOf(GameModelRef model)
    {
        if (model.Kind == GameModelRefKind.Model) return model.ModelId;
        if (model.Kind is GameModelRefKind.Item or GameModelRefKind.Prop && _host.ModelOf(model) is { } found && found != Guid.Empty)
            return found;
        throw new ArgumentException(model.Kind == GameModelRefKind.LiveVisual
            ? "a live visual belongs to one entity: name a model, a prop or an item"
            : $"{model.Key} names no model in this game", nameof(model));
    }

    /// <summary>The server's rows (tests and diagnostics).</summary>
    internal IReadOnlyDictionary<uint, CreatureModelRow> Held
    {
        get { lock (Gate) return new Dictionary<uint, CreatureModelRow>(Rows); }
    }

    // The poll may have seen a serial after the layer was first set.
    internal ulong HeldSerial(EntityId entity)
    {
        lock (Gate) return Serials.GetValueOrDefault(entity.Value);
    }

    /// <summary>What a joined client received (tests and diagnostics).</summary>
    internal IReadOnlyDictionary<uint, CreatureModelRow> ClientRows
    {
        get { lock (Gate) return new Dictionary<uint, CreatureModelRow>(Received); }
    }

    // ---- the server ----

    /// <summary>Server (tick thread): tells every game what <paramref name="creature"/> (of <paramref name="template"/>)
    /// is drawn with: <paramref name="model"/> (<see cref="Guid.Empty"/>: its own) and its variant id (null: none).
    /// Returns why this game can't draw the model (then nothing changed), else null. <paramref name="serial"/>: the
    /// creature's (<see cref="EntityRef.Serial"/>; 0: not known), so that another creature given the id later drops the row.</summary>
    internal string? Publish(EntityId creature, Guid template, Guid model, string? variant, ulong serial = 0)
    {
        if (creature.IsNone) return null;
        EnsureStarted();
        var row = new CreatureModelRow(creature.Value, template, model, kind.Batched ? null : CreatureModelWire.Sendable(variant));
        var empty = model == Guid.Empty && row.Variant is null;
        lock (Gate)
        {
            var had = Rows.TryGetValue(row.Entity, out var was);
            if (empty && !had) return null;
            if (had && was == row)
            {
                // The wire row can stay identical even though the choice was made for another creature.
                if (serial != 0 && serial != Serials.GetValueOrDefault(row.Entity))
                {
                    Serials[row.Entity] = serial;
                    Misses.Remove(row.Entity);
                }
                return null;
            }
            if (!had && Rows.Count >= kind.MaxRows)
                return $"{kind.MaxRows} {kind.Things} already have another model{kind.OrMore}";
            // The world these rows are for: one chosen after ServerStopping() (a mod's own handler) ends with it.
            if (Rows.Count == 0) _serverSession = _host.ServerWorldSession;
            DropDueLocked();
            if (kind.Batched) _dirty |= _host.IsClient;  // with this step's others, at the next ClientTick
            else if (_host.IsClient && (model != Guid.Empty || had && was.Model != Guid.Empty))
            {
                var rc = _host.NativeModels([row], 0);  // this game draws from its own table, from this step on
                if (rc == Ok && model != Guid.Empty && _host.NativeState(row.Entity, out var now) == Ok &&
                    Refusal(now.Reason) is { } why)
                {
                    _host.NativeModels([had ? was : row with { Model = Guid.Empty }], 0);
                    return why;
                }
                if (rc == VisualsNative.ErrBufferTooSmall)
                    return $"{kind.MaxRows} {kind.Things} already have another model";
                if (rc != Ok) _dirty = true;
            }
            if (empty) Rows.Remove(row.Entity);
            else Rows[row.Entity] = row;
            Misses.Remove(row.Entity);
            if (!empty && serial != 0) Serials[row.Entity] = serial;
            else Serials.Remove(row.Entity);
            if (_host.IsClient) WatchLocked(row.Entity, template);
            if (kind.Batched)
            {
                if (empty) _clears.Add(row.Entity);
                else
                {
                    _clears.Remove(row.Entity);
                    if (_unsent.Add(row.Entity)) _order.Enqueue(row.Entity);
                }
                return null;
            }
        }
        var limit = _host.MaxMessageBytes;
        var frames = empty ? CreatureModelWire.EncodeClear([row.Entity], limit) : CreatureModelWire.EncodeSet([row], limit);
        foreach (var f in frames) _host.Broadcast(empty ? CreatureModelWire.MsgClear : CreatureModelWire.MsgSet, f);
        if (model != Guid.Empty)
            _host.Log(LogLevel.Info, $"{kind.Log}: {creature.Value} {Name(template)} -> {GameModelRef.Model(model).Key}");
        return null;

        string? Refusal(uint reason) =>
            reason is UnknownModel or Skeleton or NoOwnModel ? ReasonText(reason) : null;
    }

    private int PieceLimit => Math.Min(PieceFrame, _host.MaxMessageBytes);
    private int PiecesPerFrame => Math.Max(1, (PieceLimit - CreatureModelWire.HeaderBytes) / CreatureModelWire.FixedRowBytes);

    /// <summary>Clear first so a full client can take new rows. Send one batch of models in order
    /// per step so a frequently changed piece can't starve the rest.</summary>
    private void SendChanged()
    {
        List<CreatureModelRow> set;
        uint[] clear;
        lock (Gate)
        {
            if (_order.Count == 0 && _clears.Count == 0) return;
            clear = [.. _clears];
            _clears.Clear();
            var max = PiecesPerFrame;
            set = new(Math.Min(max, _order.Count));
            while (set.Count < max && _order.TryDequeue(out var e))
            {
                _unsent.Remove(e);
                if (Rows.TryGetValue(e, out var row)) set.Add(row);
            }
        }
        if (!_host.IsServer) return;
        var limit = PieceLimit;
        if (clear.Length != 0)
            foreach (var f in CreatureModelWire.EncodeClear(clear, limit)) _host.Broadcast(CreatureModelWire.MsgClear, f);
        foreach (var f in CreatureModelWire.EncodeSet(set, limit)) _host.Broadcast(CreatureModelWire.MsgSet, f);
        _host.Log(LogLevel.Debug, $"{kind.Log}: told the players about {set.Count} changed and {clear.Length} with their own again");
    }

    /// <summary>Server: a new server world (or none: hosting ended): every row goes. Clients drop theirs with their own
    /// world.</summary>
    internal void ClearAll()
    {
        uint[] drop;
        lock (Gate)
        {
            drop = [.. Rows.Keys, .. _clears];
            Rows.Clear();
            _unsent.Clear();
            _order.Clear();
            _clears.Clear();
            _joining.Clear();
            Misses.Clear();
            Serials.Clear();
            _tidyAt = _host.NowMs + TidyAfterMs;
            if (!_host.IsServer && Received.Count != 0)
            {
                // the next server's rows came before this game noticed that hosting ended: only the old ones go
                foreach (var e in drop)
                    if (!Received.ContainsKey(e)) { Watches.Remove(e); Unsettled.Remove(e); }
                _dirty = true;
            }
            else if ((drop.Length != 0 || kind.Batched && (_dirty || Watches.Count != 0)) && _host.IsClient)
            {
                Watches.Clear();
                Unsettled.Clear();
                _dirty = false;
                DropNative();
            }
        }
        ServerReset?.Invoke();
        if (drop.Length == 0 || !_host.IsServer) return;
        foreach (var f in CreatureModelWire.EncodeClear(drop, kind.Batched ? PieceLimit : _host.MaxMessageBytes))
            _host.Broadcast(CreatureModelWire.MsgClear, f);
    }

    /// <summary>Server: its world is ending (ServerStopping). A mod can choose models for the next one before this
    /// service's first tick in it (in ServerStarted), so that tick must not take the rows for the old world's.</summary>
    internal void ServerStopping()
    {
        ClearAll();
        lock (Gate) _serverSession = 0;
    }

    /// <summary>Native forgets every row: the bodies went with their world, so nothing is taken off them. Refused on a
    /// thread that steps no world (one that only ends it): then the next step does it, before any row of a new world
    /// goes over.</summary>
    private void DropNative()
    {
        lock (Gate)
        {
            _dropDue = true;
            DropDueLocked();
        }
    }

    private void DropDueLocked()
    {
        if (_dropDue)
            _dropDue = _host.NativeModels([], VisualsNative.CreatureModelsReplace | VisualsNative.CreatureModelsDrop) ==
                       VisualsNative.ErrWrongThread;
    }

    /// <summary>Server: a Kiln client's kiln:models is ready: it gets every row held.</summary>
    internal void SendSnapshot(object peer)
    {
        if (kind.Batched)
        {
            lock (Gate) _joining[peer] = new Joining([.. Rows.Keys.Order()]);
            SendPart(peer);
            return;
        }
        List<CreatureModelRow> rows;
        lock (Gate) rows = [.. Rows.Values.OrderBy(r => r.Entity)];
        foreach (var f in CreatureModelWire.EncodeSnapshot(rows, _host.MaxMessageBytes))
            _host.Send(peer, CreatureModelWire.MsgSnapshot, f);
    }

    // Keep only ids across steps. A change during the join is broadcast as usual, and a later part
    // can never overwrite it with an old choice or bring a removed piece back. Only the first part resets.
    private void SendPart(object peer)
    {
        Joining join;
        List<CreatureModelRow> rows = [];
        int next;
        lock (Gate)
        {
            if (!_joining.TryGetValue(peer, out join!)) return;
            if (peer is NetPeer { State: not NetPeerState.Ready })
            {
                _joining.Remove(peer);
                return;
            }
            if (join.Next == 0 && join.Failures > 0) join.Entities = [.. Rows.Keys.Order()];
            next = join.Next;
            var max = PiecesPerFrame;
            while (next < join.Entities.Length && rows.Count < max)
                if (Rows.TryGetValue(join.Entities[next++], out var row)) rows.Add(row);
        }
        var first = join.Next == 0;
        var frames = first ? CreatureModelWire.EncodeSnapshot(rows, PieceLimit) : CreatureModelWire.EncodeSet(rows, PieceLimit);
        var sent = frames.Count == 0 || _host.TrySend(peer, first ? CreatureModelWire.MsgSnapshot : CreatureModelWire.MsgSet, frames[0]);
        lock (Gate)
        {
            if (_joining.GetValueOrDefault(peer) != join) return;
            if (!sent)
            {
                if (++join.Failures < 120) return;
                _joining.Remove(peer);
                _host.Log(LogLevel.Warn, $"{kind.Log}: the connection could not take the rest of the joining player's models");
                return;
            }
            join.Failures = 0;
            join.Next = next;
            if (next == join.Entities.Length) _joining.Remove(peer);
        }
    }

    /// <summary>Server tick: a new world drops everything; a row whose creature is gone goes (seen gone twice, a second
    /// apart, so a body made this step is never dropped).</summary>
    internal void ServerTick()
    {
        var session = _host.ServerWorldSession;
        bool reset;
        List<(CreatureModelRow Row, ulong Serial)>? check = null;
        lock (Gate)
        {
            DropDueLocked();
            reset = _serverSession != 0 && session != _serverSession;
            _serverSession = session;
            if (!reset && Rows.Count != 0 && _host.NowMs - _pruned >= PruneEveryMs)
            {
                _pruned = _host.NowMs;
                IEnumerable<CreatureModelRow> some = Rows.Values;
                if (Rows.Count > kind.PruneAtOnce)
                {
                    if (_pruneAt >= Rows.Count) _pruneAt = 0;
                    some = some.Skip(_pruneAt).Take(kind.PruneAtOnce);
                    _pruneAt += kind.PruneAtOnce;
                }
                check = [.. some.Select(r => (r, Serials.GetValueOrDefault(r.Entity)))];
            }
        }
        if (reset) ClearAll();
        else if (kind.Batched)
        {
            SendChanged();
            object[]? peers;
            lock (Gate) peers = _joining.Count > 0 ? [.. _joining.Keys] : null;
            if (peers is not null)
                foreach (var peer in peers) SendPart(peer);
        }
        if (check is null) return;
        foreach (var (row, serial) in check)
        {
            var id = new EntityId(row.Entity);
            var sameTemplate = _host.Template(id) == row.Template;
            var now = sameTemplate ? _host.Serial(id) : 0;
            lock (Gate)
            {
                if (!Rows.TryGetValue(row.Entity, out var current) || current != row || Serials.GetValueOrDefault(row.Entity) != serial)
                    continue;
                if (sameTemplate && (serial == 0 || now == 0 || now == serial))
                {
                    if (serial == 0 && now != 0) Serials[row.Entity] = now;
                    Misses.Remove(row.Entity);
                    continue;
                }
                var misses = Misses.GetValueOrDefault(row.Entity) + 1;
                Misses[row.Entity] = misses;
                if (misses < 2 && !(kind.Batched && sameTemplate && now != 0 && serial != 0 && now != serial)) continue;
            }
            Publish(new EntityId(row.Entity), row.Template, Guid.Empty, null);
            Gone?.Invoke(new EntityId(row.Entity), row.Template);
        }
    }

    // ---- a joined client ----

    /// <summary>A joined client: a frame from the server. False when it was dropped (malformed, or sent to the server).</summary>
    internal bool OnFrame(bool fromServer, ushort message, ReadOnlySpan<byte> body)
    {
        if (!fromServer || _host.IsServer) return false;  // strictly server -> client; a host draws from its own table
        switch (message)
        {
            case CreatureModelWire.MsgSnapshot or CreatureModelWire.MsgSet:
            {
                if (!CreatureModelWire.TryDecodeRows(body, message == CreatureModelWire.MsgSnapshot, out var reset, out var rows))
                    return Bad($"a malformed {kind.Log} frame");
                if (kind.Batched) PrepareClientWorld();
                lock (Gate)
                {
                    // A fresh snapshot can beat the tick that observes the new world (including its loading state).
                    if (reset)
                    {
                        _clientSession = _host.ClientWorldSession;
                        foreach (var r in Received.Values) WatchLocked(r.Entity, r.Template);
                        Received.Clear();
                    }
                    else AdoptSessionLocked();
                    foreach (var r in rows)
                    {
                        if (Received.Count >= kind.MaxRows && !Received.ContainsKey(r.Entity)) break;
                        Received[r.Entity] = r;
                        WatchLocked(r.Entity, r.Template);
                    }
                    _dirty = true;
                }
                if (!kind.Batched) ApplyNative();
                return true;
            }
            case CreatureModelWire.MsgClear:
            {
                if (!CreatureModelWire.TryDecodeClear(body, out var entities)) return Bad($"a malformed {kind.Log} clear");
                if (kind.Batched) PrepareClientWorld();
                lock (Gate)
                {
                    AdoptSessionLocked();
                    foreach (var e in entities)
                        if (Received.Remove(e, out var was)) WatchLocked(e, was.Template);
                    _dirty = true;
                }
                if (!kind.Batched) ApplyNative();
                return true;
            }
            default:
                return Bad($"an unknown {kind.Log} message {message}");
        }
    }

    // A message for the new world can come before either tick. A replacement would try to undo
    // old changes on unrelated pieces with the same ids. Forget the old bodies and watches first.
    private void PrepareClientWorld()
    {
        bool hosted;
        lock (Gate) hosted = _serverSession != 0 && _host.ServerWorldSession == 0;
        if (hosted) ServerStopping();
        lock (Gate)
        {
            if (_clientSession == 0 || _clientSession == _host.ClientWorldSession) return;
            Received.Clear();
            Watches.Clear();
            Unsettled.Clear();
            _dropDue = true;
            _clientSession = 0;
        }
    }

    /// <summary>A joined client left its server: what it sent goes.</summary>
    internal void Disconnected()
    {
        if (_host.IsServer) return;
        lock (Gate)
        {
            Received.Clear();
            Watches.Clear();
            Unsettled.Clear();
            _clientSession = 0;
            _dirty = false;
            _tidyAt = _host.NowMs + TidyAfterMs;
        }
        DropNative();
    }

    /// <summary>A game that draws, every step: a joined client drops the last world's rows in a new one and brings its
    /// native table up to date; then what is drawn now is read back.</summary>
    internal void ClientTick()
    {
        if (!_host.IsServer)
        {
            var dropped = false;
            lock (Gate)
            {
                var now = _host.ClientWorldSession;
                if (_clientSession == 0) _clientSession = now;
                else if (now != _clientSession)
                {
                    // Frames that came before the client world was in game belong to the first world it enters.
                    Received.Clear();
                    Watches.Clear();
                    Unsettled.Clear();
                    _clientSession = now;
                    _dirty = false;
                    _tidyAt = _host.NowMs + TidyAfterMs;
                    dropped = true;
                }
            }
            if (dropped) DropNative();
        }
        else
        {
            lock (Gate)
            {
                if (Received.Count != 0)
                {
                    // hosting now, and nobody said that the joined world ended (Disconnected)
                    foreach (var e in Received.Keys)
                        if (!Rows.ContainsKey(e)) { Watches.Remove(e); Unsettled.Remove(e); }
                    Received.Clear();
                    _clientSession = 0;
                    _dropDue = _dirty = true;
                }
            }
        }
        var on = _host.Available;
        lock (Gate)
        {
            // native drops every row when creature models go off, and has none of those chosen before
            if (on && !_nativeOn && (_host.IsServer ? Rows : Received).Count != 0) _dirty = true;
            _nativeOn = on;
        }
        ApplyNative();
        Poll();
    }

    private void ApplyNative()
    {
        List<CreatureModelRow> rows;
        lock (Gate)
        {
            DropDueLocked();
            if (!_dirty || _dropDue) return;
            rows = [.. (_host.IsServer ? Rows.Values : Received.Values).Where(r => r.Model != Guid.Empty)];
            _dirty = false;  // a Publish while native takes this copy dirties it again
        }
        // the whole table: what is no longer listed is taken off
        var rc = _host.NativeModels(rows, VisualsNative.CreatureModelsReplace);
        lock (Gate)
        {
            if (rc == Ok) return;
            _dirty = true;
            if (++_nativeFaults == 600)  // about ten seconds of steps: not just a world still loading
                _host.Log(LogLevel.Warn, $"{kind.Log}: this game can't take the server's {kind.Log}s (code {rc})");
        }
    }

    private void WatchLocked(uint entity, Guid template)
    {
        if (!Watches.TryGetValue(entity, out var w) || w.Template != template)
            Watches[entity] = w = new Watch { Template = template };
        w.Since = _host.NowMs;
        _tidyAt = w.Since + TidyAfterMs;
        w.ToldWaiting = w.ToldRefused = w.ToldDrawn = false;
        w.InView = null;
        Unsettled.Add(entity);
    }

    private void Poll()
    {
        uint[] entities;
        lock (Gate)
        {
            if (Unsettled.Count == 0 && _tidyAt is null) return;
            if (Unsettled.Count <= kind.PollAtOnce) entities = [.. Unsettled];
            else
            {
                // creatures out of view stay open for long: every one gets its turn
                if (_pollAt >= Unsettled.Count) _pollAt = 0;
                entities = [.. Unsettled.Skip(_pollAt).Take(kind.PollAtOnce)];
                _pollAt += entities.Length;
            }
        }
        foreach (var e in entities) PollOne(e);
        lock (Gate)
        {
            if (Unsettled.Count != 0 || _tidyAt is not { } at || _host.NowMs < at) return;
            _tidyAt = null;
        }
        // Changes no row. The last revert and the last reference are done by now: native takes its draw link out.
        _host.NativeModels([], 0);
    }

    private void PollOne(uint entity)
    {
        CreatureModelRow? row;
        Watch? watch;
        lock (Gate)
        {
            row = RowLocked(entity);
            if (!Watches.TryGetValue(entity, out watch)) { Unsettled.Remove(entity); return; }
        }
        var wanted = row is { } r && r.Model != Guid.Empty ? r.Model : (Guid?)null;
        var rc = _host.NativeState(entity, out var state);
        if (rc == VisualsNative.ErrNotFound && wanted is null)
        {
            lock (Gate) { Watches.Remove(entity); Unsettled.Remove(entity); }
            return;
        }
        if (rc != Ok)
        {
            if (wanted is not null && !watch.ToldWaiting && _host.Available)
                TellWaiting(entity, watch, $"Kiln can't read its look (code {rc})");
            return;
        }
        if (state.State == CreatureModelState.Refused && !watch.ToldRefused)
        {
            watch.ToldRefused = true;
            if (!Quiet(ref _refusedTold))
                _host.Log(LogLevel.Info, $"{kind.Log}: {entity} keeps its own look: {ReasonText(state.Reason)}" +
                                         (_host.NativeWhy(entity) is { } more ? $" ({more})" : ""));
        }
        // Own although another model is chosen: the row isn't in this game's table.
        var missing = state.State == CreatureModelState.Own && wanted is { } chosen && chosen != state.Own;
        if (state.State != CreatureModelState.Loading && !missing) watch.InView = null;
        else if (!watch.ToldWaiting) TellWaiting(entity, watch, missing ? "this game's table has no row for it" : null);
        // No body of this creature was drawn with a row yet. Without a row in this game, Own is read from its template.
        if (state.Revision == 0 && (wanted is not null || state.State != CreatureModelState.Own))
        {
            if (kind.Batched && state.State == CreatureModelState.Refused)
                lock (Gate)
                    if (RowLocked(entity) == row) Unsettled.Remove(entity);
            return;
        }
        if (watch.Drawn is { } last && last != state.Drawn && _host.Template(new EntityId(entity)) is { } template &&
            template != watch.Template)
        {
            // another creature has the id: it didn't change its look
            lock (Gate)
            {
                Unsettled.Remove(entity);
                Watches.Remove(entity);
            }
            return;
        }
        var before = watch.Drawn ?? (state.Revision >= 2 ? state.Own : (Guid?)null);
        watch.Drawn = state.Drawn;
        if (before is { } was && was != state.Drawn)
            kind.Changed(_host, new EntityId(entity), GameModelRef.Model(was), GameModelRef.Model(state.Drawn));
        var done = state.State switch
        {
            CreatureModelState.Chosen => state.Drawn == wanted,
            CreatureModelState.Own => wanted is null || wanted == state.Own,
            CreatureModelState.Refused => state.Drawn == state.Own,
            _ => false,
        };
        if (!done) return;
        if (state.State == CreatureModelState.Chosen && !watch.ToldDrawn)
        {
            watch.ToldDrawn = true;
            // which model, and by which way: with this line a creature that still looks as before was changed, and isn't
            // drawn as it should be
            var full = Interlocked.Increment(ref _drawnTold) <= DrawnInFull;
            var how = full ? _host.NativeWhy(entity) : null;
            if (full || !kind.Batched)
                _host.Log(LogLevel.Info, $"{kind.Log}: {entity} drawn {_host.NowMs - watch.Since} ms after it was set, " +
                                         $"with model {state.Drawn}" + (how is null ? "" : $" ({how})"));
        }
        lock (Gate)
        {
            // A Changed handler can already have chosen the next model.
            if (RowLocked(entity) != row) return;
            Unsettled.Remove(entity);
            if (RowLocked(entity) is null && state.State == CreatureModelState.Own) Watches.Remove(entity);
        }
    }

    // A creature in view for 5 s that still looks as before: one line with what met it and what stopped the change.
    private void TellWaiting(uint entity, Watch watch, string? otherwise)
    {
        if (!_host.InClientWorld(new EntityId(entity))) { watch.InView = null; return; }
        watch.InView ??= _host.NowMs;
        if (_host.NowMs - watch.InView < WaitingLogMs) return;
        watch.ToldWaiting = true;
        if (Quiet(ref _waitingTold)) return;
        _host.Log(LogLevel.Info, $"{kind.Log}: {entity} has been here for 5 s and its look hasn't changed: " +
                                 (_host.NativeWhy(entity) ?? otherwise ?? "Kiln can't say why in this game"));
    }

    // A base full of pieces with one fault says it a few times, not once for each.
    private bool Quiet(ref int told) => kind.Batched && Interlocked.Increment(ref told) > DrawnInFull;

    private CreatureModelRow? RowLocked(uint entity) =>
        (_host.IsServer ? Rows : Received).TryGetValue(entity, out var r) ? r : null;

    private void AdoptSessionLocked()
    {
        if (_clientSession == 0) _clientSession = _host.ClientWorldSession;
    }

    // ---- what a mod reads ----

    internal bool TryGet(EntityId creature, out ModelLook look)
    {
        look = default;
        if (creature.IsNone || !_host.Available || _host.Template(creature) is not { } template) return false;
        CreatureModelRow? row;
        lock (Gate) row = RowLocked(creature.Value);
        if (row is { } stale && stale.Template != template) row = null;  // the id names another creature now
        if (kind.Batched && row is not null && _host.IsServer && HeldSerial(creature) is var held && held != 0 &&
            _host.Serial(creature) is var live && live != 0 && live != held) return false;
        // A row refused before the first body can have no template model. An empty GUID
        // is not a GameModelRef, even though the state query itself succeeded.
        if (_host.NativeState(creature.Value, out var native) != Ok || native.Own == Guid.Empty || native.Drawn == Guid.Empty)
            return false;
        var chosen = row is { } r && r.Model != Guid.Empty ? r.Model : (Guid?)null;
        var state = native.State;
        var drawn = native.Drawn;
        var reason = state == CreatureModelState.Refused ? ReasonText(native.Reason) : "";
        if (!_host.IsClient)
        {
            // a dedicated server draws nothing: what it tells everyone
            drawn = chosen ?? native.Own;
            state = chosen is null || chosen == native.Own ? CreatureModelState.Own : CreatureModelState.Chosen;
        }
        else if (chosen is { } want && want != native.Own && state == CreatureModelState.Own)
            state = CreatureModelState.Loading;  // the row is on its way to this game's table
        look = new ModelLook(template, Name(template), drawn, native.Own, chosen, state, reason, row?.Variant);
        return true;
    }

    internal string ReasonText(uint reason) => reason switch
    {
        UnknownModel => "no such model in this game",
        Skeleton => $"another skeleton than the {kind.Thing}'s own model",
        3 => "the model was not loaded after 10 seconds",
        4 => "the game could not load the model",
        5 => "the game kept the old body",
        NoOwnModel => $"this game can't name the {kind.Thing}'s own model",
        _ => "",
    };

    private string Name(Guid template) => kind.TemplateName(template) ?? "";

    private bool Bad(string what)
    {
        if (Interlocked.Increment(ref _badFrames) <= 8) _host.Log(LogLevel.Warn, $"{kind.Channel} dropped {what}");
        return false;
    }

    // ---- the live host ----

    // The optional channel has to exist for the handshake, even on a game with no prop mods.
    // Don't ask the world or the renderer anything on its behalf until something needs syncing.
    private bool Idle()
    {
        if (!kind.Batched) return false;
        lock (Gate)
            return Rows.Count == 0 && Received.Count == 0 && _joining.Count == 0 && _order.Count == 0 &&
                   _clears.Count == 0 && !_dirty && !_dropDue && _tidyAt is null && Unsettled.Count == 0;
    }

    /// <summary>Opens kiln:models (once per service generation) and follows the ticks and the connection.</summary>
    internal void EnsureStarted()
    {
        if (_set is not null) return;
        var gen = ServiceTick.Generation;
        lock (Gate)
        {
            if (_started && _startGeneration == gen) return;
            _started = true;
            _startGeneration = gen;
            _serverTick?.Dispose();
            _serverTick = ServiceTick.Add($"kiln {kind.Log}s", (in TickInfo _) =>
            {
                if (Idle()) return;
                ServerTick();  // also after hosting ended: a joined client's server session is 0, which drops the host's rows
                if (_host.IsServer && _host.IsClient) ClientTick();
            });
        }
        try
        {
            if (Network.Available && _channel is null)
            {
                var ch = Network.Channel(kind.Channel, CreatureModelWire.ChannelVersion, required: false,
                    maxMessageBytes: CreatureModelWire.MaxMessageBytes);
                ch.OnRaw((ctx, id, body) => OnFrame(ctx.Direction != NetDirection.ToServer && ctx.Sender.IsServer, id, body));
                ch.Ready += peer =>
                {
                    if (!_host.IsServer || peer.IsServer) return;
                    if (VisualsRuntime.IsLocalHostPeer(peer, Client.Available && Client.IsHosting, ModelLiveHost.LocalPlayer)) return;
                    SendSnapshot(peer);
                };
                lock (Gate) _channel = ch;
            }
            if (Client.Available && Client.IsClient && !_clientHooked)
            {
                _clientHooked = true;  // once per process (as kiln:bodies' client tick)
                Client.Tick += (in TickInfo _) =>
                {
                    if (!Idle() && !_host.IsServer) ClientTick();  // a host's is the service tick's
                };
                if (Network.Available) Network.Disconnected += _ => Disconnected();
            }
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            _host.Log(LogLevel.Warn, $"{kind.Channel} is unavailable ({e.Message}): joined players see the {kind.Things}' own models");
        }
    }
}
