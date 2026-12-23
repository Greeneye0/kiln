// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Reflection;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

/// <summary>An entity's world transform: position in metres, rotation, scale.</summary>
/// <param name="Position">Where the entity is, in metres.</param>
/// <param name="Rotation">Its orientation.</param>
/// <param name="Scale">Its scale on each axis.</param>
public readonly record struct EntityTransform(WorldPosition Position, Quaternion Rotation, Vector3 Scale)
{
    /// <summary>Heading about +Y (up) in degrees, 0..360.</summary>
    public double YawDegrees
    {
        get
        {
            var q = Rotation;
            var yaw = Math.Atan2(2.0 * (q.W * q.Y + q.X * q.Z), 1.0 - 2.0 * (q.Y * q.Y + q.X * q.X)) * 180.0 / Math.PI;
            return yaw < 0 ? yaw + 360.0 : yaw;
        }
    }
}

/// <summary>What kiln.world can do on this server build right now.</summary>
/// <param name="Programs">True when registering programs works on this build.</param>
/// <param name="WorldLive">True when a server world exists and its programs ran in the last step.</param>
/// <param name="Teleport">True when <see cref="Kiln.Teleport"/> works on this build.</param>
/// <param name="Find">True when entity search and <see cref="World.EntityCount"/> work on this build.</param>
/// <param name="KilnPrograms">How many programs are registered through kiln.world (its own included).</param>
/// <param name="EnginePrograms">How many programs are in the server world's table.</param>
/// <param name="EngineMax">The table's capacity.</param>
/// <param name="TeleportsPending">How many teleports are still waiting for their result.</param>
/// <param name="WorldSteps">How many server-world steps kiln.world's own program ran in.</param>
public readonly record struct WorldStatus(bool Programs, bool WorldLive, bool Teleport, bool Find, int KilnPrograms,
    int EnginePrograms, int EngineMax, int TeleportsPending, ulong WorldSteps);

/// <summary>
/// The server world's entities (kiln.world). Every call that reads game state must run on the tick thread (mod
/// callbacks, <c>Scheduler.Post</c>, after <c>await NextTick()</c>); data comes straight from the engine at call time.
/// </summary>
/// <remarks>Component names are the engine's short names without <c>keen::ecs::</c> ("CurrentTransform",
/// "TeleportCount", "PlayerInput"). Entity ids are not stable across server restarts.</remarks>
[ServerOnly]
public static unsafe partial class World
{
    // the world.* features lowered when kiln.world is missing, at Kiln.World's first use (never throws)
    static World() => WorldRows.Rows.Ensure();

    private static readonly Dictionary<string, uint> Hashes = new(StringComparer.Ordinal);
    private static uint[] _findBuffer = new uint[4096];

    /// <summary>True when kiln.world is loaded on this server build.</summary>
    public static bool Available => WorldNative.T != null;

    /// <summary>What works now (programs, a live server world, teleport, find).</summary>
    public static WorldStatus Status
    {
        get
        {
            var t = WorldNative.T;
            if (t == null) return default;
            WorldNative.Status s;
            s.Size = (uint)sizeof(WorldNative.Status);
            if (t->GetStatus(&s) != WorldNative.Ok) return default;
            return new WorldStatus(s.Programs != 0, s.World != 0, s.Teleport != 0, s.Find != 0, (int)s.KilnPrograms,
                (int)s.EnginePrograms, (int)s.EngineMax, (int)s.TeleportsPending, s.WorldSteps);
        }
    }

    /// <summary>FNV-1a-32 of <c>"keen::ecs::" + name</c> (the name as given when it already contains "::"): the
    /// engine's component hash (types.json qualifiedHash). Works without the native service.</summary>
    public static uint ComponentHash(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        lock (Hashes)
        {
            if (Hashes.TryGetValue(name, out var h)) return h;
            h = 0x811c9dc5u;
            if (!name.Contains("::", StringComparison.Ordinal))
                foreach (var b in "keen::ecs::"u8) h = (h ^ b) * 0x01000193u;
            foreach (var b in Encoding.UTF8.GetBytes(name)) h = (h ^ b) * 0x01000193u;
            Hashes[name] = h;
            return h;
        }
    }

    /// <summary>True if the entity exists (has a world transform).</summary>
    [TickThreadOnly]
    public static bool Exists(EntityId entity)
    {
        var t = Tick("World.Exists");
        return !entity.IsNone && t->Exists(entity.Value) != 0;
    }

    /// <summary>The entity's position in metres, or null when it does not exist or has no transform.</summary>
    [TickThreadOnly]
    public static WorldPosition? Position(EntityId entity) => TryGetPosition(entity, out var p) ? p : null;

    /// <summary>Reads the entity's position like <see cref="Position"/>: false (and <paramref name="position"/> is
    /// <c>default</c>) when it does not exist or has no transform.</summary>
    [TickThreadOnly]
    public static bool TryGetPosition(EntityId entity, out WorldPosition position)
    {
        var t = Tick("World.Position");
        WorldNative.Vec3 v;
        if (entity.IsNone || t->GetPosition(entity.Value, &v) != WorldNative.Ok)
        {
            position = default;
            return false;
        }
        position = new WorldPosition(v.X, v.Y, v.Z);
        return true;
    }

    /// <summary>The entity's CurrentTransform, or null.</summary>
    [TickThreadOnly]
    public static EntityTransform? Transform(EntityId entity)
    {
        var t = Tick("World.Transform");
        WorldNative.Transform x;
        if (entity.IsNone || t->GetTransform(entity.Value, &x) != WorldNative.Ok) return null;
        return new EntityTransform(new WorldPosition(x.Position.X, x.Position.Y, x.Position.Z),
            new Quaternion(x.Rotation[0], x.Rotation[1], x.Rotation[2], x.Rotation[3]),
            new Vector3(x.Scale[0], x.Scale[1], x.Scale[2]));
    }

    /// <summary>True if the entity has the per-entity component <paramref name="component"/>.</summary>
    [TickThreadOnly]
    public static bool Has(EntityId entity, string component)
    {
        var t = Tick("World.Has");
        uint size;
        return !entity.IsNone && t->Component(entity.Value, ComponentHash(component), &size) != null;
    }

    /// <summary>Size in bytes of the entity's component, or 0 when it has none.</summary>
    [TickThreadOnly]
    public static int ComponentSize(EntityId entity, string component)
    {
        var t = Tick("World.ComponentSize");
        uint size = 0;
        return !entity.IsNone && t->Component(entity.Value, ComponentHash(component), &size) != null ? (int)size : 0;
    }

    /// <summary>Copies the first <c>sizeof(T)</c> bytes of the entity's component into <paramref name="value"/>.
    /// False when the entity has no such component or it is smaller than T. Layouts depend on the game build.</summary>
    [TickThreadOnly]
    public static bool TryRead<T>(EntityId entity, string component, out T value) where T : unmanaged
    {
        var t = Tick("World.TryRead");
        uint size = 0;
        var p = entity.IsNone ? null : t->Component(entity.Value, ComponentHash(component), &size);
        if (p == null || size < (uint)sizeof(T))
        {
            value = default;
            return false;
        }
        value = *(T*)p;
        return true;
    }

    /// <summary>Copies <paramref name="into"/>'s length of the entity's component from <paramref name="offset"/>, in place
    /// (no copy of the whole component). False when the entity has no such component or the bytes lie outside it.
    /// Kiln.Creatures' Animals watch (since 0.2.0-dev.32.37) reads a few bytes of every tamed animal with it.</summary>
    [TickThreadOnly]
    internal static bool TryReadAt(EntityId entity, string component, int offset, Span<byte> into)
    {
        var t = Tick("World.TryReadAt");
        uint size = 0;
        var p = entity.IsNone ? null : t->Component(entity.Value, ComponentHash(component), &size);
        if (p == null || offset < 0 || (ulong)offset + (ulong)into.Length > size) return false;
        new ReadOnlySpan<byte>((byte*)p + offset, into.Length).CopyTo(into);
        return true;
    }

    /// <summary>Copies the first <c>sizeof(T)</c> bytes of the entity's template value of <paramref name="component"/>
    /// (kiln.world's template_component, since 0.2.0-dev.32.9): the data its template gives every entity spawned from
    /// it, what the game's programs read through a <c>tpl</c> slot. False when the entity has none, the type is smaller
    /// than T, or kiln.world is older. Kiln.Game's per-build aliases read it where the game does
    /// (docs/kiln/typegen.md §7).</summary>
    [TickThreadOnly]
    internal static bool TryReadTemplate<T>(EntityId entity, string component, out T value) where T : unmanaged
    {
        var t = Tick("World.TryReadTemplate");
        value = default;
        if (entity.IsNone || t->Header.Size < sizeof(TemplateComponentTable)) return false;
        var read = ((TemplateComponentTable*)t)->TemplateComponent;
        uint size = 0;
        var p = read == null ? null : read(entity.Value, ComponentHash(component), &size);
        if (p == null || size < (uint)sizeof(T)) return false;
        value = *(T*)p;
        return true;
    }

    /// <summary>kiln.world here reads template values (<see cref="TryReadTemplate{T}"/>, <see cref="ReadTemplateBytes"/>):
    /// its table has template_component (since 0.2.0-dev.32.9). False without kiln.world. Any thread.</summary>
    internal static bool HasTemplateReads
    {
        get
        {
            var t = WorldNative.T;
            return t != null && t->Header.Size >= sizeof(TemplateComponentTable) && ((TemplateComponentTable*)t)->TemplateComponent != null;
        }
    }

    /// <summary>A copy of the entity's template value of <paramref name="component"/> (as <see cref="TryReadTemplate{T}"/>
    /// reads it, all of its bytes), or null when the entity's template has none or kiln.world is older. Used by
    /// Kiln.Abilities' Harvest (since 0.2.0-dev.32.17) to read a template field at the offset kiln.types names.</summary>
    [TickThreadOnly]
    internal static byte[]? ReadTemplateBytes(EntityId entity, string component)
    {
        var t = Tick("World.ReadTemplateBytes");
        if (entity.IsNone || t->Header.Size < sizeof(TemplateComponentTable)) return null;
        var read = ((TemplateComponentTable*)t)->TemplateComponent;
        uint size = 0;
        var p = read == null ? null : read(entity.Value, ComponentHash(component), &size);
        if (p == null || size == 0 || size > 1 << 16) return null;
        return new ReadOnlySpan<byte>(p, (int)size).ToArray();
    }

    /// <summary>Copies <paramref name="value"/> into the entity's component at <paramref name="offset"/>, as a raw store:
    /// the game is not told. False when the entity has no such component or it doesn't fit. It keeps working as before;
    /// what replaces it depends on what the value is: see <see cref="WriteRaw{T}"/>.</summary>
    [Obsolete("Use World.Write, World.Update, World.WriteField or World.WriteAt: this raw store skips the game's write tracking, so the save and players may never see the change. For an input the game neither saves nor sends, use World.WriteRaw.")]
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // 1.0 reads the calling assembly of a late call
    public static bool TryWrite<T>(EntityId entity, string component, int offset, T value) where T : unmanaged
    {
        var late = ModContext.LateNow ? ModContext.LateFromMod("World.TryWrite", Assembly.GetCallingAssembly()) : null;
        if (late == true) return false;
        if (late is null) return WriteRaw(entity, component, offset, value);
        Tick("World.WriteRaw");
        return false;
    }

    /// <summary>Copies <paramref name="value"/> into the entity's component at <paramref name="offset"/> at once, as a raw
    /// store: the game's write tracking is not told, so the save skips the change on an entity it has already written
    /// and players may never be sent it. Right only for a value the game reads in the coming step and neither saves nor
    /// sends (an input such as <c>PlayerInput</c> or <c>ActorInput</c> set before the step); for everything else use
    /// <see cref="Write{T}"/>, <see cref="Update{T}"/>, <see cref="WriteField"/> or <see cref="WriteAt{T}"/>. False when
    /// the entity has no such component or the value doesn't fit. Layouts depend on the game build. Since 0.2.0-dev.27
    /// (the same store as <c>TryWrite</c> before it).</summary>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static bool WriteRaw<T>(EntityId entity, string component, int offset, T value) where T : unmanaged
    {
        var late = ModContext.LateNow ? ModContext.LateFromMod("World.WriteRaw", Assembly.GetCallingAssembly()) : null;
        if (late == true) return false;
        var t = Tick("World.WriteRaw");
        if (late is not null) return false;
        uint size = 0;
        var p = entity.IsNone ? null : t->Component(entity.Value, ComponentHash(component), &size);
        if (p == null || offset < 0 || (uint)offset + (uint)sizeof(T) > size) return false;
        *(T*)((byte*)p + offset) = value;
        return true;
    }

    /// <summary>A copy of the entity's component bytes, or null.</summary>
    [TickThreadOnly]
    public static byte[]? ReadBytes(EntityId entity, string component)
    {
        var t = Tick("World.ReadBytes");
        uint size = 0;
        var p = entity.IsNone ? null : t->Component(entity.Value, ComponentHash(component), &size);
        return p == null ? null : new ReadOnlySpan<byte>(p, checked((int)size)).ToArray();
    }

    /// <summary>Every entity that has the per-entity component <paramref name="component"/> (one pass over the entity
    /// map). Empty when the component type does not exist in this world.</summary>
    [TickThreadOnly]
    public static IReadOnlyList<EntityId> Find(string component) => FindCore(Tick("World.Find"), component, sets: false);

    /// <summary><see cref="Find"/> into a buffer the caller keeps (no garbage): the entities' ids at its start, their count
    /// returned; 0 when the component type does not exist in this world. A buffer too small is replaced by a larger one. For
    /// Kiln's own passes that run many times a second (the aim's, Kiln.Players). Throws as <see cref="Find"/> does.</summary>
    [TickThreadOnly]
    internal static int FindInto(string component, ref uint[] buffer)
    {
        var t = Tick("World.Find");
        var hash = ComponentHash(component);
        if (buffer.Length == 0) buffer = new uint[256];
        for (var attempt = 0; attempt < 3; attempt++)
        {
            uint count = 0;
            int rc;
            fixed (uint* buf = buffer) rc = t->Find(hash, buf, (uint)buffer.Length, &count);
            if (rc == WorldNative.BufferTooSmall)
            {
                buffer = new uint[Math.Max(count + 1024, (uint)buffer.Length * 2)];
                continue;
            }
            if (rc == WorldNative.NotFound) return 0;
            if (rc != WorldNative.Ok) throw new InvalidOperationException($"World.Find({component}): {WorldNative.Describe(rc)}");
            return (int)count;
        }
        throw new InvalidOperationException($"World.Find({component}): the entity count kept growing");
    }

    /// <summary>World.Find's pass, shared with the entity sets: with <paramref name="sets"/> a find the native side
    /// cannot do on this build throws <see cref="KilnUnavailableException"/> for <c>world.find</c> (the sets' contract);
    /// without it, the InvalidOperationException World.Find has always thrown.</summary>
    internal static IReadOnlyList<EntityId> FindCore(WorldNative.Table* t, string component, bool sets)
    {
        var hash = ComponentHash(component);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            uint count = 0;
            int rc;
            fixed (uint* buf = _findBuffer) rc = t->Find(hash, buf, (uint)_findBuffer.Length, &count);
            if (rc == WorldNative.BufferTooSmall)
            {
                _findBuffer = new uint[Math.Max(count + 1024, (uint)_findBuffer.Length * 2)];
                continue;
            }
            if (rc == WorldNative.NotFound) return [];
            if (sets && rc == WorldNative.Unavailable) throw new KilnUnavailableException(EntitySet.Capability, Capabilities.Why(EntitySet.Capability));
            if (rc != WorldNative.Ok) throw new InvalidOperationException($"World.Find({component}): {WorldNative.Describe(rc)}");
            var list = new EntityId[count];
            for (var i = 0; i < count; i++) list[i] = new EntityId(_findBuffer[i]);
            return list;
        }
        throw new InvalidOperationException($"World.Find({component}): the entity count kept growing");
    }

    /// <summary>Entities in the server world.</summary>
    [TickThreadOnly]
    public static int EntityCount => (int)Tick("World.EntityCount")->EntityCount();

    private static WorldNative.Table* Tick(string api)
    {
        var t = WorldNative.Require(api);
        Services.RequireTickThread(api);
        return t;
    }
}
