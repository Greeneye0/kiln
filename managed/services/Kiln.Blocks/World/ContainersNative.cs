// SPDX-License-Identifier: MIT
// kiln.internal.containers v1 (native/services/items/containers_internal.h): Kiln-internal, checked with the build stamp.
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>One refused try as kiln-items reports it.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct ContainerRefusal
{
    public uint Container, Player, Item, Kinds;
    public ulong Step;
}

/// <summary>The filters in the game's inventory transaction.</summary>
internal interface IContainerFilters
{
    int SetKind(Guid template, uint[] items);
    int DropKind(Guid template);
    int SetPlaced(uint entity, uint[] items);
    int DropPlaced(uint entity);
    /// <summary>Null: no such entity in the server's world.</summary>
    bool? Accepts(uint entity, uint item);
    ContainerRefusal[] TakeRefusals();
    /// <summary>Null: filters apply; else why not.</summary>
    string? Off();
}

/// <summary>The crafting stock of one placed container (native basestock.cpp).</summary>
internal interface IContainerStock
{
    /// <summary>Null: as its kind.</summary>
    int Set(uint entity, bool? stock, bool? deposit);
    /// <summary>Null: a container can be made crafting stock (<paramref name="adds"/>) or taken out; else why not.</summary>
    string? Off(bool adds);
    /// <summary>Null: the area deposit can be set too; else why not.</summary>
    string? DepositsOff();
    /// <summary>The server's placed containers as its bases count them now.</summary>
    PlacedStockLists Lists();
    /// <summary>A joined game takes the server's.</summary>
    int SetRemote(PlacedStockLists lists);
}

internal sealed unsafe class ContainersNative : IContainerFilters, IContainerStock, IContainerUpgrades
{
    internal const string Service = "kiln.internal.containers";
    internal const int Ok = 0;
    private const uint Unavailable = 2;  // KILN_CONTAINERS_UNAVAILABLE

    [StructLayout(LayoutKind.Sequential)]
    private struct Offer  // KilnContainerOffer
    {
        public Guid Recipe, Target;
        public uint RecipeId;
        public static Offer Of(UpgradeOffer o) => new() { Recipe = o.Recipe, Target = o.Template, RecipeId = o.RecipeId };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Upgraded  // KilnContainerUpgrade
    {
        public uint Container, Player, What, Why;
        public double X, Y, Z;
        public Guid Target;
        public uint Step, Incarnation;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<byte*, uint*, uint, int> SetKind;
        public delegate* unmanaged[Cdecl]<byte*, int> DropKind;
        public delegate* unmanaged[Cdecl]<uint, uint*, uint, int> SetPlaced;
        public delegate* unmanaged[Cdecl]<uint, int> DropPlaced;
        public delegate* unmanaged[Cdecl]<uint, uint, uint*, int> Accepts;
        public delegate* unmanaged[Cdecl]<ContainerRefusal*, uint, uint> TakeRefusals;
        public delegate* unmanaged[Cdecl]<void> Clear;
        public delegate* unmanaged[Cdecl]<byte*, uint, uint> Status;
        public delegate* unmanaged[Cdecl]<uint, int, int, int> SetStock;
        public delegate* unmanaged[Cdecl]<uint*, uint, uint*, uint*, uint, uint*, int> StockLists;
        public delegate* unmanaged[Cdecl]<uint*, uint, uint*, uint, int> SetRemoteStock;
        public delegate* unmanaged[Cdecl]<byte*, uint, uint*, uint> StockStatus;
        public delegate* unmanaged[Cdecl]<byte*, Offer*, Offer*, int> SetUpgrade;
        public delegate* unmanaged[Cdecl]<byte*, int> DropUpgrade;
        public delegate* unmanaged[Cdecl]<Upgraded*, uint, uint> TakeUpgrades;
        public delegate* unmanaged[Cdecl]<byte*, uint, uint> UpgradeStatus;
    }

    private static Table* T
    {
        get
        {
            var t = (Table*)BlocksBridge.ServiceTable(Service, 1);
            return t != null && t->Header.Size >= (uint)sizeof(Table) ? t : null;
        }
    }

    private const int NotHere = 3, TooSmall = 5;  // KILN_ERR_UNAVAILABLE (Off says why), KILN_ERR_BUFFER_TOO_SMALL

    public int SetKind(Guid template, uint[] items)
    {
        var g = template.ToByteArray();
        fixed (byte* pg = g)
        fixed (uint* pi = items)
            return T is var t && t != null ? t->SetKind(pg, pi, (uint)items.Length) : NotHere;
    }

    public int DropKind(Guid template)
    {
        var g = template.ToByteArray();
        fixed (byte* pg = g) return T is var t && t != null ? t->DropKind(pg) : NotHere;
    }

    public int SetPlaced(uint entity, uint[] items)
    {
        fixed (uint* pi = items) return T is var t && t != null ? t->SetPlaced(entity, pi, (uint)items.Length) : NotHere;
    }

    public int DropPlaced(uint entity) => T is var t && t != null ? t->DropPlaced(entity) : NotHere;

    public bool? Accepts(uint entity, uint item)
    {
        uint yes = 1;
        return T is var t && t != null && t->Accepts(entity, item, &yes) == Ok ? yes != 0 : null;
    }

    public ContainerRefusal[] TakeRefusals()
    {
        var t = T;
        if (t == null) return [];
        var rows = stackalloc ContainerRefusal[32];
        var n = (int)Math.Min(t->TakeRefusals(rows, 32), 32);
        return n == 0 ? [] : new ReadOnlySpan<ContainerRefusal>(rows, n).ToArray();
    }

    public string? Off()
    {
        var t = T;
        if (t == null) return "this kiln-items has no container filters (an older one, or not loaded)";
        var why = stackalloc byte[256];
        return t->Status(why, 256) == Unavailable ? Text(why) : null;
    }

    private static string Text(byte* why) => Marshal.PtrToStringUTF8((nint)why) is { Length: > 0 } text ? text : "not on this game build";

    // ---- crafting stock ----

    private const uint StockReady = 0, StockActive = 1, StockRemovals = 4;  // KILN_BASESTOCK_*; the last only takes out

    private static int Tri(bool? on) => on is { } v ? v ? 1 : 0 : -1;

    int IContainerStock.Set(uint entity, bool? stock, bool? deposit) => T is var t && t != null ? t->SetStock(entity, Tri(stock), Tri(deposit)) : NotHere;

    string? IContainerStock.Off(bool adds)
    {
        var t = T;
        if (t == null) return "this kiln-items has no crafting stock per container (an older one, or not loaded)";
        var why = stackalloc byte[256];
        var status = t->StockStatus(why, 256, null);
        return status is StockReady or StockActive || (status == StockRemovals && !adds) ? null : Text(why);
    }

    string? IContainerStock.DepositsOff()
    {
        uint deposits = 0;
        var t = T;
        if (t == null) return "this kiln-items has no area deposit per container (an older one, or not loaded)";
        t->StockStatus(null, 0, &deposits);
        return deposits != 0 ? null : "the game's area deposit cannot be answered for one container on this game build";
    }

    PlacedStockLists IContainerStock.Lists()
    {
        var t = T;
        if (t == null) return PlacedStockLists.None;
        uint adds = 0, removes = 0;
        var rc = t->StockLists(null, 0, &adds, null, 0, &removes);
        if (adds + removes == 0 || rc is not (Ok or TooSmall)) return PlacedStockLists.None;
        var (add, remove) = (new uint[adds], new uint[removes]);
        fixed (uint* pa = add)
        fixed (uint* pr = remove)
            return t->StockLists(pa, adds, &adds, pr, removes, &removes) == Ok && adds == add.Length && removes == remove.Length
                ? new(add, remove) : PlacedStockLists.None;  // changed in between: the next look has them
    }

    int IContainerStock.SetRemote(PlacedStockLists lists)
    {
        fixed (uint* pa = lists.Add)
        fixed (uint* pr = lists.Remove)
            return T is var t && t != null ? t->SetRemoteStock(pa, (uint)lists.Add.Length, pr, (uint)lists.Remove.Length) : NotHere;
    }

    // ---- upgrades ----

    public int SetOffers(Guid template, UpgradeOffer? bigger, UpgradeOffer? stock)
    {
        var t = T;
        if (t == null) return NotHere;
        var (one, two) = (bigger is null ? default : Offer.Of(bigger), stock is null ? default : Offer.Of(stock));
        return t->SetUpgrade((byte*)&template, bigger is null ? null : &one, stock is null ? null : &two);
    }

    public int DropOffers(Guid template) => T is var t && t != null ? t->DropUpgrade((byte*)&template) : NotHere;

    public UpgradeRow[] TakeUpgrades()
    {
        var t = T;
        if (t == null) return [];
        var rows = stackalloc Upgraded[16];
        var count = Math.Min(t->TakeUpgrades(rows, 16), 16);
        if (count == 0) return [];
        List<UpgradeRow> made = new((int)count);
        while (true)
        {
            for (var i = 0; i < count; i++)
            {
                ref var r = ref rows[i];
                made.Add(new(new EntityId(r.Container), new EntityId(r.Player), (UpgradeWhat)r.What, (UpgradeWhy)r.Why, new WorldPosition(r.X, r.Y, r.Z), r.Target, r.Incarnation));
            }
            if (count < 16) return [.. made];
            count = Math.Min(t->TakeUpgrades(rows, 16), 16);
        }
    }

    public string? UpgradesOff()
    {
        var t = T;
        if (t == null) return "this kiln-items has no container upgrades (an older one, or not loaded)";
        var why = stackalloc byte[256];
        return t->UpgradeStatus(why, 256) == 0 ? Text(why) : null;
    }
}
