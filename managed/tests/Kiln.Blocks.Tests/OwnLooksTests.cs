// SPDX-License-Identifier: MIT
// Looks that wear one model file in different ways (Items/OwnLooks.cs): each shows its own cooked model where this PC has one, and the file's where it has not: on a server, or cooked by an older Kiln.
using Xunit;

namespace Kiln.BlockTests;

#pragma warning disable KILNX037 // experimental body place blocks: they need no game to compile a look

[Collection("item icons")]
public sealed class OwnLooksTests : IDisposable
{
    private const string ModId = "two-looks", Hat = "models/hat.gltf";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kiln-own-looks-" + Guid.NewGuid().ToString("N"));
    private readonly Action<IReadOnlyList<PlacedPartDef>> _priorPublish = BodyPlaceCatalog.Publish;
    private readonly Lowered.ILoweredSink? _priorSink = Lowered._sinkOverride;
    private readonly Func<Guid, string, bool> _priorServed = Compiler.Served;
    private readonly HashSet<Guid> _served = [];
    private readonly ModBlocks _mod;
    private IReadOnlyList<PlacedPartDef> _published = [];

    public OwnLooksTests()
    {
        Lowered._sinkOverride = new NullSink();
        BodyPlaceCatalog.ResetForTests();
        ModLooks.ResetForTests();
        CharacterCatalog.ResetForTests();
        BodyPlaceCatalog.Publish = defs => _published = defs;
        Compiler.LooksDrawnHere = () => true;
        Compiler.Served = (model, type) => type == "keen::RenderModel" && _served.Contains(model);
        Directory.CreateDirectory(Path.Combine(_dir, "assets", "cooked"));
        _mod = new ModBlocks(ModId, 3) { ManifestClients = "mod", BootDirectory = _dir };
        Compiler.Define(_mod, "back", new BodyPlaceBlock { Name = "Back" });
    }

    public void Dispose()
    {
        _mod.Reset();
        Compiler.LooksDrawnHere = () => BlocksBridge.IsClient;
        Compiler.Served = _priorServed;
        BodyPlaceCatalog.ResetForTests();
        BodyPlaceCatalog.Publish = _priorPublish;
        ModLooks.ResetForTests();
        CharacterCatalog.ResetForTests();
        Lowered._sinkOverride = _priorSink;
        Directory.Delete(_dir, recursive: true);
    }

    private static WornLook Look(string? material = null) =>
        new() { Model = Hat, Attach = "Head", Materials = material == null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["*"] = material } };

    /// <summary>The GUIDs of the models a part with this look shows: the plain one, then its variants'.</summary>
    private Guid[] Shown(string name, WornLook look)
    {
        var item = Compiler.Define(_mod, name, new BodyPartBlock { Name = name, Place = "back", Look = look }).Id;
        return _published.Single(p => p.Item == item).Models.Select(m => m.Model).ToArray();
    }

    /// <summary>As the cook leaves a look's own model: its side file, and what kiln.assets serves.</summary>
    private Guid Cooked(string key, bool served = true, string file = "models/hat")
    {
        var guid = BlockIds.Derive(ModId, "model", $"{file}-look-{key}");
        File.WriteAllText(Path.Combine(_dir, "assets", "cooked", $"{file.Replace('/', '_')}-look-{key}.model.json"),
            System.Text.Json.JsonSerializer.Serialize(new { name = file, guid }));
        if (served) _served.Add(guid);
        return guid;
    }

    private static Guid Plain(string file = Hat) => Compiler.WornModelGuid(ModId, file);

    /// <summary>The same looks and keys as the cook's test (tools/modelcook/tests/test_two_looks.py, KEYS).</summary>
    [Fact]
    public void The_key_is_the_cooks()
    {
        Assert.Equal("6ed0ede2", Compiler.LookKey(Look("red"), true));
        Assert.Equal("90f17e2b", Compiler.LookKey(Look("blue"), true));
        Assert.Equal("92d3006d", Compiler.LookKey(new WornLook { Model = Hat }, true));
        var all = new WornLook
        {
            Model = Hat, Attach = "Hips", Lods = [@"models\hat1.gltf", "models/hat2.gltf"], PixelSizes = [0.01, 0.0000025, 3],
            Materials = new Dictionary<string, string> { ["b"] = "x", ["a"] = "y", ["*"] = "z", ["\u00e9"] = "w", ["\U0001f600"] = "v", ["\uffee"] = "u" },
        };
        Assert.Equal("a1266550", Compiler.LookKey(all, true));
        Assert.NotEqual("a1266550", Compiler.LookKey(all, false));   // another body's file has no levels
    }

    [Fact]
    public void Parsed_omissions_and_thresholds()
    {
        var omitted = BlockJson.Parse<WornLook>("""
            { "model": "models/hat.gltf", // same as absent
              "materials": null, "lods": null }
            """);
        Assert.Equal([Plain()], Shown("plain", omitted));
        var blue = BlockJson.Parse<WornLook>("""{ "model":"models/hat.gltf", "attach":"Head", "materials":{"*":"red","*":"blue"} }""");
        Assert.Equal("90f17e2b", Compiler.LookKey(blue, true));
    }

    [Fact]
    public void Inherited_levels_may_set_distinct_thresholds()
    {
        var a = Look("blue") with { PixelSizes = [0, 0.0000011] };
        var b = a with { PixelSizes = [0, 0.0000012] };
        Assert.NotEqual(Compiler.LookKey(a, true), Compiler.LookKey(b, true));
        Shown("first", Look("red") with { Lods = ["models/far.gltf"] });
        Assert.Equal([Cooked(Compiler.LookKey(a, true))], Shown("other", a));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("""{"name":"models/hat-look-90f17e2b","guid":"d953dfb1-dfc3-5ab1-a2ed-9784ede1f9c1"}""")]
    [InlineData("""{"name":"models/hat","guid":"afc4fa5a-877e-5012-9256-4e07e46c6a63"}""")]
    public void A_side_file_must_belong_to_the_look(string side)
    {
        Cooked("90f17e2b");
        File.WriteAllText(Path.Combine(_dir, "assets", "cooked", "models_hat-look-90f17e2b.model.json"), side);
        Assert.Equal([Plain()], Shown("blue", Look("blue")));
    }

    [Fact]
    public void Each_look_shows_its_own_model()
    {
        var blue = Cooked("90f17e2b");
        Assert.Equal([Plain()], Shown("a", Look("red")));
        Assert.Equal([blue], Shown("b", Look("blue")));
        Assert.Equal([blue], Shown("c", Look("blue")));
        Assert.Empty(_mod.Warnings);
        Assert.Equal(Guid.Parse("d953dfb1-dfc3-5ab1-a2ed-9784ede1f9c1"), blue);
    }

    [Fact]
    public void Game_parts_hair_beards_and_both_cloak_slots_use_the_selected_model()
    {
        var look = Look("blue") with { Attach = null };
        var own = Cooked(Compiler.LookKey(look, true)).ToString();
        void Check<T>(string name, T block) where T : class, IBlock
        {
            var worn = Compiler.Lower(_mod, name, block).Low.Json["worn"];
            Assert.Equal(own, (string?)worn?["model"]);
        }
        Check("face", new BodyPartBlock { Name = "Face", Part = BodyPartSlot.Head, Look = look });
        Check("hair", new HairBlock { Name = "Hair", Look = look });
        Check("beard", new BeardBlock { Name = "Beard", Look = look });
        Check("cape", new CosmeticBlock { Name = "Cape", Slot = CosmeticSlot.Cloak, Look = look });
        Check("cloak", new ArmorBlock { Name = "Cloak", Slot = ArmorSlot.Cloak, Look = look });
    }

    [Fact]
    public void A_look_without_a_cooked_model_of_its_own_shows_the_files()
    {
        Cooked("90f17e2b", served: false);   // on the disk, and kiln.assets refused it
        Assert.Equal([Plain()], Shown("a", Look("red")));
        Assert.Equal([Plain()], Shown("b", Look("blue")));
        var said = Assert.Single(_mod.Warnings);
        Assert.Contains("part a", said);
        Assert.Contains("b,", said);
        Assert.Contains(Hat, said);
        Assert.Contains("kiln cook", said);
    }

    [Fact]
    public void Looks_that_are_alike_are_not_warned_of()
    {
        Shown("a", Look("red") with { Lods = ["models/far.gltf"], PixelSizes = [0, 0.01] });
        Shown("b", Look("red"));
        Shown("b", Look("red"));
        Shown("c", Look());
        Shown("d", new WornLook { Model = Hat });
        Assert.Empty(_mod.Warnings);
    }

    [Fact]
    public void A_server_chooses_none()
    {
        Cooked("90f17e2b");
        Compiler.LooksDrawnHere = () => false;
        Assert.Equal([Plain()], Shown("a", Look("red")));
        Assert.Equal([Plain()], Shown("b", Look("blue")));
        Assert.Empty(_mod.Warnings);
    }

    [Fact]
    public void Another_bodys_file_has_the_looks_materials_and_no_levels()
    {
        var levels = Look("blue") with { Lods = ["models/far.gltf"], PixelSizes = [0, 0.01] };
        var own = Cooked(Compiler.LookKey(levels, true));
        var cap = Cooked(Compiler.LookKey(levels, false), file: "models/cap");
        Assert.Equal([own, cap, own], Shown("a", levels with { Variants = new Dictionary<Fit, string> { [Fit.Hood] = Hat, [Fit.Female] = "models/cap.gltf" } }));
    }
}
