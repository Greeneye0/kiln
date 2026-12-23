// SPDX-License-Identifier: MIT
// Client -> server: the settings a mod marks [Personal(ServerReads = true)], so the server can read what each player has
// (Kiln.Api ConfigFile.PlayerValue). Channel "kiln:personal" v1 (Kiln's own, not required: an older server has no such
// channel and gets nothing, an older client sends nothing and reads as the default). Only marked entries are sent, and
// only of mods the server has. docs/kiln/config.md "Settings the server reads for each player".
using System.Text.Json;

namespace Kiln;

internal static class PlayerSettingsSync
{
    internal const string ChannelName = "kiln:personal";
    internal const string ChannelVersion = "1";
    internal const ushort Format = 1;
    private const ushort MsgSettings = 0;
    internal const int MaxConfigs = 128;
    /// <summary>The most characters of values one player's game sends and the server keeps for it, all configs together
    /// (a few settings are a few hundred: what protects the server from a broken or hostile client).</summary>
    internal const int MaxChars = 128 * 1024;

    internal sealed record Item(string Id, string Values);

    /// <summary>Everything this game marks for the server: it replaces what the server had of this player.</summary>
    internal sealed record Settings(ushort Format, IReadOnlyList<Item> Items)
    {
        public void Encode(NetWriter w)
        {
            w.UInt16(Format).VarUInt((ulong)Items.Count);
            foreach (var i in Items) w.String(i.Id).String(i.Values);
        }

        public static Settings Decode(ref NetReader r)
        {
            var format = r.UInt16();
            var n = (int)Math.Min(r.VarUInt(), MaxConfigs);
            var items = new List<Item>(n);
            for (var k = 0; k < n; k++) items.Add(new Item(r.String(256), r.String(MaxChars)));
            return new Settings(format, items);
        }
    }

    private static NetChannel? _channel;
    private static int _started;

    // client role (main thread)
    private static volatile bool _dirty = true;
    private static uint _sent;  // the hash of what went to this server (or could not: said once); 0: nothing went
    private const int SendEvery = 12;  // steps, under half a second: a slider that is being dragged is a few messages, not one a step

    // server role (tick thread), by peer id
    private sealed class From(NetPeer peer, Dictionary<string, JsonElement> values)
    {
        public readonly NetPeer Peer = peer;
        public readonly Dictionary<string, JsonElement> Values = values;
        public EntityId Given;  // the entity the values were handed over for; None until the game made one
    }

    private static readonly Dictionary<uint, From> Players = new();
    private static EntityId _host;

    /// <summary>Started with Kiln.Network (service autostart). Idempotent.</summary>
    internal static void Start()
    {
        if (Interlocked.CompareExchange(ref _started, 1, 0) != 0) return;
        try
        {
            var prev = ModContext.CurrentMod;
            ModContext.CurrentMod = null;
            try
            {
                _channel = Network.Channel(ChannelName, ChannelVersion, required: false)
                    .Register<Settings>(MsgSettings, static (m, w) => m.Encode(w), static (ref NetReader r) => Settings.Decode(ref r), OnSettings, NetDirection.ToServer);
                _channel.Ready += static peer =>
                {
                    if (!peer.IsServer) return;
                    _sent = 0;  // a new connection: the server has nothing of this player yet
                    _dirty = true;
                };
            }
            finally
            {
                ModContext.CurrentMod = prev;
            }
            Config.AnyChanged += static _ => _dirty = true;
            Config.RegistryChanged += static () => _dirty = true;
            ServiceTick.Add("kiln player settings", Tick);
        }
        catch (Exception e)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"sync: player settings unavailable: {e.Message}");
        }
    }

    private static void Log(LogLevel level, string text) => Backend.Current.Log(0, level, "sync: " + text);

    private static void Tick(in TickInfo tick)
    {
        if (tick.Step % 25 == 0) ServerTick();
        // every ~10 s as well: values changed in code without Save() still go out
        if ((_dirty && tick.Step % SendEvery == 0) || tick.Step % 250 == 0) ClientTick();
    }

    // ------------------------------------------------------------------------------------------------- client ----

    private static void ClientTick()
    {
        _dirty = false;
        // the host's own game is the server's process: nothing to send
        if (!Kiln.Client.IsClient || Kiln.Client.IsHosting || _channel is not { ReachesServer: true }) return;
        var mods = new HashSet<string>(Network.Server?.Mods.Select(m => m.Id) ?? [], StringComparer.OrdinalIgnoreCase);
        var items = Collect(Config.All, mods);
        var hash = Hash(items);
        if (hash == _sent || (items.Count == 0 && _sent == 0)) return;  // nothing marked: nothing leaves this PC
        try
        {
            if (!_channel.SendToServer(new Settings(Format, items))) return;
        }
        catch (ArgumentException e)
        {
            _sent = hash;  // too large for this connection: tried again when the values change, not every 10 s
            Log(LogLevel.Warn, $"player settings: cannot send to the server: {e.Message}");
            return;
        }
        _sent = hash;
        Log(LogLevel.Info, items.Count == 0
            ? "player settings: none to send to the server now"
            : $"player settings sent to the server (their mods marked them for it): {Names(Config.All, items)}");
    }

    /// <summary>For the player's own log: which entries went, never what is in them (players post their logs, and a text
    /// entry holds what they typed).</summary>
    internal static string Names(IReadOnlyList<ConfigFile> files, IEnumerable<Item> items) =>
        string.Join("; ", items.Select(i => $"{i.Id}: {string.Join(", ", files.First(f => f.Id == i.Id).ServerReadPaths)}"));

    /// <summary>What goes to a server that has <paramref name="serverMods"/>: per config of one of those mods, the running
    /// values of its marked entries and nothing else.</summary>
    internal static List<Item> Collect(IEnumerable<ConfigFile> files, IReadOnlySet<string> serverMods)
    {
        var items = new List<Item>();
        var chars = 0;
        foreach (var f in files.OrderBy(f => f.Id, StringComparer.Ordinal))
        {
            var marked = f.ServerReadPaths;
            if (marked.Count == 0 || !serverMods.Contains(f.ModId)) continue;
            var values = f.ValuesJson((path, _) => marked.Contains(path));
            if (items.Count >= MaxConfigs || chars + values.Length > MaxChars)
            {
                Log(LogLevel.Warn, $"player settings: {f.Id} is not sent: over {MaxConfigs} configs or {MaxChars} characters of marked values");
                continue;
            }
            chars += values.Length;
            items.Add(new Item(f.Id, values));
        }
        return items;
    }

    private static uint Hash(IEnumerable<Item> items)
    {
        var h = 2166136261u;
        foreach (var i in items)
            foreach (var c in i.Id + "\u0001" + i.Values + "\u0002")
                h = (h ^ c) * 16777619u;
        return h == 0 ? 1 : h;
    }

    // ------------------------------------------------------------------------------------------------- server ----

    private static void OnSettings(Settings m, NetContext ctx)
    {
        var peer = ctx.Sender;
        if (peer.IsServer) return;
        if (m.Format != Format)
        {
            Log(LogLevel.Warn, $"player settings format {m.Format} from {peer.Name} is not supported ({Format}); ignored");
            return;
        }
        if (Players.TryGetValue(peer.Id, out var old) && !old.Given.IsNone && !ReferenceEquals(old.Peer, peer)) PlayerSettings.Forget(old.Given);
        var from = new From(peer, Parse(m.Items)) { Given = old is not null && ReferenceEquals(old.Peer, peer) ? old.Given : EntityId.None };
        Players[peer.Id] = from;
        Deliver(from);
    }

    /// <summary>The configs whose values are a JSON object, within the server's limits.</summary>
    internal static Dictionary<string, JsonElement> Parse(IReadOnlyList<Item> items)
    {
        var values = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        var chars = 0;
        foreach (var i in items.Take(MaxConfigs))
        {
            if ((chars += i.Values.Length) > MaxChars) break;
            try
            {
                using var doc = JsonDocument.Parse(i.Values);
                if (doc.RootElement.ValueKind == JsonValueKind.Object) values[i.Id] = doc.RootElement.Clone();
            }
            catch (JsonException) { }  // one broken config: that one reads as the default
        }
        return values;
    }

    private static void Deliver(From from)
    {
        var player = from.Peer.Player;
        if (!from.Given.IsNone && from.Given != player) PlayerSettings.Forget(from.Given);
        from.Given = player;
        if (!player.IsNone) PlayerSettings.Receive(player, from.Values);
    }

    private static void ServerTick()
    {
        var host = Kiln.Client.IsClient && Kiln.Client.IsHosting ? Kiln.Client.LocalPlayer : EntityId.None;
        if (_host != host && !_host.IsNone) PlayerSettings.Forget(_host);  // the host left the world
        _host = host;
        if (Players.Count > 0)
        {
            var peers = Network.Peers;
            foreach (var (id, from) in Players.ToList())
            {
                if (!peers.Any(p => ReferenceEquals(p, from.Peer)))
                {
                    if (!from.Given.IsNone) PlayerSettings.Forget(from.Given);
                    Players.Remove(id);
                }
                else if (from.Peer.Player != from.Given) Deliver(from);  // the game made (or changed) the player's entity
            }
        }
        PlayerSettings.Refresh(host);
    }
}
