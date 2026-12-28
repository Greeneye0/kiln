// SPDX-License-Identifier: MIT
// The blocks boneSets and boneClips (0.2.0-dev.33.34, experimental KILNX037) with small glTF and cooked files of the test's
// own: what they read, what they refuse, and "while" on and off.
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

#pragma warning disable KILNX037

[Collection("VisualsRuntime")]
public sealed class BoneBlocksTests : IDisposable
{
    private const string ModId = "bone-tests";

    private sealed class Folder(ModEntry entry) : IModsBackend
    {
        public IReadOnlyList<ModEntry> All => [entry];
        public ModSide Side => ModSide.Server;
        public ModEntry? Get(string id) => id == entry.Id ? entry : null;
        public ModStats Stats(string id) => default;
        public bool Send(ModContext? sender, string targetId, string method, object? payload) => false;
        public Task<ModOperationResult> Request(ModOperation op, string arg) => throw new NotSupportedException();
        public void Request(ModOperation op, string arg, Action<ModOperationResult> done, ModContext? caller) => throw new NotSupportedException();
    }

    private sealed class Game : IBoneHost
    {
        public bool IsServer => true;
        public bool IsClient => false;
        public uint ClientWorldSession => 0;
        public uint ServerWorldSession { get; set; } = 1;
        public int MaxMessageBytes => BoneWire.MaxMessageBytes;
        public long NowMs { get; set; } = 1000;
        public long TickMs => NowMs;
        public readonly List<KilnEvent> Raised = [];
        public bool Exists(EntityId entity) => entity.Value is 10 or 11;
        public void Broadcast(ushort message, byte[] body) { }
        public void Send(object peer, ushort message, byte[] body) { }
        public void Raise(KilnEvent ev) => Raised.Add(ev);
        public void Log(LogLevel level, string text) { }
    }

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kiln-bone-blocks-" + Guid.NewGuid().ToString("N"));
    private readonly IModsBackend _previous = ModsBackend.Current;
    private readonly ModBlocks _mod = new(ModId, 7) { ManifestClients = "mod" };
    private readonly Game _game = new();

    public BoneBlocksTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "assets", "cooked"));
        ModsBackend.Current = new Folder(new ModEntry(ModId, ModId, "1.0", _dir, ModSide.Server, ModState.Loaded, null, [], 0, new ModInfo(ModId, ModId, "1.0", _dir)));
        BoneCatalog.Reset();
        BoneClipStates.Reset();
        BoneRuntime.Reset(_game);
        Compiler.BonesDrawnHere = () => false;
    }

    public void Dispose()
    {
        _mod.Reset();
        Compiler.BonesDrawnHere = () => BlocksBridge.IsClient;
        BoneRuntime.Reset();
        BoneClipStates.Reset();
        BoneCatalog.Reset();
        ModsBackend.Current = _previous;
        Directory.Delete(_dir, true);
    }

    // ---- files ----

    /// <summary>A glTF with a small armature: root j0, j1_Pelvis, j15_Chest, and under the chest frill_1 - frill_2 - frill_3
    /// and a lone "clasp"; a mesh beside them. Each animation moves the named nodes for one second.</summary>
    private void Gltf(string file, params (string Animation, string[] Moves)[] animations)
    {
        var names = new[] { "rig", "j0", "j1_Pelvis", "j15_Chest", "frill_1", "frill_2", "frill_3", "clasp", "body" };
        var children = new Dictionary<int, int[]> { [0] = [1, 8], [1] = [2], [2] = [3], [3] = [4, 7], [4] = [5], [5] = [6] };
        var nodes = new JsonArray(names.Select((n, i) =>
        {
            var node = new JsonObject { ["name"] = n };
            if (children.TryGetValue(i, out var kids)) node["children"] = new JsonArray(kids.Select(k => (JsonNode)k).ToArray());
            if (n == "body") node["mesh"] = 0;
            return (JsonNode)node;
        }).ToArray());
        var root = new JsonObject
        {
            ["asset"] = new JsonObject { ["version"] = "2.0" },
            ["nodes"] = nodes,
            ["accessors"] = new JsonArray(new JsonObject { ["min"] = new JsonArray(0.0), ["max"] = new JsonArray(1.0) }),
            ["animations"] = new JsonArray(animations.Select(a => (JsonNode)new JsonObject
            {
                ["name"] = a.Animation,
                ["samplers"] = new JsonArray(new JsonObject { ["input"] = 0, ["output"] = 0 }),
                ["channels"] = new JsonArray(a.Moves.Select(m => (JsonNode)new JsonObject
                {
                    ["sampler"] = 0,
                    ["target"] = new JsonObject { ["node"] = Array.IndexOf(names, m), ["path"] = "rotation" },
                }).ToArray()),
            }).ToArray()),
        };
        File.WriteAllText(Path.Combine(_dir, file), root.ToJsonString());
    }

    // The bytes are the cook's own (tools/modelcook/cook/boneset.py OwnSet.file and boneclip.py _file), written for a set
    // "mymod:frill" with two swinging bones and one that doesn't, and a clip with a player bone and one of its own.
    [Fact]
    public void The_readers_take_what_the_cook_writes()
    {
        var set = BoneCooked.Set(Convert.FromBase64String(
            "S0JOMQEAZgADAAAAMyIRAFVEd2aImaq7zN3u/wAAAAAAAAAAAAAAAAAAAAD8WScQDwABAAAAAAAAAAAAAAAAAAAAgD8AAAAAzczMPQAAAAAAAIA/AACAPwAA" +
            "gD/AAAAAZgABAAAAAAAAAAAAAAAAAAAAgD8AAAAAzczMPQAAAAAAAIA/AACAPwAAgD/IAAAAEQAAAAAAAAAAAAAAAAAAAAAAgD8AAAAAzczMPQAAAAAAAIA/" +
            "AACAPwAAgD/QAAAAZnJpbGxfMQBmcmlsbF8yAGZyaWxsX2wA"));
        Assert.Equal(["frill_1", "frill_2", "frill_l"], set.Bones);
        Assert.Equal(["frill_1", "frill_2"], set.Swinging.Order(StringComparer.Ordinal));
        Assert.Equal(BoneCatalog.Number("mymod:frill"), set.Number);
        var clip = BoneCooked.Clip(Convert.FromBase64String(
            "S0JDMQEAHgACAAIAAQAGAImICD0zIhEAVUR3ZoiZqrvM3e7/EQABAAAAgD9AAAAAaAADAAAAAD9QAAAACgAAAAAAAAAAAP9/AAAAAAAA/38AAAAAAAD/fwAA" +
            "AAAAAP9/AAAAAM3MzD0AAAAAAAAAAM3MzD0AAAAA"));
        Assert.Equal([17, 104], clip.Joints);
        Assert.Equal(1f / 30, clip.Seconds);
        Assert.True(clip.Player);
        Assert.True(clip.Own);
    }

    private void Kbones(string set, string full, params (string Name, bool Swings)[] bones)
    {
        var names = bones.Select(b => Encoding.UTF8.GetBytes(b.Name + "\0")).ToArray();
        var start = 48 + 48 * bones.Length;
        var file = new byte[start + names.Sum(n => n.Length)];
        "KBN1"u8.CopyTo(file);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(6), 102);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(8), (ushort)bones.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(44), BoneCatalog.Number(full));
        var at = 0;
        for (var i = 0; i < bones.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(48 + i * 48 + 2), (ushort)(bones[i].Swings ? 1 : 0));
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(48 + i * 48 + 44), (uint)(start + at));
            names[i].CopyTo(file, start + at);
            at += names[i].Length;
        }
        File.WriteAllBytes(Path.Combine(_dir, "assets", "cooked", set + ".kbones"), file);
    }

    private void Kbclip(string clip, float seconds, ushort flags, params ushort[] joints)
    {
        var file = new byte[36 + 12 * joints.Length];
        "KBC1"u8.CopyTo(file);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(10), (ushort)joints.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(14), flags);
        BinaryPrimitives.WriteSingleLittleEndian(file.AsSpan(16), seconds);
        for (var i = 0; i < joints.Length; i++) BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(36 + i * 12), joints[i]);
        File.WriteAllBytes(Path.Combine(_dir, "assets", "cooked", clip + ".kbclip"), file);
    }

    private BlockHandle<T> Add<T>(string name, T block) where T : class, IBlock
    {
        var (handle, low, _) = Compiler.Lower(_mod, name, block);
        _mod.Handles[name] = handle;
        low.RunAfterCommitForTests();
        return (BlockHandle<T>)handle;
    }

    private string Refused<T>(T block, string field, string name = "bad") where T : class, IBlock
    {
        var e = Assert.Throws<BlockError>(() => Compiler.Lower(_mod, name, block));
        Assert.Equal(field, e.Field);
        return e.Problem;
    }

    private static ModelChainBlock Line(string root, string tip) => new() { RootJoint = root, TipJoint = tip };

    private BoneSetBlock Frill(bool swing = true)
    {
        Gltf("frill.gltf");
        return new BoneSetBlock { Model = "frill.gltf", Swing = swing ? [Line("frill_2", "frill_3")] : [] };
    }

    // ---- sets ----

    [Fact]
    public void A_set_reads_its_own_bones_from_the_file()
    {
        Add("frill", Frill() with { Name = "Back Frill" });
        var set = Assert.Single(CharacterBones.Sets);
        Assert.Equal(("bone-tests:frill", "Back Frill"), (set.Name, set.DisplayName));
        Assert.Equal(["frill_1", "frill_2", "frill_3", "clasp"], set.Bones);
        var entry = BoneCatalog.FindSet("bone-tests:frill")!;
        Assert.Equal(["frill_2", "frill_3"], entry.Swinging.Order());
        Assert.Equal(BoneCatalog.Number("bone-tests:frill"), entry.Number);
        Assert.Equal("", entry.Cooked);                                 // no client here: nothing is cooked
    }

    [Fact]
    public void A_set_says_its_lines_and_the_wind_of_each()
    {
        Assert.Equal("visuals.line_wind", Visuals.LineWindCapability);
        Add("still", Frill() with { Name = "Still" });
        Assert.Equal([new SwingingLine("frill_2", "frill_3", 0)], Assert.Single(CharacterBones.Sets).Lines);
        Add("windy", Frill() with { Swing = [Line("frill_1", "frill_2") with { Wind = 1.5 }] });
        Assert.Equal([new SwingingLine("frill_1", "frill_2", 1.5)], CharacterBones.Sets.Single(s => s.Name == "bone-tests:windy").Lines);
        Add("none", Frill(swing: false));
        Assert.Empty(CharacterBones.Sets.Single(s => s.Name == "bone-tests:none").Lines);
        Assert.Equal("swing[0].wind", Assert.Throws<BlockError>(() => Compiler.Lower(_mod, "back", Frill() with { Swing = [Line("frill_2", "frill_3") with { Wind = -1 }] })).Field);
    }

    [Fact]
    public void A_set_refuses_what_is_not_bones_of_its_own()
    {
        Gltf("frill.gltf");
        Assert.Contains("no bone of its own", Refused(new BoneSetBlock { Model = Plain() }, "model"));
        Assert.Contains("not in the mod's folder", Refused(new BoneSetBlock { Model = "none.glb" }, "model"));
        Assert.Contains(".glb or .gltf", Refused(new BoneSetBlock { Model = "../frill.gltf" }, "model"));
        File.WriteAllText(Path.Combine(_dir, "junk.gltf"), "{");
        Assert.Contains("can read", Refused(new BoneSetBlock { Model = "junk.gltf" }, "model"));

        BoneSetBlock With(ModelChainBlock line) => new() { Model = "frill.gltf", Swing = [line] };
        Assert.Contains("player's bones", Refused(With(Line("j15_Chest", "frill_2")), "swing[0].rootJoint"));
        Assert.Contains("no bone of the set's own", Refused(With(Line("frill_1", "frill_9")), "swing[0].tipJoint"));
        Assert.Contains("does not hang below", Refused(With(Line("clasp", "frill_2")), "swing[0].tipJoint"));
        Assert.Contains("2 to 8", Refused(With(Line("frill_1", "frill_1")), "swing[0].tipJoint"));     // the chains' own check

        File.WriteAllText(Path.Combine(_dir, "copy.gltf"), """{"asset":{"version":"2.0"},"nodes":[{"name":"j0","children":[1]},{"name":"frill.001"}]}""");
        Assert.Contains("letters, digits and _", Refused(new BoneSetBlock { Model = "copy.gltf" }, "model"));

        var other = new ModBlocks(ModId, 8) { ManifestClients = "kiln" };
        Assert.Contains("clients", Assert.Throws<BlockError>(() => Compiler.Lower(other, "frill", new BoneSetBlock { Model = "frill.gltf" })).Problem);
    }

    /// <summary>A skeleton with nothing of the mod's own.</summary>
    private string Plain()
    {
        File.WriteAllText(Path.Combine(_dir, "plain.gltf"), """{"asset":{"version":"2.0"},"nodes":[{"name":"j0","children":[1]},{"name":"j1_Pelvis"}]}""");
        return "plain.gltf";
    }

    [Fact]
    public void A_cooked_set_says_the_joint_numbers()
    {
        Compiler.BonesDrawnHere = () => true;
        var block = Frill();
        Kbones("frill", "bone-tests:frill", ("clasp", false), ("frill_1", false), ("frill_2", true), ("frill_3", true));
        Add("frill", block);
        var entry = BoneCatalog.FindSet("bone-tests:frill")!;
        Assert.Equal([("clasp", 102), ("frill_1", 103), ("frill_2", 104), ("frill_3", 105)], entry.Joints.OrderBy(j => j.Value).Select(j => (j.Key, j.Value)));
        Assert.Equal(["frill_2", "frill_3"], entry.Swinging.Order());
        Assert.EndsWith("frill.kbones", entry.Cooked);
        Assert.Empty(_mod.Warnings);
    }

    [Fact]
    public void A_set_that_is_not_cooked_or_cooked_for_another_name_says_so()
    {
        Compiler.BonesDrawnHere = () => true;
        var (_, uncooked, _) = Compiler.Lower(_mod, "frill", Frill());
        uncooked.RunAfterCommitForTests();
        Assert.Contains("not cooked", Assert.Single(_mod.Warnings));
        _mod.Warnings.Clear();
        Kbones("frill", "bone-tests:other", ("clasp", false));
        var (_, other, _) = Compiler.Lower(_mod, "frill", Frill());
        other.RunAfterCommitForTests();
        Assert.Contains("another name", Assert.Single(_mod.Warnings));
        Assert.Equal("", BoneCatalog.FindSet("bone-tests:frill")!.Cooked);
    }

    // ---- clips ----

    [Fact]
    public void A_clip_reads_which_bones_the_file_moves()
    {
        Add("frill", Frill());
        Gltf("open.gltf", ("open", ["j1_Pelvis", "j15_Chest", "frill_1", "frill_2", "clasp", "rig"]));
        Add("open", new BoneClipBlock { Gltf = "open.gltf", Set = "frill", Loop = false, Order = 3 });
        var entry = BoneCatalog.FindClip("bone-tests:open")!;
        Assert.Equal(["j1_Pelvis", "j15_Chest", "frill_1", "clasp"], entry.Bones);     // frill_2 swings, the rig is no bone
        Assert.Equal((1f, false, 3, true, true), (entry.Seconds, entry.Loop, entry.Order, entry.MovesPlayer, entry.MovesOwn));
        Assert.Equal(BoneCatalog.Number("bone-tests:frill"), entry.Set);

        Add("part", new BoneClipBlock { Gltf = "open.gltf", Set = "frill", Bones = new Dictionary<string, float> { ["frill_1"] = 0.5f, ["Neck"] = 1 } }
            with { Bones = new Dictionary<string, float> { ["bone-tests:frill/frill_1"] = 0.5f, ["Hips"] = 1 } });
        var part = BoneCatalog.FindClip("bone-tests:part")!;
        Assert.Equal(["j1_Pelvis", "frill_1"], part.Bones);
    }

    [Fact]
    public void A_cooked_clip_says_what_it_moves()
    {
        Compiler.BonesDrawnHere = () => true;
        var block = Frill();
        Kbones("frill", "bone-tests:frill", ("clasp", false), ("frill_1", false), ("frill_2", true), ("frill_3", true));
        Add("frill", block);
        Gltf("open.gltf", ("open", ["j1_Pelvis", "frill_1"]));
        Kbclip("open", 2.5f, 4, 103);
        Add("open", new BoneClipBlock { Gltf = "open.gltf", Set = "frill" });
        var entry = BoneCatalog.FindClip("bone-tests:open")!;
        Assert.Equal((2.5f, false, true), (entry.Seconds, entry.MovesPlayer, entry.MovesOwn));
        Assert.Equal(["frill_1"], entry.Bones);
        Assert.EndsWith("open.kbclip", entry.Cooked);
        Assert.Empty(_mod.Warnings);
        Add("again", new BoneClipBlock { Gltf = "open.gltf", Set = "frill" });
        Assert.Contains("not cooked", Assert.Single(_mod.Warnings));
    }

    [Fact]
    public void A_clip_refuses_what_it_cannot_play()
    {
        Add("frill", Frill());
        Gltf("two.gltf", ("open", ["frill_1"]), ("shut", ["frill_1"]));
        var clip = new BoneClipBlock { Gltf = "two.gltf", Set = "frill", Animation = "open" };
        Compiler.Lower(_mod, "fine", clip);

        Assert.Contains("say which", Refused(clip with { Animation = null }, "animation"));
        Assert.Contains("no animation \"wave\" (has open, shut)", Refused(clip with { Animation = "wave" }, "animation"));
        Assert.Contains("moves none", Refused(clip with { Set = null }, "gltf"));      // only a set's own bones, and no set
        Assert.Contains("no block \"wings\"", Refused(clip with { Set = "wings" }, "set"));
        Assert.Contains("has no bone \"frill_9\"", Refused(clip with { Bones = new Dictionary<string, float> { ["frill_9"] = 1 } }, "bones.frill_9"));
        Assert.Contains("swings by itself", Refused(clip with { Bones = new Dictionary<string, float> { ["frill_2"] = 1 } }, "bones.frill_2"));
        Assert.Contains("moves none", Refused(clip with { Bones = new Dictionary<string, float> { ["Head"] = 1 } }, "bones"));
        Assert.Contains("outside [0, 1]", Refused(clip with { Bones = new Dictionary<string, float> { ["frill_1"] = 2 } }, "bones.frill_1"));
        Assert.Contains("another set", Refused(clip with { Bones = new Dictionary<string, float> { ["m:wings/frill_1"] = 1 } }, "bones.m:wings/frill_1"));
        Assert.Contains("player's", Refused(clip with { Set = null, Bones = new Dictionary<string, float> { ["frill_1"] = 1 } }, "bones.frill_1"));
        Assert.Contains("only those keep", Refused(clip with { KeepsDirection = ["frill_1"] }, "keepsDirection[0]"));
        Refused(clip with { Speed = -1 }, "speed");
        Refused(clip with { Weight = 1.5f }, "weight");
        Refused(clip with { Fade = float.NaN }, "fade");
        Refused(clip with { While = "flying backwards" }, "while");
    }

    [Fact]
    public void Bones_in_json_are_a_list_or_names_with_weights()
    {
        var list = BlockJson.Parse<BoneClipBlock>("""{"gltf": "a.glb", "bones": ["Head", "j40"], "while": "always"}""");
        Assert.Equal([("Head", 1f), ("j40", 1f)], list.Bones!.Select(b => (b.Key, b.Value)));
        Assert.Equal("always", list.While!.Value.Name);
        var weighted = BlockJson.Parse<BoneClipBlock>("""{"gltf": "a.glb", "bones": {"Legs": 0.5}, "keepsDirection": ["Head"], "speed": 2, "order": -1}""");
        Assert.Equal(0.5f, weighted.Bones!["Legs"]);
        Assert.Equal((true, 2f, 1f, 0.2f, -1), (weighted.Loop, weighted.Speed, weighted.Weight, weighted.Fade, weighted.Order));
        Assert.Null(BlockJson.Parse<BoneClipBlock>("""{"gltf": "a.glb"}""").Bones);
        Assert.Single(BlockJson.Parse<BoneClipBlock>("""{"gltf": "a.glb", "bones": ["Head", "Head"]}""").Bones!);
        foreach (var bad in new[] { """{"gltf": "a.glb", "bones": "Head"}""", """{"gltf": "a.glb", "bones": {"Head": "all"}}""" })
            Assert.ThrowsAny<JsonException>(() => BlockJson.Parse<BoneClipBlock>(bad));
        var set = BlockJson.Parse<BoneSetBlock>("""{"model": "a.glb", "swing": [{"rootJoint": "a", "tipJoint": "b"}]}""");
        Assert.Equal("b", Assert.Single(set.Swing).TipJoint);
    }

    // ---- while ----

    private static readonly EntityId P = new(10);

    private void Clip(string name, PlayerStateRef? when)
    {
        Gltf("walk.gltf", ("walk", ["j1_Pelvis"]));
        Add(name, new BoneClipBlock { Gltf = "walk.gltf", While = when });
    }

    private string[] Playing(EntityId who) => CharacterBones.Playing(who).Select(c => c.Clip.Split(':')[1]).ToArray();

    [Fact]
    public void While_plays_in_the_state_and_stops_after_it()
    {
        var sneaking = false;
        BoneClipStates.Roster = () => [P, new EntityId(11)];
        BoneClipStates.Check = (who, state) => who == P && state == PlayerStateId.Sneaking && sneaking;
        Clip("creep", PlayerStateId.Sneaking);
        Clip("breathe", "always");

        BoneClipStates.Sweep();
        BoneClipStates.Sweep();
        Assert.Equal(["breathe"], Playing(P));
        Assert.Equal(["breathe"], Playing(new EntityId(11)));

        sneaking = true;
        BoneClipStates.OnState(P, PlayerStateId.Sneaking, true);
        BoneClipStates.Sweep();
        Assert.Equal(["breathe", "creep"], Playing(P));
        sneaking = false;
        BoneClipStates.OnState(P, PlayerStateId.Sneaking, false);
        Assert.Equal(["breathe"], Playing(P));
        Assert.Equal(1, _game.Raised.Count(e => e is BoneClipStartedEvent { Clip: "bone-tests:creep" }));
        Assert.Equal(1, _game.Raised.Count(e => e is BoneClipEndedEvent { Clip: "bone-tests:creep" }));
    }

    [Fact]
    public void While_leaves_alone_what_it_did_not_start_and_what_was_stopped_since()
    {
        var on = false;
        BoneClipStates.Roster = () => [P];
        BoneClipStates.Check = (_, _) => on;
        Clip("creep", PlayerStateId.Sneaking);
        var entry = BoneCatalog.FindClip("bone-tests:creep")!;

        BoneRuntime.StartClip(P, entry, null);        // code's own Play, out of the state
        BoneClipStates.Sweep();
        Assert.Equal(["creep"], Playing(P));

        BoneRuntime.StopClip(P, entry, 0);
        on = true;
        BoneClipStates.Sweep();
        Assert.Equal(["creep"], Playing(P));
        BoneRuntime.StopClip(P, entry, 0);            // a mod stops it while the state goes on
        BoneClipStates.Sweep();
        Assert.Empty(Playing(P));

        _game.ServerWorldSession = 2;                 // a new world: it starts again there
        BoneRuntime.ServerTick();
        BoneRuntime.ServerTick();
        BoneRuntime.ClearAll();
        BoneClipStates.Sweep();
        Assert.Equal(["creep"], Playing(P));
    }

    [Fact]
    public void Always_starts_for_the_next_player_with_the_same_entity()
    {
        BoneClipStates.Roster = () => [P];
        Clip("breathe", "always");
        BoneClipStates.Sweep();
        Assert.Equal(["breathe"], Playing(P));
        BoneRuntime.Gone(P);
        BoneClipStates.Left(P);
        Assert.Empty(Playing(P));
        BoneClipStates.Sweep();
        Assert.Equal(["breathe"], Playing(P));
    }

    [Fact]
    public void A_mod_that_makes_its_blocks_again_takes_its_sets_clips_and_whiles()
    {
        BoneClipStates.Roster = () => [P];
        Clip("breathe", "always");
        BoneClipStates.Sweep();
        Assert.Equal(["breathe"], Playing(P));
        _mod.Reset();
        Assert.Empty(CharacterBones.Clips);
        Assert.Empty(Playing(P));
        BoneClipStates.Sweep();
        Assert.Empty(Playing(P));
    }
}
