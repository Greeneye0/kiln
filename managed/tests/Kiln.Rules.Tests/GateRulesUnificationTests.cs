// SPDX-License-Identifier: MIT
extern alias rulesapi;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Rules.Tests;

/// <summary>
/// One-truth unification tests for <c>kiln.internal.rules</c> + <see cref="RulesRuntime"/>: Gate and native rule writes
/// flow through <see cref="Rules.Of"/>, <c>rules.json</c> policy, <see cref="PlayerRulesChangedEvent"/>,
/// <see cref="Creative.Effects"/> (<c>OtherOwners</c>), <c>FlightCarriesBody</c>/<c>KeepBuildsOutsideBases</c> defaults,
/// client prediction masks, and <c>Leave</c> cleanup without breaking lazy policy startup or existing <c>Rules.Apply</c>.
/// </summary>
public sealed class GateRulesUnificationTests
{
    private sealed class IsolatedContext() : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName name) => name.Name!.StartsWith("Kiln.", StringComparison.Ordinal)
            ? LoadFromAssemblyPath(Path.Combine(Path.GetDirectoryName(typeof(GateRulesUnificationTests).Assembly.Location)!, name.Name + ".dll"))
            : null;
    }

    private static void Isolated(string scenario)
    {
        var context = new IsolatedContext();
        try
        {
            var assembly = context.LoadFromAssemblyPath(typeof(GateRulesUnificationTests).Assembly.Location);
            assembly.GetType(typeof(GateRulesUnificationScenario).FullName!)!.GetMethod(scenario)!.Invoke(null, null);
        }
        catch (TargetInvocationException e)
        {
            Assert.Fail(e.InnerException!.ToString());
        }
        finally { context.Unload(); }
    }

    [Fact]
    public void GateWritesFlowIntoRulesOfPolicyEventsAndClientMask() =>
        Isolated(nameof(GateRulesUnificationScenario.GateWritesFlowIntoRulesOfPolicyEventsAndClientMask));

    [Fact]
    public void RulesApplyAndGateCoexistAndCreativeReportsOtherOwners() =>
        Isolated(nameof(GateRulesUnificationScenario.RulesApplyAndGateCoexistAndCreativeReportsOtherOwners));

    [Fact]
    public void PolicyReloadMirrorsToInternalBridgeAndClampsExternalRules() =>
        Isolated(nameof(GateRulesUnificationScenario.PolicyReloadMirrorsToInternalBridgeAndClampsExternalRules));

    [Fact]
    public void PlayerLeaveCallsClearEntitySessionSoReusedEntityStartsClean() =>
        Isolated(nameof(GateRulesUnificationScenario.PlayerLeaveCallsClearEntitySessionSoReusedEntityStartsClean));

    [Fact]
    public void SameTickEntityReplacementPreservesIncomingPlayersGateLayer() =>
        Isolated(nameof(GateRulesUnificationScenario.SameTickEntityReplacementPreservesIncomingPlayersGateLayer));

    [Fact]
    public void GateNoClipSurvivingDeathDoesNotSpamOrSkipLaterTerrainRestoration() =>
        Isolated(nameof(GateRulesUnificationScenario.GateNoClipSurvivingDeathDoesNotSpamOrSkipLaterTerrainRestoration));

    [Fact]
    public void GateNoClipSurvivingDeathDoesNotSpuriouslyTripTeleportOnRespawn() =>
        Isolated(nameof(GateRulesUnificationScenario.GateNoClipSurvivingDeathDoesNotSpuriouslyTripTeleportOnRespawn));

    [Fact]
    public void ExtremeBuildAndDigMultipliersStayFiniteInNativePart() =>
        Isolated(nameof(GateRulesUnificationScenario.ExtremeBuildAndDigMultipliersStayFiniteInNativePart));

    [Fact]
    public void SameTickEntityReplacementWipesStaleOldPlayersGateLayer() =>
        Isolated(nameof(GateRulesUnificationScenario.SameTickEntityReplacementWipesStaleOldPlayersGateLayer));

    [Fact]
    public void ManagedOnlyNoClipDeathNoticedByLeavingStillLogsEnds() =>
        Isolated(nameof(GateRulesUnificationScenario.ManagedOnlyNoClipDeathNoticedByLeavingStillLogsEnds));

    [Fact]
    public void CreativeSetEffectOffNotesOtherOwnersWhenGateHoldsFlyAnywhere() =>
        Isolated(nameof(GateRulesUnificationScenario.CreativeSetEffectOffNotesOtherOwnersWhenGateHoldsFlyAnywhere));

    [Fact]
    public void StructSizesMatchNativeKilnRulesInternalAbi()
    {
        unsafe
        {
            Assert.Equal(40, sizeof(RulesInternalNative.Policy));
            Assert.Equal(164, sizeof(RulesInternalNative.External));
            Assert.Equal(48, sizeof(RulesInternalNative.GateLayer));
            Assert.Equal(112, sizeof(RulesInternalNative.Api));
            Assert.Equal(104, (int)Marshal.OffsetOf<RulesInternalNative.Api>(nameof(RulesInternalNative.Api.AirStep)));
        }
    }
}

public static class GateRulesUnificationScenario
{
    private sealed class FakeBridge : IRulesExternalBridge
    {
        public ulong Revision;
        public RulesInternalNative.Policy LastPolicy;
        public int PolicyCalls;
        public readonly Dictionary<uint, (RulesNative.Player? Managed, uint ClientMask)> Managed = new();
        public readonly Dictionary<uint, RulesInternalNative.External> External = new();
        public readonly Dictionary<uint, uint> GateOwnerHandle = new();
        public readonly List<uint> ClearedSessions = new();

        public ulong ExternalRevision => Revision;

        public void SetPolicy(in RulesInternalNative.Policy policy)
        {
            LastPolicy = policy;
            PolicyCalls++;
        }

        public void SetManaged(uint entity, in RulesNative.Player? managed, uint clientMask) =>
            Managed[entity] = (managed, clientMask);

        public void ClearEntitySession(uint entity, bool keepGate = false, uint incomingHandle = 0)
        {
            ClearedSessions.Add(entity);
            Managed.Remove(entity);
            var keep = keepGate && incomingHandle != 0 &&
                       GateOwnerHandle.TryGetValue(entity, out var owner) && owner == incomingHandle;
            if (!keep)
            {
                External.Remove(entity);
                GateOwnerHandle.Remove(entity);
                Revision++;
            }
        }

        public bool TryGetExternal(uint entity, out RulesInternalNative.External external)
        {
            if (External.TryGetValue(entity, out external)) return true;
            external = default;
            return false;
        }

        public void SetGateBool(uint entity, uint flagBit, bool value, uint ownerHandle = 0)
        {
            var e = External.GetValueOrDefault(entity);
            e.PresentFlags |= flagBit;
            e.GateBoolMask |= flagBit;
            if (value) e.FlagValues |= flagBit;
            else e.FlagValues &= ~flagBit;
            External[entity] = e;
            if (ownerHandle != 0) GateOwnerHandle[entity] = ownerHandle;
            Revision++;
        }

        public void ClearGateBool(uint entity, uint flagBit)
        {
            if (!External.TryGetValue(entity, out var e)) return;
            e.PresentFlags &= ~flagBit;
            e.GateBoolMask &= ~flagBit;
            e.FlagValues &= ~flagBit;
            if (e.PresentFlags == 0 && e.FloatMask == 0 && e.NativeExtraMask == 0) External.Remove(entity);
            else External[entity] = e;
            Revision++;
        }

        public void SetGateFloat(uint entity, uint floatBit, Action<RulesNative.Player> _unused, Func<RulesNative.Player, RulesNative.Player> edit)
        {
            var e = External.GetValueOrDefault(entity);
            if (e.Values.Size == 0) e.Values = new RulesNative.Player { Size = 140, BuildCost = 1f, BuildRefund = 1f, DigDamage = 1f, GlideSink = 1f, FallSpeed = 1f, DigRadius = 1f, RakeRadius = 1f, OvergrowthRadius = 1f, DecayRadius = 1f, FlightVerticalSpeed = 8f, FlightVerticalSprint = 2.5f };
            e.FloatMask |= floatBit;
            e.Values = edit(e.Values);
            External[entity] = e;
            Revision++;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int AllHooksStatus(RulesNative.Status* s)
    {
        s->Hooks = uint.MaxValue;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int NoOpSet(uint _, RulesNative.Player* __) => 0;

    private static unsafe void WithAllHooks(Action body)
    {
        var field = typeof(RulesNative).GetField("_t", BindingFlags.NonPublic | BindingFlags.Static)!;
        var prev = field.GetValue(null);
        var table = new RulesNative.Table { GetStatus = &AllHooksStatus, Set = &NoOpSet };
        try
        {
            field.SetValue(null, Pointer.Box(&table, field.FieldType));
            body();
        }
        finally { field.SetValue(null, prev); }
    }

    public static void GateWritesFlowIntoRulesOfPolicyEventsAndClientMask()
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        File.WriteAllText(Path.Combine(kiln.ConfigDirectory, "rules.json"), """{ "allowNoClip": false, "minBuildCost": 0.25 }""");
        var ada = kiln.Players.Join("Ada");
        kiln.Step();
        var bridge = new FakeBridge();
        RulesRuntime.ExternalBridgeOverride = bridge;
        var events = new List<PlayerRulesChangedEvent>();
        Events.On<PlayerRulesChangedEvent>(e => events.Add(e));

        WithAllHooks(() =>
        {
            kiln.Run(() => RulesRuntime.StartExternalWatch());
            kiln.Step();
            Assert.True(bridge.PolicyCalls >= 1);
            Assert.Equal(0.25f, bridge.LastPolicy.MinBuildCost);
            Assert.Equal(0u, bridge.LastPolicy.AllowFlags & RulesNative.NoClip);

            // Gate writes flyAnywhere, buildOutsideBases, glideBoost, glideSteer, freeCrafting, keepConsumables, flight,
            // plus noclip (denied by rules.json) and buildCost=0.1 (clamped to minBuildCost=0.25) — with NO Rules.Apply!
            bridge.SetGateBool(ada.Entity.Value, RulesNative.FlyAnywhere, true);
            bridge.SetGateBool(ada.Entity.Value, RulesNative.BuildOutsideBases, true);
            bridge.SetGateBool(ada.Entity.Value, RulesNative.GlideBoost, true);
            bridge.SetGateBool(ada.Entity.Value, RulesNative.GlideSteer, true);
            bridge.SetGateBool(ada.Entity.Value, RulesNative.FreeCrafting, true);
            bridge.SetGateBool(ada.Entity.Value, RulesNative.KeepConsumables, true);
            bridge.SetGateBool(ada.Entity.Value, RulesNative.CharacterFlight, true);
            bridge.SetGateBool(ada.Entity.Value, RulesNative.NoClip, true);
            bridge.SetGateFloat(ada.Entity.Value, 1u, _ => { }, p => p with { BuildCost = 0.1f });

            // Same-tick Rules.Of sees the fresh external rule immediately (before the next tick even runs).
            var immediate = kiln.Run(() => rulesapi::Kiln.Rules.Of(ada.Entity));
            Assert.True(immediate.FlyAnywhere);
            Assert.True(immediate.FlightCarriesBody);
            Assert.True(immediate.BuildOutsideBases);
            Assert.True(immediate.KeepBuildsOutsideBases);
            Assert.True(immediate.FreeCrafting);
            Assert.True(immediate.KeepConsumables);
            Assert.Equal(CharacterFlightMode.Unlimited, immediate.CharacterFlight);
            Assert.False(immediate.NoClip);
            Assert.Contains("noClip", immediate.Denied);
            Assert.Equal(0.25, immediate.BuildCost, 4);
            Assert.NotNull(immediate.GlideBoost);
            Assert.Equal(15, immediate.GlideBoost!.Thrust);
            Assert.Equal(35, immediate.GlideBoost.MaxSpeed);
            Assert.NotNull(immediate.GlideSteer);
            Assert.Equal(85, immediate.GlideSteer!.MaxClimbAngle);

            // Next step: watch tick resolves, fires PlayerRulesChangedEvent, and pushes managed+clientMask to bridge.
            kiln.Step();
            Assert.Single(events);
            Assert.True(events[0].After.FlyAnywhere);
            Assert.Equal(0.25, events[0].After.BuildCost, 4);
            Assert.True(bridge.Managed.ContainsKey(ada.Entity.Value));
            Assert.Null(bridge.Managed[ada.Entity.Value].Managed);  // no Rules.Apply active -> managed layer is null
            Assert.Empty(rulesapi::Kiln.Rules.Active);

            // Revert via Gate: Rules.Of returns to defaults and PlayerRulesChangedEvent fires again.
            bridge.External.Remove(ada.Entity.Value);
            bridge.Revision++;
            kiln.Step();
            var reverted = kiln.Run(() => rulesapi::Kiln.Rules.Of(ada.Entity));
            Assert.True(reverted.IsDefault);
            Assert.Equal(2, events.Count);
            Assert.True(events[1].After.IsDefault);
        });
    }

    public static void RulesApplyAndGateCoexistAndCreativeReportsOtherOwners()
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        var ada = kiln.Players.Join("Ada");
        kiln.Step();
        var bridge = new FakeBridge();
        RulesRuntime.ExternalBridgeOverride = bridge;
        CreativeEffects.ManagedProbe = () => new(true, true, true, true);

        WithAllHooks(() =>
        {
            kiln.Run(() =>
            {
                RulesRuntime.TrackCharacter(ada.Entity, true);
                RulesRuntime.StartExternalWatch();
                // Managed Rules.Apply sets IgnoreEnemiesNearby + BuildCost=0.5; Gate sets FlyAnywhere + overrides BuildCost=0.25.
                using var managed = rulesapi::Kiln.Rules.Apply(ada.Entity, new PlayerRules { IgnoreEnemiesNearby = true, BuildCost = 0.5 });
                bridge.SetGateBool(ada.Entity.Value, RulesNative.FlyAnywhere, true);
                bridge.SetGateFloat(ada.Entity.Value, 1u, _ => { }, p => p with { BuildCost = 0.25f });

                var eff = rulesapi::Kiln.Rules.Of(ada.Entity);
                Assert.True(eff.IgnoreEnemiesNearby);
                Assert.True(eff.FlyAnywhere);
                Assert.Equal(0.25, eff.BuildCost, 4);
                // Managed layer pushed to bridge contains ONLY managed rules (not Gate's FlyAnywhere or 0.25).
                Assert.True(bridge.Managed[ada.Entity.Value].Managed is { } mp &&
                            (mp.Flags & RulesNative.IgnoreEnemies) != 0 &&
                            (mp.Flags & RulesNative.FlyAnywhere) == 0 &&
                            mp.BuildCost == 0.5f);

                // Creative sees Gate's FlyAnywhere as OtherOwners = true.
                Assert.True(Creative.Set(ada.Entity, true).Ok);
                var flyEffect = Creative.Effects(ada.Entity).Single(e => e.Name == "building-flight");
                Assert.True(flyEffect.OtherOwners);
                var mineEffect = Creative.Effects(ada.Entity).Single(e => e.Name == "mining");
                Assert.False(mineEffect.OtherOwners);

                // Turning Creative off leaves Gate's FlyAnywhere and managed's IgnoreEnemiesNearby intact.
                Assert.True(Creative.Set(ada.Entity, false).Ok);
                var afterCreative = rulesapi::Kiln.Rules.Of(ada.Entity);
                Assert.True(afterCreative.FlyAnywhere);
                Assert.True(afterCreative.IgnoreEnemiesNearby);
                Assert.Equal(0.25, afterCreative.BuildCost, 4);

                // Gate explicitly overriding managed true -> false wins cleanly.
                bridge.SetGateBool(ada.Entity.Value, RulesNative.IgnoreEnemies, false);
                Assert.False(rulesapi::Kiln.Rules.Of(ada.Entity).IgnoreEnemiesNearby);
                bridge.ClearGateBool(ada.Entity.Value, RulesNative.IgnoreEnemies);
                Assert.True(rulesapi::Kiln.Rules.Of(ada.Entity).IgnoreEnemiesNearby);
            });
        });
    }

    public static void PolicyReloadMirrorsToInternalBridgeAndClampsExternalRules()
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        var path = Path.Combine(kiln.ConfigDirectory, "rules.json");
        File.WriteAllText(path, """{ "allowNoClip": false, "maxDigDamage": 5 }""");
        var ada = kiln.Players.Join("Ada");
        kiln.Step();
        var bridge = new FakeBridge();
        RulesRuntime.ExternalBridgeOverride = bridge;

        WithAllHooks(() =>
        {
            kiln.Run(() => RulesRuntime.StartExternalWatch());
            kiln.Step();
            bridge.SetGateBool(ada.Entity.Value, RulesNative.NoClip, true);
            bridge.SetGateFloat(ada.Entity.Value, 4u, _ => { }, p => p with { DigDamage = 20f });
            kiln.Step();

            var before = kiln.Run(() => rulesapi::Kiln.Rules.Of(ada.Entity));
            Assert.False(before.NoClip);
            Assert.Equal(5, before.DigDamage, 4);

            // Live reload of rules.json pushes new policy to bridge and updates Rules.Of.
            File.WriteAllText(path, """{ "allowNoClip": true, "maxDigDamage": 50 }""");
            var cfg = Assert.IsType<ModConfig<RulesPolicy>>(Config.Find("rules"));
            kiln.Run(cfg.Reload);
            kiln.Step();

            Assert.NotEqual(0u, bridge.LastPolicy.AllowFlags & RulesNative.NoClip);
            Assert.Equal(50f, bridge.LastPolicy.MaxDigDamage);
            var after = kiln.Run(() => rulesapi::Kiln.Rules.Of(ada.Entity));
            Assert.True(after.NoClip);
            Assert.Equal(20, after.DigDamage, 4);
        });
    }

    public static void PlayerLeaveCallsClearEntitySessionSoReusedEntityStartsClean()
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        var ada = kiln.Players.Join("Ada");
        kiln.Step();
        var bridge = new FakeBridge();
        RulesRuntime.ExternalBridgeOverride = bridge;

        WithAllHooks(() =>
        {
            kiln.Run(() => RulesRuntime.StartExternalWatch());
            bridge.SetGateBool(ada.Entity.Value, RulesNative.FlyAnywhere, true);
            kiln.Step();
            Assert.True(kiln.Run(() => rulesapi::Kiln.Rules.Of(ada.Entity).FlyAnywhere));

            ada.Leave();
            kiln.Step();
            Assert.Contains(ada.Entity.Value, bridge.ClearedSessions);
        });
    }

    public static void SameTickEntityReplacementPreservesIncomingPlayersGateLayer()
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        var birch = kiln.Players.Join("Birch");
        kiln.Step();
        var bridge = new FakeBridge();
        RulesRuntime.ExternalBridgeOverride = bridge;

        WithAllHooks(() =>
        {
            kiln.Run(() => RulesRuntime.StartExternalWatch());
            bridge.SetGateBool(birch.Entity.Value, RulesNative.FlyAnywhere, true);
            kiln.Step();
            Assert.True(kiln.Run(() => rulesapi::Kiln.Rules.Of(birch.Entity).FlyAnywhere));

            // Simulate Ada having occupied this entity id (different connection handle) when Birch takes the same
            // entity id before RulesRuntime.ResolveAll runs. Native kiln-players on_pre runs before managed ServiceTick,
            // detaching Ada and projecting Birch's Gate layer onto the entity.
            var byEntity = (System.Collections.IDictionary)typeof(RulesRuntime)
                .GetField("PlayersByEntity", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            var oldState = byEntity[birch.Entity]!;
            oldState.GetType().GetField("Handle")!.SetValue(oldState, 9999u);

            bridge.External.Remove(birch.Entity.Value);
            var birchHandle = kiln.Run(() => Players.Find(birch.Entity)!.Handle);
            bridge.SetGateBool(birch.Entity.Value, RulesNative.BuildOutsideBases, true, ownerHandle: birchHandle);

            kiln.Step();
            var eff = kiln.Run(() => rulesapi::Kiln.Rules.Of(birch.Entity));
            Assert.False(eff.FlyAnywhere);
            Assert.True(eff.BuildOutsideBases);
        });
    }

    private sealed class FakeNoClipWorld : INoClipWorld
    {
        public WorldPosition? Position { get; set; } = new(100, 50, 100);
        public NoClipSpace SpaceKind { get; set; } = NoClipSpace.Free;
        public byte? Teleports { get; set; } = 0;
        public bool Dead { get; set; }
        public DateTime Now { get; set; } = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        public int TeleportCalls { get; private set; }
        public NoClipSpace Space(WorldPosition at) => SpaceKind;
        public ulong Cells(WorldPosition at) => 0;
        public NoClipSpace Torso(WorldPosition at) => SpaceKind;
        public bool InWorld(WorldPosition at) => true;
        public Task<TeleportResult> Teleport(WorldPosition to)
        {
            TeleportCalls++;
            return new TaskCompletionSource<TeleportResult>().Task;
        }
    }

    public static void GateNoClipSurvivingDeathDoesNotSpamOrSkipLaterTerrainRestoration()
    {
        var w = new FakeNoClipWorld();
        var track = new NoClipTrack(w);
        track.Entering();
        Assert.Equal(NoClipEnd.Death, (w.Dead = true, track.Step()).Item2.Trip);

        // External Gate hold keeps NoClip active despite SpendNoClip -> Leaving() is not called.
        // Next tick while still dead must not re-fire Death every step.
        Assert.Null(track.Step().Trip);

        // Player respawns, moves into solid terrain, and later Gate releases NoClip:
        // Leaving() must NOT use the stale Death trip and skip terrain restoration!
        w.Dead = false;
        w.Position = new(100, 52, 100);
        track.Step();
        w.Position = new(100, 42, 100);
        w.SpaceKind = NoClipSpace.Inside;
        track.Leaving(out _);
        Assert.True(track.Restoring);
        Assert.Equal(1, w.TeleportCalls);
    }

    public static void GateNoClipSurvivingDeathDoesNotSpuriouslyTripTeleportOnRespawn()
    {
        var w = new FakeNoClipWorld { Teleports = 7 };
        var track = new NoClipTrack(w);
        track.Entering();
        w.Dead = true;
        Assert.Equal(NoClipEnd.Death, track.Step().Trip);
        track.ClearTrip();

        // Respawn in Enshrouded teleports the body to the Flame Altar, bumping TeleportCount.
        // Surviving death under an external Gate rule must resync Teleports on respawn instead of firing a spurious Teleport trip.
        w.Dead = false;
        w.Teleports = 8;
        w.Position = new(500, 60, 500);
        Assert.Null(track.Step().Trip);
        Assert.Equal(new WorldPosition(500, 60, 500), track.LastFree);

        // A real teleport AFTER respawn still trips as usual.
        w.Teleports = 9;
        w.Position = new(900, 60, 900);
        Assert.Equal(NoClipEnd.Teleport, track.Step().Trip);
    }

    public static void ExtremeBuildAndDigMultipliersStayFiniteInNativePart()
    {
        var limits = RulesLimits.Default with { MaxDigDamage = double.MaxValue };
        var huge = new PlayerRules { BuildCost = 1e200, BuildRefund = 1e200, DigDamage = 1e200 };
        var eff = RulesMath.Combine(new EntityId(7), [(null, huge), (null, huge)], limits);
        var native = eff.Native;
        Assert.True(float.IsFinite(native.BuildCost) && native.BuildCost == float.MaxValue);
        Assert.True(float.IsFinite(native.BuildRefund) && native.BuildRefund == float.MaxValue);
        Assert.True(float.IsFinite(native.DigDamage) && native.DigDamage == float.MaxValue);
    }

    public static void SameTickEntityReplacementWipesStaleOldPlayersGateLayer()
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        var birch = kiln.Players.Join("Birch");
        kiln.Step();
        var bridge = new FakeBridge();
        RulesRuntime.ExternalBridgeOverride = bridge;

        WithAllHooks(() =>
        {
            kiln.Run(() => RulesRuntime.StartExternalWatch());
            // Ada (handle 9999) held Gate FlyAnywhere on this entity id.
            bridge.SetGateBool(birch.Entity.Value, RulesNative.FlyAnywhere, true, ownerHandle: 9999u);
            kiln.Step();
            Assert.True(kiln.Run(() => rulesapi::Kiln.Rules.Of(birch.Entity).FlyAnywhere));

            // Simulate Ada leaving and Birch taking the same entity id before kiln-players detached Ada's Gate layer
            // (e.g., kiln.characters lagged): Ada's Gate layer is STILL sitting on the entity!
            var byEntity = (System.Collections.IDictionary)typeof(RulesRuntime)
                .GetField("PlayersByEntity", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            var oldState = byEntity[birch.Entity]!;
            oldState.GetType().GetField("Handle")!.SetValue(oldState, 9999u);
            kiln.Run(RulesRuntime.Dirty);

            kiln.Step();
            var eff = kiln.Run(() => rulesapi::Kiln.Rules.Of(birch.Entity));
            // Birch must NEVER inherit Ada's FlyAnywhere!
            Assert.False(eff.FlyAnywhere);
        });
    }

    public static void ManagedOnlyNoClipDeathNoticedByLeavingStillLogsEnds()
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        File.WriteAllText(Path.Combine(kiln.ConfigDirectory, "rules.json"), """{ "allowNoClip": true }""");
        var ada = kiln.Players.Join("Ada");
        kiln.Step();
        var ended = new List<PlayerNoClipEndedEvent>();
        Events.On<PlayerNoClipEndedEvent>(e => ended.Add(e));

        WithAllHooks(() =>
        {
            kiln.Run(() => RulesRuntime.TrackCharacter(ada.Entity, true));
            var set = kiln.Run(() => rulesapi::Kiln.Rules.Apply(ada.Entity, new PlayerRules { NoClip = true }));
            kiln.Step();
            Assert.True(kiln.Run(() => rulesapi::Kiln.Rules.Of(ada.Entity).NoClip));

            // Player dies and the managed rule set ends on the same step before NoClipStep runs:
            // NoClipTrack.Leaving() notices death first and calls SpendNoClip (spentAny == false since set is already disposed).
            // Under managed rules only, 33.30 still logs "NoClip ends (Death)" and fires PlayerNoClipEndedEvent(Death, null).
            kiln.Combat.SetHealth(ada.Entity, 0, 100);
            kiln.Run(() => set.Dispose());
            Assert.NotEmpty(kiln.FindLogs("NoClip ends (Death)"));
            var ev = Assert.Single(ended);
            Assert.Equal(NoClipEnd.Death, ev.Reason);
            Assert.Null(ev.RestoredTo);
        });
    }

    public static void CreativeSetEffectOffNotesOtherOwnersWhenGateHoldsFlyAnywhere()
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        var ada = kiln.Players.Join("Ada");
        kiln.Step();
        var bridge = new FakeBridge();
        RulesRuntime.ExternalBridgeOverride = bridge;
        CreativeEffects.ManagedProbe = () => new(true, true, true, true);

        WithAllHooks(() =>
        {
            kiln.Run(() =>
            {
                RulesRuntime.TrackCharacter(ada.Entity, true);
                RulesRuntime.StartExternalWatch();
                bridge.SetGateBool(ada.Entity.Value, RulesNative.FlyAnywhere, true);
                Assert.True(Creative.Set(ada.Entity, true).Ok);
                Assert.True(Creative.Effects(ada.Entity).Single(e => e.Name == "building-flight").OtherOwners);

                // /creative effect building-flight off must report the other-owners warning and keep FlyAnywhere active.
                var off = Creative.SetEffect(ada.Entity, "building-flight", false);
                Assert.True(off.Ok);
                Assert.Contains("Another mod or rule also grants it, so it may still apply.", off.Message);
                Assert.True(rulesapi::Kiln.Rules.Of(ada.Entity).FlyAnywhere);

                // Turning Creative off still keeps Gate's FlyAnywhere active.
                Assert.True(Creative.Set(ada.Entity, false).Ok);
                Assert.True(rulesapi::Kiln.Rules.Of(ada.Entity).FlyAnywhere);

                // Releasing Gate's FlyAnywhere returns to defaults, and re-enabling Creative sees OtherOwners = false.
                bridge.ClearGateBool(ada.Entity.Value, RulesNative.FlyAnywhere);
                Assert.False(rulesapi::Kiln.Rules.Of(ada.Entity).FlyAnywhere);
                Assert.True(Creative.Set(ada.Entity, true).Ok);
                Assert.True(Creative.SetEffect(ada.Entity, "building-flight", true).Ok);
                Assert.False(Creative.Effects(ada.Entity).Single(e => e.Name == "building-flight").OtherOwners);
            });
        });
    }
}
