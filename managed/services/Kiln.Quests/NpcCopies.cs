// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln;

public static partial class Quests
{
    /// <summary>Reserve independent, persistent villager copies of one active NPC template. Call during mod
    /// setup so the SDK can bake the clones as native quest NPCs. Set <c>"side": "both"</c> and
    /// <c>"clients": "mod"</c> in <c>kiln.mod.json</c> and install the same build on both sides.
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
        var world = new NpcCopies.LiveWorld(owner, definitions);
        EnsureStarted();
        lock (Gate)
        {
            var existingNpcIds = new HashSet<uint>();
            foreach (var entry in NpcRegistry.Values)
            {
                if (!entry.Def.Clone || entry.Def.ModId != owner.Info.Id) continue;
                var existingGuid = entry.Def.CloneGuid ?? NativeIds.Derive(entry.Def.ModId, "npc", entry.Def.Id);
                existingNpcIds.Add(NativeIds.Fnv(existingGuid));
            }
            // Check every slot before adding the first. Never replace another NPC or collide on clone identity.
            foreach (var npc in definitions)
            {
                if (NpcRegistry.ContainsKey(npc.FullId))
                    throw new ArgumentException($"The NPC name {npc.FullId} is already in use.", nameof(id));
                if (existingNpcIds.Contains(NativeIds.Fnv(npc.CloneGuid!.Value)))
                    throw new ArgumentException($"The NPC clone identity for {npc.FullId} collides with another NPC in {owner.Info.Id}.", nameof(id));
            }
            foreach (var npc in definitions) NpcRegistry[npc.FullId] = (npc, owner, false);
        }
        void Forget()
        {
            lock (Gate)
                foreach (var npc in definitions)
                    if (NpcRegistry.TryGetValue(npc.FullId, out var cur) && ReferenceEquals(cur.Def, npc))
                    {
                        NpcRegistry.Remove(npc.FullId);
                        Dialogues.Unbind(npc.FullId);
                    }
            // As for DefineNpc, retirement must not erase the mod's other next-start quest exports.
        }
        if (!QuestsInternals.OnRetiring(owner, Forget))
        {
            // it unloaded since the check above: nothing of it stays, and the group answers as it does after an unload
            Forget();
            return new NpcCopies(owner.Info.Id, id, template, definitions, world);
        }
        NativeExport.Changed(owner.Info.Id);
        return new NpcCopies(owner.Info.Id, id, template, definitions, world);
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
    private const int MaxCloneNameLength = 128; // kiln-game-value: not a game value: schema/kiln-quests.schema.json clone.name max length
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
        ArgumentException.ThrowIfNullOrWhiteSpace(template);
        if (template.Trim() != template)
            throw new ArgumentException("Template must not have leading or trailing whitespace.", nameof(template));
        var hasTemplateGuid = Guid.TryParse(template, out var templateGuid);
        if (hasTemplateGuid && templateGuid == Guid.Empty) throw new ArgumentException("Empty template GUID.", nameof(template));
        // The game destroys a second instance of one NPC ID. Reserve a real clone
        // per slot. The name also detects an out-of-date bake after a base change.
        var source = NativeIds.Fnv(NativeIds.Derive(mod, "npc-source", template));
        // Grow as identities are checked so an impossible count cannot force a huge up-front allocation.
        var definitions = new List<QuestNpcDefinition>();
        var ids = new HashSet<uint>();
        for (int i = 0; i < count; ++i)
        {
            var key = $"{id}_copy_{i.ToString(CultureInfo.InvariantCulture)}";
            var guid = NativeIds.Derive(mod, "npc", key);
            if (hasTemplateGuid && guid == templateGuid)
                throw new ArgumentException("A villager copy group cannot clone its own slot template.", nameof(template));
            var npcId = NativeIds.Fnv(guid);
            if (npcId == 0 || !ids.Add(npcId)) throw new ArgumentException("NPC ID collision. Choose a different group ID.", nameof(id));
            var cloneName = $"Kiln_{mod}_{key}_{source:x8}";
            if (cloneName.Length > MaxCloneNameLength || cloneName.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-')))
                throw new ArgumentException($"Generated clone name \"{cloneName}\" must be 1..{MaxCloneNameLength} characters of [A-Za-z0-9_.-].", nameof(id));
            definitions.Add(new QuestNpcDefinition
            {
                ModId = mod, Id = key, Template = template, Clone = true, CloneGuid = guid,
                CloneName = cloneName,
            });
        }
        return definitions.ToArray();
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
        // Canonicalize negative zero for the saved float and placement snapshot.
        if (wanderRadius == 0) wanderRadius = 0f;
        _world.RequireTickThread();
        var created = new List<NpcCopy>();
        if (_busy) return new(created, "This group is already being changed.");
        _busy = true;
        try
        {
            _world.RequireReady(_slots, forSpawn: true);
            var free = new List<int>();
            for (int i = 0; i < Capacity && free.Count < count; ++i)
                if (_world.Find(GuidAt(i), readRadius: false) == null) free.Add(i);
            if (free.Count != count) return new(created, $"Only {free.Count} of {count} requested slots are free.");
            foreach (int i in free)
            {
                var slot = _slots[i];
                // Spawn events can run other mods synchronously.
                if (_world.Find(slot.Guid, readRadius: false) != null) return new(created, $"Slot {i} is now occupied.");
                var result = _world.Place(slot, at, yawDegrees, wanderRadius);
                if (!result.Ok || result.Entity.IsNone) return new(created, result.Reason ?? $"The game refused slot {i}.");
                created.Add(Copy(i, result.Entity.Id, at, wanderRadius));
            }
            return new(created, null);
        }
        catch (Exception ex) when (ex is KilnUnavailableException or SpawnException or InvalidOperationException or ArgumentException)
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
        _world.RequireTickThread();
        _world.RequireReady(_slots, forSpawn: false);
        var result = new List<NpcCopy>();
        for (int i = 0; i < Capacity; ++i)
            if (_world.Find(GuidAt(i), readRadius: true) is { } current)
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
        _world.RequireTickThread();
        if (_busy) return false;
        _busy = true;
        try
        {
            _world.RequireReady(_slots, forSpawn: false);
            var entry = _slots[slot];
            return _world.Find(entry.Guid, readRadius: false) is { } current && _world.Remove(entry, current.Entity);
        }
        finally { _busy = false; }
    }

    private Guid GuidAt(int i) => _slots[i].Guid;
    private NpcCopy Copy(int slot, EntityId entity, WorldPosition at, float? radius) =>
        new(slot, GuidAt(slot), entity, at, radius, $"{DisplayName} {slot + 1}");

    internal interface IWorld
    {
        void RequireTickThread();
        void RequireReady(Slot[] slots, bool forSpawn);
        (EntityId Entity, WorldPosition Position, float? Radius)? Find(Guid template, bool readRadius);
        SpawnResult Place(Slot slot, WorldPosition at, float yaw, float radius);
        bool Remove(Slot slot, EntityId entity);
    }

    internal static bool Matches(Slot slot, NativeNpcInfo? npc) =>
        npc is { IsClone: true, Roster: false, Place: null, Unlock: 0, SummonItem.Length: 0 } &&
        npc.FullId == slot.FullId && $"{npc.Mod}:{npc.Id}" == slot.FullId &&
        npc.Guid == slot.Guid && npc.NpcId == NativeIds.Fnv(npc.Guid) && npc.Template == slot.Name;

    // The game enforces uniqueness by 32-bit NpcId across the entire world, including other mods.
    internal static void RequireIdentities(Slot[] slots, IEnumerable<NativeNpcInfo> built, IEnumerable<uint> roster)
    {
        var claimed = roster.ToHashSet();
        var collisions = new HashSet<uint>();
        var clones = new Dictionary<string, NativeNpcInfo>(StringComparer.Ordinal);
        foreach (var npc in built)
        {
            if (!npc.IsClone) continue;
            if (!claimed.Add(npc.NpcId)) collisions.Add(npc.NpcId);
            clones[npc.FullId] = npc;
        }
        foreach (var slot in slots)
        {
            if (!Matches(slot, clones.GetValueOrDefault(slot.FullId)))
                throw new InvalidOperationException($"Missing or stale clone {slot.FullId}. Bake the mod and restart with matching clients.");
            if (collisions.Contains(NativeIds.Fnv(slot.Guid)))
                throw new InvalidOperationException($"Clone {slot.FullId} shares its NPC ID with another clone or a roster NPC.");
        }
    }

    internal sealed class LiveWorld : IWorld
    {
        private const string ClientSyncMessage =
            "NPC copies require \"side\": \"both\" and \"clients\": \"mod\" in kiln.mod.json so clients build the same clone templates.";
        private readonly ModContext _owner;
        private readonly string? _clientSyncError;

        internal LiveWorld(ModContext owner, QuestNpcDefinition[] definitions)
        {
            _owner = owner;
            // Check the shipped files once at setup. During the bake the file does not exist yet.
            if (!NativeExport.Baking) _clientSyncError = ClientSyncIssue(owner) ?? PackIssue(owner, definitions);
        }

        // A server-local NativeExport cache can make the boot manifest look complete even when a fresh
        // client will have no template. Check the package itself, including the source omitted at boot.
        internal static string? PackIssue(ModContext owner, QuestNpcDefinition[] definitions)
        {
            var path = $"quests/generated/{owner.Info.Id}.json";
            var error = $"Bake and ship {path} with the same mod on server and clients.";
            try
            {
                if (Read(owner, path) is not { } json || JsonNode.Parse(json) is not JsonObject root ||
                    root["npcs"] is not JsonObject npcs) return error;
                foreach (var def in definitions)
                {
                    if (npcs[def.Id] is not JsonObject npc || npc["clone"] is not JsonObject clone ||
                        npc.ContainsKey("roster") || npc["place"] is not null || (string?)npc["template"] != def.Template ||
                        (string?)clone["name"] != def.CloneName || !Guid.TryParse((string?)clone["guid"], out var guid) || guid != def.CloneGuid)
                        return $"Missing or stale clone {def.FullId}. {error}";
                }
                return null;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
            {
                return error;
            }
        }

        private static string? Read(ModContext owner, string path) => owner.Info.Directory.Length == 0 ? null :
            BakedFiles.Read(ModFiles.ContentDirectory(owner.Info.Directory, out var followLinks), path, followLinks: followLinks)?.TrimStart('\uFEFF');

        internal static string? ClientSyncIssue(ModContext owner)
        {
            if (owner.Info.Side != ModSide.Both) return ClientSyncMessage;
            try
            {
                if (Read(owner, "kiln.mod.json") is not { } json) return ClientSyncMessage;
                using var doc = JsonDocument.Parse(json,
                    new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                var declared = doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("clients", out var c) && c.ValueKind == JsonValueKind.String
                    ? c.GetString() : null;
                return declared == "mod" ? null : ClientSyncMessage;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                return ClientSyncMessage;
            }
        }

        public void RequireTickThread() => Services.RequireTickThread("NPC copies");

        public void RequireReady(Slot[] slots, bool forSpawn)
        {
            if (!_owner.Alive || QuestsInternals.CurrentMod != _owner || !Lifecycle.IsServerRunning)
                throw new InvalidOperationException("Use this group from the defining mod in a running server world.");
            if (_clientSyncError is not null)
                throw new InvalidOperationException(_clientSyncError);
            if (!Kiln.Spawn.WorldRunning)
                throw new KilnUnavailableException("spawn.world", "The server world is not ready yet.");
            // As in NativeQuests.PlaceWhenReady, a hosted server may step before its entities arrive.
            if (!Saves.WorldDataReady || (Client.Available && Client.IsHosting && Quests.Online().Count == 0))
                throw new InvalidOperationException("Wait for the saved world and its host to finish loading.");
            if (forSpawn)
            {
                if (!Kiln.Spawn.SupportsComponents)
                    throw new KilnUnavailableException("spawn.components", "kiln.spawn component writes are unavailable on this build.");
                if (Layout.Current() is null)
                    throw new InvalidOperationException("The game's saved villager layout is unavailable.");
            }
            if (NativeQuests.Mod(_owner.Info.Id) is not { Ok: true })
                throw new InvalidOperationException("NPC copies require the mod's baked native quests on this server.");
            var roster = Knowledge.Npcs;
            if (roster.Count == 0 || roster.Count != Knowledge.Status?.Npcs)
                throw new InvalidOperationException("The NPC roster is not available to check clone identities.");
            RequireIdentities(slots, NativeQuests.Mods.Where(m => m.Ok).SelectMany(m => m.Npcs), roster.Select(n => n.NpcId));
        }

        public (EntityId, WorldPosition, float?)? Find(Guid template, bool readRadius)
        {
            var ids = Kiln.Spawn.Find(template, max: 2);
            if (ids.Count == 0) return null;
            if (ids.Count != 1 || ids[0].IsNone || ids[0].IsPlayer || Kiln.Spawn.Inspect(ids[0]) is not { } info || info.Template != template)
                throw new InvalidOperationException($"No unique current entity for NPC template {template}.");
            float? radius = null;
            if (readRadius && World.Available && Layout.Current() is { } layout)
            {
                try
                {
                    radius = layout.ReadRadius(World.ReadBytes(info.Entity, Component));
                }
                catch (KilnUnavailableException)
                {
                    radius = null;
                }
            }
            return (info.Entity, info.Position, radius);
        }

        public SpawnResult Place(Slot slot, WorldPosition at, float yaw, float radius)
        {
            if (!_owner.Alive || QuestsInternals.CurrentMod != _owner) throw new InvalidOperationException("The mod is unloading.");
            if (Layout.Current() is not { } layout) throw new InvalidOperationException("The game's saved villager layout is unavailable.");
            var result = Kiln.Spawn.TryEntity(slot.Guid, at, yaw, new SpawnOptions
            {
                Flags = SpawnFlags.NoTrack,
                Components = [SpawnComponent.Of(Component, layout.Saved(at, radius))],
            });
            if (result.Ok && !result.Entity.IsNone && _owner.Alive) Dialogues.Bind(slot.FullId, result.Entity.Id);
            return result;
        }

        public bool Remove(Slot slot, EntityId entity)
        {
            if (entity.IsNone || entity.IsPlayer || Kiln.Spawn.Inspect(entity)?.Template != slot.Guid) return false;
            if (!Kiln.Spawn.Destroy(entity)) return false;
            Dialogues.Unbind(slot.FullId);
            QuestNpc.Forget(slot.Guid);
            return true;
        }
    }

    // Both pinned archives and Hotfix 9 contain an all-zero initial ActiveNpcStateSaved on all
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
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(Range), radius == 0 ? 0f : radius);
            return bytes;
        }

        internal float? ReadRadius(byte[]? data)
        {
            if (!Valid || data == null || data.Length != Size || data[Override] == 0) return null;
            var radius = BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(Range));
            if (!float.IsFinite(radius) || radius < 0) return null;
            return radius == 0 ? 0f : radius;
        }
    }
}
