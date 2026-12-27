// SPDX-License-Identifier: MIT
// What one data pass of blocks/*.json costs: allocated bytes, collections by generation, GC pause and time, per block kind.
// A bench, not a time limit: it asserts only that the blocks compile. The natives are not here (the registrations go to a
// counting sink), so what kiln.content, kiln.assets and kiln.vfx allocate for a block is not in the numbers.
//   KILN_BLOCKS_BENCH=<dir of mod folders, each with blocks/> measures real mods' blocks instead of the generated ones.
using System.Diagnostics;
using System.Runtime;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

public sealed class BlocksPassCostTests : IDisposable
{
    // The mix of the biggest mod list in the player reports (480 blocks in one mod: half VFX, then statuses, perks, spells).
    private const int Vfx = 48, Statuses = 16, Perks = 16, Spells = 14, Abilities = 4;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "kiln-blocks-cost-" + Guid.NewGuid().ToString("N"));
    private readonly Lowered.ILoweredSink? _sink = Lowered._sinkOverride;

    public void Dispose()
    {
        Lowered._sinkOverride = _sink;
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private sealed class CountingSink : Lowered.ILoweredSink
    {
        public int Count;
        public void Program(ulong owner, Guid guid, byte[] blob) => Count++;
        public void Clone(ulong owner, string section, JsonObject def) => Count++;
        public void Item(ulong owner, ItemDefinition d) => Count++;
        public void Recipe(ulong owner, RecipeDefinition d) => Count++;
    }

    private sealed class Cost
    {
        public long Bytes, Ticks;
        public int Gen0, Gen1, Gen2, Blocks;
        public double PauseMs;

        public override string ToString() =>
            $"{Blocks,4} blocks {Bytes / 1048576.0,8:F1} MB {(Blocks == 0 ? 0 : Bytes / 1024.0 / Blocks),7:F1} KB/block " +
            $"gc {Gen0}/{Gen1}/{Gen2} pause {PauseMs,6:F1} ms time {Ticks * 1000.0 / Stopwatch.Frequency,7:F1} ms";
    }

    private static Cost Measure(Action run)
    {
        var bytes = GC.GetTotalAllocatedBytes(precise: true);
        var (g0, g1, g2) = (GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
        var pause = GC.GetTotalPauseDuration();
        var at = Stopwatch.GetTimestamp();
        run();
        var ticks = Stopwatch.GetTimestamp() - at;
        return new Cost
        {
            Ticks = ticks, Bytes = GC.GetTotalAllocatedBytes(precise: true) - bytes,
            Gen0 = GC.CollectionCount(0) - g0, Gen1 = GC.CollectionCount(1) - g1, Gen2 = GC.CollectionCount(2) - g2,
            PauseMs = (GC.GetTotalPauseDuration() - pause).TotalMilliseconds,
        };
    }

    private List<string> Folders()
    {
        if (Environment.GetEnvironmentVariable("KILN_BLOCKS_BENCH") is { Length: > 0 } real)
            return Directory.GetDirectories(real).Where(d => Directory.Exists(Path.Combine(d, "blocks"))).Order(StringComparer.Ordinal).ToList();
        var dir = Path.Combine(_root, "generated");
        Directory.CreateDirectory(Path.Combine(dir, "blocks"));
        Directory.CreateDirectory(Path.Combine(dir, "vfx"));
        File.WriteAllBytes(Path.Combine(dir, "vfx", "glow.png"), Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg=="));
        File.WriteAllText(Path.Combine(dir, "blocks", "generated.json"), Generated());
        return [dir];
    }

    private static string Generated()
    {
        const string texts = """ "texts": { "fr": { "name": "Entravé", "description": "Les esprits le retiennent." }, "de": { "name": "Gebremst", "description": "Die Geister zerren an ihm." } } """;
        var j = new StringBuilder("{ \"format\": 1");
        void Section(string name, int count, Func<int, string> block)
        {
            j.Append(", \"").Append(name).Append("\": {");
            for (var i = 0; i < count; i++) j.Append(i == 0 ? "" : ",").Append('"').Append(name).Append('-').Append(i).Append("\": ").Append(block(i));
            j.Append('}');
        }
        Section("vfx", Vfx, i => """{ "particles": [ { "rate": 70, "maxCount": 180, "lifetime": [1.6, 2.4], "shape": { "ring": 8 }, "spread": { "cone": 8 }, "speed": [0.5, 1.1], "size": { "linear": [0.16, 0.04] }, "alpha": { "keys": [[0, 0], [0.2, 0.9], [1, 0]] }, "color": ["#fff3c8", "#ffd27a", "#bfe4ff"], "intensity": 1.8, "blend": "additive", "texture": "vfx/glow.png" } ] }""");
        Section("statuses", Statuses, i => $$"""{ "name": "Hindered {{i}}", "description": "It moves a third slower.", "kind": "debuff", "seconds": 2, "tags": ["slow"], "modifies": { "move-speed": -0.33 }, {{texts}} }""");
        Section("perks", Perks, i => $$"""{ "name": "Grace {{i}}", "description": "Also heals your side.", "value": "8", "icon": "Perk_Recharge_Health_T4", "modifies": { "0c7b5b67-faa3-5138-b8f3-2ea12fd7d75f": 5 }, {{texts}} }""");
        Section("spells", Spells, i => $$"""{ "name": "Ward {{i}}", "description": "Half damage from fire.", "cast": { "manaCost": 30, "vfx": "vfx-{{i}}" }, "delivery": { "type": "self", "effects": [ { "applies": "statuses-{{i}}" } ] }, {{texts}} }""");
        Section("abilities", Abilities, i => $$"""{ "name": "Siphon {{i}}", "description": "Takes some of the ward back.", "aim": "self", "delivery": { "type": "self", "effects": [ { "applies": "statuses-{{i}}" } ] }, {{texts}} }""");
        return j.Append('}').ToString();
    }

    [Fact]
    public void The_data_pass_of_a_big_mod_list_and_what_it_costs()
    {
        var output = TestContext.Current.TestOutputHelper!;
        Lowered._sinkOverride = new CountingSink();  // per thread: set on the one that compiles
        var folders = Folders();
        var all = new List<string>();
        output.WriteLine($"server GC {GCSettings.IsServerGC}, latency {GCSettings.LatencyMode}, {Environment.ProcessorCount} processors");
        // pass 1 is the process's first compile (JIT, System.Text.Json's metadata per block type), pass 2 the same work again
        foreach (var pass in new[] { 1, 2 })
        {
            var mods = folders.Select(f => (Folder: f, Mod: new ModBlocks(Path.GetFileName(f) + (pass == 1 ? "" : "-again"), 7) { ManifestClients = "mod", BootDirectory = f })).ToList();
            var read = Measure(() => mods.ForEach(m => BlockJson.Read(m.Mod, m.Folder)));
            var kinds = new SortedDictionary<string, Cost>(StringComparer.Ordinal);
            string? kind = null;
            long bytes = 0, at = 0;
            void Close()
            {
                if (kind is null) return;
                if (!kinds.TryGetValue(kind, out var c)) kinds[kind] = c = new();
                c.Blocks++;
                c.Bytes += GC.GetAllocatedBytesForCurrentThread() - bytes;
                c.Ticks += Stopwatch.GetTimestamp() - at;
            }
            var compiled = 0;
            var compile = Measure(() =>
            {
                foreach (var (folder, mod) in mods)
                {
                    compiled += BlockJson.LoadMod(mod, folder, (section, _) =>
                    {
                        Close();
                        kind = section;
                        (bytes, at) = (GC.GetAllocatedBytesForCurrentThread(), Stopwatch.GetTimestamp());
                    });
                    Close();
                    kind = null;
                }
            });
            (read.Blocks, compile.Blocks) = (compiled, compiled);
            output.WriteLine($"pass {pass} read:    {read}");
            output.WriteLine($"pass {pass} compile: {compile}");
            foreach (var (name, c) in kinds) output.WriteLine($"pass {pass}   {name,-14} {c}");
            var errors = mods.SelectMany(m => m.Mod.Errors).ToList();
            output.WriteLine($"pass {pass}: {compiled} compiled, {errors.Count} error(s)");
            foreach (var e in errors.Take(8)) output.WriteLine("    " + (e.Length > 300 ? e[..300] : e));
            all.AddRange(errors);
            Assert.True(compiled > 0);
        }
        // real mods may name files and games' entries the bench doesn't have; the generated set must compile whole
        if (Environment.GetEnvironmentVariable("KILN_BLOCKS_BENCH") is not { Length: > 0 }) Assert.Empty(all);
    }
}
