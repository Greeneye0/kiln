// SPDX-License-Identifier: MIT
// One settings mod of the crowd: every kind of setting there is, two files, a program of its own. Each folder beside this one builds it under its own name.
using Kiln;

namespace CrowdSettings;

public enum Motion { Still, Fountain, Cascade }

public sealed class Fountain
{
    [Comment("How the water moves.")] public Motion Motion { get; set; } = Motion.Fountain;
    [Comment("Metres."), Range(1, 9, 0.5, Unit = "m"), ShowWhen(nameof(Motion), Motion.Fountain, Motion.Cascade)] public float Height { get; set; } = 3;
    [Comment("A number to begin with."), ShowWhen(nameof(Motion), Motion.Cascade, Greyed = true)] public int Seed { get; set; } = 7;
}

public sealed class CrowdConfig
{
    [Comment("Never picked up."), ItemPicker] public List<string> Skip { get; set; } = ["Material_T1_Twigs"];
    [Comment("The bait."), ItemPicker("Materials", "Consumables")] public uint Bait { get; set; }
    [Comment("How many."), Range(1, 20)] public int Count { get; set; } = 5;
    [Comment("The fountain."), Collapsed] public Fountain Fountain { get; set; } = new();
}

public sealed class CrowdServerConfig
{
    [Comment("For how long.")] public TimeSpan Wait { get; set; } = TimeSpan.FromMinutes(5);
    [Comment("Where it is on."), Synced] public Dictionary<string, bool> Places { get; set; } = new() { ["meadow"] = true };
}

public sealed class SettingsMod : Mod
{
    private int _runs;

    public override void OnLoad()
    {
        var own = Config.Register<CrowdConfig>();
        var server = Config.Register<CrowdServerConfig>(ConfigKind.Server);
        EcsPrograms.Bind("crowd", _ => Interlocked.Increment(ref _runs));
        Log.Info($"{Context.Info.Id}: SETTINGS {{\"count\": {own.Value.Count}, \"motion\": \"{own.Value.Fountain.Motion}\", \"minutes\": {server.Value.Wait.TotalMinutes}}}");
        _ = Tell();
    }

    private async Task Tell()
    {
        while (Volatile.Read(ref _runs) == 0) await Context.Scheduler.NextTick();
        Log.Info($"{Context.Info.Id}: PROGRAM {{\"runs\": true}}");
    }
}
