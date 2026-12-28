// SPDX-License-Identifier: MIT
// kiln.items.received in the test kit (1.0.0): listen_contents only, the native side of ContainerContentsEvent. The fake
// compares what each container holds with what it held a step before, so whatever changed it counts (a mod's give or take, an
// upgrade paid from a chest, FakeInventory.MoveTo); the test's own hand (Put, Clear) is no change. The rows for what players
// receive (ItemsReceivedEvent) are not modelled: status says so and those listeners hear nothing.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln.TestKit;

internal static unsafe class ItemsContentsTable
{
    private const string NotModelled = "the test kit models what changed in containers (ContainerContentsEvent), not what players receive";
    private const ulong Handle = 1, SilentHandle = 2;

    // per process, as Kiln.Items' own listener is: it stays registered from one harness to the next
    private static delegate* unmanaged[Cdecl]<ReceivedNative.ContentsRow*, uint, void*, void> _fn;
    private static void* _user;
    private static ReceivedNative.TableV4* _table;

    private static ItemsFake? Fake => FakeTables.Active(ItemsAbi.Service)?.ItemsFake;

    public static bool Listening => _fn != null;

    public static nint Create()
    {
        if (_table != null) return (nint)_table;
        var t = (ReceivedNative.TableV4*)NativeMemory.AllocZeroed((nuint)sizeof(ReceivedNative.TableV4));  // process lifetime
        t->V3.V2.V1.Header = new ServiceHeader { Size = (uint)sizeof(ReceivedNative.TableV4), Version = ReceivedNative.Version };
        t->V3.V2.V1.Listen = &Listen;
        t->V3.V2.V1.End = &End;
        t->V3.V2.V1.GetStatus = &GetStatus;
        t->V3.V2.ListenV2 = &ListenV2;
        t->V3.ListenV3 = &ListenV3;
        t->ListenContents = &ListenContents;
        return (nint)(_table = t);
    }

    public static void Deliver(ReadOnlySpan<ReceivedNative.ContentsRow> rows)
    {
        var fn = _fn;
        if (fn == null || rows.IsEmpty) return;
        fixed (ReceivedNative.ContentsRow* p = rows) fn(p, (uint)rows.Length, _user);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ListenContents(ulong owner, uint size, delegate* unmanaged[Cdecl]<ReceivedNative.ContentsRow*, uint, void*, void> fn,
        void* user, ulong* handle)
    {
        try
        {
            if (fn == null || handle == null || size != (uint)sizeof(ReceivedNative.ContentsRow)) return FakeTables.InvalidArgument;
            *handle = 0;
            if (FakeTables.Off(ItemsFake.ContentsFeature)) return FakeTables.Unavailable;
            _fn = fn;
            _user = user;
            *handle = Handle;
            Fake?.WatchContents(true);
            return FakeTables.Ok;
        }
        catch
        {
            return FakeTables.Internal;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int End(ulong handle)
    {
        try
        {
            if (handle == SilentHandle) return FakeTables.Ok;
            if (handle != Handle || _fn == null) return FakeTables.NotFound;
            _fn = null;
            Fake?.WatchContents(false);
            return FakeTables.Ok;
        }
        catch
        {
            return FakeTables.Internal;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetStatus(ReceivedNative.Status* s)
    {
        try
        {
            if (s == null || s->Size < (uint)sizeof(ReceivedNative.Status)) return FakeTables.InvalidArgument;
            *s = new ReceivedNative.Status
            {
                Size = (uint)sizeof(ReceivedNative.Status),
                Listeners = Listening ? 1u : 0u,
                Reserved2 = FakeTables.Off(ItemsFake.ContentsFeature) ? 0 : ReceivedNative.StatusHasContents,
            };
            SpawnAbi.CopyText(NotModelled, s->Detail, 160);
            return FakeTables.Ok;
        }
        catch
        {
            return FakeTables.Internal;
        }
    }

    // the received rows' listeners: registered, never called (a mod that subscribes to ItemsReceivedEvent runs in the kit)
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Listen(ulong owner, delegate* unmanaged[Cdecl]<ReceivedNative.Row*, uint, void*, void> fn, void* user, ulong* handle) => Silent(handle);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ListenV2(ulong owner, uint size, delegate* unmanaged[Cdecl]<ReceivedNative.RowV2*, uint, void*, void> fn, void* user, ulong* handle) => Silent(handle);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ListenV3(ulong owner, uint size, delegate* unmanaged[Cdecl]<ReceivedNative.RowV3*, uint, void*, void> fn, void* user, ulong* handle) => Silent(handle);

    private static int Silent(ulong* handle)
    {
        if (handle == null) return FakeTables.InvalidArgument;
        *handle = SilentHandle;
        return FakeTables.Ok;
    }
}

internal sealed unsafe partial class ItemsFake
{
    public const string ContentsFeature = "items.contents";

    // what each container held at the last look (by item and item entity); null while nobody listens
    private Dictionary<uint, Dictionary<(uint Item, uint Pide), int>>? _held;
    // who changed a container since then, as far as somebody said so
    private readonly Dictionary<uint, Hand> _hands = [];

    private struct Hand
    {
        public bool Many, Game;
        public uint Player;
        public ulong? Owner;
    }

    /// <summary>Kiln.Items' listener came or went.</summary>
    public void WatchContents(bool on)
    {
        lock (_lock)
        {
            _hands.Clear();
            _held = on ? _inventories.Where(kv => !kv.Value.IsPlayer).ToDictionary(kv => kv.Key, kv => Holds(kv.Value)) : null;
        }
    }

    /// <summary>A change made by a mod's request (<paramref name="owner"/>), or by the game with a player's name (0: none).</summary>
    private void Touched(Inv inv, ulong? owner, uint player)
    {
        if (_held is null || inv.IsPlayer) return;
        var had = _hands.TryGetValue(inv.Owner, out var h);
        if (owner is not { } mod || (had && h.Owner != mod)) h.Game = true;
        else h.Owner = mod;
        if (player != 0 && h.Player != 0 && h.Player != player) h.Many = true;
        else if (player != 0) h.Player = player;
        _hands[inv.Owner] = h;
    }

    /// <summary>Runs the test's own change of a container, which is no change for a listener.</summary>
    private void Quietly(Inv inv, Action change)
    {
        if (_held is null || inv.IsPlayer)
        {
            change();
            return;
        }
        var before = Holds(inv);
        change();
        if (!_held.TryGetValue(inv.Owner, out var held)) _held[inv.Owner] = held = [];
        var after = Holds(inv);
        foreach (var key in before.Keys.Union(after.Keys).ToList())
            held[key] = held.GetValueOrDefault(key) + after.GetValueOrDefault(key) - before.GetValueOrDefault(key);
    }

    private static Dictionary<(uint Item, uint Pide), int> Holds(Inv inv)
    {
        var held = new Dictionary<(uint, uint), int>();
        foreach (var s in inv.Slots)
            if (s.Count > 0) held[(s.Item, s.Pide)] = held.GetValueOrDefault((s.Item, s.Pide)) + s.Count;
        return held;
    }

    /// <summary>One row per container and item that is not what it was at the last look.</summary>
    private void DeliverContents(ulong step)
    {
        var rows = new List<ReceivedNative.ContentsRow>();
        lock (_lock)
        {
            if (ItemsContentsTable.Listening && _held is null) WatchContents(true);  // the listener is older than this harness
            if (_held is null) return;
            foreach (var (entity, inv) in _inventories.Where(kv => !kv.Value.IsPlayer).OrderBy(kv => kv.Key))
            {
                var now = Holds(inv);
                if (_held.TryGetValue(entity, out var was) && World.Exists(entity))
                {
                    var hand = _hands.GetValueOrDefault(entity);
                    var byKiln = hand is { Game: false, Owner: not null };
                    foreach (var item in was.Keys.Union(now.Keys).GroupBy(k => k.Item))
                    {
                        var row = new ReceivedNative.ContentsRow
                        {
                            Container = entity, Item = item.Key, Player = hand.Many ? 0 : hand.Player, Step = step,
                            Flags = (byKiln ? ReceivedNative.ContentsByKiln : 0) | (hand.Many ? ReceivedNative.ContentsManyPlayers : 0),
                            Owner = byKiln ? hand.Owner!.Value : 0,
                        };
                        foreach (var key in item)
                        {
                            var net = now.GetValueOrDefault(key) - was.GetValueOrDefault(key);
                            if (net > 0) row.Came += (uint)net;
                            else row.Went += (uint)-net;
                        }
                        if (row.Came != 0 || row.Went != 0) rows.Add(row);
                    }
                }
                _held[entity] = now;
            }
            foreach (var gone in _held.Keys.Where(e => !_inventories.ContainsKey(e)).ToList()) _held.Remove(gone);
            _hands.Clear();
        }
        ItemsContentsTable.Deliver(CollectionsMarshal.AsSpan(rows));
    }

    /// <summary>A player's drag: up to <paramref name="count"/> x <paramref name="item"/> from one inventory into another, what
    /// fits. Gear keeps its item entity.</summary>
    public int Move(Inv from, Inv to, FakeItem item, int count)
    {
        lock (_lock)
        {
            var moved = 0;
            foreach (var s in from.Slots)
            {
                if (moved >= count) break;
                if (s.Count == 0 || s.Item != item.Id) continue;
                if (to.Accepts is { } accepts && !accepts(item.Id)) break;
                var n = Math.Min(count - moved, s.Count);
                if (item.Gear)
                {
                    var free = to.Slots.FirstOrDefault(t => t.Count == 0);
                    if (free is null) break;
                    (free.Item, free.Pide, free.Count, free.Level, free.Rarity) = (s.Item, s.Pide, s.Count, s.Level, s.Rarity);
                }
                else n = PutNow(to, item, n);
                if (n == 0) break;
                s.Count -= n;
                if (s.Count == 0) (s.Item, s.Pide, s.Level, s.Rarity) = (0, 0, 0, 0);
                moved += n;
            }
            if (moved == 0) return 0;
            var player = from.IsPlayer ? from.Owner : to.IsPlayer ? to.Owner : 0;
            Touched(from, null, player);
            Touched(to, null, player);
            return moved;
        }
    }
}
