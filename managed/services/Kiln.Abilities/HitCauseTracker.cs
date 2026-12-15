// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Runtime.Loader;

namespace Kiln;

/// <summary>Bounded, world-scoped attribution snapshot cache for Ask 1/Ask 3 (<see cref="Abilities.CauseOf"/>,
/// <see cref="Abilities.OwnerPlayerOf"/>). Zero overhead when unused: hooks native spawn/impact/equipment events only
/// after a mod first queries <see cref="Abilities.CauseOf"/>, <see cref="Abilities.OwnerPlayerOf"/>, or calls
/// <see cref="Abilities.EnableOwnerResolution"/>.</summary>
internal static class HitCauseTracker
{
    internal const int MaxSnapshots = 32768;
    private const int MaxAuxSnapshots = 4096;

    private static int _active;
    private static int _nativeBuffObserved;
    private static int _combatHookSubscribed;
    private static long _lastSession = long.MinValue;
    private static ulong _lastEquipStep = ulong.MaxValue;
    private static readonly object InitGate = new();
    private static readonly object Lock = new();

    private static readonly BoundedMap<uint, SourceSnap> ByEntity = new(MaxSnapshots);
    private static readonly BoundedMap<uint, SourceSnap> ByImpact = new(MaxSnapshots);
    private static readonly BoundedMap<uint, EquipSnap> EquipByEntity = new(MaxAuxSnapshots);
    private static readonly BoundedMap<uint, PerkSnap> PerkByEntity = new(MaxAuxSnapshots);
    private static readonly BoundedMap<uint, GemSnap> GemByEntity = new(MaxAuxSnapshots);
    private static readonly BoundedMap<uint, string> ItemNamesCache = new(MaxAuxSnapshots);

    // Optional test overrides (reset cleanly in ResetForTest).
    internal static Func<bool> IsTickThread { get; set; } = static () => Backend.Current.IsTickThread;
    internal static Func<ItemId, string?>? TestItemDisplayNameResolver { get; set; }
    internal static Func<uint, string?>? TestSkillDisplayNameResolver { get; set; }

    internal static bool IsActive => Volatile.Read(ref _active) != 0;

    internal sealed record SourceSnap
    {
        public EntityId Entity { get; init; }
        public EntityId Spawner { get; init; }
        public EntityId OwnerPlayer { get; init; }
        public ItemId Item { get; init; }
        public uint SkillId { get; init; }
        public uint ImpactId { get; init; }
        public uint ProgramId { get; init; }
        public string? TemplateName { get; init; }
        public uint PerkId { get; init; }
        public bool IsDoT { get; init; }
        public bool IsProc { get; init; }
        public bool IsGem { get; init; }
        public bool IsMod { get; init; }
        public bool IsSummon { get; init; }
        public bool IsAmmo { get; init; }
    }

    internal readonly record struct EquipSnap(EntityId OwnerPlayer, ItemId Item);
    internal readonly record struct PerkSnap(EntityId OwnerPlayer, ItemId CarrierItem, uint PerkId);
    internal readonly record struct GemSnap(EntityId OwnerPlayer, ItemId GemItem, ItemId CarrierItem);

    internal static void EnsureActive()
    {
        EnsureSessionCurrent();
        if (Volatile.Read(ref _active) == 0)
        {
            lock (InitGate)
            {
                if (_active == 0)
                {
                    Spawn.EnsureOwnerListener();
                    Spawn.InternalOwnerObserved += OnSpawnOwnerObserved;
                    AbilitiesDispatch.Ensure();
                    AbilitiesDispatch.Tick += OnTick;
                    Volatile.Write(ref _active, 1);
                }
            }
        }
        TryObserveNativeApplyBuff();
        TryWireCombatResolver();
    }

    internal static void ResetForTest(bool deactivate = false)
    {
        lock (Lock)
        {
            ByEntity.Clear();
            ByImpact.Clear();
            EquipByEntity.Clear();
            PerkByEntity.Clear();
            GemByEntity.Clear();
            ItemNamesCache.Clear();
            _lastSession = Lifecycle.ServerSession;
            _lastEquipStep = ulong.MaxValue;
            TestItemDisplayNameResolver = null;
            TestSkillDisplayNameResolver = null;
            IsTickThread = static () => Backend.Current.IsTickThread;
        }
        if (deactivate)
        {
            lock (InitGate)
            {
                if (Interlocked.Exchange(ref _active, 0) != 0)
                {
                    Spawn.InternalOwnerObserved -= OnSpawnOwnerObserved;
                    AbilitiesDispatch.Tick -= OnTick;
                }
            }
        }
    }

    private static void TryObserveNativeApplyBuff()
    {
        if (Volatile.Read(ref _nativeBuffObserved) != 0 || !IsTickThread()) return;
        unsafe
        {
            var t = AbilitiesNative.T;
            if (t == null || t->NativeObserve == null) return;
            var rc = t->NativeObserve(BuffImmunities.ApplyBuffHash, 1);
            if (rc != AbilitiesNative.WrongThread) Interlocked.Exchange(ref _nativeBuffObserved, 1);
        }
    }

    // Directly attaches Kiln.Combat's internal OwnerPlayerResolver (InternalsVisibleTo("Kiln.Abilities")).
    internal static void TryWireCombatResolver()
    {
        Combat.OwnerPlayerResolver ??= ResolveCombatOwner;
    }

    internal static void HookCombatOwnerResolver()
    {
        if (Interlocked.Exchange(ref _combatHookSubscribed, 1) == 0)
        {
            Events.SubscriptionTypeAdded += static type =>
            {
                if (ShouldWireForType(type)) TryWireCombatResolver();
            };
        }
        foreach (var s in Events.Subscriptions)
        {
            if (s.Active && ShouldWireForType(s.Type))
            {
                TryWireCombatResolver();
                return;
            }
        }
        if (IsCombatAssemblyLoaded()) TryWireCombatResolver();
    }

    private static bool IsCombatAssemblyLoaded()
    {
        var alc = AssemblyLoadContext.GetLoadContext(typeof(HitCauseTracker).Assembly);
        if (alc is null) return false;
        foreach (var asm in alc.Assemblies)
        {
            if (string.Equals(asm.GetName().Name, "Kiln.Combat", StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static bool ShouldWireForType(Type type) =>
        string.Equals(type.Assembly.GetName().Name, "Kiln.Combat", StringComparison.Ordinal) ||
        ((type == typeof(KilnEvent) || type == typeof(CancelableEvent)) && IsCombatAssemblyLoaded());

    internal static EntityId ResolveCombatOwner(EntityId attacker, EntityId source, uint impactId)
    {
        if (IsActive)
        {
            if (!source.IsNone && Abilities.OwnerPlayerOf(source) is { IsNone: false } fromSource) return fromSource;
            if (!attacker.IsNone && Abilities.OwnerPlayerOf(attacker) is { IsNone: false } fromAttacker) return fromAttacker;
            if (impactId != 0)
            {
                var cause = Resolve(attacker, source, impactId, 0);
                if (!cause.OwnerPlayer.IsNone) return cause.OwnerPlayer;
            }
        }
        else
        {
            if (!source.IsNone && Spawn.OwnerPlayerOf(source) is { IsNone: false } fromSpawnSource) return fromSpawnSource;
            if (!attacker.IsNone && !attacker.IsPlayer && Spawn.OwnerPlayerOf(attacker) is { IsNone: false } fromSpawnAttacker) return fromSpawnAttacker;
        }
        if (GemDamageTracker.TryAttributeReadOnly(attacker, source, impactId, EntityId.None, 0) is { Player.IsNone: false } gemAttrib)
            return gemAttrib.Player;
        return EntityId.None;
    }

    private static void EnsureSessionCurrent()
    {
        var sess = Lifecycle.ServerSession;
        if (Volatile.Read(ref _lastSession) == sess) return;
        lock (Lock)
        {
            if (_lastSession == sess) return;
            ByEntity.Clear();
            ByImpact.Clear();
            EquipByEntity.Clear();
            PerkByEntity.Clear();
            GemByEntity.Clear();
            ItemNamesCache.Clear();
            _lastSession = sess;
            _lastEquipStep = ulong.MaxValue;
        }
    }

    private static void OnTick(ulong step)
    {
        EnsureSessionCurrent();
        if (!IsActive) return;
        TryObserveNativeApplyBuff();
        bool hasEquip;
        lock (Lock) hasEquip = EquipByEntity.Count > 0;
        if (_lastEquipStep == step || (step % 25 != 0 && hasEquip)) return;
        _lastEquipStep = step;
        RefreshEquipmentSnapshots();
    }

    private static void OnSpawnOwnerObserved(EntitySpawnedByOwnerEvent ev)
    {
        EnsureSessionCurrent();
        RecordSpawnEvent(ev);
    }

    internal static void RecordSpawnEvent(EntitySpawnedByOwnerEvent ev)
    {
        if (ev.Spawned.IsNone) return;
        CacheItemNameOnTick(ev.Item);
        var snap = ClassifyFromSpawn(new SourceSnap
        {
            Entity = ev.Spawned,
            Spawner = ev.Spawner,
            OwnerPlayer = ev.OwnerPlayer,
            Item = ev.Item,
            SkillId = ev.SkillId,
            ImpactId = ev.ImpactId,
            ProgramId = ev.ProgramId,
            TemplateName = ev.TemplateName,
            IsAmmo = (ev.Flags & Spawn.OwnerFlagAmmoItem) != 0,
            IsMod = Spawn.WasSpawnedByMod(ev.Spawned),
        });
        StoreSnapshot(snap);
    }

    internal static void RecordImpactStarted(uint impactId, uint programId, EntityId self, EntityId parent, EntityId root)
    {
        EnsureSessionCurrent();
        if (!IsActive) return;

        var spawner = !parent.IsNone ? parent : root;
        var ownerPlayer = root.IsPlayer ? root : (parent.IsPlayer ? parent : EntityId.None);
        var item = ItemId.None;
        uint skillId = 0;
        string? templateName = null;
        var isAmmo = false;
        var isMod = false;

        if (!self.IsNone)
        {
            isMod = Spawn.WasSpawnedByMod(self);
            if (Spawn.TryGetOwnerInfo(self, out var ownerRec))
            {
                if (!ownerRec.OwnerPlayer.IsNone) ownerPlayer = ownerRec.OwnerPlayer;
                if (!ownerRec.Spawner.IsNone) spawner = ownerRec.Spawner;
                if (!ownerRec.Item.IsNone) item = ownerRec.Item;
                if (ownerRec.SkillId != 0) skillId = ownerRec.SkillId;
                if (string.IsNullOrEmpty(templateName)) templateName = ownerRec.TemplateName;
                isAmmo = (ownerRec.Flags & Spawn.OwnerFlagAmmoItem) != 0;
            }
        }

        var snap = new SourceSnap
        {
            Entity = self,
            Spawner = spawner,
            OwnerPlayer = ownerPlayer,
            Item = item,
            SkillId = skillId,
            ImpactId = impactId,
            ProgramId = programId,
            TemplateName = templateName,
            IsAmmo = isAmmo,
            IsMod = isMod,
            // A buff can start before its slot is visible, or without an observed ApplyBuff call.
            IsDoT = !self.IsNone && !self.IsPlayer && IsTickThread() && GemDamageTracker.HasBuffComponentHook(self),
        };

        if (!self.IsNone && World.Available)
        {
            try
            {
                snap = ReadImpactEcsInto(self, snap);
            }
            catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
            {
                // ECS reads disabled or mid-transition: rely on hook snapshots.
            }
        }

        // Resolve owner/item/perk/gem through snapshotted equipment and ancestors before impact vanishes.
        snap = EnrichFromAncestorsAndEquipment(snap);
        CacheItemNameOnTick(snap.Item);
        StoreSnapshot(snap);
    }

    // The native's self and impact id identify the *applier*. Only the target slot's separate buff entity
    // and its own impact can identify ticks (docs/re/abilities.md, "A buff already running").
    internal static void RecordBuffApplied(ImpactBuffEvent ev)
    {
        if (!IsActive || !IsTickThread() || ev.Error != 0 || ev.Result != 1 || ev.ArgCount < 2 ||
            ev.Target.IsNone || ev.Buff == Guid.Empty) return;
        var buff = GemDamageTracker.ResolveBuffEntityHook(ev.Target, Abilities.IdOf(ev.Buff));
        if (buff.IsNone || buff.IsPlayer || buff == ev.Target || buff == ev.Impact.Self) return;
        RecordBuffSource(ev.Impact, buff, GemDamageTracker.ResolveImpactOfHook(buff));
    }

    internal static void RecordBuffSource(ImpactRef applier, EntityId buff, uint impactId)
    {
        EnsureSessionCurrent();
        if (!IsActive) return;
        var parent = ResolveSourceSnap(applier.Self, applier.ImpactId);
        var owner = parent?.OwnerPlayer ?? EntityId.None;
        if (owner.IsNone) owner = applier.Root.IsPlayer ? applier.Root : Spawn.OwnerPlayerOf(applier.Self);
        var item = parent?.Item ?? ItemId.None;
        CacheItemNameOnTick(item);

        // A refresh can arrive after this buff's ImpactStarted. Keep that program and never reuse the
        // applying program or its id when the new buff has no instance yet.
        if (impactId == applier.ImpactId) impactId = 0;
        lock (Lock)
        {
            ByEntity.TryGet(buff.Value, out var current);
            if (current is not null && impactId != 0 && current.ImpactId != impactId) current = null;
            var tick = (current ?? new SourceSnap { Entity = buff }) with
            {
                Spawner = applier.Self,
                OwnerPlayer = owner.IsNone ? current?.OwnerPlayer ?? EntityId.None : owner,
                Item = item.IsNone ? current?.Item ?? ItemId.None : item,
                ImpactId = impactId,
                IsDoT = true,
                IsProc = current?.IsProc == true || parent?.IsProc == true,
                IsGem = current?.IsGem == true || parent?.IsGem == true,
                IsMod = current?.IsMod == true || parent?.IsMod == true,
            };
            ByEntity.Set(buff.Value, tick);
            if (impactId != 0) ByImpact.Set(impactId, tick);
        }
    }

    internal static void RecordSyntheticSnapshot(SourceSnap snap)
    {
        EnsureSessionCurrent();
        StoreSnapshot(snap);
    }

    internal static void RecordEquipmentForTest(EntityId player, ItemId slotItem, EntityId equipEntity,
        EntityId perkEntity = default, uint perkId = 0, ItemId gemItem = default, EntityId gemEntity = default)
    {
        EnsureSessionCurrent();
        lock (Lock)
        {
            if (!equipEntity.IsNone && !slotItem.IsNone) EquipByEntity.Set(equipEntity.Value, new EquipSnap(player, slotItem));
            if (!perkEntity.IsNone && !slotItem.IsNone) PerkByEntity.Set(perkEntity.Value, new PerkSnap(player, slotItem, perkId));
            if (!gemEntity.IsNone && !gemItem.IsNone) GemByEntity.Set(gemEntity.Value, new GemSnap(player, gemItem, slotItem));
        }
    }

    internal static EntityId TryGetCachedOwner(EntityId entity)
    {
        if (entity.IsNone) return EntityId.None;
        if (entity.IsPlayer) return entity;
        EnsureSessionCurrent();
        lock (Lock)
        {
            if (ByEntity.TryGet(entity.Value, out var s) && !s.OwnerPlayer.IsNone) return s.OwnerPlayer;
            if (EquipByEntity.TryGet(entity.Value, out var eq)) return eq.OwnerPlayer;
            if (PerkByEntity.TryGet(entity.Value, out var pk)) return pk.OwnerPlayer;
            if (GemByEntity.TryGet(entity.Value, out var gm)) return gm.OwnerPlayer;
        }
        return EntityId.None;
    }

    internal static HitCause Resolve(EntityId attacker, EntityId source, uint impactId, uint programId,
        EntityId target = default, ulong step = 0, EntityHurtEvent? hurtEvent = null)
    {
        EnsureSessionCurrent();

        SourceSnap? imp = null;
        SourceSnap? src = null;
        SourceSnap? atk = null;
        EquipSnap? eq = null;
        PerkSnap? pk = null;
        GemSnap? gm = null;

        lock (Lock)
        {
            if (impactId != 0) ByImpact.TryGet(impactId, out imp);
            if (!source.IsNone)
            {
                ByEntity.TryGet(source.Value, out src);
                if (EquipByEntity.TryGet(source.Value, out var e)) eq = e;
                if (PerkByEntity.TryGet(source.Value, out var p)) pk = p;
                if (GemByEntity.TryGet(source.Value, out var g)) gm = g;
            }
            if (!attacker.IsNone && !attacker.IsPlayer && attacker != source)
            {
                ByEntity.TryGet(attacker.Value, out atk);
                if (eq is null && EquipByEntity.TryGet(attacker.Value, out var e)) eq = e;
                if (pk is null && PerkByEntity.TryGet(attacker.Value, out var p)) pk = p;
                if (gm is null && GemByEntity.TryGet(attacker.Value, out var g)) gm = g;
            }
            if (imp is null && src is { ImpactId: > 0 } && ByImpact.TryGet(src.ImpactId, out var srcImp)) imp = srcImp;
        }

        // Fill any missing entity record from native kiln.spawn (any thread for hook records, ECS on tick).
        if (src is null && !source.IsNone && Spawn.TryGetOwnerInfo(source, out var srcRec))
        {
            src = SnapFromOwnerRecord(srcRec);
            StoreSnapshot(src);
        }
        if (atk is null && !attacker.IsNone && !attacker.IsPlayer && attacker != source &&
            Spawn.TryGetOwnerInfo(attacker, out var atkRec))
        {
            atk = SnapFromOwnerRecord(atkRec);
            StoreSnapshot(atk);
        }

        // A new hit can arrive before its own ImpactStarted. An old buff retained for a delayed tick
        // must agree with every identity the hit provides. Leave the cache intact for the actual tick.
        bool StaleBuff(SourceSnap? record) => record is { IsDoT: true } &&
            ((!source.IsNone && !record.Entity.IsNone && source != record.Entity) ||
             (impactId != 0 && record.ImpactId != 0 && impactId != record.ImpactId) ||
             (programId != 0 && record.ProgramId != 0 && programId != record.ProgramId));
        if (StaleBuff(imp)) imp = null;
        if (StaleBuff(src)) src = null;

        var originEntity = !source.IsNone ? source : (!attacker.IsNone && !attacker.IsPlayer ? attacker : EntityId.None);
        var effProg = FirstNonZero(programId, imp?.ProgramId ?? 0, src?.ProgramId ?? 0, atk?.ProgramId ?? 0);

        var gemAttrib = (hurtEvent is not null ? GemDamageTracker.TryScopeForHurtReadOnly(hurtEvent) : null)
            ?? GemDamageTracker.TryAttributeReadOnly(attacker, source, impactId, target, step);
        if (gemAttrib is not null)
        {
            var specificGemTmpl = PickSpecificTemplate(imp, src, atk);
            var gemItem = gemAttrib.Gem.Socket.Gem;
            var gemOwner = !gemAttrib.Player.IsNone
                ? gemAttrib.Player
                : ResolveOwnerPlayer(attacker, source, imp, src, atk, eq, pk, gm, originEntity);
            var gemOrigin = !gemAttrib.OriginEntity.IsNone ? gemAttrib.OriginEntity : originEntity;
            var outGemTmpl = IsGenericTemplate(specificGemTmpl) && !gemItem.IsNone ? null : specificGemTmpl;
            var gemName = !string.IsNullOrWhiteSpace(gemAttrib.DisplayName) && !gemAttrib.DisplayName.StartsWith("Gem (0x", StringComparison.Ordinal)
                ? gemAttrib.DisplayName
                : ResolveDisplayName(HitCauseKind.Gem, gemItem, 0, outGemTmpl);
            return new HitCause(gemOwner, HitCauseKind.Gem, gemItem, 0, effProg, outGemTmpl, gemName, gemOrigin);
        }

        // Walk ancestor chain for equipment/perk/gem and any same-step spawned ancestors not yet in ByEntity.
        var ancOwner = EntityId.None;
        var ancItem = ItemId.None;
        var ancSkill = 0u;
        var ancIsDoT = false;
        var ancIsProc = false;
        var ancIsGem = false;
        var ancIsMod = false;
        var ancIsSummon = false;

        var hop = src?.Spawner ?? imp?.Spawner ?? atk?.Spawner ?? EntityId.None;
        for (var depth = 0; depth < 8 && !hop.IsNone && !hop.IsPlayer; depth++)
        {
            SourceSnap? anc = null;
            lock (Lock)
            {
                if (pk is null && PerkByEntity.TryGet(hop.Value, out var p)) pk = p;
                if (gm is null && GemByEntity.TryGet(hop.Value, out var g)) gm = g;
                if (eq is null && EquipByEntity.TryGet(hop.Value, out var e)) eq = e;
                ByEntity.TryGet(hop.Value, out anc);
            }
            if (anc is null && Spawn.TryGetOwnerInfo(hop, out var ancRec))
            {
                anc = SnapFromOwnerRecord(ancRec);
                StoreSnapshot(anc);
            }
            if (anc is not null)
            {
                if (ancOwner.IsNone && anc.OwnerPlayer.IsPlayer) ancOwner = anc.OwnerPlayer;
                if (ancItem.IsNone && !anc.Item.IsNone) ancItem = anc.Item;
                if (ancSkill == 0 && anc.SkillId != 0) ancSkill = anc.SkillId;
                if (anc.IsDoT) ancIsDoT = true;
                if (anc.IsProc) ancIsProc = true;
                if (anc.IsGem) ancIsGem = true;
                if (anc.IsMod) ancIsMod = true;
                if (anc.IsSummon) ancIsSummon = true;
                if (pk is not null || gm is not null || eq is not null) break;
                hop = anc.Spawner;
            }
            else
            {
                if (pk is not null || gm is not null || eq is not null) break;
                hop = EntityId.None;
            }
        }

        var owner = ResolveOwnerPlayer(attacker, source, imp, src, atk, eq, pk, gm, originEntity);
        if (owner.IsNone && ancOwner.IsPlayer) owner = ancOwner;
        var skillId = FirstNonZero(imp?.SkillId ?? 0, src?.SkillId ?? 0, atk?.SkillId ?? 0, ancSkill);
        var item = FirstItem(
            gm?.GemItem ?? ItemId.None,
            imp?.Item ?? ItemId.None,
            src?.Item ?? ItemId.None,
            atk?.Item ?? ItemId.None,
            pk?.CarrierItem ?? ItemId.None,
            eq?.Item ?? ItemId.None);
        if (item.IsNone) item = ancItem;

        var isMod = (imp?.IsMod ?? false) || (src?.IsMod ?? false) || (atk?.IsMod ?? false) || ancIsMod ||
                    (!source.IsNone && Spawn.WasSpawnedByMod(source)) ||
                    (!attacker.IsNone && !attacker.IsPlayer && Spawn.WasSpawnedByMod(attacker));
        var isDoT = (imp?.IsDoT ?? false) || (src?.IsDoT ?? false) || (atk?.IsDoT ?? false) || ancIsDoT ||
                    LooksLikeBuffTemplate(imp?.TemplateName) || LooksLikeBuffTemplate(src?.TemplateName);
        var isProc = pk is not null || (imp?.IsProc ?? false) || (src?.IsProc ?? false) || ancIsProc || (imp?.PerkId ?? 0) != 0;
        var isGem = gm is not null || (imp?.IsGem ?? false) || (src?.IsGem ?? false) || (atk?.IsGem ?? false) || ancIsGem;
        var specificTemplate = PickSpecificTemplate(imp, src, atk);
        var isSummon = (src?.IsSummon ?? false) || (atk?.IsSummon ?? false) || (imp?.IsSummon ?? false) || ancIsSummon ||
                       LooksLikeSummonTemplate(specificTemplate) ||
                       (!attacker.IsNone && !attacker.IsPlayer && !owner.IsNone && !isDoT && !isProc && !isGem && !isMod);

        var kind = ClassifyKind(isMod, isDoT, skillId, isProc, isSummon, isGem, item, owner);
        var finalSkillId = kind == HitCauseKind.Skill ? skillId : 0u;

        // Skip generic wrapper template names when a specific parent, item, or skill exists.
        var outTemplate = specificTemplate;
        if (IsGenericTemplate(outTemplate))
        {
            if (!item.IsNone || finalSkillId != 0 || kind != HitCauseKind.Unknown) outTemplate = null;
        }

        var displayName = ResolveDisplayName(kind, item, finalSkillId, outTemplate);
        return new HitCause(owner, kind, item, finalSkillId, effProg, outTemplate, displayName, originEntity);
    }

    private static HitCauseKind ClassifyKind(bool isMod, bool isDoT, uint skillId, bool isProc, bool isSummon,
        bool isGem, ItemId item, EntityId owner)
    {
        if (isGem) return HitCauseKind.Gem;
        if (isMod) return HitCauseKind.Mod;
        if (isDoT) return HitCauseKind.DoT;
        if (skillId != 0) return HitCauseKind.Skill;
        if (isProc) return HitCauseKind.Proc;
        if (isSummon) return HitCauseKind.Summon;
        if (!item.IsNone || !owner.IsNone) return HitCauseKind.Direct;
        return HitCauseKind.Unknown;
    }

    private static EntityId ResolveOwnerPlayer(EntityId attacker, EntityId source, SourceSnap? imp, SourceSnap? src,
        SourceSnap? atk, EquipSnap? eq, PerkSnap? pk, GemSnap? gm, EntityId originEntity)
    {
        if (imp is { OwnerPlayer.IsPlayer: true }) return imp.OwnerPlayer;
        if (src is { OwnerPlayer.IsPlayer: true }) return src.OwnerPlayer;
        if (atk is { OwnerPlayer.IsPlayer: true }) return atk.OwnerPlayer;
        if (eq is { } eqv && eqv.OwnerPlayer.IsPlayer) return eqv.OwnerPlayer;
        if (pk is { } pkv && pkv.OwnerPlayer.IsPlayer) return pkv.OwnerPlayer;
        if (gm is { } gmv && gmv.OwnerPlayer.IsPlayer) return gmv.OwnerPlayer;
        if (attacker.IsPlayer) return attacker;
        if (source.IsPlayer) return source;
        if (!originEntity.IsNone)
        {
            var p = Spawn.OwnerPlayerOf(originEntity);
            if (!p.IsNone) return p;
        }
        if (!attacker.IsNone && !attacker.IsPlayer)
        {
            var p = Spawn.OwnerPlayerOf(attacker);
            if (!p.IsNone) return p;
        }
        return EntityId.None;
    }

    private static string? PickSpecificTemplate(SourceSnap? imp, SourceSnap? src, SourceSnap? atk)
    {
        // Prefer specific non-generic template from the immediate entity or its parent/totem/summon chain.
        if (!IsGenericTemplate(atk?.TemplateName) && LooksLikeSummonTemplate(atk?.TemplateName)) return atk!.TemplateName;
        if (!IsGenericTemplate(src?.TemplateName)) return src!.TemplateName;
        if (!IsGenericTemplate(imp?.TemplateName)) return imp!.TemplateName;
        if (!IsGenericTemplate(atk?.TemplateName)) return atk!.TemplateName;

        // Walk ancestors of src / imp / atk in cache or native kiln.spawn for specific parent templates
        // (e.g., Totem shot Generic_Empty -> Player_Ally_Totem_Projectile_Fire).
        foreach (var start in new[] { src?.Spawner ?? EntityId.None, imp?.Spawner ?? EntityId.None, atk?.Spawner ?? EntityId.None })
        {
            var cur = start;
            for (var depth = 0; depth < 8 && !cur.IsNone && !cur.IsPlayer; depth++)
            {
                SourceSnap? anc = null;
                lock (Lock) ByEntity.TryGet(cur.Value, out anc);
                if (anc is null && Spawn.TryGetOwnerInfo(cur, out var rec))
                {
                    anc = SnapFromOwnerRecord(rec);
                    StoreSnapshot(anc);
                }
                if (anc is null) break;
                if (!IsGenericTemplate(anc.TemplateName)) return anc.TemplateName;
                cur = anc.Spawner;
            }
        }
        return imp?.TemplateName ?? src?.TemplateName ?? atk?.TemplateName;
    }

    private static string ResolveDisplayName(HitCauseKind kind, ItemId item, uint skillId, string? templateName)
    {
        if (!item.IsNone)
        {
            var itemName = TestItemDisplayNameResolver?.Invoke(item) ?? ResolveLiveItemName(item);
            if (!string.IsNullOrWhiteSpace(itemName)) return itemName;
        }
        if (kind == HitCauseKind.Skill && skillId != 0)
        {
            var skillName = TestSkillDisplayNameResolver?.Invoke(skillId) ?? DisplayNames.SkillNode(skillId).Name;
            if (!string.IsNullOrWhiteSpace(skillName)) return skillName;
        }
        if (!string.IsNullOrWhiteSpace(templateName) && !IsGenericTemplate(templateName))
        {
            var readable = DisplayNames.FromDebugName(templateName);
            if (!string.IsNullOrWhiteSpace(readable)) return readable;
        }
        return kind switch
        {
            HitCauseKind.Direct => "Weapon",
            HitCauseKind.Summon => "Summon",
            HitCauseKind.DoT => "Damage Over Time",
            HitCauseKind.Proc => "Proc",
            HitCauseKind.Skill => "Skill",
            HitCauseKind.Gem => "Gem",
            HitCauseKind.Mod => "Mod",
            _ => "Unknown",
        };
    }

    private static void CacheItemNameOnTick(ItemId item)
    {
        if (item.IsNone || !IsTickThread()) return;
        lock (Lock)
            if (ItemNamesCache.TryGet(item.Value, out _)) return;
        if (!Items.Available) return;
        if (Items.Get(item) is { DisplayName.Length: > 0 } info)
        {
            lock (Lock) ItemNamesCache.Set(item.Value, info.DisplayName);
        }
    }

    private static string? ResolveLiveItemName(ItemId item)
    {
        lock (Lock)
            if (ItemNamesCache.TryGet(item.Value, out var cached)) return cached;
        if (IsTickThread() && Items.Available && Items.Get(item) is { DisplayName.Length: > 0 } info)
        {
            lock (Lock) ItemNamesCache.Set(item.Value, info.DisplayName);
            return info.DisplayName;
        }
#pragma warning disable KILNX033 // fallback to thread-safe catalog / DisplayNames when off-tick or item registry not loaded
        if (GameItemCatalog.Get(item) is { DisplayName.Length: > 0 } cat) return cat.DisplayName;
#pragma warning restore KILNX033
        var fallback = DisplayNames.Item(item.Value, null).Name;
        return string.IsNullOrWhiteSpace(fallback) ? null : fallback;
    }

    private static SourceSnap ReadImpactEcsInto(EntityId self, SourceSnap snap)
    {
        var item = snap.Item;
        var isAmmo = snap.IsAmmo;
        var perkId = snap.PerkId;
        var isProc = snap.IsProc;
        var skillId = snap.SkillId;
        var spawner = snap.Spawner;
        var ownerPlayer = snap.OwnerPlayer;

        if (World.ReadBytes(self, "ImpactItemConfig") is { Length: >= 44 } ic)
        {
            var used = BinaryPrimitives.ReadUInt32LittleEndian(ic.AsSpan(8));
            var ammo = BinaryPrimitives.ReadUInt32LittleEndian(ic.AsSpan(28));
            var perk = BinaryPrimitives.ReadUInt32LittleEndian(ic.AsSpan(40));
            if (ammo != 0) { item = new ItemId(ammo); isAmmo = true; }
            else if (used != 0) { item = new ItemId(used); }
            if (perk != 0) { perkId = perk; isProc = true; }
        }
        if (World.ReadBytes(self, "SkillIdComponent") is { Length: >= 4 } sk)
        {
            var id = BinaryPrimitives.ReadUInt32LittleEndian(sk);
            if (id != 0) skillId = id;
        }
        if (World.ReadBytes(self, "ImpactHierarchy") is { Length: >= 16 } ih)
        {
            var parent = new EntityId(BinaryPrimitives.ReadUInt32LittleEndian(ih));
            var root = new EntityId(BinaryPrimitives.ReadUInt32LittleEndian(ih.AsSpan(4)));
            if (spawner.IsNone && !parent.IsNone) spawner = parent;
            if (ownerPlayer.IsNone && root.IsPlayer) ownerPlayer = root;
        }
        if (spawner.IsNone && World.ReadBytes(self, "DespawnLink") is { Length: >= 4 } dl)
        {
            var p = new EntityId(BinaryPrimitives.ReadUInt32LittleEndian(dl));
            if (!p.IsNone) spawner = p;
        }
        if (ownerPlayer.IsNone && World.ReadBytes(self, "OwnerRelationship") is { Length: >= 4 } orRel)
        {
            var o = new EntityId(BinaryPrimitives.ReadUInt32LittleEndian(orRel));
            if (o.IsPlayer) ownerPlayer = o;
            else if (spawner.IsNone && !o.IsNone) spawner = o;
        }
        if (World.ReadBytes(self, "WeaponReference") is { Length: >= 8 } wr)
        {
            var wEnt = new EntityId(BinaryPrimitives.ReadUInt32LittleEndian(wr));
            var wOwn = new EntityId(BinaryPrimitives.ReadUInt32LittleEndian(wr.AsSpan(4)));
            if (ownerPlayer.IsNone && wOwn.IsPlayer) ownerPlayer = wOwn;
            if (spawner.IsNone && !wEnt.IsNone) spawner = wEnt;
        }
        return snap with
        {
            Item = item,
            IsAmmo = isAmmo,
            PerkId = perkId,
            IsProc = isProc,
            SkillId = skillId,
            Spawner = spawner,
            OwnerPlayer = ownerPlayer,
        };
    }

    private static void RefreshEquipmentSnapshots()
    {
        if (!World.Available || !GameTypes.Available) return;
        try
        {
            var layout = EquipmentLayout.Live();
            if (layout is null) return;
            var perkInfo = FindPerkArrayLayout();
            var players = World.Find("SlotSelection");
            if (players.Count == 0) return;

            var equipMap = new Dictionary<uint, EquipSnap>();
            var perkMap = new Dictionary<uint, PerkSnap>();
            var gemMap = new Dictionary<uint, GemSnap>();

            foreach (var player in players)
            {
                if (!player.IsPlayer) continue;
                var bytes = World.ReadBytes(player, "Equipment");
                if (bytes is null) continue;
                foreach (var row in layout.Parse(bytes))
                {
                    if (!row.CarrierItem.IsNone)
                    {
                        var slotStart = layout.ImpactsOffset + row.Slot * layout.Stride;
                        if (perkInfo.EntityOffset >= 0 && slotStart + perkInfo.EntityOffset + 4 <= bytes.Length)
                        {
                            var equipEnt = new EntityId(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(slotStart + perkInfo.EntityOffset)));
                            if (!equipEnt.IsNone) equipMap[equipEnt.Value] = new EquipSnap(player, row.CarrierItem);
                        }
                        if (perkInfo.PerksOffset >= 0 && perkInfo.PerkIdsOffset >= 0)
                        {
                            for (var p = 0; p < 5; p++)
                            {
                                var eo = slotStart + perkInfo.PerksOffset + p * 4;
                                var io = slotStart + perkInfo.PerkIdsOffset + p * 4;
                                if (eo + 4 > bytes.Length || io + 4 > bytes.Length) break;
                                var pe = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(eo));
                                var pi = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(io));
                                if (pe != 0) perkMap[pe] = new PerkSnap(player, row.CarrierItem, pi);
                            }
                        }
                    }
                }
                if (Items.Available)
                {
                    try
                    {
                        foreach (var g in GemReads.Equipped(GemReads.World, player))
                        {
                            if (!g.Impact.IsNone && !g.Socket.Gem.IsNone)
                            {
                                var carrierItem = equipMap.TryGetValue(g.Impact.Value, out var ce) ? ce.Item : ItemId.None;
                                gemMap[g.Impact.Value] = new GemSnap(player, g.Socket.Gem, carrierItem);
                            }
                        }
                    }
                    catch (KilnUnavailableException)
                    {
                        // Item instances not readable yet; equipment slot items remain valid.
                    }
                }
            }

            lock (Lock)
            {
                foreach (var kv in equipMap) EquipByEntity.Set(kv.Key, kv.Value);
                foreach (var kv in perkMap) PerkByEntity.Set(kv.Key, kv.Value);
                foreach (var kv in gemMap) GemByEntity.Set(kv.Key, kv.Value);
            }
            if (Items.Available)
            {
                foreach (var kv in equipMap) CacheItemNameOnTick(kv.Value.Item);
                foreach (var kv in gemMap) CacheItemNameOnTick(kv.Value.GemItem);
            }
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            // ECS / reflection unavailable this tick.
        }
    }

    private readonly record struct ItemImpactFieldOffsets(int EntityOffset, int PerksOffset, int PerkIdsOffset);

    private static ItemImpactFieldOffsets FindPerkArrayLayout()
    {
        var el = GameTypes.Find("ItemImpact");
        if (el is null) return new ItemImpactFieldOffsets(-1, -1, -1);
        var ent = el.Field("entityId")?.Offset ?? -1;
        var pe = el.Field("perkEntities")?.Offset ?? -1;
        var pi = el.Field("perkIds")?.Offset ?? -1;
        return new ItemImpactFieldOffsets(ent, pe, pi);
    }

    private static SourceSnap? ResolveSourceSnap(EntityId primary, uint impactId)
    {
        lock (Lock)
        {
            if (impactId != 0 && ByImpact.TryGet(impactId, out var im) &&
                (primary.IsNone || im.Entity.IsNone || primary == im.Entity)) return im;
            if (!primary.IsNone && ByEntity.TryGet(primary.Value, out var pr)) return pr;
        }
        if (!primary.IsNone && Spawn.TryGetOwnerInfo(primary, out var rec))
        {
            var s = SnapFromOwnerRecord(rec);
            StoreSnapshot(s);
            return s;
        }
        return null;
    }

    private static SourceSnap EnrichFromAncestorsAndEquipment(SourceSnap snap)
    {
        var owner = snap.OwnerPlayer;
        var item = snap.Item;
        var skill = snap.SkillId;
        var perkId = snap.PerkId;
        var isDoT = snap.IsDoT;
        var isGem = snap.IsGem;
        var isProc = snap.IsProc;
        var isMod = snap.IsMod;
        var tmpl = snap.TemplateName;

        var cur = snap.Spawner;
        for (var depth = 0; depth < 8 && !cur.IsNone && !cur.IsPlayer; depth++)
        {
            SourceSnap? anc = null;
            lock (Lock)
            {
                if (PerkByEntity.TryGet(cur.Value, out var pk))
                {
                    isProc = true;
                    if (perkId == 0) perkId = pk.PerkId;
                    if (item.IsNone) item = pk.CarrierItem;
                    if (owner.IsNone) owner = pk.OwnerPlayer;
                }
                if (GemByEntity.TryGet(cur.Value, out var gm))
                {
                    isGem = true;
                    if (item.IsNone) item = gm.GemItem;
                    if (owner.IsNone) owner = gm.OwnerPlayer;
                }
                if (EquipByEntity.TryGet(cur.Value, out var eq))
                {
                    if (item.IsNone) item = eq.Item;
                    if (owner.IsNone) owner = eq.OwnerPlayer;
                }
                ByEntity.TryGet(cur.Value, out anc);
            }
            if (anc is null && Spawn.TryGetOwnerInfo(cur, out var ancRec))
            {
                anc = SnapFromOwnerRecord(ancRec);
                StoreSnapshot(anc);
            }
            if (anc is null) break;
            if (owner.IsNone) owner = anc.OwnerPlayer;
            if (item.IsNone) item = anc.Item;
            if (skill == 0) skill = anc.SkillId;
            if (anc.IsDoT) isDoT = true;
            if (anc.IsGem) isGem = true;
            if (anc.IsProc) isProc = true;
            if (anc.IsMod) isMod = true;
            if (IsGenericTemplate(tmpl) && !IsGenericTemplate(anc.TemplateName)) tmpl = anc.TemplateName;
            cur = anc.Spawner;
        }
        return ClassifyFromSpawn(snap with
        {
            OwnerPlayer = owner,
            Item = item,
            SkillId = skill,
            PerkId = perkId,
            IsDoT = isDoT,
            IsGem = isGem,
            IsProc = isProc,
            IsMod = isMod,
            TemplateName = tmpl,
        });
    }

    private static SourceSnap SnapFromOwnerRecord(SpawnOwnerRecord rec)
    {
        return ClassifyFromSpawn(new SourceSnap
        {
            Entity = rec.Entity,
            Spawner = rec.Spawner,
            OwnerPlayer = rec.OwnerPlayer,
            Item = rec.Item,
            SkillId = rec.SkillId,
            ImpactId = rec.ImpactId,
            ProgramId = rec.ProgramId,
            TemplateName = rec.TemplateName,
            IsAmmo = (rec.Flags & Spawn.OwnerFlagAmmoItem) != 0,
            IsMod = Spawn.WasSpawnedByMod(rec.Entity),
        });
    }

    private static SourceSnap ClassifyFromSpawn(SourceSnap snap)
    {
        var isDoT = snap.IsDoT || LooksLikeBuffTemplate(snap.TemplateName);
        var isSummon = snap.IsSummon || LooksLikeSummonTemplate(snap.TemplateName);
        return (isDoT == snap.IsDoT && isSummon == snap.IsSummon)
            ? snap
            : snap with { IsDoT = isDoT, IsSummon = isSummon };
    }

    private static void StoreSnapshot(SourceSnap snap)
    {
        lock (Lock)
        {
            if (!snap.Entity.IsNone)
            {
                // Spawn and ImpactStarted may be delivered after the slot lookup. Merge only the same
                // entity's buff instance. An entity or impact id alone can be reused by the game.
                if (ByEntity.TryGet(snap.Entity.Value, out var previous) && previous.IsDoT &&
                    (previous.ImpactId == 0 ? snap.IsDoT : previous.ImpactId == snap.ImpactId) &&
                    (previous.ProgramId == 0 || snap.ProgramId == 0 || previous.ProgramId == snap.ProgramId))
                {
                    snap = snap with
                    {
                        IsDoT = true,
                        OwnerPlayer = snap.OwnerPlayer.IsNone ? previous.OwnerPlayer : snap.OwnerPlayer,
                        Item = snap.Item.IsNone ? previous.Item : snap.Item,
                        IsProc = previous.IsProc || snap.IsProc,
                        IsGem = previous.IsGem || snap.IsGem,
                        IsMod = previous.IsMod || snap.IsMod,
                    };
                }
                ByEntity.Set(snap.Entity.Value, snap);
            }
            if (snap.ImpactId != 0) ByImpact.Set(snap.ImpactId, snap);
        }
    }

    internal static bool IsGenericTemplate(string? name) =>
        string.IsNullOrWhiteSpace(name) ||
        name.Equals("Generic_Empty", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Generic_", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Base_Impact", StringComparison.OrdinalIgnoreCase);

    internal static bool LooksLikeSummonTemplate(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        return name.Contains("Totem", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Player_Ally", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Summon", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("_Skull", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("_Wisp", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool LooksLikeBuffTemplate(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        return name.StartsWith("Buff_", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("_Buff_", StringComparison.OrdinalIgnoreCase);
    }

    private static uint FirstNonZero(uint a, uint b, uint c, uint d) => a != 0 ? a : b != 0 ? b : c != 0 ? c : d;

    private static ItemId FirstItem(ItemId a, ItemId b, ItemId c, ItemId d, ItemId e, ItemId f) =>
        !a.IsNone ? a : !b.IsNone ? b : !c.IsNone ? c : !d.IsNone ? d : !e.IsNone ? e : f;

    private sealed class BoundedMap<TKey, TValue>(int capacity) where TKey : notnull
    {
        private readonly Dictionary<TKey, TValue> _map = new();
        private readonly Queue<TKey> _order = new();

        public int Count => _map.Count;
        public bool TryGet(TKey key, out TValue value) => _map.TryGetValue(key, out value!);

        public void Set(TKey key, TValue value)
        {
            if (!_map.ContainsKey(key))
            {
                while (_map.Count >= capacity && _order.Count > 0)
                {
                    var old = _order.Dequeue();
                    _map.Remove(old);
                }
                _order.Enqueue(key);
            }
            _map[key] = value;
        }

        public void Clear()
        {
            _map.Clear();
            _order.Clear();
        }
    }
}
