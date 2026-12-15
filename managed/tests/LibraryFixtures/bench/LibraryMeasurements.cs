// SPDX-License-Identifier: MIT
// This source is copied into the two temporary Host.Tests trees by managed.sh.
// It deliberately uses only the API present at the pinned baseline.
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Xunit;

namespace Kiln.Host.Tests;

public sealed partial class LibraryMeasurements : ModsFixture
{
    private TextWriter _rows = null!;

    [Fact]
    public void Measure()
    {
        var output = Environment.GetEnvironmentVariable("KILN_MEASURE_OUT")!;
        using var rows = new StreamWriter(File.Open(output, FileMode.CreateNew));
        _rows = rows;
        if (Environment.GetEnvironmentVariable("KILN_MEASURE_ARM") == "dynamic")
        {
            Contributions();
            return;
        }

        var host = new FakeHost();
        ModManager? manager = null;
        Sample("empty-start", 1, _ =>
        {
            manager = NewManager(host);
            manager.LoadAll();
        });
        using var running = manager!;
        Assert.Empty(running.Mods);
        ulong index = 0;
        void Step(int _) => running.Pre(Tick(++index), []);
        for (var i = 0; i < 1024; ++i) Step(i);
        Sample("empty-tick", 100_000, Step);
        Sample("empty-stop", 1, _ => running.UnloadAll("done"));

        foreach (int count in new[] { 0, 1, 8, 32 })
        {
            var registry = new PointRegistry();
            var point = registry.Define<int, int>("market", "api.price", PointMode.Override, true);
            for (var i = 0; i < count; ++i)
                registry.Extend<int, int>("listener" + i, "market:api.price",
                    (_, value) => (PointVerdict.Set, Change(value)));
            Chain(count, input => point.Decide(input, input).Value);
        }
    }

    partial void Contributions();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Change(int value) => value + 1;

    private void Chain(int count, Func<int, int> dispatch)
    {
        void Check(int i)
        {
            if (dispatch(i) != i + count) throw new InvalidOperationException("Incorrect ordered answer");
        }
        for (var i = 0; i < 1024; ++i) Check(i);
        Sample("modifier", count == 32 ? 8_000 : 32_000, Check, count, 1, count);
    }

    private void Sample(string name, int iterations, Action<int> work, int links = 0,
                        int providers = 0, int consumers = 0, Func<int>? slots = null)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        var start = Stopwatch.GetTimestamp();
        for (int i = 0; i < iterations; ++i) work(i);
        var ns = (Stopwatch.GetTimestamp() - start) * 1_000_000_000d / Stopwatch.Frequency;
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        var rss = Environment.WorkingSet;
        var used = slots?.Invoke() ?? 0;
        _rows.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{name}\ttick\t1\t{links}\t{providers + consumers}\t0\t{iterations}\t{ns / iterations:F9}\t-\t{bytes}\t{rss}\t{used}\t{providers}\t{consumers}"));
    }
}
