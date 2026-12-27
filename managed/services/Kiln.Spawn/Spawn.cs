// SPDX-License-Identifier: MIT
// Managed API over kiln.spawn (native/core/abi/services/kiln_spawn.h). Usage: docs/kiln/services/spawn.md.
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

/// <summary>What a template is, judged from its name.</summary>
public enum TemplateKind
{
    /// <summary>The template's kind is not known.</summary>
    Unknown = 0,
    /// <summary>Enemies and animals (Enemy_*, Animal_*, FakePlayer_* ...).</summary>
    Creature = 1,
    /// <summary>Loose item pickups.</summary>
    Pickup = 2,
    /// <summary>Props (Prop_*).</summary>
    Prop = 3,
    /// <summary>Villagers. The game keeps one per template: a second copy stays idle.</summary>
    Npc = 4,
    /// <summary>Everything else (effects, attacks, spawners, buildings ...).</summary>
    Other = 5,
}

/// <summary>Spawn behaviour switches.</summary>
[Flags]
public enum SpawnFlags
{
    /// <summary>No switches: Kiln records the entity in its per-world list, and it is not marked DoNotSave.</summary>
    None = 0,
    /// <summary>Do not record the entity in Kiln's per-world list; you remove it yourself.</summary>
    NoTrack = 1,
    /// <summary>Tag the entity with the game's DoNotSave component: it is never written to the save.</summary>
    Transient = 2,
    /// <summary>Spawn a template GUID even when the game's template list could not be read.</summary>
    AllowUnknown = 4,
}

/// <summary>A spawnable template: GUID (game byte order = <see cref="Guid.ToByteArray()"/>), name and kind.</summary>
/// <param name="Id">The template GUID.</param>
/// <param name="Name">The engine's template name ("Enemy_Vukah_Melee").</param>
/// <param name="DisplayName">In-game name from Kiln's catalog ("Vukah"), or "". The <see cref="TemplateInfo.DisplayName"/>
/// property is never empty (since 0.2.0-dev.31.35).</param>
/// <param name="Kind">What it is, judged from the name.</param>
/// <param name="Shipped">Listed in Kiln's shipped catalog.</param>
/// <param name="LoadedByGame">Loaded by the running server (spawnable).</param>
/// <param name="NeverSaved">The template carries the game's DoNotSave tag: its entities never reach the save (null:
/// unknown on this build). False does not promise the game saves them (enemies are not saved either; see the
/// kiln.spawn docs).</param>
/// <param name="Expires">The template has a LifeTime: the game removes its entities after a while.</param>
public sealed record TemplateInfo(Guid Id, string Name, string DisplayName, TemplateKind Kind, bool Shipped, bool LoadedByGame,
    bool? NeverSaved = null, bool Expires = false)
{
    // the catalog's name the record was made with ("" when the catalog has none)
    private readonly string _catalogName = DisplayName ?? "";

    /// <summary>The name players see, never null or empty (since 0.2.0-dev.31.35; before, Kiln's catalog name or ""):
    /// Kiln's catalog name when it has one, else a name made from <see cref="Name"/>
    /// (<see cref="DisplayNames.FromDebugName"/>: <c>Enemy_Vukah_Melee</c> is "Vukah Melee"). <see cref="DisplayNameSource"/>
    /// says which: test <c>DisplayNameSource != DisplayNameSource.Derived</c> to know whether the catalog names the
    /// template. Setting it (<c>with { DisplayName = ... }</c>) sets the catalog name.</summary>
    /// <remarks>Any thread.</remarks>
    public string DisplayName
    {
        get => DisplayNames.Pick(null, _catalogName, null, Name, Id.ToString("D")).Name;
        init => _catalogName = value ?? "";
    }

    /// <summary>Where <see cref="DisplayName"/> comes from: <see cref="DisplayNameSource.Catalog"/> or
    /// <see cref="DisplayNameSource.Derived"/>. Since 0.2.0-dev.31.35.</summary>
    public DisplayNameSource DisplayNameSource => DisplayNames.Clean(_catalogName) is null ? DisplayNameSource.Derived : DisplayNameSource.Catalog;

    private readonly string _family = "";

    /// <summary>The family the game itself files the template under, by the name the running build gives it
    /// (<c>"Container"</c>, <c>"Plant"</c>, <c>"LootPickup"</c>, <c>"Npc"</c>, <c>"None"</c> ...: kiln.types' names for the
    /// game's template families), or "" when it could not be read: the build's sigdb does not place the family, kiln.types
    /// is not running or does not name the value, or two names share it. Unlike <see cref="Kind"/> (judged from the
    /// template's name) it is the game's own record; the names are the game's, so compare them as text and expect a game
    /// update to add some. Never null. Since 0.2.0-dev.32.18.</summary>
    /// <remarks>Any thread.</remarks>
    public string Family
    {
        get => _family;
        init => _family = value ?? "";
    }

    /// <summary>The template's name, followed by its catalog name in brackets when it has one.</summary>
    public override string ToString() => _catalogName.Length > 0 ? $"{Name} ({_catalogName})" : Name;
}

/// <summary>An entity Kiln spawned in this world (kept in <c>kiln/data/spawn/&lt;world&gt;.json</c>).</summary>
/// <param name="Serial">Kiln's id for the record, stable across restarts (unlike <paramref name="Entity"/>).</param>
/// <param name="Entity">The entity's current id; 0 (<see cref="EntityId.None"/>) when it is not found in the world
/// right now.</param>
/// <param name="Template">The template GUID it was spawned from.</param>
/// <param name="TemplateName">The template's engine name.</param>
/// <param name="Position">Its last known position.</param>
/// <param name="SpawnPosition">Where it was spawned.</param>
/// <param name="SpawnedAt">When it was spawned (UTC, to the second).</param>
/// <param name="IsLive">True when the entity exists in the world now; false when the record is missing its entity
/// (gone, not saved, or not re-found yet after a restart).</param>
/// <param name="Flags">The <see cref="SpawnFlags"/> the spawn was made with.</param>
/// <param name="Tag">The <see cref="SpawnOptions.Tag"/> of the spawn, or "".</param>
/// <param name="Origin">The id of the mod that spawned it.</param>
public sealed record TrackedEntity(
    ulong Serial,
    EntityId Entity,
    Guid Template,
    string TemplateName,
    WorldPosition Position,
    WorldPosition SpawnPosition,
    DateTimeOffset SpawnedAt,
    bool IsLive,
    SpawnFlags Flags,
    string Tag,
    string Origin)
{
    /// <summary>The name players see for what was spawned, never null or empty (since 0.2.0-dev.31.35): its template's
    /// <see cref="TemplateInfo.DisplayName"/>, else a name made from <see cref="TemplateName"/>.</summary>
    /// <remarks>Any thread.</remarks>
    public string DisplayName => Spawn.NameOf(Template, TemplateName, Entity).Name;

    /// <summary>Where <see cref="DisplayName"/> comes from. Since 0.2.0-dev.31.35.</summary>
    public DisplayNameSource DisplayNameSource => Spawn.NameOf(Template, TemplateName, Entity).Source;
}

/// <summary>What <see cref="Spawn.CleanupTracked"/> did.</summary>
/// <param name="Destroyed">Records whose entity was destroyed.</param>
/// <param name="Missing">Records whose entity was not in the world; they are dropped.</param>
/// <param name="Kept">Records that did not match the tag / origin filter and stay tracked.</param>
public readonly record struct CleanupResult(int Destroyed, int Missing, int Kept);

/// <summary>An entity's template and transform at the moment of the call.</summary>
/// <param name="Entity">The entity that was inspected.</param>
/// <param name="Template">The template GUID it was made from; null when unknown.</param>
/// <param name="TemplateName">The template's engine name; null when <paramref name="Template"/> is null or not in the
/// template list.</param>
/// <param name="Position">Where it is now.</param>
/// <param name="YawDegrees">Its rotation about +Y (up), in degrees.</param>
/// <param name="IsTracked">True when it is a live record in Kiln's per-world list of spawned entities.</param>
/// <param name="Serial">Its tracker record's serial (<see cref="TrackedEntity.Serial"/>) when
/// <paramref name="IsTracked"/>, else 0.</param>
/// <param name="SpawnTime">The game's SpawnTime component of the entity (ECS time in nanoseconds); null when it has
/// none.</param>
/// <param name="Parent">Its parent in the engine's entity record; <see cref="EntityId.None"/> when it has none.</param>
public sealed record EntityInfo(EntityId Entity, Guid? Template, string? TemplateName, WorldPosition Position, float YawDegrees,
    bool IsTracked, ulong Serial, long? SpawnTime, EntityId Parent)
{
    private readonly uint _itemId;

    /// <summary>The item its UsedItem component names — for a building prop the item that placed it (dismantling gives
    /// that item back); other carriers keep theirs as information (the bow an arrow was fired from, the wand a
    /// projectile with). 0 when the entity has none (both 0 and the game's <see cref="uint.MaxValue"/> sentinel report
    /// as 0). Every carrier reports it; only a placed prop's <see cref="DisplayName"/> uses it. Since 0.2.0-dev.33.7.</summary>
    public uint ItemId
    {
        get => _itemId;
        init => _itemId = value == uint.MaxValue ? 0u : value;
    }

    /// <summary>The name players see for the entity, never null or empty: the name of the item that placed it when the
    /// template's record says the entity is a placed prop and the item has a name (since 0.2.0-dev.33.7; transient or
    /// expiring templates such as projectiles and bait, wild or tamed animals, NPCs and villagers, and any record Kiln
    /// cannot read keep the template chain's name), else its template's <see cref="TemplateInfo.DisplayName"/>, else a
    /// name made from <see cref="TemplateName"/>, else from its id ("Entity 0000002a").</summary>
    /// <remarks>Any thread.</remarks>
    public string DisplayName => Spawn.NameOf(Template, TemplateName, Entity, ItemId).Name;

    /// <summary>Where <see cref="DisplayName"/> comes from. Since 0.2.0-dev.31.35.</summary>
    public DisplayNameSource DisplayNameSource => Spawn.NameOf(Template, TemplateName, Entity, ItemId).Source;
}

/// <summary>An extra component for <see cref="SpawnOptions.Components"/>: the engine copies <see cref="Data"/> into
/// the new entity as component <see cref="Hash"/> (overriding the template's value, or adding the component).</summary>
/// <param name="Hash">The component's qualified hash, FNV-1a-32 of <c>"keen::ecs::&lt;Name&gt;"</c>
/// (<see cref="Of(string, byte[])"/> computes it).</param>
/// <param name="Data">The component's bytes; the length must equal the engine's component size, else the engine
/// refuses the spawn (<see cref="SpawnException"/>, and the game logs the expected size).</param>
public sealed record SpawnComponent(uint Hash, byte[] Data)
{
    /// <summary>A component by name (<c>"Faction"</c> or <c>"keen::ecs::Faction"</c>).</summary>
    public static SpawnComponent Of(string name, byte[] data) => new(HashOf(name), data);

    /// <summary>A component from an unmanaged value (its bytes, e.g. a struct that mirrors the engine's layout).</summary>
    public static unsafe SpawnComponent Of<T>(string name, T value) where T : unmanaged
    {
        var bytes = new byte[sizeof(T)];
        System.Runtime.InteropServices.MemoryMarshal.Write(bytes, in value);
        return new(HashOf(name), bytes);
    }

    /// <summary>FNV-1a-32 of <c>"keen::ecs::&lt;name&gt;"</c> (a name with "::" is hashed as given).</summary>
    public static uint HashOf(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var full = name.Contains("::", StringComparison.Ordinal) ? name : "keen::ecs::" + name;
        uint h = 0x811c9dc5;
        foreach (var b in System.Text.Encoding.UTF8.GetBytes(full)) h = (h ^ b) * 0x01000193;
        return h;
    }
}

/// <summary>Optional spawn settings.</summary>
public sealed class SpawnOptions
{
    /// <summary>Label stored with the tracked record (cleanup can select by it), e.g. "admin" or "raids".</summary>
    public string? Tag { get; init; }

    /// <summary>&gt; 0: the entity's level (OverrideLevel). 0 = the template's own.</summary>
    public int Level { get; init; }

    /// <summary>The <see cref="SpawnFlags"/> switches; none by default.</summary>
    public SpawnFlags Flags { get; init; }

    /// <summary>Extra components given to the engine with the spawn (at most 64; one value per component). A
    /// component Kiln sets itself (CurrentTransform, OverrideLevel, DoNotSave) takes your value instead; SpawnTime is
    /// refused unless <see cref="SpawnFlags.NoTrack"/> (Kiln marks tracked spawns with it). A template that rolls random
    /// loot (a creature, a loot chest) also gets RandomLootContainer with the loot node of the nearest loaded spawner or
    /// spawner-made creature, as the game's spawners give theirs (since 0.2.0-dev.33.17; never a chest's node);
    /// pass RandomLootContainer or SceneLootNodeId to choose the node yourself, and Kiln adds none. Examples: Faction,
    /// ImpactHierarchy (the root of an impact), Impact (the program of a generic impact template). Needs a kiln.spawn
    /// build with <see cref="Spawn.SupportsComponents"/> (capability <c>spawn.components</c>); otherwise the spawn throws
    /// <see cref="KilnUnavailableException"/> (a <see cref="NotSupportedException"/>) naming it.
    /// </summary>
    [RequiresCapability(Spawn.Caps.Components)]
    public IReadOnlyList<SpawnComponent>? Components { get; init; }
}

/// <summary>The game (or Kiln) refused a spawn; <see cref="Code"/> is the native result code. <see cref="Spawn.TryEntity(string, WorldPosition, float, SpawnOptions?)"/>
/// and <see cref="Spawn.TryItem"/> report the same refusal as a <see cref="SpawnResult"/> instead of throwing.</summary>
public sealed class SpawnException(string message, int code) : Exception(message)
{
    /// <summary>The native result code: 1 invalid argument, 2 unknown template or entity, any other value means the
    /// engine refused (kiln.log has the game's reason).</summary>
    public int Code { get; } = code;
}

/// <summary>The answer to <see cref="Spawn.TryEntity(string, WorldPosition, float, SpawnOptions?)"/> and
/// <see cref="Spawn.TryItem"/>: the new entity, or why the game (or kiln.spawn) refused. Since 0.2.0-dev.27.</summary>
/// <param name="Ok">True when the entity was created.</param>
/// <param name="Entity">The new entity with its serial, so a stale id is noticed later (<see cref="EntityRef.IsAlive"/>);
/// <see cref="EntityRef.None"/> when refused. The serial is 0 (<see cref="EntityRef.HasSerial"/> false) when no entity
/// source could stamp it at once.</param>
/// <param name="Reason">Null when <see cref="Ok"/>; else why: an unknown template, an invalid position or request, or
/// the engine's refusal (kiln.log has the game's own reason).</param>
/// <param name="Code">The native result code: 0 when <see cref="Ok"/>, else the code a <see cref="SpawnException"/>
/// would carry (2 unknown template, 1 invalid argument, other values: the engine refused).</param>
[ServerOnly]
public sealed record SpawnResult(bool Ok, EntityRef Entity, string? Reason, int Code) : IKilnResult;

/// <summary>
/// Creates and destroys server-world entities from templates (creatures, item drops, props), and keeps a per-world
/// list of what Kiln spawned so it can be removed again: spawned entities can persist in the save.
/// </summary>
/// <remarks>
/// Everything that touches the world runs on the tick thread (a mod's handlers, <c>OnLoad</c> and continuations after
/// <c>await</c> already do); other threads get <see cref="InvalidOperationException"/>. The tasks complete before the
/// call returns (the engine creates the entity at once); game programs see the entity from the next sim step. Entity
/// ids change after a server restart; Kiln re-finds tracked entities by itself.
/// <para>Server side only: a dedicated server, or a game client while it hosts a world. Capabilities
/// (<see cref="Capabilities"/>): <c>kiln.spawn</c> (the service is here), <c>spawn.world</c> (the server world runs:
/// pending until its save is loaded, and again after a hosted world closed) and <c>spawn.components</c>
/// (<see cref="SpawnOptions.Components"/>). A member that needs one that is off throws
/// <see cref="KilnUnavailableException"/> naming it; that is a <see cref="NotSupportedException"/>, as before.</para>
/// </remarks>
[ServerOnly]
public static unsafe partial class Spawn
{
    // ---- native layout (kiln_spawn.h) ----
    [StructLayout(LayoutKind.Sequential)]
    private struct GuidBytes
    {
        public fixed byte B[16];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Vec3
    {
        public double X, Y, Z;
        public Vec3(WorldPosition p) { X = p.X; Y = p.Y; Z = p.Z; }
        public WorldPosition ToPosition() => new(X, Y, Z);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Request
    {
        public uint Size;
        public uint Flags;
        public GuidBytes Template;
        public NativeStr TemplateName;
        public Vec3 Position;
        public float Yaw;
        public int Level;
        public NativeStr Tag;
        public NativeStr Origin;
        // appended later in v1 (KILN_SPAWN_CAP_COMPONENTS)
        public NativeComponent* Components;
        public uint ComponentCount;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeComponent
    {
        public uint Hash;
        public uint Flags;
        public byte* Data;
        public ulong Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeTemplate
    {
        public uint Size;
        public uint Kind;
        public GuidBytes Guid;
        public fixed byte Name[128];
        public fixed byte Display[64];
        public uint Source;
        public uint Flags;
        // appended in 0.2.0-dev.32.18 (an older kiln.spawn leaves them 0: no KILN_TEMPLATE_FLAG_FAMILY)
        public uint Family;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeTracked
    {
        public uint Size;
        public uint Entity;
        public ulong Serial;
        public GuidBytes Template;
        public Vec3 Position;
        public Vec3 SpawnPosition;
        public long SpawnedUnix;
        public uint State;
        public uint Flags;
        public fixed byte Tag[64];
        public fixed byte Origin[64];
        public fixed byte Name[128];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSnapshot
    {
        public uint Size;
        public uint HasTemplate;
        public GuidBytes Template;
        public Vec3 Position;
        public fixed float Rotation[4];
        public float Yaw;
        public uint Tracked;
        public ulong Serial;
        public long SpawnTime;
        public uint HasSpawnTime;
        public uint Parent;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeCleanup
    {
        public uint Size;
        public uint Destroyed;
        public uint Missing;
        public uint Kept;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<Request*, uint*, int> Spawn;
        public delegate* unmanaged[Cdecl]<uint, uint, Vec3, int, uint, NativeStr, NativeStr, uint*, int> SpawnItem;
        public delegate* unmanaged[Cdecl]<uint, int> Destroy;
        public delegate* unmanaged[Cdecl]<uint, NativeSnapshot*, int> EntityInfo;
        public delegate* unmanaged[Cdecl]<GuidBytes*, NativeStr, Vec3, double, uint*, nuint, nuint*, int> Find;
        public delegate* unmanaged[Cdecl]<NativeStr, NativeTemplate*, int> TemplateFind;
        public delegate* unmanaged[Cdecl]<GuidBytes*, NativeTemplate*, int> TemplateGet;
        public delegate* unmanaged[Cdecl]<nuint> TemplateCount;
        public delegate* unmanaged[Cdecl]<nuint, NativeTemplate*, int> TemplateAt;
        public delegate* unmanaged[Cdecl]<nuint> TrackedCount;
        public delegate* unmanaged[Cdecl]<nuint, NativeTracked*, int> TrackedAt;
        public delegate* unmanaged[Cdecl]<NativeStr, NativeStr, NativeCleanup*, int> Cleanup;
        public delegate* unmanaged[Cdecl]<uint*, int> Refresh;
        public delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, int> WorldKey;
        public delegate* unmanaged[Cdecl]<uint> WorldState;
        // appended later in v1 (check Header.Size)
        public delegate* unmanaged[Cdecl]<uint> Capabilities;
    }

    // since 0.2.0-dev.32 (the Gate): spawn and destroy with the caller's owner, so the Gate's records of worldState's spawn
    // and destroy actions name the mod (Conflicts). The same calls at once.
    [StructLayout(LayoutKind.Sequential)]
    private struct TableBy
    {
        public Table Base;
        public delegate* unmanaged[Cdecl]<ulong, Request*, uint*, int> SpawnBy;
        public delegate* unmanaged[Cdecl]<ulong, uint, int> DestroyBy;
    }

    private static TableBy* By(Table* t) => t != null && t->Header.Size >= (uint)sizeof(TableBy) ? (TableBy*)t : null;

    private const int V1RequestSize = 104;

    private const int Ok = 0, InvalidArgument = 1, NotFound = 2, Unavailable = 3, WrongThread = 4;

    private static Table* _table;

    private static Table* T => _table != null ? _table : (_table = Services.Get<Table>("kiln.spawn", 1));

    /// <summary>True when the native service is loaded and usable on this game build (capability <c>kiln.spawn</c>;
    /// <see cref="Capabilities.Why"/> says why not).</summary>
    [AnyThread]
    public static bool Available => T != null;

    // ---- spawning ----

    /// <summary>Spawns a template by name ("Enemy_Vukah_Melee"), display name ("Vukah") or GUID text at
    /// <paramref name="position"/> (metres; placed exactly there, so pick a point on the ground), turned
    /// <paramref name="yawDegrees"/> about the up axis.</summary>
    /// <example><code>
    /// var at = World.Position(player.Entity.Id);
    /// if (at is { } p)
    /// {
    ///     EntityId enemy = await Spawn.Entity("Enemy_Vukah_Melee", new WorldPosition(p.X + 3, p.Y, p.Z));
    ///     Log.Info($"spawned {enemy}");
    /// }
    /// </code></example>
    [TickThreadOnly]
    [RequiresCapability(Caps.World)]
    public static Task<EntityId> Entity(string template, WorldPosition position, float yawDegrees = 0, SpawnOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(template);
        if (System.Guid.TryParse(template, out var g)) return Entity(g, position, yawDegrees, options);
        return Run(() => SpawnCore(default, template, position, yawDegrees, options));
    }

    /// <summary>Spawns a template by GUID (see <see cref="TemplateInfo.Id"/>).</summary>
    [TickThreadOnly]
    [RequiresCapability(Caps.World)]
    public static Task<EntityId> Entity(Guid template, WorldPosition position, float yawDegrees = 0, SpawnOptions? options = null)
    {
        if (template == System.Guid.Empty) throw new ArgumentException("empty template GUID", nameof(template));
        return Run(() => SpawnCore(template, null, position, yawDegrees, options));
    }

    /// <summary>Spawns a template like <see cref="Entity(string, WorldPosition, float, SpawnOptions?)"/> and reports
    /// the engine's refusal as a result instead of a <see cref="SpawnException"/>: <see cref="SpawnResult.Ok"/> false
    /// with the reason. The entity comes back as an <see cref="EntityRef"/>. Posts <see cref="EntitySpawnedEvent"/>.
    /// Since 0.2.0-dev.27.</summary>
    /// <exception cref="ArgumentException">The template is unknown (ask <see cref="Lookup"/> first), or the position
    /// or the options are invalid.</exception>
    /// <exception cref="KilnUnavailableException"><c>kiln.spawn</c> is off, the server world does not run yet
    /// (<c>spawn.world</c>), or <see cref="SpawnOptions.Components"/> is set and <c>spawn.components</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly]
    [RequiresCapability(Caps.World)]
    public static SpawnResult TryEntity(string template, WorldPosition position, float yawDegrees = 0, SpawnOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(template);
        RequireTickThread("Spawn.TryEntity");
        return System.Guid.TryParse(template, out var g)
            ? Try(() => SpawnCore(g, null, position, yawDegrees, options), nameof(template))
            : Try(() => SpawnCore(default, template, position, yawDegrees, options), nameof(template));
    }

    /// <summary>Spawns a template by GUID like <see cref="Entity(Guid, WorldPosition, float, SpawnOptions?)"/>, with the
    /// answer as a result (see <see cref="TryEntity(string, WorldPosition, float, SpawnOptions?)"/>). Since 0.2.0-dev.27.</summary>
    /// <exception cref="ArgumentException">The GUID is empty or no template has it, or the position or the options are
    /// invalid.</exception>
    /// <exception cref="KilnUnavailableException">As for the overload by name.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly]
    [RequiresCapability(Caps.World)]
    public static SpawnResult TryEntity(Guid template, WorldPosition position, float yawDegrees = 0, SpawnOptions? options = null)
    {
        if (template == System.Guid.Empty) throw new ArgumentException("empty template GUID", nameof(template));
        RequireTickThread("Spawn.TryEntity");
        return Try(() => SpawnCore(template, null, position, yawDegrees, options), nameof(template));
    }

    /// <summary>Drops an item like <see cref="Item"/>, named by its <see cref="ItemId"/>, with the answer as a result
    /// (see <see cref="TryEntity(string, WorldPosition, float, SpawnOptions?)"/>). The item id is not checked against the
    /// game's item registry (look ids up with Kiln.Items). Since 0.2.0-dev.27.</summary>
    /// <exception cref="ArgumentException">The item id is 0, the amount is not 1..65535, or the position is invalid.</exception>
    /// <exception cref="KilnUnavailableException"><c>kiln.spawn</c> is off, or the server world does not run yet
    /// (<c>spawn.world</c>).</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly]
    [RequiresCapability(Caps.World)]
    public static SpawnResult TryItem(ItemId item, int amount, WorldPosition position, int level = 0, SpawnOptions? options = null)
    {
        if (item.Value == 0) throw new ArgumentException("item id 0", nameof(item));
        ArgumentOutOfRangeException.ThrowIfLessThan(amount, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(amount, 65535);
        RequireTickThread("Spawn.TryItem");
        return Try(() => ItemCore(item.Value, amount, position, level, options), nameof(item));
    }

    // Match the native spawn transform's signed 32.32 rounding before placement checks.
    internal static WorldPosition OwnedTransientPosition(WorldPosition p)
    {
        static double Snap(double value) => Math.Round(value * 4294967296.0, MidpointRounding.AwayFromZero) / 4294967296.0;
        return new(Snap(p.X), Snap(p.Y), Snap(p.Z));
    }

    // Owned restoration captures the stamped body before any public spawn handler can replace it.
    internal static SpawnResult TrySpawnOwnedTransient(Guid template, WorldPosition position)
    {
        RequireTickThread("OwnedEntityRecords.Restore");
        var options = new SpawnOptions { Flags = SpawnFlags.Transient | SpawnFlags.NoTrack };
        return Try(() => SpawnRaw(Require("OwnedEntityRecords.Restore"), template, null, position, 0, options, null, 0, publish: false), nameof(template));
    }

    internal static void PublishOwnedSpawn(EntityRef body, Guid template, WorldPosition position)
    {
        if (Events.HasSubscribers<EntitySpawnedEvent>())
            Events.Post(new EntitySpawnedEvent(body.Id, SpawnedKind.Entity, template, null, position, 0, 0, null, Origin));
    }

    // The one error rule over SpawnCore's exceptions: an unknown template or a bad request is the caller's argument,
    // an unavailable capability passes through, and only the engine's own refusal is a result.
    private static SpawnResult Try(Func<EntityId> spawn, string argument)
    {
        EntityId id;
        try
        {
            id = spawn();
        }
        catch (SpawnException e) when (e.Code is NotFound or InvalidArgument)
        {
            throw new ArgumentException(e.Message, e.Code == NotFound ? argument : null, e);
        }
        catch (SpawnException e)
        {
            return new SpawnResult(false, EntityRef.None, e.Message, e.Code);
        }
        // The serial, when an entity source can stamp the new entity at once; else a ref that only knows the id.
        var made = new EntityRef(id, 0);
        try
        {
            if (EntityRef.Of(id) is { IsNone: false } stamped) made = stamped;
        }
        catch (KilnUnavailableException)
        {
            // no entity source (identity.entities): the id alone
        }
        return new SpawnResult(true, made, null, Ok);
    }

    /// <summary>Spawns <paramref name="count"/> (at least 1) copies on a circle of radius <paramref name="spread"/> around
    /// <paramref name="center"/> (the admin "spawn N enemies near a player"). Faults only if none could be spawned.</summary>
    [TickThreadOnly]
    [RequiresCapability(Caps.World)]
    public static Task<IReadOnlyList<EntityId>> Group(string template, WorldPosition center, int count, double spread = 4,
        SpawnOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(template);
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        RequireTickThread("Spawn.Group");
        var ids = new List<EntityId>();
        Exception? first = null;
        for (var i = 0; i < count; i++)
        {
            var a = i * (2 * Math.PI) / count;
            var r = count > 1 ? spread : 0;
            var p = new WorldPosition(center.X + Math.Cos(a) * r, center.Y, center.Z + Math.Sin(a) * r);
            var yaw = (float)(a * 180 / Math.PI + 180);  // face the centre
            try
            {
                ids.Add(System.Guid.TryParse(template, out var g)
                    ? SpawnCore(g, null, p, yaw, options)
                    : SpawnCore(default, template, p, yaw, options));
            }
            catch (Exception e) when (e is SpawnException or NotSupportedException)
            {
                first ??= e;
                if (e is KilnUnavailableException { Capability: Caps.Service or Caps.Components }) break;
            }
        }
        return ids.Count == 0 && first != null
            ? Task.FromException<IReadOnlyList<EntityId>>(first)
            : Task.FromResult<IReadOnlyList<EntityId>>(ids);
    }

    /// <summary>Drops <paramref name="amount"/> (1..65535) of an item (the game's ItemId, e.g. from kiln.items) as a
    /// loose pickup at <paramref name="position"/>: the game's generic pickup with gravity, collected like loot. It
    /// falls once a player is near (the server does not simulate empty areas). Not saved by the game.</summary>
    [TickThreadOnly]
    [RequiresCapability(Caps.World)]
    public static Task<EntityId> Item(uint itemId, int amount, WorldPosition position, int level = 0, SpawnOptions? options = null)
    {
        if (itemId == 0) throw new ArgumentException("item id 0", nameof(itemId));
        ArgumentOutOfRangeException.ThrowIfLessThan(amount, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(amount, 65535);
        return Run(() => ItemCore(itemId, amount, position, level, options));
    }

    private static EntityId ItemCore(uint itemId, int amount, WorldPosition position, int level, SpawnOptions? options)
    {
        var t = Require("Spawn.Item");
        uint id = 0;
        int rc;
        var tagBytes = Utf8(options?.Tag ?? "item");
        var originBytes = Utf8(Origin);
        fixed (byte* tag = tagBytes)
        fixed (byte* origin = originBytes)
        {
            HookWarning("spawn_item");
            rc = t->SpawnItem(itemId, (uint)amount, new Vec3(position), Math.Max(level, options?.Level ?? 0),
                (uint)(options?.Flags ?? SpawnFlags.None), new NativeStr { Ptr = tag, Len = (nuint)tagBytes.Length },
                new NativeStr { Ptr = origin, Len = (nuint)originBytes.Length }, &id);
        }
        Check(rc, $"item {itemId} x{amount}");
        if (Events.HasSubscribers<EntitySpawnedEvent>())
            Events.Post(new EntitySpawnedEvent(new EntityId(id), SpawnedKind.Item, null, null, position, itemId, amount, options?.Tag, Origin));
        return new EntityId(id);
    }

    /// <summary>True when this kiln.spawn honours <see cref="SpawnOptions.Components"/> (capability
    /// <c>spawn.components</c>).</summary>
    [AnyThread]
    public static bool SupportsComponents
    {
        get
        {
            var t = T;
            if (t == null || t->Header.Size < (uint)sizeof(Table)) return false;
            return (t->Capabilities() & 1) != 0;
        }
    }

    private static EntityId SpawnCore(Guid guid, string? name, WorldPosition p, float yaw, SpawnOptions? options)
    {
        var t = Require("Spawn.Entity");
        var comps = options?.Components;
        if (comps is { Count: > 0 })
        {
            if (!SupportsComponents)
            {
                Rows.Ensure();
                throw ServiceCaps.Unavailable(Caps.Components, "SpawnOptions.Components needs a newer kiln.spawn on this server");
            }
            if (comps.Count > 64) throw new ArgumentException("at most 64 extra spawn components", nameof(options));
            return SpawnWithComponents(t, guid, name, p, yaw, options!, comps);
        }
        return SpawnRaw(t, guid, name, p, yaw, options, null, 0);
    }

    private static EntityId SpawnWithComponents(Table* t, Guid guid, string? name, WorldPosition p, float yaw,
        SpawnOptions options, IReadOnlyList<SpawnComponent> comps)
    {
        // Pin every component's bytes for the duration of the native call (the engine copies them at once).
        var handles = new GCHandle[comps.Count];
        var native = stackalloc NativeComponent[comps.Count];
        try
        {
            for (var i = 0; i < comps.Count; i++)
            {
                var c = comps[i] ?? throw new ArgumentException($"Components[{i}] is null", nameof(options));
                if (c.Data is not { Length: > 0 }) throw new ArgumentException($"Components[{i}] has no data", nameof(options));
                handles[i] = GCHandle.Alloc(c.Data, GCHandleType.Pinned);
                native[i] = new NativeComponent
                {
                    Hash = c.Hash, Data = (byte*)handles[i].AddrOfPinnedObject(), Size = (ulong)c.Data.Length,
                };
            }
            return SpawnRaw(t, guid, name, p, yaw, options, native, (uint)comps.Count);
        }
        finally
        {
            foreach (var h in handles)
                if (h.IsAllocated) h.Free();
        }
    }

    private static EntityId SpawnRaw(Table* t, Guid guid, string? name, WorldPosition p, float yaw, SpawnOptions? options,
        NativeComponent* comps, uint compCount, bool publish = true)
    {
        var req = new Request
        {
            // A v1 native without the appended fields reads only the first 104 bytes; send the short size then.
            Size = compCount > 0 ? (uint)sizeof(Request) : (uint)V1RequestSize,
            Components = comps,
            ComponentCount = compCount,
            Flags = (uint)(options?.Flags ?? SpawnFlags.None),
            Position = new Vec3(p),
            Yaw = yaw,
            Level = options?.Level ?? 0,
        };
        if (guid != System.Guid.Empty) WriteGuid(guid, &req.Template);
        uint id = 0;
        int rc;
        var nameBytes = Utf8(name ?? "");
        var tagBytes = Utf8(options?.Tag ?? "");
        var originBytes = Utf8(Origin);
        fixed (byte* n = nameBytes)
        fixed (byte* tag = tagBytes)
        fixed (byte* o = originBytes)
        {
            req.TemplateName = new NativeStr { Ptr = n, Len = (nuint)nameBytes.Length };
            req.Tag = new NativeStr { Ptr = tag, Len = (nuint)tagBytes.Length };
            req.Origin = new NativeStr { Ptr = o, Len = (nuint)originBytes.Length };
            HookWarning("spawn");
            var owner = Services.CallerOwner;
            rc = By(t) is var by && by != null && owner != 0 ? by->SpawnBy(owner, &req, &id) : t->Spawn(&req, &id);
        }
        Check(rc, name ?? guid.ToString());
        if (publish && Events.HasSubscribers<EntitySpawnedEvent>())
            Events.Post(new EntitySpawnedEvent(new EntityId(id), SpawnedKind.Entity, guid == System.Guid.Empty ? null : guid, name, p,
                0, 0, options?.Tag, Origin));
        return new EntityId(id);
    }

    // ---- destroy / inspect / find ----

    /// <summary>Destroys the entity <paramref name="entity"/> was captured from, now (and drops its tracked record).
    /// False, and nothing is destroyed, when that entity is gone: its id no longer exists, or names another entity by
    /// now (ids are handed out again when a world is set up). A ref without a serial (<see cref="EntityRef.HasSerial"/>
    /// false) can only tell that the id exists. Posts <see cref="EntityDestroyedEvent"/> like
    /// <see cref="Destroy(EntityId)"/>. Since 0.2.0-dev.27.</summary>
    /// <exception cref="ArgumentException">The entity is a player.</exception>
    /// <exception cref="KilnUnavailableException"><c>kiln.spawn</c> or <c>spawn.destroy</c> is off, or no service
    /// supplies entity serials (<c>identity.entities</c>).</exception>
    [TickThreadOnly]
    [RequiresCapability(Caps.Destroy)]
    public static bool DestroyIfAlive(EntityRef entity)
    {
        if (entity.IsNone) return false;
        if (entity.Id.IsPlayer) throw new ArgumentException("players cannot be destroyed", nameof(entity));
        Require("Spawn.DestroyIfAlive");
        return entity.IsAlive && Destroy(entity.Id);
    }

    /// <summary>Destroys a non-player entity now (and drops its tracked record). False if it does not exist.</summary>
    [TickThreadOnly]
    [RequiresCapability(Caps.Destroy)]
    public static bool Destroy(EntityId entity)
    {
        if (entity.IsNone) return false;
        if (entity.IsPlayer) throw new ArgumentException("players cannot be destroyed", nameof(entity));
        var watched = Events.HasSubscribers<EntityDestroyedEvent>();
        var info = watched ? Inspect(entity) : null;
        var table = Require("Spawn.Destroy");
        HookWarning("destroy");
        var owner = Services.CallerOwner;
        var rc = By(table) is var by && by != null && owner != 0 ? by->DestroyBy(owner, entity.Value) : table->Destroy(entity.Value);
        if (rc == NotFound) return false;
        Check(rc, $"destroy {entity}", Caps.Destroy);
        if (watched) Events.Post(new EntityDestroyedEvent(entity, info?.Template, info?.TemplateName, info?.Position, "destroy", Origin));
        return true;
    }

    /// <summary>Whether the entity exists right now.</summary>
    [TickThreadOnly]
    [RequiresCapability(Caps.Service)]
    public static bool Exists(EntityId entity) => Inspect(entity) is not null;

    /// <summary>The entity's template and transform, or null when it does not exist.</summary>
    [TickThreadOnly]
    [RequiresCapability(Caps.Service)]
    public static EntityInfo? Inspect(EntityId entity)
    {
        if (entity.IsNone) return null;
        var s = new NativeSnapshot { Size = (uint)sizeof(NativeSnapshot) };
        var rc = Require("Spawn.Inspect")->EntityInfo(entity.Value, &s);
        if (rc == NotFound) return null;
        Check(rc, $"inspect {entity}", Caps.Service);
        Guid? tmpl = s.HasTemplate != 0 ? ReadGuid(&s.Template) : null;
        return new EntityInfo(entity, tmpl, tmpl is { } g ? Template(g)?.Name : null, s.Position.ToPosition(), s.Yaw,
            s.Tracked != 0, s.Serial, s.HasSpawnTime != 0 ? s.SpawnTime : null, new EntityId(s.Parent))
        {
            ItemId = PlacedItemOf(entity)
        };
    }

    private static volatile bool _worldAssemblyUnavailable;

    // The item id of the entity's UsedItem component (the item that placed it), read on the tick thread while the
    // snapshot is live; 0 when kiln.world or Kiln.World.dll is unavailable, the entity has none, or the component
    // carries the game's empty-item sentinel (0 or uint.MaxValue).
    private static uint PlacedItemOf(EntityId entity)
    {
        if (_worldAssemblyUnavailable) return 0;
        try
        {
            return PlacedItemFromWorld(entity);
        }
        catch (Exception e) when (e is FileNotFoundException or FileLoadException or TypeLoadException or BadImageFormatException or MissingMethodException)
        {
            _worldAssemblyUnavailable = true;
            return 0;
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException)
        {
            // kiln.world is off or cannot read here: named from the template chain
            return 0;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static uint PlacedItemFromWorld(EntityId entity)
    {
        if (!World.Available || !World.TryRead<uint>(entity, "UsedItem", out var item)) return 0;
        if (!BitConverter.IsLittleEndian) item = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(item);
        return item == uint.MaxValue ? 0u : item;
    }

    /// <summary>Entities of a template within <paramref name="radius"/> metres of <paramref name="near"/> (null: the
    /// whole world), nearest first.</summary>
    [TickThreadOnly]
    [RequiresCapability(Caps.Entities)]
    public static IReadOnlyList<EntityId> Find(Guid template, WorldPosition? near = null, double radius = 0, int max = 256) =>
        FindCore(template, null, near, radius, max);

    /// <summary>Number of entities in the server world right now.</summary>
    [TickThreadOnly]
    [RequiresCapability(Caps.Entities)]
    public static int EntityCount
    {
        get
        {
            FindCore(System.Guid.Empty, null, null, 0, 1, out var total);
            return checked((int)total);
        }
    }

    /// <summary>Entities whose template name contains <paramref name="nameContains"/> (case-insensitive).</summary>
    [TickThreadOnly]
    [RequiresCapability(Caps.Entities)]
    public static IReadOnlyList<EntityId> FindByName(string nameContains, WorldPosition? near = null, double radius = 0, int max = 256)
    {
        ArgumentException.ThrowIfNullOrEmpty(nameContains);
        return FindCore(System.Guid.Empty, nameContains, near, radius, max);
    }

    private static IReadOnlyList<EntityId> FindCore(Guid guid, string? filter, WorldPosition? near, double radius, int max) =>
        FindCore(guid, filter, near, radius, max, out _);

    private static IReadOnlyList<EntityId> FindCore(Guid guid, string? filter, WorldPosition? near, double radius, int max, out nuint total)
    {
        var t = Require("Spawn.Find");
        max = Math.Clamp(max, 1, Array.MaxLength);
        var buf = new uint[Math.Min(max, 1024)];
        nuint count = 0;
        var g = default(GuidBytes);
        if (guid != System.Guid.Empty) WriteGuid(guid, &g);
        var fb = Utf8(filter ?? "");
        // The native call reports all hits, not just those copied. Grow to the actual result, not a caller's
        // upper bound (often Int32.MaxValue for selectors), and pass exactly the capacity of the pinned array.
        int n;
        while (true)
        {
            int rc;
            fixed (uint* o = buf)
            fixed (byte* f = fb)
                rc = t->Find(guid != System.Guid.Empty ? &g : null, new NativeStr { Ptr = f, Len = (nuint)fb.Length },
                    near is { } c ? new Vec3(c) : default, near is null ? 0 : radius, o, (nuint)buf.Length, &count);
            Check(rc, "find", Caps.Entities);
            n = (int)Math.Min(count, (nuint)max);
            if (n <= buf.Length) break;
            buf = new uint[n];
        }
        total = count;
        var list = new EntityId[n];
        for (var i = 0; i < n; i++) list[i] = new EntityId(buf[i]);
        return list;
    }

    // ---- templates (any thread) ----

    /// <summary>What an entity of a template is called (EntityInfo, TrackedEntity): the template's display name, else derived from
    /// the name, else from the entity's id. Never throws.</summary>
    internal static (string Name, DisplayNameSource Source) NameOf(Guid? template, string? templateName, EntityId entity) =>
        NameOf(template, templateName, entity, 0);

    /// <summary>What an entity is called (EntityInfo): the placing item's name when <paramref name="itemId"/> is valid
    /// and the template passes <see cref="IsPlacedProp(TemplateInfo?)"/>, else the template chain. One template lookup;
    /// never throws.</summary>
    internal static (string Name, DisplayNameSource Source) NameOf(Guid? template, string? templateName, EntityId entity, uint itemId)
    {
        TemplateInfo? t = null;
        if (template is { } g && g != System.Guid.Empty)
        {
            try { t = Template(g); }
            catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException)
            {
                // named from the name below
            }
        }
        if (itemId is not 0 and not uint.MaxValue && IsPlacedProp(t))
        {
            var (name, source) = DisplayNames.Item(itemId, null);
            if (source != DisplayNameSource.Derived && DisplayNames.Clean(name) is { } clean) return (clean, source);
        }
        if (t is not null) return (t.DisplayName, t.DisplayNameSource);
        return (DisplayNames.Derived(templateName, entity.IsNone ? null : $"entity_{entity.Value:x8}"), DisplayNameSource.Derived);
    }

    // The placed-item-name gate (since 0.2.0-dev.33.7, kiln#303): whether the template's record says the entity is
    // something the game places and keeps — a building prop, a showcase, a factory, a bed, a feeder — so the item that
    // placed it names it (EntityInfo.DisplayName, as PlacedProp does). Fail-closed in every direction the record does
    // not clearly place it: a template Kiln cannot find, a family the build does not name (""), a NeverSaved the build
    // does not report (null), DoNotSave or LifeTime templates (a projectile, bait or timed effect: naming an arrow
    // after the bow that fired it would be wrong), the living families ("Animal", "Npc", "Npc_Townsfolk"), Kind
    // Creature or Npc outside concrete non-living prop families (a wild animal, an NPC with no family, or a future
    // renamed living family), and PLACEMENT_HELPER_* animal spawners outside concrete non-living prop families. A game
    // update that changes what the record says must not rename an arrow after its bow. Any thread (Spawn.Template is
    // any thread).
    internal static bool IsPlacedProp(Guid? template)
    {
        if (template is not { } g || g == System.Guid.Empty) return false;
        TemplateInfo? t;
        try { t = Template(g); }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException)
        {
            return false;  // kiln.spawn is off or the build changed: the template chain names the entity
        }
        return IsPlacedProp(t);
    }

    // The gate over the record itself (the tests' fake template lists answer through it).
    internal static bool IsPlacedProp(TemplateInfo? t)
    {
        if (t is null) return false;                                                // the template list does not know it
        if (t.Family.Length == 0) return false;                                     // the build does not name the family
        if (t.NeverSaved is not false) return false;                                // null: unknown; true: DoNotSave (projectile, bait)
        if (t.Expires) return false;                                                // LifeTime: the game removes it (projectile, timed effect)
        if (t.Family is "Animal" or "Npc" or "Npc_Townsfolk") return false;         // a creature or villager, however it was placed
        if (t.Kind is TemplateKind.Creature or TemplateKind.Npc && !IsPropFamily(t.Family)) return false;
        if (!IsPropFamily(t.Family) && IsPlacementHelper(t.Name)) return false;     // animal/pet placement helper if family is renamed
        return true;
    }

    private static bool IsPropFamily(string family) => family is
        "Altar" or "Container" or "Factory" or "Plant" or "Prop" or "Sign" or "Switch" or "Teleporter" or "Tombstone" or "Water";

    private static bool IsPlacementHelper(string? name) =>
        name is not null && (name.StartsWith("PLACEMENT_HELPER_", StringComparison.OrdinalIgnoreCase) ||
                             name.StartsWith("Z_PLACEMENT_HELPER_", StringComparison.OrdinalIgnoreCase));

    /// <summary>A template by name, display name or GUID text; null if unknown.</summary>
    [AnyThread]
    public static TemplateInfo? Lookup(string name)
    {
        var t = T;
        if (t == null || string.IsNullOrEmpty(name)) return null;
        var info = new NativeTemplate { Size = (uint)sizeof(NativeTemplate) };
        var b = Utf8(name);
        int rc;
        fixed (byte* p = b) rc = t->TemplateFind(new NativeStr { Ptr = p, Len = (nuint)b.Length }, &info);
        IReadOnlyDictionary<long, string>? families = null;
        return rc == Ok ? ToInfo(&info, ref families) : null;
    }

    // Tests: what Template answers for a GUID in place of the build's template list (null: the real list).
    // Since 0.2.0-dev.33.7.
    internal static Func<Guid, TemplateInfo?>? TemplateOverride;
    // Tests: count of templates in kiln.spawn's catalog in place of the native service (null: native TemplateCount).
    internal static Func<int>? TemplateCountOverride;

    /// <summary>Number of templates currently known to kiln.spawn's catalog (0 when unavailable). Zero-allocation O(1) read.</summary>
    internal static int TemplateCount
    {
        get
        {
            if (TemplateCountOverride is { } f) return f();
            var t = T;
            return t != null ? (int)t->TemplateCount() : 0;
        }
    }

    /// <summary>A template by GUID; null if unknown.</summary>
    [AnyThread]
    public static TemplateInfo? Template(Guid id)
    {
        if (TemplateOverride is { } f) return f(id);  // tests stand in for the build's template list
        var t = T;
        if (t == null) return null;
        var g = default(GuidBytes);
        WriteGuid(id, &g);
        var info = new NativeTemplate { Size = (uint)sizeof(NativeTemplate) };
        IReadOnlyDictionary<long, string>? families = null;
        return t->TemplateGet(&g, &info) == Ok ? ToInfo(&info, ref families) : null;
    }

    /// <summary>Every known template (the game's loaded templates plus Kiln's catalog), sorted by name.</summary>
    [AnyThread]
    public static IReadOnlyList<TemplateInfo> Templates
    {
        get
        {
            var t = T;
            if (t == null) return [];
            var n = (int)t->TemplateCount();
            var list = new List<TemplateInfo>(n);
            IReadOnlyDictionary<long, string>? families = null;  // looked up once for the list, not once per template
            for (var i = 0; i < n; i++)
            {
                var info = new NativeTemplate { Size = (uint)sizeof(NativeTemplate) };
                if (t->TemplateAt((nuint)i, &info) == Ok) list.Add(ToInfo(&info, ref families));
            }
            return list;
        }
    }

    // ---- tracking ----

    /// <summary>What Kiln spawned in this world and has not removed yet (live or not found right now).</summary>
    [AnyThread]
    public static IReadOnlyList<TrackedEntity> Tracked
    {
        get
        {
            var t = T;
            if (t == null) return [];
            var n = (int)t->TrackedCount();
            var list = new List<TrackedEntity>(n);
            for (var i = 0; i < n; i++)
            {
                var r = new NativeTracked { Size = (uint)sizeof(NativeTracked) };
                if (t->TrackedAt((nuint)i, &r) != Ok) continue;
                list.Add(new TrackedEntity(r.Serial, new EntityId(r.Entity), ReadGuid(&r.Template), Text(r.Name, 128),
                    r.Position.ToPosition(), r.SpawnPosition.ToPosition(), DateTimeOffset.FromUnixTimeSeconds(r.SpawnedUnix),
                    r.State == 0, (SpawnFlags)r.Flags, Text(r.Tag, 64), Text(r.Origin, 64)));
            }
            return list;
        }
    }

    /// <summary>Destroys tracked entities (all, or those with <paramref name="tag"/> / spawned by
    /// <paramref name="origin"/>) and drops records whose entity is gone.</summary>
    [TickThreadOnly]
    [RequiresCapability(Caps.World)]
    public static CleanupResult CleanupTracked(string? tag = null, string? origin = null)
    {
        var t = Require("Spawn.CleanupTracked");
        var watched = Events.HasSubscribers<EntityDestroyedEvent>()
            ? Tracked.Where(e => e.IsLive && (string.IsNullOrEmpty(tag) || e.Tag == tag) && (string.IsNullOrEmpty(origin) || e.Origin == origin)).ToList()
            : null;
        var r = new NativeCleanup { Size = (uint)sizeof(NativeCleanup) };
        var tb = Utf8(tag ?? "");
        var ob = Utf8(origin ?? "");
        int rc;
        fixed (byte* tp = tb)
        fixed (byte* op = ob)
        {
            HookWarning("cleanup");
            rc = t->Cleanup(new NativeStr { Ptr = tp, Len = (nuint)tb.Length }, new NativeStr { Ptr = op, Len = (nuint)ob.Length }, &r);
        }
        Check(rc, "cleanup");
        if (watched is not null)
            foreach (var e in watched)
                if (!Exists(e.Entity))
                    Events.Post(new EntityDestroyedEvent(e.Entity, e.Template, e.TemplateName, e.Position, "cleanup", Origin));
        return new CleanupResult((int)r.Destroyed, (int)r.Missing, (int)r.Kept);
    }

    /// <summary>Re-checks the tracked list against the world now; returns how many are live.</summary>
    [TickThreadOnly]
    [RequiresCapability(Caps.World)]
    public static int Refresh()
    {
        uint live = 0;
        Check(Require("Spawn.Refresh")->Refresh(&live), "refresh");
        return (int)live;
    }

    /// <summary>The question for the row <c>spawn.world</c>: true once the server world runs (its save is loaded). Spawning before
    /// that fails with <see cref="KilnUnavailableException"/> (a <see cref="NotSupportedException"/>): the server steps
    /// its world while it still loads the save.</summary>
    [AnyThread]
    public static bool WorldRunning => T != null && T->WorldState() == 2;

    /// <summary>The world the tracked list belongs to (the world GUID from the save), or null.</summary>
    [AnyThread]
    public static string? WorldKey
    {
        get
        {
            var t = T;
            if (t == null) return null;
            var buf = stackalloc byte[128];
            nuint len = 0;
            return t->WorldKey(buf, 128, &len) == Ok ? Encoding.UTF8.GetString(buf, (int)len) : null;
        }
    }

    // ---- helpers ----

    private static string Origin => ModContext.CurrentMod?.Info.Id ?? "";

    private static void RequireTickThread(string api) => Services.RequireTickThread(api);

    private static Table* Require(string api)
    {
        var t = T;
        if (t == null)
        {
            Rows.Ensure();
            throw ServiceCaps.Unavailable(Caps.Service, "kiln.spawn is unavailable on this server");
        }
        Services.RequireTickThread(api);
        return t;
    }

    private static Task<EntityId> Run(Func<EntityId> f)
    {
        if (!Game.IsTickThread) throw Game.TickRefusal("Spawn", new InvalidOperationException("Spawn must be called on the tick thread (use Scheduler.Post)"));
        try
        {
            return Task.FromResult(f());
        }
        catch (Exception e) when (e is SpawnException or NotSupportedException)
        {
            return Task.FromException<EntityId>(e);
        }
    }

    // Inside a GameSystems.Hook callback (a kiln.types system hook) create and destroy go through as on 0.2.0-dev.28 until
    // the owner decides; the world is in the middle of its step there. One warning per mod and call kind (kiln.spawn
    // itself says it once per call kind for every caller, native ones too).
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Mod, string Kind), byte> HookWarned = new();
    private static void HookWarning(string kind)
    {
        if (!GameSystems.InHookCallback) return;
        var mod = ModContext.CurrentMod;
        if (!HookWarned.TryAdd((mod?.Info.Id ?? "kiln", kind), 0)) return;
        var what = kind is "destroy" or "cleanup" ? "destroyed" : "created";
        var text = $"kiln.spawn: {kind} in a GameSystems.Hook callback: an entity {what} in the middle of the world's step. " +
                   "Allowed as in 0.2.0-dev.28, but unsafe once the game runs its programs on worker threads (a second player " +
                   "in the world); post it with Scheduler.Post. Said once per mod and call kind";
        if (mod is not null) mod.Log.Warn(text);
        else Backend.Current.Log(0, LogLevel.Warn, text);
    }

    // `capability`: what an "unavailable" answer of this call means (the world does not run, or a feature is off).
    private static void Check(int rc, string what, string capability = Caps.World)
    {
        if (rc == Ok) return;
        if (rc == Unavailable) Rows.Refresh();  // the row follows before the exception names it
        throw rc switch
        {
            Unavailable => ServiceCaps.Unavailable(capability, $"kiln.spawn: {what}: unavailable (the world is not running yet, or not on this build)"),
            // On the tick thread kiln.spawn refuses create and destroy only inside the world's step (since 0.2.0-dev.29).
            WrongThread => new InvalidOperationException(Game.IsTickThread
                ? $"kiln.spawn: {what}: refused inside the world's step (a program wrap's stage or a Kiln program), " +
                  "where the entity map must not change; post it (slice.Post in a wrap stage, or Scheduler.Post) so it runs after the step"
                : $"kiln.spawn: {what}: not on the tick thread"),
            NotFound => new SpawnException($"kiln.spawn: {what}: unknown template or entity", rc),
            InvalidArgument => new SpawnException($"kiln.spawn: {what}: invalid argument", rc),
            _ => new SpawnException($"kiln.spawn: {what}: refused by the game (see kiln.log)", rc),
        };
    }

    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);

    private static void WriteGuid(Guid g, GuidBytes* dst) => g.TryWriteBytes(new Span<byte>(dst->B, 16));

    private static Guid ReadGuid(GuidBytes* src) => new(new ReadOnlySpan<byte>(src->B, 16));

    private static string Text(byte* p, int cap)
    {
        var n = 0;
        while (n < cap && p[n] != 0) n++;
        return Encoding.UTF8.GetString(p, n);
    }

    // families: the family names, looked up at the first template that has a family (null until then)
    private static TemplateInfo ToInfo(NativeTemplate* t, ref IReadOnlyDictionary<long, string>? families)
    {
        var family = "";
        if ((t->Flags & FlagFamily) != 0 && (families ??= FamilyNames()).TryGetValue(t->Family, out var name)) family = name;
        return new(ReadGuid(&t->Guid), Text(t->Name, 128), Text(t->Display, 64), (TemplateKind)t->Kind, (t->Source & 1) != 0,
            (t->Source & 2) != 0, (t->Flags & 1) != 0 ? (t->Flags & 2) != 0 : null, (t->Flags & 4) != 0) { Family = family };
    }

    // ---- TemplateInfo.Family (since 0.2.0-dev.32.18) ----
    // kiln.spawn hands over the game's family value (KILN_TEMPLATE_FLAG_FAMILY, from the build's sigdb); its name is the one
    // the running build's kiln.types gives the value in the game's family enum. No value or name is compiled in. The index
    // is made once per type (or test list) and kept: the type table never changes in a process.

    private const uint FlagFamily = 1u << 4;  // KILN_TEMPLATE_FLAG_FAMILY
    private const string FamilyType = "keen::ecs::TemplateFamily";

    private sealed record FamilyIndex(object? Source, IReadOnlyDictionary<long, string> Names);

    private static FamilyIndex? _families;

    /// <summary>Tests: the family enum's values (name, value) in place of kiln.types' (null: kiln.types).</summary>
    internal static IReadOnlyList<(string Name, long Value)>? FamilyValuesOverride;

    private static IReadOnlyDictionary<long, string> FamilyNames()
    {
        var values = FamilyValuesOverride;
        object? source = values;
        if (values is null)
        {
            try
            {
                var type = GameTypes.Find(FamilyType)?.Resolved;
                source = type;
                values = type is { Kind: GameTypeKind.Enum } ? type.EnumValues : null;
            }
            catch (Exception e) when (e is NotSupportedException or InvalidOperationException)  // KilnUnavailableException is a NotSupportedException
            {
                source = null;
                values = null;
            }
        }
        var known = Volatile.Read(ref _families);
        if (known is not null && ReferenceEquals(known.Source, source)) return known.Names;
        var index = new FamilyIndex(source, FamilyMap(values));
        Volatile.Write(ref _families, index);
        return index.Names;
    }

    // One name per value; a value two names share gets none (which one the game means cannot be told), and an empty name
    // is no name.
    internal static Dictionary<long, string> FamilyMap(IReadOnlyList<(string Name, long Value)>? values)
    {
        var names = new Dictionary<long, string>();
        if (values is null) return names;
        var shared = new HashSet<long>();
        foreach (var (name, value) in values)
        {
            if (string.IsNullOrWhiteSpace(name) || shared.Contains(value)) continue;
            if (names.TryAdd(value, name)) continue;
            if (names[value] == name) continue;  // the same name listed twice is still one name
            names.Remove(value);
            shared.Add(value);
        }
        return names;
    }
}
