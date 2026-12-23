// SPDX-License-Identifier: MIT
// One machine with a mod that has chests and doors of its own, for FurnitureMotionTests and FurnitureGateTests. The cooked skeletons, clips and graphs are real:
// tools/animcook made them from tools/animcook/samples/make_furniture.py (Fixtures/furniture; tools/animcook/tests/test_furniture.py keeps them as the cook of
// today writes them). A model is only its sidecar here (the cook needs the game's encoder for one), and the game's data is made up: a template with the parts, states
// and slots the game's chest and door have, which takes or refuses the rules it is given.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using AffixBlockFace;

namespace Kiln.BlockTests;

internal sealed class FurnitureWorld : IDisposable
{
    public const string Mod = "furniture-fixture";
    private const string Model = FurnitureMotion.ModelField, Graph = FurnitureMotion.GraphField, ModelType = "keen::RenderModel";
    public static readonly Guid GameModel = new("11111111-0000-4000-8000-000000000001"), GameGraph = new("11111111-0000-4000-8000-000000000002");
    private static readonly string[] ChestParts = ["ModelResource", "AnimationGraphResourceComponent2", "ToggleAnimation", "ClientToggle", "ClientAnimationGraphInput"],
        DoorParts = ["ModelResource", "AnimationGraphResourceComponent2", "DirectionalInteraction", "ClientAnimationGraphInput", "ServerAnimationGraphInput", "NetworkAnimationGraphInput"];

    public readonly string Folder = Path.Combine(Path.GetTempPath(), "kiln-furniture-" + Guid.NewGuid().ToString("N"));
    public readonly FakeReadyHost Host = new() { Deferred = true };
    public readonly ModBlocks Blocks;
    /// <summary>The placed templates of the game's data, by name.</summary>
    public readonly Dictionary<string, FurnitureRow> Rows = [];
    /// <summary>Fields the game's data does not take.</summary>
    public readonly HashSet<string> Refuses = [];
    /// <summary>What each content pass put on the templates.</summary>
    public readonly List<JsonObject> Applied = [];
    public readonly HashSet<Guid> Unserved = [];
    public readonly List<string> Log = [];
    /// <summary>This machine draws: a player's game. False: a dedicated server.</summary>
    public bool Client = true;
    public Func<Guid, string, (FurnitureLeaf? Leaf, string Why)> Rest = (_, slot) => (GameLeaf(slot), "");

    private readonly (IReadyHost Host, Func<Guid, string, byte[]?> Served, Func<bool> Draws, Func<string, FurnitureRow?> Template, Func<Guid, string, (FurnitureLeaf?, string)> Slots, IKilnBackend Backend) _was;

    private readonly Func<string, long?> _offered = Compiler.PlacedOfferDistance;

    public FurnitureWorld(bool client = true, string mod = Mod)
    {
        Client = client;
        Copy(Source(), Folder);
        Skinned("chestBox", "chestRig", 0, 1);
        Skinned("doorPanel", "doorRig", 0, 1, 2);
        Skinned("gateWings", "gateRig", 0, 1, 2);
        Blocks = new ModBlocks(mod, 7) { ManifestClients = "mod", BootDirectory = Folder };
        _was = (BlockRuntime.Host, FurnitureMotion.ReadServed, FurnitureMotion.Draws, FurnitureMotion.ReadTemplate, FurnitureMotion.ReadRest, Backend.Current);
        BlockRuntime.Host = Host;
        Host.RuleErrors = Take;
        FurnitureMotion.ReadServed = Serve;
        FurnitureMotion.Draws = () => Client;
        FurnitureMotion.ReadTemplate = t => Rows.GetValueOrDefault(t);
        FurnitureMotion.ReadRest = (g, slot) => Rest(g, slot);
        Compiler.PlacedOfferDistance = t => Rows.ContainsKey(t) ? 32 : null;  // what the game's chests and doors have
        Backend.Current = new LogBackend(Log);
    }

    public void Dispose()
    {
        Blocks.Reset();
        foreach (var m in new[] { Mod, Blocks.Id }) FurnitureMotion.Forget(m);
        (BlockRuntime.Host, FurnitureMotion.ReadServed, FurnitureMotion.Draws, FurnitureMotion.ReadTemplate, FurnitureMotion.ReadRest, Backend.Current) = _was;
        Compiler.PlacedOfferDistance = _offered;
        Directory.Delete(Folder, recursive: true);
    }

    private sealed class LogBackend(List<string> lines) : IKilnBackend
    {
        public string Version => "0.2.0-dev.33";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { lock (lines) lines.Add($"[{level}] {text}"); }
        public nint Service(string name, uint minVersion) => 0;
    }

    // ---- the mod's files --------------------------------------------------------------------------------------------

    private static string Source([CallerFilePath] string self = "") => Path.Combine(Path.GetDirectoryName(self)!, "Fixtures", "furniture");

    private static void Copy(string from, string to)
    {
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var at = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(at)!);
            File.Copy(file, at);
        }
    }

    public string Cooked(string file) => Path.Combine(Folder, "assets", "cooked", file);
    public static Guid Id(string kind, string name) => BlockIds.Derive(Mod, kind, name);
    public JsonObject Sidecar(string name) => JsonNode.Parse(File.ReadAllText(Cooked(name)))!.AsObject();

    /// <summary>Changes a cooked sidecar of this machine.</summary>
    public FurnitureWorld Edit(string name, Action<JsonObject> change)
    {
        var o = Sidecar(name);
        change(o);
        File.WriteAllText(Cooked(name), o.ToJsonString());
        return this;
    }

    /// <summary>A model step's sidecar and entry, as the cook writes them for a model skinned to a skeleton.</summary>
    public void Skinned(string model, string skeleton, params int[] joints)
    {
        File.WriteAllText(Cooked(model + ".model.json"), new JsonObject
        {
            ["guid"] = Id("model", model).ToString(), ["skeleton"] = Id("skeleton", skeleton).ToString(), ["joints"] = new JsonArray([.. joints.Select(j => (JsonNode)j)]),
        }.ToJsonString());
        Entries(e =>
        {
            foreach (var old in e.Where(x => (string?)x!["guid"] == Id("model", model).ToString()).ToList()) e.Remove(old);
            e.Add(new JsonObject { ["kind"] = "resource", ["guid"] = Id("model", model).ToString(), ["type"] = ModelType, ["part"] = 0, ["file"] = $"cooked/{model}.model.bin" });
        });
    }

    public void Entries(Action<JsonArray> change)
    {
        var file = Path.Combine(Folder, "assets", "assets.json");
        var o = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        change(o["entries"]!.AsArray());
        File.WriteAllText(file, o.ToJsonString());
    }

    // kiln.assets: what assets.json lists. A dedicated server has no models.
    private byte[]? Serve(Guid guid, string type)
    {
        if (Unserved.Contains(guid)) return null;
        var entry = JsonNode.Parse(File.ReadAllText(Path.Combine(Folder, "assets", "assets.json")))!["entries"]!.AsArray()
            .FirstOrDefault(e => (string?)e!["guid"] == guid.ToString() && (string?)e["type"] == type);
        if (entry == null) return null;
        if (type == ModelType) return Client ? [1] : null;
        return File.ReadAllBytes(Path.Combine(Folder, "assets", (string)entry["file"]!));
    }

    // ---- the game's data --------------------------------------------------------------------------------------------

    /// <summary>Where the game's doors hang their leaves, in the model's space (measured from its own skeletons' rest poses; two leaves: the steel door's).</summary>
    public static FurnitureLeaf GameLeaf(string slot) => new(slot, slot switch { "FootL" => new(-1.75f, 1.75f, 0), "FootR" => new(1.75f, 1.75f, 0), _ => new(-0.75f, 1.516f, 0) }, Quaternion.Identity, Vector3.One);

    public static FurnitureRow GameChest => new(ChestParts.ToHashSet(), GameModel, GameGraph, false, new Dictionary<string, Guid> { ["shut"] = LidBlock.Shut, ["lid"] = LidBlock.Open }, []);

    public static FurnitureRow GameDoor => new(DoorParts.ToHashSet(), GameModel, GameGraph, true,
        new Dictionary<string, Guid> { ["shut"] = LidBlock.Shut, ["front"] = LidBlock.Open, ["back"] = Compiler.DoorSwingBack }, ["Chest"]);

    private IReadOnlyList<string> Take(string json)
    {
        var doc = JsonNode.Parse(json)!.AsObject();
        Applied.Add(doc);
        var errors = new List<string>();
        foreach (var (name, fields) in doc["templates"] as JsonObject ?? [])
        {
            if (!Rows.TryGetValue(name, out var row)) continue;
            foreach (var (field, value) in fields!.AsObject())
            {
                if (field is not (Model or Graph)) continue;
                if (value is JsonValue && Refuses.Contains(field))
                {
                    errors.Add($"templates {name} {field}: not taken");
                    continue;
                }
                var to = value is JsonObject ? (field == Model ? GameModel : GameGraph) : Guid.Parse((string)value!);
                row = field == Model ? row with { Model = to } : row with { Graph = to };
            }
            Rows[name] = row;
        }
        return errors;
    }

    // ---- blocks -----------------------------------------------------------------------------------------------------

    public static AnimatedModel Lid => new() { Model = "chestBox", Graph = "chestLid" };
    public static AnimatedModel Swing => new() { Model = "doorPanel", Graph = "doorSwing" };
    public static AnimatedModel Gate => new() { Model = "gateWings", Graph = "gateSwing" };
    public static ContainerBlock Chest(AnimatedModel? look = null) => new() { Name = "Chest", Visual = new VisualBlock { Animated = look ?? Lid } };
    public static DoorBlock Door(AnimatedModel? look = null) => new() { Name = "Door", Visual = new VisualBlock { Animated = look ?? Swing } };

    /// <summary>Defines a block and gives the game's data its template, as the commit does.</summary>
    public (JsonObject Json, FurnitureMotion? Motion) Define<T>(string name, T block, FurnitureRow? row = null) where T : class, IBlock
    {
        var (handle, low, _) = Compiler.Lower(Blocks, name, block);
        Blocks.Handles[name] = handle;
        Rows[Template(name)] = row ?? (block is DoorBlock ? GameDoor : GameChest);
        low.RunAfterCommitForTests();
        return (low.Json, FurnitureMotion.Of(Template(name)));
    }

    public string Template(string name) => $"{Blocks.Id}.{name}.prop";

    /// <summary>Content is ready, and the passes the runtime asks for after it.</summary>
    public FurnitureWorld Ready()
    {
        Host.RunReady();
        Host.Tick();
        Host.Tick();
        Xunit.Assert.Empty(Host.Thrown);
        return this;
    }

    public FurnitureRow Row(string name) => Rows[Template(name)];
    public bool Shows(string name, AnimatedModel look) => Row(name) is var r && r.Model == Id("model", look.Model!) && r.Graph == Id("graph", look.Graph!);
    public bool Static(string name) => Row(name) is var r && r.Model == GameModel && r.Graph == GameGraph;

    /// <summary>Another mod on this machine, for a look of another mod's.</summary>
    public static ModBlocks Other(string id)
    {
        var other = TheBlocks.ModFor(id, () => 9);
        other.ManifestClients = "mod";
        return other;
    }
}
