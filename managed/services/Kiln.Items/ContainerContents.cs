// SPDX-License-Identifier: MIT
// The contents of a container changed (1.0.0): one event per container and step, whatever changed them. The native side is
// kiln.items.received's listen_contents (native/core/abi/services/kiln_items_received.h v4): the game's inventory commit read for
// what came into and went out of everything that is no player. This file is its managed face: ContainerContentsEvent on Kiln's
// bus, posted while someone subscribes.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>An item and how many of it. Since 1.0.0.</summary>
/// <param name="Item">The item.</param>
/// <param name="Count">How many.</param>
public readonly record struct ItemCount(ItemId Item, int Count)
{
    /// <summary>The item's name for players, as <see cref="ItemInfo.DisplayName"/> gives it. Never null or empty.</summary>
    public string DisplayName => ItemNames.Of(Item).Name;

    /// <summary>The count and the name, for logs.</summary>
    public override string ToString() => $"{Count} x {DisplayName}";
}

/// <summary>The contents of a container changed: what came in and what went out, whatever did it. Posted on the server's tick
/// thread in Pre of the step after the change, at most once per container and step, while somebody subscribes. Since 1.0.0.
/// Capability <c>items.contents</c>.</summary>
/// <remarks>
/// <para>Everything that has an inventory and is no player counts as a container: a chest, a station, a villager, a corpse, the
/// holder of a player storage. A player's own side is <see cref="ItemsReceivedEvent"/>.</para>
/// <para>It is read at the game's own inventory commit, so it does not matter who moved what: a player's drag, quick stack, move
/// all, the area deposit, crafting that takes from the base's chests, a villager, loot the game or a block rolls into it,
/// <see cref="Items.Give(EntityId, ItemId, int, Gear?, GiveOptions, SlotId?)"/> and every other Kiln call. The counts are the net
/// of the whole step: a sort or a split is no change, nor is something taken out and put back in the same step. Loading the
/// world, an area that streams in or out and a container that is taken down are no change either.</para>
/// <para>Before a player's move, and able to stop it: Kiln.Gameplay's <c>ContainerTransferEvent</c>. What one quick stack or
/// move all did, with its two sides: <see cref="InventoryTransferEvent"/>.</para>
/// <para>For your own kind of container only, use <see cref="Items.OnContentsChanged(Guid, Action{ContainerContentsEvent})"/>; for
/// one container, <c>Events.On</c> with an <see cref="EventFilter"/> that names it.</para>
/// </remarks>
[ServerOnly]
public sealed class ContainerContentsEvent : KilnEvent, IEntityEvent
{
    // Kiln runs this when a handler subscribes (Events.StartProducers): from then on a service tick registers or ends the native
    // listener as subscribers come and go.
    static ContainerContentsEvent() => ContainerContents.Start();

    private Guid? _template;
    private bool _templateRead;

    internal ContainerContentsEvent(EntityId container, IReadOnlyList<ItemCount> came, IReadOnlyList<ItemCount> went, EntityId player,
        bool severalPlayers, string? mod, bool incomplete, ulong step)
    {
        Container = container;
        Came = came;
        Went = went;
        Player = player;
        SeveralPlayers = severalPlayers;
        Mod = mod;
        Incomplete = incomplete;
        Step = step;
    }

    /// <summary>The container (the chest itself, never one of its inventory pages).</summary>
    public EntityId Container { get; }

    /// <summary>What came in, one entry per item. Empty when things only went out.</summary>
    public IReadOnlyList<ItemCount> Came { get; }

    /// <summary>What went out, one entry per item. An item is in both lists only for gear: another piece of the same item took
    /// its place.</summary>
    public IReadOnlyList<ItemCount> Went { get; }

    /// <summary>The player who did it, where the game says so: the one whose inventory the items came from or went to, or who
    /// crafted or ordered the move. None when nobody is named (the game, a villager, a mod's own call) and when
    /// <see cref="SeveralPlayers"/>.</summary>
    public EntityId Player { get; }

    /// <summary>More than one player changed it in the same step; <see cref="Player"/> is none then.</summary>
    public bool SeveralPlayers { get; }

    /// <summary>The id of the mod whose Kiln calls alone made the change, "kiln" for Kiln's own work; null when the game had a
    /// part in it or several mods did.</summary>
    public string? Mod { get; }

    /// <summary>Counts may be incomplete when a transaction or container exceeds 512 entries, a discarded stack could not be
    /// counted or a page disappeared during commit. Both lists can be empty. Read the container with <see cref="Items.Read"/>
    /// when the exact number matters.</summary>
    public bool Incomplete { get; }

    /// <summary>The sim step it changed in.</summary>
    public ulong Step { get; }

    /// <summary>The template of the container (its kind; a container block has its own), read when first asked, on the tick
    /// thread; null when the container is gone by now.</summary>
    public Guid? Template
    {
        get
        {
            if (_templateRead) return _template;
            _templateRead = true;
            return _template = ContainerContents.TemplateOf(Container);
        }
    }

    /// <summary>How many of <paramref name="item"/> there are more than before (below 0: fewer).</summary>
    public int NetOf(ItemId item)
    {
        var net = 0;
        foreach (var c in Came)
            if (c.Item == item) net += c.Count;
        foreach (var w in Went)
            if (w.Item == item) net -= w.Count;
        return net;
    }

    /// <summary>Whether <paramref name="entity"/> is the container or the player.</summary>
    public bool Involves(EntityId entity) => !entity.IsNone && (entity == Container || entity == Player);

    /// <summary>The container, what came and went and who, for logs.</summary>
    public override string ToString() =>
        $"{Container}: {(Came.Count > 0 ? "came " + string.Join(", ", Came) : "")}{(Came.Count > 0 && Went.Count > 0 ? "; " : "")}" +
        $"{(Went.Count > 0 ? "went " + string.Join(", ", Went) : "")}{(Player.IsNone ? "" : $", by {Player}")}{(Mod is { } m ? $", by {m}" : "")}";
}

public static partial class Items
{
    /// <summary>True when <see cref="ContainerContentsEvent"/> can be posted here: kiln.items reads the game's inventory commit
    /// on this build (capability <c>items.contents</c>) and has not turned it off. Read live. Since 1.0.0.</summary>
    public static bool ContentsEventsAvailable => !ContainerContents.Failed && Can(Caps.Contents) && ReceivedNative.StatusOf() is { Contents: true };

    /// <summary>Calls <paramref name="handler"/> when the contents of a container of one kind change: the event of
    /// <see cref="ContainerContentsEvent"/>, only for containers with this template. Dispose the result to stop; it stops by
    /// itself when the mod unloads. Subscribe on any thread. A late call after unload subscribes nothing. Since 1.0.0.</summary>
    /// <param name="template">The kind: the template of a container block (its handle's <c>PlacedTemplate</c>; <c>Guid</c> is the item) or of one of the game's
    /// pieces.</param>
    /// <param name="handler">Runs on the tick thread.</param>
    /// <exception cref="ArgumentException"><paramref name="template"/> is empty.</exception>
    [ServerOnly, AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IDisposable OnContentsChanged(Guid template, Action<ContainerContentsEvent> handler) =>
        Events.On("Items.OnContentsChanged", System.Reflection.Assembly.GetCallingAssembly(), handler, () =>
        {
            if (template == Guid.Empty) throw new ArgumentException("a template", nameof(template));
            return new EventFilter { Where = e => e is ContainerContentsEvent c && c.Template == template };
        });
}

/// <summary>The producer of <see cref="ContainerContentsEvent"/>: a native listener exists exactly while someone subscribes.</summary>
internal static unsafe class ContainerContents
{
    private static ulong _listener;
    private static IDisposable? _watch;
    private static volatile bool _failed;
    internal static bool Failed => _failed;

    /// <summary>Tests: a container's template without a game.</summary>
    internal static Func<EntityId, Guid?>? TestTemplate;

    internal static void Start() => _watch ??= ServiceTickAccess.Add("kiln.items contents", Sync);

    internal static Guid? TemplateOf(EntityId container)
    {
        if (TestTemplate is { } test) return test(container);
        try
        {
            return Spawn.Inspect(container)?.Template;
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    internal static void Sync(ulong step)
    {
        var want = Events.HasSubscribers<ContainerContentsEvent>();
        if (want == (_listener != 0) || (want && _failed)) return;
        var t = ReceivedNative.V4;
        if (want)
        {
            ulong handle = 0;
            var rc = t == null ? ItemsNative.Unavailable
                : t->ListenContents(0UL, (uint)sizeof(ReceivedNative.ContentsRow), &OnRows, null, &handle);
            if (rc == ItemsNative.Ok) _listener = handle;
            else
            {
                if (ReceivedNative.T == null) return;  // kiln-items.dll is not there yet: ask again
                _failed = true;  // not retried until a restart: the build has no hook, or it was turned off
                Backend.Current.Log(0, LogLevel.Warn, $"kiln.items: ContainerContentsEvent is off: {(t == null ? "an older kiln-items.dll" : ReceivedNative.StatusOf()?.Detail is { Length: > 0 } d ? d : "items.contents is off on this build")}");
            }
        }
        else
        {
            if (t != null) t->V3.V2.V1.End(_listener);
            _listener = 0;
        }
    }

    internal static void ResetForTests() => (_listener, _failed, TestTemplate) = (0, false, null);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnRows(ReceivedNative.ContentsRow* rows, uint count, void* user)
    {
        try
        {
            if (!Events.HasSubscribers<ContainerContentsEvent>()) return;
            foreach (var e in Of(new ReadOnlySpan<ReceivedNative.ContentsRow>(rows, (int)count), new ItemsReceived.ModNames()))
                Events.Post(e);
        }
        catch
        {
            // never let an exception cross into native code
        }
    }

    /// <summary>The events of one batch: the rows of a container follow each other and make one event.</summary>
    internal static List<ContainerContentsEvent> Of(ReadOnlySpan<ReceivedNative.ContentsRow> rows, ItemsReceived.ModNames mods)
    {
        var events = new List<ContainerContentsEvent>();
        for (var i = 0; i < rows.Length;)
        {
            var first = rows[i];
            var (came, went) = (new List<ItemCount>(), new List<ItemCount>());
            var incomplete = false;
            for (; i < rows.Length && rows[i].Container == first.Container && rows[i].Step == first.Step; i++)
            {
                var r = rows[i];
                incomplete |= (r.Flags & ReceivedNative.ContentsIncomplete) != 0;
                if (r.Came > 0) came.Add(new ItemCount(new ItemId(r.Item), (int)Math.Min(r.Came, int.MaxValue)));
                if (r.Went > 0) went.Add(new ItemCount(new ItemId(r.Item), (int)Math.Min(r.Went, int.MaxValue)));
            }
            var several = (first.Flags & ReceivedNative.ContentsManyPlayers) != 0;
            events.Add(new ContainerContentsEvent(new EntityId(first.Container), came.AsReadOnly(), went.AsReadOnly(),
                several ? default : new EntityId(first.Player), several,
                (first.Flags & ReceivedNative.ContentsByKiln) != 0 ? mods.Of(first.Owner) : null, incomplete, first.Step));
        }
        return events;
    }
}
