// SPDX-License-Identifier: MIT
// Kiln.Gameplay's protection additions (Kiln 0.2.0-dev.31.33, mod API 0.2.30; the admin spec's §3.5): what an interaction's
// host is, the actions that need no interaction (item moves, container actions, Flame Altar actions), and protected
// objects. The native side is kiln.gameplay.protect (ProtectNative.cs, native/services/gameplay/protect.cpp); evidence
// in docs/re/admin-protect.md sections 2 and 3.
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>What an interaction's host is, by Kiln's own rules over the host's template, the same tests Kiln.Stations and
/// Kiln.Bases use (stations; Flame Altars; containers: an inventory whose owner kind is BaseStorage or Unknown and no
/// station; doors and switches: the game's toggle components; beds; portals; NPCs; creatures such as animals).
/// Since mod API 0.2.30.</summary>
/// <remarks>The rules, in order (docs/kiln/services/gameplay.md): a player is <see cref="None"/>; a Flame Altar
/// (BaseIdComponent); an NPC (NpcCommon, NpcSetup, NpcDialog); a creature (Animal, Wildlife); a station (FactoryStation,
/// Crafting); a bed (InteractionAttachment with ComfortProvider category Bed); a portal (TeleportZone,
/// TeleportZoneConnection, PlayerSpawnPoint); a door (InteractionToggle with PathGridInteraction); a switch
/// (InteractionToggle without it); a container (an InventorySetup that is neither a player's nor an NPC's); anything else
/// with an interaction offer is <see cref="Other"/>. A sub-entity with no kind of its own takes its parent's.</remarks>
[Flags]
public enum InteractionKinds : uint
{
    /// <summary>No kind: a player, or an entity with no offer that fits none.</summary>
    None = 0,
    /// <summary>A chest or any other plain container.</summary>
    Container = 0x001,
    /// <summary>A door (NPCs path through it).</summary>
    Door = 0x002,
    /// <summary>A crafting or production station: a workbench, a forge, a kiln.</summary>
    Station = 0x004,
    /// <summary>A Flame Altar.</summary>
    Altar = 0x008,
    /// <summary>A bed.</summary>
    Bed = 0x010,
    /// <summary>A lever, a torch or another toggle that is no door.</summary>
    Switch = 0x020,
    /// <summary>A portal, a fast-travel or spawn point that is no altar.</summary>
    Portal = 0x040,
    /// <summary>A villager.</summary>
    Npc = 0x080,
    /// <summary>An animal or another creature.</summary>
    Creature = 0x100,
    /// <summary>Has an interaction offer and none of the kinds above.</summary>
    Other = 0x8000_0000,
    /// <summary>Every kind.</summary>
    All = 0xFFFF_FFFF,
}

/// <summary>How a <see cref="ContainerTransferEvent"/> moves items (the game's InventoryActionType). Since mod API 0.2.30.</summary>
public enum ContainerTransferHow
{
    /// <summary>One item.</summary>
    One,
    /// <summary>Half the stack.</summary>
    Half,
    /// <summary>The whole stack.</summary>
    All,
    /// <summary>The amount the player chose.</summary>
    Amount,
}

/// <summary>A player moves items between two inventories: a container's and theirs, or two containers (the game's
/// transfer action; a discard is <see cref="ItemTossEvent"/>). Pre, before the game acts; cancel = the action is marked
/// consumed and the game never runs it (a client that predicted the move is corrected by the server's inventory). The
/// game itself does not check that the container was opened (distance and "alive" only for a gift).
/// Since mod API 0.2.30.</summary>
/// <remarks>A protected object (<see cref="GameplayActions.Transfer"/>) or a zone may have refused it before any
/// handler ran: both directions, putting into a protected container and taking out. A move between the player's own
/// inventories (bag, hotbar, equipment) is never refused by zones or objects (it is still posted). Quick stack and move
/// all from a container's window, and moves to the action bar or backpack, are this action too (its flags); a flag
/// move whose type byte is none of the four reports <see cref="ContainerTransferHow.All"/>. Not posted, refused natively
/// by objects and zones: a Destroy of another inventory's stack, and the game's area deposit (a Quick Stack Station)
/// into a protected container (docs/kiln/services/gameplay.md). Capability <c>gameplay.transfer</c>.</remarks>
public sealed class ContainerTransferEvent : GameplayCancelableEvent
{
    static ContainerTransferEvent() => EventProducers.Register(typeof(ContainerTransferEvent), Gameplay.Caps.Transfer,
        () => Gameplay.ProtectPartOff(Gameplay.Caps.Transfer));
    /// <summary>The player who moves the items.</summary>
    public EntityId Player { get; internal init; }
    /// <summary>The entity owning the source inventory (the player, a chest, a station...).</summary>
    public EntityId From { get; internal init; }
    /// <summary>The entity owning the destination inventory.</summary>
    public EntityId To { get; internal init; }
    /// <summary>The source slot, 0-based over <see cref="From"/>'s inventories (8 per inventory page, in the order of its
    /// pages); -1 when the action names no slot.</summary>
    public int FromSlot { get; internal init; }
    /// <summary>The destination slot, as <see cref="FromSlot"/>; -1 when the game picks the slot.</summary>
    public int ToSlot { get; internal init; }
    /// <summary>The item in the source slot (the game's <c>ItemId</c>); 0 if it could not be read.</summary>
    public uint ItemId { get; internal init; }
    /// <summary>The amount the action asks for (the stack's count for One/Half/All as the server sees it).</summary>
    /// <remarks>One: 1; Half: half the stack, rounded up; All: the stack; Amount: the amount the player chose.</remarks>
    public int Count { get; internal init; }
    /// <summary>How the items move.</summary>
    public ContainerTransferHow How { get; internal init; }
    /// <summary>The container side's kind (From when it is not the player, else To).</summary>
    public InteractionKinds Kind { get; internal init; }
}

/// <summary>What a <see cref="ContainerActionEvent"/> does. Since mod API 0.2.30.</summary>
public enum ContainerActionKind
{
    /// <summary>Sort the container.</summary>
    Sort,
    /// <summary>Switch its area deposit (the game's quick-stack target).</summary>
    AreaDeposit,
    /// <summary>Upgrade it to a bigger storage.</summary>
    Upgrade,
}

/// <summary>A player sorts a container, switches its area deposit, or upgrades it to a bigger storage. Pre; cancel as
/// <see cref="ContainerTransferEvent"/>. Since mod API 0.2.30.</summary>
/// <remarks>Protected objects and zones refuse it with <see cref="GameplayActions.Transfer"/>. Capability
/// <c>gameplay.container_ops</c>.</remarks>
public sealed class ContainerActionEvent : GameplayCancelableEvent
{
    static ContainerActionEvent() => EventProducers.Register(typeof(ContainerActionEvent), Gameplay.Caps.ContainerOps,
        () => Gameplay.ProtectPartOff(Gameplay.Caps.ContainerOps));
    /// <summary>The player.</summary>
    public EntityId Player { get; internal init; }
    /// <summary>The container.</summary>
    public EntityId Container { get; internal init; }
    /// <summary>What the player does.</summary>
    public ContainerActionKind Action { get; internal init; }
    /// <summary>AreaDeposit: the new state.</summary>
    public bool Enable { get; internal init; }
}

/// <summary>A Flame Altar action (the game's FlameAltarActionType). Since mod API 0.2.30.</summary>
public enum AltarAction
{
    /// <summary>Abandon the base.</summary>
    Abandon,
    /// <summary>Reclaim an abandoned base.</summary>
    Reclaim,
    /// <summary>Remove the water in the base.</summary>
    RemoveWater,
    /// <summary>Make the altar the player's preferred spawn altar.</summary>
    SetAsSpawn,
}

/// <summary>A player's Flame Altar action (the altar menu). Pre; cancel = the action is marked consumed. The game itself
/// asks only for the user group's CanExtendBase. Since mod API 0.2.30.</summary>
/// <remarks>Protected objects and zones refuse it with <see cref="GameplayActions.Altar"/>. Capability
/// <c>gameplay.altar_actions</c>.</remarks>
public sealed class AltarActionEvent : GameplayCancelableEvent
{
    static AltarActionEvent() => EventProducers.Register(typeof(AltarActionEvent), Gameplay.Caps.AltarActions,
        () => Gameplay.ProtectPartOff(Gameplay.Caps.AltarActions));
    /// <summary>The player.</summary>
    public EntityId Player { get; internal init; }
    /// <summary>The Flame Altar (the game's base entity).</summary>
    public EntityId Altar { get; internal init; }
    /// <summary>What the player does.</summary>
    public AltarAction Action { get; internal init; }
    /// <summary>Where the altar is; null when it has no position.</summary>
    public WorldPosition? Position { get; internal init; }
}

/// <summary>One protected object: a chest, door, station, altar, bed, switch... Players not allowed are refused the
/// denied actions on it, natively, before any handler (the event arrives canceled, with <c>DeniedByObject</c> set to the
/// protection's id). Since mod API 0.2.30.</summary>
/// <remarks><see cref="GameplayActions.Craft"/> may be denied too: crafts at a protected station. A station whose
/// <see cref="GameplayActions.Interact"/> is denied refuses crafts at it as well (a craft takes from the base's storage
/// chests without any transfer action).</remarks>
public sealed record ProtectedObject
{
    /// <summary>The entity (not a player).</summary>
    public required EntityId Entity { get; init; }
    /// <summary>Interact, Loot, Transfer, Break (dismantle or pick up this prop) and Altar are meaningful here.</summary>
    public GameplayActions Deny { get; init; } = GameplayActions.Interact | GameplayActions.Loot | GameplayActions.Transfer | GameplayActions.Break;
    /// <summary>SteamID64s of the players allowed (the owners).</summary>
    public IReadOnlyCollection<ulong> AllowedSteamIds { get; init; } = [];
    /// <summary>Players with the game's admin bit are allowed too.</summary>
    public bool AllowAdmins { get; init; } = true;
    /// <summary>Transfer only: the slots that are protected (0-based in the container's inventory); null = all.</summary>
    /// <remarks>A move that touches only other slots goes through; a move into the container where the game picks the
    /// slot counts as touching protected slots.</remarks>
    public IReadOnlyCollection<int>? Slots { get; init; }
    /// <summary>The protection's name, as <see cref="GameplayCancelableEvent.ObjectName"/> reports it.</summary>
    public string Name { get; init; } = "";
}

/// <summary>A registered object protection. Dispose (or unload the mod that added it) to remove it. Since mod API 0.2.30.</summary>
public sealed class ObjectProtectionHandle : IDisposable
{
    internal ObjectProtectionHandle(uint id, ProtectedObject value, ModContext? owner)
    {
        Id = id;
        Object = value;
        Owner = owner;
    }

    /// <summary>The protection's id, as <see cref="GameplayCancelableEvent.DeniedByObject"/> reports it.</summary>
    public uint Id { get; }

    /// <summary>The protection as it is registered now (<see cref="Update"/> replaces it).</summary>
    public ProtectedObject Object { get; private set; }

    internal ModContext? Owner { get; }
    internal bool Removed { get; private set; }

    /// <summary>A handle that never was registered (a late call): inactive; Update and Dispose do nothing.</summary>
    internal bool Inert { get; private init; }

    internal static ObjectProtectionHandle Never(ProtectedObject value) => new(0, value, null) { Removed = true, Inert = true };

    /// <summary>False once the entity is gone (destroyed, or the world ended); the handle stays until disposed.</summary>
    /// <remarks>Checked every 25 steps: an entity destroyed and its id taken again by another object of the same template
    /// within that time is not noticed (entity ids carry no generation); a mod that knows the object went (a
    /// <see cref="EntityLeaveLevelEvent"/>) disposes the handle itself.</remarks>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly]
    public bool Active
    {
        get
        {
            Services.RequireTickThread("ObjectProtectionHandle.Active");
            return !Removed && Gameplay.ObjectActive(Id);
        }
    }

    /// <summary>Replaces the protection (the same entity rules as <see cref="Gameplay.ProtectObject"/>); an inactive
    /// protection becomes active again if its entity exists. Tick thread.</summary>
    /// <exception cref="ArgumentException">Not an entity, or a player.</exception>
    /// <exception cref="ObjectDisposedException">The handle was disposed.</exception>
    [TickThreadOnly]
    public void Update(ProtectedObject value)
    {
        Gameplay.UpdateObject(this, value);
        Object = value;
    }

    /// <summary>Removes the protection. Calling it again does nothing.</summary>
    public void Dispose() => Gameplay.RemoveObject(this);

    internal void MarkRemoved() => Removed = true;
}

public static unsafe partial class Gameplay
{
    private static readonly Dictionary<uint, ObjectProtectionHandle> ObjectsById = new();

    private const GameplayActions ObjectActions = GameplayActions.Interact | GameplayActions.Loot | GameplayActions.Transfer |
                                                  GameplayActions.Break | GameplayActions.Altar | GameplayActions.Craft |
                                                  GameplayActions.Station;

    /// <summary>Protects one object (per mod; ends at unload or Dispose). A prop comes back with a new entity id after a
    /// restart: find it again (Spawn.Find by template near its position) and protect it again. Since mod API 0.2.30.</summary>
    /// <exception cref="ArgumentException">Not an entity, or a player.</exception>
    /// <exception cref="KilnUnavailableException">Object protection is off here (<c>gameplay.objects</c>), or
    /// <see cref="GameplayActions.Break"/> is denied and the building hooks are not in (<c>gameplay.build_hooks</c>,
    /// as for a zone).</exception>
    [TickThreadOnly]
    [RequiresCapability(Caps.Objects)]
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static ObjectProtectionHandle ProtectObject(ProtectedObject value)
    {
        ArgumentNullException.ThrowIfNull(value);
        const string api = "Gameplay.ProtectObject";
        if (!ModContext.TryCallerOrRetired(api, System.Reflection.Assembly.GetCallingAssembly(), out var mod))
            return ObjectProtectionHandle.Never(value);
        Validate(value, "Gameplay.ProtectObject");
        var t = RequireProtect("Gameplay.ProtectObject");
        Services.RequireTickThread("Gameplay.ProtectObject");
        if (mod is not null && ModContext.LateCall(api, mod)) return ObjectProtectionHandle.Never(value);
        var ids = new uint[1];
        var rc = WithNative(value, o =>
        {
            fixed (uint* pid = ids) return t->ObjectAdd(mod?.Owner ?? 0, o, pid);
        });
        CheckObject(rc, value, "Gameplay.ProtectObject");
        var id = ids[0];
        var h = new ObjectProtectionHandle(id, value, mod);
        lock (Gate)
        {
            ObjectsById[id] = h;
            if (mod is null || Watch(mod)) return h;
        }
        RemoveObject(h);  // it unloaded meanwhile
        return h;
    }

    /// <summary>The protections of every mod now.</summary>
    [TickThreadOnly]
    public static IReadOnlyList<ObjectProtectionHandle> ProtectedObjects
    {
        get
        {
            Used();
            lock (Gate) return ObjectsById.Values.ToArray();
        }
    }

    /// <summary>What an entity is for interactions (one flag; None for a player or an entity with no offers).</summary>
    /// <exception cref="KilnUnavailableException">Host kinds are off here (<c>gameplay.kinds</c>).</exception>
    [TickThreadOnly]
    [RequiresCapability(Caps.Kinds)]
    public static InteractionKinds KindOf(EntityId entity)
    {
        var t = RequireProtect("Gameplay.KindOf");
        Services.RequireTickThread("Gameplay.KindOf");
        if (ProtectNative.Read() is not { Kinds: not 0 })
            throw Unavailable(Caps.Kinds, "Gameplay.KindOf: host kinds are off on this game build");
        return entity.IsNone ? InteractionKinds.None : (InteractionKinds)t->KindOf(entity.Value);
    }

    // ---- internals ----

    internal static string ObjectName(uint id)
    {
        lock (Gate) return ObjectsById.TryGetValue(id, out var h) ? h.Object.Name : "";
    }

    /// <summary>Would <paramref name="action"/> (one flag) by <paramref name="player"/> on the host entity be refused, as
    /// kiln.gameplay refuses an interaction with it: a protected object first, then the zones at the host (kiln.gameplay.protect
    /// host_denies, since 0.2.0-dev.32.17). False where the native side is older or absent. Tick thread. Kiln.Blocks' station buttons.</summary>
    internal static bool HostDenied(EntityId player, EntityId host, GameplayActions action, out uint objectId, out uint zoneId)
    {
        objectId = zoneId = 0;
        var t = ProtectNative.T;
        if (t == null || !ProtectNative.Has(t, &t->HostDenies) || t->HostDenies == null) return false;
        uint o = 0, z = 0;
        var denied = t->HostDenies(player.Value, host.Value, (uint)action, &o, &z) != 0;
        objectId = o;
        zoneId = z;
        return denied;
    }

    /// <summary>The flags of <paramref name="actions"/> some zone or protected object denies now (kiln.gameplay.protect
    /// denies_any, since 0.2.0-dev.32.17; None where the native side is older or absent). Tick thread.</summary>
    internal static GameplayActions ProtectionDenies(GameplayActions actions)
    {
        var t = ProtectNative.T;
        if (t == null || !ProtectNative.Has(t, &t->DeniesAny) || t->DeniesAny == null) return GameplayActions.None;
        return (GameplayActions)t->DeniesAny((uint)actions);
    }

    internal static bool ObjectActive(uint id)
    {
        var t = ProtectNative.T;
        return t != null && t->ObjectActive(id) != 0;
    }

    internal static void UpdateObject(ObjectProtectionHandle h, ProtectedObject value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (h.Inert) return;
        if (h.Removed) throw new ObjectDisposedException(nameof(ObjectProtectionHandle));
        Validate(value, "ObjectProtectionHandle.Update");
        var t = RequireProtect("ObjectProtectionHandle.Update");
        Services.RequireTickThread("ObjectProtectionHandle.Update");
        CheckObject(WithNative(value, o => t->ObjectUpdate(h.Id, o)), value, "ObjectProtectionHandle.Update");
    }

    internal static void RemoveObject(ObjectProtectionHandle h)
    {
        if (h.Removed) return;
        h.MarkRemoved();
        lock (Gate) ObjectsById.Remove(h.Id);
        var t = ProtectNative.T;
        if (t != null) t->ObjectRemove(h.Id);
    }

    private static void RetireObjects(ModContext mod)
    {
        List<ObjectProtectionHandle> drop;
        lock (Gate) drop = ObjectsById.Values.Where(o => ReferenceEquals(o.Owner, mod)).ToList();
        foreach (var o in drop) RemoveObject(o);
    }

    private static void Validate(ProtectedObject value, string api)
    {
        if (value.Entity.IsNone || value.Entity.IsPlayer)
            throw new ArgumentException($"{api}: {value.Entity} is not an entity that can be protected (a player, or none)", nameof(value));
        if (value.Deny == GameplayActions.None || (value.Deny & ~ObjectActions) != 0)
            throw new ArgumentException($"{api}: an object can deny Interact, Loot, Transfer, Break, Altar, Craft and Station (got {value.Deny})", nameof(value));
        if (value.Slots is { } s && s.Any(x => x is < 0 or > 127))
            throw new ArgumentException($"{api}: a slot is 0 to 127", nameof(value));
    }

    private static ProtectNative.Table* RequireProtect(string api)
    {
        Used();
        var t = ProtectNative.T;
        if (t == null) throw Unavailable(Caps.Objects, $"{api}: kiln.gameplay.protect is not loaded (a kiln-gameplay.dll older than 0.2.0-dev.31.33)");
        return t;
    }

    private static KilnUnavailableException Unavailable(string row, string detail)
    {
        Rows.Ensure();
        return ServiceCaps.Unavailable(row, detail);
    }

    private static void CheckObject(int rc, ProtectedObject value, string api)
    {
        switch (rc)
        {
            case ProtectNative.Ok: return;
            case ProtectNative.ErrNotFound: throw new ArgumentException($"{api}: no entity {value.Entity} in the world now", nameof(value));
            case ProtectNative.ErrInvalidArgument: throw new ArgumentException($"{api}: the protection was refused (invalid argument)", nameof(value));
            case ProtectNative.ErrBufferTooSmall: throw new InvalidOperationException($"{api}: {4096} objects are protected already");
            case ProtectNative.ErrWrongThread: throw new InvalidOperationException($"{api} must be called on the tick thread");
            case ProtectNative.ErrUnavailable when (value.Deny & GameplayActions.Break) != 0 && ProtectNative.Read() is { Objects: not 0 }:
                throw Unavailable("gameplay.build_hooks", $"{api}: denying Break needs the building hooks: " +
                                                          Capabilities.Get("gameplay.build_hooks").ReasonText);
            case ProtectNative.ErrUnavailable: throw Unavailable(Caps.Objects, $"{api}: object protection is off on this game build");
            default: throw new InvalidOperationException($"{api} failed (kiln error {rc})");
        }
    }

    private delegate int ObjectCall(ProtectNative.Object* o);

    private static int WithNative(ProtectedObject value, ObjectCall call)
    {
        var ids = value.AllowedSteamIds.ToArray();
        var slots = value.Slots?.Select(x => (uint)x).ToArray() ?? [];
        var name = System.Text.Encoding.UTF8.GetBytes(value.Name ?? "");
        fixed (ulong* pIds = ids)
        fixed (uint* pSlots = slots)
        fixed (byte* pName = name)
        {
            ProtectNative.Object o = default;
            o.Size = (uint)sizeof(ProtectNative.Object);
            o.Entity = value.Entity.Value;
            o.Deny = (uint)value.Deny;
            o.Flags = value.AllowAdmins ? ProtectNative.AllowAdmins : 0;
            o.Allowed = pIds;
            o.AllowedCount = (uint)ids.Length;
            o.Slots = pSlots;
            o.SlotCount = (uint)slots.Length;
            o.Name = new NativeStr { Ptr = pName, Len = (nuint)name.Length };
            return call(&o);
        }
    }

    // Zones: a deny Kiln 0.2.29 did not have, or a kinds limit, needs kiln.gameplay.protect (and its part on this build).
    private static void CheckZoneParts(ProtectionZone zone, string api)
    {
        if ((zone.Deny & GameplayActions.Transfer) != 0 && ProtectPartOff(Caps.Transfer) is { } t)
            throw Unavailable(Caps.Transfer, $"{api}: {t}");
        if ((zone.Deny & GameplayActions.Altar) != 0 && ProtectPartOff(Caps.AltarActions) is { } a)
            throw Unavailable(Caps.AltarActions, $"{api}: {a}");
        if (zone.Kinds != InteractionKinds.All && ProtectPartOff(Caps.Kinds) is { } k)
            throw Unavailable(Caps.Kinds, $"{api}: {k}");
        if (zone.Overlap == ZoneOverlap.SmallestWins && ProtectPartOff(Caps.ZoneOverlap) is { } o)
            throw Unavailable(Caps.ZoneOverlap, $"{api}: {o}");
        if (zone.Overlap is not (ZoneOverlap.Combine or ZoneOverlap.SmallestWins))
            throw new ArgumentException($"{api}: unknown overlap {zone.Overlap}", nameof(zone));
        if (zone.Deny == GameplayActions.None && zone.Overlap != ZoneOverlap.SmallestWins)
            throw new ArgumentException($"{api}: a zone that denies nothing must be ZoneOverlap.SmallestWins (it then lifts the denies of the bigger SmallestWins zones around it)", nameof(zone));
    }

    private static void ApplyZoneKinds(uint id, ProtectionZone zone)
    {
        var t = ProtectNative.T;
        if (t == null) return;  // CheckZoneParts refused a kinds limit already
        t->ZoneKinds(id, (uint)zone.Kinds);
    }

    // Why a part of kiln.gameplay.protect cannot work here, or null.
    internal static string? ProtectPartOff(string row)
    {
        if (ProtectNative.Read() is not { } s) return "kiln.gameplay.protect is not loaded (a kiln-gameplay.dll older than 0.2.0-dev.31.33)";
        var on = row switch
        {
            Caps.Transfer => s.Transfer != 0,
            Caps.ContainerOps => s.ContainerOps != 0,
            Caps.AltarActions => s.AltarActions != 0,
            Caps.Kinds => s.Kinds != 0,
            Caps.Objects => s.Objects != 0,
            Caps.ZoneOverlap => s.RankedZones != 0,
            _ => false,
        };
        if (on) return null;
        if (row == Caps.ZoneOverlap) return "this kiln-gameplay.dll does not resolve zone overlaps (older than 0.2.0-dev.32.16)";
        var why = ProtectNative.Reason(s);
        return why.Length > 0 ? why : $"{row} is off on this game build";
    }
}
