// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Host.Tests;

/// <summary>What the game's own log lines say about its memory: the video memory it holds, and models and textures it had no
/// room for. The lines' formats are the game's (from a player's log and the game's own strings).</summary>
public sealed class GameMemoryLinesTests
{
    private static readonly string[] Warnings = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "fixtures", "model_room_warnings.txt"));

    private const string AllocFailed = "[render] could not allocate 1048576 bytes of mesh data (free: 512 bytes)";
    private static string NoVertexData(string name) => $"[model_loader] could not create gpu vertex data of model '{name}'!";
    private static string NotLoaded(string name) => $"[model_loader] Model '{name}' could not be loaded!";

    private sealed class Run
    {
        public readonly List<string> Said = [];
        public long Now = 100_000;
        public readonly GameMemoryLines Lines;
        public int Asked, RanOut;
        public Run() => Lines = new(Said.Add, name =>
        {
            Asked++;
            return name.StartsWith("cave_", StringComparison.Ordinal) ? "Big Mod" : null;
        }, () => Now, () => RanOut++);
        public void Feed(params string[] lines)
        {
            foreach (var l in lines) Lines.Line(l);
        }
    }

    private static void Model(Run run, string name) => run.Feed(AllocFailed, NoVertexData(name), NotLoaded(name));

    [Fact]
    public void A_mods_model_with_no_room_is_named_once_and_the_rest_counted()
    {
        var run = new Run();
        Model(run, "cave_wyrm_body");
        Model(run, "cave_wyrm_wing");
        Model(run, "cave_wyrm_body");  // the game tries again: the same model
        Assert.Empty(run.Said);  // nothing is said on the log's thread
        run.Lines.Drain();
        Assert.Equal([Warnings[0]], run.Said);
        Assert.Equal(2, run.Lines.ModelsMissed);
        Model(run, "rock_01");
        run.Lines.Drain();
        Assert.Single(run.Said);
        Assert.Equal(3, run.Lines.ModelsMissed);
    }

    [Fact]
    public void A_model_Kiln_does_not_know_is_named_without_a_mod()
    {
        var timed = new Run();  // a time before the game's line changes nothing
        timed.Feed("[I 00:12:01,000] " + AllocFailed, "[I 00:12:01,000] " + NotLoaded("cave_wyrm_body"));
        timed.Lines.Drain();
        Assert.Equal([Warnings[0]], timed.Said);
        var unknown = new Run();
        unknown.Feed(AllocFailed, NotLoaded("rock_01"));
        unknown.Lines.Drain();
        Assert.Equal([Warnings[1].Replace("cave_wyrm_body", "rock_01")], unknown.Said);
    }

    [Fact]
    public void Room_that_ran_out_with_no_model_named_is_said_after_a_moment()
    {
        var run = new Run();
        run.Feed(AllocFailed);
        run.Lines.Drain();
        Assert.Empty(run.Said);  // the model's line may be on its way
        run.Now += 5000;
        run.Lines.Drain();
        run.Lines.Drain();
        Assert.Equal([Warnings[2]], run.Said);
        Assert.Equal(1, run.Lines.ModelsMissed);
    }

    [Fact]
    public void A_mods_model_that_failed_without_a_room_line_is_said_apart_and_a_game_model_not_at_all()
    {
        var run = new Run();
        run.Feed(NotLoaded("rock_01"));
        run.Lines.Drain();
        Assert.Empty(run.Said);
        run.Feed(NotLoaded("cave_wyrm_body"), NotLoaded("cave_wyrm_wing"));
        run.Lines.Drain();
        Assert.Equal([Warnings[3]], run.Said);
        Assert.Equal(0, run.Lines.ModelsMissed);
        Model(run, "cave_wyrm_body");  // then the room does run out: its own warning
        run.Lines.Drain();
        Assert.Equal([Warnings[3], Warnings[0]], run.Said);
    }

    [Fact]
    public void The_first_model_without_room_asks_for_a_look_soon_and_only_the_first()
    {
        var run = new Run();
        run.Feed("[render] could not allocate 4096 bytes of voxel mesh data (free: 0 bytes)", NotLoaded("rock_01"));
        Assert.Equal(0, run.RanOut);
        Model(run, "cave_wyrm_body");
        Model(run, "cave_wyrm_wing");
        Assert.Equal(1, run.RanOut);
    }

    [Fact]
    public void Hundreds_of_failed_models_are_looked_up_a_few_at_a_time_and_give_one_warning()
    {
        var run = new Run();
        for (var i = 0; i < 300; i++) run.Feed(NotLoaded($"rock_{i:000}"));
        run.Feed(NotLoaded("cave_wyrm_body"));
        run.Lines.Drain();
        Assert.Equal(50, run.Asked);
        for (var i = 0; i < 6; i++) run.Lines.Drain();
        Assert.Equal([Warnings[3]], run.Said);
        run.Feed(NotLoaded("cave_wyrm_wing"));
        run.Lines.Drain();
        Assert.Equal(301, run.Asked);  // said once: no more names are looked up
    }

    [Fact]
    public void A_hundred_models_without_room_are_one_warning_and_a_count()
    {
        var run = new Run();
        for (var i = 0; i < 100; i++) Model(run, $"cave_{i:000}");
        run.Lines.Drain();
        run.Lines.Drain();
        Assert.Single(run.Said);
        Assert.Equal(100, run.Lines.ModelsMissed);
        Assert.EndsWith(", no room for 100 models", MemoryLine.Text(new() { Dotnet = 1 << 20, ModelsMissed = run.Lines.ModelsMissed }));
    }

    [Fact]
    public void Terrain_and_other_lines_are_not_models()
    {
        var run = new Run();
        run.Feed("[render] could not allocate 4096 bytes of voxel mesh data (free: 0 bytes)",
            "[game_ui] Could not create texture 'icon'", "Model 'x' could not be loaded", "");
        run.Now += 60_000;
        run.Lines.Drain();
        Assert.Empty(run.Said);
        Assert.Equal((0, 0), (run.Lines.ModelsMissed, run.Lines.TexturesMissed));
    }

    [Fact]
    public void Textures_not_made_are_counted_once_each()
    {
        var run = new Run();
        run.Feed("[graphics] Could not create texture 'kiln_big-mod_a'", "[graphics] Could not create texture 'kiln_big-mod_a'",
            "[texture_loader] Failed to create texture id 'kiln_big-mod_b', out of (map) memory!",
            "[texture_loader] Failed to create texture id 'kiln_big-mod_a', out of (free list) memory!");
        run.Lines.Drain();
        Assert.Equal(2, run.Lines.TexturesMissed);
        Assert.Empty(run.Said);  // kiln.vfx says why, with the mod and the room
    }

    [Fact]
    public void The_games_video_memory_is_the_latest_total_of_each_type_on_the_card()
    {
        var run = new Run();
        Assert.Null(run.Lines.GameVideo);
        run.Feed("[graphics] created device memory '': 0x000001001d328428 size:4,194,304 type:5 prio:Highest total(type:5):4,194,304");
        Assert.Null(run.Lines.GameVideo);  // which types are on the card is not known
        run.Feed("[graphics] Vulkan Memory Type #0: heapIndex: 1, deviceLocal: false, hostVisible: false, hostCoherent: false, hostCached: false",
            "[graphics] Vulkan Memory Type #1: heapIndex: 0, deviceLocal: true, hostVisible: false, hostCoherent: false, hostCached: false",
            "[graphics] Vulkan Memory Type #3: heapIndex: 1, deviceLocal: false, hostVisible: true, hostCoherent: true, hostCached: false",
            "[graphics] Vulkan Memory Type #5: heapIndex: 0, deviceLocal: true, hostVisible: true, hostCoherent: true, hostCached: false",
            "[I 00:00:02,325] [graphics] created device memory '': 0x000001001d328518 size:14,848 type:1 prio:Normal total(type:1):7,051,136,672",
            "[graphics] created device memory '': 0x000001001d328488 size:92,274,688 type:3 prio:Highest total(type:3):92,274,688");
        Assert.Equal(7_051_136_672 + 4_194_304, run.Lines.GameVideo);
        run.Feed("[graphics] freed device memory '': 0x000001001d97fbf8 size:67,108,864 type:1 prio:High total(type:1):5,170,884,800");
        Assert.Equal(5_170_884_800 + 4_194_304, run.Lines.GameVideo);
        // digits parted in another way are no total: the number would be 6 bytes
        run.Feed("[graphics] created device memory '': 0x000001001d97fbf8 size:67.108.864 type:1 prio:High total(type:1):6.170.884.800");
        Assert.Equal(5_170_884_800 + 4_194_304, run.Lines.GameVideo);
    }
}
