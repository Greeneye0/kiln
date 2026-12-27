// SPDX-License-Identifier: MIT
// CreatureBlock.VisibilityRange (since 0.2.0-dev.33.37): validation, warning above 400 m with no upper cap, zero client
// requirement on a game body, JSON parsing, and VisibilityRangeRuntime (server/hosted apply, joined client silence,
// policy hold, game-body template GUID retry, unavailable error once, unload/hot-reload cleanup).
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

[Collection("creature visibility intents")]
public sealed class CreatureVisibilityRangeBlockTests : IDisposable
{
    private const string Mod = "vis-test";
    private readonly NpcFixtureScope _npc = new();
    private readonly Func<bool> _server = VisibilityRangeRuntime.ServerHere;
    private readonly Func<bool> _heldWas = VisibilityRangeRuntime.Held;
    private readonly Func<string, Guid?> _resolve = VisibilityRangeRuntime.ResolveTemplateGuid;
    private readonly Action<ModBlocks, Guid, float> _set = VisibilityRangeRuntime.Set;
    private readonly Action<ulong, Guid> _clear = VisibilityRangeRuntime.Clear;
    private readonly Func<Action<ulong>, IDisposable?> _tick = VisibilityRangeRuntime.AddTick;

    private bool _held;
    private Guid? _resolvedGuid;
    private Action<ModBlocks, Guid, float>? _setOverride;
    private readonly List<(string Mod, ulong Owner, Guid Template, float Range)> _sets = [];
    private readonly List<(ulong Owner, Guid Template)> _clears = [];
    private int _ticks;

    public CreatureVisibilityRangeBlockTests()
    {
        VisibilityRangeRuntime.Reset();
        VisibilityRangeRuntime.ServerHere = () => true;
        VisibilityRangeRuntime.Held = () => _held;
        VisibilityRangeRuntime.ResolveTemplateGuid = _ => _resolvedGuid;
        VisibilityRangeRuntime.Set = (mod, tpl, range) =>
        {
            _sets.Add((mod.Id, mod.Owner, tpl, range));
            _setOverride?.Invoke(mod, tpl, range);
        };
        VisibilityRangeRuntime.Clear = (owner, tpl) => _clears.Add((owner, tpl));
        VisibilityRangeRuntime.AddTick = _ => { _ticks++; return new NoTick(); };
    }

    public void Dispose()
    {
        VisibilityRangeRuntime.Reset();
        (VisibilityRangeRuntime.ServerHere, VisibilityRangeRuntime.Held, VisibilityRangeRuntime.ResolveTemplateGuid,
         VisibilityRangeRuntime.Set, VisibilityRangeRuntime.Clear, VisibilityRangeRuntime.AddTick) =
            (_server, _heldWas, _resolve, _set, _clear, _tick);
        _npc.Dispose();
    }

    private sealed class NoTick : IDisposable { public void Dispose() { } }

    private static ModBlocks NewMod(string id = Mod, ulong owner = 9) => new(id, owner) { ManifestClients = "none" };
    private static CreatureBlock Vukah(double? vr) => new() { Body = Bodies.Vukah, VisibilityRange = vr };

    [Fact]
    public void Validation_warning_without_cap_and_game_body_clients_none()
    {
        var mod = NewMod();
        var lowered = Compiler.Lower(mod, "far-vukah", Vukah(350)).Low;
        Assert.Equal(350.0, (double)lowered.Json["creature"]!["visibilityRange"]!);
        Assert.Equal("none", (string)lowered.Json["creature"]!["clients"]!);
        Assert.Empty(mod.Warnings);
        Assert.Equal(0, VisibilityRangeRuntime.Waiting);  // lowering alone registers no runtime intent

        // 0 and null: valid, no warning, no intent even after commit
        var modZero = NewMod("vis-zero");
        var lowZero = Compiler.Lower(modZero, "normal-vukah", Vukah(0)).Low;
        Assert.Equal(0.0, (double)lowZero.Json["creature"]!["visibilityRange"]!);
        Compiler.Define(modZero, "normal-vukah", Vukah(0));
        Compiler.Define(modZero, "unset-vukah", Vukah(null));
        Assert.Equal(0, VisibilityRangeRuntime.Waiting);
        Assert.Empty(modZero.Warnings);

        // Above 400 m: warns once at commit and runs as written (no cap of Kiln's own!)
        var modBig = NewMod("vis-big");
        var lowBig = Compiler.Lower(modBig, "sky-vukah", Vukah(1200)).Low;
        Assert.Equal(1200.0, (double)lowBig.Json["creature"]!["visibilityRange"]!);
        Compiler.Define(modBig, "sky-vukah", Vukah(1200));
        Assert.Contains(modBig.Warnings, w => w.Contains("visibilityRange", StringComparison.Ordinal) && w.Contains("400", StringComparison.Ordinal));
        VisibilityRangeRuntime.Forget(modBig);

        // Negative, NaN, Infinity, float-overflow refused
        foreach (var bad in new[] { -1.0, -0.001, double.NaN, double.PositiveInfinity, 1e300 })
            Assert.Equal("visibilityRange", Assert.Throws<BlockError>(() => Compiler.Lower(NewMod(), "bad", Vukah(bad))).Field);

        // JSON parsing round-trip
        var parsed = BlockJson.Parse<CreatureBlock>("""{ "body": "vukah", "visibilityRange": 350 }""");
        Assert.Equal(350.0, parsed.VisibilityRange);
    }

    [Fact]
    public void Commit_schedules_intent_for_game_body_and_resolves_template_guid()
    {
        var g = Guid.Parse("d5d05217-52dc-467a-9192-26b4f661d8d9");
        var mod = NewMod();
        Compiler.Define(mod, "far-vukah", Vukah(350));
        Assert.Equal(1, VisibilityRangeRuntime.Waiting);
        Assert.Equal(1, _ticks);

        // Template not resolved yet -> retries cleanly without error
        VisibilityRangeRuntime.Step(2);   // wrong step
        Assert.Empty(_sets);
        VisibilityRangeRuntime.Step(1);
        Assert.Empty(_sets);
        Assert.Equal(1, VisibilityRangeRuntime.Waiting);
        Assert.Empty(mod.Errors);

        // Template resolves -> sets once and finishes
        _resolvedGuid = g;
        VisibilityRangeRuntime.Step(26);
        Assert.Equal([(Mod, 9ul, g, 350f)], _sets);
        Assert.Equal(0, VisibilityRangeRuntime.Waiting);
        VisibilityRangeRuntime.Step(51);
        Assert.Single(_sets);
    }

    [Fact]
    public void Joined_client_is_silent_and_hosting_later_applies()
    {
        var g = Guid.NewGuid();
        var mod = NewMod();
        VisibilityRangeRuntime.ServerHere = () => false;
        VisibilityRangeRuntime.Add(mod, "sky", g, "mod.sky", 350f);
        for (ulong s = 1; s < 200; s += 25) VisibilityRangeRuntime.Step(s);
        Assert.Empty(_sets);
        Assert.Empty(mod.Errors);

        VisibilityRangeRuntime.ServerHere = () => true;
        VisibilityRangeRuntime.Step(201);
        Assert.Equal([(Mod, 9ul, g, 350f)], _sets);
        Assert.Equal(0, VisibilityRangeRuntime.Waiting);
    }

    [Fact]
    public void Held_row_waits_without_error_and_unavailable_reports_once()
    {
        var g1 = Guid.NewGuid();
        var g2 = Guid.NewGuid();
        var mod = NewMod();
        _held = true;
        VisibilityRangeRuntime.Add(mod, "held-vukah", g1, "mod.held", 300f);
        VisibilityRangeRuntime.Step(1);
        Assert.Empty(_sets);
        Assert.Empty(mod.Errors);
        Assert.Equal(1, VisibilityRangeRuntime.Waiting);

        _held = false;
        VisibilityRangeRuntime.Step(26);
        Assert.Single(_sets);
        Assert.Equal(0, VisibilityRangeRuntime.Waiting);

        _setOverride = (_, _, _) => throw new KilnUnavailableException("world.relevance_range", "hook failed");
        VisibilityRangeRuntime.Add(mod, "off-vukah", g2, "mod.off", 300f);
        VisibilityRangeRuntime.Step(51);
        VisibilityRangeRuntime.Step(76);
        var err = Assert.Single(mod.Errors);
        Assert.Contains("off-vukah", err);
        Assert.Contains("world.relevance_range", err);
        Assert.True(mod.ReportDirty);
        Assert.Equal(0, VisibilityRangeRuntime.Waiting);
    }

    [Fact]
    public void Mod_unload_and_reset_clear_only_that_mods_layers()
    {
        var (a, b) = (NewMod("mod-a", 11), NewMod("mod-b", 22));
        var (ga, gb) = (Guid.NewGuid(), Guid.NewGuid());
        VisibilityRangeRuntime.Add(a, "a-vukah", ga, "mod-a.vukah", 350f);
        VisibilityRangeRuntime.Add(b, "b-vukah", gb, "mod-b.vukah", 400f);
        VisibilityRangeRuntime.Step(1);
        Assert.Equal(2, _sets.Count);

        a.Reset();  // ModBlocks.Reset calls VisibilityRangeRuntime.Forget(a)
        Assert.Equal([(11ul, ga)], _clears);

        // Hot reload of mod-a applies fresh layer under new owner
        var a2 = NewMod("mod-a", 33);
        VisibilityRangeRuntime.Add(a2, "a-vukah", ga, "mod-a.vukah", 280f);
        VisibilityRangeRuntime.Step(26);
        Assert.Equal(("mod-a", 33ul, ga, 280f), _sets[^1]);
    }
}
