// SPDX-License-Identifier: MIT
// Server -> client config sync (Forge: server configs synced at login): the [Synced] entries of a server's server and
// common configs reach Kiln clients when they join and whenever they change; on the client they replace the mods'
// local values while connected (read-only there) and the local values come back on leave. Channel "kiln:config" v1
// (Kiln's own, not required: older Kiln clients join without it). Usage and protocol: docs/kiln/sync.md.
// Locked settings (0.2.0-dev.32.37): the server's kiln/config/locked-settings.json locks any entry of any config
// (Kiln.Api ConfigLocks); message LOCKS carries the values of every locked entry, in parts under the channel's message
// limit, and a client that got one uses it instead of STATE. docs/kiln/server-locked-settings.md.
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Kiln;

/// <summary><c>kiln/config/sync.json</c>: what Kiln's server-to-client sync (content and configs) does.</summary>
public sealed class SyncSettings
{
    /// <summary>Server: whether to send this server's content changes (items and recipes) to Kiln clients. Default true.</summary>
    [Comment("Server: send this server's content changes (items and recipes: data packs and mods' code changes) to Kiln\n" +
             "clients when they join and whenever they change.")]
    public bool SendContent { get; set; } = true;

    /// <summary>Server: whether to send the <c>[Synced]</c> entries of server and common configs to Kiln clients. Default true.</summary>
    [Comment("Server: send the [Synced] entries of server and common configs to Kiln clients.")]
    public bool SendConfigs { get; set; } = true;

    /// <summary>Client: whether to apply a server's content changes while connected. They come off again on leave. Default true.</summary>
    [Comment("Client: apply a server's content changes while connected (taken off again on leave).")]
    public bool AcceptContent { get; set; } = true;

    /// <summary>Client: whether to use a server's <c>[Synced]</c> config values and its locked settings
    /// (docs/kiln/server-locked-settings.md) while connected. The local values come back on leave. Default true.</summary>
    [EarlierComment("Client: use a server's [Synced] config values while connected (local values come back on leave).")]
    [Comment("Client: use a server's [Synced] config values and its locked settings while connected (local values come\n" +
             "back on leave).")]
    public bool AcceptConfigs { get; set; } = true;

    /// <summary>Client: whether to also put back, while connected, what this game changed on its own (local mods and data
    /// packs) where the server has the game's original value, so the registries match the server's exactly. Default true.</summary>
    [Comment("Client: while connected, also put back what this game changed on its own (local mods and data packs) where\n" +
             "the server has the game's original value, so the registries match the server's exactly.")]
    public bool MatchServer { get; set; } = true;

    /// <summary>The largest content document a server sends or a client accepts, in KiB of uncompressed JSON. Range 16 to
    /// 65536; default 8192.</summary>
    [Comment("Largest content document (uncompressed JSON, KiB) a server sends or a client accepts.")]
    [Range(16, 65536)]
    public int MaxContentKiB { get; set; } = 8192;

    private static ModConfig<SyncSettings>? _file;
    private static readonly SyncSettings Defaults = new();

    /// <summary>The settings in use (registered as Kiln's config "sync" at the first use on the tick thread; defaults
    /// before that).</summary>
    public static SyncSettings Current
    {
        get
        {
            if (_file is { } f) return f.Value;
            if (!Game.IsTickThread) return Defaults;
            try
            {
                var prev = ModContext.CurrentMod;
                ModContext.CurrentMod = null;  // Kiln's own config, not the calling mod's
                try
                {
                    using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
                    _file = Config.Find("sync") as ModConfig<SyncSettings> ?? Config.Register<SyncSettings>(ConfigKind.Common, "sync");
                }
                finally { ModContext.CurrentMod = prev; }
                return _file.Value;
            }
            catch (Exception e)
            {
                Backend.Current.Log(0, LogLevel.Warn, $"sync: kiln/config/sync.json unavailable ({e.Message}); using defaults");
                _file = null;
                return Defaults;
            }
        }
    }
}

/// <summary>
/// Client: a Kiln server's [Synced] config values were applied to <see cref="Config"/>, or (<see cref="Restored"/>)
/// this game's own values came back after leaving. Fires on the tick thread (the client's main thread in a joined
/// game) after the values are in place, right after the file's <see cref="ConfigChangedEvent"/> (source
/// <see cref="ConfigChangeSource.Server"/>). Not cancelable; nothing to change.
/// </summary>
public sealed class ConfigSyncedEvent : KilnEvent
{
    internal ConfigSyncedEvent(ConfigFile config, IReadOnlyList<string> changed, IReadOnlyList<string> errors, bool restored)
    {
        Config = config;
        Changed = changed;
        Errors = errors;
        Restored = restored;
    }

    /// <summary>The config file whose values were applied or restored.</summary>
    public ConfigFile Config { get; }
    /// <summary>The id of the mod that owns <see cref="Config"/>.</summary>
    public string ModId => Config.ModId;

    /// <summary>Key paths whose running value changed.</summary>
    public IReadOnlyList<string> Changed { get; }

    /// <summary>Server values this game's schema refused (another mod version): those entries keep the local value.</summary>
    public IReadOnlyList<string> Errors { get; }

    /// <summary>True when the local values came back (left the server, or the server stopped syncing this config).</summary>
    public bool Restored { get; }
}

/// <summary>Kiln's config sync (see <see cref="SyncedAttribute"/>). Runs by itself; mods read
/// <see cref="ConfigFile.ServerValues"/> or subscribe to <see cref="ConfigSyncedEvent"/>.</summary>
public static class ConfigSync
{
    /// <summary>The name of Kiln's own config sync channel (<c>kiln:config</c>).</summary>
    public const string ChannelName = "kiln:config";
    /// <summary>The version of the config sync channel.</summary>
    public const string ChannelVersion = "1";
    internal const ushort Format = 1;
    private const ushort MsgState = 0, MsgAck = 1, MsgLocks = 2;
    internal const int MaxConfigs = 512;
    /// <summary>What a LOCKS part keeps free of the channel's message limit (header, framing).</summary>
    internal const int PartMargin = 1024;
    /// <summary>The most parts one lock state has (a server leaves out what does not fit; a client refuses more).</summary>
    internal const int MaxParts = 64;
    /// <summary>The most characters of values one lock state holds, all parts together (16 Mi: 64 parts of the default
    /// 256 KiB message limit). A server leaves out what does not fit; a client refuses more and keeps the player's values.</summary>
    internal const long MaxStateChars = 16L << 20;

    internal sealed record Item(string Id, string ModId, ConfigKind Kind, string Values);

    internal sealed record State(ushort Format, uint StateId, IReadOnlyList<Item> Items)
    {
        public void Encode(NetWriter w)
        {
            w.UInt16(Format).UInt32(StateId).VarUInt((ulong)Items.Count);
            foreach (var i in Items) w.String(i.Id).String(i.ModId).Byte((byte)i.Kind).String(i.Values);
        }

        public static State Decode(ref NetReader r)
        {
            var format = r.UInt16();
            var id = r.UInt32();
            var n = (int)Math.Min(r.VarUInt(), MaxConfigs);
            var items = new List<Item>(n);
            for (var k = 0; k < n; k++) items.Add(new Item(r.String(256), r.String(256), (ConfigKind)r.Byte(), r.String(1 << 20)));
            return new State(format, id, items);
        }
    }

    /// <summary>One part of the server's locked settings: the values of every locked entry of <see cref="Items"/>'s configs.
    /// <c>Parts == 0</c>: the server locks nothing beyond [Synced] (use STATE). A state is <see cref="Parts"/> messages
    /// with the same <see cref="StateId"/>.</summary>
    internal sealed record Locks(ushort Format, uint StateId, ushort Part, ushort Parts, IReadOnlyList<Item> Items)
    {
        public void Encode(NetWriter w)
        {
            w.UInt16(Format).UInt32(StateId).UInt16(Part).UInt16(Parts).VarUInt((ulong)Items.Count);
            foreach (var i in Items) w.String(i.Id).String(i.ModId).Byte((byte)i.Kind).String(i.Values);
        }

        public static Locks Decode(ref NetReader r)
        {
            var format = r.UInt16();
            var id = r.UInt32();
            var part = r.UInt16();
            var parts = r.UInt16();
            var n = (int)Math.Min(r.VarUInt(), MaxConfigs);
            var items = new List<Item>(n);
            for (var k = 0; k < n; k++) items.Add(new Item(r.String(256), r.String(256), (ConfigKind)r.Byte(), r.String(1 << 20)));
            return new Locks(format, id, part, parts, items);
        }

        /// <summary>The bytes <paramref name="i"/> takes in a part.</summary>
        public static int Size(Item i) =>
            StrSize(i.Id) + StrSize(i.ModId) + 1 + StrSize(i.Values);

        private static int StrSize(string s)
        {
            var n = System.Text.Encoding.UTF8.GetByteCount(s);
            var v = 1;
            for (var x = (ulong)n; x >= 0x80; x >>= 7) v++;
            return n + v;
        }
    }

    /// <summary>The parts of a lock state: each under <paramref name="budget"/> bytes and <see cref="MaxConfigs"/> configs,
    /// in the items' order, at most <see cref="MaxParts"/> parts and <see cref="MaxStateChars"/> characters of values in all
    /// (what a client takes). A config that alone is over the budget (or over the 1 MiB a client reads of one config), or
    /// that no longer fits in the state, is left out and named in <paramref name="skipped"/>. No items: one empty part (a
    /// state with nothing locked).</summary>
    internal static List<Locks> Split(uint stateId, IReadOnlyList<Item> items, int budget, out List<string> skipped)
    {
        const int header = 2 + 4 + 2 + 2 + 3;
        skipped = [];
        var groups = new List<List<Item>> { new() };
        var size = header;
        long chars = 0;
        foreach (var i in items)
        {
            var n = Locks.Size(i);
            if (n + header > budget || System.Text.Encoding.UTF8.GetByteCount(i.Values) > 1 << 20 ||
                System.Text.Encoding.UTF8.GetByteCount(i.Id) > 256 || System.Text.Encoding.UTF8.GetByteCount(i.ModId) > 256 ||
                chars + i.Values.Length > MaxStateChars)
            {
                skipped.Add(i.Id);
                continue;
            }
            var cur = groups[^1];
            if (cur.Count > 0 && (size + n > budget || cur.Count >= MaxConfigs))
            {
                if (groups.Count >= MaxParts)
                {
                    skipped.Add(i.Id);
                    continue;
                }
                groups.Add(cur = new List<Item>());
                size = header;
            }
            cur.Add(i);
            size += n;
            chars += i.Values.Length;
        }
        var parts = (ushort)groups.Count;
        return [.. groups.Select((g, k) => new Locks(Format, stateId, (ushort)k, parts, g))];
    }

    internal sealed record Ack(uint StateId, int Applied, int Errors, string Detail)
    {
        public void Encode(NetWriter w) => w.UInt32(StateId).VarUInt((ulong)Applied).VarUInt((ulong)Errors).String(Wire.Cut(Detail, 4096));
        public static Ack Decode(ref NetReader r) => new(r.UInt32(), (int)Math.Min(r.VarUInt(), int.MaxValue), (int)Math.Min(r.VarUInt(), int.MaxValue), r.String(4096));
    }

    private static readonly object Lock = new();
    private static NetChannel? _channel;
    private static int _started;

    // server role (tick thread)
    private static State? _state;
    private static List<Locks>? _locks;   // null: nothing locked beyond [Synced] (lock state id 0)
    private static uint _locksId;
    private static int _offlineSeen = -1;
    private static volatile bool _dirty = true;
    private static readonly Dictionary<uint, uint> Sent = new();
    private static readonly Dictionary<uint, uint> SentLocks = new();

    // client role (main thread; received state under Lock)
    private static State? _received;
    private static Dictionary<string, JsonElement> _receivedValues = new(StringComparer.OrdinalIgnoreCase);
    // the server's locked settings: null until a LOCKS state with parts arrived (then it replaces STATE's values)
    private static Dictionary<string, JsonElement>? _lockedValues;
    private static uint _lockedId;
    private static readonly Dictionary<ushort, Locks> LockParts = new();
    private static bool _refusedWarned;  // one warning per session for a server's lock state that does not fit
    private static readonly ConditionalWeakTable<ConfigFile, StrongBox<uint>> AppliedTo = new();
    private static volatile bool _clientDirty, _leavePending;

    /// <summary>Client: the server's config state is in use (configs with server values right now).</summary>
    public static int ServerConfigs => Config.All.Count(f => f.ServerValues.Count > 0);

    /// <summary>Client: the last state the server sent (id, configs), or null.</summary>
    public static (uint StateId, int Configs)? LastReceived => _received is { } s ? (s.StateId, s.Items.Count) : null;

    /// <summary>Server: configs with [Synced] entries being sent, and the state id.</summary>
    public static (uint StateId, int Configs)? Serving => _state is { } s ? (s.StateId, s.Items.Count) : null;

    /// <summary>Client: the server's locked settings are in use (the lock state id and its configs), or null. Mod API 0.2.56.</summary>
    public static (uint StateId, int Configs)? LockedReceived
    {
        get
        {
            lock (Lock) return _lockedValues is { } v ? (_lockedId, v.Count) : null;
        }
    }

    /// <summary>Started with Kiln.Network (service autostart). Idempotent.</summary>
    internal static void Start()
    {
        if (Interlocked.CompareExchange(ref _started, 1, 0) != 0) return;
        using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a (gone) mod's late call
        try
        {
            var prev = ModContext.CurrentMod;
            ModContext.CurrentMod = null;
            try
            {
                _channel = Network.Channel(ChannelName, ChannelVersion, required: false)
                    .Register<State>(MsgState, static (m, w) => m.Encode(w), static (ref NetReader r) => State.Decode(ref r), OnState, NetDirection.ToClient)
                    .Register<Ack>(MsgAck, static (m, w) => m.Encode(w), static (ref NetReader r) => Ack.Decode(ref r), OnAck, NetDirection.ToServer)
                    .Register<Locks>(MsgLocks, static (m, w) => m.Encode(w), static (ref NetReader r) => Locks.Decode(ref r), OnLocks, NetDirection.ToClient);
                Network.Disconnected += OnLeave;
                Network.ServerReady += _ => OnLeave(null);  // a new server: forget the last one's values
            }
            finally
            {
                ModContext.CurrentMod = prev;
            }
            Config.AnyChanged += _ => _dirty = true;  // client configs too: a server may lock them (a host's own)
            Config.RegistryChanged += () => _dirty = true;
            Config.ServerValuesFor = ValuesFor;
            ServiceTick.Add("kiln config sync", Tick);
        }
        catch (Exception e)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"sync: config sync unavailable: {e.Message}");
        }
    }

    private static void Log(LogLevel level, string text) => Backend.Current.Log(0, level, "sync: " + text);

    private static bool _lockFileWritten;

    private static void Tick(in TickInfo tick)
    {
        if (!_lockFileWritten)
        {
            _lockFileWritten = true;
            // a dedicated server writes kiln/config/locked-settings.json (and its snapshot, for the launcher) at its start, so
            // the owner finds it before anyone joins; elsewhere it is registered at the first need
            if (Kiln.Client.IsDedicatedServer) _ = ConfigLocks.File;
        }
        if (_leavePending) Leave();
        if (_clientDirty) ApplyClient();
        if (tick.Step % 250 == 0) _dirty = true;  // values changed in code without Save() still go out (~10 s)
        if (tick.Step % 25 == 0 || _dirty) ServerTick();
    }

    // ------------------------------------------------------------------------------------------------- server ----

    private static void ServerTick()
    {
        var peers = Network.Peers;
        if (_channel is null || !peers.Any(p => !p.IsServer))  // no clients (a joined client has only its server link)
        {
            lock (Sent)
            {
                Sent.Clear();
                SentLocks.Clear();
            }
            return;
        }
        if (!SyncSettings.Current.SendConfigs) return;
        var rules = ConfigLocks.Rules;
        if (!rules.IsEmpty)
        {
            ConfigLocks.Look();  // the snapshot-only configs (client configs on a dedicated server), read off the tick
            if (ConfigLocks.OfflineVersion != _offlineSeen) _dirty = true;
        }
        if (_dirty || _state is null)
        {
            _dirty = false;
            _offlineSeen = ConfigLocks.OfflineVersion;
            BuildStates(rules);
        }
        var st = _state;
        if (st is null) return;
        var locks = _locks;
        var locksId = _locksId;
        var host = Kiln.Client.IsClient && Kiln.Client.IsHosting ? Kiln.Client.LocalPlayer : EntityId.None;
        lock (Sent)
        {
            foreach (var p in peers)
            {
                // a client's link to its server: STATE and LOCKS only go to clients (the server ignored them anyway)
                if (p.IsServer || p.State != NetPeerState.Ready || !p.HasChannel(ChannelName)) continue;
                var stateSent = Sent.TryGetValue(p.Id, out var have) && have == st.StateId;
                // a peer that never got a lock state needs none while nothing is locked
                var locksSent = SentLocks.TryGetValue(p.Id, out var haveLocks) ? haveLocks == locksId : locksId == 0;
                if (stateSent && locksSent) continue;
                if (!host.IsNone && p.Player == host)
                {
                    Sent[p.Id] = st.StateId;  // the host's own client: same process, same configs
                    SentLocks[p.Id] = locksId;
                    continue;
                }
                // the locked settings first: a client that has them takes no [Synced] values from STATE
                if (!locksSent && SendLocks(p, locks))
                {
                    SentLocks[p.Id] = locksId;
                    Log(LogLevel.Info, locks is null
                        ? $"locked settings: none now, sent to {p.Name}"
                        : $"locked settings {locksId:x8} ({locks.Sum(l => l.Items.Count)} config(s) in {locks.Count} part(s)) sent to {p.Name}");
                }
                if (!stateSent && SendSafe(p, st))
                {
                    Sent[p.Id] = st.StateId;
                    Log(LogLevel.Info, $"config state {st.StateId:x8} ({st.Items.Count} config(s)) sent to {p.Name}");
                }
            }
            foreach (var gone in Sent.Keys.Where(k => !peers.Any(p => p.Id == k)).ToList()) Sent.Remove(gone);
            foreach (var gone in SentLocks.Keys.Where(k => !peers.Any(p => p.Id == k)).ToList()) SentLocks.Remove(gone);
        }
    }

    /// <summary>STATE (the [Synced] entries the rules keep locked) and LOCKS (every locked entry) from the configs now.</summary>
    private static void BuildStates(LockRules rules)
    {
        var items = new List<Item>();
        foreach (var f in Config.All)
        {
            if (f.Kind == ConfigKind.Client || ConfigLocks.IsNever(f.Id) || !f.Entries.Any(e => e.Synced)) continue;
            var n = 0;
            var values = rules.IsEmpty
                ? f.SyncedValuesJson()
                : f.ValuesJson((path, synced) =>
                {
                    var keep = synced && ConfigLocks.Decide(rules, f.ModId, f.Id, path, true).Locked;
                    if (keep) n++;
                    return keep;
                });
            if (rules.IsEmpty || n > 0) items.Add(new Item(f.Id, f.ModId, f.Kind, values));
        }
        var id = Hash(items);
        if (_state is null || _state.StateId != id)
        {
            _state = new State(Format, id, items);
            if (items.Count > 0)
                Log(LogLevel.Info, $"config state {id:x8}: {items.Count} config(s) with [Synced] entries ({string.Join(", ", items.Select(i => i.Id))})");
        }
        if (rules.IsEmpty)
        {
            _locks = null;
            _locksId = 0;
            ConfigLocks.Serving = null;
            return;
        }
        var locked = ConfigLocks.Build(rules, Config.All, ConfigLocks.Offline)
            .Select(l => new Item(l.Id, l.ModId, l.Kind, l.Values)).ToList();
        var lid = Hash(locked) ^ 0x9e3779b9u;
        if (lid == 0) lid = 1;
        if (_locks is not null && _locksId == lid) return;
        var budget = Math.Max(4096, (_channel?.MaxMessageBytes ?? 256 * 1024) - PartMargin);
        _locks = Split(lid, locked, budget, out var skipped);
        _locksId = lid;
        ConfigLocks.Serving = (lid, locked.Count - skipped.Count, skipped);
        Log(skipped.Count > 0 ? LogLevel.Warn : LogLevel.Info,
            $"locked settings {lid:x8}: {locked.Count - skipped.Count} config(s) in {_locks.Count} part(s)" +
            (locked.Count > 0 ? $" ({string.Join(", ", locked.Select(i => i.Id).Except(skipped))})" : "") +
            (skipped.Count > 0 ? $"; not sent, over kiln:config's message limit ({budget} bytes; maxMessageBytes in kiln/config/network.json): {string.Join(", ", skipped)}" : ""));
    }

    private static bool SendLocks(NetPeer p, List<Locks>? locks)
    {
        if (locks is null) return SendSafe(p, new Locks(Format, 0, 0, 0, []));
        foreach (var part in locks)
            if (!SendSafe(p, part)) return false;
        return true;
    }

    private static bool SendSafe<T>(NetPeer p, T message) where T : notnull
    {
        try
        {
            return _channel!.SendTo(p, message);
        }
        catch (ArgumentException e)
        {
            Log(LogLevel.Warn, $"config sync: cannot send to {p.Name}: {e.Message}");
            return false;
        }
    }

    private static void OnAck(Ack a, NetContext ctx) =>
        Log(a.Errors > 0 ? LogLevel.Warn : LogLevel.Info,
            $"{ctx.Sender.Name}: config state {a.StateId:x8}: {a.Applied} value(s) applied, {a.Errors} refused{(a.Detail.Length > 0 ? ": " + a.Detail : "")}");

    private static uint Hash(IEnumerable<Item> items)
    {
        var h = 2166136261u;
        foreach (var i in items)
            foreach (var c in i.Id + "\u0001" + i.Kind + "\u0001" + i.Values + "\u0002")
                h = (h ^ c) * 16777619u;
        return h == 0 ? 1 : h;
    }

    // ------------------------------------------------------------------------------------------------- client ----

    private static void OnState(State s, NetContext ctx)
    {
        if (s.Format != Format)
        {
            Log(LogLevel.Warn, $"config state format {s.Format} from the server is not supported ({Format}); ignored");
            return;
        }
        if (Kiln.Client.IsClient && Kiln.Client.IsHosting) return;  // the host's own client: nothing to take
        var values = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var i in s.Items)
        {
            if (i.Kind == ConfigKind.Client) continue;
            try
            {
                using var doc = JsonDocument.Parse(i.Values);
                values[i.Id] = doc.RootElement.Clone();
            }
            catch (JsonException e)
            {
                Log(LogLevel.Warn, $"config {i.Id} from the server is not JSON: {e.Message}");
            }
        }
        lock (Lock)
        {
            _received = s;
            _receivedValues = values;
        }
        Log(LogLevel.Info, $"config state {s.StateId:x8} from the server: {values.Count} config(s) ({string.Join(", ", values.Keys)})");
        _clientDirty = true;
        if (Game.IsTickThread) ApplyClient();
    }

    private static void OnLocks(Locks m, NetContext ctx)
    {
        if (m.Format != Format)
        {
            Log(LogLevel.Warn, $"locked settings format {m.Format} from the server are not supported ({Format}); ignored");
            return;
        }
        if (Kiln.Client.IsClient && Kiln.Client.IsHosting) return;  // the host's own client: its configs are the server's
        Dictionary<string, JsonElement>? done = null;
        lock (Lock)
        {
            if (m.Parts == 0)
            {
                LockParts.Clear();
                if (_lockedValues is null) return;
                _lockedValues = null;  // nothing locked any more: STATE's [Synced] values again
                _lockedId = 0;
            }
            else
            {
                done = Assemble(LockParts, m, out var refused);
                if (refused is not null)
                {
                    if (!_refusedWarned)
                    {
                        _refusedWarned = true;
                        Log(LogLevel.Warn, $"locked settings from the server refused: {refused} (the parts received are dropped; the last whole state, if any, stays)");
                    }
                    return;
                }
                if (done is null) return;  // more parts to come
                _lockedValues = done;
                _lockedId = m.StateId;
            }
        }
        Log(LogLevel.Info, done is null
            ? "locked settings: the server locks nothing now"
            : $"locked settings {m.StateId:x8} from the server: {done.Count} config(s) ({string.Join(", ", done.Keys)})");
        _clientDirty = true;
        if (Game.IsTickThread) ApplyClient();
    }

    /// <summary>Client: takes one LOCKS part into <paramref name="parts"/> (the parts of the state being received) and answers
    /// the whole state once its last part is in (null while parts are missing). A part that does not fit (its number not
    /// below its count, more than <see cref="MaxParts"/> parts, or the parts together over <see cref="MaxStateChars"/>
    /// characters of values) clears what was received and is named in <paramref name="refused"/>: a server, however broken
    /// or hostile, holds at most one state's worth of memory on a client. A part of another state (or the same state id
    /// with another count) starts over. A config whose values are not JSON is left out (logged).</summary>
    internal static Dictionary<string, JsonElement>? Assemble(Dictionary<ushort, Locks> parts, Locks m, out string? refused)
    {
        refused = null;
        if (m.Parts > MaxParts || m.Part >= m.Parts)
        {
            parts.Clear();
            refused = $"part {m.Part} of {m.Parts} (at most {MaxParts} parts)";
            return null;
        }
        if (parts.Count > 0 && parts.Values.First() is { } first && (first.StateId != m.StateId || first.Parts != m.Parts)) parts.Clear();
        parts[m.Part] = m;
        long chars = 0;
        foreach (var p in parts.Values)
            foreach (var i in p.Items)
                chars += i.Values.Length;
        if (chars > MaxStateChars)
        {
            parts.Clear();
            refused = $"over {MaxStateChars} characters of values";
            return null;
        }
        if (parts.Count < m.Parts) return null;
        var done = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in parts.Values.OrderBy(x => x.Part))
            foreach (var i in part.Items)
            {
                if (ConfigLocks.IsNever(i.Id)) continue;  // Kiln's sync switches and the lock file are never the server's
                try
                {
                    using var doc = JsonDocument.Parse(i.Values);
                    if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                    done[i.Id] = doc.RootElement.Clone();
                }
                catch (JsonException e)
                {
                    Log(LogLevel.Warn, $"locked settings: config {i.Id} from the server is not JSON: {e.Message}");
                }
            }
        parts.Clear();
        return done;
    }

    /// <summary>The server's values for <paramref name="file"/> now: its locked settings when the server sent them (all
    /// entries, any kind), else STATE's [Synced] values (server and common configs). Under <see cref="Lock"/>.</summary>
    private static (JsonElement Values, bool All, uint StateId)? Current(ConfigFile file)
    {
        if (ConfigLocks.IsNever(file.Id)) return null;
        if (_lockedValues is { } locked)
            return locked.TryGetValue(file.Id, out var lv) ? (lv, true, _lockedId) : null;
        if (file.Kind == ConfigKind.Client || _received is not { } s || !_receivedValues.TryGetValue(file.Id, out var v)) return null;
        return (v, false, s.StateId);
    }

    private static (JsonElement Values, bool All)? ValuesFor(ConfigFile file)
    {
        if (!SyncSettings.Current.AcceptConfigs) return null;
        lock (Lock)
        {
            if (Current(file) is not { } c) return null;
            AppliedTo.AddOrUpdate(file, new StrongBox<uint>(Stamp(c.StateId, c.All)));
            return (c.Values, c.All);
        }
    }

    /// <summary>What a config was last given, so the same state is not applied twice: the state id, its high bit for LOCKS.</summary>
    private static uint Stamp(uint stateId, bool all) => all ? stateId | 0x80000000u : stateId & 0x7fffffffu;

    /// <summary>Applies the received state to every registered config (tick thread).</summary>
    private static void ApplyClient()
    {
        if (!Game.IsTickThread) return;
        _clientDirty = false;
        State? s;
        bool locks;
        lock (Lock)
        {
            s = _received;
            locks = _lockedValues is not null;
        }
        if (s is null && !locks)
        {
            Leave();  // the locked settings were withdrawn and no STATE came: every config back to its own values
            return;
        }
        if (!SyncSettings.Current.AcceptConfigs)
        {
            Log(LogLevel.Info, "the server's config values are not used (acceptConfigs is off in kiln/config/sync.json)");
            return;
        }
        int applied = 0, errors = 0;
        var detail = new List<string>();
        foreach (var f in Config.All)
        {
            (JsonElement Values, bool All, uint StateId)? cur;
            lock (Lock) cur = Current(f);
            if (cur is { } c)
            {
                var stamp = Stamp(c.StateId, c.All);
                if (AppliedTo.TryGetValue(f, out var box) && box.Value == stamp) continue;
                AppliedTo.AddOrUpdate(f, new StrongBox<uint>(stamp));
                var (changed, _, errs) = f.ApplyServerValues(c.Values, all: c.All);
                applied += f.ServerValues.Count;
                errors += errs.Count;
                detail.AddRange(errs.Select(e => $"{f.Id}.{e}"));
                Post(f, changed, errs, restored: false);
            }
            else if (f.HasServerValues)
            {
                AppliedTo.Remove(f);
                var changed = f.ClearServerValues();
                Post(f, changed, [], restored: true);
            }
        }
        if (applied > 0 || errors > 0)
        {
            uint ackId;
            lock (Lock) ackId = _lockedValues is not null ? _lockedId : s?.StateId ?? 0;
            _channel?.SendToServer(new Ack(ackId, applied, errors, string.Join("; ", detail.Take(8))));
        }
    }

    private static void OnLeave(NetPeer? _)
    {
        lock (Lock)
        {
            _received = null;
            _receivedValues = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            _lockedValues = null;
            _lockedId = 0;
            LockParts.Clear();
            _refusedWarned = false;
        }
        _clientDirty = false;
        if (Game.IsTickThread) Leave();
        else _leavePending = true;
    }

    private static void Leave()
    {
        _leavePending = false;
        foreach (var f in Config.All)
        {
            AppliedTo.Remove(f);
            if (!f.HasServerValues) continue;
            var changed = f.ClearServerValues();
            Post(f, changed, [], restored: true);
        }
    }

    /// <summary>
    /// A self-check of the client side on one config of this process (tick thread; a lab / diagnostic tool): takes
    /// the config's own synced values as server values (nothing may change), then a server value one step off its
    /// first synced number (it must run, be read-only and stay out of the file), then leaves (the local value must
    /// come back). Raises the config's change events (source Server) like a real sync.
    /// </summary>
    [TickThreadOnly]
    public static string CheckRoundTrip(ConfigFile file)
    {
        Game.AssertTickThread();
        var problems = new List<string>();
        if (file.HasServerValues) return "error: the config holds server values now";
        var fileBefore = File.Exists(file.FilePath) ? File.ReadAllText(file.FilePath) : "";
        var own = System.Text.Json.Nodes.JsonNode.Parse(file.SyncedValuesJson())!.AsObject();
        using (var d = JsonDocument.Parse(own.ToJsonString()))
        {
            var (c1, _, e1) = file.ApplyServerValues(d.RootElement);
            if (c1.Count > 0 || e1.Count > 0) problems.Add($"its own values changed {string.Join(", ", c1)} / refused {string.Join(", ", e1)}");
        }
        if (file.ServerValues.Count == 0) problems.Add("no entry holds the server's value");
        var number = file.Entries.FirstOrDefault(e => e.Synced && e.Type == "int" && e.Value is int);
        string detail = "";
        if (number is not null)
        {
            var v = (int)number.Value!;
            var want = number.Max is { } max && v + 1 > max ? v - 1 : v + 1;
            var node = own;
            var parts = number.Path.Split('.');
            foreach (var part in parts[..^1]) node = node[part]!.AsObject();
            node[parts[^1]] = want;
            using var d = JsonDocument.Parse(own.ToJsonString());
            var (c2, _, _) = file.ApplyServerValues(d.RootElement);
            if (!c2.Contains(number.Path) || file.Get(number.Path) is not int now || now != want)
                problems.Add($"{number.Path}: the server's {want} did not run ({file.Get(number.Path)})");
            if (!file.IsFromServer(number.Path)) problems.Add($"{number.Path} is not marked as the server's");
            if (file.TrySet(number.Path, v, out _)) problems.Add($"{number.Path} could be set locally while it holds the server's value");
            var entry = file.Entries.First(e => e.Path == number.Path);
            if (!entry.FromServer || entry.FileValue is not int fv || fv != v) problems.Add($"{number.Path}: entry FromServer {entry.FromServer}, file value {entry.FileValue}");
            if ((File.Exists(file.FilePath) ? File.ReadAllText(file.FilePath) : "") != fileBefore) problems.Add("the file changed");
            detail = $"{number.Path} {v} -> server {want} -> {v}";
        }
        var c3 = file.ClearServerValues();
        if (file.ServerValues.Count > 0) problems.Add("server values left after leaving");
        if (number is not null && (file.Get(number.Path) is not int back || back != (int)number.Value!)) problems.Add($"{number.Path} is {file.Get(number.Path)} after leaving");
        if (number is not null && !c3.Contains(number.Path)) problems.Add($"leaving did not report {number.Path}");
        var r = problems.Count == 0 ? $"ok: {file.Id}: {detail}" : $"error: {file.Id}: {string.Join("; ", problems)}";
        Log(problems.Count == 0 ? LogLevel.Info : LogLevel.Warn, "config round trip: " + r);
        return r;
    }

    private static void Post(ConfigFile f, IReadOnlyList<string> changed, IReadOnlyList<string> errors, bool restored)
    {
        if (Events.HasSubscribers<ConfigSyncedEvent>()) Events.Post(new ConfigSyncedEvent(f, changed, errors, restored));
    }
}
