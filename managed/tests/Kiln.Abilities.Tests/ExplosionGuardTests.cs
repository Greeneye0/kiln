// SPDX-License-Identifier: MIT
// ExplosionSpec.Blockable (33.x) on a fake game (ExplosionTests.FakeWorld): unset writes nothing on either path and never
// asks for the guard input; a value goes into this blast's own configs only (the carrier's CanBeBlocked; the exact
// variant's CanBeBlocked), after the path's guard input was verified; a missing input refuses the blast
// before any spawn, hit, look or crater. Plus the pure checks behind the two capability rows.
using Kiln;
using Xunit;

namespace Kiln.AbilitiesTests;

public sealed class ExplosionGuardTests
{
    private static readonly WorldPosition At = new(10, 20, 30);
    private readonly ExplosionTests.FakeWorld _w = new();
    private ExplosionCore Core() => new(_w) { Budget = new ExplosionBudget() };

    private static ExplosionSpec Spec(ExplosionPath path, bool? blockable, TerrainBlast? terrain = null) => new()
    {
        Radius = 3f, ExactRadius = path == ExplosionPath.Exact, Blockable = blockable, Terrain = terrain,
    };

    private ImpactConfigs HitConfigs(ExplosionPath path) =>
        path == ExplosionPath.Exact ? Assert.Single(_w.Programs).Configs : Assert.Single(_w.Impacts).Configs;

    [Fact]
    public void ByDefaultNothingIsChosen()
    {
        var spec = new ExplosionSpec();
        Assert.Null(spec.Blockable);
        Assert.Equal("TNT blast, 2.5 m", spec.DisplayName);
        Assert.Equal("No effect, 0.5 m", (spec with { Look = ExplosionLook.None, Radius = 0.5f }).DisplayName);
        foreach (var r in Enum.GetValues<TerrainRefusal>()) Assert.False(string.IsNullOrWhiteSpace(r.DisplayName()));
        var result = new ExplosionResult(false, ExplosionPath.Exact);
        Assert.Equal("Explosion", result.DisplayName);
        Assert.Equal("Explosion", (result with { DisplayName = "  " }).DisplayName);
        Assert.Equal("Refusal 99", ((TerrainRefusal)99).DisplayName());
    }

    [Theory]
    [InlineData(ExplosionPath.Carrier)]
    [InlineData(ExplosionPath.Exact)]
    public async Task UnsetWritesNothingAndNeverAsksEvenWithoutTheInput(ExplosionPath path)
    {
        _w.GuardExactMissing = _w.GuardCarrierMissing = "not on this build";  // a default call stays usable
        var r = await Core().Explode("mod", At, Spec(path, null));
        Assert.True(r.Exploded);
        Assert.Equal(path, r.Path);
        Assert.Empty(_w.GuardAsks);
        var cfg = HitConfigs(path);
        Assert.False(cfg.ContainsKey(ExplosionCore.CanBeBlockedKey));
        Assert.False(cfg.ContainsKey("SetBlockable"));
        Assert.DoesNotContain("guarding", r.Reason);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheCarrierTakesTheValueInItsOwnConfigs(bool blockable)
    {
        var r = await Core().Explode("mod", At, Spec(ExplosionPath.Carrier, blockable));
        Assert.True(r.Exploded);
        Assert.Equal(ExplosionPath.Carrier, r.Path);
        var cfg = HitConfigs(ExplosionPath.Carrier);
        Assert.Equal(blockable, cfg[ExplosionCore.CanBeBlockedKey]);
        Assert.False(cfg.ContainsKey("SetBlockable"));  // the carrier program has no switch
        Assert.Equal([(ExplosionPath.Carrier, (string?)"Explosion_Player_Tool_TNT_T3")], _w.GuardAsks);
        Assert.Empty(_w.Programs);
        Assert.Contains(blockable ? "guarding can block it" : "guarding cannot block it", r.Reason);
        // radius and template unchanged by the choice
        Assert.Equal(3f, r.HitRadius);
        Assert.Equal("Explosion_Player_Tool_TNT_T3", r.Carrier);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheExplicitProgramTakesTheGuardValue(bool blockable)
    {
        var r = await Core().Explode("mod", At, Spec(ExplosionPath.Exact, blockable));
        Assert.True(r.Exploded);
        var cfg = HitConfigs(ExplosionPath.Exact);
        Assert.Equal(ExplosionCore.GuardProgram, Assert.Single(_w.Programs).Program);
        Assert.Equal(blockable, cfg[ExplosionCore.CanBeBlockedKey]);
        Assert.Equal([(ExplosionPath.Exact, (string?)"Explosion_Player_Tool_TNT_T3")], _w.GuardAsks);
        // the look is a show only: no hit, so no choice in its configs
        var look = Assert.Single(_w.Impacts).Configs;
        Assert.False(look.ContainsKey(ExplosionCore.CanBeBlockedKey));
        Assert.False(look.ContainsKey("SetBlockable"));
        // the guard is asked before anything spawns
        Assert.Equal(["guard", "impact"], _w.Log);
    }

    [Fact]
    public async Task AnExplicitExactBlastCannotRunAnUnqualifiedVisualCarrier()
    {
        var core = Core();
        _w.LookMissing = "no WaitTime override";
        var spec = Spec(ExplosionPath.Exact, false, new TerrainBlast(2f, TerrainStrength.Tnt));
        var refused = await core.Explode("mod", At, spec);
        Assert.Equal(TerrainRefusal.Unsupported, refused.Refusal);
        Assert.Contains("WaitTime", refused.Reason);
        Assert.Empty(_w.Programs);
        Assert.Empty(_w.Impacts);
        Assert.Empty(_w.Loads);
        Assert.Equal(0, _w.Registrations);
        Assert.True((await core.Explode("mod", At, spec with { Look = ExplosionLook.None })).Exploded);
        Assert.Single(_w.Programs);
        Assert.Single(_w.Impacts); // only the requested crater
    }

    public static TheoryData<ExplosionPath, bool?, bool, bool> Matrix()
    {
        var d = new TheoryData<ExplosionPath, bool?, bool, bool>();
        foreach (var path in new[] { ExplosionPath.Carrier, ExplosionPath.Exact })
            foreach (var choice in new bool?[] { null, true, false })
                foreach (var inputThere in new[] { true, false })
                    d.Add(path, choice, inputThere, choice is null || inputThere);
        return d;
    }

    [Theory]
    [MemberData(nameof(Matrix))]
    public async Task EachPathAndChoiceRunsOnceOrIsRefusedBeforeAnything(ExplosionPath path, bool? choice, bool inputThere, bool runs)
    {
        if (!inputThere)
        {
            _w.GuardExactMissing = "no exact input";
            _w.GuardCarrierMissing = "no carrier input";
        }
        var r = await Core().Explode("mod", At, Spec(path, choice, new TerrainBlast(2f, TerrainStrength.Tnt)));
        Assert.Equal(runs, r.Exploded);
        Assert.Equal(path, r.Path);
        if (runs)
        {
            Assert.Equal(TerrainRefusal.None, r.Refusal);
            // one hit path: the carrier's impact, or the exact program (plus its look and the crater's impacts)
            var exact = path == ExplosionPath.Exact;
            if (exact) Assert.Equal(choice.HasValue ? ExplosionCore.GuardProgram : ExplosionCore.Program, Assert.Single(_w.Programs).Program);
            else Assert.Empty(_w.Programs);
            Assert.Collection(_w.Impacts, first =>
            {
                Assert.Equal(_w.Templates["Explosion_Player_Tool_TNT_T3"], first.Template);
                if (exact) Assert.Equal(ExplosionCore.LookOnlyWait, first.Configs["WaitTime"]);
                else Assert.False(first.Configs.ContainsKey("WaitTime"));
            }, crater =>
            {
                Assert.Equal(_w.Templates[ExplosionCore.TerraformTemplate], crater.Template);
                Assert.False(crater.Configs.ContainsKey(ExplosionCore.CanBeBlockedKey));
                Assert.False(crater.Configs.ContainsKey("SetBlockable"));
            });
            Assert.Single(_w.Loads);
            Assert.NotNull(r.Terrain);
            return;
        }
        Assert.Equal(TerrainRefusal.Unsupported, r.Refusal);
        Assert.Contains(path == ExplosionPath.Exact ? "no exact input" : "no carrier input", r.Reason);
        Assert.Contains("nothing ran", r.Reason);
        // before effects: nothing spawned, no hit, no look, no crater, no zone or ground work
        Assert.Empty(_w.Impacts);
        Assert.Empty(_w.Programs);
        Assert.Null(r.Terrain);
        Assert.Empty(_w.ZoneAsks);
        Assert.Empty(_w.Loads);
        Assert.Equal(EntityId.None, r.Entity);
        Assert.Equal(EntityId.None, r.LookEntity);
        Assert.Equal(["guard"], _w.Log);
    }

    [Fact]
    public async Task AnUnsupportedChoiceCannotRegisterAProgramOrConsumeTheStepBudget()
    {
        var core = Core();
        _w.GuardExactMissing = "no instance hooks";
        for (var i = 0; i < Explosions.ExplosionsPerTick; i++)
            Assert.Equal(TerrainRefusal.Unsupported, (await core.Explode("mod", At, Spec(ExplosionPath.Exact, true))).Refusal);
        Assert.Equal(0, _w.Registrations);
        Assert.True(core.Explode("mod", At, Spec(ExplosionPath.Exact, null)).IsCompletedSuccessfully);
        Assert.Empty(_w.Ticks);
    }

    [Fact]
    public async Task TwoBlastsKeepTheirOwnValues()
    {
        var core = Core();
        await core.Explode("mod", At, Spec(ExplosionPath.Carrier, false));
        await core.Explode("mod", At, Spec(ExplosionPath.Carrier, true));
        await core.Explode("mod", At, Spec(ExplosionPath.Carrier, null));
        Assert.Equal(3, _w.Impacts.Count);
        Assert.NotSame(_w.Impacts[0].Configs, _w.Impacts[1].Configs);
        Assert.Equal(false, _w.Impacts[0].Configs[ExplosionCore.CanBeBlockedKey]);
        Assert.Equal(true, _w.Impacts[1].Configs[ExplosionCore.CanBeBlockedKey]);
        Assert.False(_w.Impacts[2].Configs.ContainsKey(ExplosionCore.CanBeBlockedKey));
        await core.Explode("mod", At, Spec(ExplosionPath.Exact, false));
        await core.Explode("mod", At, Spec(ExplosionPath.Exact, null));
        Assert.Equal(false, _w.Programs[0].Configs[ExplosionCore.CanBeBlockedKey]);
        Assert.False(_w.Programs[1].Configs.ContainsKey("SetBlockable"));
        Assert.False(_w.Programs[1].Configs.ContainsKey(ExplosionCore.CanBeBlockedKey));
    }

    [Fact]
    public async Task TheChoiceLeavesTheOwnerFiltersAndChildRulesAlone()
    {
        var owner = new EntityId(16);
        var spec = new ExplosionSpec { Radius = 3f, Owner = owner, HitsOwner = true, Targets = ExplosionTargets.Everyone, Blockable = false };
        var r = await Core().Explode("mod", At, spec);
        Assert.Equal(ExplosionPath.Exact, r.Path);  // HitsOwner still makes it exact
        var (_, _, root, cfg) = Assert.Single(_w.Programs);
        Assert.Equal(owner, root);  // attribution: the owner is the root
        Assert.Equal(true, cfg["HitsOwner"]);
        Assert.Equal(false, cfg["SkipFriends"]);
        Assert.Equal(true, cfg["HasOwner"]);
        Assert.Equal(3f, cfg["Radius"]);
        // the same blast without the choice writes the same configs except the guard input
        var w2 = new ExplosionTests.FakeWorld();
        await new ExplosionCore(w2) { Budget = new ExplosionBudget() }.Explode("mod", At, spec with { Blockable = null });
        var plain = Assert.Single(w2.Programs).Configs;
        Assert.Equal(plain.Keys.OrderBy(k => k), cfg.Keys.Except([ExplosionCore.CanBeBlockedKey]).OrderBy(k => k));
    }

    [Fact]
    public async Task AnUnavailableWorldIsStillFailedFirst()
    {
        _w.Off = "kiln.abilities is not loaded";
        var r = await Core().Explode("mod", At, Spec(ExplosionPath.Carrier, false));
        Assert.Equal(TerrainRefusal.Failed, r.Refusal);
        Assert.Empty(_w.GuardAsks);
    }

    [Fact]
    public async Task AProgramRegistrationFailureStillFailsWithoutSpawning()
    {
        _w.ProgramMissing = "refused";
        var r = await Core().Explode("mod", At, Spec(ExplosionPath.Exact, false));
        Assert.Equal(TerrainRefusal.Failed, r.Refusal);
        Assert.Single(_w.GuardAsks);
        Assert.Empty(_w.Programs);
        Assert.Empty(_w.Impacts);
    }

    [Fact]
    public void ExactGuardSlotsMustMatchTheShippedProgram()
    {
        var model = ImpactProgramModel.Decode(ExplosionProgram.Guarded.Blob);
        var slots = model.Vars.Select((v, i) => new ImpactVariable(i, v.Name, v.Config, v.Type, v.Size, v.Offset,
            v.Name == AbilitiesNative.Fnv("CanBeBlocked::value") ? "CanBeBlocked::value" : "")).ToArray();
        Assert.Null(ExplosionGuard.ExactProgram(slots));
        var choice = Abilities.FindVar(slots, "CanBeBlocked")!;
        slots[choice.Index] = choice with { Offset = choice.Offset + 1 };
        Assert.NotNull(ExplosionGuard.ExactProgram(slots));
        slots[choice.Index] = choice with { Index = choice.Index - 1 };
        Assert.NotNull(ExplosionGuard.ExactProgram(slots));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task AQueuedBlastCannotStartInTheNextHostedWorld(bool? choice)
    {
        var core = Core();
        for (var i = 0; i < Explosions.ExplosionsPerTick; i++)
            await core.Explode("mod", At, Spec(ExplosionPath.Carrier, null));
        var queued = core.Explode("mod", At, Spec(ExplosionPath.Exact, choice, new TerrainBlast(1, TerrainStrength.Tnt)));
        _w.Session++;
        _w.Advance();
        Assert.Equal(TerrainRefusal.Failed, (await queued).Refusal);
        Assert.Empty(_w.Programs);
        Assert.Empty(_w.Loads);
        Assert.Equal(Explosions.ExplosionsPerTick, _w.Impacts.Count);
        Assert.True((await core.Explode("mod", At, Spec(ExplosionPath.Exact, choice))).Exploded);
    }

    [Fact]
    public async Task WaitingForTerrainAnswersCannotDigInANewWorld()
    {
        var core = Core();
        _w.AnswersOn = false;
        var queued = core.Explode("mod", At, Spec(ExplosionPath.Carrier, true, new TerrainBlast(1, TerrainStrength.Tnt)));
        Assert.Single(_w.Impacts);
        _w.Session++;
        _w.Advance();
        var started = await queued;
        Assert.True(started.Exploded);
        Assert.Equal(TerrainRefusal.Failed, started.Terrain!.Refusal);
        Assert.Single(_w.Impacts);
    }

    [Fact]
    public async Task AQueuedChoiceThatBecomesUnsupportedDoesNotUseTheNextStepsBudget()
    {
        var core = Core();
        for (var i = 0; i < Explosions.ExplosionsPerTick; i++)
            await core.Explode("mod", At, Spec(ExplosionPath.Carrier, null));
        var invalid = core.Explode("mod", At, Spec(ExplosionPath.Carrier, true));
        var valid = Enumerable.Range(0, Explosions.ExplosionsPerTick)
            .Select(_ => core.Explode("mod", At, Spec(ExplosionPath.Carrier, null))).ToArray();
        _w.GuardCarrierMissing = "layout changed";
        _w.Advance();
        Assert.Equal(TerrainRefusal.Unsupported, (await invalid).Refusal);
        Assert.All(valid, task => Assert.True(task.IsCompletedSuccessfully));
    }

    // ------------------------------------------------------------------------------------ the pure checks ----------

    private static ImpactVariable Var(string name, int size, uint config = 0) =>
        new(0, AbilitiesNative.Fnv(name), config, 0xC894953D, size, 0, name);

    [Fact]
    public void TheNativeMustTakeTwentyFiveArguments()
    {
        Assert.Null(ExplosionGuard.Native(25));
        Assert.Contains("no applyDamage", ExplosionGuard.Native(null));
        Assert.Contains("takes 24 arguments", ExplosionGuard.Native(24));
        Assert.Equal(0xb04d0e7au, AbilitiesNative.Fnv("ApplyDamage"));
        Assert.Equal(0xae79ac62u, ExplosionCore.CanBeBlockedConfig);  // the game's id in 80a2448f (not FNV of the name)
    }

    [Fact]
    public void TheExplicitProgramNeedsTheOneByteInput()
    {
        Assert.Contains("not in this world's registry", ExplosionGuard.ExactProgram([]));
        Assert.NotNull(ExplosionGuard.ExactProgram([Var("Radius", 4), Var("CanBeBlocked", 1)]));
        Assert.Contains("CanBeBlocked", ExplosionGuard.ExactProgram([Var("Radius", 4)]));
        Assert.Contains("CanBeBlocked", ExplosionGuard.ExactProgram([Var("CanBeBlocked", 4)]));
    }

    [Fact]
    public void CarrierUsesTheSameVariableAsTheOverrideWriter()
    {
        var input = Var("CanBeBlocked::value", 1, ExplosionCore.CanBeBlockedConfig);
        Assert.Null(ExplosionGuard.CarrierProgram([input]));
        Assert.NotNull(ExplosionGuard.CarrierProgram([input with { Type = 0 }]));
        Assert.NotNull(ExplosionGuard.CarrierProgram([Var("CanBeBlocked", 1), input]));
        Assert.NotNull(ExplosionGuard.ExactProgram([input with { Type = 0 }]));
    }

    [Fact]
    public void TheCarrierProgramNeedsTheGamesCanBeBlocked()
    {
        Assert.Contains("no explosion program", ExplosionGuard.CarrierProgram([]));
        Assert.Null(ExplosionGuard.CarrierProgram([Var("Damage1", 52), Var("CanBeBlocked", 1, 0xae79ac62)]));
        Assert.NotNull(ExplosionGuard.CarrierProgram([Var("CanBeBlocked", 1, 0x12345678)]));  // another config
        Assert.NotNull(ExplosionGuard.CarrierProgram([Var("CanBeBlocked", 4, 0xae79ac62)]));  // another size
        Assert.NotNull(ExplosionGuard.CarrierProgram([Var("Other", 1, 0xae79ac62)]));         // another name
    }

    [Fact]
    public void EmbeddedProgramsEachHaveOneHitAndOnlyTheExplicitOneConnectsTheInput()
    {
        var plain = ImpactProgramModel.Decode(ExplosionProgram.Default.Blob);
        var model = ImpactProgramModel.Decode(ExplosionProgram.Guarded.Blob);
        Assert.Equal(ExplosionCore.Program, plain.Guid);
        Assert.Equal(ExplosionCore.GuardProgram, model.Guid);
        var original = Assert.Single(plain.Calls, c => c.Native == ExplosionCore.ApplyDamageHash);
        var chosen = Assert.Single(model.Calls, c => c.Native == ExplosionCore.ApplyDamageHash);
        Assert.Equal(-1, original.Args[19]);
        var connected = chosen.Args[19];
        Assert.Equal(ImpactTypes.Bool, model.Vars[connected].Type);
        Assert.False(model.Written(connected));
        Assert.Equal(AbilitiesNative.Fnv("CanBeBlocked::value"), model.Vars[connected].Name);
        Assert.Equal(original.Args.Where((_, i) => i != 19), chosen.Args.Where((_, i) => i != 19));
    }

    [Fact]
    public void AVisualMustDelayItsHitAndACrateringCarrierMustDisableItsChild()
    {
        ImpactProgramModel Model(params uint[] code) => ImpactProgramModel.Decode(SpellPreviewTests.Blob(
            ExplosionCore.CarrierProgram, [new(ImpactConfigIds.WaitTime, ImpactTypes.Time, 8),
                new(ImpactConfigIds.SpawnTemplate, 0, 16)], code));
        var model = Model(29);
        var slots = model.Vars.Select((v, i) => new ImpactVariable(i, v.Name, v.Config, v.Type, v.Size, v.Offset,
            i == 0 ? "WaitTime" : "SpawnTemplate_Pre")).ToArray();
        Assert.Null(ExplosionGuard.CarrierOverrides(slots, model, true, true));
        Assert.Null(ExplosionGuard.CarrierOverrides([slots[1]], model, false, true));
        Assert.Null(ExplosionGuard.CarrierOverrides([slots[0]], model, true, false));
        Assert.Contains("WaitTime", ExplosionGuard.CarrierOverrides([slots[1]], model, true, true));
        Assert.Contains("WaitTime", ExplosionGuard.CarrierOverrides(slots, Model(24, 0xffff0000u), true, false));
        Assert.Contains("crater", ExplosionGuard.CarrierOverrides([slots[0]], model, false, true));
        Assert.Contains("crater", ExplosionGuard.CarrierOverrides([slots[1] with { Offset = 0 }], model, false, true));
    }

    [Fact]
    public void ACarrierNeedsTheRegisteredSlotWiredToEveryHit()
    {
        var input = Var("CanBeBlocked::value", 1, ExplosionCore.CanBeBlockedConfig) with { NameHash = 0x1000 };
        uint[] Hit(int argument) =>
            [.. Enumerable.Repeat(12u, 24 - argument), 11, 0xffff0000u, .. Enumerable.Repeat(12u, argument),
                19, 1, ExplosionCore.ApplyDamageHash, 27];
        ImpactProgramModel Model(params uint[] words) => ImpactProgramModel.Decode(
            SpellPreviewTests.Blob(ExplosionCore.CarrierProgram, [new(input.ConfigId, input.Type, 1)], words));
        Assert.Null(ExplosionGuard.CarrierBinding([input], Model(Hit(19))));
        Assert.NotNull(ExplosionGuard.CarrierBinding([input], Model([.. Hit(19), .. Hit(18)])));
        Assert.NotNull(ExplosionGuard.CarrierBinding([input], Model([.. Hit(19), 24, 0xffff0000u])));
        Assert.NotNull(ExplosionGuard.CarrierBinding([input with { Offset = 1 }], Model(Hit(19))));
        Assert.NotNull(ExplosionGuard.CarrierBinding([input], null));
    }

    [Fact]
    public async Task AWaitingBlastRechecksItsInputInTheNewStep()
    {
        var core = Core();
        for (var i = 0; i < Explosions.ExplosionsPerTick; i++)
            await core.Explode("mod", At, Spec(ExplosionPath.Carrier, null));
        var waiting = core.Explode("mod", At, Spec(ExplosionPath.Carrier, true));
        Assert.False(waiting.IsCompleted);
        _w.GuardCarrierMissing = "carrier changed";
        _w.Advance();
        Assert.Equal(TerrainRefusal.Unsupported, (await waiting).Refusal);
        Assert.Equal(Explosions.ExplosionsPerTick, _w.Impacts.Count);
        Assert.Equal(2, _w.GuardAsks.Count);
    }

    [Fact]
    public void TheRowsFollowTheSideTheBasisAndTheInput()
    {
        var ok = (CapabilityState.Available, CapabilityReason.None, "");
        var pending = (CapabilityState.Pending, CapabilityReason.Session, "x");
        var off = (CapabilityState.Unavailable, CapabilityReason.ServiceMissing, "kiln.spawn is not loaded");
        Assert.Equal((CapabilityState.Unavailable, CapabilityReason.WrongSide, ExplosionGuard.JoinedText), ExplosionGuard.Decide(true, ok, true, null));
        Assert.Equal(off, ExplosionGuard.Decide(false, off, false, null));
        Assert.Equal(CapabilityState.Pending, ExplosionGuard.Decide(false, pending, false, null).State);
        Assert.Equal(CapabilityState.Pending, ExplosionGuard.Decide(false, ok, false, null).State);
        Assert.Equal((CapabilityState.Unavailable, CapabilityReason.SymbolMissing, "gone"), ExplosionGuard.Decide(false, ok, true, "gone"));
        Assert.Equal(ok, ExplosionGuard.Decide(false, ok, true, null));
    }

    [Fact]
    public void TheRowNamesAreTheDocumentedOnes()
    {
        Assert.Equal("abilities.explosion_guard.exact", Explosions.GuardExactCapability);
        Assert.Equal("abilities.explosion_guard.carrier", Explosions.GuardCarrierCapability);
        Assert.Equal(new Guid("80a2448f-945c-45f6-8fce-9b09ed61620c"), ExplosionCore.CarrierProgram);
    }
}
