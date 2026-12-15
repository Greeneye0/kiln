// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Kiln;

public static partial class Quests
{
    /// <summary>Reserve independent, persistent villager copies of one active NPC template. Call during mod
    /// setup so the SDK can bake the clones as native quest NPCs. Both server and clients need the mod.
    /// Call <see cref="NpcCopies.Spawn"/> later to place any number of the free slots.</summary>
    /// <param name="id">A stable ID within this mod. Keep it and existing slot numbers across releases.</param>
    /// <param name="template">Game villager template name or GUID.</param>
    /// <param name="count">Number of different NPC identities to bake. Increasing this preserves old identities.</param>
    /// <returns>The group for this mod load. The game's world holds the actual villagers.</returns>
    public static NpcCopies DefineNpcCopies(string id, string template, int count)
    {
        CheckId(id, "npc copies");
        ArgumentException.ThrowIfNullOrWhiteSpace(template);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        var owner = QuestsInternals.CurrentMod;
        if (owner is not { Alive: true }) throw new InvalidOperationException("Define NPC copies from a loaded mod.");
        var definitions = NpcCopies.Definitions(owner.Info.Id, id, template, count);
        EnsureStarted();
        lock (Gate)
        {
            // Check every name before adding the first. Never replace another NPC in the mod.
            foreach (var npc in definitions)
                if (NpcRegistry.ContainsKey(npc.FullId))
                    throw new ArgumentException($"The NPC name {npc.FullId} is already in use.", nameof(id));
            foreach (var npc in definitions) DefineNpc(npc);
        }
        return new NpcCopies(owner.Info.Id, id, template, definitions, new NpcCopies.LiveWorld(owner));
    }
}

/// <summary>A snapshot of a villager in a group. The slot and template GUID survive a restart.
/// The entity ID is valid only for the current instance.</summary>
public sealed class NpcCopy
{
    internal NpcCopy(int slot, Guid template, EntityId entity, WorldPosition position, float? radius, string displayName)
    {
        Slot = slot;
        Template = template;
        Entity = entity;
        Position = position;
        WanderRadius = radius;
        DisplayName = displayName;
    }

    /// <summary>Zero-based slot in the group.</summary>
    public int Slot { get; }
    /// <summary>The unique clone, distinct from the source and every other slot.</summary>
    public Guid Template { get; }
    /// <summary>Current server entity.</summary>
    public EntityId Entity { get; }
    /// <summary>Spawn position on placement, current position on a subsequent list.</summary>
    public WorldPosition Position { get; }
    /// <summary>Requested roaming radius on placement, saved override on a list. Null if unavailable or unset.</summary>
    public float? WanderRadius { get; }
    /// <summary>A label for this copy.</summary>
    public string DisplayName { get; }
}

/// <summary>A placement may succeed for only part of a group. Already created copies stay in the world.</summary>
public sealed class NpcCopyResult : IKilnResult
{
    internal NpcCopyResult(List<NpcCopy> copies, string? reason) { Copies = copies.AsReadOnly(); Reason = reason; }
    /// <summary>The game accepted the entire request.</summary>
    public bool Ok => Reason == null;
    /// <summary>First refusal, or null on success.</summary>
    public string? Reason { get; }
    /// <summary>Only the copies created by this call, including a partial success.</summary>
    public IReadOnlyList<NpcCopy> Copies { get; }
}

/// <summary>Independent slots created by <see cref="Quests.DefineNpcCopies"/>. They do not need roster unlocks
/// or summon tools. Game saves and replication carry the entities, including removal.</summary>
public sealed class NpcCopies
{
    private const string Component = "ActiveNpcStateSaved";
    internal readonly record struct Slot(string FullId, Guid Guid, string Name);
    private readonly Slot[] _slots;
    private readonly IWorld _world;
    private bool _busy;

    internal NpcCopies(string mod, string id, string template, QuestNpcDefinition[] slots, IWorld world)
    {
        Id = $"{mod}:{id}";
        DisplayName = DisplayNames.FromDebugName(template);
        if (string.IsNullOrWhiteSpace(DisplayName)) DisplayName = Id;
        // The quest catalog exposes mutable definitions. Never let a later edit
        // redirect a group to the source NPC or to a different group's template.
        _slots = slots.Select(n => new Slot(n.FullId, n.CloneGuid!.Value, n.CloneName!)).ToArray();
        _world = world;
    }

    /// <summary>Mod and group ID, separated by a colon.</summary>
    public string Id { get; }
    /// <summary>The source template's readable name.</summary>
    public string DisplayName { get; }
    /// <summary>Number of distinct copies declared at boot.</summary>
    public int Capacity => _slots.Length;

    internal static QuestNpcDefinition[] Definitions(string mod, string id, string template, int count)
    {
        // The game destroys a second instance of one NPC ID. Reserve a real clone
        // per slot. The name also detects an out-of-date bake after a base change.
        var source = NativeIds.Fnv(NativeIds.Derive(mod, "npc-source", template));
        var definitions = new QuestNpcDefinition[count];
        var ids = new HashSet<uint>();
        for (int i = 0; i < count; ++i)
        {
            var key = $"{id}_copy_{i.ToString(CultureInfo.InvariantCulture)}";
            var guid = NativeIds.Derive(mod, "npc", key);
            var npcId = NativeIds.Fnv(guid);
            if (npcId == 0 || !ids.Add(npcId)) throw new ArgumentException("NPC ID collision. Choose a different group ID.", nameof(id));
            definitions[i] = new QuestNpcDefinition
            {
                ModId = mod, Id = key, Template = template, Clone = true, CloneGuid = guid,
                CloneName = $"Kiln_{mod}_{key}_{source:x8}",
            };
        }
        return definitions;
    }

    /// <summary>Place copies at a ground point in the first free slots. The game applies the wander radius
    /// about this home when deciding where to roam. It is not a movement barrier. Zero is allowed.
    /// If there are too few free slots nothing is spawned. Check <see cref="NpcCopyResult.Copies"/> on refusal.</summary>
    [TickThreadOnly, ServerOnly]
    public NpcCopyResult Spawn(int count, WorldPosition at, float wanderRadius, float yawDegrees = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        if (!float.IsFinite(wanderRadius) || wanderRadius < 0) throw new ArgumentOutOfRangeException(nameof(wanderRadius));
        if (!float.IsFinite(yawDegrees)) throw new ArgumentOutOfRangeException(nameof(yawDegrees));
        if (!float.IsFinite((float)at.X) || !float.IsFinite((float)at.Y) || !float.IsFinite((float)at.Z))
            throw new ArgumentException("A finite home is required.", nameof(at));
        var created = new List<NpcCopy>();
        if (_busy) return new(created, "This group is already being changed.");
        _busy = true;
        try
        {
            _world.RequireReady(_slots);
            var free = new List<int>();
            for (int i = 0; i < Capacity && free.Count < count; ++i)
                if (_world.Find(GuidAt(i)) == null) free.Add(i);
            if (free.Count != count) return new(created, $"Only {free.Count} of {count} requested slots are free.");
            foreach (int i in free)
            {
                var guid = GuidAt(i);
                // Spawn events can run other mods synchronously.
                if (_world.Find(guid) != null) return new(created, $"Slot {i} is now occupied.");
                var result = _world.Place(guid, at, yawDegrees, wanderRadius);
                if (!result.Ok || result.Entity.IsNone) return new(created, result.Reason ?? $"The game refused slot {i}.");
                created.Add(Copy(i, result.Entity.Id, at, wanderRadius));
            }
            return new(created, null);
        }
        catch (Exception ex) when (ex is KilnUnavailableException or InvalidOperationException or ArgumentException)
        {
            return new(created, ex.Message);
        }
        finally { _busy = false; }
    }

    /// <summary>List this group's live copies in stable slot order. Resolves each clone afresh after world loads.
    /// Unavailable or ambiguous lookups throw so that an unreadable world cannot appear empty.</summary>
    [TickThreadOnly, ServerOnly]
    public IReadOnlyList<NpcCopy> List()
    {
        _world.RequireReady(_slots);
        var result = new List<NpcCopy>();
        for (int i = 0; i < Capacity; ++i)
            if (_world.Find(GuidAt(i)) is { } current)
                result.Add(Copy(i, current.Entity, current.Position, current.Radius));
        return result;
    }

    /// <summary>Remove the current copy in a zero-based slot. False if empty, already changing or refused.
    /// A later spawn can reuse its identity. Never removes the source NPC.</summary>
    [TickThreadOnly, ServerOnly]
    public bool Remove(int slot)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(slot);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(slot, Capacity);
        if (_busy) return false;
        _busy = true;
        try
        {
            _world.RequireReady(_slots);
            var template = GuidAt(slot);
            return _world.Find(template) is { } current && _world.Remove(template, current.Entity);
        }
        finally { _busy = false; }
    }

    private Guid GuidAt(int i) => _slots[i].Guid;
    private NpcCopy Copy(int slot, EntityId entity, WorldPosition at, float? radius) =>
        new(slot, GuidAt(slot), entity, at, radius, $"{DisplayName} {slot + 1}");

    internal interface IWorld
    {
        void RequireReady(Slot[] slots);
        (EntityId Entity, WorldPosition Position, float? Radius)? Find(Guid template);
        SpawnResult Place(Guid template, WorldPosition at, float yaw, float radius);
        bool Remove(Guid template, EntityId entity);
    }

    internal static bool Matches(Slot slot, NativeNpcInfo? npc) =>
        npc is { IsClone: true, Roster: false, Place: null } && npc.FullId == slot.FullId &&
        npc.Guid == slot.Guid && npc.NpcId == NativeIds.Fnv(npc.Guid) && npc.Template == slot.Name;

    internal sealed class LiveWorld(ModContext owner) : IWorld
    {
        public void RequireReady(Slot[] slots)
        {
            Services.RequireTickThread("NPC copies");
            if (!owner.Alive || QuestsInternals.CurrentMod != owner || !Lifecycle.IsServerRunning)
                throw new InvalidOperationException("Use this group from the defining mod in a running server world.");
            if (NativeQuests.Mod(owner.Info.Id) is not { Ok: true } manifest)
                throw new InvalidOperationException("NPC copies require the mod's baked native quests on this server.");
            var npcs = manifest.Npcs.ToDictionary(n => n.FullId, StringComparer.Ordinal);
            foreach (var slot in slots)
                if (!Matches(slot, npcs.GetValueOrDefault(slot.FullId)))
                    throw new InvalidOperationException($"Missing or stale clone {slot.FullId}. Bake the mod and restart with matching clients.");
        }

        public (EntityId, WorldPosition, float?)? Find(Guid template)
        {
            var ids = Kiln.Spawn.Find(template, max: 2);
            if (ids.Count == 0) return null;
            if (ids.Count != 1 || ids[0].IsNone || ids[0].IsPlayer || Kiln.Spawn.Inspect(ids[0]) is not { } info || info.Template != template)
                throw new InvalidOperationException($"No unique current entity for NPC template {template}.");
            var data = World.ReadBytes(info.Entity, Component);
            return (info.Entity, info.Position, Layout.Current()?.ReadRadius(data));
        }

        public SpawnResult Place(Guid template, WorldPosition at, float yaw, float radius)
        {
            if (!owner.Alive || QuestsInternals.CurrentMod != owner) throw new InvalidOperationException("The mod is unloading.");
            if (Layout.Current() is not { } layout) throw new InvalidOperationException("The game's saved villager layout is unavailable.");
            return Kiln.Spawn.TryEntity(template, at, yaw, new SpawnOptions
            {
                Flags = SpawnFlags.NoTrack,
                Components = [SpawnComponent.Of(Component, layout.Saved(at, radius))],
            });
        }

        public bool Remove(Guid template, EntityId entity) =>
            !entity.IsNone && !entity.IsPlayer && Kiln.Spawn.Inspect(entity)?.Template == template && Kiln.Spawn.Destroy(entity);
    }

    // Both pinned archives contain an all-zero initial ActiveNpcStateSaved on all
    // 58 active villager templates. Set only the new entity's home and override.
    // Every game offset and the component extent come from the loaded build.
    internal readonly record struct Layout(int Size, int Home, int Override, int Range)
    {
        internal static Layout? Current()
        {
            if (GameTypes.Find("keen::ecs::ActiveNpcStateSaved") is not { } type ||
                type.Field("spawnPosition") is not { Type.QualifiedName: "keen::float3" } home ||
                type.Field("overrideRoamingRange") is not { Type.QualifiedName: "keen::bool", Type.Size: sizeof(byte) } flag ||
                type.Field("roamingRange") is not { Type.QualifiedName: "keen::float", Type.Size: sizeof(float) } range ||
                home.Type.Size != Marshal.SizeOf<Vector3>()) return null;
            var layout = new Layout(type.Size, home.Offset, flag.Offset, range.Offset);
            return layout.Valid ? layout : null;
        }

        internal bool Valid => Size >= Marshal.SizeOf<Vector3>() && Home >= 0 && Home <= Size - Marshal.SizeOf<Vector3>() &&
            Override >= 0 && Override < Size && Range >= 0 && Range <= Size - sizeof(float) &&
            (Home + Marshal.SizeOf<Vector3>() <= Override || Override < Home) &&
            (Home + Marshal.SizeOf<Vector3>() <= Range || Range + sizeof(float) <= Home) &&
            (Range + sizeof(float) <= Override || Override < Range);

        internal byte[] Saved(WorldPosition at, float radius)
        {
            if (!Valid) throw new InvalidOperationException("Inconsistent villager home and range fields.");
            var bytes = new byte[Size];
            var home = at.ToVector3();
            MemoryMarshal.Write(bytes.AsSpan(Home), in home);
            bytes[Override] = 1;
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(Range), radius);
            return bytes;
        }

        internal float? ReadRadius(byte[]? data)
        {
            if (!Valid || data == null || data.Length != Size || data[Override] != 1) return null;
            var radius = BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(Range));
            return float.IsFinite(radius) && radius >= 0 ? radius : null;
        }
    }
}
