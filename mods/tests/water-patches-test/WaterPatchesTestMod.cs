// SPDX-License-Identifier: MIT
// Disposable lab only. Put a file named "baseline" in this mod directory to read the same fields without patching.
using Kiln;

namespace WaterPatchesTest;

public sealed class WaterPatchesTestMod : Mod
{
    // Part 0 of WaterDispenser_4096_stone and WaterDrain_ground_1024_ancient_PLAYER on 27235125 and 27410843.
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
            if (File.Exists(Path.Combine(Context.Info.Directory, "lake-roundtrip")))
                ok &= await ProbeLakes();
            Log.Info($"water-patches-test done {(ok ? "PASS" : "FAIL")}");
        }
        catch (Exception e) { Log.Error($"water-patches-test done FAIL {e}"); }
    }

    // A fresh headless world can have no active lake. Report that separately from a successful target readback.
    private async Task<bool> ProbeLakes()
    {
        if (!Water.LakesAvailable)
        {
            Log.Error("water-patches-test lake service unavailable");
            return false;
        }
        string? last = null;
        int peak = -1;
        bool tried = false;
        for (int attempt = 0; attempt < 300; ++attempt)
        {
            var snapshot = Water.Lakes();
            if (attempt == 0 || (snapshot.Ok && peak < 0))
                Log.Info($"water-patches-test lake list ok={snapshot.Ok} count={snapshot.Lakes.Count} reason={snapshot.Reason}");
            last = snapshot.Reason;
            if (!snapshot.Ok && last is not ("WorldNotReady" or "WaterBusy" or "FrameBudget")) return false;
            if (snapshot.Ok) peak = Math.Max(peak, snapshot.Lakes.Count);
            var lake = snapshot.Lakes.FirstOrDefault(x => x.KeepHeightY > x.Min.Y);
            if (lake == null && attempt >= 150)
                lake = snapshot.Lakes.FirstOrDefault(x => x.KeepHeightY == null && x.AverageSurfaceY > x.Min.Y);
            if (lake != null)
            {
                tried = true;
                var target = (lake.KeepHeightY ?? lake.AverageSurfaceY) + 0.125;
                var changed = Water.SetLakeLevel(lake, target);
                if (changed.Reason is "WaterBusy" or "FrameBudget") { await Context.Scheduler.NextTick(); continue; }
                if (changed.Lake is not { } updated)
                {
                    Log.Error($"water-patches-test lake change refused {changed.Reason}");
                    return false;
                }
                var after = Water.Lakes().Lakes.SingleOrDefault(x => x.Id == lake.Id);
                var released = Water.ReleaseLakeLevel(updated);
                var free = Water.Lakes().Lakes.SingleOrDefault(x => x.Id == lake.Id);
                var restored = lake.KeepHeightY is double prior
                    ? Water.SetLakeLevel(released.Lake ?? updated, prior) : released;
                Log.Info($"water-patches-test lake id={lake.Id} prior={lake.KeepHeightY} changed={after?.KeepHeightY} released={released.Ok} restored={restored.Lake?.KeepHeightY} reason={released.Reason ?? restored.Reason}");
                return after?.KeepHeightY == target && released.Ok && free is { KeepHeightY: null }
                    && restored.Ok && restored.Lake?.KeepHeightY == lake.KeepHeightY;
            }
            // A headless server starts ticking mods well before its water simulation is ready.
            for (var tick = 0; tick < 4; ++tick) await Context.Scheduler.NextTick();
        }
        Log.Info($"water-patches-test lake write SKIPPED (no ready target) peak={peak} last={last}");
        return !tried && peak == 0;
    }
}
