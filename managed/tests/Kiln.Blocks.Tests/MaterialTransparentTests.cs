// SPDX-License-Identifier: MIT
// MaterialKind.Transparent: one contract from C# and from blocks/*.json. Both reach the builder as the same JSON, and the checks here are the builder's in its words, so a
// dedicated server (no builder, no renderer) refuses the same blocks a client does. The builder's side: tools/vfxcook/tests/test_material.py Transparent.
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

public sealed class MaterialTransparentTests
{
    private static readonly MaterialBlock Glass = new() { Kind = MaterialKind.Transparent, Tint = "#80c0ff", Shader = "fx/glass.spv", ShaderConstants = [1.5f, -2f] };

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void Data_handles_follow_the_first_material_served_by_native_boot(bool gridFirst, bool early)
    {
        using var dir = new TemporaryBlocks();
        const string grid = """{"materials":{"veil":{"kind":"transparent","shader":"veil.spv","was":"pane"}}}""";
        const string pbr = """{"materials":{"veil":{"kind":"metal"},"grip":{}}}""";
        dir.Write("a.JsOn", gridFirst ? grid : pbr);
        dir.Write("z.json", gridFirst ? pbr : grid);
        dir.Write("m.json", """{"vfx":{"mist":{"particles":[{"burst":1,"material":"veil"}]}}}""");
        var mod = new ModBlocks("glassworks", 1);
        BlockJson.Read(mod, dir.Root);
        var first = early ? mod.Pending["veil"]() : null;
        var attempted = 0;
        BlockJson.LoadMod(mod, dir.Root, (_, _) => attempted++);
        Assert.Equal(4, attempted);
        if (gridFirst) Assert.Contains("particles[0].material", Assert.Single(mod.Errors));
        else Assert.Empty(mod.Errors);
        Assert.Equal(!gridFirst, mod.Handles.ContainsKey("mist"));
        var h = Assert.IsType<MaterialBlockHandle>(mod.Handles["veil"]);
        Assert.Equal(BlockIds.Derive(mod.Id, "material", gridFirst ? "pane" : "veil"), h.Guid);
        Assert.Equal(gridFirst ? MaterialKind.Transparent : MaterialKind.Metal, h.Block.Kind);
        if (early) Assert.Same(first, h);
        Assert.Contains("grip", mod.Handles.Keys);
    }

    [Fact]
    public void A_bad_surface_cannot_hide_a_later_valid_material_or_taint_a_retry()
    {
        using var dir = new TemporaryBlocks();
        dir.Write("a.json", """{"materials":{"veil":{"kind":"transparent"},"bad":{"kind":"transparent","shader":"a.spv","albedo":"a.png"},"broken":{"kind":"transparent","shader":42}}}""");
        dir.Write("b.json", """{"materials":{"veil":{"kind":"metal"}}}""");
        var mod = new ModBlocks("glassworks", 1);
        BlockJson.LoadMod(mod, dir.Root);
        Assert.Equal(3, mod.Errors.Count);
        Assert.Equal(MaterialKind.Metal, Assert.IsType<MaterialBlockHandle>(mod.Handles["veil"]).Block.Kind);
        Assert.Empty(mod.VfxRaw);
    }

    [Theory]
    [InlineData("0.json", true)]
    [InlineData("m.json", true)]
    [InlineData("0.json", false)]
    [InlineData("m.json", false)]
    public void Particles_follow_the_first_valid_material_even_before_it_compiles(string particle, bool grid)
    {
        using var dir = new TemporaryBlocks();
        dir.Write("a.json", grid ? """{"materials":{"veil":{"kind":"metal","roughness":2}}}"""
                                 : """{"materials":{"veil":{"kind":"transparent"}}}""");
        dir.Write(particle, """{"vfx":{"mist":{"particles":[{"burst":1,"material":"veil"}]}}}""");
        dir.Write("z.json", grid ? """{"materials":{"veil":{"kind":"transparent","shader":"veil.spv"}}}"""
                                 : """{"materials":{"veil":{"kind":"metal"}}}""");
        var mod = new ModBlocks("glassworks", 1);
        BlockJson.Read(mod, dir.Root);
        Assert.Empty(mod.Handles);
        var forward = BlockJson.IsTransparentMaterial(mod, "veil");
        BlockJson.LoadMod(mod, dir.Root);
        Assert.Equal(!grid, mod.Handles.ContainsKey("mist"));
        Assert.Equal(grid, mod.Errors.Any(e => e.Contains("particles[0].material", StringComparison.Ordinal)));
        Assert.Equal(grid ? 2 : 1, mod.Errors.Count);
        Assert.Equal(grid, forward);
        Assert.Equal(grid ? MaterialKind.Transparent : MaterialKind.Metal, Assert.IsType<MaterialBlockHandle>(mod.Handles["veil"]).Block.Kind);
        Assert.Empty(mod.Pending);
        Assert.Empty(mod.VfxRaw);
    }

    [Fact]
    public void A_repeated_json_key_uses_the_last_value_in_that_file_before_file_precedence()
    {
        using var dir = new TemporaryBlocks();
        dir.Write("a.json", """{"materials":{"veil":{"kind":"transparent","shader":"veil.spv","was":"pane"},"veil":{"kind":"metal"}}}""");
        dir.Write("z.json", """{"materials":{"veil":{"kind":"transparent","shader":"another.spv"}}}""");
        var mod = new ModBlocks("glassworks", 1);
        BlockJson.Read(mod, dir.Root);
        var first = mod.Pending["veil"]();
        BlockJson.LoadMod(mod, dir.Root);
        Assert.Empty(mod.Errors);
        Assert.Same(first, mod.Handles["veil"]);
        Assert.Equal(MaterialKind.Metal, Assert.IsType<MaterialBlockHandle>(first).Block.Kind);
        Assert.Equal(BlockIds.Derive(mod.Id, "material", "veil"), first.Guid);
    }

    [Theory]
    [InlineData("""{"materials":{"pane":{}},"materials":{"veil":{"kind":"transparent","was":"pane","shader":"veil.spv"}}}""")]
    [InlineData("""{"materials":{"veil":{"kind":"transparent","was":"pane","shader":null,"shader":"veil.spv"}}}""")]
    [InlineData("""{"materials":{"veil":{"kind":"transparent","was":"pane","shader":false,"shader":"veil.spv"}}}""")]
    public void Repeated_material_sections_and_fields_use_the_same_last_values_as_boot(string json)
    {
        using var dir = new TemporaryBlocks();
        dir.Write("a.json", """{"vfx":{"mist":{"particles":[{"burst":1,"material":"veil"}]}}}""");
        dir.Write("b.json", json);
        dir.Write("c.json", """{"materials":{"veil":{"kind":"metal"}}}""");
        var mod = new ModBlocks("glassworks", 1);
        BlockJson.Read(mod, dir.Root);
        Assert.True(BlockJson.IsTransparentMaterial(mod, "veil"));
        var early = Assert.IsType<MaterialBlockHandle>(mod.Pending["veil"]());
        var attempted = 0;
        BlockJson.LoadMod(mod, dir.Root, (_, _) => attempted++);
        Assert.Equal(BlockJson.CountEntries(dir.Root), (ulong)attempted);
        Assert.DoesNotContain("pane", mod.Handles.Keys);
        Assert.Same(early, mod.Handles["veil"]);
        Assert.Equal(BlockIds.Derive(mod.Id, "material", "pane"), early.Guid);
        Assert.DoesNotContain("mist", mod.Handles.Keys);
        Assert.Contains("particles[0].material", Assert.Single(mod.Errors));
        Assert.Empty(mod.Pending);
    }

    [Theory]
    [InlineData("""{"format":2,"materials":{"veil":{"kind":"metal"}}}""")]
    [InlineData("""{"materials":{"veil":{"kind":"metal","shader":null}}}""")]
    [InlineData("""{"materials":{"veil":{"kind":"Transparent","shader":"wrong.spv"}}}""")]
    [InlineData("""{"materials":{"veil":{"kind":"transparent","shader":"wrong.spv","shaderConstants":[1e39]}}}""")]
    [InlineData("""{"materials":{"veil":{"was":""}}}""")]
    [InlineData("""{"materials":{"veil":{"uvScale":[1,1000001]}}}""")]
    public void A_lookup_before_the_data_pass_skips_the_same_rejected_definition_as_boot(string invalid)
    {
        using var dir = new TemporaryBlocks();
        dir.Write("a.json", invalid);
        dir.Write("z.json", """{"materials":{"veil":{"kind":"transparent","shader":"veil.spv","was":"pane"}}}""");
        var mod = new ModBlocks("glassworks", 1);
        BlockJson.Read(mod, dir.Root);
        Assert.Empty(mod.Handles);
        Assert.True(BlockJson.IsTransparentMaterial(mod, "veil"));
        var early = Assert.IsType<MaterialBlockHandle>(mod.Pending["veil"]());
        Assert.Equal("veil.spv", early.Block.Shader);
        Assert.Equal(BlockIds.Derive(mod.Id, "material", "pane"), early.Guid);
        BlockJson.LoadMod(mod, dir.Root);
        Assert.Same(early, mod.Handles["veil"]);
        Assert.Contains("a.json", Assert.Single(mod.Errors));
        Assert.Empty(mod.Pending);
    }

    // What every reader of a mod's materials is held to; a file of blocks/generated is the game start's own, and not read here.
    private static readonly JsonObject Shared = JsonNode.Parse(File.ReadAllText(Path.Combine(BlockRangeTests.Repo(), "schema/fixtures/material-readers.json")))!.AsObject();
    public static TheoryData<string> SharedCases() => new(Shared["cases"]!.AsArray().Select(c => (string)c!["say"]!));

    [Theory]
    [MemberData(nameof(SharedCases))]
    public void A_mods_materials_mean_what_the_games_start_makes_of_them(string say)
    {
        var c = Shared["cases"]!.AsArray().Single(x => (string)x!["say"]! == say)!;
        using var dir = new TemporaryBlocks();
        foreach (var (file, text) in c["files"]!.AsObject())
            if (!file.Contains('/')) dir.Write(file, (string)text!);
        var mod = new ModBlocks((string)Shared["mod"]!, 1);
        BlockJson.Read(mod, dir.Root);
        var served = c["serves"]!.AsObject().Where(x => c["files"]!.AsObject().Any(f => !f.Key.Contains('/') && ((string)f.Value!).Contains($"\"{x.Key}\""))).ToArray();
        Assert.NotEmpty(served);
        foreach (var (name, m) in served) Assert.Equal((string)m!["effect"]! == "Grid", BlockJson.IsTransparentMaterial(mod, name));
        BlockJson.LoadMod(mod, dir.Root);
        foreach (var (name, m) in served)
        {
            var id = (string)m!["id"]!;
            var h = Assert.IsType<MaterialBlockHandle>(mod.Handles[name]);
            Assert.Equal((string)m["effect"]! == "Grid", h.Block.Kind == MaterialKind.Transparent);
            Assert.Equal(id == (string)Shared["gameMaterial"]! ? Guid.Parse(id) : BlockIds.Derive(mod.Id, "material", id), h.Guid);
        }
        // a name the start refuses for its id may still have a handle here; no other name may
        var refused = c["refused"]?.AsArray().Select(n => (string)n!) ?? [];
        Assert.Equal(served.Select(x => x.Key).Order(StringComparer.Ordinal), mod.Handles.Keys.Except(refused).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("""{"width":false,"width":0.1}""", false)]
    [InlineData("""{"color":null}""", true)]
    public void Nested_material_fields_select_the_same_particle_source_as_boot(string dissolve, bool grid)
    {
        using var dir = new TemporaryBlocks();
        dir.Write("0.json", """{"vfx":{"mist":{"particles":[{"burst":1,"material":"veil"}]}}}""");
        dir.Write("a.json", """{"materials":{"veil":{"kind":"metal","dissolve":DISSOLVE}}}""".Replace("DISSOLVE", dissolve, StringComparison.Ordinal));
        dir.Write("z.json", """{"materials":{"veil":{"kind":"transparent","shader":"veil.spv","was":"pane"}}}""");
        var mod = new ModBlocks("glassworks", 1);
        BlockJson.Read(mod, dir.Root);
        Assert.Equal(grid, BlockJson.IsTransparentMaterial(mod, "veil"));
        var first = Assert.IsType<MaterialBlockHandle>(mod.Pending["veil"]());
        BlockJson.LoadMod(mod, dir.Root);
        Assert.Same(first, mod.Handles["veil"]);
        Assert.Equal(BlockIds.Derive(mod.Id, "material", grid ? "pane" : "veil"), first.Guid);
        Assert.Equal(!grid, mod.Handles.ContainsKey("mist"));
        Assert.Equal(grid ? 2 : 0, mod.Errors.Count);
        Assert.Empty(mod.VfxRaw);
    }

    [Fact]
    public void A_rejected_alias_cannot_hide_the_later_grid_from_an_early_particle()
    {
        using var dir = new TemporaryBlocks();
        dir.Write("0.json", """{"vfx":{"mist":{"particles":[{"burst":1,"material":"veil"}]}}}""");
        dir.Write("a.json", """{"materials":{"steel":{"kind":"metal"},"veil":{"was":"steel"}}}""");
        dir.Write("z.json", """{"materials":{"veil":{"kind":"transparent","shader":"veil.spv"}}}""");
        var mod = new ModBlocks("glassworks", 1);
        BlockJson.Read(mod, dir.Root);
        Assert.True(BlockJson.IsTransparentMaterial(mod, "veil"));
        Assert.Empty(mod.Handles);
        BlockJson.LoadMod(mod, dir.Root);
        Assert.Equal(2, mod.Errors.Count);
        Assert.DoesNotContain("mist", mod.Handles.Keys);
        Assert.Equal(MaterialKind.Metal, Assert.IsType<MaterialBlockHandle>(mod.Handles["steel"]).Block.Kind);
        Assert.Equal(MaterialKind.Transparent, Assert.IsType<MaterialBlockHandle>(mod.Handles["veil"]).Block.Kind);
        Assert.NotEqual(mod.Handles["steel"].Guid, mod.Handles["veil"].Guid);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_code_alias_cannot_take_an_authored_id_while_its_handle_is_pending(bool dataGrid)
    {
        using var dir = new TemporaryBlocks();
        dir.Write("a.json", dataGrid
            ? """{"materials":{"first":{"kind":"transparent","was":"pane","shader":"first.spv"}}}"""
            : """{"materials":{"first":{"kind":"metal","was":"pane"}}}""");
        var mod = new ModBlocks("glassworks", 1);
        BlockJson.Read(mod, dir.Root); // Blocks.CallerMod reads the data files before OnLoad defines the code block.
        var code = (dataGrid ? new MaterialBlock { Kind = MaterialKind.Metal } : Glass) with { Was = "pane" };
        var error = Assert.Throws<BlockError>(() => Compiler.Define(mod, "second", code));
        Assert.Equal("was", error.Field);
        Assert.Contains("first", error.Message);
        Assert.Empty(mod.Handles);
        BlockJson.LoadMod(mod, dir.Root);
        Assert.Empty(mod.Errors);
        Assert.Equal(BlockIds.Derive(mod.Id, "material", "pane"), mod.Handles["first"].Guid);
        Assert.DoesNotContain("second", mod.Handles.Keys);
    }

    [Fact]
    public void A_pending_claim_ends_with_its_load_and_a_rejected_definition_makes_no_claim()
    {
        using var dir = new TemporaryBlocks();
        dir.Write("a.json", """{"materials":{"first":{"was":"pane","roughness":false,"roughness":0.5}}}""");
        var mod = new ModBlocks("glass-claim", 1);
        BlockJson.Read(mod, dir.Root);
        var code = Glass with { Was = "pane" };
        Assert.Throws<BlockError>(() => Compiler.Define(mod, "second", code));
        Assert.Empty(mod.Handles);
        mod.Reset();
        dir.Write("a.json", """{"materials":{"first":{"was":"pane","roughness":2}}}""");
        BlockJson.Read(mod, dir.Root);
        Compiler.Define(mod, "second", code);
        BlockJson.LoadMod(mod, dir.Root);
        Assert.Contains("roughness", Assert.Single(mod.Errors));
        Assert.Equal(BlockIds.Derive(mod.Id, "material", "pane"), mod.Handles["second"].Guid);
        Assert.DoesNotContain("first", mod.Handles.Keys);
    }

    [Fact]
    public void An_ignored_ordinary_duplicate_cannot_take_the_grid_id_from_another_name()
    {
        using var dir = new TemporaryBlocks();
        dir.Write("a.json", """{"materials":{"steel":{"kind":"metal"}}}""");
        dir.Write("b.json", """{"materials":{"steel":{"kind":"cloth","was":"pane"}}}""");
        dir.Write("c.json", """{"materials":{"veil":{"kind":"transparent","was":"pane","shader":"veil.spv"}}}""");
        dir.Write("d.json", """{"vfx":{"mist":{"particles":[{"burst":1,"material":"veil"}]}}}""");
        var mod = new ModBlocks("glassworks", 1);
        BlockJson.Read(mod, dir.Root);
        var early = Assert.IsType<MaterialBlockHandle>(mod.Pending["steel"]());
        BlockJson.LoadMod(mod, dir.Root);
        Assert.Equal(BlockIds.Derive(mod.Id, "material", "steel"), early.Guid);
        Assert.Same(early, mod.Handles["steel"]);
        Assert.Equal(BlockIds.Derive(mod.Id, "material", "pane"), mod.Handles["veil"].Guid);
        Assert.DoesNotContain("mist", mod.Handles.Keys);
        Assert.Contains("particles[0].material", Assert.Single(mod.Errors));
    }

    [Fact]
    public void Looking_up_an_alias_first_does_not_displace_the_original_id_owner()
    {
        using var dir = new TemporaryBlocks();
        dir.Write("a.json", """{"materials":{"steel":{"kind":"metal"},"veil":{"kind":"transparent","was":"steel","shader":"veil.spv"}}}""");
        var mod = new ModBlocks("glassworks", 1);
        BlockJson.Read(mod, dir.Root);
        Assert.False(BlockJson.IsTransparentMaterial(mod, "veil"));
        Assert.False(mod.Pending.ContainsKey("veil"));
        BlockJson.LoadMod(mod, dir.Root);
        Assert.Equal(MaterialKind.Metal, Assert.IsType<MaterialBlockHandle>(mod.Handles["steel"]).Block.Kind);
        Assert.DoesNotContain("veil", mod.Handles.Keys);
        Assert.Contains("id", Assert.Single(mod.Errors));
    }

    [Theory]
    [InlineData("\"Transparent\"")]
    [InlineData("7")]
    public void A_noncanonical_grid_does_not_replace_the_particle_material_after_lookup(string kind)
    {
        using var dir = new TemporaryBlocks();
        dir.Write("a.json", """{"materials":{"veil":{"kind":"metal"}}}""");
        dir.Write("b.json", """{"materials":{"veil":{"kind":KIND,"shader":"veil.spv"}}}""".Replace("KIND", kind, StringComparison.Ordinal));
        dir.Write("c.json", """{"vfx":{"mist":{"particles":[{"burst":1,"material":"veil"}]}}}""");
        var mod = new ModBlocks("glassworks", 1);
        BlockJson.Read(mod, dir.Root);
        Assert.False(BlockJson.IsTransparentMaterial(mod, "veil"));
        BlockJson.LoadMod(mod, dir.Root);
        Assert.Equal(MaterialKind.Metal, Assert.IsType<MaterialBlockHandle>(mod.Handles["veil"]).Block.Kind);
        Assert.Contains("mist", mod.Handles.Keys);
    }

    [Fact]
    public void An_unreadable_old_name_does_not_stop_other_blocks_from_loading()
    {
        using var dir = new TemporaryBlocks();
        dir.Write("a.json", """{"materials":{"broken":{"kind":"transparent","shader":"bad.spv","was":"\ud800"}}}""");
        dir.Write("b.json", """{"materials":{"veil":{"kind":"transparent","shader":"veil.spv"}}}""");
        var mod = new ModBlocks("glassworks", 1);
        BlockJson.LoadMod(mod, dir.Root);
        Assert.Contains("broken", Assert.Single(mod.Errors));
        Assert.Contains("veil", mod.Handles.Keys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Ordinary_material_redefinition_keeps_the_existing_pending_and_data_order(bool unrelatedGrid)
    {
        using var dir = new TemporaryBlocks();
        dir.Write("a.json", """{"materials":{"veil":{"kind":"metal"}}}""");
        if (unrelatedGrid) dir.Write("b.json", """{"materials":{"window":{"kind":"transparent","shader":"window.spv"}}}""");
        dir.Write("z.json", """{"materials":{"veil":{"kind":"cloth","shader":null}}}""");
        var mod = new ModBlocks("glassworks", 1);
        BlockJson.Read(mod, dir.Root);
        Assert.False(BlockJson.IsTransparentMaterial(mod, "veil"));
        Assert.Equal(unrelatedGrid ? 3 : 2, BlockJson.LoadMod(mod, dir.Root));
        Assert.Empty(mod.Errors);
        var last = Assert.IsType<MaterialBlockHandle>(mod.Handles["veil"]);
        Assert.Equal(MaterialKind.Cloth, last.Block.Kind);
        Assert.Null(last.Block.Shader);
    }

    [Fact]
    public void The_builder_receives_the_corrected_code_after_a_failed_data_block()
    {
        using var dir = new TemporaryBlocks();
        dir.Write("a.json", """{"materials":{"pane":{"kind":"transparent","shader":"veil.spv"},"bad":{"kind":"transparent"}},"vfx":{"mist":{"particles":[{"burst":1,"material":"pane"}]}}}""");
        var mod = new ModBlocks("glass-retry", 1);
        BlockJson.LoadMod(mod, dir.Root);
        Assert.Equal(2, mod.Errors.Count);
        var previous = VfxNative.Baking;
        try
        {
            VfxNative.Baking = true;
            var metal = new MaterialBlock { Kind = MaterialKind.Metal };
            var mist = new VfxBlock { Particles = [new ParticleBlock { Burst = 2 }] };
            Compiler.Lower(mod, "bad", metal);
            Compiler.Lower(mod, "mist", mist);
            var sent = VfxNative.BakedOf(mod.Id);
            Assert.True(JsonNode.DeepEquals(Compiler.MaterialDefinition(metal), sent["materials"]["bad"]));
            Assert.True(JsonNode.DeepEquals(Compiler.VfxDefinition(mist), sent["vfx"]["mist"]));
        }
        finally
        {
            VfxNative.Baking = previous;
            VfxNative.ForgetBaked(mod.Id);
        }
    }

    [Fact]
    public void Checking_a_particle_does_not_register_a_later_material()
    {
        using var dir = new TemporaryBlocks();
        dir.Write("data.json", """{"materials":{"veil":{"kind":"transparent","shader":"veil.spv"},"grip":{}}}""");
        var mod = new ModBlocks("glassworks", 1);
        BlockJson.Read(mod, dir.Root);
        try
        {
            static VfxBlock Sprite(string name) => new() { Particles = [new ParticleBlock { Burst = 1, Material = name }] };
            Compiler.Lower(mod, "dust", Sprite("grip"));
            Assert.Throws<BlockError>(() => Compiler.Lower(mod, "mist", Sprite("veil")));
            Assert.Empty(mod.Handles);
        }
        finally { BlockJson.Unloaded(mod); }
    }

    [Fact]
    public void A_particle_cannot_take_a_transparent_material_even_without_a_renderer()
    {
        var mod = new ModBlocks("glassworks", 1);
        var pane = (MaterialBlockHandle)Compiler.Define(mod, "pane", Glass);
        var bad = new VfxBlock { Particles = [new ParticleBlock { Burst = 1, Material = pane }] };
        var e = Assert.Throws<BlockError>(() => Compiler.Define(mod, "mist", bad));
        Assert.Equal("particles[0].material", e.Field);
        Assert.Contains("transparent", e.Problem);
        Assert.DoesNotContain("mist", mod.Handles.Keys);
        Compiler.Define(mod, "pane", new MaterialBlock());
        Compiler.Define(mod, "mist", bad);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_particle_cannot_take_a_data_surface_in_either_file_order(bool gridFirst)
    {
        using var dir = new TemporaryBlocks();
        dir.Write(gridFirst ? "a.json" : "z.json", """{"materials":{"pane":{"kind":"transparent","shader":"veil.spv"},"grip":{}}}""");
        dir.Write("m.json", """{"vfx":{"mist":{"particles":[{"burst":1,"material":"pane"}]},"dust":{"particles":[{"burst":1,"material":"grip"}]}}}""");
        var mod = new ModBlocks("glassworks", 1);
        BlockJson.LoadMod(mod, dir.Root);
        Assert.Contains("particles[0].material", Assert.Single(mod.Errors));
        Assert.DoesNotContain("mist", mod.Handles.Keys);
        Assert.Contains("dust", mod.Handles.Keys);
        Assert.Contains("pane", mod.Handles.Keys);
        Assert.Empty(mod.VfxRaw); // rejected JSON must not replace a corrected code definition
    }

    private sealed class TemporaryBlocks : IDisposable
    {
        internal string Root { get; } = Directory.CreateTempSubdirectory("glass-").FullName;
        internal void Write(string file, string data)
        {
            var blocks = Directory.CreateDirectory(Path.Combine(Root, "blocks"));
            File.WriteAllText(Path.Combine(blocks.FullName, file), data);
        }
        public void Dispose() => Directory.Delete(Root, true);
    }

    [Fact]
    public void The_kinds_keep_their_numbers_and_transparent_comes_last()
    {
        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7], Enum.GetValues<MaterialKind>().Select(k => (int)k));
        Assert.Equal(7, (int)MaterialKind.Transparent);
        Assert.Equal(6, (int)MaterialKind.Dithered);
    }

    [Fact]
    public void It_reaches_the_builder_as_its_json()
    {
        var d = Compiler.MaterialDefinition(Glass);
        Assert.Equal("""{"kind":"transparent","tint":"#80c0ff","shader":"fx/glass.spv","shaderConstants":[1.5,-2]}""", d.ToJsonString());
    }

    [Fact]
    public void A_data_file_and_code_give_the_builder_the_same_block()
    {
        var parsed = BlockJson.Parse<MaterialBlock>("""{"kind":"transparent","tint":"#80c0ff","shader":"fx/glass.spv","shaderConstants":[1.5,-2]}""");
        Assert.Equal(MaterialKind.Transparent, parsed.Kind);
        Assert.Equal([1.5f, -2f], parsed.ShaderConstants);
        Assert.True(JsonNode.DeepEquals(Compiler.MaterialDefinition(Glass), Compiler.MaterialDefinition(parsed)));
    }

    [Fact]
    public void It_takes_a_material_id_and_no_more_without_a_builder()
    {
        var mod = new ModBlocks("glassworks", 1);
        var (h, low, _) = Compiler.Lower(mod, "veil", Glass);
        Assert.Equal(BlockIds.Derive("glassworks", "material", "veil"), h.Guid);
        Assert.Equal("transparent", low.Json["definition"]!["kind"]!.GetValue<string>());
        // A renamed block keeps its id, as every material does.
        var (renamed, _, _) = Compiler.Lower(mod, "shroud", Glass with { Was = "veil" });
        Assert.Equal(h.Guid, renamed.Guid);
    }

    [Fact]
    public void A_surface_cannot_share_a_live_material_id_with_another_block()
    {
        foreach (var first in new[] { Glass, new MaterialBlock() })
        {
            var mod = new ModBlocks("glassworks", 1);
            var original = Compiler.Define(mod, "pane", first);
            Assert.Equal(original.Guid, Compiler.Define(mod, "pane", first).Guid);
            var conflict = Assert.Throws<BlockError>(() => Compiler.Define(mod, "veil", Glass with { Was = "pane" }));
            Assert.Equal("was", conflict.Field);
            Assert.Contains("pane", conflict.Problem);
            Assert.False(mod.Handles.ContainsKey("veil"));
        }
        var renamed = new ModBlocks("glassworks", 1);
        Compiler.Define(renamed, "veil", Glass with { Was = "pane" });
        Assert.Throws<BlockError>(() => Compiler.Define(renamed, "pane", new MaterialBlock()));
    }

    [Fact]
    public void Without_a_shader_it_says_so()
    {
        var e = Assert.Throws<BlockError>(() => Compiler.Lower(new ModBlocks("glassworks", 1), "bad", Glass with { Shader = null }));
        Assert.Equal("shader", e.Field);
        Assert.Contains("a transparent material needs one", e.Problem);
    }

    public static TheoryData<MaterialBlock, string, string> Mistakes() => new()
    {
        { Glass with { Shader = "fx/glass.png" }, "shader", "expected the path of a compiled .spv" },
        { Glass with { Albedo = "a.png" }, "albedo", "draws with its own shader" },
        { Glass with { TintMask = "a.png" }, "tintMask", "draws with its own shader" },
        { new MaterialBlock { TintMask = "a.jpg" }, "tintMask", "is not a PNG in your mod" },
        { new MaterialBlock { TintMask = "../a.png" }, "tintMask", "inside the mod's folder" },
        { Glass with { Gradient = true }, "gradient", "draws with its own shader" },
        { Glass with { Anisotropy = 0.5f }, "anisotropy", "draws with its own shader" },
        { Glass with { Height = "a.png" }, "height", "draws with its own shader" },
        { Glass with { VertexAlpha = true }, "vertexAlpha", "draws with its own shader" },
        { Glass with { FlipBackNormals = false }, "flipBackNormals", "draws with its own shader" },
        { new MaterialBlock { Anisotropy = 1.5f }, "anisotropy.strength", "is outside 0..1" },
        { new MaterialBlock { Anisotropy = "a.jpg" }, "anisotropy.map", "is not a PNG in your mod" },
        { new MaterialBlock { Anisotropy = new() { Rotation = float.NaN } }, "anisotropy.rotation", "is not a usable angle" },
        { new MaterialBlock { Height = "../a.png" }, "height", "inside the mod's folder" },
        { Glass with { Roughness = 0.5f }, "roughness", "draws with its own shader" },
        { Glass with { DoubleSided = true }, "doubleSided", "draws with its own shader" },
        { Glass with { Emissive = "#ffffff" }, "emissive", "draws with its own shader" },
        { Glass with { Replaces = "39745562-5d58-4749-bc64-582e5630324a" }, "replaces", "can't replace" },
        { Glass with { Tint = "blue" }, "tint", "is not a colour" },
        { Glass with { Tint = "##369" }, "tint", "is not a colour" },
        { Glass with { Was = "" }, "was", "expected the block's old name" },
        { Glass with { ShaderConstants = new float[17] }, "shaderConstants", "17 numbers" },
        { Glass with { ShaderConstants = [float.NaN] }, "shaderConstants[0]", "finite" },
        { Glass with { ShaderConstants = [0, float.PositiveInfinity] }, "shaderConstants[1]", "finite" },
        { new MaterialBlock { Shader = "fx/glass.spv" }, "shader", "kind \"transparent\"" },
        { new MaterialBlock { Kind = MaterialKind.Metal, ShaderConstants = [1] }, "shaderConstants", "only kind \"transparent\"" },
    };

    [Theory]
    [MemberData(nameof(Mistakes))]
    public void Mistakes_name_the_field_in_the_builders_words(MaterialBlock block, string field, string want)
    {
        var e = Assert.Throws<BlockError>(() => Compiler.Lower(new ModBlocks("glassworks", 1), "bad", block));
        Assert.Equal(field, e.Field);
        Assert.Contains(want, e.Problem);
    }

    [Fact]
    public void A_shader_the_builder_will_not_read_keeps_the_material_id_without_a_renderer()
    {
        var mod = new ModBlocks("glassworks", 1);
        foreach (var path in new[] { "../glass.spv", "/abs/glass.spv", "C:glass.spv", "fx/glass..blue.spv" })
        {
            var (h, _, _) = Compiler.Lower(mod, "veil", Glass with { Shader = path });
            Assert.Equal(BlockIds.Derive(mod.Id, "material", "veil"), h.Guid);
            Assert.Equal(VfxBlockStatus.NotHere, Assert.IsType<MaterialBlockHandle>(h).Status);
        }
    }

    [Fact]
    public void The_server_counts_grid_and_pbr_separately_including_same_named_blocks_of_other_mods()
    {
        var owner = AffixBlockFace.TheBlocks.ModFor("glass-pool-test", () => 1);
        var other = new ModBlocks("glass-pool-other", 2);
        void Add(string name, MaterialBlock block)
        {
            var id = BlockIds.Derive(owner.Id, "material", name);
            owner.Handles[name] = new MaterialBlockHandle(owner.Id, name, id, block, VfxBlockStatus.NotHere);
        }
        try
        {
            for (var i = 0; i < 127; ++i) Add($"pane{i}", Glass);
            Compiler.Lower(other, "last", Glass);
            Add("pane127", Glass);
            // Overflowing Grid (128) or Pbr (4096) only leaves the extra material undrawn (state 4), never crashes: warns and admits.
            var (overGrid, _, _) = Compiler.Lower(other, "pane0", Glass);
            Assert.NotEqual(Guid.Empty, overGrid.Guid);
            Compiler.Lower(owner, "pane0", Glass); // redefinition uses its own slot
            var metal = new MaterialBlock { Kind = MaterialKind.Metal };
            for (var i = 0; i < Compiler.MaterialRoom - 1; ++i) Add($"metal{i}", metal);
            var reskin = metal with { Replaces = "39745562-5d58-4749-bc64-582e5630324a" };
            Add("reskin", reskin);
            Compiler.Lower(other, "last", metal);
            Add("last", metal);
            var (overPbr, _, _) = Compiler.Lower(other, "last", metal);
            Assert.NotEqual(Guid.Empty, overPbr.Guid);
            Compiler.Lower(other, "another-reskin", reskin);
            owner.Handles.TryRemove("pane127", out _);
            Compiler.Lower(other, "last-pane", Glass);
        }
        finally
        {
            owner.Handles.Clear();
        }
    }

    [Fact]
    public void Shader_constants_above_1e30_are_accepted_while_non_finite_stay_refused()
    {
        var (h, low, _) = Compiler.Lower(new ModBlocks("glassworks", 1), "bigconst", Glass with { ShaderConstants = [2e30f, -1e35f] });
        Assert.NotEqual(Guid.Empty, h.Guid);
        Assert.Equal(2, low.Json["definition"]!["shaderConstants"]!.AsArray().Count);
    }

    [Fact]
    public void Sixteen_constants_and_an_upper_case_extension_are_fine()
    {
        var (h, low, _) = Compiler.Lower(new ModBlocks("glassworks", 1), "ok", Glass with { Shader = "fx/GLASS.SPV", ShaderConstants = new float[16] });
        Assert.Equal(16, low.Json["definition"]!["shaderConstants"]!.AsArray().Count);
        Assert.NotEqual(Guid.Empty, h.Guid);
    }
}
