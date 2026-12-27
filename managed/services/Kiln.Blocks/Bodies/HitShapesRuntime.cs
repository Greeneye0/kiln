// SPDX-License-Identifier: MIT
// Runtime spawning, native binding, toggle and readback of joint-attached creature hit shapes.
using System.Collections.Concurrent;

namespace Kiln;

/// <summary>Runtime control and readback for custom joint-attached hit shapes defined on <see cref="BodyBlock.HitShapes"/>.
/// Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
[ServerOnly]
public static class CreatureHitShapes
{
    /// <summary>Switches every custom hit shape with <paramref name="name"/> on <paramref name="creature"/> on or off
    /// while the creature lives. Returns the number of matched hit-shape parts (0 when none match, the creature has no
    /// custom hit shapes, or on a late call after mod unload). Tick thread.</summary>
    [ServerOnly, TickThreadOnly]
    public static int SetEnabled(EntityId creature, string name, bool enabled)
    {
        if (creature.IsNone) throw new ArgumentException("A valid creature entity is required.", nameof(creature));
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (HitShapesRuntime.BackendOverride is { } test) return test.SetEnabled(creature, name, enabled);
        if (!ModContext.TryCallerOrRetired("CreatureHitShapes.SetEnabled", out var mod)) return 0;
        Services.RequireTickThread("CreatureHitShapes.SetEnabled");
        if (ModContext.LateCall("CreatureHitShapes.SetEnabled", mod)) return 0;
        return HitShapesRuntime.SetEnabledNative(creature, name, enabled);
    }

    /// <summary>Reads the current enabled state of custom hit shapes named <paramref name="name"/> on
    /// <paramref name="creature"/>: <c>true</c> if any matching part is enabled, <c>false</c> if all matching parts are
    /// disabled, or <c>null</c> when no matching hit shape exists on the creature (or on a late call). Tick thread.</summary>
    [ServerOnly, TickThreadOnly]
    public static bool? IsEnabled(EntityId creature, string name)
    {
        if (creature.IsNone) throw new ArgumentException("A valid creature entity is required.", nameof(creature));
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var parts = Get(creature);
        var found = false;
        foreach (var p in parts)
        {
            if (!string.Equals(p.Name, name, StringComparison.Ordinal)) continue;
            found = true;
            if (p.Enabled) return true;
        }
        return found ? false : null;
    }

    /// <summary>Reads the live state of every custom hit-shape part attached to <paramref name="creature"/>, or an empty
    /// list when the creature has none (or on a late call after mod unload). Tick thread.</summary>
    [ServerOnly, TickThreadOnly]
    public static IReadOnlyList<LiveHitShape> Get(EntityId creature)
    {
        if (creature.IsNone) throw new ArgumentException("A valid creature entity is required.", nameof(creature));
        if (HitShapesRuntime.BackendOverride is { } test) return test.Get(creature);
        if (!ModContext.TryCallerOrRetired("CreatureHitShapes.Get", out var mod)) return [];
        Services.RequireTickThread("CreatureHitShapes.Get");
        if (ModContext.LateCall("CreatureHitShapes.Get", mod)) return [];
        return HitShapesRuntime.GetNative(creature);
    }

    extension(CreatureRef creature)
    {
        /// <summary>Switches every custom hit shape with <paramref name="name"/> on this creature on or off. Returns the
        /// number of matched parts. Tick thread. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
        [ServerOnly, TickThreadOnly]
        public int SetHitShapeEnabled(string name, bool enabled) => SetEnabled(creature.Entity, name, enabled);

        /// <summary>Reads the current enabled state of custom hit shapes named <paramref name="name"/> on this creature,
        /// or <c>null</c> when none match. Tick thread. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
        [ServerOnly, TickThreadOnly]
        public bool? IsHitShapeEnabled(string name) => IsEnabled(creature.Entity, name);

        /// <summary>Reads the live state of every custom hit-shape part on this creature. Tick thread. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
        [ServerOnly, TickThreadOnly]
        public IReadOnlyList<LiveHitShape> GetHitShapes() => Get(creature.Entity);
    }
}

internal interface IHitShapesBackend
{
    int SetEnabled(EntityId creature, string name, bool enabled);
    IReadOnlyList<LiveHitShape> Get(EntityId creature);
}

internal interface IHitShapesRuntimeOps
{
    bool OnServerTick { get; }
    bool IsAvailable(out string? reason);
    bool Exists(EntityId entity);
    bool IsDead(EntityId entity);
    bool IsBound(EntityId parent);
    bool TryGetPosition(EntityId entity, out WorldPosition pos);
    byte[]? ReadFaction(EntityId entity);
    (bool Ok, EntityRef Entity, string? Reason) TrySpawn(string templateName, WorldPosition pos, SpawnOptions options);
    void DestroyIfAlive(EntityRef entity);
    int Bind(ulong owner, EntityId parent, ReadOnlySpan<HitShapesNative.PartDesc> descs);
    void Unbind(EntityId parent);
    int SetEnabled(EntityId parent, string name, bool enabled);
    IReadOnlyList<LiveHitShape> Get(EntityId parent, IReadOnlyDictionary<int, string>? jointNames);
}

/// <summary>Pure-data hit-shape recipe for a compiled creature template. Holds zero references to mod assemblies or
/// <see cref="ModContext"/> so keeping it across a mod unload never pins an unloaded AssemblyLoadContext.</summary>
internal sealed record HitShapeProfile(
    string Mod,
    string Name,
    string Variant,
    Guid TemplateGuid,
    IReadOnlyList<HitShapeGroup> Groups,
    IReadOnlyDictionary<int, string> JointNames)
{
    internal static HitShapeProfile From(NpcCreature c)
    {
        var joints = new Dictionary<int, string>(c.HitShapeGroups.Count);
        foreach (var g in c.HitShapeGroups) joints[g.JointIndex] = g.Joint;
        return new HitShapeProfile(c.Mod, c.Name, c.Variant, c.TemplateGuid, c.HitShapeGroups.ToArray(), joints);
    }
}

internal static unsafe class HitShapesRuntime
{
    private sealed class Attached(HitShapeProfile profile, List<EntityRef> parts)
    {
        public HitShapeProfile Profile = profile;
        public List<EntityRef> Parts = parts;
        public bool PendingReenable;
        public HitShapeProfile? PendingReload;
    }

    // Bind under Kiln.Blocks' own non-mod owner so living creatures whose parent template permanently stripped root
    // Combat colliders at boot stay hittable and animated even when the defining mod unloads.
    private static readonly Creatures.OwnerKey BlocksHitShapesOwner = Creatures.OwnerKey.Named("blocks:hit_shapes");
    private static readonly ConcurrentDictionary<uint, Attached> Bound = new();
    private static readonly ConcurrentDictionary<Guid, HitShapeProfile> ProfilesByTemplate = new();
    private static readonly ConcurrentDictionary<string, HitShapeProfile> ProfilesByVariant = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<uint, string> WarnedAttachFailures = new();
    private static readonly ConcurrentDictionary<string, byte> WarnedRemovedOnReload = new(StringComparer.Ordinal);
    private static bool _warnedUnavailable;
    private static bool _bindUnavailable;

    /// <summary>Tests: replaces the native kiln.creatures backend for <see cref="CreatureHitShapes"/>.</summary>
    internal static IHitShapesBackend? BackendOverride;
    /// <summary>Tests: replaces native/world/spawn calls inside <see cref="HitShapesRuntime"/>.</summary>
    internal static IHitShapesRuntimeOps? OpsOverride;

    private static IHitShapesRuntimeOps Ops => OpsOverride ?? NativeRuntimeOps.Instance;

    internal static bool IsAttached(EntityId parent) => Bound.ContainsKey(parent.Value);
    internal static bool HasProfiles => !ProfilesByTemplate.IsEmpty || !ProfilesByVariant.IsEmpty;

    internal static HitShapeProfile? TryGetProfile(string? variant, Guid templateGuid)
    {
        if (!string.IsNullOrEmpty(variant) && ProfilesByVariant.TryGetValue(variant, out var byVar)) return byVar;
        if (templateGuid != Guid.Empty && ProfilesByTemplate.TryGetValue(templateGuid, out var byTpl)) return byTpl;
        return null;
    }

    /// <summary>Clears world-scoped runtime bindings when a hosted world stops, while retaining process-scoped
    /// pure-data profiles for templates whose root Combat colliders remain stripped until process exit.</summary>
    internal static void ClearWorld()
    {
        Bound.Clear();
        WarnedAttachFailures.Clear();
        _bindUnavailable = false;
    }

    internal static void Reset()
    {
        ClearWorld();
        ProfilesByTemplate.Clear();
        ProfilesByVariant.Clear();
        WarnedRemovedOnReload.Clear();
        _warnedUnavailable = false;
    }

    internal static void Register(NpcCreature c)
    {
        if (c.HitShapeGroups.Count == 0)
        {
            if (TryGetProfile(c.Variant, c.TemplateGuid) != null && WarnedRemovedOnReload.TryAdd(c.Variant, 0))
            {
                BlocksBridge.Log(LogLevel.Warn,
                    $"blocks: creature {c.Name}: removing hitShapes on reload takes effect after restart; keeping existing shapes so stripped creatures stay hittable");
            }
            return;
        }
        var profile = HitShapeProfile.From(c);
        ProfilesByVariant[profile.Variant] = profile;
        if (profile.TemplateGuid != Guid.Empty) ProfilesByTemplate[profile.TemplateGuid] = profile;

        // If the mod reloaded while creatures of this block are still alive, refresh their hit shapes to the new recipe.
        var ops = Ops;
        foreach (var kv in Bound)
        {
            var att = kv.Value;
            var same = string.Equals(att.Profile.Variant, profile.Variant, StringComparison.Ordinal) ||
                       (profile.TemplateGuid != Guid.Empty && att.Profile.TemplateGuid == profile.TemplateGuid);
            if (!same || ReferenceEquals(att.Profile, profile)) continue;
            if (ops.OnServerTick) ReattachNow(ops, new EntityId(kv.Key), att, profile);
            else att.PendingReload = profile;
        }
    }

    internal static void Prune()
    {
        if (Bound.IsEmpty) return;
        var ops = Ops;
        if (!ops.OnServerTick) return;
        foreach (var kv in Bound)
        {
            var id = kv.Key;
            var att = kv.Value;
            var e = new EntityId(id);
            // Also check ops.IsBound(e) so a parent that despawned and had its EntityId recycled within the 40-tick
            // poll window (already pruned natively by hit_shapes_pre) is evicted and re-attached on the same poll.
            if (!ops.Exists(e) || ops.IsDead(e) || !ops.IsBound(e))
            {
                if (Bound.TryRemove(id, out var old))
                {
                    ops.Unbind(e);
                    DestroyParts(ops, old.Parts);
                }
                WarnedAttachFailures.TryRemove(id, out _);
                continue;
            }
            if (att.PendingReload is { } reload)
            {
                att.PendingReload = null;
                ReattachNow(ops, e, att, reload);
                continue;
            }
            if (att.PendingReenable)
            {
                att.PendingReenable = false;
                ReenableAllShapes(ops, e, att.Profile);
            }
        }
    }

    /// <summary>Called when <paramref name="modId"/> unloads. Because parent template root Combat colliders remain
    /// stripped for the life of the process, living creatures keep their child hit-shape colliders alive and animated
    /// rather than becoming unhittable; any shapes the mod had disabled are re-enabled so creatures cannot stay stuck
    /// invincible. Pure-data profiles remain (zero ALC pin) so persistent stripped templates stay hittable if spawned
    /// again before process exit.</summary>
    internal static void Unload(string modId)
    {
        if (Bound.IsEmpty || string.IsNullOrEmpty(modId)) return;
        var ops = Ops;
        var onTick = ops.OnServerTick;
        foreach (var kv in Bound)
        {
            var att = kv.Value;
            if (!string.Equals(att.Profile.Mod, modId, StringComparison.Ordinal)) continue;
            if (onTick) ReenableAllShapes(ops, new EntityId(kv.Key), att.Profile);
            else att.PendingReenable = true;
        }
    }

    internal static void Attach(NpcCreature c, EntityId parent)
    {
        if (c.HitShapeGroups.Count == 0) return;
        var profile = TryGetProfile(c.Variant, c.TemplateGuid) ?? HitShapeProfile.From(c);
        AttachProfile(profile, parent);
    }

    internal static void AttachProfile(HitShapeProfile profile, EntityId parent)
    {
        var ops = Ops;
        if (profile.Groups.Count == 0 || parent.IsNone || !ops.OnServerTick || _bindUnavailable) return;
        if (Bound.ContainsKey(parent.Value)) return;
        if (!ops.Exists(parent) || ops.IsDead(parent)) return;

        if (!ops.IsAvailable(out var unavailableReason))
        {
            if (!_warnedUnavailable)
            {
                _warnedUnavailable = true;
                BlocksBridge.Log(LogLevel.Warn, $"blocks: creature {profile.Name}: {unavailableReason}; hit shapes will not attach");
            }
            return;
        }
        if (!ops.TryGetPosition(parent, out var pos)) return;

        var (spawned, descs, firstFailTpl, firstFailReason) = SpawnParts(ops, profile, parent, pos);
        if (descs.Count == 0)
        {
            WarnAttachOnce(parent.Value, $"{firstFailTpl}:{firstFailReason}",
                $"blocks: creature {profile.Name}: could not spawn hit shape {firstFailTpl} for {parent}: {firstFailReason} (will retry on next poll)");
            return;
        }
        if (descs.Count < profile.Groups.Count)
        {
            BlocksBridge.Log(LogLevel.Warn,
                $"blocks: creature {profile.Name}: spawned only {descs.Count} of {profile.Groups.Count} hit shape(s) for {parent} (failed at {firstFailTpl}: {firstFailReason}); binding the spawned shape(s) so creature stays hittable");
        }

        var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(descs);
        var rc = ops.Bind(BlocksHitShapesOwner.Native, parent, span);
        if (rc != HitShapesNative.Ok)
        {
            DestroyParts(ops, spawned);
            if (rc == HitShapesNative.Unavailable) _bindUnavailable = true;
            WarnAttachOnce(parent.Value, $"bind:{rc}",
                $"blocks: creature {profile.Name}: could not bind {descs.Count} hit shape(s) on {parent} (rc {rc})");
            return;
        }
        WarnedAttachFailures.TryRemove(parent.Value, out _);
        Bound[parent.Value] = new Attached(profile, spawned);
    }

    private static (List<EntityRef> Spawned, List<HitShapesNative.PartDesc> Descs, string? FailTemplate, string? FailReason)
        SpawnParts(IHitShapesRuntimeOps ops, HitShapeProfile profile, EntityId parent, WorldPosition pos)
    {
        var id = parent.Value;
        var comps = new List<SpawnComponent>(4)
        {
            SpawnComponent.Of("ImpactHierarchy", Words(id, id, 0u, id)),
            SpawnComponent.Of("DespawnLink", Words(id, 1u)),
            SpawnComponent.Of("OwnerRelationship", Words(id)),
        };
        if (ops.ReadFaction(parent) is { } faction) comps.Add(SpawnComponent.Of("Faction", faction));

        var spawned = new List<EntityRef>(profile.Groups.Count);
        var descs = new List<HitShapesNative.PartDesc>(profile.Groups.Count);
        var opts = new SpawnOptions
        {
            Tag = $"blocks:{profile.Mod}:hitshape",
            Flags = SpawnFlags.Transient | SpawnFlags.NoTrack,
            Components = comps,
        };

        string? firstFailReason = null;
        string? firstFailTpl = null;
        try
        {
            // Spawn initially-enabled shapes before initially-disabled ones so a partial spawn when the entity pool
            // is nearly full still yields at least one active hittable collider.
            for (var pass = 0; pass < 2; pass++)
            {
                var wantEnabled = pass == 0;
                for (var i = 0; i < profile.Groups.Count; i++)
                {
                    var g = profile.Groups[i];
                    if (g.InitialEnabled != wantEnabled) continue;
                    var (ok, ent, reason) = ops.TrySpawn(g.TemplateName, pos, opts);
                    if (!ok)
                    {
                        firstFailReason ??= reason ?? "spawn refused";
                        firstFailTpl ??= g.TemplateName;
                        return (spawned, descs, firstFailTpl, firstFailReason);
                    }
                    spawned.Add(ent);

                    var d = new HitShapesNative.PartDesc
                    {
                        Size = (uint)sizeof(HitShapesNative.PartDesc),
                        PartEntity = ent.Id.Value,
                        JointIndex = (ushort)g.JointIndex,
                        Enabled = g.InitialEnabled ? (byte)1 : (byte)0,
                        DamageFactor = g.DamageFactor,
                        RestPosX = g.RestPos.X,
                        RestPosY = g.RestPos.Y,
                        RestPosZ = g.RestPos.Z,
                        RestRotX = g.RestRot.X,
                        RestRotY = g.RestRot.Y,
                        RestRotZ = g.RestRot.Z,
                        RestRotW = g.RestRot.W,
                    };
                    HitShapesNative.WriteName(d.Name, g.Name);
                    descs.Add(d);
                }
            }
        }
        catch
        {
            DestroyParts(ops, spawned);
            throw;
        }
        return (spawned, descs, firstFailTpl, firstFailReason);
    }

    private static void ReattachNow(IHitShapesRuntimeOps ops, EntityId parent, Attached att, HitShapeProfile profile)
    {
        if (!ops.Exists(parent) || ops.IsDead(parent))
        {
            if (Bound.TryRemove(parent.Value, out var gone))
            {
                ops.Unbind(parent);
                DestroyParts(ops, gone.Parts);
            }
            return;
        }
        if (_bindUnavailable || !ops.IsAvailable(out _) || !ops.TryGetPosition(parent, out var pos)) return;

        // Spawn and bind the replacement shapes BEFORE destroying the old ones so a failed reload (e.g. pool full or
        // new templates not registered until restart) never turns a living creature unhittable.
        var (newSpawned, newDescs, firstFailTpl, firstFailReason) = SpawnParts(ops, profile, parent, pos);
        if (newDescs.Count == 0)
        {
            BlocksBridge.Log(LogLevel.Warn,
                $"blocks: creature {profile.Name}: reload could not spawn replacement hit shape {firstFailTpl} for {parent} ({firstFailReason}); keeping existing shapes");
            return;
        }

        var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(newDescs);
        var rc = ops.Bind(BlocksHitShapesOwner.Native, parent, span);
        if (rc != HitShapesNative.Ok)
        {
            DestroyParts(ops, newSpawned);
            BlocksBridge.Log(LogLevel.Warn,
                $"blocks: creature {profile.Name}: reload could not bind replacement hit shapes on {parent} (rc {rc}); keeping existing shapes");
            return;
        }

        var oldParts = att.Parts;
        Bound[parent.Value] = new Attached(profile, newSpawned);
        DestroyParts(ops, oldParts);
    }

    private static void ReenableAllShapes(IHitShapesRuntimeOps ops, EntityId parent, HitShapeProfile profile)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var g in profile.Groups)
        {
            if (string.IsNullOrEmpty(g.Name) || !seen.Add(g.Name)) continue;
            try { ops.SetEnabled(parent, g.Name, true); }
            catch (Exception e) when (e is NotSupportedException or InvalidOperationException or KilnUnavailableException) { }
        }
    }

    private static void WarnAttachOnce(uint parentId, string key, string message)
    {
        if (WarnedAttachFailures.TryGetValue(parentId, out var prev) && string.Equals(prev, key, StringComparison.Ordinal))
            return;
        WarnedAttachFailures[parentId] = key;
        BlocksBridge.Log(LogLevel.Warn, message);
    }

    internal static int SetEnabledNative(EntityId creature, string name, bool enabled) =>
        Ops.SetEnabled(creature, name, enabled);

    internal static IReadOnlyList<LiveHitShape> GetNative(EntityId creature)
    {
        Bound.TryGetValue(creature.Value, out var attached);
        return Ops.Get(creature, attached?.Profile.JointNames);
    }

    private static void DestroyParts(IHitShapesRuntimeOps ops, List<EntityRef> parts)
    {
        foreach (var p in parts) ops.DestroyIfAlive(p);
    }

    private static byte[] Words(params uint[] words)
    {
        var bytes = new byte[words.Length * 4];
        for (var i = 0; i < words.Length; i++) BitConverter.TryWriteBytes(bytes.AsSpan(i * 4, 4), words[i]);
        return bytes;
    }

    private sealed class NativeRuntimeOps : IHitShapesRuntimeOps
    {
        public static readonly NativeRuntimeOps Instance = new();
        public bool OnServerTick => NpcServerSide.Now;

        public bool IsAvailable(out string? reason)
        {
            var table = HitShapesNative.Get();
            if (table == null)
            {
                reason = "kiln.creatures does not expose hit shapes on this build";
                return false;
            }
            var status = new HitShapesNative.Status { Size = (uint)sizeof(HitShapesNative.Status) };
            if (table->GetStatus(&status) != HitShapesNative.Ok || status.Available == 0)
            {
                reason = "joint-attached hit shapes are unavailable on this game build";
                return false;
            }
            reason = null;
            return true;
        }

        public bool Exists(EntityId entity) => World.Exists(entity);

        public bool IsDead(EntityId entity)
        {
            try { return Creatures.Of(entity).Inspect() is { Dead: true }; }
            catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or NotSupportedException or ArgumentException)
            {
                return false;
            }
        }

        public bool IsBound(EntityId parent)
        {
            var table = HitShapesNative.Get();
            if (table == null) return true;
            uint total = 0;
            var rc = table->Get(parent.Value, null, 0, &total);
            return rc == HitShapesNative.NotFound ? false : rc != HitShapesNative.Ok || total > 0;
        }

        public bool TryGetPosition(EntityId entity, out WorldPosition pos) => World.TryGetPosition(entity, out pos);
        public byte[]? ReadFaction(EntityId entity) => World.ReadBytes(entity, "Faction");

        public (bool Ok, EntityRef Entity, string? Reason) TrySpawn(string templateName, WorldPosition pos, SpawnOptions options)
        {
            try
            {
                var res = Spawn.TryEntity(templateName, pos, 0f, options);
                return (res.Ok, res.Entity, res.Reason);
            }
            catch (Exception e) when (e is ArgumentException or KilnUnavailableException or InvalidOperationException)
            {
                return (false, EntityRef.None, e.Message);
            }
        }

        public void DestroyIfAlive(EntityRef entity)
        {
            try { if (Capabilities.Is("spawn.destroy")) Spawn.DestroyIfAlive(entity); }
            catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException) { }
        }

        public int Bind(ulong owner, EntityId parent, ReadOnlySpan<HitShapesNative.PartDesc> descs)
        {
            var table = HitShapesNative.Get();
            if (table == null) return HitShapesNative.Unavailable;
            fixed (HitShapesNative.PartDesc* ptr = descs)
                return table->Bind(owner, parent.Value, ptr, (uint)descs.Length);
        }

        public void Unbind(EntityId parent)
        {
            var table = HitShapesNative.Get();
            if (table != null) table->Unbind(parent.Value);
        }

        public int SetEnabled(EntityId creature, string name, bool enabled)
        {
            var table = HitShapesNative.Get();
            if (table == null)
                throw new NotSupportedException("CreatureHitShapes.SetEnabled: kiln.creatures hit shapes are unavailable on this server build");
            var utf8 = System.Text.Encoding.UTF8.GetBytes(name);
            uint matched = 0;
            int rc;
            fixed (byte* p = utf8)
                rc = table->SetEnabled(creature.Value, new NativeStr { Ptr = p, Len = (nuint)utf8.Length }, enabled ? (byte)1 : (byte)0, &matched);
            if (rc == HitShapesNative.NotFound) return 0;
            if (rc == HitShapesNative.WrongThread) throw new InvalidOperationException("CreatureHitShapes.SetEnabled: must be called on the server tick thread");
            if (rc == HitShapesNative.Unavailable) throw new NotSupportedException("CreatureHitShapes.SetEnabled: hit shapes are unavailable on this server build");
            if (rc != HitShapesNative.Ok) throw new InvalidOperationException($"CreatureHitShapes.SetEnabled failed (rc {rc})");
            return (int)matched;
        }

        public IReadOnlyList<LiveHitShape> Get(EntityId creature, IReadOnlyDictionary<int, string>? jointNames)
        {
            var table = HitShapesNative.Get();
            if (table == null)
                throw new NotSupportedException("CreatureHitShapes.Get: kiln.creatures hit shapes are unavailable on this server build");
            uint total = 0;
            var rc = table->Get(creature.Value, null, 0, &total);
            if (rc == HitShapesNative.NotFound || total == 0) return [];
            if (rc == HitShapesNative.WrongThread) throw new InvalidOperationException("CreatureHitShapes.Get: must be called on the server tick thread");
            if (rc == HitShapesNative.Unavailable) throw new NotSupportedException("CreatureHitShapes.Get: hit shapes are unavailable on this server build");
            if (rc != HitShapesNative.Ok) throw new InvalidOperationException($"CreatureHitShapes.Get failed (rc {rc})");

            var buf = new HitShapesNative.PartState[total];
            for (var i = 0; i < buf.Length; i++) buf[i].Size = (uint)sizeof(HitShapesNative.PartState);
            uint count = 0;
            fixed (HitShapesNative.PartState* ptr = buf)
                rc = table->Get(creature.Value, ptr, (uint)buf.Length, &count);
            if (rc == HitShapesNative.NotFound) return [];
            if (rc != HitShapesNative.Ok) throw new InvalidOperationException($"CreatureHitShapes.Get failed (rc {rc})");

            var n = (int)Math.Min(count, (uint)buf.Length);
            var result = new LiveHitShape[n];
            for (var i = 0; i < n; i++)
            {
                var s = buf[i];
                string? joint = null;
                jointNames?.TryGetValue(s.JointIndex, out joint);
                result[i] = new LiveHitShape(
                    new EntityId(s.PartEntity), s.JointIndex, joint,
                    HitShapesNative.ReadName(in s), s.DamageFactor,
                    s.Enabled != 0, s.Active != 0);
            }
            return result;
        }
    }
}
