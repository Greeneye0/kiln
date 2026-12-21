// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Blocks.Tests;

[Collection("GemRegistry")]
public sealed class GemDamageAttributionTests : IDisposable
{
    private const uint HashApplyDamage = 0xb04d0e7a;
    private const uint HashApplyBuff = 0x91f30b26;
    private const uint HashSpawnEntity = 0x61b11b03;

    private static readonly ItemId FireGemId = new(0x71000001u);
    private static readonly ItemId BleedingGemId = new(0x71000002u);
    private static readonly ItemId SkullsGemId = new(0x71000003u);
    private static readonly ItemId SwordItemId = new(0x72000001u);

    private sealed class AttribGemWorld : IGemWorld
    {
        public uint PlayerId { get; set; } = 1;
        public readonly Dictionary<uint, GemImpactRow> Rows = new();
        public readonly Dictionary<uint, GemItemRead> Entities = new();
        public readonly Dictionary<uint, uint> Parents = new();
        public readonly List<ItemInfo> Catalog =
        [
            new(FireGemId, "T1_Gem_GemOfFire", "Gem of Fire", 1, ItemCategory.WeaponGem, ItemRarity.Common, false, 1, 105, 0, 0, Guid.NewGuid()),
            new(BleedingGemId, "T1_Gem_GemOfBleeding", "Gem of Bleeding", 1, ItemCategory.WeaponGem, ItemRarity.Common, false, 1, 105, 0, 0, Guid.NewGuid()),
            new(SkullsGemId, "T1_Gem_GemOfSkulls", "Gem of Skulls", 1, ItemCategory.WeaponGem, ItemRarity.Rare, false, 1, 105, 0, 0, Guid.NewGuid()),
        ];

        public void EquipGem(uint playerId, GemImpactSlot slot, ItemId gem, int level, EntityId carrier, EntityId gemEntity, EntityId impact)
        {
            PlayerId = playerId;
            var carrierRef = new ItemInstanceRef(new EntityRef(carrier, 1), SwordItemId);
            Rows[(uint)slot] = new GemImpactRow((int)slot, carrier.Value, SwordItemId, impact, gemEntity);
            Entities[carrier.Value] = new GemItemRead(carrierRef, gem, level, 0);
        }

        public void UnequipSlot(GemImpactSlot slot) => Rows.Remove((uint)slot);

        public IReadOnlyList<ItemInfo> Items() => Catalog;
        public long CatalogKey() => 1;
        public GemData? Data(ItemInfo item) => null;
        public IReadOnlySet<uint> ModItems() => new HashSet<uint>();
        public IReadOnlyList<GemImpactRow>? Impacts(EntityId holder) =>
            holder.Value != PlayerId ? null
                : Enumerable.Range(0, 11).Select(i => Rows.TryGetValue((uint)i, out var r) ? r : new GemImpactRow(i, 0, ItemId.None, EntityId.None, EntityId.None)).ToList();
        public IReadOnlyList<GemItemRead?> ReadEntities(IReadOnlyList<uint> pides) =>
            pides.Select<uint, GemItemRead?>(p => Entities.TryGetValue(p, out var r) ? r : null).ToList();
        public GemItemRead? Read(ItemInstanceRef item) =>
            Entities.TryGetValue(item.Entity.Id.Value, out var r) && r.Item == item ? r : null;
        public IReadOnlyList<GemItemRead>? ReadHolder(EntityId holder) => null;
        public IReadOnlyList<EntityId> Players() => [new EntityId(PlayerId)];
        public EntityId ParentImpact(EntityId impact) =>
            Parents.TryGetValue(impact.Value, out var p) ? new EntityId(p) : EntityId.None;
    }

    private sealed class RegistryBackend(AttribGemWorld world) : IGemBackend
    {
        public string? ContentMissing => null;
        public string? AssetsMissing => null;
        public long NowMs => Environment.TickCount64;
        public Action<ImpactSignalEvent>? Signals;
        public void ServeProgram(ModContext mod, Guid guid, byte[] blob) { }
        public void DefineItem(ItemDefinition item) { }
        public void ApplyConfigs(ModContext mod, string documentJson, Func<bool> stillWanted) { }
        public IReadOnlyList<EquippedGem> Equipped(EntityId player) => GemReads.Equipped(world, player);
        public IDisposable SubscribeSignals(Action<ImpactSignalEvent> handler)
        {
            Signals = handler;
            return new Sub(this);
        }
        private sealed class Sub(RegistryBackend b) : IDisposable
        {
            public void Dispose() => b.Signals = null;
        }
    }

    private sealed unsafe class FakeCombatServer : IDisposable
    {
        private sealed class QueuedHit
        {
            public ulong Id;
            public uint Target, Attacker, Source, ImpactId, Flags;
            public int Amount, Before, After;
            public byte State;
            public bool Killing;
            public CombatOrigin Origin;
        }

        private static FakeCombatServer? _current;

        private readonly Dictionary<uint, (int Current, int Max)> _health = new();
        private readonly HashSet<uint> _god = new();
        private readonly Dictionary<ulong, QueuedHit> _hits = new();
        private readonly List<QueuedHit> _pending = new();
        private readonly List<CombatNative.Event> _events = new();
        private readonly nint _tablePtr;
        private readonly nint _savedTablePtr;
        private readonly int _savedListening;
        private delegate* unmanaged[Cdecl]<CombatNative.Event*, uint, void*, uint> _listener;
        private void* _listenerUser;
        private uint _interest;
        private ulong _nextId = 1;
        private uint _nextImpact = 1;
        public ulong CurrentStep { get; private set; } = 1;

        public FakeCombatServer()
        {
            _current = this;
            var t = (CombatNative.TableV3*)Marshal.AllocHGlobal(sizeof(CombatNative.TableV3));
            *t = default;
            t->V2.V1.Header = new ServiceHeader { Size = (uint)sizeof(CombatNative.TableV3), Version = 1 };
            t->V2.V1.SetListener = &SetListenerFn;
            t->V2.V1.GetHealth = &GetHealthFn;
            t->V2.V1.Damage = &DamageFn;
            t->V2.V1.HitStatus = &HitStatusFn;
            t->V2.V1.GetStatus = &GetStatusFn;
            t->V2.V1.ReleaseOwner = &ReleaseOwnerFn;
            t->V2.V1.SetInvulnerable = &SetInvulnerableFn;
            t->V2.V1.Invulnerable = &InvulnerableFn;
            t->V2.AttributeIdsFn = &AttributeIdsFn;
            t->HoldFilter = &HoldFilterFn;
            _tablePtr = (nint)t;

            var tField = typeof(CombatNative).GetField("_t", BindingFlags.Static | BindingFlags.NonPublic)!;
            var listField = typeof(Combat).GetField("_listening", BindingFlags.Static | BindingFlags.NonPublic)!;
            _savedTablePtr = (nint)(CombatNative.Table*)Pointer.Unbox(tField.GetValue(null)!);
            _savedListening = (int)listField.GetValue(null)!;
            listField.SetValue(null, 0);
            tField.SetValue(null, Pointer.Box((void*)_tablePtr, typeof(CombatNative.Table*)));
            Combat.EnsureListener();
        }

        public void Dispose()
        {
            Combat.SetGemDamageTracking(false, false);
            var tField = typeof(CombatNative).GetField("_t", BindingFlags.Static | BindingFlags.NonPublic)!;
            var listField = typeof(Combat).GetField("_listening", BindingFlags.Static | BindingFlags.NonPublic)!;
            tField.SetValue(null, Pointer.Box((void*)_savedTablePtr, typeof(CombatNative.Table*)));
            listField.SetValue(null, _savedListening);
            Marshal.FreeHGlobal(_tablePtr);
            _current = null;
        }

        public void SetHealth(EntityId entity, int cur, int max) => _health[entity.Value] = (cur, max);
        public void SetGod(EntityId entity, bool on) { if (on) _god.Add(entity.Value); else _god.Remove(entity.Value); }

        public void EmitRawDamaged(EntityId target, int amount, EntityId attacker, EntityId source, uint impactId)
        {
            _events.Add(new CombatNative.Event
            {
                Size = (uint)sizeof(CombatNative.Event),
                Kind = CombatNative.Damaged,
                Id = _nextId++,
                Target = target.Value,
                Part = target.Value,
                Attacker = attacker.Value,
                Source = source.IsNone ? attacker.Value : source.Value,
                Amount = amount,
                HealthBefore = 100,
                HealthAfter = 100 - amount,
                HealthMax = 100,
                ImpactId = impactId,
                Origin = (byte)CombatOrigin.Game,
                Step = CurrentStep + 1,
            });
        }

        public void Hit(EntityId target, int amount, EntityId attacker, EntityId source, uint impactId)
        {
            var resolvedImpact = impactId != 0 ? impactId : _nextImpact++;
            var src = source.IsNone ? attacker.Value : source.Value;
            var hit = new QueuedHit
            {
                Id = _nextId++,
                Target = target.Value,
                Attacker = attacker.Value,
                Source = src,
                ImpactId = resolvedImpact,
                Amount = amount,
                Origin = CombatOrigin.Game,
            };
            _hits[hit.Id] = hit;
            _pending.Add(hit);
        }

        public void Step(int count = 1)
        {
            for (var s = 0; s < count; s++)
            {
                CurrentStep++;
                var batch = new List<CombatNative.Event>();
                var toApply = _pending.ToArray();
                _pending.Clear();
                foreach (var h in toApply)
                {
                    if ((_interest & CombatNative.Mask(CombatNative.Hurt)) != 0
                        && (h.Origin == CombatOrigin.Game || (h.Flags & CombatNative.DamageAsGameHit) != 0))
                    {
                        var hurt = new CombatNative.Event
                        {
                            Size = (uint)sizeof(CombatNative.Event),
                            Kind = CombatNative.Hurt,
                            Id = h.Id,
                            Target = h.Target,
                            Part = h.Target,
                            Attacker = h.Attacker,
                            Source = h.Source,
                            Amount = h.Amount,
                            HealthBefore = _health.TryGetValue(h.Target, out var hp0) ? hp0.Current : -1,
                            HealthMax = hp0.Max,
                            Origin = (byte)h.Origin,
                            ImpactId = h.ImpactId,
                            Step = CurrentStep,
                            Lethal = h.Amount >= hp0.Current ? (byte)1 : (byte)0,
                        };
                        var one = new[] { hurt };
                        fixed (CombatNative.Event* pOne = one)
                        {
                            if (_listener != null) _interest = _listener(pOne, 1, _listenerUser);
                        }
                        if (one[0].Canceled != 0)
                        {
                            h.State = 3;
                            continue;
                        }
                        h.Amount = one[0].Amount;
                    }

                    if (!_health.TryGetValue(h.Target, out var hp) || (h.Amount > 0 && _god.Contains(h.Target)) || h.Amount == 0)
                    {
                        h.State = 3;
                        continue;
                    }
                    h.Before = hp.Current;
                    h.After = Math.Clamp(hp.Current - h.Amount, 0, hp.Max);
                    _health[h.Target] = (h.After, hp.Max);
                    h.Killing = h.Before > 0 && h.After <= 0;
                    h.State = 2;
                    batch.Add(new CombatNative.Event
                    {
                        Size = (uint)sizeof(CombatNative.Event),
                        Kind = CombatNative.Damaged,
                        Id = _nextId++,
                        Target = h.Target,
                        Part = h.Target,
                        Attacker = h.Attacker,
                        Source = h.Source,
                        Amount = h.Before - h.After,
                        HealthBefore = h.Before,
                        HealthAfter = h.After,
                        HealthMax = hp.Max,
                        HitFlags = h.Killing ? (uint)HitFlags.KillingBlow : 0u,
                        Origin = (byte)h.Origin,
                        Lethal = h.Killing ? (byte)1 : (byte)0,
                        ImpactId = h.ImpactId,
                        Step = CurrentStep,
                    });
                    if (h.Killing)
                    {
                        batch.Add(new CombatNative.Event
                        {
                            Size = (uint)sizeof(CombatNative.Event),
                            Kind = CombatNative.Died,
                            Id = _nextId++,
                            Target = h.Target,
                            Part = h.Target,
                            Attacker = h.Attacker,
                            Source = h.Source,
                            HealthAfter = h.After,
                            HealthMax = hp.Max,
                            Origin = (byte)h.Origin,
                            Step = CurrentStep,
                        });
                    }
                }
                batch.AddRange(_events);
                _events.Clear();
                var arr = batch.ToArray();
                if (_listener != null)
                {
                    fixed (CombatNative.Event* p = arr)
                        _interest = _listener(p, (uint)arr.Length, _listenerUser);
                }
                GemDamageTracker.OnTick(CurrentStep);
            }
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int SetListenerFn(delegate* unmanaged[Cdecl]<CombatNative.Event*, uint, void*, uint> fn, void* user)
        {
            if (_current is { } c) { c._listener = fn; c._listenerUser = user; }
            return CombatNative.Ok;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int GetHealthFn(uint e, CombatNative.Health* h)
        {
            if (_current is not { } c || !c._health.TryGetValue(e, out var hp)) return CombatNative.ErrNotFound;
            h->Current = hp.Current;
            h->Max = hp.Max;
            h->Dead = hp.Current <= 0 ? (byte)1 : (byte)0;
            h->HasActor = 1;
            h->Invulnerable = c._god.Contains(e) ? (byte)1 : (byte)0;
            return CombatNative.Ok;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int DamageFn(ulong owner, CombatNative.DamageRequest* r, ulong* id)
        {
            if (_current is not { } c) return CombatNative.ErrUnavailable;
            var hid = c._nextId++;
            var seq = c._nextImpact++;
            var hit = new QueuedHit
            {
                Id = hid,
                Target = r->Target,
                Attacker = r->Attacker,
                Source = r->Source != 0 ? r->Source : r->Attacker,
                ImpactId = 0xCB000000u | (seq & 0xFFFFFFu),
                Amount = r->Amount,
                Flags = r->Flags,
                Origin = CombatOrigin.Kiln,
            };
            c._hits[hid] = hit;
            c._pending.Add(hit);
            *id = hid;
            return CombatNative.Ok;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int HitStatusFn(ulong id, CombatNative.HitStatus* s)
        {
            if (_current is not { } c || !c._hits.TryGetValue(id, out var h)) return CombatNative.ErrNotFound;
            s->State = h.State;
            s->HealthBefore = h.Before;
            s->HealthAfter = h.After;
            s->KillingBlow = h.Killing ? (byte)1 : (byte)0;
            s->Steps = 1;
            return CombatNative.Ok;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int GetStatusFn(CombatNative.Status* s)
        {
            if (_current is not { } c) return CombatNative.ErrUnavailable;
            s->Health = 1;
            s->Hits = 1;
            s->Deaths = 1;
            s->Interest = c._interest;
            s->Holding = (c._interest & CombatNative.Mask(CombatNative.Hurt)) != 0 ? (byte)1 : (byte)0;
            return CombatNative.Ok;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int ReleaseOwnerFn(ulong owner) => CombatNative.Ok;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int SetInvulnerableFn(ulong owner, uint e, byte on)
        {
            if (_current is not { } c) return CombatNative.ErrUnavailable;
            if (on != 0) c._god.Add(e);
            else c._god.Remove(e);
            return CombatNative.Ok;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static byte InvulnerableFn(uint e) => _current is { } c && c._god.Contains(e) ? (byte)1 : (byte)0;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int AttributeIdsFn(uint kind, CombatNative.AttributeIds* ids) => CombatNative.ErrUnavailable;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int HoldFilterFn(uint* ids, uint count, uint interest)
        {
            if (_current is { } c) c._interest = interest;
            return CombatNative.Ok;
        }
    }

    private sealed class WorkerBackend(IKilnBackend inner, int workerThreadId) : IKilnBackend
    {
        public string Version => inner.Version;
        public bool IsTickThread => Environment.CurrentManagedThreadId != workerThreadId && inner.IsTickThread;
        public bool HasFeature(string name) => inner.HasFeature(name);
        public void Log(ulong owner, LogLevel level, string text) => inner.Log(owner, level, text);
        public nint Service(string name, uint minVersion) => inner.Service(name, minVersion);
    }

    private readonly IGemWorld _savedWorld;
    private readonly IGemBackend _savedBackend;
    private readonly ModContext? _savedMod;
    private readonly AttribGemWorld _world = new();
    private readonly RegistryBackend _backend;
    private readonly List<ModContext> _mods = new();

    public GemDamageAttributionTests()
    {
        _savedWorld = GemReads.World;
        _savedBackend = GemRegistry.Backend;
        _savedMod = ModContext.CurrentMod;

        GemWatch.Reset();
        GemRegistry.ResetForTests();
        GemReads.World = _world;
        _backend = new RegistryBackend(_world);
        GemRegistry.Backend = _backend;
    }

    public void Dispose()
    {
        foreach (var m in _mods) m.Retire();
        GemRegistry.ResetForTests();
        GemWatch.Reset();
        GemReads.World = _savedWorld;
        GemRegistry.Backend = _savedBackend;
        ModContext.CurrentMod = _savedMod;
    }

    private ModContext CreateMod(string id)
    {
        var mod = HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", AppContext.BaseDirectory), (ulong)(0x7700 + _mods.Count), AppContext.BaseDirectory);
        _mods.Add(mod);
        return mod;
    }

    private static NativeSnapshot MakeEntityNative(uint hash, ImpactRef impact, ulong step, params (int Slot, uint EntityId)[] args)
    {
        var maxIdx = args.Length == 0 ? 1 : Math.Max(4, args.Max(a => a.Slot) + 1);
        var argHandles = new uint[maxIdx];
        var values = new uint[maxIdx];
        var offsets = new byte[maxIdx];
        var sizes = new byte[maxIdx];
        Array.Fill(offsets, (byte)0xFF);
        var payload = new List<byte>();
        foreach (var (slot, id) in args)
        {
            argHandles[slot] = 0xFFFF0000u | (uint)slot;
            values[slot] = id;
            offsets[slot] = (byte)payload.Count;
            sizes[slot] = 4;
            payload.AddRange(BitConverter.GetBytes(id));
        }
        return new NativeSnapshot
        {
            Hash = hash,
            Impact = impact,
            Step = step,
            Args = argHandles,
            Values = values,
            Offsets = offsets,
            Sizes = sizes,
            Payload = payload.ToArray(),
        };
    }

    private static NativeSnapshot MakeBuffNative(ImpactRef impact, ulong step, Guid buffGuid, uint target)
    {
        var argHandles = new uint[5];
        var values = new uint[5];
        var offsets = new byte[5];
        var sizes = new byte[5];
        Array.Fill(offsets, (byte)0xFF);
        var payload = new List<byte>();
        argHandles[0] = 0xFFFF0000u;
        offsets[0] = 0;
        sizes[0] = 16;
        payload.AddRange(buffGuid.ToByteArray());
        argHandles[1] = 0xFFFF0001u;
        values[1] = target;
        offsets[1] = 16;
        sizes[1] = 4;
        payload.AddRange(BitConverter.GetBytes(target));
        return new NativeSnapshot
        {
            Hash = HashApplyBuff,
            Impact = impact,
            Step = step,
            Args = argHandles,
            Values = values,
            Offsets = offsets,
            Sizes = sizes,
            Payload = payload.ToArray(),
        };
    }

    [Fact]
    public void DirectGemDamage_FiresGemDamageEvent_AndResolvesLookups_WithoutHoldingCombatHits()
    {
        using var combat = new FakeCombatServer();
        var ada = new EntityId(1);
        var wolf = new EntityId(100);
        combat.SetHealth(wolf, 100, 100);

        var gemImpact = new EntityId(5001);
        var carrier = new EntityId(2001);
        var gemEntity = new EntityId(3001);
        const uint gemImpactId = 0x10004401u;
        _world.EquipGem(ada.Value, GemImpactSlot.Held, FireGemId, 12, carrier, gemEntity, gemImpact);

        var gemEvents = new List<GemDamageEvent>();
        var damagedEvents = new List<EntityDamagedEvent>();
        using var subGem = Events.On<GemDamageEvent>(gemEvents.Add);
        using var subDamaged = Events.On<EntityDamagedEvent>(damagedEvents.Add);

        combat.Step();
        Assert.False(Combat.Status!.Holding);  // observing GemDamageEvent alone does not trigger 1-step Hurt hold

        GemDamageTracker.OnImpactStarted(new ImpactRef(gemImpactId, 0xAAAA, gemImpact, ada), combat.CurrentStep);
        var snap = MakeEntityNative(HashApplyDamage, new ImpactRef(gemImpactId, 0xAAAA, gemImpact, ada), combat.CurrentStep, (1, ada.Value), (2, wolf.Value));
        GemDamageTracker.OnImpactNative(new ImpactDamageEvent(snap), combat.CurrentStep);

        combat.Hit(wolf, 28, ada, gemImpact, gemImpactId);
        combat.Step();

        var damaged = Assert.Single(damagedEvents);
        Assert.Equal(gemImpactId, damaged.ImpactId);

        var gemEv = Assert.Single(gemEvents);
        Assert.Equal(ada, gemEv.Player);
        Assert.Equal(wolf, gemEv.Target);
        Assert.Equal(GemDamageKind.Direct, gemEv.Kind);
        Assert.Equal(gemImpact, gemEv.OriginEntity);
        Assert.Equal(FireGemId, gemEv.Gem.Socket.Gem);
        Assert.Equal(12, gemEv.Gem.Socket.Level);
        Assert.Equal("Gem of Fire", gemEv.DisplayName);
        Assert.Equal(28, gemEv.Amount);
        Assert.Equal(28, gemEv.DamageByType.Unattributed);
        Assert.Equal(gemImpactId, gemEv.ImpactId);
        Assert.False(gemEv.Lethal);

        Assert.Equal(gemEv.Attribution, Gems.Attribute(damaged));
        Assert.Equal(gemEv.Attribution, Gems.AttributeHit(ada, gemImpact, gemImpactId));
        Assert.Equal(gemEv.Attribution, Gems.AttributeEntity(gemImpact));
    }

    [Fact]
    public async Task DamageByType_And_Lethal_CapturedFromOnDamageCalculated_AndWorkerLookupIsThreadSafe()
    {
        using var combat = new FakeCombatServer();
        var ada = new EntityId(1);
        var wolf = new EntityId(101);
        combat.SetHealth(wolf, 20, 100);

        var gemImpact = new EntityId(5002);
        var carrier = new EntityId(2002);
        var gemEntity = new EntityId(3002);
        const uint gemImpactId = 0x10004402u;
        _world.EquipGem(ada.Value, GemImpactSlot.Held, FireGemId, 9, carrier, gemEntity, gemImpact);

        var gemEvents = new List<GemDamageEvent>();
        using var subGem = Events.On<GemDamageEvent>(gemEvents.Add);

        GemDamageTracker.OnImpactStarted(new ImpactRef(gemImpactId, 0xAAAA, gemImpact, ada), combat.CurrentStep);

        // Run DamageCalculation + Gems.Attribute(in DamageCalculation) on a thread where Game.IsTickThread == false!
        var savedBackend = Backend.Current;
        GemAttribution? workerAttrib = null;
        try
        {
            await Task.Run(() =>
            {
                Backend.Current = new WorkerBackend(savedBackend, Environment.CurrentManagedThreadId);
                Assert.False(Game.IsTickThread);
                workerAttrib = RunWorkerDamageCalc(ada.Value, wolf.Value, gemImpactId, 40, fire: 30f, cut: 10f);
            });
        }
        finally
        {
            Backend.Current = savedBackend;
        }
        Assert.NotNull(workerAttrib);
        Assert.Equal(FireGemId, workerAttrib!.Gem.Socket.Gem);
        Assert.Equal("Gem of Fire", workerAttrib.DisplayName);

        combat.Hit(wolf, 20, ada, gemImpact, gemImpactId);
        combat.Step();

        var gemEv = Assert.Single(gemEvents);
        Assert.Equal(20, gemEv.Amount);
        Assert.Equal(15, gemEv.DamageByType[DamageType.Fire]);
        Assert.Equal(5, gemEv.DamageByType[DamageType.Cut]);
        Assert.Equal(0, gemEv.DamageByType.Unattributed);
        Assert.True(gemEv.Lethal);
        Assert.True(gemEv.KillingBlow);
    }

    [Fact]
    public void WeaponSwap_PreservesAttribution_ForLingeringDoTBuff()
    {
        using var combat = new FakeCombatServer();
        var ada = new EntityId(1);
        var wolf = new EntityId(102);
        combat.SetHealth(wolf, 200, 200);

        var gemImpact = new EntityId(5003);
        var carrier = new EntityId(2003);
        var gemEntity = new EntityId(3003);
        var buffEntity = new EntityId(6003);
        const uint gemImpactId = 0x10004403u;
        const uint buffImpactId = 0x10004404u;
        var dotGuid = Guid.NewGuid();
        var dotBuffId = AbilitiesNative.Fnv(dotGuid.ToByteArray());

        _world.EquipGem(ada.Value, GemImpactSlot.Held, BleedingGemId, 15, carrier, gemEntity, gemImpact);
        GemDamageTracker.ResolveBuffEntityHook = (target, id) => target == wolf && id == dotBuffId ? buffEntity : EntityId.None;

        var gemEvents = new List<GemDamageEvent>();
        using var subGem = Events.On<GemDamageEvent>(gemEvents.Add);

        var gRef = new ImpactRef(gemImpactId, 0xAAAA, gemImpact, ada);
        GemDamageTracker.OnImpactStarted(gRef, combat.CurrentStep);
        var buffSnap = MakeBuffNative(gRef, combat.CurrentStep, dotGuid, wolf.Value);
        GemDamageTracker.OnImpactNative(new ImpactBuffEvent(buffSnap), combat.CurrentStep);
        GemDamageTracker.OnImpactStarted(new ImpactRef(buffImpactId, 0xBBBB, buffEntity, wolf), combat.CurrentStep);

        // Player swaps hotbar slot: weapon + gem are unequipped and gemImpact ends.
        _world.UnequipSlot(GemImpactSlot.Held);
        GemDamageTracker.OnImpactEnded(gRef, combat.CurrentStep);
        combat.Step(6);

        Assert.Empty(Gems.Equipped(ada));

        // Lingering DoT ticks after weapon swap!
        combat.Hit(wolf, 18, ada, buffEntity, buffImpactId);
        combat.Step();

        var ev = Assert.Single(gemEvents);
        Assert.Equal(ada, ev.Player);
        Assert.Equal(BleedingGemId, ev.Gem.Socket.Gem);
        Assert.Equal(GemDamageKind.Buff, ev.Kind);
        Assert.Equal(buffEntity, ev.OriginEntity);
        Assert.Equal("Gem of Bleeding", ev.DisplayName);
        Assert.Equal(18, ev.Amount);
    }

    [Fact]
    public void SpawnedHazard_And_SummonedCreature_AttributeCleanly_EvenAfterWeaponSwap()
    {
        using var combat = new FakeCombatServer();
        var ada = new EntityId(1);
        var wolf = new EntityId(103);
        combat.SetHealth(wolf, 200, 200);

        var gemImpact = new EntityId(5004);
        var carrier = new EntityId(2004);
        var gemEntity = new EntityId(3004);
        var skullEntity = new EntityId(7001);
        var skullClaw = new EntityId(7002);
        var childBolt = new EntityId(7003);
        const uint gemImpactId = 0x10004405u;
        const uint hazardImpactId = 0x10004406u;
        const uint summonImpactId = 0x10004407u;

        _world.EquipGem(ada.Value, GemImpactSlot.Held, SkullsGemId, 20, carrier, gemEntity, gemImpact);
        _world.Parents[childBolt.Value] = skullEntity.Value;

        var gemEvents = new List<GemDamageEvent>();
        using var subGem = Events.On<GemDamageEvent>(gemEvents.Add);

        var gRef = new ImpactRef(gemImpactId, 0xAAAA, gemImpact, ada);
        GemDamageTracker.OnImpactStarted(gRef, combat.CurrentStep);
        var spawnSnap = MakeEntityNative(HashSpawnEntity, gRef, combat.CurrentStep, (0, skullEntity.Value));
        GemDamageTracker.OnImpactNative(new ImpactSpawnEvent(spawnSnap), combat.CurrentStep);
        GemDamageTracker.OnImpactStarted(new ImpactRef(summonImpactId, 0xCCCC, childBolt, skullEntity), combat.CurrentStep);

        // Swap weapon off hotbar and advance 5 ticks.
        _world.UnequipSlot(GemImpactSlot.Held);
        GemDamageTracker.OnImpactEnded(gRef, combat.CurrentStep);
        combat.Step(5);

        // Hazard hit: player is attacker, spawned entity is source.
        combat.Hit(wolf, 14, ada, skullEntity, hazardImpactId);
        combat.Step();
        Assert.Equal(GemDamageKind.Spawned, gemEvents[^1].Kind);
        Assert.Equal(skullEntity, gemEvents[^1].OriginEntity);
        Assert.Equal(ada, gemEvents[^1].Player);

        // Summon hit: spawned creature is attacker!
        combat.Hit(wolf, 22, skullEntity, skullClaw, summonImpactId);
        combat.Step();
        Assert.Equal(GemDamageKind.Summon, gemEvents[^1].Kind);
        Assert.Equal(skullEntity, gemEvents[^1].OriginEntity);
        Assert.Equal(ada, gemEvents[^1].Player);
        Assert.Equal(SkullsGemId, gemEvents[^1].Gem.Socket.Gem);
        Assert.Equal("Gem of Skulls", gemEvents[^1].DisplayName);

        // Summon DamageCalculation worker lookup (Attacker == skullEntity, no Source on DamageCalculation).
        var calcAttrib = EvalDamageCalc(skullEntity.Value, wolf.Value, 0);
        Assert.NotNull(calcAttrib);
        Assert.Equal(GemDamageKind.Summon, calcAttrib!.Kind);
        Assert.Equal(ada, calcAttrib.Player);

        // After summon dies and 2-tick grace passes, summon attribution expires cleanly.
        combat.SetHealth(skullEntity, 10, 10);
        combat.Hit(skullEntity, 20, wolf, EntityId.None, 0);
        combat.Step();  // summon dies and EntityDeathEvent sets grace = step + 2
        Assert.NotNull(Gems.AttributeHit(skullEntity, skullClaw, 0));
        combat.Step(3);
        Assert.Null(Gems.AttributeHit(skullEntity, skullClaw, 0));
    }

    [Fact]
    public async Task ModRegisteredTriggerGem_CombatDamage_BeginAttribution_And_BuffHooks_AttributeAsModHandler()
    {
        using var combat = new FakeCombatServer();
        var mod = CreateMod("frostmod");
        var ada = new EntityId(1);
        var wolf = new EntityId(104);
        combat.SetHealth(wolf, 200, 200);

        var gemImpact = new EntityId(5005);
        var carrier = new EntityId(2005);
        var gemEntity = new EntityId(3005);

        GemTriggerContext? capturedCtx = null;
        ModContext.CurrentMod = mod;
        var handle = Gems.Register(new GemDefinition
        {
            Id = "frostmod:frostbite",
            BaseOn = "T1_Gem_GemOfFire",
            DisplayName = "Frostbite Gem",
            Trigger = GemTrigger.OnHit(),
            OnTrigger = ctx =>
            {
                capturedCtx = ctx;
                _ = Combat.Damage(ctx.Target, 30, ctx.Player);
            },
        });
        _world.EquipGem(ada.Value, GemImpactSlot.Held, handle.Item, 10, carrier, gemEntity, gemImpact);

        var gemEvents = new List<GemDamageEvent>();
        GemAttribution? hurtAttrib = null;
        using var subGem = Events.On<GemDamageEvent>(gemEvents.Add);
        using var subHurt = Events.On<EntityHurtEvent>(h => hurtAttrib = Gems.Attribute(h));

        Span<byte> payload = stackalloc byte[GemHit.Size];
        BitConverter.GetBytes(ada.Value).CopyTo(payload[0..4]);
        BitConverter.GetBytes(wolf.Value).CopyTo(payload[4..8]);
        BitConverter.GetBytes(wolf.Value).CopyTo(payload[8..12]);
        BitConverter.GetBytes(-30).CopyTo(payload[12..16]);
        payload[40] = 1;  // enemy
        var prog = GemRegistry.ProgramOf(GemTriggerKind.Hit);
        var signal = new ImpactSignalEvent(new ImpactRef(0x10004408u, prog.Id, gemImpact, ada), prog.Tag, 1, 0x32940becu, payload.ToArray(), combat.CurrentStep);
        _backend.Signals!(signal);

        Assert.NotNull(hurtAttrib);
        Assert.Equal(GemDamageKind.ModHandler, hurtAttrib!.Kind);
        Assert.Equal("Frostbite Gem", hurtAttrib.DisplayName);

        combat.Step();
        var ev1 = Assert.Single(gemEvents);
        Assert.Equal(ada, ev1.Player);
        Assert.Equal(wolf, ev1.Target);
        Assert.Equal(GemDamageKind.ModHandler, ev1.Kind);
        Assert.Equal(handle.Item, ev1.Gem.Socket.Gem);
        Assert.Equal("Frostbite Gem", ev1.DisplayName);
        Assert.Equal(30, ev1.Amount);
        Assert.Equal(CombatOrigin.Kiln, ev1.Origin);

        // Delayed / async follow-up via BeginAttribution across await Task.Yield().
        Assert.NotNull(capturedCtx);
        // CurrentMod is [ThreadStatic]: give this xUnit worker thread its own context back before the await moves the rest of the
        // test (and Dispose, which retires the mod) to another thread; left set, the retired mod stayed on this thread and later
        // tests that ran on it failed in Events.Add ("the mod is unloading": 8 to 63 Kiln.Blocks tests, order-dependent, on win1/hz1)
        ModContext.CurrentMod = _savedMod;
        using (Gems.BeginAttribution(capturedCtx!))
        {
            await Task.Yield();
            _ = Combat.Damage(wolf, 17, ada);
        }
        combat.Step();
        Assert.Equal(2, gemEvents.Count);
        Assert.Equal(GemDamageKind.ModHandler, gemEvents[1].Kind);
        Assert.Equal(17, gemEvents[1].Amount);

        // WithAttribution + Buff attribution path (both RecordModAppliedBuff and Buffs.Renewal.Renew hook).
        var modBuffEnt = new EntityId(6010);
        var renewedBuffEnt = new EntityId(6011);
        var oldFind = Abilities.Renewal.FindBuff;
        var oldRead = Abilities.Renewal.ReadLifeTime;
        var oldSet = Abilities.Renewal.SetLifeTime;
        var oldApply = Abilities.Renewal.Apply;
        try
        {
            Abilities.Renewal.FindBuff = (t, id) => t == wolf && id == 0x55667788u ? renewedBuffEnt : EntityId.None;
            Abilities.Renewal.ReadLifeTime = b => b == renewedBuffEnt ? 1_000_000L : null;
            Abilities.Renewal.SetLifeTime = (b, ns) => b == renewedBuffEnt;
            Abilities.Renewal.Apply = (t, id, d, s) => modBuffEnt;
            Gems.WithAttribution(capturedCtx!, () =>
            {
                _ = Abilities.Renewal.Renew(wolf, 0x55667788u, TimeSpan.FromSeconds(5), ada).GetAwaiter().GetResult();
                GemDamageTracker.RecordModAppliedBuff(wolf, Guid.NewGuid(), modBuffEnt);
            });
        }
        finally
        {
            Abilities.Renewal.FindBuff = oldFind;
            Abilities.Renewal.ReadLifeTime = oldRead;
            Abilities.Renewal.SetLifeTime = oldSet;
            Abilities.Renewal.Apply = oldApply;
        }
        combat.Hit(wolf, 9, ada, renewedBuffEnt, 0x10004409u);
        combat.Step();
        Assert.Equal(3, gemEvents.Count);
        Assert.Equal(GemDamageKind.ModHandler, gemEvents[2].Kind);
        Assert.Equal(renewedBuffEnt, gemEvents[2].OriginEntity);
    }

    [Fact]
    public void CanceledAndZeroDamageHits_DoNotFireGemDamageEvent()
    {
        using var combat = new FakeCombatServer();
        var ada = new EntityId(1);
        var wolf = new EntityId(105);
        combat.SetHealth(wolf, 100, 100);

        var gemImpact = new EntityId(5006);
        var carrier = new EntityId(2006);
        var gemEntity = new EntityId(3006);
        const uint gemImpactId = 0x1000440Au;
        _world.EquipGem(ada.Value, GemImpactSlot.Held, FireGemId, 5, carrier, gemEntity, gemImpact);

        var gemEvents = new List<GemDamageEvent>();
        using var subGem = Events.On<GemDamageEvent>(gemEvents.Add);
        GemDamageTracker.OnImpactStarted(new ImpactRef(gemImpactId, 0xAAAA, gemImpact, ada), combat.CurrentStep);

        using (Events.On<EntityHurtEvent>(e => e.Cancel()))
        {
            combat.Step();
            combat.Hit(wolf, 25, ada, gemImpact, gemImpactId);
            combat.Step(2);
        }
        Assert.Empty(gemEvents);

        combat.SetGod(wolf, true);
        combat.Hit(wolf, 25, ada, gemImpact, 0x1000440Bu);
        combat.Step();
        Assert.Empty(gemEvents);

        // Blocked / zero-damage Damaged event (Amount == 0) must not emit GemDamageEvent.
        combat.EmitRawDamaged(wolf, 0, ada, gemImpact, 0x1000440Cu);
        combat.Step();
        Assert.Empty(gemEvents);
    }

    [Fact]
    public void WorldReset_ClearsStaleProvenance_And_CachesRemainBounded()
    {
        GemDamageTracker.ResetForTests();
        Assert.False(GemDamageTracker.Active);
        Assert.False(GemDamageTracker.NeedImpactEvents);

        var eq = new EquippedGem(new EntityId(1), GemImpactSlot.Held, new SocketedGem(ItemInstanceRef.None, FireGemId, 1), EntityId.None);
        var attr = new GemAttribution(new EntityId(1), eq, GemDamageKind.Direct, EntityId.None, "Gem of Fire");
        for (uint i = 1; i <= GemDamageTracker.MaxClientImpacts + 200; i++)
            GemDamageTracker.RecordClientImpact(i, attr);

        var counts = GemDamageTracker.SnapshotCountsForTests();
        Assert.InRange(counts.ClientCache, 1, GemDamageTracker.MaxClientImpacts);
        Assert.Null(Gems.AttributeClientImpact(1));
        Assert.NotNull(Gems.AttributeClientImpact((uint)(GemDamageTracker.MaxClientImpacts + 200)));

        using var combat = new FakeCombatServer();
        var ada = new EntityId(1);
        var gemImpact = new EntityId(5007);
        var carrier = new EntityId(2007);
        var gemEntity = new EntityId(3007);
        _world.EquipGem(ada.Value, GemImpactSlot.Held, FireGemId, 1, carrier, gemEntity, gemImpact);

        using var subReset = Events.On<GemDamageEvent>(_ => { });
        combat.Step(20);
        GemDamageTracker.OnImpactStarted(new ImpactRef(0x1000440Cu, 0xAAAA, gemImpact, ada), combat.CurrentStep);
        Assert.NotNull(Gems.AttributeHit(ada, gemImpact, 0x1000440Cu));

        // Step regression simulates world restart -> old tracked entities cleared cleanly.
        _world.UnequipSlot(GemImpactSlot.Held);
        GemDamageTracker.OnTick(1);
        Assert.Null(Gems.AttributeHit(ada, gemImpact, 0x1000440Cu));
    }

    [Fact]
    public void JoinedClientRelay_ZeroTrafficWhenUnsubscribed_RoundTripsAndCleansUpOnDisconnect()
    {
        GemDamageRelay.ResetForTests();
        GemDamageTracker.ResetForTests();

        var sentToServer = new List<GemDamageRelay.InterestMsg>();
        var sentToPeers = new List<(uint PeerId, GemDamageRelay.GemDamagePacket Packet)>();
        GemDamageRelay.SendToServerHook = sentToServer.Add;
        GemDamageRelay.SendToPeerHook = (p, pkt) => sentToPeers.Add((p, pkt));

        using var combat = new FakeCombatServer();
        var ada = new EntityId(1);
        var wolf = new EntityId(106);
        combat.SetHealth(wolf, 200, 200);

        var gemImpact = new EntityId(5008);
        var carrier = new EntityId(2008);
        var gemEntity = new EntityId(3008);
        const uint gemImpactId = 0x1000440Du;
        _world.EquipGem(ada.Value, GemImpactSlot.Held, FireGemId, 7, carrier, gemEntity, gemImpact);

        // No remote client subscribed: zero relay traffic on gem hits.
        GemDamageTracker.EnsureActivated();
        GemDamageTracker.OnImpactStarted(new ImpactRef(gemImpactId, 0xAAAA, gemImpact, ada), combat.CurrentStep);
        combat.Hit(wolf, 20, ada, gemImpact, gemImpactId);
        combat.Step();
        Assert.Empty(sentToServer);
        Assert.Empty(sentToPeers);
        Assert.Equal(0, GemDamageRelay.InterestedPeerCountForTests);

        // Joined client subscribes -> sends 1-byte interest=true, server adds peer and broadcasts subsequent gem hits.
        var clientEvents = new List<GemDamageEvent>();
        GemDamageRelay.IsJoinedClient = () => true;
        using var subClient = Events.On<GemDamageEvent>(clientEvents.Add);
        GemDamageRelay.OnLocalSubscriberChanged();

        Assert.Single(sentToServer);
        Assert.True(sentToServer[0].Subscribed);

        var interestWire = new NetWriter();
        GemDamageRelay.EncodeInterest(sentToServer[0], interestWire);
        Assert.Equal(1, interestWire.Length);
        var interestReader = new NetReader(interestWire.ToArray());
        var decodedInterest = GemDamageRelay.DecodeInterest(ref interestReader);
        Assert.True(decodedInterest.Subscribed);

        GemDamageRelay.IsJoinedClient = () => false;
        GemDamageRelay.ReceiveInterestForTests(42u, isServerPeer: false, decodedInterest);
        Assert.Equal(1, GemDamageRelay.InterestedPeerCountForTests);

        RunWorkerDamageCalc(ada.Value, wolf.Value, gemImpactId, 30, fire: 30f);

        combat.Hit(wolf, 30, ada, gemImpact, gemImpactId);
        combat.Step();
        clientEvents.Clear();  // ignore local-process server dispatch on shared static bus
        var (targetPeer, rawPacket) = Assert.Single(sentToPeers);
        Assert.Equal(42u, targetPeer);

        var dmgWriter = new NetWriter();
        GemDamageRelay.EncodeDamage(rawPacket, dmgWriter);
        var dmgReader = new NetReader(dmgWriter.ToArray());
        var decodedPacket = GemDamageRelay.DecodeDamage(ref dmgReader);
        Assert.True(dmgReader.End);

        GemDamageRelay.IsJoinedClient = () => true;
        GemDamageRelay.ReceiveDamageForTests(decodedPacket);

        var cev = Assert.Single(clientEvents);
        Assert.Equal(gemImpactId, cev.ImpactId);
        Assert.Equal(ada, cev.Player);
        Assert.Equal(FireGemId, cev.Gem.Socket.Gem);
        Assert.Equal(7, cev.Gem.Socket.Level);
        Assert.Equal("Gem of Fire", cev.DisplayName);
        Assert.Equal(30, cev.Amount);
        Assert.Equal(30, cev.DamageByType[DamageType.Fire]);
        Assert.Equal(ItemInstanceRef.None, cev.Gem.Socket.Carrier);

        var cached = Gems.AttributeClientImpact(gemImpactId);
        Assert.NotNull(cached);
        Assert.Equal(cev.Attribution, cached);

        // Unsubscribe -> sends interest=false.
        subClient.Dispose();
        GemDamageRelay.SyncInterest();
        Assert.Equal(2, sentToServer.Count);
        Assert.False(sentToServer[1].Subscribed);

        // EnableClientDamageAttribution sends interest=true without requiring GemDamageEvent subscriber.
        Assert.False(Gems.ClientDamageAttributionEnabled);  // 33.23: the switch reads back (a subscription is not the switch)
        Gems.EnableClientDamageAttribution();
        Assert.True(Gems.ClientDamageAttributionEnabled);
        Assert.Equal(3, sentToServer.Count);
        Assert.True(sentToServer[2].Subscribed);

        // Disconnect clears caches & server peer list.
        typeof(GemDamageRelay).GetMethod("OnDisconnected", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, null);
        Assert.Null(Gems.AttributeClientImpact(gemImpactId));
        Assert.Equal(0, GemDamageRelay.InterestedPeerCountForTests);

        // Validation rejects invalid wire packet.
        var bad = rawPacket with { Amount = 0 };
        var bw = new NetWriter();
        GemDamageRelay.EncodeDamage(bad, bw);
        Assert.Throws<InvalidOperationException>(() =>
        {
            var r = new NetReader(bw.ToArray());
            GemDamageRelay.DecodeDamage(ref r);
        });
    }

    [Fact]
    public void JoinedClientRelay_AcceptsGameTransportPadding_RejectsGarbageAndDuplicates_And_SurvivesFirstModUnload()
    {
        GemDamageRelay.ResetForTests();
        GemDamageTracker.ResetForTests();

        // Game-transport 4-byte frame alignment appends 1..3 zero bytes after InterestMsg (1-byte body).
        var iw = new NetWriter();
        GemDamageRelay.EncodeInterest(new GemDamageRelay.InterestMsg(true), iw);
        var iBytes = iw.ToArray();
        byte[] paddedInterest = [.. iBytes, 0, 0, 0];
        var ir = new NetReader(paddedInterest);
        Assert.True(GemDamageRelay.DecodeInterest(ref ir).Subscribed);

        // Non-zero trailing byte or >3 padding bytes must still fail decoding.
        Assert.Throws<InvalidOperationException>(() =>
        {
            byte[] bad = [.. iBytes, 1];
            var r = new NetReader(bad);
            GemDamageRelay.DecodeInterest(ref r);
        });
        Assert.Throws<InvalidOperationException>(() =>
        {
            byte[] bad = [.. iBytes, 0, 0, 0, 0];
            var r = new NetReader(bad);
            GemDamageRelay.DecodeInterest(ref r);
        });

        // Padded GemDamagePacket (up to 3 trailing zero bytes) decodes, non-zero trailing byte or duplicate type indices fail.
        var samplePkt = new GemDamageRelay.GemDamagePacket(
            0x1111u, 100u, 1u, FireGemId.Value, 5, (byte)GemImpactSlot.Held, (byte)GemDamageKind.Direct,
            5001u, 25, 0u, (byte)CombatOrigin.Game, false, 10ul, "Gem of Fire", [(byte)DamageType.Fire], [25]);
        var dw = new NetWriter();
        GemDamageRelay.EncodeDamage(samplePkt, dw);
        var dBytes = dw.ToArray();
        byte[] paddedDmg = [.. dBytes, 0, 0];
        var dr = new NetReader(paddedDmg);
        Assert.Equal(25, GemDamageRelay.DecodeDamage(ref dr).Amount);

        Assert.Throws<InvalidOperationException>(() =>
        {
            byte[] bad = [.. dBytes, 7];
            var r = new NetReader(bad);
            GemDamageRelay.DecodeDamage(ref r);
        });

        var dupPkt = samplePkt with { TypeIndices = [(byte)DamageType.Fire, (byte)DamageType.Fire], TypeAmounts = [10, 15] };
        var dupW = new NetWriter();
        GemDamageRelay.EncodeDamage(dupPkt, dupW);
        Assert.Throws<InvalidOperationException>(() =>
        {
            var r = new NetReader(dupW.ToArray());
            GemDamageRelay.DecodeDamage(ref r);
        });

        // StartClientTickWatch must NOT bind Client.Tick to whichever mod happened to subscribe first.
        var sent = new List<GemDamageRelay.InterestMsg>();
        GemDamageRelay.SendToServerHook = sent.Add;
        GemDamageRelay.IsJoinedClient = () => true;

        var modA = CreateMod("clientmod_a");
        var modB = CreateMod("clientmod_b");
        ModContext.CurrentMod = modA;
        using var subA = Events.On<GemDamageEvent>(_ => { });
        GemDamageRelay.OnLocalSubscriberChanged();

        ModContext.CurrentMod = modB;
        var subB = Events.On<GemDamageEvent>(_ => { });
        GemDamageRelay.OnLocalSubscriberChanged();

        // Check if Client.Tick has a handler registered with a null Mod (Kiln's own), or test unsubscribe pump after modA retires.
        modA.Retire();
        subA.Dispose();
        subB.Dispose();
        ModContext.CurrentMod = null;

        // Confirm OnClientTick was registered with null Mod and was NOT removed when modA retired.
        var clientHandlersField = typeof(Client).GetField("_handlers", BindingFlags.Static | BindingFlags.NonPublic)!;
        var arr = Assert.IsAssignableFrom<Array>(clientHandlersField.GetValue(null));
        Assert.True(arr.Length > 0);
        var modField = arr.GetValue(0)!.GetType().GetField("Mod")!;
        Assert.Contains(arr.Cast<object>(), h =>
        {
            var fn = (Delegate)h.GetType().GetField("Fn")!.GetValue(h)!;
            return fn.Method.Name == "OnClientTick" && modField.GetValue(h) is null;
        });
        typeof(GemDamageRelay).GetMethod("OnClientTick", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [new TickInfo()]);
        Assert.Equal(2, sent.Count);
        Assert.False(sent[1].Subscribed);
    }

    [Fact]
    public void DualGems_And_UnswappedBuffImpact_PreserveExactGemAndKind()
    {
        using var combat = new FakeCombatServer();
        var ada = new EntityId(1);
        var wolf = new EntityId(107);
        combat.SetHealth(wolf, 300, 300);

        var heldImpact = new EntityId(5101);
        var ringImpact = new EntityId(5102);
        var carrier1 = new EntityId(2101);
        var carrier2 = new EntityId(2102);
        var gemEnt1 = new EntityId(3101);
        var gemEnt2 = new EntityId(3102);
        var buffEnt = new EntityId(6101);
        var spawnEnt = new EntityId(7101);
        const uint heldImpactId = 0x10005501u;
        const uint ringImpactId = 0x10005502u;
        const uint buffHitImpactId = 0x10005503u;
        const uint spawnHitImpactId = 0x10005504u;

        var dotGuid = Guid.NewGuid();
        var dotBuffId = AbilitiesNative.Fnv(dotGuid.ToByteArray());
        _world.EquipGem(ada.Value, GemImpactSlot.Held, BleedingGemId, 11, carrier1, gemEnt1, heldImpact);
        _world.EquipGem(ada.Value, GemImpactSlot.Ring1, SkullsGemId, 14, carrier2, gemEnt2, ringImpact);
        _world.Parents[buffEnt.Value] = heldImpact.Value;
        _world.Parents[spawnEnt.Value] = ringImpact.Value;
        GemDamageTracker.ResolveBuffEntityHook = (t, id) => t == wolf && id == dotBuffId ? buffEnt : EntityId.None;

        var gemEvents = new List<GemDamageEvent>();
        using var subGem = Events.On<GemDamageEvent>(gemEvents.Add);
        combat.Step();

        var heldRef = new ImpactRef(heldImpactId, 0xAAAA, heldImpact, ada);
        var ringRef = new ImpactRef(ringImpactId, 0xAAAB, ringImpact, ada);
        GemDamageTracker.OnImpactStarted(heldRef, combat.CurrentStep);
        GemDamageTracker.OnImpactStarted(ringRef, combat.CurrentStep);
        GemDamageTracker.OnImpactNative(new ImpactBuffEvent(MakeBuffNative(heldRef, combat.CurrentStep, dotGuid, wolf.Value)), combat.CurrentStep);
        GemDamageTracker.OnImpactNative(new ImpactSpawnEvent(MakeEntityNative(HashSpawnEntity, ringRef, combat.CurrentStep, (0, spawnEnt.Value))), combat.CurrentStep);

        // Even while Held gem is STILL equipped (unswapped), an ImpactDamageEvent from buffEnt (whose Root is ada and Parent is heldImpact)
        // must keep GemDamageKind.Buff and OriginEntity == buffEnt instead of being overwritten with Direct!
        var buffRef = new ImpactRef(buffHitImpactId, 0xBBBB, buffEnt, ada);
        GemDamageTracker.OnImpactStarted(buffRef, combat.CurrentStep);
        GemDamageTracker.OnImpactNative(new ImpactDamageEvent(MakeEntityNative(HashApplyDamage, buffRef, combat.CurrentStep, (1, ada.Value), (2, wolf.Value))), combat.CurrentStep);

        combat.Hit(wolf, 13, ada, buffEnt, buffHitImpactId);
        combat.Hit(wolf, 19, ada, spawnEnt, spawnHitImpactId);
        combat.Step();

        Assert.Equal(2, gemEvents.Count);
        var evBuff = gemEvents[0];
        Assert.Equal(BleedingGemId, evBuff.Gem.Socket.Gem);
        Assert.Equal(GemDamageKind.Buff, evBuff.Kind);
        Assert.Equal(buffEnt, evBuff.OriginEntity);

        var evSpawn = gemEvents[1];
        Assert.Equal(SkullsGemId, evSpawn.Gem.Socket.Gem);
        Assert.Equal(GemDamageKind.Spawned, evSpawn.Kind);
        Assert.Equal(spawnEnt, evSpawn.OriginEntity);
    }

    [Fact]
    public void TriggerScope_ForgottenBeginAttribution_DoesNotLeak_And_AsGameHitAttributesCleanly()
    {
        using var combat = new FakeCombatServer();
        var mod = CreateMod("leakmod");
        var ada = new EntityId(1);
        var bob = new EntityId(2);
        var wolf = new EntityId(108);
        combat.SetHealth(wolf, 300, 300);

        var gemImpact = new EntityId(5201);
        var carrier = new EntityId(2201);
        var gemEntity = new EntityId(3201);

        GemTriggerContext? capturedCtx = null;
        ModContext.CurrentMod = mod;
        var handle = Gems.Register(new GemDefinition
        {
            Id = "leakmod:leaky",
            BaseOn = "T1_Gem_GemOfFire",
            DisplayName = "Leaky Gem",
            Trigger = GemTrigger.OnHit(),
            OnTrigger = ctx =>
            {
                capturedCtx = ctx;
                // Intentionally omit `using` / Dispose and throw! Must not leak onto subsequent calls.
                _ = Gems.BeginAttribution(ctx);
                throw new InvalidOperationException("handler faulted with leaked scope");
            },
        });
        _world.EquipGem(ada.Value, GemImpactSlot.Held, handle.Item, 4, carrier, gemEntity, gemImpact);

        var gemEvents = new List<GemDamageEvent>();
        var hurtAttribs = new List<GemAttribution?>();
        using var subGem = Events.On<GemDamageEvent>(gemEvents.Add);
        using var subHurt = Events.On<EntityHurtEvent>(h => hurtAttribs.Add(Gems.Attribute(h)));

        Span<byte> payload = stackalloc byte[GemHit.Size];
        BitConverter.GetBytes(ada.Value).CopyTo(payload[0..4]);
        BitConverter.GetBytes(wolf.Value).CopyTo(payload[4..8]);
        BitConverter.GetBytes(wolf.Value).CopyTo(payload[8..12]);
        BitConverter.GetBytes(-20).CopyTo(payload[12..16]);
        payload[40] = 1;
        var prog = GemRegistry.ProgramOf(GemTriggerKind.Hit);
        _backend.Signals!(new ImpactSignalEvent(new ImpactRef(0x10006601u, prog.Id, gemImpact, ada), prog.Tag, 1, 0x32940becu, payload.ToArray(), combat.CurrentStep));

        // Unrelated player Bob hits wolf on tick thread -> must NOT inherit Ada's leaked scope!
        _ = Combat.Damage(wolf, 15, bob);
        combat.Step();
        Assert.Empty(gemEvents);
        Assert.Single(hurtAttribs);
        Assert.Null(hurtAttribs[0]);

        // Also test WithAttribution when inner action leaks BeginAttribution and throws.
        Assert.NotNull(capturedCtx);
        Assert.Throws<InvalidOperationException>(() => Gems.WithAttribution(capturedCtx!, () =>
        {
            _ = Gems.BeginAttribution(capturedCtx!);
            throw new InvalidOperationException("boom");
        }));
        _ = Combat.Damage(wolf, 12, bob);
        combat.Step();
        Assert.Empty(gemEvents);

        // Now test AsGameHit inside attribution scope with EntityHurtEvent subscribed.
        hurtAttribs.Clear();
        Gems.WithAttribution(capturedCtx!, () =>
        {
            _ = Combat.Damage(wolf, 24, ada, new DamageOptions { AsGameHit = true });
        });
        combat.Step();  // FakeCombatServer delivers EntityHurtEvent then applies and delivers Damaged
        Assert.Single(hurtAttribs);
        Assert.NotNull(hurtAttribs[0]);
        Assert.Equal(GemDamageKind.ModHandler, hurtAttribs[0]!.Kind);

        var ev = Assert.Single(gemEvents);
        Assert.Equal(24, ev.Amount);
        Assert.Equal(GemDamageKind.ModHandler, ev.Kind);
    }

    [Fact]
    public void WeakspotPartMismatch_CanceledCalcCleanup_And_UnknownDisplayNameDoesNotPoisonCatalog()
    {
        using var combat = new FakeCombatServer();
        var ada = new EntityId(1);
        var boss = new EntityId(109);
        var weakspot = new EntityId(110);
        combat.SetHealth(weakspot, 100, 100);

        var gemImpact = new EntityId(5301);
        var carrier = new EntityId(2301);
        var gemEntity = new EntityId(3301);
        const uint impactId = 0x10007701u;
        const uint canceledImpactId = 0x10007702u;

        // Unknown gem item not in catalog yet: DisplayName must be non-null fallback, and must NOT poison later catalog entry.
        var lateGemId = new ItemId(0x79990001u);
        _world.EquipGem(ada.Value, GemImpactSlot.Held, lateGemId, 3, carrier, gemEntity, gemImpact);
        GemDamageTracker.EnsureActivated();
        GemDamageTracker.OnImpactStarted(new ImpactRef(impactId, 0xAAAA, gemImpact, ada), combat.CurrentStep);
        var initialAttrib = Gems.AttributeEntity(gemImpact);
        Assert.NotNull(initialAttrib);
        Assert.Equal($"Gem (0x{lateGemId.Value:x8})", initialAttrib!.DisplayName);

        // Now catalog learns the gem name (e.g. via CacheDisplayName or later Gems.Catalog refresh).
        _world.Catalog.Add(new ItemInfo(lateGemId, "T1_Gem_Late", "Late Mod Gem", 1, ItemCategory.WeaponGem, ItemRarity.Common, false, 1, 105, 0, 0, Guid.NewGuid()));
        GemReads.Forget();
        GemDamageTracker.RememberEquipped(Gems.Equipped(ada));
        var updatedAttrib = Gems.AttributeEntity(gemImpact);
        Assert.NotNull(updatedAttrib);
        Assert.Equal("Late Mod Gem", updatedAttrib!.DisplayName);

        // Weakspot part mismatch: EntityHurtEvent has Target=boss, Part=weakspot, while EntityDamagedEvent has Target=weakspot.
        var gemEvents = new List<GemDamageEvent>();
        using var subGem = Events.On<GemDamageEvent>(gemEvents.Add);

        RunWorkerDamageCalc(ada.Value, weakspot.Value, impactId, 40, fire: 30f, cut: 10f);
        var hurtSub = Events.On<EntityHurtEvent>(h =>
        {
            if (h.ImpactId == canceledImpactId) h.Cancel();
            else h.Amount = 16;  // modified!
        });
        using (hurtSub)
        {
            // Emit canceled CalcParts + canceled EntityHurtEvent -> must not emit GemDamageEvent or retain CalcParts.
            RunWorkerDamageCalc(ada.Value, weakspot.Value, canceledImpactId, 20, fire: 20f);
            combat.Hit(weakspot, 20, ada, gemImpact, canceledImpactId);
            combat.Step();
            Assert.Empty(gemEvents);

            // Weakspot hit where EntityHurtEvent reports Target=boss, Part=weakspot, followed by EntityDamagedEvent Target=weakspot.
            var hurtEv = new CombatNative.Event
            {
                Size = (uint)Marshal.SizeOf<CombatNative.Event>(),
                Kind = CombatNative.Hurt,
                Id = 9001,
                Target = boss.Value,
                Part = weakspot.Value,
                Attacker = ada.Value,
                Source = gemImpact.Value,
                Amount = 40,
                HealthBefore = 100,
                HealthMax = 100,
                ImpactId = impactId,
                Step = combat.CurrentStep,
            };
            var parts = new DamageVector([10f, 0f, 0f, 30f]);
            typeof(GemDamageTracker).GetMethod("OnHurt", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, [new EntityHurtEvent(hurtEv, parts)]);

            combat.EmitRawDamaged(weakspot, 16, ada, gemImpact, impactId);
            combat.Step();
        }

        var ev = Assert.Single(gemEvents);
        Assert.Equal(16, ev.Amount);
        Assert.Equal(12, ev.DamageByType[DamageType.Fire]);
        Assert.Equal(4, ev.DamageByType[DamageType.Cut]);
    }

    private static unsafe GemAttribution? EvalDamageCalc(uint attacker, uint target, uint impactId)
    {
        DamageNative.Hit hit = new() { Size = (uint)sizeof(DamageNative.Hit), Attacker = attacker, Target = target, ImpactId = impactId };
        var p = &hit;
        var calc = new DamageCalculation(p);
        return Gems.Attribute(in calc);
    }

    private static unsafe GemAttribution? RunWorkerDamageCalc(uint attacker, uint target, uint impactId, int amount, float fire = 0f, float cut = 0f)
    {
        DamageNative.Hit hit = new()
        {
            Size = (uint)sizeof(DamageNative.Hit),
            Attacker = attacker,
            Target = target,
            ImpactId = impactId,
            Amount = -amount,
        };
        hit.Final[(int)DamageType.Fire] = fire;
        hit.Final[(int)DamageType.Cut] = cut;
        var p = &hit;
        var calc = new DamageCalculation(p);
        var res = Gems.Attribute(in calc);
        DamageDispatch.Run(p);
        return res;
    }
}
