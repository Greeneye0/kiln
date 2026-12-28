// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>Shape of a <see cref="ProtectionZone"/>.</summary>
public enum ZoneShape
{
    /// <summary><see cref="ProtectionZone.Center"/> + <see cref="ProtectionZone.Radius"/>.</summary>
    Sphere = 0,
    /// <summary>Circle of <see cref="ProtectionZone.Radius"/> around the centre's x/z, from MinY to MaxY.</summary>
    Cylinder = 1,
    /// <summary><see cref="ProtectionZone.Min"/> .. <see cref="ProtectionZone.Max"/>.</summary>
    Box = 2,
}

/// <summary>How a <see cref="ProtectionZone"/> combines with the zones it overlaps. Since 0.2.0-dev.32.16.</summary>
public enum ZoneOverlap
{
    /// <summary>The zone denies wherever it holds, whatever other zones there say (every zone before 0.2.0-dev.32.16).</summary>
    Combine = 0,
    /// <summary>Of the <see cref="SmallestWins"/> zones that hold a position (every mod's), only the one with the smallest
    /// volume decides there, whatever it denies; of two the same size, the newer one. A small zone inside a big one so lifts
    /// the big one's denies, and may deny nothing at all (<see cref="GameplayActions.None"/>). <see cref="Combine"/> zones
    /// still deny inside it. Capability <c>gameplay.zone_overlap</c>.</summary>
    SmallestWins = 1,
}

/// <summary>A protected area: the listed actions are refused to every player who is not allowed. The game's own
/// building, terraforming and spawning code asks the zone table synchronously (no mod code can run there); crafting,
/// interaction and loot requests are checked in Pre before the game reads them.</summary>
public sealed record ProtectionZone
{
    /// <summary>The zone's name, as <see cref="GameplayCancelableEvent.ZoneName"/> reports it.</summary>
    public string Name { get; init; } = "";
    /// <summary>The actions refused to players who are not allowed in the zone (default: build, break, terraform,
    /// interact, loot).</summary>
    public GameplayActions Deny { get; init; } = GameplayActions.Build | GameplayActions.Break | GameplayActions.Terraform |
                                                  GameplayActions.Interact | GameplayActions.Loot;
    /// <summary>The zone's shape (default <see cref="ZoneShape.Sphere"/>).</summary>
    public ZoneShape Shape { get; init; } = ZoneShape.Sphere;
    /// <summary>The centre of a sphere or a cylinder.</summary>
    public WorldPosition Center { get; init; }
    /// <summary>The radius of a sphere or a cylinder, in metres (default 16).</summary>
    public double Radius { get; init; } = 16;
    /// <summary>The lowest corner of a box (the lowest height of a cylinder).</summary>
    public WorldPosition Min { get; init; }
    /// <summary>The highest corner of a box (the highest height of a cylinder).</summary>
    public WorldPosition Max { get; init; }
    /// <summary>Cylinder height range (sets Min.Y / Max.Y).</summary>
    public double MinY { get => Min.Y; init => Min = Min with { Y = value }; }
    /// <summary>The top of a cylinder (sets Max.Y); see <see cref="MinY"/>.</summary>
    public double MaxY { get => Max.Y; init => Max = Max with { Y = value }; }
    /// <summary>SteamID64s of the players allowed in the zone (the owners).</summary>
    public IReadOnlyCollection<ulong> AllowedSteamIds { get; init; } = [];
    /// <summary>Players with the game's admin bit are allowed too.</summary>
    public bool AllowAdmins { get; init; } = true;
    /// <summary>Which hosts the zone's Interact, Loot and Transfer denies cover (default all). Since mod API 0.2.30.</summary>
    public InteractionKinds Kinds { get; init; } = InteractionKinds.All;
    /// <summary>How the zone combines with the zones it overlaps (default <see cref="ZoneOverlap.Combine"/>, as before). A
    /// <see cref="ZoneOverlap.SmallestWins"/> zone may have <see cref="Deny"/> = <see cref="GameplayActions.None"/>. Since
    /// 0.2.0-dev.32.16; needs capability <c>gameplay.zone_overlap</c>.</summary>
    public ZoneOverlap Overlap { get; init; } = ZoneOverlap.Combine;

    /// <summary>True when <paramref name="p"/> is inside the zone's shape.</summary>
    public bool Contains(WorldPosition p) => Shape switch
    {
        ZoneShape.Sphere => p.DistanceTo(Center) <= Radius,
        ZoneShape.Cylinder => Math.Sqrt((p.X - Center.X) * (p.X - Center.X) + (p.Z - Center.Z) * (p.Z - Center.Z)) <= Radius &&
                              p.Y >= Min.Y && p.Y <= Max.Y,
        _ => p.X >= Min.X && p.X <= Max.X && p.Y >= Min.Y && p.Y <= Max.Y && p.Z >= Min.Z && p.Z <= Max.Z,
    };
}

/// <summary>A registered zone. Dispose (or unload the mod that added it) to remove it.</summary>
public sealed class ZoneHandle : IDisposable
{
    internal ZoneHandle(uint id, ProtectionZone zone, ModContext? owner)
    {
        Id = id;
        Zone = zone;
        Owner = owner;
    }

    /// <summary>The zone's id, as <see cref="GameplayCancelableEvent.DeniedByZone"/> reports it.</summary>
    public uint Id { get; }
    /// <summary>The zone as it is registered now (<see cref="Update"/> replaces it).</summary>
    public ProtectionZone Zone { get; internal set; }
    internal ModContext? Owner { get; }
    /// <summary>True until the zone is removed.</summary>
    public bool Active { get; internal set; } = true;

    /// <summary>Replaces the zone's shape, actions and owners. Tick thread.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gameplay")]
    public void Update(ProtectionZone zone) => Gameplay.UpdateZone(this, zone);

    /// <summary>Removes the zone. Calling it again does nothing.</summary>
    public void Dispose() => Gameplay.RemoveZone(this);

    /// <summary>A handle that never was registered (a late call): inactive; Update and Dispose do nothing.</summary>
    internal bool Inert { get; private init; }
    internal static ZoneHandle Never(ProtectionZone zone) => new(0, zone, null) { Active = false, Inert = true };
}

/// <summary>A recipe of the game's recipe registry. Inputs with item 0 are category inputs ("any wood").</summary>
/// <param name="Id">The recipe's id.</param>
/// <param name="Workshop">The id of the workshop (station) that crafts it.</param>
/// <param name="Inputs">What a craft takes.</param>
/// <param name="Outputs">What a craft makes.</param>
/// <param name="Duration">How long a craft takes.</param>
/// <param name="RequiredProps">A bit mask of the crafting props that must be near the station (a bit per prop in the
/// game's table of crafting props).</param>
public sealed record GameplayRecipe(uint Id, uint Workshop, IReadOnlyList<GameplayItemStack> Inputs,
    IReadOnlyList<GameplayItemStack> Outputs, TimeSpan Duration, ulong RequiredProps)
{
    /// <summary>True when an input is a category (item 0: "any wood") rather than one item.</summary>
    public bool HasCategoryInputs => Inputs.Any(i => i.ItemId == 0);
}

/// <summary>Native status of kiln.gameplay.</summary>
/// <param name="Intercept">True when pending events are read in Pre.</param>
/// <param name="Inject">True when <see cref="Gameplay.Inject"/> works: Kiln's program is registered and the game's
/// emitter was found.</param>
/// <param name="CraftHook">True when the craft core is hooked.</param>
/// <param name="BuildHooks">True when the building core is hooked.</param>
/// <param name="TerraformHook">True when the terraforming impact is hooked.</param>
/// <param name="SpawnHook">True when the random spawners' spawn is hooked.</param>
/// <param name="Teleports">True when Teleport components are watched.</param>
/// <param name="WorldRunning">True when a server world is stepping.</param>
/// <param name="Zones">How many protection zones are registered.</param>
/// <param name="Subscribers">How many event subscriptions there are.</param>
/// <param name="Steps">How many Pre passes read pending events.</param>
/// <param name="EventsSeen">How many pending records were read (all types).</param>
/// <param name="Dispatched">How many events were handed to subscribers.</param>
/// <param name="Canceled">How many Pre events were neutralized.</param>
/// <param name="Denied">How many hook operations zones refused.</param>
/// <param name="HookRecords">How many hook records were reported in Post.</param>
public sealed record GameplayStatus(bool Intercept, bool Inject, bool CraftHook, bool BuildHooks, bool TerraformHook,
    bool SpawnHook, bool Teleports, bool WorldRunning, int Zones, int Subscribers, ulong Steps, ulong EventsSeen,
    ulong Dispatched, ulong Canceled, ulong Denied, ulong HookRecords)
{
    /// <summary>createEntity / destroyEntity are hooked (entity lifecycle events work).</summary>
    public bool EntityHooks { get; init; }
    /// <summary>Categories reported now.</summary>
    public EntityCategories EntityCategories { get; init; }
    /// <summary>Entity creations reported so far.</summary>
    public ulong EntitiesJoined { get; init; }
    /// <summary>Entity destructions reported so far.</summary>
    public ulong EntitiesLeft { get; init; }
    /// <summary>Creations/destructions the hooks saw outside the categories.</summary>
    public ulong EntitiesFiltered { get; init; }
    /// <summary>Discard actions (<see cref="ItemTossEvent"/>) are read on this build.</summary>
    public bool Discard { get; init; }
    /// <summary>Discard actions read so far.</summary>
    public ulong DiscardsSeen { get; init; }
    /// <summary>Discard actions canceled so far.</summary>
    public ulong DiscardsCanceled { get; init; }
}

/// <summary>kiln.gameplay: player/world interaction events and protection zones.</summary>
/// <remarks>
/// The events (<see cref="CraftEvent"/>, <see cref="InteractEvent"/>, <see cref="BuildEvent"/>, ...) are posted on
/// Kiln's bus (<see cref="Events"/>) once this assembly is active: it activates itself the first time any of its code
/// runs (creating an event, calling <see cref="Gameplay"/>). A mod that only declares <c>[Subscribe]</c> handlers should
/// call <see cref="Enable"/> in <c>OnLoad</c>.
/// <para>Server side only. Capabilities (<see cref="Capabilities"/>): <c>kiln.gameplay</c> (the service is here), its
/// sigdb features (<c>gameplay.emit</c>, <c>gameplay.recipes</c>, <c>gameplay.spawn</c>, ...), and Kiln.Gameplay's own
/// rows <c>gameplay.entity_events</c> (<see cref="EntityEventsAvailable"/>) and <c>gameplay.spawn_replace</c>
/// (<see cref="ReplaceNaturalSpawns"/>). A member that needs one that is off throws
/// <see cref="KilnUnavailableException"/> naming it (a <see cref="NotSupportedException"/>, as before).</para>
/// </remarks>
[ServerOnly]
public static unsafe partial class Gameplay
{
    private const int Ok = 0;
    private static int _listening;
    private static ulong _handle;
    private static readonly object Gate = new();
    private static readonly Dictionary<uint, ZoneHandle> ZonesById = new();
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);

    /// <summary>True when the native service is loaded on this game build (capability <c>kiln.gameplay</c>).</summary>
    [AnyThread]
    public static bool Available
    {
        // a block with one return: the analyzers' guard table reads the returned terms (KILN121 takes this property as
        // asking kiln.gameplay), which a call wrapped around them would hide
        get { Used(); return GameplayNative.T != null; }
    }

    /// <summary>Makes sure the native service delivers events to the bus. Safe to call often.</summary>
    public static bool Enable() => EnsureListener();

#pragma warning disable CA2255 // a service assembly activates itself on first use, as Kiln.Combat does
    // Kiln's first service tick loads this assembly for its capability rows (GameplayStartup): that is not a use, so the
    // listener (and with it the game actions a handler can cancel) waits for one (ServiceUse).
    [ModuleInitializer]
    internal static void ModuleInit() => ServiceUse.Start(typeof(Gameplay).Assembly, "kiln.gameplay", static () => EnsureListener());

    /// <summary>The service's state, or null when the native service is not loaded.</summary>
    [AnyThread]
    public static GameplayStatus? Status
    {
        get
        {
            Used();
            var t = GameplayNative.T;
            if (t == null) return null;
            GameplayNative.Status s = default;
            s.Size = (uint)sizeof(GameplayNative.Status);
            if (t->Status(&s) != Ok) return null;
            var full = s.Size >= (uint)Marshal.OffsetOf<GameplayNative.Status>(nameof(GameplayNative.Status.BuildHookState));
            return new GameplayStatus(s.Intercept != 0, s.Emit != 0, s.CraftHook != 0, s.BuildHooks != 0,
                s.TerraformHook != 0, s.SpawnHook != 0, s.Teleport != 0, s.World != 0, (int)s.Zones, (int)s.Subscribers,
                s.Steps, s.EventsSeen, s.Dispatched, s.Canceled, s.Denied, s.HookRecords)
            {
                EntityHooks = full && s.EntityHooks != 0,
                EntityCategories = full ? (EntityCategories)s.EntityCategories : EntityCategories.None,
                EntitiesJoined = full ? s.EntitiesJoined : 0,
                EntitiesLeft = full ? s.EntitiesLeft : 0,
                EntitiesFiltered = full ? s.EntitiesFiltered : 0,
                Discard = full && s.DiscardOn != 0,
                DiscardsSeen = full ? s.DiscardsSeen : 0,
                DiscardsCanceled = full ? s.DiscardsCanceled : 0,
            };
        }
    }

    // ------------------------------------------------------------------------------------------------ zones ----

    /// <summary>Adds a protection zone, owned by the calling mod (removed when it unloads). Tick thread.</summary>
    /// <exception cref="KilnUnavailableException">A build/break deny cannot be enforced yet. Names
    /// <c>gameplay.build_hooks</c>; a request first made during a running world waits for checked installation at safe Pre ticks.
    /// The zone is not stored and no deny bits are silently removed.</exception>
    [TickThreadOnly]
    [RequiresCapability("kiln.gameplay")]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static ZoneHandle Protect(ProtectionZone zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        const string api = "Gameplay.Protect";
        if (!ModContext.TryCallerOrRetired(api, System.Reflection.Assembly.GetCallingAssembly(), out var mod)) return ZoneHandle.Never(zone);
        var t = Require();
        Services.RequireTickThread("Gameplay.Protect");
        CheckZoneParts(zone, "Gameplay.Protect");
        if (mod is not null && ModContext.LateCall(api, mod)) return ZoneHandle.Never(zone);
        var ids = new uint[1];
        var rc = WithNative(zone, z =>
        {
            fixed (uint* pid = ids) return t->ZoneAdd(mod?.Owner ?? 0, z, pid);
        });
        var id = ids[0];
        CheckBuildProtection(rc, zone);
        if (rc != Ok) throw new ArgumentException($"Gameplay.Protect: the zone was refused (kiln error {rc})", nameof(zone));
        if (zone.Kinds != InteractionKinds.All) ApplyZoneKinds(id, zone);
        var h = new ZoneHandle(id, zone, mod);
        lock (Gate)
        {
            ZonesById[id] = h;
            if (mod is null || Watch(mod)) return h;
        }
        RemoveZone(h);  // it unloaded meanwhile
        return h;
    }

    /// <summary>Zones registered through this assembly.</summary>
    public static IReadOnlyList<ZoneHandle> Zones
    {
        get
        {
            Used();
            lock (Gate) return ZonesById.Values.ToArray();
        }
    }

    /// <summary>Would <paramref name="action"/> by <paramref name="player"/> at <paramref name="position"/> be denied
    /// by a zone? Uses the player list of the last step. Tick thread.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gameplay")]
    public static bool IsDenied(EntityId player, WorldPosition position, GameplayActions action, out uint zoneId)
    {
        var t = Require();
        uint z = 0;
        var denied = t->ZoneDenies(player.Value, GameplayNative.Vec3.From(position), (uint)action, &z) != 0;
        zoneId = z;
        return denied;
    }

    /// <summary>The actor of something no player did: an explosion without an owner, a creature's terrain damage, a
    /// barrel, a meteor. No zone allows it, so every zone that denies the action refuses it. Pass it to
    /// <see cref="IsDenied(EntityId, WorldPosition, GameplayActions, out uint)"/> or <see cref="IsDeniedInSphere"/>
    /// (<see cref="EntityId.None"/> and other entities that are no player are never refused). Since 0.2.0-dev.32.37,
    /// when kiln.gameplay's own terraforming check began to refuse such terraforming too.</summary>
    public static readonly EntityId Unowned = new(uint.MaxValue);

    /// <summary>Would <paramref name="action"/> by <paramref name="actor"/> be denied anywhere in the sphere of
    /// <paramref name="radius"/> metres around <paramref name="center"/>? The first zone that denies it there (touching
    /// counts) is <paramref name="zoneId"/>; a radius that is not a positive number cannot be checked: true, zone 0.
    /// "Smallest wins" zones lift a deny only when the whole sphere lies inside the smaller zone. The actor is a player
    /// or <see cref="Unowned"/>. Kiln's own terraforming check (an explosion's crater, Terrain.Damage) asks exactly this.
    /// Tick thread. Since 0.2.0-dev.32.37.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gameplay")]
    public static bool IsDeniedInSphere(EntityId actor, WorldPosition center, double radius, GameplayActions action, out uint zoneId)
    {
        var t = Require();
        var sphere = GameplayNative.ZoneDeniesSphere(t);
        if (sphere == null) throw ServiceCaps.Unavailable(Caps.Service, "this kiln.gameplay predates the sphere zone check (0.2.0-dev.32.16)");
        uint z = 0;
        var denied = sphere(actor.Value, GameplayNative.Vec3.From(center), radius, (uint)action, &z) != 0;
        zoneId = z;
        return denied;
    }

    // kiln.gameplay's exact box check (kiln.internal.zone_box) for Kiln.Build's water and site checks: the zone that
    // denies `actor` one of `actions` somewhere in the box, edges included; 0 = none; uint.MaxValue = too intricate to
    // decide, so refuse. Tick thread.
    internal static uint ZoneInBox(EntityId actor, WorldPosition low, WorldPosition high, GameplayActions actions)
    {
        var t = (GameplayNative.ZoneBoxTable*)Backend.Current.Service("kiln.internal.zone_box", 1);
        if (t == null || t->Header.Version != 1 || t->Header.Size < sizeof(GameplayNative.ZoneBoxTable) || t->Check == null)
        {
            Rows.Ensure();
            throw ServiceCaps.Unavailable(Caps.Service, "protection-zone checks unavailable");
        }
        return t->Check(actor.Value, GameplayNative.Vec3.From(low), GameplayNative.Vec3.From(high), (uint)actions);
    }

    /// <summary>Kiln's zones let impact entity <paramref name="impact"/> terraform for <paramref name="steps"/> steps (0
    /// ends it): Terrain.Damage and Explosions with RespectKilnZones false. Null, else why not. Tick thread.</summary>
    internal static string? ExemptTerraform(EntityId impact, int steps)
    {
        var t = Require();
        var exempt = GameplayNative.TerraformExempt(t);
        if (exempt == null) return "this kiln.gameplay predates terraform exemptions (0.2.0-dev.32.37)";
        var rc = exempt(Services.CallerOwner, impact.Value, (uint)Math.Max(0, steps));
        return rc == Ok ? null : rc switch
        {
            3 => "this game build's terraforming owner is not resolved (unowned blasts pass Kiln's zones anyway)",
            _ => $"kiln error {rc}",
        };
    }

    internal static string ZoneName(uint id)
    {
        lock (Gate) return ZonesById.TryGetValue(id, out var h) ? h.Zone.Name : "";
    }

    internal static void UpdateZone(ZoneHandle h, ProtectionZone zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        if (h.Inert) return;
        var t = Require();
        Services.RequireTickThread("ZoneHandle.Update");
        if (!h.Active) throw new ObjectDisposedException(nameof(ZoneHandle));
        CheckZoneParts(zone, "ZoneHandle.Update");
        var rc = WithNative(zone, z => t->ZoneUpdate(h.Id, z));
        CheckBuildProtection(rc, zone);
        if (rc != Ok) throw new ArgumentException($"ZoneHandle.Update: the zone was refused (kiln error {rc})", nameof(zone));
        if (zone.Kinds != h.Zone.Kinds) ApplyZoneKinds(h.Id, zone);
        h.Zone = zone;
    }

    private static void CheckBuildProtection(int rc, ProtectionZone zone)
    {
        if(rc!=3) return;
        if((zone.Deny & (GameplayActions.Build | GameplayActions.Break))==0) {
            var row=(zone.Deny & GameplayActions.Terraform)!=0 ? "gameplay.terraform_hooks" : "gameplay.spawn_hooks";
            throw ServiceCaps.Unavailable(row,Capabilities.Why(row));
        }
        var t = GameplayNative.T;
        GameplayNative.Status status = default;
        status.Size = (uint)sizeof(GameplayNative.Status);
        var waiting = t != null && t->Status(&status) == Ok && status.Size >= 648 &&
                      status.BuildHookState == 2;
        // Round 2/3 native tables can still wait for world stop (including the older 144-byte table).
        // Keep their actual policy in the error; table size alone cannot distinguish that build from this one.
        var reason = System.Text.Encoding.UTF8.GetString(new ReadOnlySpan<byte>(status.BuildHookReason, 512));
        if (reason.IndexOf('\0') is var end and >= 0) reason = reason[..end];
        var legacyWait = GameplayNative.RequestHooks(t) == null || reason.Contains("world to stop", StringComparison.Ordinal);
        // Refused three times for threads Kiln could not check while a world ran: it waits for a moment no world runs.
        var noWorldWait = reason.Contains("next no-world moment", StringComparison.Ordinal);
        throw ServiceCaps.Unavailable("gameplay.build_hooks", waiting
            ? legacyWait ? "build protection begins with the next world: this mod asked for it while a world was running"
            : noWorldWait ? "build protection waits for the next no-world moment: " + reason
                          : "build protection is waiting for checked installation at a safe Pre"
            : "build protection is unavailable: " + Capabilities.Get("gameplay.build_hooks").ReasonText);
    }

    internal static void RemoveZone(ZoneHandle h)
    {
        if (!h.Active) return;
        h.Active = false;
        lock (Gate) ZonesById.Remove(h.Id);
        var t = GameplayNative.T;
        if (t != null) t->ZoneRemove(h.Id);
    }

    // Under Gate. Never adds a gone mod: its cleanup would never run, and the set would keep it.
    private static bool Watch(ModContext mod)
    {
        if (Watched.Contains(mod)) return !mod.Gone;
        if (!mod.TryOnRetiring(() => Retire(mod))) return false;
        Watched.Add(mod);
        return true;
    }

    private static void Retire(ModContext mod)
    {
        List<ZoneHandle> drop;
        lock (Gate)
        {
            Watched.Remove(mod);
            drop = ZonesById.Values.Where(z => ReferenceEquals(z.Owner, mod)).ToList();
            EntityWatches.RemoveAll(w => ReferenceEquals(w.Owner, mod));
        }
        foreach (var z in drop) RemoveZone(z);
        RetireObjects(mod);
        var clear = GameplayNative.SpawnReplaceClear(GameplayNative.T);
        if (clear != null && mod.Owner != 0)
        {
            uint n = 0;
            clear(mod.Owner, &n);
        }
    }

    /// <summary>
    /// Natural spawns of <paramref name="from"/> spawn <paramref name="to"/> instead, with probability
    /// <paramref name="chance"/> (0..1): decided inside the random spawner's own spawn call, so its bookkeeping follows
    /// the new entity. The <see cref="NaturalSpawnEvent"/> then reports the new template with
    /// <see cref="NaturalSpawnEvent.Replaced"/>. Owned by the calling mod (removed when it unloads, or on Dispose). Any
    /// thread. Throws <see cref="KilnUnavailableException"/> (a <see cref="NotSupportedException"/>) naming
    /// <c>gameplay.spawn_replace</c> when this kiln.gameplay has no replacement (older DLL, or the spawn hook is off on
    /// this build).
    /// </summary>
    /// <seealso cref="NaturalSpawnEvent.Replaced"/>
    [AnyThread]
    [RequiresCapability("gameplay.spawn_replace")]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IDisposable ReplaceNaturalSpawns(Guid from, Guid to, double chance = 1)
    {
        const string api = "Gameplay.ReplaceNaturalSpawns";
        if (!ModContext.TryCallerOrRetired(api, System.Reflection.Assembly.GetCallingAssembly(), out var mod)) return NeverAdded.Instance;
        if (chance is < 0 or > 1 || double.IsNaN(chance)) throw new ArgumentOutOfRangeException(nameof(chance));
        var t = Require();
        var set = GameplayNative.SpawnReplace(t);
        if (set == null)
        {
            Rows.Ensure();
            throw ServiceCaps.Unavailable(Caps.SpawnReplace, "Gameplay.ReplaceNaturalSpawns: this kiln.gameplay has no spawn replacement");
        }
        if (mod is not null && ModContext.LateCall(api, mod)) return NeverAdded.Instance;
        var owner = mod?.Owner ?? 0;
        if (mod is not null)
        {
            bool watched;  // before the rule is set: its unload's clear takes it
            lock (Gate) watched = Watch(mod);
            if (!watched) return NeverAdded.Instance;
        }
        Span<byte> f = stackalloc byte[16], tg = stackalloc byte[16];
        from.TryWriteBytes(f);
        to.TryWriteBytes(tg);
        int rc;
        fixed (byte* pf = f)
        fixed (byte* pt = tg)
            rc = set(owner, pf, pt, (float)chance);
        if (rc != Ok)
        {
            Rows.Ensure();
            throw ServiceCaps.Unavailable(Caps.SpawnReplace, $"Gameplay.ReplaceNaturalSpawns: refused (kiln error {rc})");
        }
        var rule = new SpawnReplacement(owner, from, to);
        if (mod is { Gone: true }) rule.Dispose();  // it unloaded meanwhile
        return rule;
    }

    /// <summary>What a late call gets back: nothing was added, so disposing it does nothing.</summary>
    private sealed class NeverAdded : IDisposable
    {
        public static readonly NeverAdded Instance = new();
        public void Dispose() { }
    }

    private sealed class SpawnReplacement(ulong owner, Guid from, Guid to) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) return;
            var set = GameplayNative.SpawnReplace(GameplayNative.T);
            if (set == null) return;
            Span<byte> f = stackalloc byte[16], tg = stackalloc byte[16];
            from.TryWriteBytes(f);
            to.TryWriteBytes(tg);
            fixed (byte* pf = f)
            fixed (byte* pt = tg)
                set(owner, pf, pt, 0);
        }
    }

    private delegate int ZoneCall(GameplayNative.Zone* z);

    private static int WithNative(ProtectionZone zone, ZoneCall call)
    {
        var ids = zone.AllowedSteamIds.ToArray();
        var name = System.Text.Encoding.UTF8.GetBytes(zone.Name ?? "");
        fixed (ulong* pIds = ids)
        fixed (byte* pName = name)
        {
            GameplayNative.Zone z = default;
            z.Size = (uint)sizeof(GameplayNative.Zone);
            z.Deny = (uint)zone.Deny;
            z.Shape = (uint)zone.Shape;
            z.Flags = (zone.AllowAdmins ? 1u : 0u) | (zone.Overlap == ZoneOverlap.SmallestWins ? GameplayNative.ZoneSmallestWins : 0u);
            z.Center = GameplayNative.Vec3.From(zone.Center);
            z.Radius = zone.Radius;
            z.Min = GameplayNative.Vec3.From(zone.Min);
            z.Max = GameplayNative.Vec3.From(zone.Max);
            z.Allowed = pIds;
            z.AllowedCount = (uint)ids.Length;
            z.Name = new NativeStr { Ptr = pName, Len = (nuint)name.Length };
            return call(&z);
        }
    }

    // ------------------------------------------------------------------------------------- entity lifecycle ----

    private sealed class EntityWatch(EntityCategories categories, ModContext? owner) : IDisposable
    {
        public readonly EntityCategories Categories = categories;
        public readonly ModContext? Owner = owner;

        public void Dispose()
        {
            lock (Gate) EntityWatches.Remove(this);
        }
    }

    private static readonly List<EntityWatch> EntityWatches = new();
    private static uint _entityFilter = uint.MaxValue;  // last value sent to the native service
    private static uint _entityEvents;                  // the part of it the mods' events are for (the rest: EntitySeen)

    /// <summary>Which entities <see cref="EntityJoinLevelEvent"/> / <see cref="EntityLeaveLevelEvent"/> report: the
    /// union of every mod's requests (<see cref="EntityCategories.Default"/> while subscribers exist and nobody asked).
    /// Dispose the handle (or unload the mod) to drop the request. Any thread.</summary>
    [AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IDisposable WatchEntities(EntityCategories categories)
    {
        const string api = "Gameplay.WatchEntities";
        if (!ModContext.TryCallerOrRetired(api, System.Reflection.Assembly.GetCallingAssembly(), out var mod)) return NeverAdded.Instance;
        EnsureListener();
        if ((categories & EntityCategories.All) != 0 && PrepareHookEvents(16) is { } why)
            throw ServiceCaps.Unavailable("gameplay.entities_hooks",why);
        if (mod is not null && ModContext.LateCall(api, mod)) return NeverAdded.Instance;
        var w = new EntityWatch(categories & EntityCategories.All, mod);
        lock (Gate)
        {
            if (mod is null || Watch(mod)) EntityWatches.Add(w);
        }
        return w;
    }

    /// <summary>True when this build can provide entity lifecycle events (capability <c>gameplay.entity_events</c>).
    /// Requests the hooks on demand; in a running world delivery begins after their safe Pre installation.</summary>
    [AnyThread]
    public static bool EntityEventsAvailable
    {
        get {
            Used();
            var t = GameplayNative.T;
            if (GameplayNative.EntityFilter(t) == null) return false;
            // Availability is also queried before subscribing. An idle installed flag must not disable the source.
            if (GameplayNative.RequestHooks(t) != null) return PrepareHookEvents(16) == null;
            return Status is { EntityHooks: true };
        }
    }

    // Once per step (tick): tell the native hooks which categories to record.
    private static void SyncEntityFilter()
    {
        uint want = 0;
        if (Events.HasSubscribers<EntityJoinLevelEvent>() || Events.HasSubscribers<EntityLeaveLevelEvent>())
        {
            lock (Gate)
            {
                foreach (var w in EntityWatches) want |= (uint)w.Categories;
                if (EntityWatches.Count == 0) want = (uint)EntityCategories.Default;
            }
        }
        _entityEvents = want;
        want |= (uint)EntitySeen.Wanted;
        if (want == _entityFilter) return;
        var f = GameplayNative.EntityFilter(GameplayNative.T);
        if (f == null) return;
        if (f(want) == Ok) _entityFilter = want;
    }

    // --------------------------------------------------------------------------------------- watch / inject ----

    /// <summary>Adds (or removes) a non-player entity to the teleport watch list, so <see cref="TeleportEvent"/> and
    /// <see cref="TeleportedEvent"/> fire for it. Players are always watched. Tick thread.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gameplay")]
    public static void WatchTeleports(EntityId entity, bool watch = true)
    {
        var t = Require();
        Services.RequireTickThread("Gameplay.WatchTeleports");
        Check(t->Watch(entity.Value, watch ? (byte)1 : (byte)0), "Gameplay.WatchTeleports", Caps.Service);
    }

    /// <summary>Sends the game's own request events from Kiln's ECS program (next step), as a client or villager
    /// would: the game validates them as usual, and they pass through the cancelable events like the game's.</summary>
    [RequiresCapability(Caps.Emit)]
    public static class Inject
    {
        /// <summary>A CraftRecipeEvent: <paramref name="operatorEntity"/> pays and receives (a player, or a chest with
        /// an inventory), <paramref name="station"/> has <c>Crafting</c> (a workbench, a villager).</summary>
        [TickThreadOnly]
        public static void Craft(EntityId operatorEntity, EntityId station, uint recipeId, int amount = 1) =>
            Send(1, operatorEntity, station, recipeId, (uint)Math.Clamp(amount, 1, 65535), 0);

        /// <summary>An AcceptOfferedInteractionEvent (<paramref name="offerId"/> = the host's current offer).</summary>
        [TickThreadOnly]
        public static void Interact(EntityId guest, EntityId host, uint offerId) => Send(2, guest, host, offerId, 0, 0);

        /// <summary>A LootInteractionEvent.</summary>
        [TickThreadOnly]
        public static void Loot(EntityId guest, EntityId host, uint offerId = 0, bool lootAll = true, bool bypassInteraction = true) =>
            Send(3, guest, host, offerId, 0, (lootAll ? 1u : 0u) | (bypassInteraction ? 2u : 0u));

        private static void Send(uint kind, EntityId actor, EntityId target, uint id, uint amount, uint flags)
        {
            var t = Require();
            Services.RequireTickThread("Gameplay.Inject");
            var r = new GameplayNative.Inject
            {
                Size = (uint)sizeof(GameplayNative.Inject), Kind = kind, Actor = actor.Value, Target = target.Value, Id = id,
                Amount = amount, Flags = flags,
            };
            Check(t->Inject(&r), "Gameplay.Inject", Caps.Emit);
        }
    }

    // ---------------------------------------------------------------------------------------------- recipes ----

    /// <summary>A recipe by id, or null. Tick thread.</summary>
    [TickThreadOnly]
    [RequiresCapability("gameplay.recipes")]
    public static GameplayRecipe? Recipe(uint id)
    {
        var t = Require();
        Services.RequireTickThread("Gameplay.Recipe");
        GameplayNative.Recipe r = default;
        r.Size = (uint)sizeof(GameplayNative.Recipe);
        var rc = t->Recipe(id, &r);
        if (rc == 2) return null;
        Check(rc, "Gameplay.Recipe", Caps.Recipes);
        var ins = new GameplayItemStack[Math.Min(r.InputCount, 8u)];
        for (var i = 0; i < ins.Length; i++) ins[i] = new GameplayItemStack(r.Inputs[i * 2], (int)r.Inputs[i * 2 + 1]);
        var outs = new GameplayItemStack[Math.Min(r.OutputCount, 8u)];
        for (var i = 0; i < outs.Length; i++) outs[i] = new GameplayItemStack(r.Outputs[i * 2], (int)r.Outputs[i * 2 + 1]);
        return new GameplayRecipe(r.Id, r.Workshop, ins, outs, TimeSpan.FromTicks(r.DurationNs / 100), r.RequiredProps);
    }

    /// <summary>The recipe ids a workshop (a station kind; 0 = hand crafting) offers. Empty when unknown. Tick thread.</summary>
    [TickThreadOnly]
    [RequiresCapability("gameplay.recipes")]
    public static IReadOnlyList<uint> WorkshopRecipes(uint workshop)
    {
        var t = Require();
        Services.RequireTickThread("Gameplay.WorkshopRecipes");
        var buf = new uint[512];
        uint n;
        int rc;
        fixed (uint* p = buf) rc = t->WorkshopRecipes(workshop, p, (uint)buf.Length, &n);
        if (rc == 5 && n > (uint)buf.Length)  // a mod can make the game's list longer: n is how many there are
        {
            buf = new uint[n];
            fixed (uint* p = buf) rc = t->WorkshopRecipes(workshop, p, (uint)buf.Length, &n);
        }
        if (rc == 2) return [];
        if (rc != Ok && rc != 5) Check(rc, "Gameplay.WorkshopRecipes", Caps.Recipes);
        return buf.Take((int)Math.Min(n, (uint)buf.Length)).ToArray();
    }

    // ------------------------------------------------------------------------------------------- dispatcher ----

    /// <summary>A call into Kiln.Gameplay by a mod is a use (its first one started the listener in dev.26): every public
    /// entry asks this (through <see cref="Require"/> where it has one). After the first service tick loaded the assembly
    /// for its rows, it is what starts the listener for a mod that calls Gameplay or Offers and has only a catch-all
    /// handler. One field read once listening; Kiln's own reads (the rows, the service tick) do not count.</summary>
    internal static void Used()
    {
        if (Volatile.Read(ref _listening) == 0 && ServiceUse.ByMod) EnsureListener();
    }

    internal static bool EnsureListener()
    {
        if (Volatile.Read(ref _listening) != 0) return true;
        var t = GameplayNative.T;
        if (t == null) return false;
        lock (Gate)
        {
            if (_listening != 0) return true;
            ulong h;
            var rc = t->Subscribe(0, Interest() | GameplayNative.Mask(GameplayNative.Tick), &OnEvent, null, &h);
            if (rc == WrongThread)
            {
                // First touched off the server-world thread (a hosting game's main thread, a file watcher): subscribe
                // at the next service tick instead of never. Without this no gameplay event reaches the bus.
                if (_retry == null)
                {
                    _retry = ServiceTick.Add("kiln.gameplay listener", static (in TickInfo _) => RetryListener());
                    var from = new System.Diagnostics.StackTrace(1, false).ToString().Split('\n')
                        .Select(l => l.Trim()).Where(l => l.Length > 0 && !l.Contains("Kiln.Gameplay.EnsureListener"))
                        .Take(4);
                    Backend.Current.Log(0, LogLevel.Info,
                        $"Kiln.Gameplay: first used off the server thread ({Environment.CurrentManagedThreadId}); subscribing at the next server step. From: {string.Join(" <- ", from)}");
                }
                return false;
            }
            if (rc != Ok)
            {
                Backend.Current.Log(0, LogLevel.Warn, $"Kiln.Gameplay: cannot subscribe to kiln.gameplay (kiln error {rc})");
                return false;
            }
            _handle = h;
            _listening = 1;
            Backend.Current.Log(0, LogLevel.Info, "Kiln.Gameplay: listening to kiln.gameplay");
            return true;
        }
    }

    private const int WrongThread = 4;  // KILN_ERR_WRONG_THREAD
    private static IDisposable? _retry;

    private static void RetryListener()
    {
        EnsureListener();  // on the server thread now: subscribes, or logs why not (once)
        lock (Gate)
        {
            _retry?.Dispose();
            _retry = null;
        }
    }

    internal static readonly string[] HookRows = ["gameplay.craft_hooks", "gameplay.terraform_hooks", "gameplay.spawn_hooks", "gameplay.entities_hooks"];
    internal static string? PrepareHookEvents(uint groups)
    {
        var t=GameplayNative.T;
        if(t==null) return "kiln.gameplay is unavailable";
        var request=GameplayNative.RequestHooks(t);
        if(request==null || request(Services.CallerOwner,groups)==Ok) return null;
        return string.Join("; ",HookRows.Where((_,i)=>(groups & (2u<<i))!=0).Select(Capabilities.Why));
    }
    internal static void RegisterHookEvent(Type type,uint groups,string legacyRow)
    {
        var request=GameplayNative.RequestHooks(GameplayNative.T);
        var row=request==null ? legacyRow : HookRows[groups==2 ? 0 : groups==4 ? 1 : groups==8 ? 2 : 3];
        EventProducers.Register(type,row,()=>PrepareHookEvents(groups),allowPending:true);
    }

    internal static string? PrepareBuildEvents()
    {
        var t = GameplayNative.T;
        if (t == null) return "kiln.gameplay is unavailable";
        var request = GameplayNative.RequestBuild(t);
        if (request == null) return null; // Older service: its group was installed at startup.
        if (PrepareHookEvents(4) is { } terraform) return terraform;
        if (request(Services.CallerOwner) == Ok) return null;
        return Capabilities.Get("gameplay.build_hooks").ReasonText;
    }

    private static uint _buildNotice = uint.MaxValue;

    private static uint Interest()
    {
        uint m = 0;
        if (Events.HasSubscribers<CraftEvent>()) m |= GameplayNative.Mask(GameplayNative.Craft);
        if (Events.HasSubscribers<ItemCraftedEvent>()) m |= GameplayNative.Mask(GameplayNative.Crafted);
        if (Events.HasSubscribers<InteractEvent>() || Offers.Wanted) m |= GameplayNative.Mask(GameplayNative.Interact);
        if (Events.HasSubscribers<InteractionResultEvent>() || Offers.Wanted) m |= GameplayNative.Mask(GameplayNative.Interacted);
        if (Events.HasSubscribers<LootEvent>()) m |= GameplayNative.Mask(GameplayNative.Loot);
        if (Events.HasSubscribers<ItemPickupEvent>()) m |= GameplayNative.Mask(GameplayNative.Pickup);
        if (Events.HasSubscribers<BuildEvent>())
        {
            m |= GameplayNative.Mask(GameplayNative.Build);
            var t = GameplayNative.T;
            GameplayNative.Status status = default;
            status.Size = (uint)sizeof(GameplayNative.Status);
            if (t != null && t->Status(&status) == Ok && status.Size >= 648 &&
                _buildNotice != status.BuildHookState)
            {
                _buildNotice = status.BuildHookState;
                if (status.BuildHookState is 2 or 3)
                    Backend.Current.Log(0, LogLevel.Warn, "Kiln.Gameplay: " +
                        Marshal.PtrToStringUTF8((nint)status.BuildHookReason));
            }
        }
        if (Events.HasSubscribers<TeleportEvent>()) m |= GameplayNative.Mask(GameplayNative.Teleport);
        if (Events.HasSubscribers<TeleportedEvent>()) m |= GameplayNative.Mask(GameplayNative.Teleported);
        if (Events.HasSubscribers<NaturalSpawnEvent>()) m |= GameplayNative.Mask(GameplayNative.Spawn);
        var seen = EntitySeen.Wanted != EntityCategories.None;
        if (seen || Events.HasSubscribers<EntityJoinLevelEvent>()) m |= GameplayNative.Mask(GameplayNative.EntityJoined);
        if (seen || Events.HasSubscribers<EntityLeaveLevelEvent>()) m |= GameplayNative.Mask(GameplayNative.EntityLeft);
        if (Events.HasSubscribers<ItemTossEvent>()) m |= GameplayNative.Mask(GameplayNative.Discard);
        if (Events.HasSubscribers<ContainerTransferEvent>()) m |= GameplayNative.Mask(GameplayNative.Transfer);
        if (Events.HasSubscribers<ContainerActionEvent>()) m |= GameplayNative.Mask(GameplayNative.ContainerOp);
        if (Events.HasSubscribers<AltarActionEvent>()) m |= GameplayNative.Mask(GameplayNative.Altar);
        SyncEntityFilter();
        uint groups=0;
        if((m & GameplayNative.Mask(GameplayNative.Crafted))!=0) groups|=2;
        if((m & GameplayNative.Mask(GameplayNative.Build))!=0) groups|=4;
        if((m & GameplayNative.Mask(GameplayNative.Spawn))!=0) groups|=8;
        if((m & (GameplayNative.Mask(GameplayNative.EntityJoined)|GameplayNative.Mask(GameplayNative.EntityLeft)))!=0) groups|=16;
        if(groups!=0) PrepareHookEvents(groups);
        return m;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint OnEvent(GameplayNative.Event* e, void* user)
    {
        try
        {
            if (e->Kind == GameplayNative.Tick) return Interest();
            return Dispatch(e);
        }
        catch (Exception ex)
        {
            try { Backend.Current.Log(0, LogLevel.Error, $"Kiln.Gameplay: dispatch of event kind {e->Kind} failed: {ex}"); }
            catch { /* logging must not throw back into native code */ }
            return GameplayNative.Keep;
        }
    }

    private static WorldPosition? Pos(in GameplayNative.Vec3 v) =>
        v.X == 0 && v.Y == 0 && v.Z == 0 ? null : v.ToPosition();

    private static uint Verdict(GameplayNative.Event* e, CancelableEvent ev)
    {
        var before = (e->Flags & GameplayNative.FCanceled) != 0;
        if (ev.Canceled == before) return GameplayNative.Keep;
        // the Gate (D4): the cancel is counted for the mod whose handler made it, inside kiln.gameplay's dispatch
        if (ev.Canceled) GameplayGate.Canceled(e, ev);
        return ev.Canceled ? GameplayNative.Cancel : GameplayNative.Allow;
    }

    // internal for the tests (Kiln.Decisions.Tests GameplayGateTests): what kiln.gameplay's callback does with an event
    internal static uint Dispatch(GameplayNative.Event* e)
    {
        var canceled = (e->Flags & GameplayNative.FCanceled) != 0;
        var injected = (e->Flags & GameplayNative.FInjected) != 0;
        // host_kind and object exist in the struct of a 0.2.0-dev.31.33 kiln-gameplay.dll and later
        var v2 = e->Size >= GameplayNative.EventSizeV2;
        var kind = v2 ? (InteractionKinds)e->HostKind : InteractionKinds.None;
        var obj = v2 ? e->Object : 0u;
        if (e->Kind == GameplayNative.Interacted && e->Op == 1) Offers.OnAccepted(e->Actor, e->Target, e->Id);
        if (e->Kind is GameplayNative.EntityJoined or GameplayNative.EntityLeft && EntitySeen.Wanted != EntityCategories.None)
        {
            EntitySeen.Tell(e->Kind == GameplayNative.EntityJoined, new EntityId(e->Actor), GuidOf(e), (EntityCategories)e->Op);
            if ((e->Op & _entityEvents) == 0) return GameplayNative.Keep;  // no mod asked for this category
        }
        switch (e->Kind)
        {
            case GameplayNative.Craft when Events.HasSubscribers<CraftEvent>():
            {
                var ev = new CraftEvent
                {
                    Step = e->Step, DeniedByZone = e->Zone, DeniedByObject = obj, Injected = injected, Canceled = canceled,
                    Operator = new EntityId(e->Actor), Station = new EntityId(e->Target), RecipeId = e->Id,
                    Amount = (int)e->Amount, StationPosition = Pos(e->Position),
                };
                return Verdict(e, Events.Post(ev));
            }
            case GameplayNative.Crafted when Events.HasSubscribers<ItemCraftedEvent>():
            {
                var outs = new GameplayItemStack[Math.Min(e->OutputCount, 8u)];
                for (var i = 0; i < outs.Length; i++) outs[i] = new GameplayItemStack(e->Outputs[i * 2], (int)e->Outputs[i * 2 + 1]);
                Events.Post(new ItemCraftedEvent
                {
                    Step = e->Step, Operator = new EntityId(e->Actor), Station = new EntityId(e->Target), RecipeId = e->Id,
                    WorkshopId = e->Id2, RawResult = e->Result,
                    Result = e->Result is 0 or 2 or 4 or 5 ? (CraftResult)e->Result : CraftResult.Other,
                    Outputs = outs, StationPosition = Pos(e->Position),
                });
                return GameplayNative.Keep;
            }
            case GameplayNative.Interact:
            {
                var offer = Offers.CurrentOffer(e->Target);
                var offerDenied = Offers.RejectRequest(e->Actor, offer);
                if (!Events.HasSubscribers<InteractEvent>()) return offerDenied ? GameplayNative.Cancel : GameplayNative.Keep;
                var ev = new InteractEvent
                {
                    Step = e->Step, DeniedByZone = e->Zone, DeniedByObject = obj, Injected = injected, Canceled = canceled || offerDenied,
                    Guest = new EntityId(e->Actor), Host = new EntityId(e->Target), OfferId = e->Id,
                    HostPosition = Pos(e->Position), Kind = kind,
                };
                Events.Post(ev);
                // A listener can withdraw the offer, move the guest, or replace the entity before native acceptance.
                if (offerDenied || offer != null && (!ReferenceEquals(offer, Offers.CurrentOffer(e->Target)) ||
                                                     Offers.RejectRequest(e->Actor, offer))) return GameplayNative.Cancel;
                return Verdict(e, ev);
            }
            case GameplayNative.Interacted when Events.HasSubscribers<InteractionResultEvent>():
                Events.Post(new InteractionResultEvent
                {
                    Step = e->Step, Guest = new EntityId(e->Actor), Host = new EntityId(e->Target), OfferId = e->Id,
                    Accepted = e->Op == 1,
                });
                return GameplayNative.Keep;
            case GameplayNative.Loot when Events.HasSubscribers<LootEvent>():
            {
                var ev = new LootEvent
                {
                    Step = e->Step, DeniedByZone = e->Zone, DeniedByObject = obj, Injected = injected, Canceled = canceled,
                    Guest = new EntityId(e->Actor), Host = new EntityId(e->Target), OfferId = e->Id,
                    LootAll = (e->Op & 1) != 0, BypassInteraction = (e->Op & 2) != 0, HostPosition = Pos(e->Position),
                    Kind = kind,
                };
                return Verdict(e, Events.Post(ev));
            }
            case GameplayNative.Pickup when Events.HasSubscribers<ItemPickupEvent>():
                Events.Post(new ItemPickupEvent
                {
                    Step = e->Step, Receiver = new EntityId(e->Actor), Source = new EntityId(e->Target), ItemId = e->Id,
                    Count = (int)e->Amount, SlotInventory = new EntityId(e->Extra), SlotIndex = (int)e->Id2,
                    HiddenInUi = e->Op != 0, Position = e->Position.ToPosition(),
                });
                return GameplayNative.Keep;
            case GameplayNative.Build when Events.HasSubscribers<BuildEvent>():
                Events.Post(new BuildEvent
                {
                    Step = e->Step, Kind = (BuildKind)e->Op, Player = new EntityId(e->Actor), ItemId = e->Id,
                    Position = e->Position.ToPosition(), Target = new EntityId(e->Target), TerraformType = (int)e->Id2,
                    Outcome = e->Result > 0 ? BuildOutcome.Done : e->Result == 0 ? BuildOutcome.RefusedByGame
                        : obj != 0 ? BuildOutcome.DeniedByObject : BuildOutcome.DeniedByZone,
                    DeniedByZone = e->Zone,
                    NativeBox = e->Size >= GameplayNative.EventSizeV3 && e->BoxKind == GameplayNative.BoxContains
                        ? new BuildChangeBox(e->BoxMin.ToPosition(), e->BoxMax.ToPosition(), false) : null,
                });
                return GameplayNative.Keep;
            case GameplayNative.Teleport when Events.HasSubscribers<TeleportEvent>():
            {
                var target = e->TargetPosition.ToPosition();
                var ev = new TeleportEvent
                {
                    Step = e->Step, Canceled = canceled, Entity = new EntityId(e->Actor), From = e->Position.ToPosition(),
                    Target = target, TargetEntity = new EntityId(e->Target), SearchesGround = e->Op != 0,
                };
                Events.Post(ev);
                if (!ev.Canceled && ev.Target != target)
                {
                    e->TargetPosition = GameplayNative.Vec3.From(ev.Target);
                    e->Flags |= GameplayNative.FRetarget;
                }
                return Verdict(e, ev);
            }
            case GameplayNative.Teleported when Events.HasSubscribers<TeleportedEvent>():
                Events.Post(new TeleportedEvent
                {
                    Step = e->Step, Entity = new EntityId(e->Actor), From = e->Position.ToPosition(),
                    To = e->TargetPosition.ToPosition(), Count = (int)e->Amount,
                });
                return GameplayNative.Keep;
            case GameplayNative.Spawn when Events.HasSubscribers<NaturalSpawnEvent>():
            {
                var g = new ReadOnlySpan<byte>(e->Guid, 16);
                var ev = new NaturalSpawnEvent
                {
                    Step = e->Step, DeniedByZone = e->Zone, Canceled = canceled, Entity = new EntityId(e->Actor),
                    Template = new Guid(g), Position = e->Position.ToPosition(),
                    Replaced = (e->Flags & GameplayNative.FReplaced) != 0,
                };
                Events.Post(ev);
                // A zone-refused spawn has no entity: canceling or un-canceling it changes nothing.
                return e->Zone != 0 ? GameplayNative.Keep : Verdict(e, ev);
            }
            case GameplayNative.EntityJoined when Events.HasSubscribers<EntityJoinLevelEvent>():
            {
                var ev = new EntityJoinLevelEvent
                {
                    Step = e->Step, Canceled = canceled, Entity = new EntityId(e->Actor), Parent = new EntityId(e->Target),
                    Template = GuidOf(e), Category = (EntityCategories)e->Op, Position = Pos(e->Position), ByKiln = e->Extra != 0,
                };
                Events.Post(ev);
                return (e->Flags & GameplayNative.FCancelable) != 0 ? Verdict(e, ev) : GameplayNative.Keep;
            }
            case GameplayNative.EntityLeft when Events.HasSubscribers<EntityLeaveLevelEvent>():
                Events.Post(new EntityLeaveLevelEvent
                {
                    Step = e->Step, Entity = new EntityId(e->Actor), Parent = new EntityId(e->Target), Template = GuidOf(e),
                    Category = (EntityCategories)e->Op, Position = Pos(e->Position), ByKiln = e->Extra != 0,
                });
                return GameplayNative.Keep;
            case GameplayNative.Discard when Events.HasSubscribers<ItemTossEvent>():
            {
                var ev = new ItemTossEvent
                {
                    Step = e->Step, Canceled = canceled, Player = new EntityId(e->Actor), How = (DiscardKind)e->Op,
                    Inventory = new EntityId(e->Extra), SlotIndex = (int)e->Id2, ItemId = e->Id, Count = (int)e->Amount,
                    ItemEntity = new EntityId(e->Target), PlayerPosition = Pos(e->Position),
                };
                return Verdict(e, Events.Post(ev));
            }
            case GameplayNative.Transfer when Events.HasSubscribers<ContainerTransferEvent>():
            {
                var ev = new ContainerTransferEvent
                {
                    Step = e->Step, DeniedByZone = e->Zone, DeniedByObject = obj, Canceled = canceled,
                    Player = new EntityId(e->Actor), From = new EntityId(e->Target), To = new EntityId(e->Extra),
                    FromSlot = e->Id2 == ProtectNative.NoSlot ? -1 : (int)e->Id2, ToSlot = e->Result, ItemId = e->Id,
                    Count = (int)e->Amount, How = e->Op <= 3 ? (ContainerTransferHow)e->Op : ContainerTransferHow.Amount, Kind = kind,
                };
                return Verdict(e, Events.Post(ev));
            }
            case GameplayNative.ContainerOp when Events.HasSubscribers<ContainerActionEvent>():
            {
                var ev = new ContainerActionEvent
                {
                    Step = e->Step, DeniedByZone = e->Zone, DeniedByObject = obj, Canceled = canceled,
                    Player = new EntityId(e->Actor), Container = new EntityId(e->Target),
                    Action = e->Op <= 2 ? (ContainerActionKind)e->Op : ContainerActionKind.Sort, Enable = e->Amount != 0,
                };
                return Verdict(e, Events.Post(ev));
            }
            case GameplayNative.Altar when Events.HasSubscribers<AltarActionEvent>():
            {
                var ev = new AltarActionEvent
                {
                    Step = e->Step, DeniedByZone = e->Zone, DeniedByObject = obj, Canceled = canceled,
                    Player = new EntityId(e->Actor), Altar = new EntityId(e->Target),
                    Action = e->Op <= 3 ? (AltarAction)e->Op : AltarAction.Abandon, Position = Pos(e->Position),
                };
                return Verdict(e, Events.Post(ev));
            }
            default:
                return GameplayNative.Keep;
        }
    }

    private static Guid? GuidOf(GameplayNative.Event* e)
    {
        var g = new ReadOnlySpan<byte>(e->Guid, 16);
        foreach (var b in g)
            if (b != 0) return new Guid(g);
        return null;
    }

    // -------------------------------------------------------------------------------------------------- misc ----

    private static GameplayNative.Table* Require()
    {
        Used();
        var t = GameplayNative.T;
        if (t == null)
        {
            Rows.Ensure();
            throw ServiceCaps.Unavailable(Caps.Service, "kiln.gameplay is unavailable on this game build");
        }
        EnsureListener();
        return t;
    }

    // `capability`: what an "unavailable" answer of this call means.
    private static void Check(int rc, string api, string capability)
    {
        switch (rc)
        {
            case Ok: return;
            case 1: throw new ArgumentException($"{api}: invalid argument");
            case 3:
                Rows.Ensure();
                throw ServiceCaps.Unavailable(capability, $"{api}: unavailable on this game build");
            case 4: throw new InvalidOperationException($"{api} must be called on the tick thread");
            case 5: throw new InvalidOperationException($"{api}: too many pending requests");
            default: throw new InvalidOperationException($"{api} failed (kiln error {rc})");
        }
    }
}
