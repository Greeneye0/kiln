// SPDX-License-Identifier: MIT
// Crash reports are named by the millisecond: reports that several threads write at the same moment are all kept,
// each with its own text, and none is left half-written as a .tmp.
using Kiln.Host;
using Xunit;

namespace Kiln.Host.Tests;

public sealed class CrashReportNameTests
{
    [Fact]
    public void Reports_written_at_the_same_moment_on_several_threads_are_all_kept()
    {
        var dir = Path.Combine(Path.GetTempPath(), "kiln-crash-names-" + Guid.NewGuid().ToString("N"));
        try
        {
            const int Bursts = 5, Threads = 8;
            var paths = new System.Collections.Concurrent.ConcurrentBag<string?>();
            for (var burst = 0; burst < Bursts; burst++)
            {
                var reports = new CrashReports(dir, null, () => "Kiln: test\n", () => "  mod\n");
                using var start = new Barrier(Threads);
                var b = burst;
                var threads = Enumerable.Range(0, Threads).Select(i => new Thread(() =>
                {
                    start.SignalAndWait();
                    paths.Add(reports.Write("mod-disabled", $"report {b}.{i}", "details"));
                })).ToList();
                threads.ForEach(t => t.Start());
                threads.ForEach(t => t.Join());
            }

            Assert.All(paths, p => Assert.NotNull(p));
            Assert.Equal(Bursts * Threads, paths.Distinct().Count());
            var files = Directory.GetFiles(dir, "crash-*.txt");
            Assert.Equal(Bursts * Threads, files.Length);
            var titles = files.Select(f => File.ReadAllLines(f).Single(l => l.StartsWith("Description: ", StringComparison.Ordinal)))
                .OrderBy(t => t, StringComparer.Ordinal).ToArray();
            var expected = Enumerable.Range(0, Bursts).SelectMany(b => Enumerable.Range(0, Threads).Select(i => $"Description: report {b}.{i}"))
                .OrderBy(t => t, StringComparer.Ordinal).ToArray();
            Assert.Equal(expected, titles);
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void The_same_timestamp_can_hold_the_full_report_budget()
    {
        var dir = Directory.CreateTempSubdirectory("kiln-reports-");
        try
        {
            var name = Path.Combine(dir.FullName, "crash-same-time");
            var place = typeof(CrashReports).GetMethod("Place", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            for (var i = 0; i < CrashReports.MaxPerRun; i++)
            {
                var tmp = name + ".tmp";
                File.WriteAllText(tmp, $"report {i}");
                var path = Assert.IsType<string>(place.Invoke(null, [tmp, name]));
                Assert.Equal($"report {i}", File.ReadAllText(path));
            }
            Assert.Equal(CrashReports.MaxPerRun, dir.GetFiles("*.txt").Length);
            Assert.Empty(dir.GetFiles("*.tmp"));
        }
        finally { dir.Delete(true); }
    }
}
