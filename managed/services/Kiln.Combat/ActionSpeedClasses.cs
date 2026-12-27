// SPDX-License-Identifier: MIT
// The game's weapon classes as Kiln.ActionSpeed knows them (since 0.2.0-dev.32.9, kiln#172): on a server or host from
// kiln.combat.speed (which read them from the game's data with the item catalog), on a joined client from the server
// (ActionSpeedRelay, message Classes). Holds the class list (id, name, category) and each item's class.
namespace Kiln;

internal static unsafe class ActionSpeedClasses
{
    internal sealed record Info(byte Id, string Name, uint Category, uint Items);

    private static readonly object Gate = new();
    private static IReadOnlyList<Info> _remote = [];               // a joined client: the server's
    private static IReadOnlyDictionary<uint, byte> _remoteItems = new Dictionary<uint, byte>();
    private static IReadOnlyList<Info>? _local;                    // a server or host: the native table's, cached once read
    private static Dictionary<uint, byte>? _localItems;
    private static uint _localItemCount;

    // ---- seams (tests) ----
    internal static Func<bool> UseRemote = static () => ActionSpeedState.IsJoinedClient();

    /// <summary>The classes known here, in id order (empty until known).</summary>
    public static IReadOnlyList<Info> All
    {
        get
        {
            if (UseRemote()) lock (Gate) return _remote;
            return Local();
        }
    }

    public static Info? Find(string? name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        foreach (var c in All)
            if (string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)) return c;
        return null;
    }

    public static Info? ById(byte id)
    {
        foreach (var c in All)
            if (c.Id == id) return c;
        return null;
    }

    /// <summary>The class of a hit's or an item's <c>keen::WeaponCategoryId</c>; null for 0 and an id no class here has.</summary>
    public static Info? ByCategory(uint category)
    {
        if (category == 0) return null;
        foreach (var c in All)
            if (c.Category == category) return c;
        return null;
    }

    /// <summary>The class id of an item (0: none, or not known here).</summary>
    public static byte ClassOf(uint item)
    {
        if (UseRemote())
            lock (Gate) return _remoteItems.TryGetValue(item, out var r) ? r : (byte)0;
        return LocalItems().TryGetValue(item, out var l) ? l : (byte)0;
    }

    private static IReadOnlyList<Info> Local()
    {
        lock (Gate)
            if (_local is { Count: > 0 } done) return done;
        var t = SpeedNative.T;
        if (!SpeedNative.HasClasses(t) || t->WeaponClasses == null) return [];
        uint count = 0;
        if (t->WeaponClasses(null, 0, &count) != SpeedNative.Ok || count == 0) return [];
        var buf = new SpeedNative.WeaponClassInfo[count];
        fixed (SpeedNative.WeaponClassInfo* p = buf)
        {
            if (t->WeaponClasses(p, count, &count) != SpeedNative.Ok) return [];
            var list = new List<Info>();
            for (var i = 0; i < Math.Min(count, (uint)buf.Length); i++)
                list.Add(new Info(p[i].Id, SpeedNative.NameOf(&p[i]), p[i].Category, p[i].Items));
            lock (Gate) _local = list;
            return list;
        }
    }

    private static IReadOnlyDictionary<uint, byte> LocalItems()
    {
        var t = SpeedNative.T;
        if (t == null || t->ItemKinds == null) return new Dictionary<uint, byte>();
        uint count = 0;
        if (t->ItemKinds(null, 0, &count) != SpeedNative.Ok || count == 0) return new Dictionary<uint, byte>();
        lock (Gate)
            if (_localItems is not null && _localItemCount == count) return _localItems;
        var buf = new SpeedNative.ItemKind[count];
        var map = new Dictionary<uint, byte>();
        fixed (SpeedNative.ItemKind* p = buf)
            if (t->ItemKinds(p, count, &count) == SpeedNative.Ok)
                for (var i = 0; i < Math.Min(count, (uint)buf.Length); i++)
                    if (p[i].WeaponClass != 0) map[p[i].Item] = p[i].WeaponClass;
        lock (Gate)
        {
            _localItems = map;
            _localItemCount = count;
        }
        return map;
    }

    /// <summary>The local list and item classes as the relay sends them (a server or host).</summary>
    public static (IReadOnlyList<Info> Classes, (uint Item, byte Class)[] Items) Snapshot()
    {
        var classes = Local();
        var items = LocalItems().OrderBy(kv => kv.Key).Select(kv => (kv.Key, kv.Value)).ToArray();
        return (classes, items);
    }

    /// <summary>A joined client: the server's classes and item classes arrived; they go to the native table too.</summary>
    public static void SetRemote(IReadOnlyList<Info> classes, IReadOnlyDictionary<uint, byte> items)
    {
        lock (Gate)
        {
            _remote = classes;
            _remoteItems = items;
        }
        var t = SpeedNative.T;
        if (!SpeedNative.HasClasses(t) || t->SetWeaponClasses == null) return;
        var buf = new SpeedNative.WeaponClassInfo[classes.Count];
        for (var i = 0; i < classes.Count; i++)
        {
            buf[i].Id = classes[i].Id;
            buf[i].Category = classes[i].Category;
            var bytes = System.Text.Encoding.UTF8.GetBytes(classes[i].Name);
            fixed (byte* n = buf[i].Name)
                for (var k = 0; k < bytes.Length && k < 31; k++) n[k] = bytes[k];
        }
        fixed (SpeedNative.WeaponClassInfo* p = buf) t->SetWeaponClasses(p, (uint)buf.Length);
    }

    /// <summary>Tests: forget everything.</summary>
    internal static void Reset()
    {
        lock (Gate)
        {
            _remote = [];
            _remoteItems = new Dictionary<uint, byte>();
            _local = null;
            _localItems = null;
            _localItemCount = 0;
        }
    }
}
