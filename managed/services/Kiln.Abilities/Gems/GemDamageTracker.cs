// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;

namespace Kiln;

/// <summary>
/// Server-side (and local lookup) provenance tracker for gem-attributed damage across direct impacts, lingering DoTs,
/// weapon swaps, spawned hazards, summoned creatures, and C# trigger gems (<see cref="Gems.Register"/>).
/// Inactive (zero per-tick/native overhead) until subscribed to <see cref="GemDamageEvent"/>, queried via
/// <see cref="Gems.Attribute"/> / <see cref="Gems.AttributeEntity"/> / <see cref="Gems.AttributeHit"/>,
/// a trigger gem is registered, or a remote client requests <c>kiln:gemdmg</c>.
/// </summary>
internal static class GemDamageTracker
{
    internal const int MaxRememberedImpacts = 4096;
    internal const int MaxTrackedSpawns = 2048;
    internal const int MaxTrackedBuffs = 4096;
    internal const int MaxDamagePartEntries = 1024;
    internal const int MaxPendingKilnHits = 512;
    internal const int MaxClientImpacts = 512;
    internal const long ClientImpactTtlMs = 60_000;
    internal const ulong GraceTicksAfterEnd = 3;
    private const int ParentHops = 3;
    private const ulong BuffResolveWindowTicks = 6;
    private const ulong PendingKilnHitMaxAgeSteps = 32;

    internal sealed class ScopeHandle : IDisposable
    {
        private readonly ScopeHandle? _previous;
        private readonly bool _lexicalBoundary;
        internal readonly GemAttribution Attribution;
        internal bool Disposed;

        internal ScopeHandle(ScopeHandle? previous, GemAttribution attribution, bool lexicalBoundary = false)
        {
            _previous = previous;
            _lexicalBoundary = lexicalBoundary;
            Attribution = attribution;
        }

        public void Dispose()
        {
            if (Disposed) return;
            Disposed = true;
            var cur = CurrentScope.Value;
            if (ReferenceEquals(cur, this))
            {
                CurrentScope.Value = Unwind(_previous);
                return;
            }
            if (_lexicalBoundary)
            {
                for (var node = cur; node is not null; node = node._previous)
                {
                    if (!ReferenceEquals(node, this)) continue;
                    for (var mark = cur; mark is not null && !ReferenceEquals(mark, this); mark = mark._previous)
                        mark.Disposed = true;
                    CurrentScope.Value = Unwind(_previous);
                    return;
                }
            }
        }

        private static ScopeHandle? Unwind(ScopeHandle? node)
        {
            while (node is { Disposed: true }) node = node._previous;
            return node;
        }
    }

    private sealed record RememberedImpact(
        GemAttribution Attribution,
        uint ImpactId,
        ulong ExpiresAtStep,
        ulong Seq);

    private sealed record TrackedSpawn(
        EquippedGem Gem,
        EntityId SpawnEntity,
        GemDamageKind BaseKind,
        string DisplayName,
        ulong ExpiresAtStep,
        ulong Seq);

    private sealed record TrackedBuff(
        GemAttribution Attribution,
        EntityId Target,
        ulong ExpiresAtStep,
        ulong Seq);

    private sealed record DamagePartsEntry(
        DamageVector Parts,
        bool Lethal,
        ulong Step,
        ulong Seq);

    private sealed record PendingKilnHit(
        ulong HitId,
        EntityId Target,
        EntityId Attacker,
        EntityId RequestedSource,
        int Amount,
        GemAttribution Attribution,
        ulong CreatedStep,
        ulong Seq);

    private sealed record PendingBuffResolve(
        EntityId Target,
        uint BuffId,
        GemAttribution Attribution,
        ulong CreatedStep);

    private sealed record ClientImpactEntry(
        GemAttribution Attribution,
        long ExpiresAtMs,
        ulong Seq);

    private static readonly object Gate = new();
    private static readonly object TickLock = new();
    private static readonly AsyncLocal<ScopeHandle?> CurrentScope = new();

    private static readonly ConcurrentDictionary<uint, string> DisplayNameCache = new();

    // Per-world tracked provenance tables (guarded by Gate).
    private static readonly Dictionary<uint, RememberedImpact> ImpactsByEntity = new();
    private static readonly Dictionary<uint, RememberedImpact> ImpactsById = new();
    private static readonly Dictionary<uint, uint> ParentByImpact = new();
    private static readonly Dictionary<uint, uint> ImpactIdByEntity = new();
    private static readonly Dictionary<uint, TrackedSpawn> SpawnsByEntity = new();
    private static readonly Dictionary<uint, TrackedBuff> BuffsByEntity = new();
    private static readonly Dictionary<(uint Target, uint BuffId), TrackedBuff> BuffsByTargetAndId = new();
    private static readonly Dictionary<(uint ImpactId, uint Target), DamagePartsEntry> HurtParts = new();
    private static readonly Dictionary<(uint ImpactId, uint Target), DamagePartsEntry> CalcParts = new();
    private static readonly Dictionary<(uint ImpactId, uint Target), (GemAttribution Attribution, ulong CombatStep, ulong CreatedTick, ulong Seq)> KilnDamagedByKey = new();
    private static readonly List<PendingKilnHit> PendingKilnHits = new();
    private static readonly List<PendingBuffResolve> PendingBuffResolves = new();
    private static readonly Dictionary<uint, ClientImpactEntry> ClientImpacts = new();
    private static readonly Dictionary<uint, ClientImpactEntry> LocalHostRecentImpacts = new();

    private static int _active;
    private static int _hooksWired;
    private static int _subsHooked;
    private static int _worldHooked;
    private static int _tickGeneration = -1;
    private static int _primed;
    private static int _combatHooksNeedSync;
    private static int _lastGeneration = -1;
    private static ulong _lastServiceStep;
    private static ulong _lastCombatStep;
    private static ulong _lastAbilityStep;
    private static ulong _trackerTick;
    private static ulong _seq;
    private static int _localClientWanted;
    private static int _hasPendingKilnHitsFlag;
    private const ulong MenuStepSentinel = 1UL << 39;

    // Test / native-seam hooks (default to real engine queries with defensive unavailability guards).
    internal static Func<EntityId, uint, EntityId> ResolveBuffEntityHook = static (target, buffId) =>
    {
        try { return PlayerStates.BuffEntityOf(target, buffId); }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or NotSupportedException) { return EntityId.None; }
    };

    internal static Func<EntityId, uint> ResolveImpactOfHook = static entity =>
    {
        try { return Abilities.ImpactOf(entity)?.ImpactId ?? 0; }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or NotSupportedException) { return 0; }
    };

    internal static Func<EntityId, bool> HasBuffComponentHook = static entity =>
    {
        try { return World.Has(entity, "BuffNetworkData"); }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or NotSupportedException) { return false; }
    };

    internal static Func<long> ClientClockMs = static () => Environment.TickCount64;

    private static IDisposable? _serviceTick;

    internal static bool Active => Volatile.Read(ref _active) != 0;
    internal static bool NeedImpactEvents => Volatile.Read(ref _active) != 0 && !GemDamageRelay.IsJoinedClient();
    internal static bool HasActiveScope => CurrentScope.Value is { Disposed: false } && Game.IsTickThread;
    internal static bool LocalClientAttributionWanted => Volatile.Read(ref _localClientWanted) != 0 || Events.HasSubscribers<GemDamageEvent>();

    // what EnableLocalClientAttribution set (Gems.ClientDamageAttributionEnabled), without the event's subscribers
    internal static bool LocalClientAttributionSwitch => Volatile.Read(ref _localClientWanted) != 0;

    internal static void EnsureSubscriptionHook()
    {
        if (Interlocked.Exchange(ref _subsHooked, 1) != 0) return;
        Events.SubscriptionTypeAdded += static t =>
        {
            if (t == typeof(GemDamageEvent))
            {
                EnsureActivated();
                GemDamageRelay.OnLocalSubscriberChanged();
            }
        };
        if (Events.HasSubscribers<GemDamageEvent>())
        {
            EnsureActivated();
            GemDamageRelay.OnLocalSubscriberChanged();
        }
    }

    internal static void EnsureActivated()
    {
        EnsureSubscriptionHook();
        Interlocked.Exchange(ref _active, 1);
        WireHooks();
        HookWorld();
        EnsureTickPump();
        if (Game.IsTickThread)
            SyncCombatInterest();
        else
            Volatile.Write(ref _combatHooksNeedSync, 1);
    }

    internal static void NotifyTriggerGemRegistered() => EnsureActivated();

    internal static void EnableLocalClientAttribution()
    {
        Volatile.Write(ref _localClientWanted, 1);
        EnsureActivated();
        GemDamageRelay.OnLocalSubscriberChanged();
    }

    internal static void SyncCombatTracking()
    {
        if (!Active) return;
        if (Game.IsTickThread) SyncCombatInterest();
        else Volatile.Write(ref _combatHooksNeedSync, 1);
    }

    private static void WireHooks()
    {
        if (Interlocked.Exchange(ref _hooksWired, 1) != 0) return;
        Combat.GemHurtObserver = OnHurt;
        Combat.GemHasPendingKilnHits = static () => Volatile.Read(ref _hasPendingKilnHitsFlag) != 0;
        Combat.GemBatchPreDispatch = OnCombatBatchPreDispatch;
        Combat.GemDamagedObserver = OnDamaged;
        Combat.GemDiedObserver = OnEntityDied;
        Combat.GemKilnHitObserver = OnKilnHitSubmitted;
        DamageDispatch.GemDamageCalcObserver = OnDamageCalculated;
        HitCauseTracker.TryWireCombatResolver();
    }

    private static void HookWorld()
    {
        if (Interlocked.Exchange(ref _worldHooked, 1) != 0) return;
        var outer = ModContext.CurrentMod;
        using var noModFlow = ModAttribution.WithoutModFlow();
        ModContext.CurrentMod = null;
        try
        {
            Events.On<ServerStoppingEvent>(static _ => ClearPerWorldState());
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            Interlocked.Exchange(ref _worldHooked, 0);
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    private static void EnsureTickPump()
    {
        var gen = ServiceTick.Generation;
        if (_serviceTick is not null && Volatile.Read(ref _tickGeneration) == gen) return;
        lock (TickLock)
        {
            gen = ServiceTick.Generation;
            if (_serviceTick is not null && _tickGeneration == gen) return;
            var outer = ModContext.CurrentMod;
            using var noModFlow = ModAttribution.WithoutModFlow();
            ModContext.CurrentMod = null;
            try
            {
                _serviceTick = ServiceTick.Add("kiln gem damage attribution", static (in TickInfo t) => OnTick(t.Step));
                _tickGeneration = gen;
            }
            catch
            {
                _tickGeneration = -1;
            }
            finally
            {
                ModContext.CurrentMod = outer;
            }
        }
    }

    private static void SyncCombatInterest()
    {
        Volatile.Write(ref _combatHooksNeedSync, 0);
        if (GemDamageRelay.IsJoinedClient())
        {
            Combat.SetGemDamageTracking(false, false);
            return;
        }
        var wantDamaged = Events.HasSubscribers<GemDamageEvent>() || GemDamageRelay.HasRemoteSubscribers;
        Combat.SetGemDamageTracking(wantDamaged, Active);
        if (Active)
        {
            AbilitiesDispatch.Ensure();
            if (Interlocked.Exchange(ref _primed, 1) == 0) PrimeCurrentPlayers();
        }
    }

    private static void PrimeCurrentPlayers()
    {
        if (GemDamageRelay.IsJoinedClient()) return;
        try
        {
            if (GemReads.World is LiveGemWorld)
            {
                if (!Players.Available || !Capabilities.Is(GemsCaps.Read)) return;
                foreach (var p in Players.All)
                    if (!p.Entity.IsNone) GemReads.Equipped(GemReads.World, p.Entity);
            }
            else
            {
                foreach (var entity in GemReads.World.Players())
                    if (!entity.IsNone) GemReads.Equipped(GemReads.World, entity);
            }
        }
        catch
        {
            // headless / uninitialized player or item service
        }
    }

    internal static void CacheDisplayName(ItemId gemId, string? name)
    {
        if (gemId.IsNone || string.IsNullOrWhiteSpace(name)) return;
        DisplayNameCache[gemId.Value] = name;
    }

    internal static string CachedDisplayName(ItemId gemId)
    {
        if (gemId.IsNone) return "Gem";
        if (DisplayNameCache.TryGetValue(gemId.Value, out var name) && !string.IsNullOrEmpty(name)) return name;
        if (Game.IsTickThread)
        {
            var resolved = TryResolveDisplayNameOnTick(gemId);
            if (!string.IsNullOrEmpty(resolved)) return resolved;
        }
        return $"Gem (0x{gemId.Value:x8})";
    }

    private static string? TryResolveDisplayNameOnTick(ItemId gemId)
    {
        if (gemId.IsNone) return null;
        if (DisplayNameCache.TryGetValue(gemId.Value, out var cached)) return cached;
        if (!Game.IsTickThread) return null;
        try
        {
            if (GemReads.Get(GemReads.World, gemId) is { } info)
            {
                var pick = !string.IsNullOrEmpty(info.DisplayName) ? info.DisplayName : info.Name;
                if (!string.IsNullOrEmpty(pick))
                {
                    DisplayNameCache[gemId.Value] = pick;
                    return pick;
                }
            }
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or NotSupportedException)
        {
            // ignore when catalog unavailable
        }
        return null;
    }

    private static GemAttribution MakeAttribution(EquippedGem gem, GemDamageKind kind, EntityId originEntity, string? explicitName = null)
    {
        string? resolved = !string.IsNullOrWhiteSpace(explicitName) ? explicitName : TryResolveDisplayNameOnTick(gem.Socket.Gem);
        if (!gem.Socket.Gem.IsNone && !string.IsNullOrWhiteSpace(resolved))
            DisplayNameCache[gem.Socket.Gem.Value] = resolved;
        return new GemAttribution(gem.Player, gem, kind, originEntity, resolved ?? CachedDisplayName(gem.Socket.Gem));
    }

    // ---- Scope management for C# trigger gems (Gap 4) ----

    internal static ScopeHandle EnterTriggerScope(EquippedGem gem, string? displayName = null, bool lexicalBoundary = true)
    {
        EnsureActivated();
        var attrib = MakeAttribution(gem, GemDamageKind.ModHandler, gem.Impact, displayName);
        var scope = new ScopeHandle(CurrentScope.Value, attrib, lexicalBoundary);
        CurrentScope.Value = scope;
        RememberEquippedSingle(gem, Volatile.Read(ref _trackerTick));
        return scope;
    }

    internal static ScopeHandle BeginAttributionScope(GemTriggerContext context) =>
        EnterScopeFromContext(context, lexicalBoundary: false);

    private static ScopeHandle EnterScopeFromContext(GemTriggerContext context, bool lexicalBoundary)
    {
        ArgumentNullException.ThrowIfNull(context);
        Services.RequireTickThread(lexicalBoundary ? "Gems.WithAttribution" : "Gems.BeginAttribution");
        var gem = new EquippedGem(
            context.Player,
            context.Slot,
            new SocketedGem(context.Carrier, context.Gem, context.Level),
            context.Impact);
        var name = context.Definition is { } def
            ? (!string.IsNullOrWhiteSpace(def.DisplayName) ? def.DisplayName : !string.IsNullOrWhiteSpace(def.Name) ? def.Name : def.Id)
            : null;
        return EnterTriggerScope(gem, name, lexicalBoundary);
    }

    internal static void WithAttributionScope(GemTriggerContext context, Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        using var scope = EnterScopeFromContext(context, lexicalBoundary: true);
        action();
    }

    internal static GemAttribution? TryScopeForHurt(EntityHurtEvent ev)
    {
        var s = CurrentScope.Value;
        if (s is not { Disposed: false } || !Game.IsTickThread) return null;
        var a = s.Attribution;
        if (ev.Origin == CombatOrigin.Kiln || ev.Attacker.IsNone || ev.Attacker == a.Player) return a;
        return null;
    }

    // ---- Recording events from GemReads / GemWatch / Abilities / Combat ----

    internal static void RememberEquipped(IReadOnlyList<EquippedGem> gems)
    {
        if (!Active || gems.Count == 0) return;
        var tick = Volatile.Read(ref _trackerTick);
        foreach (var g in gems) RememberEquippedSingle(g, tick);
    }

    internal static void RememberImpactMatch(ImpactRef impact, EquippedGem gem)
    {
        if (!Active) return;
        var attrib = MakeAttribution(gem, GemDamageKind.Direct, gem.Impact);
        var tick = Volatile.Read(ref _trackerTick);
        lock (Gate)
        {
            RememberEquippedLocked(gem, tick, attrib);
            if (!impact.Self.IsNone)
            {
                var seq = ++_seq;
                var kind = ClassifyExistingOrDirectLocked(impact.Self, out var resolvedOrigin);
                var entry = new RememberedImpact(
                    kind == GemDamageKind.Direct ? attrib : new GemAttribution(gem.Player, gem, kind, resolvedOrigin, attrib.DisplayName),
                    impact.ImpactId,
                    ulong.MaxValue,
                    seq);
                ImpactsByEntity[impact.Self.Value] = entry;
                if (impact.ImpactId != 0) ImpactsById[impact.ImpactId] = entry;
            }
        }
    }

    private static void RememberEquippedSingle(EquippedGem gem, ulong step)
    {
        if (gem.Impact.IsNone) return;
        var attrib = MakeAttribution(gem, GemDamageKind.Direct, gem.Impact);
        var impactId = Game.IsTickThread ? ResolveImpactOfHook(gem.Impact) : 0;
        lock (Gate)
        {
            RememberEquippedLocked(gem, step, attrib, impactId);
        }
    }

    private static void RememberEquippedLocked(EquippedGem gem, ulong step, GemAttribution attrib, uint knownImpactId = 0)
    {
        if (gem.Impact.IsNone) return;
        if (knownImpactId == 0 && ImpactIdByEntity.TryGetValue(gem.Impact.Value, out var seenId))
            knownImpactId = seenId;
        var seq = ++_seq;
        var entry = new RememberedImpact(attrib, knownImpactId, ulong.MaxValue, seq);
        ImpactsByEntity[gem.Impact.Value] = entry;
        if (knownImpactId != 0)
        {
            ImpactIdByEntity[gem.Impact.Value] = knownImpactId;
            ImpactsById[knownImpactId] = entry;
        }
        TrimOldestImpactsLocked();
    }

    private static GemDamageKind ClassifyExistingOrDirectLocked(EntityId entity, out EntityId origin)
    {
        if (BuffsByEntity.TryGetValue(entity.Value, out var buff))
        {
            origin = buff.Attribution.OriginEntity.IsNone ? entity : buff.Attribution.OriginEntity;
            return buff.Attribution.Kind;
        }
        if (SpawnsByEntity.TryGetValue(entity.Value, out var spawn))
        {
            origin = spawn.SpawnEntity;
            return GemDamageKind.Spawned;
        }
        if (ImpactsByEntity.TryGetValue(entity.Value, out var prev))
        {
            origin = prev.Attribution.OriginEntity.IsNone ? entity : prev.Attribution.OriginEntity;
            return prev.Attribution.Kind;
        }
        origin = entity;
        return GemDamageKind.Direct;
    }

    internal static void RecordModAppliedBuff(EntityId target, Guid buffGuid, EntityId applierImpact)
    {
        if (CurrentScope.Value is not { Disposed: false } scope) return;
        var attrib = scope.Attribution;
        var buffId = AbilitiesNative.Fnv(buffGuid.ToByteArray());
        var tick = Volatile.Read(ref _trackerTick);
        var impactId = !applierImpact.IsNone && Game.IsTickThread ? ResolveImpactOfHook(applierImpact) : 0;
        var resolvedBuff = Game.IsTickThread ? ResolveBuffEntityHook(target, buffId) : EntityId.None;
        var resolvedBuffImpact = !resolvedBuff.IsNone && Game.IsTickThread ? ResolveImpactOfHook(resolvedBuff) : 0;

        lock (Gate)
        {
            var seq = ++_seq;
            if (!applierImpact.IsNone)
            {
                var entry = new RememberedImpact(
                    new GemAttribution(attrib.Player, attrib.Gem, GemDamageKind.ModHandler, applierImpact, attrib.DisplayName),
                    impactId,
                    ulong.MaxValue,
                    seq);
                ImpactsByEntity[applierImpact.Value] = entry;
                if (impactId != 0)
                {
                    ImpactIdByEntity[applierImpact.Value] = impactId;
                    ImpactsById[impactId] = entry;
                }
            }
            if (!target.IsNone && buffId != 0)
            {
                var buffAttrib = new GemAttribution(
                    attrib.Player,
                    attrib.Gem,
                    GemDamageKind.ModHandler,
                    resolvedBuff.IsNone ? applierImpact : resolvedBuff,
                    attrib.DisplayName);
                BuffsByTargetAndId[(target.Value, buffId)] = new TrackedBuff(buffAttrib, target, ulong.MaxValue, ++_seq);
                if (!resolvedBuff.IsNone)
                    RecordBuffEntityLocked(resolvedBuff, resolvedBuffImpact, buffAttrib);
                else
                    PendingBuffResolves.Add(new PendingBuffResolve(target, buffId, buffAttrib, tick));
                TrimBuffsLocked();
            }
        }
    }

    internal static void RecordModExistingBuff(EntityId buffEntity)
    {
        if (buffEntity.IsNone || CurrentScope.Value is not { Disposed: false } scope) return;
        var attrib = scope.Attribution;
        var buffImpact = Game.IsTickThread ? ResolveImpactOfHook(buffEntity) : 0;
        var modAttrib = new GemAttribution(attrib.Player, attrib.Gem, GemDamageKind.ModHandler, buffEntity, attrib.DisplayName);
        lock (Gate)
        {
            RecordBuffEntityLocked(buffEntity, buffImpact, modAttrib);
            TrimBuffsLocked();
        }
    }

    private static void RecordBuffEntityLocked(EntityId buffEntity, uint buffImpactId, GemAttribution attrib)
    {
        var entry = new TrackedBuff(attrib, EntityId.None, ulong.MaxValue, ++_seq);
        BuffsByEntity[buffEntity.Value] = entry;
        var rem = new RememberedImpact(attrib, buffImpactId, ulong.MaxValue, ++_seq);
        ImpactsByEntity[buffEntity.Value] = rem;
        if (buffImpactId != 0)
        {
            ImpactIdByEntity[buffEntity.Value] = buffImpactId;
            ImpactsById[buffImpactId] = rem;
        }
    }

    internal static void OnImpactStarted(ImpactRef impact, ulong step)
    {
        if (!Active) return;
        CheckAbilityReset(step);

        var parent = Game.IsTickThread && !impact.Self.IsNone ? GemWatchWorldParent(impact.Self) : EntityId.None;
        if (Game.IsTickThread && impact.Root.IsPlayer && (parent.IsNone || parent == impact.Self))
        {
            // Ensure player's worn gems are scanned at least once before any swap happens.
            try
            {
                GemReads.Equipped(GemReads.World, impact.Root);
            }
            catch
            {
                // ignore if world/gems unreadable
            }
        }

        // Also check live parent chain if not yet cached.
        GemAttribution? resolved = null;
        if (!impact.Self.IsNone)
        {
            lock (Gate)
            {
                if (impact.ImpactId != 0) ImpactIdByEntity[impact.Self.Value] = impact.ImpactId;
                if (!parent.IsNone && parent != impact.Self) ParentByImpact[impact.Self.Value] = parent.Value;
                resolved = ResolveChainLocked(impact.Self, parent, impact.Root);
            }
            if (resolved is null && Game.IsTickThread)
                resolved = ResolveLiveParentsOnTick(impact.Self, impact.Root, step);

            // Handle buff entities whose own impact starts after ImpactBuffEvent/ApplyBuff.
            if (resolved is not null && Game.IsTickThread && HasBuffComponentHook(impact.Self))
                resolved = new GemAttribution(resolved.Player, resolved.Gem, resolved.Kind == GemDamageKind.ModHandler ? GemDamageKind.ModHandler : GemDamageKind.Buff, impact.Self, resolved.DisplayName);

            if (resolved is null && !impact.Root.IsNone && Game.IsTickThread)
            {
                // Flush pending buff resolutions targeting impact.Root or check buff entity attachment
                FlushPendingBuffResolvesForTarget(impact.Root);
                lock (Gate)
                {
                    if (BuffsByEntity.TryGetValue(impact.Self.Value, out var tb))
                        resolved = tb.Attribution;
                }
            }

            if (resolved is not null)
            {
                lock (Gate)
                {
                    var entry = new RememberedImpact(resolved, impact.ImpactId, ulong.MaxValue, ++_seq);
                    ImpactsByEntity[impact.Self.Value] = entry;
                    if (impact.ImpactId != 0) ImpactsById[impact.ImpactId] = entry;
                    if (resolved.Kind == GemDamageKind.Buff)
                        BuffsByEntity[impact.Self.Value] = new TrackedBuff(resolved, EntityId.None, ulong.MaxValue, ++_seq);
                    TrimOldestImpactsLocked();
                }
            }
        }
    }

    internal static void OnImpactEnded(ImpactRef impact, ulong step)
    {
        if (!Active) return;
        CheckAbilityReset(step);
        var expiry = Volatile.Read(ref _trackerTick) + GraceTicksAfterEnd;
        lock (Gate)
        {
            if (!impact.Self.IsNone)
            {
                if (ImpactsByEntity.TryGetValue(impact.Self.Value, out var rem) && expiry < rem.ExpiresAtStep)
                    ImpactsByEntity[impact.Self.Value] = rem with { ExpiresAtStep = expiry };
                if (BuffsByEntity.TryGetValue(impact.Self.Value, out var tb) && expiry < tb.ExpiresAtStep)
                    BuffsByEntity[impact.Self.Value] = tb with { ExpiresAtStep = expiry };
                if (SpawnsByEntity.TryGetValue(impact.Self.Value, out var sp) && expiry < sp.ExpiresAtStep)
                    SpawnsByEntity[impact.Self.Value] = sp with { ExpiresAtStep = expiry };
            }
            if (impact.ImpactId != 0 && ImpactsById.TryGetValue(impact.ImpactId, out var byId) && expiry < byId.ExpiresAtStep)
                ImpactsById[impact.ImpactId] = byId with { ExpiresAtStep = expiry };
        }
    }

    internal static void OnImpactNative(ImpactNativeEvent native, ulong step)
    {
        if (!Active) return;
        CheckAbilityReset(step);

        GemAttribution? sourceAttrib = ResolveExistingNonDirect(native.Impact);
        if (GemTriggers.Find(GemReads.World, native.Impact, step) is { } liveGem)
        {
            sourceAttrib ??= MakeAttribution(liveGem, GemDamageKind.Direct, liveGem.Impact);
            RememberImpactMatch(native.Impact, liveGem);
        }
        else
        {
            sourceAttrib ??= ResolveForNativeEvent(native.Impact, step);
        }

        if (sourceAttrib is null) return;

        if (native is ImpactDamageEvent)
        {
            lock (Gate)
            {
                var entry = new RememberedImpact(sourceAttrib, native.Impact.ImpactId, ulong.MaxValue, ++_seq);
                if (!native.Impact.Self.IsNone) ImpactsByEntity[native.Impact.Self.Value] = entry;
                if (native.Impact.ImpactId != 0) ImpactsById[native.Impact.ImpactId] = entry;
                TrimOldestImpactsLocked();
            }
            return;
        }

        if (native is ImpactBuffEvent buff && !buff.Target.IsNone)
        {
            var id = AbilitiesNative.Fnv(buff.Buff.ToByteArray());
            var buffKind = sourceAttrib.Kind == GemDamageKind.ModHandler ? GemDamageKind.ModHandler : GemDamageKind.Buff;
            var resolvedBuff = id != 0 && Game.IsTickThread ? ResolveBuffEntityHook(buff.Target, id) : EntityId.None;
            var resolvedBuffImpact = !resolvedBuff.IsNone && Game.IsTickThread ? ResolveImpactOfHook(resolvedBuff) : 0;
            var buffAttrib = new GemAttribution(
                sourceAttrib.Player,
                sourceAttrib.Gem,
                buffKind,
                resolvedBuff.IsNone ? sourceAttrib.OriginEntity : resolvedBuff,
                sourceAttrib.DisplayName);
            lock (Gate)
            {
                if (id != 0)
                {
                    BuffsByTargetAndId[(buff.Target.Value, id)] = new TrackedBuff(buffAttrib, buff.Target, ulong.MaxValue, ++_seq);
                    if (!resolvedBuff.IsNone)
                        RecordBuffEntityLocked(resolvedBuff, resolvedBuffImpact, buffAttrib);
                    else
                        PendingBuffResolves.Add(new PendingBuffResolve(buff.Target, id, buffAttrib, Volatile.Read(ref _trackerTick)));
                    TrimBuffsLocked();
                }
            }
            return;
        }

        if (native is ImpactSpawnEvent spawn && !spawn.Spawned.IsNone)
        {
            var spawnImpact = Game.IsTickThread ? ResolveImpactOfHook(spawn.Spawned) : 0;
            var spawnKind = sourceAttrib.Kind == GemDamageKind.ModHandler ? GemDamageKind.ModHandler : GemDamageKind.Spawned;
            var spawnAttrib = new GemAttribution(sourceAttrib.Player, sourceAttrib.Gem, spawnKind, spawn.Spawned, sourceAttrib.DisplayName);
            lock (Gate)
            {
                SpawnsByEntity[spawn.Spawned.Value] = new TrackedSpawn(
                    sourceAttrib.Gem,
                    spawn.Spawned,
                    spawnKind,
                    sourceAttrib.DisplayName,
                    ulong.MaxValue,
                    ++_seq);
                var entry = new RememberedImpact(spawnAttrib, spawnImpact, ulong.MaxValue, ++_seq);
                ImpactsByEntity[spawn.Spawned.Value] = entry;
                if (spawnImpact != 0)
                {
                    ImpactIdByEntity[spawn.Spawned.Value] = spawnImpact;
                    ImpactsById[spawnImpact] = entry;
                }
                TrimSpawnsLocked();
                TrimOldestImpactsLocked();
            }
        }
    }

    private static GemAttribution? ResolveExistingNonDirect(ImpactRef impact)
    {
        if (impact.Self.IsNone) return null;
        lock (Gate)
        {
            var cur = impact.Self;
            for (var hop = 0; hop <= ParentHops && !cur.IsNone; hop++)
            {
                if (BuffsByEntity.TryGetValue(cur.Value, out var tb)) return tb.Attribution;
                if (SpawnsByEntity.TryGetValue(cur.Value, out var sp))
                {
                    var isSummon = !impact.Root.IsNone && (impact.Root == sp.SpawnEntity || SpawnsByEntity.ContainsKey(impact.Root.Value));
                    return new GemAttribution(sp.Gem.Player, sp.Gem, isSummon ? GemDamageKind.Summon : GemDamageKind.Spawned, sp.SpawnEntity, sp.DisplayName);
                }
                if (ImpactsByEntity.TryGetValue(cur.Value, out var rem) && rem.Attribution.Kind != GemDamageKind.Direct)
                    return AdjustKindForSpawnRootLocked(rem.Attribution, impact.Root);
                if (!ParentByImpact.TryGetValue(cur.Value, out var parentVal) || parentVal == 0 || parentVal == cur.Value)
                    break;
                cur = new EntityId(parentVal);
            }
        }
        return null;
    }

    private static GemAttribution? ResolveForNativeEvent(ImpactRef impact, ulong step)
    {
        lock (Gate)
        {
            if (impact.ImpactId != 0 && ImpactsById.TryGetValue(impact.ImpactId, out var byId))
                return byId.Attribution;
            if (!impact.Self.IsNone)
            {
                var found = ResolveEntityLocked(impact.Self, EntityId.None);
                if (found is not null) return found;
            }
            if (!impact.Root.IsNone && SpawnsByEntity.TryGetValue(impact.Root.Value, out var sp))
                return new GemAttribution(sp.Gem.Player, sp.Gem, GemDamageKind.Summon, sp.SpawnEntity, sp.DisplayName);
        }
        return Game.IsTickThread ? ResolveLiveParentsOnTick(impact.Self, impact.Root, step) : null;
    }

    private static EntityId GemWatchWorldParent(EntityId entity)
    {
        try { return GemReads.World.ParentImpact(entity); }
        catch { return EntityId.None; }
    }

    private static GemAttribution? ResolveLiveParentsOnTick(EntityId entity, EntityId rootHint, ulong step)
    {
        if (entity.IsNone) return null;
        var cur = entity;
        for (var hop = 0; hop <= ParentHops && !cur.IsNone; hop++)
        {
            // Check remembered tables first.
            lock (Gate)
            {
                if (BuffsByEntity.TryGetValue(cur.Value, out var tb)) return tb.Attribution;
                if (SpawnsByEntity.TryGetValue(cur.Value, out var sp))
                {
                    var kind = !rootHint.IsNone && rootHint == sp.SpawnEntity ? GemDamageKind.Summon : GemDamageKind.Spawned;
                    return new GemAttribution(sp.Gem.Player, sp.Gem, kind, sp.SpawnEntity, sp.DisplayName);
                }
                if (ImpactsByEntity.TryGetValue(cur.Value, out var rem)) return rem.Attribution;
            }
            // Check live equipped gems for player roots.
            var checkPlayer = rootHint.IsPlayer ? rootHint : (cur.IsPlayer ? cur : EntityId.None);
            if (!checkPlayer.IsNone)
            {
                try
                {
                    var worn = GemReads.Equipped(GemReads.World, checkPlayer);
                    foreach (var g in worn)
                    {
                        if (g.Impact == cur)
                        {
                            var attrib = MakeAttribution(g, GemDamageKind.Direct, g.Impact);
                            RememberEquippedSingle(g, step);
                            return attrib;
                        }
                    }
                }
                catch
                {
                    // unavailable
                }
            }
            if (hop < ParentHops)
            {
                var next = GemWatchWorldParent(cur);
                if (!next.IsNone && next != cur)
                {
                    lock (Gate) ParentByImpact[cur.Value] = next.Value;
                }
                cur = next;
            }
        }
        return null;
    }

    private static GemAttribution? ResolveChainLocked(EntityId self, EntityId immediateParent, EntityId root)
    {
        if (BuffsByEntity.TryGetValue(self.Value, out var sb)) return sb.Attribution;
        if (SpawnsByEntity.TryGetValue(self.Value, out var ss))
        {
            var isSummon = !root.IsNone && (root == ss.SpawnEntity || SpawnsByEntity.ContainsKey(root.Value));
            return new GemAttribution(ss.Gem.Player, ss.Gem, isSummon ? GemDamageKind.Summon : GemDamageKind.Spawned, ss.SpawnEntity, ss.DisplayName);
        }
        if (ImpactsByEntity.TryGetValue(self.Value, out var sr)) return AdjustKindForSpawnRootLocked(sr.Attribution, root);

        if (!immediateParent.IsNone)
        {
            var viaParent = ResolveEntityLocked(immediateParent, root);
            if (viaParent is not null)
                return AdjustKindForSpawnRootLocked(viaParent, root);
        }
        if (!root.IsNone && SpawnsByEntity.TryGetValue(root.Value, out var rootSpawn))
            return new GemAttribution(rootSpawn.Gem.Player, rootSpawn.Gem, GemDamageKind.Summon, rootSpawn.SpawnEntity, rootSpawn.DisplayName);
        return null;
    }

    private static GemAttribution AdjustKindForSpawnRootLocked(GemAttribution attrib, EntityId attackerOrRoot)
    {
        if (!attackerOrRoot.IsNone && SpawnsByEntity.TryGetValue(attackerOrRoot.Value, out var sp))
            return new GemAttribution(sp.Gem.Player, sp.Gem, GemDamageKind.Summon, sp.SpawnEntity, sp.DisplayName);
        if (attrib.Kind == GemDamageKind.Spawned && !attrib.OriginEntity.IsNone && attackerOrRoot == attrib.OriginEntity)
            return new GemAttribution(attrib.Player, attrib.Gem, GemDamageKind.Summon, attrib.OriginEntity, attrib.DisplayName);
        return attrib;
    }

    private static GemAttribution? ResolveEntityLocked(EntityId start, EntityId attackerOrRoot)
    {
        var cur = start;
        for (var hop = 0; hop <= ParentHops && !cur.IsNone; hop++)
        {
            if (BuffsByEntity.TryGetValue(cur.Value, out var tb)) return tb.Attribution;
            if (SpawnsByEntity.TryGetValue(cur.Value, out var sp))
            {
                var isSummon = !attackerOrRoot.IsNone && (attackerOrRoot == sp.SpawnEntity || SpawnsByEntity.ContainsKey(attackerOrRoot.Value));
                return new GemAttribution(sp.Gem.Player, sp.Gem, isSummon ? GemDamageKind.Summon : GemDamageKind.Spawned, sp.SpawnEntity, sp.DisplayName);
            }
            if (ImpactsByEntity.TryGetValue(cur.Value, out var rem))
                return AdjustKindForSpawnRootLocked(rem.Attribution, attackerOrRoot);
            if (!ParentByImpact.TryGetValue(cur.Value, out var parentVal) || parentVal == 0 || parentVal == cur.Value)
                break;
            cur = new EntityId(parentVal);
        }
        return null;
    }

    // ---- Combat hooks ----

    private static void OnKilnHitSubmitted(ulong hitId, EntityId target, EntityId attacker, EntityId requestedSource, int amount)
    {
        if (hitId == 0 || CurrentScope.Value is not { Disposed: false } scope || !Game.IsTickThread) return;
        lock (Gate)
        {
            PendingKilnHits.Add(new PendingKilnHit(
                hitId,
                target,
                attacker,
                requestedSource,
                amount,
                scope.Attribution,
                Volatile.Read(ref _trackerTick),
                ++_seq));
            while (PendingKilnHits.Count > MaxPendingKilnHits) PendingKilnHits.RemoveAt(0);
            Volatile.Write(ref _hasPendingKilnHitsFlag, 1);
        }
    }

    private static void OnCombatBatchPreDispatch(IReadOnlyList<Combat.GemDamagedCandidate> candidates)
    {
        PendingKilnHit[] snapshot;
        lock (Gate)
        {
            if (PendingKilnHits.Count == 0)
            {
                Volatile.Write(ref _hasPendingKilnHitsFlag, 0);
                return;
            }
            snapshot = PendingKilnHits.ToArray();
        }

        Span<bool> matchedCandidate = candidates.Count <= 128 ? stackalloc bool[candidates.Count] : new bool[candidates.Count];
        var toRemove = new List<PendingKilnHit>();
        var resolvedMatches = new List<(Combat.GemDamagedCandidate Candidate, GemAttribution Attribution)>();

        var tick = Volatile.Read(ref _trackerTick);
        foreach (var p in snapshot)
        {
            var status = Combat.Status_(p.HitId, p.Target, p.Amount);
            if (status is null || status.State == HitState.Dropped || (status.State == HitState.Applied && status.HealthBefore < 0))
            {
                toRemove.Add(p);
                continue;
            }
            if (status.State == HitState.Pending)
            {
                if (tick > p.CreatedStep + PendingKilnHitMaxAgeSteps) toRemove.Add(p);
                continue;
            }
            // HitState.Applied: match FIFO candidate with exact Target + HealthBefore/After + Attacker (+ optional Source).
            for (var i = 0; i < candidates.Count; i++)
            {
                if (matchedCandidate[i]) continue;
                var c = candidates[i];
                if (c.Target != p.Target) continue;
                if (c.HealthBefore != status.HealthBefore || c.HealthAfter != status.HealthAfter) continue;
                if (c.Attacker != p.Attacker) continue;
                if (!p.RequestedSource.IsNone && c.Source != p.RequestedSource) continue;
                matchedCandidate[i] = true;
                resolvedMatches.Add((c, p.Attribution));
                toRemove.Add(p);
                break;
            }
            // If candidates didn't include it in this batch (unlikely), keep briefly up to max age or drop if stale
            if (!toRemove.Contains(p) && tick > p.CreatedStep + PendingKilnHitMaxAgeSteps)
                toRemove.Add(p);
        }

        lock (Gate)
        {
            foreach (var r in toRemove) PendingKilnHits.Remove(r);
            Volatile.Write(ref _hasPendingKilnHitsFlag, PendingKilnHits.Count > 0 ? 1 : 0);
            foreach (var (c, attrib) in resolvedMatches)
            {
                var seq = ++_seq;
                KilnDamagedByKey[(c.ImpactId, c.Target.Value)] = (attrib, c.Step, tick, seq);
                if (c.ImpactId != 0)
                {
                    ImpactsById[c.ImpactId] = new RememberedImpact(attrib, c.ImpactId, tick + GraceTicksAfterEnd, seq);
                    TrimOldestImpactsLocked();
                }
            }
            TrimDictLocked(KilnDamagedByKey, MaxPendingKilnHits, static x => x.Seq);
        }
    }

    private static void OnHurt(EntityHurtEvent ev)
    {
        if (!Active) return;
        CheckCombatReset(ev.Step);
        if (ev.Canceled || ev.Amount == 0)
        {
            lock (Gate)
            {
                HurtParts.Remove((ev.ImpactId, ev.Target.Value));
                CalcParts.Remove((ev.ImpactId, ev.Target.Value));
                if (!ev.Part.IsNone && ev.Part != ev.Target)
                {
                    HurtParts.Remove((ev.ImpactId, ev.Part.Value));
                    CalcParts.Remove((ev.ImpactId, ev.Part.Value));
                }
            }
            return;
        }
        if (ev.ImpactId == 0 && !ev.Lethal && ev.DamageParts.Damage == 0f) return;
        var tick = Volatile.Read(ref _trackerTick);
        lock (Gate)
        {
            HurtParts[(ev.ImpactId, ev.Target.Value)] = new DamagePartsEntry(ev.DamageParts, ev.Lethal, tick, ++_seq);
            if (!ev.Part.IsNone && ev.Part != ev.Target)
                HurtParts[(ev.ImpactId, ev.Part.Value)] = new DamagePartsEntry(ev.DamageParts, ev.Lethal, tick, ++_seq);
            TrimDictLocked(HurtParts, MaxDamagePartEntries, static v => v.Seq);
        }
    }

    private static void OnDamageCalculated(uint impactId, EntityId target, DamageVector parts, int amount)
    {
        if (!Active) return;
        var tick = Volatile.Read(ref _trackerTick);
        lock (Gate)
        {
            CalcParts[(impactId, target.Value)] = new DamagePartsEntry(parts, false, tick, ++_seq);
            TrimDictLocked(CalcParts, MaxDamagePartEntries, static v => v.Seq);
        }
    }

    private static void OnDamaged(EntityDamagedEvent ev)
    {
        if (!Active) return;
        CheckCombatReset(ev.Step);

        DamagePartsEntry? hurtEntry = null;
        DamagePartsEntry? calcEntry = null;
        lock (Gate)
        {
            var key = (ev.ImpactId, ev.Target.Value);
            HurtParts.Remove(key, out hurtEntry);
            CalcParts.Remove(key, out calcEntry);
        }

        if (ev.Amount <= 0)
        {
            lock (Gate) KilnDamagedByKey.Remove((ev.ImpactId, ev.Target.Value));
            return;
        }

        var attrib = AttributeHitCore(ev.Attacker, ev.Source, ev.ImpactId, ev.Target, ev.Step, consumeKilnKey: true);
        if (attrib is null) return;

        DamageAmounts byType;
        if (hurtEntry is { Parts.Damage: > 0f } he)
            byType = DamageAmounts.Scale(he.Parts, ev.Amount, (ev.Flags & HitFlags.Healing) != 0);
        else if ((ev.Flags & HitFlags.Healing) == 0 && ev.DamageByType.Total > 0 && ev.DamageByType.Unattributed < ev.Amount)
            byType = ev.DamageByType;
        else if (calcEntry is { Parts.Damage: > 0f } ce)
            byType = DamageAmounts.Scale(ce.Parts, ev.Amount, (ev.Flags & HitFlags.Healing) != 0);
        else
            byType = ev.DamageByType;

        var lethal = ev.KillingBlow || ev.RawLethal || (ev.HealthBefore > 0 && ev.HealthAfter <= 0);
        var gemEv = new GemDamageEvent(attrib, ev.Target, ev.Amount, byType, ev.Flags, lethal, ev.Origin, ev.ImpactId, ev.Step);

        if (ev.ImpactId != 0 && LocalClientAttributionWanted && !GemDamageRelay.IsJoinedClient())
        {
            var exp = ClientClockMs() + ClientImpactTtlMs;
            lock (Gate)
            {
                LocalHostRecentImpacts[ev.ImpactId] = new ClientImpactEntry(attrib, exp, ++_seq);
                TrimClientCacheLocked(LocalHostRecentImpacts);
            }
        }

        if (Events.HasSubscribers<GemDamageEvent>()) Events.Post(gemEv);
        GemDamageRelay.Broadcast(gemEv);
    }

    private static void OnEntityDied(EntityDeathEvent ev)
    {
        if (!Active) return;
        CheckCombatReset(ev.Step);
        var expiry = Volatile.Read(ref _trackerTick) + GraceTicksAfterEnd;
        lock (Gate)
        {
            if (SpawnsByEntity.TryGetValue(ev.Victim.Value, out var sp) && expiry < sp.ExpiresAtStep)
                SpawnsByEntity[ev.Victim.Value] = sp with { ExpiresAtStep = expiry };
            if (ImpactsByEntity.TryGetValue(ev.Victim.Value, out var rem) && expiry < rem.ExpiresAtStep)
                ImpactsByEntity[ev.Victim.Value] = rem with { ExpiresAtStep = expiry };
            if (BuffsByEntity.TryGetValue(ev.Victim.Value, out var tb) && expiry < tb.ExpiresAtStep)
                BuffsByEntity[ev.Victim.Value] = tb with { ExpiresAtStep = expiry };
            foreach (var k in BuffsByTargetAndId.Keys)
            {
                if (k.Target != ev.Victim.Value) continue;
                var cur = BuffsByTargetAndId[k];
                if (expiry < cur.ExpiresAtStep) BuffsByTargetAndId[k] = cur with { ExpiresAtStep = expiry };
            }
        }
    }

    // ---- Tick & Reset ----

    internal static void OnTick(ulong step)
    {
        if (!Active) return;
        CheckServiceReset(step);
        var tick = Interlocked.Increment(ref _trackerTick);
        if (Volatile.Read(ref _combatHooksNeedSync) != 0 && Game.IsTickThread) SyncCombatInterest();

        if (!GemDamageRelay.IsJoinedClient())
        {
            SyncCombatInterest();
            FlushPendingBuffResolves(tick);
        }

        lock (Gate)
        {
            SweepExpiredLocked(tick);
        }
    }

    private static void FlushPendingBuffResolves(ulong step)
    {
        PendingBuffResolve[] pending;
        lock (Gate)
        {
            if (PendingBuffResolves.Count == 0) return;
            pending = PendingBuffResolves.ToArray();
        }
        var done = new List<PendingBuffResolve>();
        foreach (var p in pending)
        {
            var buffEntity = ResolveBuffEntityHook(p.Target, p.BuffId);
            if (!buffEntity.IsNone)
            {
                var buffImpact = ResolveImpactOfHook(buffEntity);
                var updated = new GemAttribution(p.Attribution.Player, p.Attribution.Gem, p.Attribution.Kind, buffEntity, p.Attribution.DisplayName);
                lock (Gate)
                {
                    RecordBuffEntityLocked(buffEntity, buffImpact, updated);
                    BuffsByTargetAndId[(p.Target.Value, p.BuffId)] = new TrackedBuff(updated, p.Target, ulong.MaxValue, ++_seq);
                    TrimBuffsLocked();
                }
                done.Add(p);
            }
            else if (step > p.CreatedStep + BuffResolveWindowTicks)
            {
                done.Add(p);
            }
        }
        if (done.Count > 0)
        {
            lock (Gate)
            {
                foreach (var d in done) PendingBuffResolves.Remove(d);
            }
        }
    }

    private static void FlushPendingBuffResolvesForTarget(EntityId target)
    {
        PendingBuffResolve[] pending;
        lock (Gate)
        {
            if (PendingBuffResolves.Count == 0) return;
            pending = PendingBuffResolves.Where(x => x.Target == target).ToArray();
        }
        foreach (var p in pending)
        {
            var buffEntity = ResolveBuffEntityHook(p.Target, p.BuffId);
            if (buffEntity.IsNone) continue;
            var buffImpact = ResolveImpactOfHook(buffEntity);
            var updated = new GemAttribution(p.Attribution.Player, p.Attribution.Gem, p.Attribution.Kind, buffEntity, p.Attribution.DisplayName);
            lock (Gate)
            {
                RecordBuffEntityLocked(buffEntity, buffImpact, updated);
                BuffsByTargetAndId[(p.Target.Value, p.BuffId)] = new TrackedBuff(updated, p.Target, ulong.MaxValue, ++_seq);
                PendingBuffResolves.Remove(p);
                TrimBuffsLocked();
            }
        }
    }

    private static void CheckServiceReset(ulong step)
    {
        if (step >= MenuStepSentinel) return;
        var gen = ServiceTick.Generation;
        var needReset = false;
        lock (Gate)
        {
            if ((_lastGeneration != -1 && gen != _lastGeneration) || (_lastServiceStep != 0 && step > 0 && step < _lastServiceStep))
                needReset = true;
            _lastGeneration = gen;
            if (needReset)
            {
                _lastServiceStep = step;
                _lastCombatStep = 0;
                _lastAbilityStep = 0;
            }
            else if (step > _lastServiceStep)
            {
                _lastServiceStep = step;
            }
        }
        if (needReset) ClearPerWorldState();
    }

    private static void CheckCombatReset(ulong step)
    {
        var gen = ServiceTick.Generation;
        var needReset = false;
        lock (Gate)
        {
            if ((_lastGeneration != -1 && gen != _lastGeneration) || (_lastCombatStep != 0 && step > 0 && step < _lastCombatStep))
                needReset = true;
            _lastGeneration = gen;
            if (needReset)
            {
                _lastCombatStep = step;
                _lastServiceStep = 0;
                _lastAbilityStep = 0;
            }
            else if (step > _lastCombatStep)
            {
                _lastCombatStep = step;
            }
        }
        if (needReset) ClearPerWorldState();
    }

    private static void CheckAbilityReset(ulong step)
    {
        var gen = ServiceTick.Generation;
        var needReset = false;
        lock (Gate)
        {
            if ((_lastGeneration != -1 && gen != _lastGeneration) || (_lastAbilityStep != 0 && step > 0 && step < _lastAbilityStep))
                needReset = true;
            _lastGeneration = gen;
            if (needReset)
            {
                _lastAbilityStep = step;
                _lastServiceStep = 0;
                _lastCombatStep = 0;
            }
            else if (step > _lastAbilityStep)
            {
                _lastAbilityStep = step;
            }
        }
        if (needReset) ClearPerWorldState();
    }

    internal static void ClearPerWorldState()
    {
        lock (Gate)
        {
            ImpactsByEntity.Clear();
            ImpactsById.Clear();
            ParentByImpact.Clear();
            ImpactIdByEntity.Clear();
            SpawnsByEntity.Clear();
            BuffsByEntity.Clear();
            BuffsByTargetAndId.Clear();
            HurtParts.Clear();
            CalcParts.Clear();
            KilnDamagedByKey.Clear();
            PendingKilnHits.Clear();
            PendingBuffResolves.Clear();
            ClientImpacts.Clear();
            LocalHostRecentImpacts.Clear();
            Volatile.Write(ref _hasPendingKilnHitsFlag, 0);
            Volatile.Write(ref _primed, 0);
        }
    }

    // ---- Public Lookup Implementations ----

    internal static GemAttribution? TryScopeForHurtReadOnly(EntityHurtEvent ev) =>
        Active ? TryScopeForHurt(ev) : null;

    internal static GemAttribution? TryAttributeReadOnly(EntityId attacker, EntityId source, uint impactId, EntityId target, ulong step) =>
        Active ? AttributeHitCore(attacker, source, impactId, target, step, consumeKilnKey: false) : null;

    internal static GemAttribution? AttributeHit(EntityId attacker, EntityId source, uint impactId, EntityId target, ulong step)
    {
        EnsureActivated();
        return AttributeHitCore(attacker, source, impactId, target, step, consumeKilnKey: false);
    }

    private static GemAttribution? AttributeHitCore(EntityId attacker, EntityId source, uint impactId, EntityId target, ulong step, bool consumeKilnKey)
    {
        if (GemDamageRelay.IsJoinedClient())
            return AttributeClientImpact(impactId);

        lock (Gate)
        {
            if (impactId != 0 && !target.IsNone && KilnDamagedByKey.TryGetValue((impactId, target.Value), out var kilnHit))
            {
                if (step == 0 || kilnHit.CombatStep == step || step <= kilnHit.CombatStep + 2)
                {
                    if (consumeKilnKey) KilnDamagedByKey.Remove((impactId, target.Value));
                    return kilnHit.Attribution;
                }
            }
            if (impactId != 0 && ImpactsById.TryGetValue(impactId, out var byId))
                return AdjustKindForSpawnRootLocked(byId.Attribution, attacker);

            if (!consumeKilnKey && !target.IsNone && PendingKilnHits.Count > 0 && (impactId == 0 || (impactId & 0xFF000000u) == 0xCB000000u))
            {
                for (var i = PendingKilnHits.Count - 1; i >= 0; i--)
                {
                    var p = PendingKilnHits[i];
                    if (p.Target != target || p.Attacker != attacker) continue;
                    if (!p.RequestedSource.IsNone && p.RequestedSource != source) continue;
                    return p.Attribution;
                }
            }

            if (!source.IsNone)
            {
                var viaSource = ResolveEntityLocked(source, attacker);
                if (viaSource is not null) return viaSource;
            }
            if (!attacker.IsNone && SpawnsByEntity.TryGetValue(attacker.Value, out var sp))
                return new GemAttribution(sp.Gem.Player, sp.Gem, GemDamageKind.Summon, sp.SpawnEntity, sp.DisplayName);
        }

        if (Game.IsTickThread)
        {
            if (!target.IsNone) FlushPendingBuffResolvesForTarget(target);
            if (!source.IsNone)
            {
                lock (Gate)
                {
                    if (BuffsByEntity.TryGetValue(source.Value, out var tb)) return tb.Attribution;
                }
                if (ResolveLiveParentsOnTick(source, attacker, step) is { } live)
                    return live;
            }
        }
        return AttributeClientImpact(impactId);
    }

    internal static GemAttribution? AttributeEntity(EntityId entity)
    {
        EnsureActivated();
        if (entity.IsNone) return null;
        lock (Gate)
        {
            if (ResolveEntityLocked(entity, EntityId.None) is { } resolved)
                return resolved;
        }
        if (Game.IsTickThread)
            return ResolveLiveParentsOnTick(entity, EntityId.None, Volatile.Read(ref _trackerTick));
        return null;
    }

    // ---- Client Impact Cache (Gap 5) ----

    internal static void RecordClientImpact(uint impactId, GemAttribution attribution)
    {
        if (impactId == 0) return;
        var expiresAt = ClientClockMs() + ClientImpactTtlMs;
        lock (Gate)
        {
            ClientImpacts[impactId] = new ClientImpactEntry(attribution, expiresAt, ++_seq);
            TrimClientCacheLocked(ClientImpacts);
        }
    }

    internal static GemAttribution? AttributeClientImpact(uint impactId)
    {
        if (impactId == 0) return null;
        var now = ClientClockMs();
        lock (Gate)
        {
            if (ClientImpacts.TryGetValue(impactId, out var entry))
            {
                if (entry.ExpiresAtMs >= now) return entry.Attribution;
                ClientImpacts.Remove(impactId);
            }
            if (!GemDamageRelay.IsJoinedClient() && LocalClientAttributionWanted &&
                LocalHostRecentImpacts.TryGetValue(impactId, out var hostEntry))
            {
                if (hostEntry.ExpiresAtMs >= now) return hostEntry.Attribution;
                LocalHostRecentImpacts.Remove(impactId);
            }
        }
        return null;
    }

    internal static void ClearClientCache()
    {
        lock (Gate)
        {
            ClientImpacts.Clear();
            LocalHostRecentImpacts.Clear();
        }
    }

    // ---- Eviction & Reset ----

    private static void SweepExpiredLocked(ulong step)
    {
        RemoveExpired(ImpactsByEntity, step, static v => v.ExpiresAtStep);
        RemoveExpired(ImpactsById, step, static v => v.ExpiresAtStep);
        RemoveExpired(SpawnsByEntity, step, static v => v.ExpiresAtStep);
        RemoveExpired(BuffsByEntity, step, static v => v.ExpiresAtStep);
        RemoveExpired(BuffsByTargetAndId, step, static v => v.ExpiresAtStep);

        var tick = Volatile.Read(ref _trackerTick);
        if (HurtParts.Count > 0)
        {
            var stale = HurtParts.Where(kv => kv.Value.Step + 16 < tick).Select(kv => kv.Key).ToList();
            foreach (var k in stale) HurtParts.Remove(k);
        }
        if (CalcParts.Count > 0)
        {
            var stale = CalcParts.Where(kv => kv.Value.Step + 16 < tick).Select(kv => kv.Key).ToList();
            foreach (var k in stale) CalcParts.Remove(k);
        }
        if (KilnDamagedByKey.Count > 0)
        {
            var stale = KilnDamagedByKey.Where(kv => kv.Value.CreatedTick + 16 < tick).Select(kv => kv.Key).ToList();
            foreach (var k in stale) KilnDamagedByKey.Remove(k);
        }
        if (PendingKilnHits.Count > 0)
        {
            PendingKilnHits.RemoveAll(p => tick > p.CreatedStep + PendingKilnHitMaxAgeSteps);
            Volatile.Write(ref _hasPendingKilnHitsFlag, PendingKilnHits.Count > 0 ? 1 : 0);
        }
    }

    private static void RemoveExpired<TKey, TVal>(Dictionary<TKey, TVal> dict, ulong step, Func<TVal, ulong> expiresOf)
        where TKey : notnull
    {
        if (dict.Count == 0) return;
        List<TKey>? drop = null;
        foreach (var kv in dict)
            if (expiresOf(kv.Value) <= step)
                (drop ??= new()).Add(kv.Key);
        if (drop is null) return;
        foreach (var k in drop) dict.Remove(k);
    }

    private static void TrimOldestImpactsLocked()
    {
        TrimDictLocked(ImpactsByEntity, MaxRememberedImpacts, static v => v.Seq);
        TrimDictLocked(ImpactsById, MaxRememberedImpacts, static v => v.Seq);
        if (ParentByImpact.Count > MaxRememberedImpacts * 2)
        {
            var drop = ParentByImpact.Keys.Take(ParentByImpact.Count - MaxRememberedImpacts).ToList();
            foreach (var k in drop) ParentByImpact.Remove(k);
        }
        if (ImpactIdByEntity.Count > MaxRememberedImpacts * 2)
        {
            var drop = ImpactIdByEntity.Keys.Take(ImpactIdByEntity.Count - MaxRememberedImpacts).ToList();
            foreach (var k in drop) ImpactIdByEntity.Remove(k);
        }
    }

    private static void TrimSpawnsLocked() => TrimDictLocked(SpawnsByEntity, MaxTrackedSpawns, static v => v.Seq);

    private static void TrimBuffsLocked()
    {
        TrimDictLocked(BuffsByEntity, MaxTrackedBuffs, static v => v.Seq);
        TrimDictLocked(BuffsByTargetAndId, MaxTrackedBuffs, static v => v.Seq);
    }

    private static void TrimClientCacheLocked(Dictionary<uint, ClientImpactEntry> dict) =>
        TrimDictLocked(dict, MaxClientImpacts, static v => v.Seq);

    private static void TrimDictLocked<TKey, TVal>(Dictionary<TKey, TVal> dict, int max, Func<TVal, ulong> seqOf)
        where TKey : notnull
    {
        if (dict.Count <= max) return;
        var dropCount = Math.Max(1, dict.Count - max + Math.Max(1, max / 8));
        var drop = dict.OrderBy(kv => seqOf(kv.Value)).Take(dropCount).Select(kv => kv.Key).ToList();
        foreach (var k in drop) dict.Remove(k);
    }

    internal static (int ImpactsByEntity, int ImpactsById, int Spawns, int Buffs, int ClientCache) SnapshotCountsForTests()
    {
        lock (Gate) return (ImpactsByEntity.Count, ImpactsById.Count, SpawnsByEntity.Count, BuffsByEntity.Count, ClientImpacts.Count);
    }

    internal static void ResetForTests()
    {
        ClearPerWorldState();
        DisplayNameCache.Clear();
        CurrentScope.Value = null;
        Volatile.Write(ref _active, 0);
        Volatile.Write(ref _combatHooksNeedSync, 0);
        Volatile.Write(ref _localClientWanted, 0);
        Volatile.Write(ref _hasPendingKilnHitsFlag, 0);
        Volatile.Write(ref _primed, 0);
        lock (TickLock)
        {
            _serviceTick?.Dispose();
            _serviceTick = null;
            _tickGeneration = -1;
        }
        lock (Gate)
        {
            _lastGeneration = -1;
            _lastServiceStep = 0;
            _lastCombatStep = 0;
            _lastAbilityStep = 0;
            _trackerTick = 0;
            _seq = 0;
        }
        ResolveBuffEntityHook = static (target, buffId) =>
        {
            try { return PlayerStates.BuffEntityOf(target, buffId); }
            catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or NotSupportedException) { return EntityId.None; }
        };
        ResolveImpactOfHook = static entity =>
        {
            try { return Abilities.ImpactOf(entity)?.ImpactId ?? 0; }
            catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or NotSupportedException) { return 0; }
        };
        HasBuffComponentHook = static entity =>
        {
            try { return World.Has(entity, "BuffNetworkData"); }
            catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or NotSupportedException) { return false; }
        };
        ClientClockMs = static () => Environment.TickCount64;
        Combat.SetGemDamageTracking(false, false);
    }
}
