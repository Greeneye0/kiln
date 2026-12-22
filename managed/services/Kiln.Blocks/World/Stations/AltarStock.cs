// SPDX-License-Identifier: MIT
// GitHub #211: Flame Altar and Flame upgrades (AltarUpgrade, FlameUpgrade) from the player's links registered with
// CraftSourceOptions.Altar, the managed half. The server pays natively (kiln-items, CraftRecipe -> RecipeApply ->
// InventoryPay: bag and base Magic chests first, then Altar-opted links, all or nothing; links without Altar=true and
// station outputs never pay altar/flame upgrades). On a Kiln client, opening FlameAltar / AltarUpgrade / FlameUpgrade
// sends AltarStockHello(true) (id 14) on kiln:craftstock; while open (5 s keep-alive, 15 s expiry), the server sends
// AltarStockRows (id 15) containing bag + base Magic chests + Altar-opted link totals for every altar/flame upgrade input
// whenever the player's Altar-opted links hold at least one of those inputs.
using System.Collections.Concurrent;
using System.Text;

namespace Kiln;

/// <summary>Client to server: Flame Altar / AltarUpgrade / FlameUpgrade screen opened (and every 5 s while open) or closed.</summary>
internal sealed record AltarStockHello(bool Open)
{
    internal const ushort Id = 14;  // after GemStockRows (13) on kiln:craftstock
    internal static void Encode(AltarStockHello m, NetWriter w) => w.Bool(m.Open);
    internal static AltarStockHello Decode(ref NetReader r) => new(r.Bool());
}

/// <summary>Server to client: per altar/flame upgrade input, bag + base Magic chests + Altar-opted links together.
/// Unsupported: the game's own upgrade counts and dry-run status.</summary>
internal sealed record AltarStockRows(bool Supported, CraftStockRow[] Rows)
{
    internal const ushort Id = 15;

    internal static void Encode(AltarStockRows m, NetWriter w)
    {
        var n = Math.Min(m.Rows.Length, AltarStock.MaxRows);
        w.Bool(m.Supported).UInt16((ushort)n);
        for (var i = 0; i < n; i++) w.UInt32(m.Rows[i].Item).UInt32(m.Rows[i].Count);
    }

    internal static AltarStockRows Decode(ref NetReader r)
    {
        var supported = r.Bool();
        var n = r.UInt16();
        if (n > AltarStock.MaxRows) throw new InvalidDataException("too many altar-stock rows");
        var rows = new CraftStockRow[n];
        var seen = new HashSet<uint>();
        for (var i = 0; i < n; i++)
        {
            var item = r.UInt32();
            var count = r.UInt32();
            if (item == 0 || !seen.Add(item)) throw new InvalidDataException("invalid altar-stock row");
            rows[i] = new(item, count);
        }
        return new(supported, supported ? rows : []);
    }
}

internal static class AltarStock
{
    internal const int MaxRows = StationsNative.MaxAltarStock;
    internal const ulong RefreshSteps = 30;
    internal static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan SessionLife = TimeSpan.FromSeconds(15);
    internal static readonly AltarStockRows Off = new(false, []);

    private sealed class LinkSession
    {
        public int Links;
    }

    private sealed class ScreenSession
    {
        public string? Sent;
        public long Seen;
        public bool Due = true;
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<uint, LinkSession> Links = [];
    private static readonly Dictionary<uint, ScreenSession> Sessions = [];
    private static readonly ConcurrentQueue<(EntityId Player, bool Open)> Inbox = new();
    private static NetChannel? _channel;
    private static IDisposable? _tick;
    private static bool _attached, _playersWatched, _clientStarted;
    private static ulong _lastStep;

    /// <summary>Test hooks.</summary>
    internal static Func<long> Clock = static () => Environment.TickCount64;
    internal static Func<EntityId, AltarStockRows>? BuildHook;
    internal static Func<EntityId, AltarStockRows, bool>? SendHook;
    internal static Func<bool>? SupportedHook;
    internal static Func<EntityId, (int Rc, StationsNative.Stack[] Rows)>? RowsHook;
    internal static Func<bool>? ServerSideHook;
    internal static Func<bool>? ClientSupportedHook;
    internal static Action<bool>? HelloHook;
    internal static Func<bool, StationsNative.Stack[], int>? ApplyHook;

    internal static void Attach(NetChannel channel)
    {
        if (_attached) return;
        _attached = true;
        _channel = channel;
        // Older peers drop unknown message ids on kiln:craftstock.
        channel.Register<AltarStockHello>(AltarStockHello.Id, AltarStockHello.Encode,
                static (ref NetReader r) => AltarStockHello.Decode(ref r), static (m, ctx) => Enqueue(ctx.Player, m.Open),
                NetDirection.ToServer)
            .Register<AltarStockRows>(AltarStockRows.Id, AltarStockRows.Encode,
                static (ref NetReader r) => AltarStockRows.Decode(ref r), static (m, _) => { if (!Client.IsHosting) ClientApply(m); },
                NetDirection.ToClient);
    }

    // ================================================================ server ====

    internal static object? Track(EntityId player)
    {
        if (player.IsNone) return null;
        LinkSession s;
        lock (Gate)
        {
            if (!Links.TryGetValue(player.Value, out var found)) Links[player.Value] = found = new LinkSession();
            s = found;
            s.Links++;
            if (Sessions.TryGetValue(player.Value, out var open)) open.Due = true;
        }
        WatchPlayers();
        return s;
    }

    internal static void Untrack(EntityId player, object? session)
    {
        lock (Gate)
        {
            if (!Links.TryGetValue(player.Value, out var s) || !ReferenceEquals(s, session) || s.Links == 0) return;
            if (--s.Links == 0) Links.Remove(player.Value);
            if (Sessions.TryGetValue(player.Value, out var open)) open.Due = true;
        }
    }

    internal static bool HasLinks(EntityId player)
    {
        lock (Gate) return Links.TryGetValue(player.Value, out var s) && s.Links > 0;
    }

    internal static void Enqueue(EntityId player, bool open)
    {
        if (player.IsNone || Inbox.Count > 1024) return;
        Inbox.Enqueue((player, open));
        lock (Gate) _tick ??= ServiceTick.Add("crafting altar sources", static (in TickInfo t) => Pump(t.Step));
    }

    private static void WatchPlayers()
    {
        lock (Gate)
        {
            if (_playersWatched) return;
            _playersWatched = true;
        }
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try
        {
            Events.On<PlayerLeftEvent>(static e => Gone(e.Player.Entity));
            Events.On<PlayerJoinedEvent>(static e => Gone(e.Player.Entity));
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or TypeInitializationException or FileNotFoundException)
        {
            ModLog.Warn($"crafting: altar sources do not see players leave ({e.Message}); a session ends 15 s after its last hello");
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    internal static void Gone(EntityId player)
    {
        lock (Gate)
        {
            Links.Remove(player.Value);
            Sessions.Remove(player.Value);
        }
    }

    internal static void Hello(EntityId player, bool open)
    {
        if (player.IsNone) return;
        lock (Gate)
        {
            if (!open)
            {
                Sessions.Remove(player.Value);
                return;
            }
            if (!Sessions.TryGetValue(player.Value, out var s)) Sessions[player.Value] = s = new ScreenSession();
            s.Seen = Clock();
        }
        WatchPlayers();
    }

    internal static void Pump(ulong step)
    {
        var n = 0;
        while (n++ < 256 && Inbox.TryDequeue(out var h)) Hello(h.Player, h.Open);
        List<(EntityId Player, ScreenSession S)>? due = null;
        var now = Clock();
        lock (Gate)
        {
            if (step < _lastStep) Sessions.Clear();
            _lastStep = step;
            if (Sessions.Count == 0) return;
            foreach (var p in Sessions.Where(kv => now - kv.Value.Seen > (long)SessionLife.TotalMilliseconds).Select(kv => kv.Key).ToList())
                Sessions.Remove(p);
            foreach (var (p, s) in Sessions)
                if (s.Due || step % RefreshSteps == 0) (due ??= []).Add((new EntityId(p), s));
        }
        if (due is null) return;
        foreach (var (player, s) in due)
        {
            AltarStockRows m;
            try
            {
                m = Build(player);
            }
            catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or KeyNotFoundException or ArgumentException)
            {
                m = Off;
            }
            var key = Key(m);
            bool send;
            string? expectedSent;
            lock (Gate)
            {
                if (!Sessions.TryGetValue(player.Value, out var live) || !ReferenceEquals(live, s)) continue;
                send = s.Due || s.Sent != key;
                if (!send) continue;
                s.Due = false;
                expectedSent = s.Sent;
            }
            var ok = Deliver(player, m);
            lock (Gate)
            {
                if (!ok) s.Sent = null;
                else if (!s.Due && s.Sent == expectedSent) s.Sent = key;
            }
        }
    }

    internal static AltarStockRows Build(EntityId player)
    {
        if (BuildHook is { } hook) return hook(player);
        var supported = SupportedHook?.Invoke() ?? (Capabilities.Is(Crafting.AltarSourcesCapability) && CraftingCore.HasAltar);
        if (!supported || !HasLinks(player)) return Off;
        if (!Players.Available || Players.Find(player) is not { InGame: true } who || StationsCore.CanAccessInventories(who) is not true)
            return Off;
        var (rc, links) = RowsHook?.Invoke(player) ?? CraftingCore.AltarStockRows(player);
        if (rc != StationsNative.Ok || links.Length == 0) return Off;
        if (!links.Any(r => r.Item != 0 && r.Count > 0)) return Off;
        var bag = new Dictionary<uint, long>();
        if (Items.Read(player) is { } inv)
            foreach (var slot in inv.Slots)
                if (slot.Item.Value != 0 && slot.Count > 0)
                    bag[slot.Item.Value] = bag.GetValueOrDefault(slot.Item.Value) + slot.Count;
        var chests = new Dictionary<uint, long>();
        if (Stations.Available && Bases.Of(player) is { } home)
            foreach (var (item, count) in Bases.Stock(home.Id))
                chests[item.Value] = count;
        return Compose(links, bag, chests);
    }

    /// <summary>For every altar/flame upgrade input returned by native source_stock, sums bag + base Magic chests +
    /// Altar-opted links. Returns Off when links hold 0 of every input or the row count exceeds MaxRows.</summary>
    internal static AltarStockRows Compose(IReadOnlyList<StationsNative.Stack> links, IReadOnlyDictionary<uint, long> bag,
        IReadOnlyDictionary<uint, long> chests)
    {
        var anyLinked = false;
        var rows = new List<CraftStockRow>(links.Count);
        var seen = new HashSet<uint>();
        foreach (var l in links)
        {
            if (l.Item == 0 || !seen.Add(l.Item)) continue;
            if (l.Count > 0) anyLinked = true;
            var total = l.Count + bag.GetValueOrDefault(l.Item) + chests.GetValueOrDefault(l.Item);
            rows.Add(new CraftStockRow(l.Item, (uint)Math.Min(total, uint.MaxValue)));
        }
        if (!anyLinked || rows.Count > MaxRows) return Off;
        return new AltarStockRows(true, [.. rows]);
    }

    internal static string Key(AltarStockRows m)
    {
        var b = new StringBuilder(m.Supported ? "on;" : "off;");
        foreach (var r in m.Rows) b.Append(r.Item).Append('=').Append(r.Count).Append(';');
        return b.ToString();
    }

    private static bool Deliver(EntityId player, AltarStockRows m)
    {
        if (SendHook is { } hook) return hook(player, m);
        if (Client.IsHosting && Client.HasLocalPlayer && Client.LocalPlayer == player) return ClientApply(m);
        if (_channel is null || Network.PeerOf(player) is not { } peer || !peer.HasChannel(CraftStock.ChannelName)) return false;
        return _channel.SendTo(player, m);
    }

    internal static (bool Open, string? Sent) SessionOf(EntityId player)
    {
        lock (Gate) return Sessions.TryGetValue(player.Value, out var s) ? (true, s.Sent) : (false, null);
    }

    // ================================================================ client ====

    private static readonly object ClientGate = new();
    private static volatile bool _open, _ticking;
    private static long _lastHello;

    internal static bool IsAltarScreen(GameScreen s) =>
        s.Hud is HudScreen.FlameAltar or HudScreen.AltarUpgrade or HudScreen.FlameUpgrade;

    private static bool ServerSide() => ServerSideHook?.Invoke() ?? (Client.IsHosting || Network.ServerHasKiln);
    private static bool ClientSupported() => ClientSupportedHook?.Invoke() ?? Capabilities.Is(Crafting.AltarSourcesCapability);

    internal static void StartClient()
    {
        if (!CraftingCore.HasAltar) return;
        lock (Gate)
        {
            if (_clientStarted) return;
            _clientStarted = true;
        }
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try
        {
            using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
            Ui.Screens.Changed += ClientChanged;
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or TypeInitializationException)
        {
            ModLog.Warn($"crafting: altar sources client screen watch unavailable ({e.Message})");
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    internal static void ClientChanged(GameScreen before, GameScreen now)
    {
        bool open;
        lock (ClientGate)
        {
            open = IsAltarScreen(now) && ServerSide() && ClientSupported();
            if (open == _open) return;
            _open = open;
            _lastHello = Clock();
            if (!open) Push(false, []);
        }
        SwitchTick(open);
        SendHello(open);
    }

    private static void SwitchTick(bool on)
    {
        if (HelloHook is not null) return;
        if (on == _ticking) return;
        _ticking = on;
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try
        {
            using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
            if (on) Ui.Screens.UiTick += ClientTick;
            else Ui.Screens.UiTick -= ClientTick;
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    internal static void ClientTick(GameScreen now)
    {
        if (!IsAltarScreen(now)) return;
        lock (ClientGate)
        {
            if (!_open) return;
            var tick = Clock();
            if (tick - _lastHello < (long)KeepAlive.TotalMilliseconds) return;
            _lastHello = tick;
        }
        SendHello(true);
    }

    private static void SendHello(bool open)
    {
        if (HelloHook is { } hook)
        {
            hook(open);
            return;
        }
        if (Client.IsHosting && Client.HasLocalPlayer)
        {
            Enqueue(Client.LocalPlayer, open);
            return;
        }
        _channel?.SendToServer(new AltarStockHello(open));
    }

    internal static bool ClientApply(AltarStockRows m)
    {
        lock (ClientGate)
        {
            if (!_open && m.Supported && m.Rows.Length > 0) return false;
            var on = _open && m.Supported && m.Rows.Length > 0 && ServerSide();
            var rows = on ? m.Rows.Take(MaxRows).Select(r => new StationsNative.Stack { Item = r.Item, Count = r.Count }).ToArray() : [];
            return Push(on, rows);
        }
    }

    private static bool Push(bool on, StationsNative.Stack[] rows) =>
        (ApplyHook?.Invoke(on, rows) ?? CraftingCore.SetAltarStock(on, rows)) == StationsNative.Ok;

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            Links.Clear();
            Sessions.Clear();
            while (Inbox.TryDequeue(out _)) { }
            _tick?.Dispose();
            _tick = null;
            _lastStep = 0;
        }
        lock (ClientGate)
        {
            _open = false;
            _lastHello = 0;
        }
        _ticking = false;
        Clock = static () => Environment.TickCount64;
        BuildHook = null;
        SendHook = null;
        SupportedHook = null;
        RowsHook = null;
        ServerSideHook = null;
        ClientSupportedHook = null;
        HelloHook = null;
        ApplyHook = null;
    }
}
