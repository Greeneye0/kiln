// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>An entity as it was when it was captured: its id and the spawn serial it had then. Entity ids are reused
/// after an entity is destroyed; the serial tells a later entity with the same id apart, so <see cref="IsAlive"/> is
/// false once the id belongs to another spawn. <c>default</c> is <see cref="None"/>. Converts to <see cref="EntityId"/>,
/// so every API that takes an id takes a ref. Capture one with <see cref="Of"/>.</summary>
/// <remarks>When no service supplies entity serials, for example before the first service tick,
/// <see cref="Of"/> for a non-none id and <see cref="IsAlive"/> on a non-none ref throw
/// <see cref="KilnUnavailableException"/> (<c>identity.entities</c>).</remarks>
/// <param name="Id">The entity id.</param>
/// <param name="Serial">An opaque serial from Kiln's identity sources: a player's session, an item's stamp, the entity's
/// spawn stamp, or (since 1.0) kiln.world's incarnation of the id for an entity none of those stamps, such as a prop,
/// station or NPC the save loaded (no SpawnTime). 0 when Kiln could not tell the entity apart when it was captured (then
/// <see cref="IsAlive"/> can only check that the id exists): see <see cref="HasSerial"/>.</param>
public readonly record struct EntityRef(EntityId Id, ulong Serial)
{
    /// <summary>The capability that captures and checks entity serials.</summary>
    internal const string Capability = "identity.entities";

    /// <summary>No entity.</summary>
    public static readonly EntityRef None = default;

    /// <summary>True when this refers to no entity. Test <c>IsNone</c>, not <c>== None</c>: a none id can carry a
    /// non-zero serial, and record equality also compares that serial.</summary>
    public bool IsNone => Id.IsNone;

    /// <summary>True when the ref carries a serial. False: <see cref="IsAlive"/> can only check that the id exists, not
    /// that it is still the same entity.</summary>
    /// <remarks>Since 1.0 a ref from <see cref="Of"/> carries a serial for every server-world entity that kiln.world's
    /// entity lifetime ledger saw born (capability <c>world.entity_incarnation</c>), including ordinary chests,
    /// their linked inventory pages, props, stations and NPCs the save
    /// loaded (no SpawnTime), besides the players, items and spawns that had one before. It is still 0 on a
    /// game build without that capability or while it is off, for an entity that was there before Kiln's hooks went in,
    /// for one whose incarnation the ledger forgot (it forgets every one when it cannot account for a birth or a
    /// retirement), when the ledger stayed busy through every retry of the capture, and in a client-only process.</remarks>
    public bool HasSerial => Serial != 0;

    /// <summary>The entity id, for every API that takes an <see cref="EntityId"/>.</summary>
    public static implicit operator EntityId(EntityRef r) => r.Id;

    /// <summary>Captures the entity's current serial. <see cref="None"/> for <see cref="EntityId.None"/> and for an id
    /// that does not exist.</summary>
    /// <remarks>The serial is the player's session, the item's stamp or the entity's spawn stamp when it has one, as
    /// before 1.0; for any other server-world entity it is kiln.world's incarnation of the id in this world, and 0 where
    /// kiln.world cannot give one (<see cref="HasSerial"/>). Reading the incarnation never throws and never waits: a
    /// ledger that stays busy through a few bounded tries gives a ref without a serial, as before 1.0.</remarks>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    /// <exception cref="KilnUnavailableException">No entity source is registered (<c>identity.entities</c>).</exception>
    [TickThreadOnly]
    public static EntityRef Of(EntityId entity)
    {
        Game.AssertTickThread();
        if (entity.IsNone) return None;
        return IdentitySources.TryCapture(entity, out var serial) ? new EntityRef(entity, serial) : None;
    }

    /// <summary>True while the id still belongs to the spawn this ref captured. False for <see cref="None"/>, for an id
    /// that no longer exists, and when the id now carries another serial. Without a serial (<see cref="HasSerial"/>
    /// false, <see cref="Serial"/> 0) true means no more than "an entity with this id exists";
    /// <see cref="HasSerial"/> is the way to tell.</summary>
    /// <remarks>For a ref whose serial is kiln.world's incarnation (an entity no other source stamps; see
    /// <see cref="HasSerial"/>), false also once the id has another incarnation: the entity was destroyed and the id
    /// given to a new one, a server world stopped and another one (a restart, a hosted game's next world) has the id, or
    /// the game made the entity again under the same id (an area that unloads and loads back makes its entities again).
    /// While kiln.world cannot say which incarnation the id has now (the ledger is off or busy through every retry, or it
    /// forgot the id), such a ref is still false in another world than the one it was captured in, and otherwise answers
    /// as a ref without a serial does: true while an entity with this id exists. It never throws for that.</remarks>
    /// <exception cref="InvalidOperationException">Not on the tick thread (not thrown for <see cref="None"/>).</exception>
    /// <exception cref="KilnUnavailableException">No entity source is registered (<c>identity.entities</c>);
    /// not thrown when <see cref="IsNone"/> is true.</exception>
    [TickThreadOnly]
    public bool IsAlive
    {
        get
        {
            if (IsNone) return false;
            Game.AssertTickThread();
            return IdentitySources.IsCurrent(Id, Serial);
        }
    }

    /// <summary><c>"12#345"</c>, <c>"12"</c> without a serial, <c>"none"</c>.</summary>
    public override string ToString() => IsNone ? "none" : Serial == 0 ? Id.ToString() : $"{Id}#{Serial}";
}

/// <summary>One particular item in the world (not an item type, which is <see cref="ItemId"/>, and not
/// <c>Kiln.Blocks</c>' <c>ItemRef</c>, which names an item for a recipe): the item's entity and its type; its
/// <see cref="IsAlive"/> says nothing more than its entity's <see cref="EntityRef.IsAlive"/> does. <c>default</c> is
/// <see cref="None"/>.</summary>
/// <param name="Entity">The item's entity.</param>
/// <param name="Item">The item's type.</param>
public readonly record struct ItemInstanceRef(EntityRef Entity, ItemId Item)
{
    /// <summary>No item.</summary>
    public static readonly ItemInstanceRef None = default;

    /// <summary>True when this refers to no item entity. Test <c>IsNone</c>, not <c>== None</c>: a none entity can
    /// carry a serial or item type, and record equality also compares those fields.</summary>
    public bool IsNone => Entity.IsNone;

    /// <summary>Exactly the entity's <see cref="EntityRef.IsAlive"/>, nothing more.</summary>
    /// <exception cref="KilnUnavailableException">No entity source is registered (<c>identity.entities</c>);
    /// not thrown when <see cref="IsNone"/> is true.</exception>
    [TickThreadOnly]
    public bool IsAlive => Entity.IsAlive;

    /// <summary><c>"0x0000abcd@12#345"</c>, <c>"none"</c>.</summary>
    public override string ToString() => IsNone ? "none" : $"{Item}@{Entity}";
}

/// <summary>An item type: FNV-1a-32 of the item's 16 GUID bytes, as the game computes it (and the dashboard catalog
/// uses). 0 = none.</summary>
/// <param name="Value">The id; 0 is none.</param>
public readonly record struct ItemId(uint Value)
{
    /// <summary>No item (0).</summary>
    public static readonly ItemId None = default;
    /// <summary>True for <see cref="None"/>.</summary>
    public bool IsNone => Value == 0;
    /// <summary>The id as <c>0x&lt;8 hex digits&gt;</c>.</summary>
    public override string ToString() => $"0x{Value:x8}";

    /// <summary>The id the game gives the item with these GUID bytes (as stored in the game's data).</summary>
    public static ItemId FromGuidBytes(ReadOnlySpan<byte> guid)
    {
        if (guid.Length != 16) throw new ArgumentException("a GUID has 16 bytes", nameof(guid));
        uint h = 0x811c9dc5;
        var zero = true;
        foreach (var b in guid)
        {
            zero &= b == 0;
            h = (h ^ b) * 0x01000193;
        }
        return new ItemId(zero ? 0 : h);
    }
}

/// <summary>A person on this server: the Steam id, the character they play (may be empty) and their session entity
/// (none while offline). <c>default</c> is <see cref="None"/>. <c>==</c> also compares the session entity;
/// use <see cref="IsSamePerson"/> to compare known person ids across sessions.</summary>
/// <remarks>When no service supplies players, which is the case until the release notes say otherwise,
/// <see cref="Of"/> for a non-none id and <see cref="Resolve"/> on a non-none ref throw
/// <see cref="KilnUnavailableException"/> (<c>identity.players</c>); <see cref="IsOnline"/> separately requires a
/// serial and the entity source.</remarks>
/// <param name="SteamId">SteamID64; 0 when unknown.</param>
/// <param name="CharacterId">The game's CharacterId; <see cref="Guid.Empty"/> when unknown.</param>
/// <param name="Entity">The session entity while in game; <see cref="EntityRef.None"/> while offline.</param>
public readonly record struct PlayerRef(ulong SteamId, Guid CharacterId, EntityRef Entity)
{
    /// <summary>The capability that maps players to their session entities.</summary>
    internal const string Capability = "identity.players";

    /// <summary>No player.</summary>
    public static readonly PlayerRef None = default;

    /// <summary>True when every part is empty.</summary>
    public bool IsNone => SteamId == 0 && CharacterId == Guid.Empty && Entity.IsNone;

    /// <summary>True when the character is known.</summary>
    public bool HasCharacter => CharacterId != Guid.Empty;

    /// <summary>Compares Steam ids when both are non-zero; otherwise compares character ids when both are non-empty;
    /// otherwise false. Ignores the session entity. This is not a dictionary-key equality: partial ids can make the
    /// comparison non-transitive.</summary>
    [AnyThread]
    public bool IsSamePerson(PlayerRef other) => SteamId != 0 && other.SteamId != 0
        ? SteamId == other.SteamId
        : HasCharacter && other.HasCharacter && CharacterId == other.CharacterId;

    /// <summary>True only when the held session entity has a serial and is still alive (<see cref="EntityRef.IsAlive"/>).
    /// False without a serial or for an earlier session; <see cref="Resolve"/> gives the current one.</summary>
    /// <exception cref="KilnUnavailableException">The session entity has a serial but no entity source is registered
    /// (<c>identity.entities</c>).</exception>
    [TickThreadOnly]
    public bool IsOnline => Entity.HasSerial && Entity.IsAlive;

    /// <summary>The player whose session entity this is; <see cref="None"/> when it is not a player in game.</summary>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    /// <exception cref="KilnUnavailableException">No player source is registered (<c>identity.players</c>).</exception>
    [TickThreadOnly]
    public static PlayerRef Of(EntityId player)
    {
        Game.AssertTickThread();
        if (player.IsNone) return None;
        return Source().FromEntity(player);
    }

    /// <summary>The same person, with their current session entity (<see cref="EntityRef.None"/> when offline).</summary>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    /// <exception cref="KilnUnavailableException">No player source is registered (<c>identity.players</c>).</exception>
    [TickThreadOnly]
    public PlayerRef Resolve()
    {
        Game.AssertTickThread();
        if (IsNone) return None;
        return Source().Current(SteamId, CharacterId);
    }

    /// <summary><c>"76561198000000000/1b4e28ba-…@3#7"</c>; the character and the entity are left out when empty;
    /// <c>"none"</c>.</summary>
    public override string ToString()
    {
        if (IsNone) return "none";
        var s = SteamId.ToString();
        if (HasCharacter) s += "/" + CharacterId.ToString("D");
        if (!Entity.IsNone) s += "@" + Entity;
        return s;
    }

    private static IPlayerRefSource Source() => IdentitySources.Players
        ?? throw new KilnUnavailableException(Capability, "no service supplies players in this process");
}

/// <summary>Where <see cref="EntityRef"/> reads entity serials. Filled by the service that knows them.</summary>
internal interface IEntitySerialSource
{
    /// <summary>false: no such entity. serial 0: it exists and has no spawn stamp.</summary>
    bool TryGetSerial(EntityId entity, out ulong serial);
}

/// <summary>Where <see cref="PlayerRef"/> resolves players. Filled by the service that knows them.</summary>
internal interface IPlayerRefSource
{
    /// <summary>The player whose session entity this is; <see cref="PlayerRef.None"/> when it is not a player in game.</summary>
    PlayerRef FromEntity(EntityId player);

    /// <summary>The person with their current session entity; entity none when offline.</summary>
    PlayerRef Current(ulong steamId, Guid characterId);
}

/// <summary>What one source says about an entity.</summary>
internal enum EntitySerialAnswer
{
    /// <summary>Not an entity of this source's kind; the next source is asked.</summary>
    NotMine = 0,

    /// <summary>It is this source's kind and no such entity exists now.</summary>
    Absent = 1,

    /// <summary>It exists; the stamp says which one.</summary>
    Alive = 2,
}

/// <summary>The fixed order in which the entity sources are asked. One source per place.</summary>
internal enum EntitySourceOrder
{
    /// <summary>Player slots (Kiln.Players).</summary>
    Players = 0,

    /// <summary>Item entities (Kiln.Items).</summary>
    Items = 1,

    /// <summary>Every entity kiln.spawn can inspect (Kiln.Spawn); the last one, it never says <c>NotMine</c>.</summary>
    Spawn = 2,
}

/// <summary>One service's entity stamps. Called on the tick thread only.</summary>
internal interface IEntityStampSource
{
    /// <summary><see cref="EntitySerialAnswer.NotMine"/>: not an entity of this source's kind; the next source is
    /// asked. <see cref="EntitySerialAnswer.Absent"/>: it is this source's kind and no such entity exists now.
    /// <see cref="EntitySerialAnswer.Alive"/>: it exists; <paramref name="stamp"/> is its spawn stamp (from
    /// <see cref="IdentitySources.Stamp"/>), 0 when the source has none for it. A source that cannot tell (its native
    /// service is off, the world is not running) throws <see cref="KilnUnavailableException"/>
    /// (<c>identity.entities</c>, reason); it never answers Absent or NotMine for that.</summary>
    EntitySerialAnswer Query(EntityId entity, out ulong stamp);
}

/// <summary>kiln.world's entity incarnations (<c>world.entity_incarnation</c>) as <see cref="EntityRef"/> reads them: the
/// serial of an entity the sources leave without a stamp. Filled by Kiln.World. Called on the tick thread only.</summary>
internal interface IEntityIncarnationSource
{
    /// <summary>The server-world entity's incarnation stamp now (<see cref="IdentitySources.IncarnationStamp"/>: its world
    /// session and its incarnation), 0 when kiln.world has no answer for it: the capability is off, there is no server
    /// world, the id has no incarnation (born before the hooks, or forgotten), or the ledger stayed busy through every
    /// try. Never throws and never waits for that.</summary>
    ulong StampOf(EntityId entity);

    /// <summary>The server world's session now (the one <see cref="StampOf"/> puts in a stamp), 0 when kiln.world cannot
    /// tell (no server world, its reads off). It needs no incarnation: a ref of another world is told apart by it while the
    /// ledger has no answer. Never throws.</summary>
    ulong Session();
}

/// <summary>The identity seams, set by services (and tests), the way <c>Backend.Current</c> is.</summary>
/// <remarks>Entity serials come from <see cref="Entities"/> when it is set (it answers alone: tests), otherwise from the
/// sources of <see cref="SetEntitySource"/>, asked in the order of <see cref="EntitySourceOrder"/>. The first answer
/// that is not <see cref="EntitySerialAnswer.NotMine"/> is final. No source registered, or every source says NotMine:
/// <see cref="KilnUnavailableException"/> (<c>identity.entities</c>). A source that throws ends the call; the next
/// source is not asked. Since 1.0 <see cref="EntityRef.Of"/> gives an entity the sources answer Alive with stamp 0
/// kiln.world's incarnation stamp (<see cref="Incarnations"/>, a place of its own after the sources'), and
/// <see cref="EntityRef.IsAlive"/> checks such a stamp against kiln.world's incarnation of the id now
/// (<see cref="TryCapture"/>, <see cref="IsCurrent"/>). <see cref="TryGetSerial"/> stays the sources' answer alone.</remarks>
internal static class IdentitySources
{
    /// <summary>Bits 60-63 of a stamp hold its place + 1, so stamps of different places never compare equal: 1 to 3 the
    /// sources (<see cref="EntitySourceOrder"/>), 4 kiln.world's incarnations (<see cref="IncarnationStamp"/>).</summary>
    private const int PlaceShift = 60;

    /// <summary>The largest value <see cref="Stamp"/> takes (bits 0-59).</summary>
    internal const ulong MaxStampValue = (1UL << PlaceShift) - 1;

    private const int PlaceCount = 3;

    /// <summary>Bits 60-63 of an incarnation stamp: the place after the sources' (place 3, + 1).</summary>
    private const ulong IncarnationMark = (ulong)(PlaceCount + 1) << PlaceShift;

    /// <summary>Bits 32-59 of an incarnation stamp: the low 28 bits of the server world's session.</summary>
    private const ulong SessionMask = (1UL << 28) - 1;
    private static readonly object Gate = new();
    private static IEntityStampSource?[] _sources = new IEntityStampSource?[PlaceCount];

    public static IEntitySerialSource? Entities { get; set; }
    public static IPlayerRefSource? Players { get; set; }

    /// <summary>kiln.world's incarnations (Kiln.World sets it at its start; tests save and restore it). Null: refs of
    /// entities the sources leave at stamp 0 carry no serial, as before 1.0.</summary>
    public static IEntityIncarnationSource? Incarnations { get; set; }

    /// <summary>Puts a source at its place in the order (null removes it). Any thread; a service's startup type calls
    /// it.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="place"/> is not an <see cref="EntitySourceOrder"/>.</exception>
    public static void SetEntitySource(EntitySourceOrder place, IEntityStampSource? source)
    {
        var index = IndexOf(place);
        lock (Gate)
        {
            var next = (IEntityStampSource?[])_sources.Clone();
            next[index] = source;
            Volatile.Write(ref _sources, next);
        }
    }

    /// <summary>The source at <paramref name="place"/>, or null (tests save and restore them).</summary>
    internal static IEntityStampSource? EntitySource(EntitySourceOrder place) => Volatile.Read(ref _sources)[IndexOf(place)];

    /// <summary>A stamp in a source's own range: bits 60-63 = place + 1, bits 0-59 = <paramref name="value"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="value"/> is 0 or above <see cref="MaxStampValue"/>,
    /// or <paramref name="place"/> is not an <see cref="EntitySourceOrder"/>.</exception>
    public static ulong Stamp(EntitySourceOrder place, ulong value)
    {
        var index = IndexOf(place);
        if (value == 0 || value > MaxStampValue)
            throw new ArgumentOutOfRangeException(nameof(value), value, "a stamp value is 1 to 2^60 - 1");
        return ((ulong)(index + 1) << PlaceShift) | value;
    }

    /// <summary>A stamp in kiln.world's incarnation place: bits 60-63 = 4, bits 32-59 = the low 28 bits of the server
    /// world's session, bits 0-31 = the id's incarnation. Never equal to a source's stamp (another place), and never
    /// equal across two worlds of a process (another session; kiln.world's incarnations are not repeated in a process
    /// either).</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="incarnation"/> is 0.</exception>
    public static ulong IncarnationStamp(ulong session, uint incarnation)
    {
        if (incarnation == 0) throw new ArgumentOutOfRangeException(nameof(incarnation), incarnation, "an incarnation is never 0");
        return IncarnationMark | (session & SessionMask) << 32 | incarnation;
    }

    /// <summary>True for a stamp of kiln.world's incarnation place (<see cref="IncarnationStamp"/>).</summary>
    internal static bool IsIncarnationStamp(ulong stamp) => (stamp & ~MaxStampValue) == IncarnationMark && (uint)stamp != 0;

    /// <summary>What <see cref="EntityRef.Of"/> captures: the sources' answer (<see cref="TryGetSerial"/>), and for an
    /// entity they leave at stamp 0 kiln.world's incarnation stamp (0 when it has none). Tick thread.</summary>
    /// <exception cref="KilnUnavailableException">As <see cref="TryGetSerial"/>; never for the incarnation.</exception>
    internal static bool TryCapture(EntityId entity, out ulong serial)
    {
        if (!TryGetSerial(entity, out serial)) return false;
        if (serial == 0 && Entities is null && Incarnations is { } ledger) serial = Checked(ledger.StampOf(entity));
        return true;
    }

    /// <summary>What <see cref="EntityRef.IsAlive"/> answers for a non-none ref: false when the sources say the id does not
    /// exist; true for serial 0; for an incarnation stamp, whether kiln.world gives the id the same stamp now, and when it
    /// gives none (it cannot say), false for a stamp of another world session than the one running and otherwise true
    /// (the id exists, as for serial 0); for any other serial, the sources' stamp now equals it. Tick thread.</summary>
    /// <exception cref="KilnUnavailableException">As <see cref="TryGetSerial"/>; never for the incarnation.</exception>
    internal static bool IsCurrent(EntityId entity, ulong serial)
    {
        if (!TryGetSerial(entity, out var current)) return false;
        if (serial == 0) return true;
        if (Entities is null && IsIncarnationStamp(serial))
        {
            if (Incarnations is not { } ledger) return true;
            var now = Checked(ledger.StampOf(entity));
            return now != 0 ? now == serial : InRunningWorld(ledger, serial);
        }
        return current == serial;
    }

    // An incarnation source's answer outside its place is no answer (never a stamp of another place).
    private static ulong Checked(ulong stamp) => IsIncarnationStamp(stamp) ? stamp : 0;

    // An incarnation stamp while kiln.world has no incarnation for its id: false only when the server world's session now is
    // known and is another than the stamp's (IsAlive's answer then, and SameEntity's). The session needs no incarnation.
    private static bool InRunningWorld(IEntityIncarnationSource ledger, ulong stamp)
    {
        var session = ledger.Session();
        return session == 0 || (session & SessionMask) == (stamp >> 32 & SessionMask);
    }

    /// <summary>Whether two serials of one entity id, captured at two times, name the same entity as far as they can tell,
    /// with <see cref="EntityRef.IsAlive"/>'s rule: equal, or one is kiln.world's incarnation stamp and the other 0, because
    /// kiln.world had no answer at that capture (its ledger busy through every try, or it forgot the id), which tells
    /// nothing. Any other pair differs: two incarnations, a source's stamp and 0, two stamps. For Kiln's own code that keeps
    /// a serial and compares a later <see cref="EntityRef.Of"/> with it (1.0). It reads nothing, so it cannot see the world
    /// session of a stamp against 0: a caller whose kept serial can be another world's checks the world itself (as a
    /// request cache that a new world empties does) or compares refs with <see cref="SameEntity"/>.</summary>
    internal static bool SameSerial(ulong kept, ulong now) =>
        kept == now || kept == 0 && IsIncarnationStamp(now) || now == 0 && IsIncarnationStamp(kept);

    /// <summary><see cref="SameSerial"/> for two refs, with <see cref="EntityRef.IsAlive"/>'s world rule as well: false when
    /// <paramref name="now"/> is none or another id, and when <paramref name="kept"/> carries kiln.world's incarnation of
    /// another server world session than the running one while <paramref name="now"/> has no serial (kiln.world had no
    /// answer for it then). Only in that case is kiln.world's session asked; no entity is opened. Tick thread.</summary>
    internal static bool SameEntity(EntityRef kept, EntityRef now) =>
        !now.IsNone && now.Id == kept.Id && SameSerial(kept.Serial, now.Serial) &&
        (now.Serial != 0 || !IsIncarnationStamp(kept.Serial) || Entities is not null || Incarnations is not { } ledger ||
         InRunningWorld(ledger, kept.Serial));

    /// <summary>The place a stamp belongs to; null for 0 and for a value no place makes.</summary>
    internal static EntitySourceOrder? PlaceOf(ulong stamp)
    {
        var p = (int)(stamp >> PlaceShift) - 1;
        return p >= 0 && p < PlaceCount && (stamp & MaxStampValue) != 0 ? (EntitySourceOrder)p : null;
    }

    /// <summary>The entity's serial now: false when it does not exist, serial 0 when it has no stamp. Tick thread (the
    /// callers assert it).</summary>
    /// <exception cref="KilnUnavailableException">No source answers for the entity (<c>identity.entities</c>), or a
    /// source threw it.</exception>
    internal static bool TryGetSerial(EntityId entity, out ulong serial)
    {
        if (Entities is { } single) return single.TryGetSerial(entity, out serial);
        var sources = Volatile.Read(ref _sources);
        var registered = false;
        for (var i = 0; i < sources.Length; i++)
        {
            var source = sources[i];
            if (source is null) continue;
            registered = true;
            var answer = source.Query(entity, out var stamp);
            switch (answer)
            {
                case EntitySerialAnswer.NotMine:
                    continue;
                case EntitySerialAnswer.Absent:
                    serial = 0;
                    return false;
                case EntitySerialAnswer.Alive when stamp == 0 || PlaceOf(stamp) == (EntitySourceOrder)i:
                    serial = stamp;
                    return true;
                case EntitySerialAnswer.Alive:
                    throw new KilnUnavailableException(EntityRef.Capability,
                        $"the {(EntitySourceOrder)i} entity source gave entity {entity} a stamp outside its range");
                default:
                    throw new KilnUnavailableException(EntityRef.Capability,
                        $"the {(EntitySourceOrder)i} entity source gave an unknown answer ({(int)answer}) for entity {entity}");
            }
        }
        throw new KilnUnavailableException(EntityRef.Capability, registered
            ? $"no entity source knows entity {entity}"
            : "no service supplies entity serials in this process");
    }

    private static int IndexOf(EntitySourceOrder place)
    {
        var index = (int)place;
        if (index < 0 || index >= PlaceCount)
            throw new ArgumentOutOfRangeException(nameof(place), place, "not an entity source place");
        return index;
    }
}
