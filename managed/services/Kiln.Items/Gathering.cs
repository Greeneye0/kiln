// SPDX-License-Identifier: MIT
// Gathering (kiln.gather, native/core/abi/services/kiln_gather.h; docs/kiln/services/items.md "Gathering"; evidence
// docs/re/gathering.md): a fresh reward, after the game's own bonuses and before it goes into the bag or onto the ground.
// kiln-items hooks the game's own places on the first use. Server world only: a dedicated server, or the game of the player
// who hosts. Handlers run on the game's job threads, inside the program that hands the reward out.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>What gave a fresh reward. Stable codes, only ever added to; a code a mod does not know reads as
/// <see cref="None"/>. Since 1.0.0.</summary>
public enum GatherSource
{
    /// <summary>No fresh reward, or one of a kind this Kiln does not know.</summary>
    None = 0,
    /// <summary>A plant taken by hand: a crop, a wild plant, a berry bush. It goes into the bag, all of it or nothing.</summary>
    Plant = 1,
    /// <summary>One blow (or one blast) on a tree, a trunk, a rock, an ore vein. It goes onto the ground, or into the bag for
    /// the few that work so (<see cref="GatherReward.ToBag"/>).</summary>
    Node = 2,
    /// <summary>The ground dug away, by hand or by a blast. It goes into the bag.</summary>
    Terrain = 3,
    /// <summary>A barrel, a crate, furniture and other things that broke. It goes onto the ground.</summary>
    Breakable = 4,
    /// <summary>Fruit that grew back on a plant. It goes into the plant's own inventory, and nobody did it.</summary>
    Regrowth = 5,
    /// <summary>A catch. Never a <see cref="GatherReward"/> (<see cref="FishCaughtEvent"/> is its event), only the source an
    /// <see cref="ItemsReceivedEvent"/> names.</summary>
    Fishing = 6,
}

/// <summary>One item of a <see cref="GatherReward"/>. A handler changes <see cref="Item"/> and <see cref="Amount"/>; after the
/// handler has returned, setting them does nothing. Since 1.0.0.</summary>
public sealed class GatherLine
{
    private readonly GatherReward _reward;
    private readonly ItemId _itemBefore;
    private readonly int _amountBefore;
    private ItemId _item;
    private int _amount;

    internal GatherLine(GatherReward reward, in GatherNative.Line native, ItemId item, int amount, ItemId gameItem, int gameAmount)
    {
        _reward = reward;
        Native = native;
        _item = _itemBefore = item;
        _amount = _amountBefore = amount;
        GameItem = gameItem;
        GameAmount = gameAmount;
    }

    internal GatherNative.Line Native { get; }
    internal bool Changed => _item != _itemBefore || _amount != _amountBefore;

    /// <summary>The item. Setting it gives another item in this one's place; one this server does not know is not given (the
    /// game's own goes out instead, and kiln.log says so). None when the game names something that is no item, such as the
    /// flame a node gives back: such a line stays as it is, whatever <see cref="Amount"/> is set to, until you give it an item
    /// or take it out with <see cref="GatherReward.Remove"/>.</summary>
    public ItemId Item
    {
        get => _item;
        set { if (_reward.Open) _item = value; }
    }

    /// <summary>How many. 0 or less gives nothing. Large amounts can take several stacks. Bag space and the size of
    /// each loose item limit delivery. See Gathering in docs/kiln/services/items.md for each source's limits.</summary>
    public int Amount
    {
        get => _amount;
        set { if (_reward.Open) _amount = value; }
    }

    /// <summary>The game's own item here, whatever other handlers did; none for an added line.</summary>
    public ItemId GameItem { get; }

    /// <summary>The game's own amount here, its bonuses included, whatever other handlers did; 0 for an added line.</summary>
    public int GameAmount { get; }

    /// <summary>True when a mod added this line.</summary>
    public bool Added => Native.Origin < 0;

    /// <summary>The level the game rolled for it (<see cref="GatherSource.Breakable"/>); 0 otherwise.</summary>
    public int Level => (int)Math.Min(Native.Level, int.MaxValue);

    /// <summary>The item's name for players, as <see cref="ItemInfo.DisplayName"/> gives it; "Nothing" when
    /// <see cref="Item"/> is none. Never null or empty.</summary>
    public string DisplayName => _item.IsNone ? DisplayNames.NoItem : ItemNames.Of(_item).Name;

    /// <summary>Where <see cref="DisplayName"/> comes from.</summary>
    public DisplayNameSource DisplayNameSource => _item.IsNone ? DisplayNameSource.Derived : ItemNames.Of(_item).Source;

    /// <summary>The amount and the item, for logs.</summary>
    public override string ToString() => $"{_amount} x {DisplayName} ({_item})";
}

/// <summary>A fresh reward that is about to be delivered (<see cref="Gathering.OnReward"/>): a plant taken, one blow on a tree
/// or a rock, one dig, one broken object. The game's own bonuses (perks, buffs, world settings, Kiln's registries) are in it
/// already. What the last handler leaves in <see cref="Lines"/> is what the game delivers. Since 1.0.0.</summary>
/// <remarks>It belongs to the call: read what you need and let it go. After the handler has returned, changing it does
/// nothing.</remarks>
public sealed class GatherReward
{
    private readonly List<GatherLine> _lines = [];
    private bool _listChanged;

    internal GatherReward(ulong id, GatherSource source, EntityId causer, EntityId root, EntityId entity, uint flags, Guid template,
        WorldPosition? position)
    {
        Id = id;
        Source = source;
        Causer = causer;
        Entity = entity;
        Flags = flags;
        Template = template;
        Position = position;
        Player = root.IsPlayer ? root : causer.IsPlayer ? causer : EntityId.None;
    }

    internal bool Open { get; private set; } = true;
    internal uint Flags { get; }
    internal bool Changed => _listChanged || _lines.Exists(l => l.Changed);
    internal void Take(GatherLine line) => _lines.Add(line);
    internal void Close() => Open = false;

    /// <summary>This reward's number, never used twice while the server runs. The <see cref="ItemsReceivedEvent"/>s of the
    /// items that came of it carry it (<see cref="ItemsReceivedEvent.RewardId"/>).</summary>
    public ulong Id { get; }

    /// <summary>What gave it.</summary>
    public GatherSource Source { get; }

    /// <summary>The player who did it, also through a bomb they threw; none when nobody did, a creature or a trap did, or the
    /// game does not say.</summary>
    public EntityId Player { get; }

    /// <summary>The entity that did it: the player, a bomb, a trap, a creature; none when the game does not say.</summary>
    public EntityId Causer { get; }

    /// <summary>What was gathered from; none for <see cref="GatherSource.Terrain"/>. It may go away right after this: take
    /// what you need from it now.</summary>
    public EntityId Entity { get; }

    /// <summary>The template of <see cref="Entity"/>: the kind of plant, tree, rock or barrel (<see cref="Spawn.Template(Guid)"/>
    /// has its name). Empty for the ground.</summary>
    public Guid Template { get; }

    /// <summary>The name of what was gathered from, as <see cref="TemplateInfo.DisplayName"/> gives it; a word for the source
    /// when it has no template. Never null or empty.</summary>
    public string DisplayName => Info?.DisplayName ?? Source switch
    {
        GatherSource.Terrain => "Ground",
        GatherSource.Plant or GatherSource.Regrowth => "Plant",
        GatherSource.Breakable => "Object",
        _ => "Resource",
    };

    /// <summary>Where <see cref="DisplayName"/> comes from.</summary>
    public DisplayNameSource DisplayNameSource => Info?.DisplayNameSource ?? DisplayNameSource.Derived;

    /// <summary>Whether a player planted it (a crop on a farm) or it grew there by itself; null when that is not known and for
    /// anything but a plant.</summary>
    public bool? Planted => (Flags & GatherNative.PlantedKnown) == 0 ? null : (Flags & GatherNative.Planted) != 0;

    /// <summary>True when this used it up: the tree falls, the rock is gone, the plant is taken. False for a blow that gives
    /// something and leaves it standing.</summary>
    public bool Last => (Flags & GatherNative.Last) != 0;

    /// <summary>True when it goes into an inventory at once; false when it is laid on the ground.</summary>
    public bool ToBag => (Flags & GatherNative.ToBag) != 0;

    /// <summary>Where it was gathered (metres); null when it could not be read.</summary>
    public WorldPosition? Position { get; }

    /// <summary>What is delivered: the game's lines as the handlers before yours left them. Change a line, or
    /// <see cref="Add"/>, <see cref="Remove"/> and <see cref="Clear"/>.</summary>
    public IReadOnlyList<GatherLine> Lines => _lines;

    /// <summary>One more item. It goes where the others go.</summary>
    /// <returns>The new line.</returns>
    /// <exception cref="ArgumentException"><paramref name="item"/> is none.</exception>
    public GatherLine Add(ItemId item, int amount)
    {
        if (Open && item.IsNone) throw new ArgumentException("GatherReward.Add needs an item", nameof(item));
        var line = new GatherLine(this, new GatherNative.Line { Origin = -1, Change = GatherNative.ChangeItem }, item, amount, default, 0);
        if (!Open) return line;
        _lines.Add(line);
        _listChanged = true;
        return line;
    }

    /// <summary>Takes a line out: that part is not given.</summary>
    /// <returns>True when it was there.</returns>
    public bool Remove(GatherLine line)
    {
        if (!Open || !_lines.Remove(line)) return false;
        return _listChanged = true;
    }

    /// <summary>Takes every line out: nothing is given. What was gathered is used up all the same.</summary>
    public void Clear()
    {
        if (!Open || _lines.Count == 0) return;
        _lines.Clear();
        _listChanged = true;
    }

    private TemplateInfo? Info
    {
        get
        {
            if (Template == Guid.Empty) return null;
            try { return Spawn.Template(Template); }
            catch (Exception e) when (e is InvalidOperationException or NotSupportedException) { return null; }
        }
    }

    /// <summary>The lines as kiln.gather takes them back.</summary>
    internal GatherNative.Line[] ToNative()
    {
        var list = new List<GatherNative.Line>(_lines.Count);
        foreach (var line in _lines)
        {
            var n = line.Native;
            // What the game gives here is no item (a node's flame). An amount says nothing about it, so the game's own stays:
            // "one more of everything" must not take it away.
            if (!line.Added && line.Item.IsNone && line.GameItem.IsNone) n.Change = GatherNative.ChangeKeep;
            else if (line.Changed || line.Added)
            {
                if (line.Amount <= 0 || line.Item.IsNone) continue;
                var game = !line.Added && line.Item == line.GameItem;
                n.Change = !game ? GatherNative.ChangeItem : line.Amount == line.GameAmount ? GatherNative.ChangeKeep : GatherNative.ChangeAmount;
                n.Item = line.Item.Value;
                n.Amount = (uint)line.Amount;
            }
            list.Add(n);
        }
        return list.ToArray();
    }

    /// <summary>The player, the source and the lines, for logs.</summary>
    public override string ToString() =>
        $"reward {Id}: {(Player.IsNone ? "nobody" : Player.ToString())} gathered {(_lines.Count == 0 ? "nothing" : string.Join(", ", _lines))} from {DisplayName} ({Source})";
}

/// <summary>Fresh rewards from gathering: who gets what, and when. <see cref="OnReward"/> sees each one before it is delivered
/// and can change it; <see cref="ItemsReceivedEvent"/> says afterwards what a player got, and
/// <see cref="ItemsReceivedEvent.RewardId"/> which reward it came from. Server world only (a dedicated server, or the game of
/// the player who hosts); players need no mod. Since 1.0.0.</summary>
/// <remarks>
/// <para>Not here, because each has its own place: a catch (<see cref="FishCaughtEvent"/>), a chest's or a body's loot
/// (<c>Content.OnRoll</c>, <c>EntityDropsEvent</c>), crafting. Picking up something that lies on the ground, moving it or
/// trading it is never a reward: what a tree dropped was one when it fell out of the tree.</para>
/// <para>For a fixed change for everybody a registry is simpler: <c>drops</c> (what a container, an enemy or a plant gives),
/// <c>terrainMaterials</c> (how much one digs for one item). This event sees the result.</para>
/// </remarks>
/// <example><code>
/// // wheat and flax a player planted give twice as much
/// Gathering.OnReward(reward =>
/// {
///     if (reward.Source != GatherSource.Plant || reward.Planted != true) return;
///     foreach (var line in reward.Lines) line.Amount *= 2;
/// });
/// </code></example>
public static unsafe class Gathering
{
    internal const string Capability = "items.gathering";

    /// <summary>The item a loose item's template makes (tests set it).</summary>
    internal static Func<Guid, (ItemId Item, int Amount, byte Level, byte Rarity)> TemplateItem = ReadTemplateItem;

    /// <summary>True when <see cref="OnReward"/> works here: kiln.items found every place on this build where the game hands a
    /// fresh reward out (capability <c>items.gathering</c> says why not) and has not turned it off. Read live.</summary>
    public static bool Available => Capabilities.Is("items.gathering") && GatherNative.StatusOf() is { Available: true };

    /// <summary>Calls <paramref name="handler"/> for every fresh reward, once, after the game's own bonuses and before the
    /// items go into the bag or onto the ground. What it leaves in <see cref="GatherReward.Lines"/> is delivered in the game's
    /// own way. Dispose the result to stop; it stops by itself when the mod unloads.</summary>
    /// <remarks>
    /// <para>The handler runs on a game job thread, several at once on different threads (two players, twenty trees in one
    /// blast): be quick, never wait, call only what is marked for any thread, and keep what you need from the tick thread in
    /// a <see cref="ConcurrentDictionary{TKey, TValue}"/> or the like.</para>
    /// <para>Several handlers: the higher <paramref name="priority"/> first, then in the order they came; each sees what the
    /// one before left, and <see cref="GatherLine.GameAmount"/> what the game gave. One that throws changes nothing, and
    /// kiln.log says so once for each mod.</para>
    /// <para>Without a handler the game runs its own code untouched.</para>
    /// </remarks>
    /// <param name="handler">What to do with each reward.</param>
    /// <param name="priority">Higher runs earlier; 0 when it does not matter.</param>
    /// <returns>The subscription. For a mod that is unloading or gone: one that does nothing.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is null.</exception>
    /// <exception cref="KilnUnavailableException"><c>items.gathering</c> is off here.</exception>
    [AnyThread, ServerOnly, RequiresCapability("items.gathering")]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IDisposable OnReward(Action<GatherReward> handler, int priority = 0)
    {
        if (!ModContext.TryCaller("Gathering.OnReward", System.Reflection.Assembly.GetCallingAssembly(), out var mod, handler)
            || mod is { Unloading: true }) return GatherDispatch.Nothing;
        ArgumentNullException.ThrowIfNull(handler);
        return GatherDispatch.Add(handler, priority, mod);
    }

    /// <summary>The reward as a handler sees it, from kiln.gather's record.</summary>
    internal static GatherReward Of(GatherNative.Reward* r)
    {
        var source = r->Source <= (uint)GatherSource.Fishing ? (GatherSource)r->Source : GatherSource.None;
        var reward = new GatherReward(r->Id, source, new EntityId(r->Causer), new EntityId(r->Root), new EntityId(r->Entity), r->Flags,
            new Guid(new ReadOnlySpan<byte>(r->Template, 16)),
            r->HasPosition != 0 ? new WorldPosition(r->Position[0], r->Position[1], r->Position[2]) : null);
        Dictionary<Guid, (ItemId, int, byte, byte)>? templates = null;  // a tree drops the same log several times in one blow
        for (var i = 0u; i < r->Count; i++)
        {
            var line = r->Lines[i];
            var current = What(line, ref templates);
            var game = line.Origin < 0 || (uint)line.Origin >= r->GameCount ? default
                : line.Change == GatherNative.ChangeKeep ? current : What(r->Game[line.Origin], ref templates);
            // A dynamic amount replaces the whole template component, including its level and rarity.
            line.PickupLevel = game.Level;
            line.PickupRarity = game.Rarity;
            reward.Take(new GatherLine(reward, line, current.Item, current.Amount, game.Item, game.Amount));
        }
        return reward;
    }

    // a node may name a loose item's template instead of an item
    private static (ItemId Item, int Amount, byte Level, byte Rarity) What(GatherNative.Line line,
        ref Dictionary<Guid, (ItemId, int, byte, byte)>? templates)
    {
        if (line.Item != 0) return (new ItemId(line.Item), (int)Math.Min(line.Amount, int.MaxValue), 0, 0);
        var template = new Guid(new ReadOnlySpan<byte>(line.Template, 16));
        if (template == Guid.Empty) return default;
        templates ??= [];
        if (!templates.TryGetValue(template, out var item)) templates[template] = item = TemplateItem(template);
        return item;
    }

    private static (ItemId, int, byte, byte) ReadTemplateItem(Guid template)
    {
        try
        {
            if (ReflectedResources.Get(template, "keen::ecs::TemplateResource") is not { } resource) return default;
            // One copy for the whole walk: nearly every tree and rock names its drops so, and such a template has about thirty
            // parts. ReflectedResource copies it for every field it is asked for.
            var bytes = resource.Bytes;
            try { return PickupIn(bytes, resource.Type); }
            catch (InvalidDataException)
            {
                // a data pack made a list longer: it lies outside the template's own bytes
                if (ReflectedResource.TryReadWhole(resource.Id, resource.Type, bytes.Length, out var whole, out _, out _))
                    return PickupIn(whole!, resource.Type);
            }
        }
        catch (Exception e) when (e is ArgumentException or InvalidDataException or KeyNotFoundException or InvalidCastException
                                      or FormatException or OverflowException or ResourcePathMiss or InvalidOperationException or NotSupportedException)
        {
            // no item can be named: the line stays the game's
        }
        return default;
    }

    private static (ItemId, int, byte, byte) PickupIn(byte[] bytes, GameType type)
    {
        var count = ResourceLayout.Count(bytes, ResourceLayout.Locate(bytes, type, "components"), "components");
        for (var i = 0; i < count; i++)
        {
            var part = $"components[{i}]";
            if (ResourceLayout.VariantOf(bytes, ResourceLayout.Locate(bytes, type, part), part)?.QualifiedName != "keen::ecs::RuntimePickupItem") continue;
            return ReadPickup(i, path => ResourceLayout.Read(bytes, ResourceLayout.Locate(bytes, type, path), path));
        }
        return default;
    }

    internal static (ItemId, int, byte, byte) ReadPickup(int index, Func<string, object?> read)
    {
        var data = $"components[{index}].data.";
        return (new ItemId(Convert.ToUInt32(read(data + "itemId"), CultureInfo.InvariantCulture)),
            Convert.ToInt32(read(data + "pickupAmount"), CultureInfo.InvariantCulture),
            Convert.ToByte(read(data + "level"), CultureInfo.InvariantCulture),
            Convert.ToByte(read(data + "rarity"), CultureInfo.InvariantCulture));
    }
}

/// <summary>The blittable mirror of kiln.gather v1 (kiln_gather.h).</summary>
internal static unsafe class GatherNative
{
    public const string Service = "kiln.gather";
    public const uint Version = 1;
    // kiln-game-value: not a game value: Kiln's own ABI flags KILN_GATHER_* (kiln_gather.h)
    public const uint Last = 0x1, Planted = 0x2, PlantedKnown = 0x4, ToBag = 0x8;
    // kiln-game-value: not a game value: Kiln's own ABI codes KILN_GATHER_KEEP/AMOUNT/ITEM (kiln_gather.h)
    public const uint ChangeKeep = 0, ChangeAmount = 1, ChangeItem = 2;
    public const int Revoked = 6;  // kiln-game-value: not a game value: KILN_ERR_REVOKED (kiln_api.h)

    [StructLayout(LayoutKind.Sequential)]
    public struct Line
    {
        public fixed byte Template[16];
        public uint Item, Amount;
        public int Origin;
        public uint Change, Level;
        public byte PickupLevel, PickupRarity;
        public ushort Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Reward
    {
        public uint Size, Source;
        public ulong Id;
        public uint Causer, Root, Entity, Flags;
        public fixed byte Template[16];
        public fixed double Position[3];
        public Line* Lines;
        public uint Count, HasPosition;
        public delegate* unmanaged[Cdecl]<Reward*, Line*, uint, int> Set;
        public Line* Game;
        public uint GameCount, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Status
    {
        public uint Size;
        public byte Available, Hooked;
        public ushort Reserved;
        public uint Listeners, Reserved2;
        public ulong Rewards, Changed, Faults;
        public fixed byte Reason[128];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<ulong, int, delegate* unmanaged[Cdecl]<Reward*, void*, void>, void*, ulong*, int> Listen;
        public delegate* unmanaged[Cdecl]<ulong, int> Unlisten;
        public delegate* unmanaged[Cdecl]<Status*, int> GetStatus;
    }

    private static Table* _table;

    /// <summary>The table, or null when kiln-items.dll does not serve it (an older one, the test kit). Tests set it.</summary>
    public static Table* T
    {
        get
        {
            if (_table != null) return _table;
            var t = Services.Get<Table>(Service, Version);
            return t != null && t->Header.Size >= (uint)sizeof(Table) && t->Listen != null && t->Unlisten != null && t->GetStatus != null
                ? _table = t : null;
        }
        internal set => _table = value;
    }

    public static (bool Available, string Reason)? StatusOf()
    {
        var t = T;
        if (t == null) return null;
        Status s = default;
        s.Size = (uint)sizeof(Status);
        return t->GetStatus(&s) == ItemsNative.Ok ? (s.Available != 0, ItemsNative.Text(s.Reason, 128)) : null;
    }
}

// Static default-load-context thunk + numeric ids, as Kiln.Content's loot rolls: no native GCHandle points into a mod.
internal static unsafe class GatherDispatch
{
    private sealed class ModState
    {
        public int Closed, Inflight, Warned;
        public bool Watched;
    }

    private sealed class Entry : IDisposable
    {
        public required long Id;
        public required Action<GatherReward> Handler;
        public required ModContext? Mod;
        public required ModState State;
        public ulong Native;
        public int Active = 1;
        public void Dispose() => Remove(this);
    }

    private static readonly object Gate = new();
    private static readonly ConcurrentDictionary<long, Entry> Entries = new();
    private static readonly ConditionalWeakTable<ModContext, ModState> States = new();
    private static readonly ModState NoMod = new();
    private static long _ids;
    [ThreadStatic] private static int _inside;

    private sealed class Inert : IDisposable
    {
        public void Dispose() { }
    }

    /// <summary>What a mod that is going gets: nothing was subscribed.</summary>
    internal static readonly IDisposable Nothing = new Inert();

    internal static IDisposable Add(Action<GatherReward> handler, int priority, ModContext? mod)
    {
        var table = GatherNative.T;
        if (!Gathering.Available || table == null)
            throw ServiceCaps.Unavailable(Gathering.Capability, $"Gathering.OnReward: {Why()}");
        var state = mod is null ? NoMod : States.GetValue(mod, _ => new ModState());
        lock (Gate)
        {
            if (mod is not null && !state.Watched)
            {
                if (!mod.TryOnRetiring(() => Retire(mod, state))) return Nothing;
                state.Watched = true;
                mod.UnloadStarting += () => Close(state);
            }
            // Watch before checking admission: BeginUnload may otherwise finish its snapshot before we subscribe.
            if (mod is { Alive: false } or { Unloading: true } || Volatile.Read(ref state.Closed) != 0) return Nothing;
            var entry = new Entry { Id = Interlocked.Increment(ref _ids), Handler = handler, Mod = mod, State = state };
            Entries[entry.Id] = entry;
            ulong handle = 0;
            var rc = table->Listen(mod?.Owner ?? 0, priority, &Dispatch, (void*)entry.Id, &handle);
            entry.Native = handle;
            if (rc == ItemsNative.Ok && handle != 0 && Volatile.Read(ref state.Closed) == 0) return entry;
            Remove(entry);
            if (rc == GatherNative.Revoked || Volatile.Read(ref state.Closed) != 0) return Nothing;  // the mod went meanwhile
            throw ServiceCaps.Unavailable(Gathering.Capability, $"Gathering.OnReward: kiln.gather refused the handler ({rc}): {Why()}");
        }
    }

    private static string Why() => GatherNative.StatusOf() is not { } status ? "kiln.gather is not loaded (an older kiln-items.dll; update Kiln)"
        : status.Reason.Length > 0 ? status.Reason : "the game's reward places are not available here";

    private static void Remove(Entry entry)
    {
        lock (Gate)
        {
            if (Interlocked.Exchange(ref entry.Active, 0) == 0) return;
            Entries.TryRemove(entry.Id, out _);
            var table = GatherNative.T;
            if (entry.Native != 0 && table != null) table->Unlisten(entry.Native);  // not found: it went with its owner
            entry.Native = 0;
        }
    }

    private static string? Close(ModState state)
    {
        Interlocked.Exchange(ref state.Closed, 1);
        // Native wraps' bounded admission wait; never wait on our own handler. The host defers OnUnload while busy.
        var timer = Stopwatch.StartNew();
        while (_inside == 0 && Volatile.Read(ref state.Inflight) != 0 && timer.ElapsedMilliseconds < 2) Thread.Yield();
        var inside = Volatile.Read(ref state.Inflight);
        return inside == 0 ? null : $"{inside} call(s) still inside Gathering handlers";
    }

    private static void Retire(ModContext mod, ModState state)
    {
        Interlocked.Exchange(ref state.Closed, 1);
        lock (Gate)
            foreach (var entry in Entries.Values)
                if (ReferenceEquals(entry.Mod, mod)) Remove(entry);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Dispatch(GatherNative.Reward* native, void* user)
    {
        var outer = ModAttribution.Capture();
        try
        {
            if (native == null || native->Size < (uint)sizeof(GatherNative.Reward) || !Entries.TryGetValue((long)user, out var entry)) return;
            Interlocked.Increment(ref entry.State.Inflight);
            try
            {
                if (Volatile.Read(ref entry.Active) == 0 || Volatile.Read(ref entry.State.Closed) != 0 || entry.Mod is { Alive: false }) return;
                using var admission = ModAttribution.Admit(entry.Mod);
                if (admission.Refused) return;
                outer.SwitchTo(entry.Mod);
                _inside++;
                try { Run(entry.Handler, native); }
                catch (Exception error)
                {
                    if (Interlocked.Exchange(ref entry.State.Warned, 1) == 0)
                        Backend.Current.Log(entry.Mod?.Owner ?? 0, LogLevel.Error,
                            $"items: a Gathering.OnReward handler threw, so its changes to that reward are left out: {error.GetType().Name}: {error.Message}");
                }
                finally { _inside--; }
            }
            finally { Interlocked.Decrement(ref entry.State.Inflight); }
        }
        catch { /* no managed exception may cross the unmanaged callback boundary */ }
        finally { outer.Restore(); }
    }

    // The handler works on a copy: only one that returned hands its lines back.
    private static void Run(Action<GatherReward> handler, GatherNative.Reward* native)
    {
        var reward = Gathering.Of(native);
        try { handler(reward); }
        finally { reward.Close(); }
        if (!reward.Changed) return;
        var lines = reward.ToNative();
        fixed (GatherNative.Line* p = lines)
        {
            var rc = native->Set(native, p, (uint)lines.Length);
            if (rc != ItemsNative.Ok) throw new InvalidOperationException($"kiln.gather refused the changed lines ({rc})");
        }
    }
}
