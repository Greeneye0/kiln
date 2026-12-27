// SPDX-License-Identifier: MIT
// since 0.2.0-dev.33.28: which model each changed creature is drawn with. The server (a dedicated server or a host) holds
// one row per changed creature, sent to Kiln clients over kiln:models; every game that draws hands its rows to native
// kiln.visuals (creature_model.cpp), which changes the body in the game's own drawing program once the new model is
// loaded. A host writes its native table at once, so nobody there sees the old look on a body made this step. What is
// drawn is read back from the game, and CreatureModelChangedEvent follows it. Players without Kiln see the own models.
using System.Diagnostics;

namespace Kiln;

/// <summary>Native kiln.visuals' answer about one creature.</summary>
internal readonly record struct CreatureModelDrawn(CreatureModelState State, uint Reason, uint Revision, Guid Own, Guid Drawn);

/// <summary>The game and the network behind <see cref="CreatureModelSync"/> (live: <see cref="CreatureModelSync.LiveHost"/>;
/// tests: a fake).</summary>
internal interface ICreatureModelHost
{
    /// <summary>Creature models can be changed (on a dedicated server: chosen for the players).</summary>
    bool Available { get; }
    /// <summary>This game holds the list and sends it: a dedicated server, or a host.</summary>
    bool IsServer { get; }
    /// <summary>This game draws: a host or a joined client.</summary>
    bool IsClient { get; }
    uint ClientWorldSession { get; }
    uint ServerWorldSession { get; }
    int MaxMessageBytes { get; }
    void Broadcast(ushort message, byte[] body);
    void Send(object peer, ushort message, byte[] body);
    /// <summary>native creature_models: a KilnResult.</summary>
    int NativeModels(IReadOnlyList<CreatureModelRow> rows, uint flags);
    /// <summary>native creature_model_state: a KilnResult.</summary>
    int NativeState(uint entity, out CreatureModelDrawn state);
    /// <summary>The model GUID of an item or prop reference; null when this game has none for it.</summary>
    Guid? ModelOf(GameModelRef model);
    /// <summary>The entity's template in the server's world (server) or the client's; null when it isn't there.</summary>
    Guid? Template(EntityId entity);
    /// <summary>Server: the entity's serial (<see cref="EntityRef.Serial"/>); 0 when it isn't there or this game can't say.</summary>
    ulong Serial(EntityId entity) => 0;
    /// <summary>The entity is in this game's client world (streamed in).</summary>
    bool InClientWorld(EntityId entity);
    /// <summary>native kiln.internal.creature_model: what met the creature and what stopped its change, in words; null when
    /// this game can't say.</summary>
    string? NativeWhy(uint entity);
    void Raise(CreatureModelChangedEvent ev);
    void Log(LogLevel level, string text);
    long NowMs { get; }
}

internal static class CreatureModelSync
{
    private const int Ok = VisualsNative.Ok;
    private const uint UnknownModel = 1, Skeleton = 2, NoOwnModel = 6;  // KILN_VISUALS_MODEL_REASON_*
    private const int WaitingLogMs = 5000, PruneEveryMs = 1000, PollAtOnce = 256, TidyAfterMs = 2000;
    private const int DrawnInFull = 20;  // changed creatures whose line also says what met them: a herd needs it once

    /// <summary>What a game watches for one creature it draws.</summary>
    private sealed class Watch
    {
        public Guid Template;     // whose look this is: the id can be given to another creature
        public Guid? Drawn;       // the model last seen drawn
        public long Since;        // when the row came to this game
        public long? InView;      // since when the creature has been in the client world, still waiting for its change
        public bool ToldWaiting, ToldRefused, ToldDrawn;
    }

    private static readonly object Gate = new();
    private static ICreatureModelHost _host = LiveHost.Instance;
    /// <summary>Server: every changed creature, by entity.</summary>
    private static readonly Dictionary<uint, CreatureModelRow> Rows = new();
    /// <summary>Joined client: what the server sent.</summary>
    private static readonly Dictionary<uint, CreatureModelRow> Received = new();
    private static readonly Dictionary<uint, Watch> Watches = new();
    /// <summary>Watched creatures whose drawn model isn't yet what their row says.</summary>
    private static readonly HashSet<uint> Unsettled = new();
    private static readonly Dictionary<uint, int> Misses = new();
    // server: the serial of the creature a row was set for (only those whose serial was known): the template alone
    // can't tell a horse from the next horse that gets the id
    private static readonly Dictionary<uint, ulong> Serials = new();
    private static bool _dirty;  // this game's native table lags its rows
    private static bool _dropDue;  // native refused to forget the last world's rows: before any new row
    private static bool _nativeOn;  // native took rows at the last step
    private static uint _clientSession, _serverSession;
    private static int _pollAt;   // where the next poll of more than PollAtOnce creatures goes on
    private static long? _tidyAt; // when native kiln.visuals is asked to take its draw link out, if nothing needs it
    private static long _pruned;
    private static int _badFrames, _nativeFaults, _drawnTold;
    private static bool _started;
    private static int _startGeneration = -1;
    private static NetChannel? _channel;
    private static bool _clientHooked;
    private static IDisposable? _serverTick;

    /// <summary>The server's world changed or ended: every row went (Kiln.Creatures drops its layers).</summary>
    internal static event Action? ServerReset;

    /// <summary>The creature of this template is gone and its row went (Kiln.Creatures drops its layers).</summary>
    internal static event Action<EntityId, Guid>? CreatureGone;

    /// <summary>A template's name, set by Kiln.Creatures (its catalog).</summary>
    internal static Func<Guid, string?>? TemplateNames { get; set; }

    internal static void Reset(ICreatureModelHost? host = null)
    {
        lock (Gate)
        {
            _host = host ?? LiveHost.Instance;
            Rows.Clear();
            Received.Clear();
            Watches.Clear();
            Unsettled.Clear();
            Misses.Clear();
            Serials.Clear();
            _dirty = _dropDue = _nativeOn = false;
            _clientSession = _serverSession = 0;
            _pollAt = 0;
            _tidyAt = null;
            _pruned = 0;
            _badFrames = _nativeFaults = _drawnTold = 0;
            _started = false;
            _startGeneration = -1;
            _serverTick?.Dispose();
            _serverTick = null;
            try { _channel?.Dispose(); } catch { /* closing on reset */ }
            _channel = null;
        }
    }

    internal static bool Available => _host.Available;

    /// <summary>Throws <see cref="KilnUnavailableException"/> while creature models are off.</summary>
    internal static void Require()
    {
        if (!_host.Available) throw ServiceCaps.Unavailable(CreatureModels.Capability, "creature models can't be changed here");
    }

    /// <summary>The model GUID <paramref name="model"/> names in this game.</summary>
    /// <exception cref="ArgumentException">A live visual, or a reference that names no model here.</exception>
    internal static Guid ModelOf(GameModelRef model)
    {
        if (model.Kind == GameModelRefKind.Model) return model.ModelId;
        if (model.Kind is GameModelRefKind.Item or GameModelRefKind.Prop && _host.ModelOf(model) is { } found && found != Guid.Empty)
            return found;
        throw new ArgumentException(model.Kind == GameModelRefKind.LiveVisual
            ? "a live visual belongs to one entity: name a model, a prop or an item"
            : $"{model.Key} names no model in this game", nameof(model));
    }

    /// <summary>The server's rows (tests and diagnostics).</summary>
    internal static IReadOnlyDictionary<uint, CreatureModelRow> Held
    {
        get { lock (Gate) return new Dictionary<uint, CreatureModelRow>(Rows); }
    }

    // The poll may have seen a serial after the layer was first set.
    internal static ulong HeldSerial(EntityId entity)
    {
        lock (Gate) return Serials.GetValueOrDefault(entity.Value);
    }

    /// <summary>What a joined client received (tests and diagnostics).</summary>
    internal static IReadOnlyDictionary<uint, CreatureModelRow> ClientRows
    {
        get { lock (Gate) return new Dictionary<uint, CreatureModelRow>(Received); }
    }

    // ---- the server ----

    /// <summary>Server (tick thread): tells every game what <paramref name="creature"/> (of <paramref name="template"/>)
    /// is drawn with: <paramref name="model"/> (<see cref="Guid.Empty"/>: its own) and its variant id (null: none).
    /// Returns why this game can't draw the model (then nothing changed), else null. <paramref name="serial"/>: the
    /// creature's (<see cref="EntityRef.Serial"/>; 0: not known), so that another creature given the id later drops the row.</summary>
    internal static string? Publish(EntityId creature, Guid template, Guid model, string? variant, ulong serial = 0)
    {
        if (creature.IsNone) return null;
        EnsureStarted();
        var row = new CreatureModelRow(creature.Value, template, model, CreatureModelWire.Sendable(variant));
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
            if (!had && Rows.Count >= CreatureModelWire.MaxRows)
                return $"{CreatureModelWire.MaxRows} creatures already have another model or a variant";
            // The world these rows are for: one chosen after ServerStopping() (a mod's own handler) ends with it.
            if (Rows.Count == 0) _serverSession = _host.ServerWorldSession;
            DropDueLocked();
            if (_host.IsClient && (model != Guid.Empty || had && was.Model != Guid.Empty))
            {
                var rc = _host.NativeModels([row], 0);  // this game draws from its own table, from this step on
                if (rc == Ok && model != Guid.Empty && _host.NativeState(row.Entity, out var now) == Ok &&
                    Refusal(now.Reason) is { } why)
                {
                    _host.NativeModels([had ? was : row with { Model = Guid.Empty }], 0);
                    return why;
                }
                if (rc == VisualsNative.ErrBufferTooSmall)
                    return $"{CreatureModelWire.MaxRows} creatures already have another model";
                if (rc != Ok) _dirty = true;
            }
            if (empty) Rows.Remove(row.Entity);
            else Rows[row.Entity] = row;
            Misses.Remove(row.Entity);
            if (!empty && serial != 0) Serials[row.Entity] = serial;
            else Serials.Remove(row.Entity);
            if (_host.IsClient) WatchLocked(row.Entity, template);
        }
        var limit = _host.MaxMessageBytes;
        var frames = empty ? CreatureModelWire.EncodeClear([row.Entity], limit) : CreatureModelWire.EncodeSet([row], limit);
        foreach (var f in frames) _host.Broadcast(empty ? CreatureModelWire.MsgClear : CreatureModelWire.MsgSet, f);
        if (model != Guid.Empty)
            _host.Log(LogLevel.Info, $"creature model: {creature.Value} {Name(template)} -> {GameModelRef.Model(model).Key}");
        return null;

        static string? Refusal(uint reason) =>
            reason is UnknownModel or Skeleton or NoOwnModel ? ReasonText(reason) : null;
    }

    /// <summary>Server: a new server world (or none: hosting ended): every row goes. Clients drop theirs with their own
    /// world.</summary>
    internal static void ClearAll()
    {
        uint[] drop;
        lock (Gate)
        {
            drop = [.. Rows.Keys];
            Rows.Clear();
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
            else if (drop.Length != 0 && _host.IsClient)
            {
                Watches.Clear();
                Unsettled.Clear();
                DropNative();
            }
        }
        ServerReset?.Invoke();
        if (drop.Length == 0 || !_host.IsServer) return;
        foreach (var f in CreatureModelWire.EncodeClear(drop, _host.MaxMessageBytes)) _host.Broadcast(CreatureModelWire.MsgClear, f);
    }

    /// <summary>Server: its world is ending (ServerStopping). A mod can choose models for the next one before this
    /// service's first tick in it (in ServerStarted), so that tick must not take the rows for the old world's.</summary>
    internal static void ServerStopping()
    {
        ClearAll();
        lock (Gate) _serverSession = 0;
    }

    /// <summary>Native forgets every row: the bodies went with their world, so nothing is taken off them. Refused on a
    /// thread that steps no world (one that only ends it): then the next step does it, before any row of a new world
    /// goes over.</summary>
    private static void DropNative()
    {
        lock (Gate)
        {
            _dropDue = true;
            DropDueLocked();
        }
    }

    private static void DropDueLocked()
    {
        if (_dropDue)
            _dropDue = _host.NativeModels([], VisualsNative.CreatureModelsReplace | VisualsNative.CreatureModelsDrop) ==
                       VisualsNative.ErrWrongThread;
    }

    /// <summary>Server: a Kiln client's kiln:models is ready: it gets every row held.</summary>
    internal static void SendSnapshot(object peer)
    {
        List<CreatureModelRow> rows;
        lock (Gate) rows = [.. Rows.Values.OrderBy(r => r.Entity)];
        foreach (var f in CreatureModelWire.EncodeSnapshot(rows, _host.MaxMessageBytes))
            _host.Send(peer, CreatureModelWire.MsgSnapshot, f);
    }

    /// <summary>Server tick: a new world drops everything; a row whose creature is gone goes (seen gone twice, a second
    /// apart, so a body made this step is never dropped).</summary>
    internal static void ServerTick()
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
                check = [.. Rows.Values.Select(r => (r, Serials.GetValueOrDefault(r.Entity)))];
            }
        }
        if (reset) ClearAll();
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
                if (misses < 2) continue;
            }
            Publish(new EntityId(row.Entity), row.Template, Guid.Empty, null);
            CreatureGone?.Invoke(new EntityId(row.Entity), row.Template);
        }
    }

    // ---- a joined client ----

    /// <summary>A joined client: a frame from the server. False when it was dropped (malformed, or sent to the server).</summary>
    internal static bool OnFrame(bool fromServer, ushort message, ReadOnlySpan<byte> body)
    {
        if (!fromServer || _host.IsServer) return false;  // strictly server -> client; a host draws from its own table
        switch (message)
        {
            case CreatureModelWire.MsgSnapshot or CreatureModelWire.MsgSet:
            {
                if (!CreatureModelWire.TryDecodeRows(body, message == CreatureModelWire.MsgSnapshot, out var reset, out var rows))
                    return Bad("a malformed creature model frame");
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
                        if (Received.Count >= CreatureModelWire.MaxRows && !Received.ContainsKey(r.Entity)) break;
                        Received[r.Entity] = r;
                        WatchLocked(r.Entity, r.Template);
                    }
                    _dirty = true;
                }
                ApplyNative();
                return true;
            }
            case CreatureModelWire.MsgClear:
            {
                if (!CreatureModelWire.TryDecodeClear(body, out var entities)) return Bad("a malformed creature model clear");
                lock (Gate)
                {
                    AdoptSessionLocked();
                    foreach (var e in entities)
                        if (Received.Remove(e, out var was)) WatchLocked(e, was.Template);
                    _dirty = true;
                }
                ApplyNative();
                return true;
            }
            default:
                return Bad($"an unknown creature model message {message}");
        }
    }

    /// <summary>A joined client left its server: what it sent goes.</summary>
    internal static void Disconnected()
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
    internal static void ClientTick()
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

    private static void ApplyNative()
    {
        List<CreatureModelRow> rows;
        lock (Gate)
        {
            DropDueLocked();
            if (!_dirty || _dropDue) return;
            rows = [.. _host.IsServer ? Rows.Values : Received.Values];
        }
        // the whole table: what is no longer listed is taken off
        var rc = _host.NativeModels(rows.Where(r => r.Model != Guid.Empty).ToList(), VisualsNative.CreatureModelsReplace);
        lock (Gate)
        {
            if (rc == Ok) _dirty = false;
            else if (++_nativeFaults == 600)  // about ten seconds of steps: not just a world still loading
                _host.Log(LogLevel.Warn, $"creature model: this game can't take the server's creature models (code {rc})");
        }
    }

    private static void WatchLocked(uint entity, Guid template)
    {
        if (!Watches.TryGetValue(entity, out var w) || w.Template != template)
            Watches[entity] = w = new Watch { Template = template };
        w.Since = _host.NowMs;
        _tidyAt = w.Since + TidyAfterMs;
        w.ToldWaiting = w.ToldRefused = w.ToldDrawn = false;
        w.InView = null;
        Unsettled.Add(entity);
    }

    private static void Poll()
    {
        uint[] entities;
        lock (Gate)
        {
            if (Unsettled.Count == 0 && _tidyAt is null) return;
            if (Unsettled.Count <= PollAtOnce) entities = [.. Unsettled];
            else
            {
                // creatures out of view stay open for long: every one gets its turn
                if (_pollAt >= Unsettled.Count) _pollAt = 0;
                entities = [.. Unsettled.Skip(_pollAt).Take(PollAtOnce)];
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

    private static void PollOne(uint entity)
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
            _host.Log(LogLevel.Info, $"creature model: {entity} keeps its own look: {ReasonText(state.Reason)}" +
                                     (_host.NativeWhy(entity) is { } more ? $" ({more})" : ""));
        }
        // Own although another model is chosen: the row isn't in this game's table.
        var missing = state.State == CreatureModelState.Own && wanted is { } chosen && chosen != state.Own;
        if (state.State != CreatureModelState.Loading && !missing) watch.InView = null;
        else if (!watch.ToldWaiting) TellWaiting(entity, watch, missing ? "this game's table has no row for it" : null);
        // No body of this creature was drawn with a row yet. Without a row in this game, Own is read from its template.
        if (state.Revision == 0 && (wanted is not null || state.State != CreatureModelState.Own)) return;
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
            _host.Raise(new CreatureModelChangedEvent(new EntityId(entity), GameModelRef.Model(was), GameModelRef.Model(state.Drawn)));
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
            var how = Interlocked.Increment(ref _drawnTold) <= DrawnInFull ? _host.NativeWhy(entity) : null;
            _host.Log(LogLevel.Info, $"creature model: {entity} drawn {_host.NowMs - watch.Since} ms after it was set, " +
                                     $"with model {state.Drawn}" + (how is null ? "" : $" ({how})"));
        }
        lock (Gate)
        {
            Unsettled.Remove(entity);
            if (RowLocked(entity) is null && state.State == CreatureModelState.Own) Watches.Remove(entity);
        }
    }

    // A creature in view for 5 s that still looks as before: one line with what met it and what stopped the change.
    private static void TellWaiting(uint entity, Watch watch, string? otherwise)
    {
        if (!_host.InClientWorld(new EntityId(entity))) { watch.InView = null; return; }
        watch.InView ??= _host.NowMs;
        if (_host.NowMs - watch.InView < WaitingLogMs) return;
        watch.ToldWaiting = true;
        _host.Log(LogLevel.Info, $"creature model: {entity} has been here for 5 s and its look hasn't changed: " +
                                 (_host.NativeWhy(entity) ?? otherwise ?? "Kiln can't say why in this game"));
    }

    private static CreatureModelRow? RowLocked(uint entity) =>
        (_host.IsServer ? Rows : Received).TryGetValue(entity, out var r) ? r : null;

    private static void AdoptSessionLocked()
    {
        if (_clientSession == 0) _clientSession = _host.ClientWorldSession;
    }

    // ---- what a mod reads ----

    internal static bool TryGet(EntityId creature, out CreatureModelInfo info)
    {
        info = default;
        if (creature.IsNone || !_host.Available || _host.Template(creature) is not { } template) return false;
        CreatureModelRow? row;
        lock (Gate) row = RowLocked(creature.Value);
        if (row is { } stale && stale.Template != template) row = null;  // the id names another creature now
        if (_host.NativeState(creature.Value, out var native) != Ok) return false;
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
        info = new CreatureModelInfo(creature, template, Name(template), GameModelRef.Model(drawn),
            GameModelRef.Model(native.Own), chosen is { } c ? GameModelRef.Model(c) : GameModelRef.None, state, reason,
            row?.Variant);
        return true;
    }

    internal static string ReasonText(uint reason) => reason switch
    {
        UnknownModel => "no such model in this game",
        Skeleton => "another skeleton than the creature's own model",
        3 => "the model was not loaded after 10 seconds",
        4 => "the game could not load the model",
        5 => "the game kept the old body",
        NoOwnModel => "this game can't name the creature's own model",
        _ => "",
    };

    private static string Name(Guid template) => TemplateNames?.Invoke(template) ?? "";

    private static bool Bad(string what)
    {
        if (Interlocked.Increment(ref _badFrames) <= 8) _host.Log(LogLevel.Warn, $"kiln:models dropped {what}");
        return false;
    }

    // ---- the live host ----

    /// <summary>Opens kiln:models (once per service generation) and follows the ticks and the connection.</summary>
    internal static void EnsureStarted()
    {
        if (!ReferenceEquals(_host, LiveHost.Instance)) return;
        var gen = ServiceTick.Generation;
        lock (Gate)
        {
            if (_started && _startGeneration == gen) return;
            _started = true;
            _startGeneration = gen;
            _serverTick?.Dispose();
            _serverTick = ServiceTick.Add("kiln creature models", static (in TickInfo _) =>
            {
                ServerTick();  // also after hosting ended: a joined client's server session is 0, which drops the host's rows
                if (_host.IsServer && _host.IsClient) ClientTick();
            });
        }
        try
        {
            if (Network.Available && _channel is null)
            {
                var ch = Network.Channel(CreatureModelWire.Channel, CreatureModelWire.ChannelVersion, required: false,
                    maxMessageBytes: CreatureModelWire.MaxMessageBytes);
                ch.OnRaw(static (ctx, id, body) => OnFrame(ctx.Direction != NetDirection.ToServer && ctx.Sender.IsServer, id, body));
                ch.Ready += static peer =>
                {
                    if (!_host.IsServer || peer.IsServer) return;
                    if (VisualsRuntime.IsLocalHostPeer(peer, Client.Available && Client.IsHosting, LiveHost.LocalPlayer)) return;
                    SendSnapshot(peer);
                };
                lock (Gate) _channel = ch;
            }
            if (Client.Available && Client.IsClient && !_clientHooked)
            {
                _clientHooked = true;  // once per process (as kiln:bodies' client tick)
                Client.Tick += static (in TickInfo _) =>
                {
                    if (!_host.IsServer) ClientTick();  // a host's is the service tick's
                };
                if (Network.Available) Network.Disconnected += static _ => Disconnected();
            }
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            _host.Log(LogLevel.Warn, $"kiln:models is unavailable ({e.Message}): joined players see the creatures' own models");
        }
    }

    internal sealed unsafe class LiveHost : ICreatureModelHost
    {
        public static readonly LiveHost Instance = new();
        private ulong _owner;

        private ulong Owner => _owner != 0 ? _owner : _owner = Backend.Current.OwnerCreate("kiln.visuals.models");

        internal static EntityId LocalPlayer => Client.Available && Client.HasLocalPlayer ? Client.LocalPlayer : EntityId.None;

        public bool Available
        {
            get
            {
                VisualsCaps.Rows.Ensure();
                return VisualsNative.TCreatures != null && Capabilities.Is(CreatureModels.Capability);
            }
        }

        public bool IsServer => !Client.Available || !Client.IsClient || Client.IsHosting;
        public bool IsClient => Client.Available && Client.IsClient;
        public uint ClientWorldSession => Client.Available && Client.InGame ? Client.ClientWorldSession : 0u;
        public uint ServerWorldSession => !Client.Available ? 1u : Client.IsClient && !Client.IsHosting ? 0u : Client.ServerWorldSession;
        public int MaxMessageBytes => _channel is { } ch
            ? Math.Min(ch.MaxMessageBytes, CreatureModelWire.MaxMessageBytes) : CreatureModelWire.MaxMessageBytes;
        public long NowMs => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;

        public void Broadcast(ushort message, byte[] body)
        {
            if (_channel is not { } ch || !Network.Available) return;
            var hosting = Client.Available && Client.IsHosting;
            var local = hosting ? LocalPlayer : EntityId.None;
            foreach (var p in Network.Peers)
            {
                if (p.State != NetPeerState.Ready || p.IsServer || !p.HasChannel(CreatureModelWire.Channel)) continue;
                if (VisualsRuntime.IsLocalHostPeer(p, hosting, local)) continue;
                ch.SendRaw(p, message, body);
            }
        }

        public void Send(object peer, ushort message, byte[] body)
        {
            if (_channel is { } ch && peer is NetPeer p) ch.SendRaw(p, message, body);
        }

        public int NativeModels(IReadOnlyList<CreatureModelRow> rows, uint flags)
        {
            var t = VisualsNative.TCreatures;
            if (t == null) return VisualsNative.ErrUnavailable;
            var native = new VisualsNative.CreatureModelRowData[rows.Count];
            for (var i = 0; i < rows.Count; i++)
                native[i] = new VisualsNative.CreatureModelRowData
                {
                    Entity = rows[i].Entity,
                    Template = VisualsNative.GuidBytes.Of(rows[i].Template),
                    Model = VisualsNative.GuidBytes.Of(rows[i].Model),
                };
            fixed (VisualsNative.CreatureModelRowData* p = native)
                return t->CreatureModels(Owner, p, (uint)native.Length, (uint)sizeof(VisualsNative.CreatureModelRowData), flags);
        }

        public int NativeState(uint entity, out CreatureModelDrawn state)
        {
            state = default;
            var t = VisualsNative.TCreatures;
            if (t == null) return VisualsNative.ErrUnavailable;
            var data = new VisualsNative.CreatureModelStateData { Size = (uint)sizeof(VisualsNative.CreatureModelStateData) };
            var rc = t->CreatureModelState(entity, &data);
            if (rc == Ok)
                state = new CreatureModelDrawn((CreatureModelState)data.State, data.Reason, data.Revision, data.OwnModel.ToGuid(),
                    data.DrawnModel.ToGuid());
            return rc;
        }

        public Guid? ModelOf(GameModelRef model)
        {
            var t = VisualsNative.TCreatures;
            if (t == null) return null;
            NativeStr key = default;
            byte* bytes = stackalloc byte[GameModelRef.MaxPropKeyBytes];
            if (model.PropKey is { } name)
                key = new NativeStr
                {
                    Ptr = bytes,
                    Len = (nuint)System.Text.Encoding.UTF8.GetBytes(name, new Span<byte>(bytes, GameModelRef.MaxPropKeyBytes)),
                };
            VisualsNative.GuidBytes guid = default;
            return t->ModelGuid(model.Kind == GameModelRefKind.Item ? model.ItemId.Value : 0u, key, (byte*)&guid) == Ok
                ? guid.ToGuid()
                : null;
        }

        public Guid? Template(EntityId entity) => Template(entity, IsServer ? WorldKind.Server : WorldKind.Client);

        public ulong Serial(EntityId entity)
        {
            try
            {
                return EntityRef.Of(entity) is { IsNone: false } r ? r.Serial : 0;
            }
            catch (Exception e) when (e is InvalidOperationException or KilnUnavailableException)
            {
                return 0;  // off the tick, or no entity source: the template alone counts
            }
        }

        public bool InClientWorld(EntityId entity) => Template(entity, WorldKind.Client) is not null;

        private Guid? Template(EntityId entity, WorldKind world)
        {
            var open = WorldConcurrent.OpenForService(Owner, entity, world);
            if (!open.IsOk) return null;
            var template = WorldConcurrent.TemplateForService(Owner, open.Value);
            return template.IsOk ? template.Value : null;
        }

        public string? NativeWhy(uint entity) => CreatureModelNative.Why(entity);

        public void Raise(CreatureModelChangedEvent ev) => Events.Post(ev);

        public void Log(LogLevel level, string text) => Backend.Current.Log(0, level, text);
    }
}
