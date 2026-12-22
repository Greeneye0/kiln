// SPDX-License-Identifier: MIT
// A door with a model and an animation of a mod's own on a server and its players' games (World/FurnitureGate.cs): the same files never differ, whatever machine
// cooked them or wherever they are; another leaf, a missing door and an unknown one refuse the player by name before the world loads; modSync off lets them in and
// shows the game's door; a door the server did not take and a chest's lid refuse nobody. Through the real handshake on a fake kiln.net.
using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

[Collection("block kinds")]
public sealed class FurnitureGateTests
{
    private const string ModelField = FurnitureMotion.ModelField, GraphField = FurnitureMotion.GraphField;

    /// <summary>The doors of one machine, as they stand once content is ready.</summary>
    private static List<FurnitureMotion> Machine(bool client, Action<FurnitureWorld>? files = null, Action<FurnitureWorld>? blocks = null)
    {
        using var w = new FurnitureWorld(client);
        files?.Invoke(w);
        (blocks ?? (x => { x.Define("door", FurnitureWorld.Door()); x.Define("chest", FurnitureWorld.Chest()); }))(w);
        w.Ready();
        return FurnitureMotion.Doors();
    }

    private static IReadOnlyDictionary<string, string> Sent(IReadOnlyList<FurnitureMotion> doors) => FurnitureGate.Properties(doors);

    // what the author changed in the model: the cook's source hash says it
    private static void AnotherLeaf(FurnitureWorld w) => w.Edit("doorSwing.graph.json", o => o["furniture"]!["source"] = new string('a', 64));

    // ---- the comparison ----------------------------------------------------------------------------------------------

    [Fact]
    public void The_same_files_never_differ()
    {
        // two folders; one a dedicated server, which has no model file; and a clip whose last bits another machine's cook rounded the other way
        var server = Machine(client: false);
        var player = Machine(client: true, files: w =>
        {
            var clip = w.Cooked("clip_door-pull.bin");
            var bytes = File.ReadAllBytes(clip);
            bytes[^1] ^= 1;
            File.WriteAllBytes(clip, bytes);
            w.Edit("doorSwing.graph.json", o => o["furniture"]!["resources"]!.AsArray().Single(r => (string)r!["role"]! == "clip door-pull")!["sha256"] =
                Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)));
        });
        Assert.True(Assert.Single(server).Working);
        Assert.True(Assert.Single(player).Working);
        Assert.Equal(Sent(server), Sent(player));
        Assert.Null(FurnitureGate.Difference(server, Sent(player)));
        Assert.Empty(FurnitureGate.PutBack(player, Sent(server)));
    }

    [Fact]
    public void Another_leaf_is_refused_by_mod_and_door_with_what_to_do()
    {
        var server = Machine(client: false);
        var said = FurnitureGate.Difference(server, Sent(Machine(client: true, files: AnotherLeaf)));
        Assert.Equal("This server's door \"door\" of the mod furniture-fixture opens with an animation of its own, and your game has it from another version of furniture-fixture, or from " +
                     "other files: the door you see would not be where it blocks. Install the version of furniture-fixture this server has and start your game again with the Kiln launcher, which cooks it (or run kiln cook). " +
                     "(For the server's owner: modSync \"off\" lets such players in, and they see the game's own door there.)", said);
    }

    [Fact]
    public void A_door_the_game_lacks_is_refused()
    {
        var server = Machine(client: false);
        const string Lacks = "and your game does not have it";
        Assert.Contains(Lacks, FurnitureGate.Difference(server, new Dictionary<string, string>()));
        // it has the mod, but its own pair does not work: not cooked there
        var broken = Machine(client: true, files: w => File.Delete(w.Cooked("doorSwing.graph.json")));
        Assert.False(Assert.Single(broken).Working);
        Assert.Empty(Sent(broken));
        Assert.Contains(Lacks, FurnitureGate.Difference(server, Sent(broken)));
        Assert.Contains("your game's kiln.log says why", FurnitureGate.Difference(server, Sent(broken)));
    }

    [Fact]
    public void Only_the_servers_working_doors_count()
    {
        var both = Machine(client: true, blocks: w => { w.Define("door", FurnitureWorld.Door()); w.Define("gate", FurnitureWorld.Door(FurnitureWorld.Gate), FurnitureWorld.GameDoor with { Leaves = ["FootL", "FootR"] }); });
        Assert.Equal(2, both.Count(m => m.Working));
        // one more on the player's side
        Assert.Null(FurnitureGate.Difference(Machine(client: false), Sent(both)));
        // a server that did not take its door has the game's: nobody is refused, and the player's game puts its own back
        var broken = Machine(client: false, files: w => File.Delete(w.Cooked("doorSwing.graph.json")));
        Assert.Null(FurnitureGate.Difference(broken, Sent(both)));
        Assert.Null(FurnitureGate.Difference(broken, new Dictionary<string, string>()));
        Assert.Equal(4, FurnitureGate.PutBack(both, Sent(broken)).Count);
    }

    [Fact]
    public void A_chest_lets_everyone_in_and_tells_nobody()
    {
        Action<FurnitureWorld> chest = w => w.Define("chest", FurnitureWorld.Chest());
        var server = Machine(client: false, blocks: chest);
        var player = Machine(client: true, blocks: chest, files: w => w.Edit("chestLid.graph.json", o => o["furniture"]!["source"] = new string('b', 64)));
        Assert.Empty(Sent(server));
        Assert.Empty(Sent(player));
        Assert.Null(FurnitureGate.Difference(server, Sent(player)));
        Assert.Empty(FurnitureGate.PutBack(player, Sent(server)));
    }

    [Fact]
    public void A_list_that_was_cut_is_said_and_nothing_past_it_is_guessed()
    {
        var server = Machine(client: false);
        var cut = new Dictionary<string, string>(Sent(Machine(client: true, files: AnotherLeaf))) { [FurnitureGate.KeyList] = "", [FurnitureGate.KeyCount] = "900" };
        Assert.Contains("too many doors of its own to tell", FurnitureGate.Difference(server, cut));
        Assert.Empty(FurnitureGate.PutBack(server, cut));
    }

    // a mod with many doors, which all look the same
    private static List<FurnitureMotion> Pack(bool client, int doors, string mod = FurnitureWorld.Mod, AnimatedModel? last = null)
    {
        using var w = new FurnitureWorld(client, mod);
        static AnimatedModel Look(AnimatedModel a) => new() { Model = FurnitureWorld.Id("model", a.Model!).ToString(), Graph = FurnitureWorld.Id("graph", a.Graph!).ToString() };
        for (var i = 1; i <= doors; i++)
            if (i == doors && last != null) w.Define($"door-{i:00}", FurnitureWorld.Door(Look(last)), FurnitureWorld.GameDoor with { Leaves = ["FootL", "FootR"] });
            else w.Define($"door-{i:00}", FurnitureWorld.Door(Look(FurnitureWorld.Swing)));
        w.Ready();
        var all = FurnitureMotion.Doors();
        Assert.Equal(doors, all.Count(m => m.Working));
        return all;
    }

    [Fact]
    public void A_big_pack_that_is_equal_is_let_in_beside_another_mods_door()
    {
        const int Many = 60;
        var server = Pack(client: false, Many);
        List<FurnitureMotion> player = [.. Pack(client: true, 1, "a-mod"), .. Pack(client: true, Many)];
        var sent = Sent(player);
        Assert.Equal("61", sent[FurnitureGate.KeyCount]);
        Assert.InRange(sent[FurnitureGate.KeyList].Length, 1, FurnitureGate.MaxListBytes);
        Assert.Null(FurnitureGate.Difference(server, sent));
        // all of the pack stays as it is; the other mod's door the server does not have, and places none of
        Assert.Equal(["a-mod.door-01.prop"], FurnitureGate.PutBack(player, Sent(server)).Select(f => f.Name).Distinct());
        // one door of the pack differs, past the end of the list: the mod is named, and the player's game shows none of what it can't tell
        List<FurnitureMotion> other = [.. Pack(client: true, 1, "a-mod"), .. Pack(client: true, Many, last: FurnitureWorld.Gate)];
        Assert.Contains("your game has it from another version of furniture-fixture", FurnitureGate.Difference(server, Sent(other)));
        Assert.Contains(FurnitureGate.PutBack(other, Sent(server)), f => f.Name == "furniture-fixture.door-60.prop");
        // and a player with many doors who lacks the server's mod is told that, not that it can't be told
        Assert.Contains("your game does not have it", FurnitureGate.Difference(Pack(client: false, 1, "a-mod"), Sent(Pack(client: true, Many))));
    }

    // ---- a player's game that was let in all the same -----------------------------------------------------------------

    [Fact]
    public void A_game_let_in_with_another_door_shows_the_games_both_fields_of_it()
    {
        var server = Machine(client: false);
        var player = Assert.Single(Machine(client: true, files: AnotherLeaf));
        var state = new JsonObject { ["templates"] = new JsonObject
        {
            [player.Guid.ToString()] = new JsonObject { ["@name"] = player.Template, [ModelField] = "m", [GraphField] = "g", ["LifeTime.lifeTime"] = 5 },
        } };
        ContentSync.PutBack(state, () => FurnitureGate.PutBack([player], Sent(server)));
        var door = state["templates"]![player.Guid.ToString()]!;
        Assert.Equal((1, 1, 5), ((int)door[ModelField]!["mul"]!, (int)door[GraphField]!["mul"]!, (int)door["LifeTime.lifeTime"]!));
        // a server without such a door sends no state for it
        var empty = new JsonObject();
        ContentSync.PutBack(empty, () => FurnitureGate.PutBack([player], null));
        var entry = empty["templates"]![player.Guid.ToString()]!.AsObject();
        Assert.Equal(["@name", ModelField, GraphField], entry.Select(f => f.Key));
        Assert.Equal(player.Template, (string)entry["@name"]!);
    }

    [Fact]
    public void Asking_costs_the_received_state_nothing_when_it_fails_or_nobody_asks()
    {
        var state = new JsonObject { ["items"] = new JsonObject { ["x"] = new JsonObject { ["a"] = 1 } } };
        var before = state.ToJsonString();
        ContentSync.PutBack(state, null);
        Assert.Equal(before, state.ToJsonString());
        ContentSync.PutBack(state, () => throw new InvalidOperationException("no"));
        Assert.Equal(before, state.ToJsonString());
        // also half way through its list
        static IEnumerable<(string, Guid, string, string)> Half()
        {
            yield return ("templates", Guid.NewGuid(), "n", ModelField);
            throw new InvalidOperationException("no");
        }
        ContentSync.PutBack(state, () => [.. Half()]);
        Assert.Equal(before, state.ToJsonString());
        ContentSync.PutBack(state, () => []);
        Assert.Equal(before, state.ToJsonString());
    }

    // ---- the handshake -----------------------------------------------------------------------------------------------

    private sealed class Net : INetTransport, NetAdmission.IGate
    {
        public readonly ConcurrentQueue<(uint Peer, byte[] Frame)> Frames = new();
        public int Send(uint peer, byte[] frame) { Frames.Enqueue((peer, frame)); return NetNative.Ok; }
        public NetNative.Status Status() => new() { Roles = NetNative.RoleServer, MaxFrame = 1200 };
        public NetNative.PeerInfo? Info(uint peer) => new NetNative.PeerInfo { Peer = peer };
        public int Kick(uint peer, uint reason) => NetNative.Ok;
        public int Set(uint mode) => NetNative.Ok;
        public int Release(uint peer) => NetNative.Ok;
        public NetNative.GateInfo Read() => new() { Caps = NetNative.GateCanHold | NetAdmission.GateCanHoldAll };
    }

    private sealed class NoMods : IModsBackend
    {
        public IReadOnlyList<ModEntry> All => [];
        public ModSide Side => ModSide.Server;
        public ModEntry? Get(string id) => null;
        public ModStats Stats(string id) => default;
        public bool Send(ModContext? sender, string targetId, string method, object? payload) => false;
        public Task<ModOperationResult> Request(ModOperation op, string arg) => throw new NotSupportedException();
        public void Request(ModOperation op, string arg, Action<ModOperationResult> done, ModContext? caller) => throw new NotSupportedException();
    }

    // a player with these handshake properties joins a server whose mod has the door: why it was refused (null: it is in), what the server sent it and logged
    private static (string? Refused, Wire.Welcome? Welcome, string Log) Join(ModSyncPolicy? policy, IReadOnlyDictionary<string, string> player)
    {
        const uint Peer = 0xD7;
        using var server = new FurnitureWorld(client: false);
        server.Define("door", FurnitureWorld.Door());
        server.Define("chest", FurnitureWorld.Chest());
        server.Ready();
        var net = new Net();
        var mods = ModsBackend.Current;
        NetNative.TestTransport = net;
        NetEngine.TestServerRole = true;
        NetAdmission.ResetForTests();
        NetAdmission.TestGate = net;
        ModsBackend.Current = new NoMods();
        try
        {
            NetEngine.UseConfigForTests(policy is { } p ? new NetworkConfig { ModSync = p, Advertise = false } : new NetworkConfig { Advertise = false });
            NetEngine.OnPeer(Peer, true);
            NetEngine.OnFrame(Peer, Wire.EncodeHello(new Wire.Hello(Wire.Protocol, "test", 7, [], [], player)));
            byte[]? Last(Wire.Type type) => net.Frames.Where(s => s.Peer == Peer && Wire.TryHeader(s.Frame, out var t) && t == type).Select(s => s.Frame).LastOrDefault();
            return (Last(Wire.Type.Reject) is { } r ? Wire.DecodeReject(r).Reason : null, Last(Wire.Type.Welcome) is { } ok ? Wire.DecodeWelcome(ok) : null, string.Join("\n", server.Log));
        }
        finally
        {
            NetEngine.OnPeer(Peer, false);
            NetAdmission.ResetForTests();
            NetAdmission.TestGate = null;
            NetEngine.UseConfigForTests(new NetworkConfig());
            NetNative.TestTransport = null;
            NetEngine.TestServerRole = null;
            ModsBackend.Current = mods;
        }
    }

    [Fact]
    public void A_player_with_the_same_files_joins_and_learns_the_servers_doors()
    {
        var same = Sent(Machine(client: true));
        var (refused, welcome, _) = Join(null, same);
        Assert.Null(refused);
        foreach (var (key, value) in same) Assert.Equal(value, welcome!.Properties[key]);
    }

    [Theory]
    [InlineData(ModSyncPolicy.Refuse)]
    [InlineData(ModSyncPolicy.Warn)]
    [InlineData(null)]
    public void A_player_whose_door_differs_or_is_missing_is_refused_as_with_npc_bodies(ModSyncPolicy? policy)
    {
        Assert.Contains("door \"door\" of the mod furniture-fixture", Join(policy, Sent(Machine(client: true, files: AnotherLeaf))).Refused);
        Assert.Contains("your game does not have it", Join(policy, new Dictionary<string, string>()).Refused);
    }

    [Fact]
    public void modSync_off_lets_them_in_and_the_log_says_so()
    {
        var (refused, _, log) = Join(ModSyncPolicy.Off, Sent(Machine(client: true, files: AnotherLeaf)));
        Assert.Null(refused);
        Assert.Contains("joins with another door animation (modSync off): This server's door \"door\"", log);
    }

    [Fact]
    public void Without_the_list_the_same_doors_still_agree_and_others_are_refused_with_the_reason()
    {
        // a handshake too big for its frame goes without the list (HandshakeFit.DoorList); the hash and the count stay
        static IReadOnlyDictionary<string, string> Cut(IReadOnlyDictionary<string, string> all) =>
            all.Where(p => p.Key != HandshakeFit.DoorList).ToDictionary(p => p.Key, p => p.Value);
        var player = Machine(client: true);
        Assert.Null(Join(null, Cut(Sent(player))).Refused);
        Assert.Contains("too many doors of its own to tell whether it has this one", Join(null, Cut(Sent(Machine(client: true, files: AnotherLeaf)))).Refused);
        // the server's side without it: a door it says nothing of stays as it is
        Assert.Empty(FurnitureGate.PutBack(player, Cut(Sent(Machine(client: false)))));
        Assert.Empty(FurnitureGate.PutBack(player, Cut(Sent(Machine(client: false, files: AnotherLeaf)))));
    }

    [Fact]
    public void A_player_with_another_chest_joins()
    {
        Assert.Null(Join(null, Sent(Machine(client: true, files: w => File.Delete(w.Cooked("chestLid.graph.json"))))).Refused);
    }
}
