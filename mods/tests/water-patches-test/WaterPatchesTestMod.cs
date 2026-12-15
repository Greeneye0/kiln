// SPDX-License-Identifier: MIT
// Disposable lab only. Put a file named "baseline" in this mod directory to read the same fields without patching.
using Kiln;

namespace WaterPatchesTest;

public sealed class WaterPatchesTestMod : Mod
{
    // Part 0 of WaterDispenser_4096_stone and WaterDrain_ground_1024_ancient_PLAYER on 27235125.
    private static readonly Guid Source = Guid.Parse("145769ca-546e-4a5d-a717-52e084a561ad");
    private static readonly Guid Sink = Guid.Parse("08562e59-f561-4ea8-bc3e-eff0fd8d1db6");
    private bool Baseline => File.Exists(Path.Combine(Context.Info.Directory, "baseline"));

    private static readonly Guid World = new("509feadb-4c60-425f-9c7c-deeefd9b6920");
    private static readonly Guid Table = new("82706b40-61b1-4b8f-8b23-dcec6971bda1");

    public override void OnBoot(BootContext boot)
    {
        if (Baseline) return;
        var definitions = BootDefinitions.For(boot);
        void Stage(string key, ResourcePatchBlock patch)
        {
            var result = definitions.Define(key, patch);
            if (!result.Ok) throw new InvalidOperationException(result.Reason);
        }
        Stage("soil", WaterPatches.Materials(World, new Dictionary<byte, WaterBehaviour> { [1] = WaterBehaviour.Waterproof }));
        Stage("source", WaterPatches.Dispenser(Source, 512));
        Stage("drain", WaterPatches.Drain(Sink, 768));
        Stage("charge", WaterPatches.ChargeAmount(Table, 32));
    }

    public override void OnLoad()
    {
        if (Mods.Side == ModSide.Server) _ = ReadBack();
    }

    private static uint Volume(Guid template, string type, string field)
    {
        var row = ReflectedResources.Get(template, "keen::ecs::TemplateResource")
            ?? throw new InvalidOperationException($"missing {template}");
        int slot = Enumerable.Range(0, row.Count("components"))
            .Single(i => row.VariantType($"components[{i}]")?.Name == type);
        return row.Get<uint>($"components[{slot}].{field}");
    }

    private async Task ReadBack()
    {
        try
        {
            for (int i = 0; i < 120; ++i) await Context.Scheduler.NextTick();
            var first = Water.BehaviourOf(1);
            var neighbour = Water.BehaviourOf(9);
            var amount = Items.Fuel.ReadUnitsPerCharge();
            var source = Volume(Source, "WaterDispenser", "sourceVolume");
            var drain = Volume(Sink, "WaterDrain", "drainVolume");
            var baseline = Baseline;
            var ok = first == (baseline ? WaterBehaviour.FastDrain : WaterBehaviour.Waterproof)
                && neighbour == WaterBehaviour.FastDrain && amount == (baseline ? 64u : 32u)
                && source == (baseline ? 4096u : 512u) && drain == (baseline ? 1024u : 768u);
            Log.Info($"water-patches-test baseline={baseline} material1={first} material9={neighbour} charge={amount} source={source} drain={drain}");
            Log.Info($"water-patches-test done {(ok ? "PASS" : "FAIL")}");
        }
        catch (Exception e) { Log.Error($"water-patches-test done FAIL {e}"); }
    }
}
