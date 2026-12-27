// SPDX-License-Identifier: MIT
using System.Text.Json;
using Xunit;

namespace Kiln.Host.Tests;

/// <summary>The minute line of the process's and the machine's memory, the by-mod line, and the session's peaks.</summary>
public sealed class MemoryLineTests : IDisposable
{
    private const long MB = 1 << 20, GB = 1L << 30;
    private readonly string _state = Path.Combine(Path.GetTempPath(), "kiln-memory-" + Guid.NewGuid().ToString("N"), "memory.json");

    public void Dispose()
    {
        var dir = Path.GetDirectoryName(_state)!;
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    private static MemoryReading Full() => new()
    {
        Process = 10 * GB, ProcessPeak = 10 * GB + 410 * MB, ProcessCommit = 14 * GB + 102 * MB, ProcessCommitPeak = 15 * GB, Dotnet = 160 * MB, Packages = GB + 20 * MB, Cooked = GB + 174 * MB,
        Effects = 140 * MB, RamFree = 6 * GB - 102 * MB, RamTotal = 31 * GB + 205 * MB, CommitFree = 20 * GB + 102 * MB,
        VideoUsed = 7 * GB + 819 * MB, VideoBudget = 12 * GB, GameVideo = 6 * GB + 614 * MB,
    };

    [Fact]
    public void Every_value_is_in_one_line_in_GB_and_MB()
    {
        Assert.Equal("memory use: process 10.0 GB (peak 10.4 GB, committed 14.1 GB), .NET 160 MB, Kiln 2.3 GB (packages 1.0 GB, cooked files 1.2 GB, " +
                     "effects 140 MB), RAM free 5.9 GB of 31.2 GB, commit free 20.1 GB, video memory 7.8 GB used of a 12.0 GB budget, " +
                     "the game's own video memory 6.6 GB", MemoryLine.Text(Full()));
    }

    [Fact]
    public void A_value_that_could_not_be_read_is_left_out()
    {
        Assert.Equal("memory use: .NET 160 MB, RAM free 5.9 GB", MemoryLine.Text(new() { Dotnet = 160 * MB, RamFree = 6 * GB - 102 * MB }));
        // no peak, no total, no budget; one kind of Kiln's alone is no total of Kiln's
        Assert.Equal("memory use: process 512 MB, Kiln (packages 8 MB), video memory 2.0 GB used",
            MemoryLine.Text(new() { Process = 512 * MB, Packages = 8 * MB, VideoUsed = 2 * GB }));
        // Wine: no commit of the process's or the machine's
        Assert.Equal("memory use: process 512 MB (peak 600 MB), RAM free 1.0 GB of 8.0 GB",
            MemoryLine.Text(new() { Process = 512 * MB, ProcessPeak = 600 * MB, RamFree = GB, RamTotal = 8 * GB }));
        Assert.Equal("memory use: process 512 MB (committed 700 MB)", MemoryLine.Text(new() { Process = 512 * MB, ProcessCommit = 700 * MB }));
        Assert.Equal("", MemoryLine.Text(new()));
        Assert.Equal("", MemoryLine.Text(new() { RamTotal = 32 * GB, VideoBudget = 8 * GB }));
    }

    [Fact]
    public void Models_and_textures_without_room_are_counted_at_the_end()
    {
        Assert.Equal("memory use: .NET 1 MB, no room for 1 model, 1 texture not made",
            MemoryLine.Text(new() { Dotnet = MB, ModelsMissed = 1, TexturesMissed = 1 }));
        Assert.Equal("memory use: .NET 1 MB, no room for 3 models, 2 textures not made",
            MemoryLine.Text(new() { Dotnet = MB, ModelsMissed = 3, TexturesMissed = 2 }));
    }

    [Fact]
    public void The_by_mod_line_is_largest_first_at_most_ten()
    {
        var mods = Enumerable.Range(1, 13).Select(i => new ModMemory($"m{i}", $"Mod {i}", 0, i * MB, 0)).ToList();
        mods.Add(new("big", "Big Mod", GB + 20 * MB, GB + 174 * MB, 40 * MB));
        mods.Add(new("none", "No Bytes", 0, 0, 0));
        var line = MemoryLine.ByMod(mods, 0.42);
        Assert.StartsWith("memory by mod, largest first: Big Mod 2.2 GB (packages 1.0 GB, cooked files 1.2 GB, effects 40 MB), " +
                          "Mod 13 13 MB (cooked files 13 MB), Mod 12 12 MB", line);
        Assert.Contains("Mod 5 5 MB (cooked files 5 MB); and 4 more mods, 10 MB together (read in 0.4 ms)", line);
        Assert.DoesNotContain("Mod 4 ", line);
        Assert.DoesNotContain("No Bytes", line);
        Assert.Null(MemoryLine.ByMod([new("none", "No Bytes", 0, 0, 0)], 0));
    }

    // the host writes through OffTickWriter; a test writes at once, to read it back
    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private sealed class Run
    {
        public readonly List<string> Said = [];
        public MemoryReading Now;
        public IReadOnlyList<ModMemory> Mods = [];
        public readonly MemoryAccount Account;
        public Run(string? state, Func<long>? clock = null) => Account = new(() => Now, () => Mods, Said.Add, state, "client", Write, clock);
    }

    // An earlier start's record, of a session that filled a world: 10 GB process, 12 GB commit.
    private string Recorded(string side = "client")
    {
        var text = "{\"format\":1,\"side\":\"" + side + "\",\"started\":\"2026-12-25T10:00:00.0000000Z\",\"updated\":\"2026-12-25T12:00:00.0000000Z\"," +
                   "\"peaks\":{\"process\":" + 10 * GB + ",\"commit\":" + 12 * GB + ",\"dotnet\":" + 200 * MB + ",\"kiln\":" + GB + "}}";
        Write(_state, text);
        return text;
    }

    // What the main menu holds: far below the record.
    private static MemoryReading Menu() => new() { Process = 2 * GB, ProcessPeak = 3 * GB, ProcessCommit = 3 * GB, ProcessCommitPeak = 4 * GB, Dotnet = 60 * MB };

    [Fact]
    public void The_minute_line_is_said_each_time_and_the_mods_once()
    {
        var run = new Run(null) { Now = Full() };
        run.Account.Minute();
        Assert.Single(run.Said);
        Assert.Equal(MemoryLine.Text(Full()), run.Account.Last);
        run.Mods = [new("a", "A", MB, 0, 0)];  // nothing to say by mod before: said as soon as there is
        run.Account.Minute();
        run.Account.Minute();
        Assert.Equal(3, run.Said.Count(l => l.StartsWith("memory use: ")));
        Assert.Single(run.Said, l => l.StartsWith("memory by mod, largest first: A 1 MB (packages 1 MB)"));
    }

    [Fact]
    public void A_reader_that_throws_costs_that_line_only()
    {
        var said = new List<string>();
        var account = new MemoryAccount(() => throw new InvalidOperationException("no"), () => throw new InvalidOperationException("no"),
            said.Add, _state, "client", Write);
        account.Minute();
        account.Minute();
        Assert.Null(account.Last);
        Assert.False(File.Exists(_state));
        Assert.Single(said);  // said once, not every minute
        Assert.Contains("could not be read", said[0]);
    }

    [Fact]
    public void The_peaks_of_the_session_are_saved_without_a_mods_name()
    {
        var run = new Run(_state) { Now = Full(), Mods = [new("secret-mod", "Secret Mod", MB, MB, MB)] };
        run.Account.Minute();
        run.Now = Full() with { Process = 2 * GB, ProcessPeak = null, VideoUsed = 9 * GB };
        run.Account.Minute();
        var text = File.ReadAllText(_state);
        Assert.DoesNotContain("secret", text, StringComparison.OrdinalIgnoreCase);
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("format").GetInt32());
        Assert.Equal("client", root.GetProperty("side").GetString());
        var peaks = root.GetProperty("peaks");
        Assert.Equal(10 * GB + 410 * MB, peaks.GetProperty("process").GetInt64());  // the highest seen stays
        Assert.Equal(15 * GB, peaks.GetProperty("commit").GetInt64());
        Assert.Equal(9 * GB, peaks.GetProperty("video").GetInt64());
        Assert.Equal(160 * MB, peaks.GetProperty("dotnet").GetInt64());
        Assert.Equal(GB + 20 * MB + GB + 174 * MB + 140 * MB, peaks.GetProperty("kiln").GetInt64());
        Assert.Equal(6 * GB + 614 * MB, peaks.GetProperty("gameVideo").GetInt64());
        Assert.Equal(31 * GB + 205 * MB, root.GetProperty("ramTotal").GetInt64());
        Assert.Equal(12 * GB, root.GetProperty("videoBudget").GetInt64());
    }

    [Fact]
    public void Peaks_that_cannot_be_saved_cost_no_line()
    {
        var said = new List<string>();
        var account = new MemoryAccount(Full, () => [], said.Add, _state, "client", (_, _) => throw new IOException("full disk"));
        account.Minute();
        account.Minute();
        Assert.Equal(2, said.Count(l => l.StartsWith("memory use: ")));
        Assert.Single(said, l => l.Contains("full disk"));
    }

    [Fact]
    public void Kilns_part_gets_smaller_when_its_copies_are_freed()
    {
        var run = new Run(null) { Now = Full() };
        run.Account.Minute();
        run.Now = Full() with { Packages = 0, Cooked = 12 * MB };  // unpacked packages and files served from the disk
        run.Account.Minute();
        Assert.Contains(", Kiln 152 MB (packages 0 MB, cooked files 12 MB, effects 140 MB), ", run.Said[^1]);
    }

    [Fact]
    public void The_peaks_leave_out_what_was_never_read()
    {
        var run = new Run(_state) { Now = new() { Dotnet = MB } };
        run.Account.Minute();
        using var doc = JsonDocument.Parse(File.ReadAllText(_state));
        Assert.Equal(["dotnet"], doc.RootElement.GetProperty("peaks").EnumerateObject().Select(p => p.Name));
        Assert.False(doc.RootElement.TryGetProperty("ramTotal", out _));
    }

    /// <summary>A start that never fills a world must not replace the record of one that did: that is the session the
    /// launcher's warning is for.</summary>
    [Fact]
    public void A_start_that_only_sees_the_menu_keeps_the_earlier_record()
    {
        var before = Recorded();
        var t = 0L;
        var run = new Run(_state, () => t) { Now = Menu() };
        for (; t <= 10 * 60_000; t += 60_000) run.Account.Minute();
        Assert.Equal(before, File.ReadAllText(_state));
        Assert.Equal(10 * GB, run.Account.Previous!.Value.Process);
    }

    /// <summary>A session that ends while its world still loads (it may have run out of memory there) keeps the record too.</summary>
    [Fact]
    public void A_start_that_ends_while_the_world_loads_keeps_the_earlier_record()
    {
        var before = Recorded();
        var t = 1_000L;
        var run = new Run(_state, () => t) { Now = Menu() };
        run.Account.Minute();
        run.Account.WorldStarted();
        foreach (var at in new long[] { 1_000, 20_000, 40_000, 60_999 })
        {
            t = at;
            run.Now = Menu() with { ProcessPeak = 3 * GB + at, ProcessCommitPeak = 4 * GB + at };  // growing, still below the record
            run.Account.Minute();
        }
        Assert.Equal(before, File.ReadAllText(_state));
    }

    /// <summary>A reading a minute after a world started: this session filled a world, its peaks are the record now.</summary>
    [Fact]
    public void A_reading_a_minute_after_a_world_started_replaces_the_record()
    {
        Recorded();
        var t = 1_000L;
        var run = new Run(_state, () => t) { Now = Menu() };
        run.Account.Minute();
        run.Account.WorldStarted();
        t = 61_000;
        run.Now = Menu() with { ProcessPeak = 7 * GB };
        run.Account.Minute();
        using var doc = JsonDocument.Parse(File.ReadAllText(_state));
        var peaks = doc.RootElement.GetProperty("peaks");
        Assert.Equal(7 * GB, peaks.GetProperty("process").GetInt64());  // smaller than the old record, still this session's
        Assert.Equal(4 * GB, peaks.GetProperty("commit").GetInt64());
        Assert.NotEqual("2026-12-25T10:00:00.0000000Z", doc.RootElement.GetProperty("started").GetString());
    }

    /// <summary>A peak above the record's counts at any time, even before a world: process or commit.</summary>
    [Fact]
    public void A_bigger_peak_replaces_the_record_even_in_the_menu()
    {
        Recorded();
        var run = new Run(_state, () => 0) { Now = Menu() };
        run.Account.Minute();
        run.Now = Menu() with { ProcessCommitPeak = 12 * GB + MB };
        run.Account.Minute();
        using var doc = JsonDocument.Parse(File.ReadAllText(_state));
        Assert.Equal(12 * GB + MB, doc.RootElement.GetProperty("peaks").GetProperty("commit").GetInt64());
        Assert.Equal(3 * GB, doc.RootElement.GetProperty("peaks").GetProperty("process").GetInt64());

        Recorded();
        var bigger = new Run(_state, () => 0) { Now = Menu() with { ProcessPeak = 11 * GB } };
        bigger.Account.Minute();
        Assert.Equal(11 * GB, JsonDocument.Parse(File.ReadAllText(_state)).RootElement.GetProperty("peaks").GetProperty("process").GetInt64());
    }

    /// <summary>Without a record of this side, a small one is no worse than none: written at once, as before.</summary>
    [Fact]
    public void Without_a_record_of_this_side_the_first_reading_is_written()
    {
        var run = new Run(_state, () => 0) { Now = Menu() };
        run.Account.Minute();
        Assert.Equal(3 * GB, JsonDocument.Parse(File.ReadAllText(_state)).RootElement.GetProperty("peaks").GetProperty("process").GetInt64());

        Recorded("server");
        var other = new Run(_state, () => 0) { Now = Menu() };
        other.Account.Minute();
        Assert.Equal("client", JsonDocument.Parse(File.ReadAllText(_state)).RootElement.GetProperty("side").GetString());

        Write(_state, "{ not json");
        var broken = new Run(_state, () => 0) { Now = Menu() };
        broken.Account.Minute();
        Assert.Equal(3 * GB, JsonDocument.Parse(File.ReadAllText(_state)).RootElement.GetProperty("peaks").GetProperty("process").GetInt64());
    }

    [Fact]
    public void This_process_has_a_dotnet_heap_and_off_Windows_nothing_else_of_the_machines()
    {
        GC.Collect();  // the committed memory is known from the first collection on
        var r = MemoryReaders.Read(wine: false);
        Assert.True(r.Dotnet > 0);
        if (OperatingSystem.IsWindows())
        {
            Assert.True(r.Process > 0 && r.ProcessPeak >= r.Process && r.RamFree > 0 && r.RamTotal > r.RamFree);
            Assert.True(r.ProcessCommit > 0 && r.ProcessCommitPeak >= r.ProcessCommit && r.CommitFree > 0);
            var wine = MemoryReaders.Read(wine: true);
            Assert.True(wine.Process > 0 && wine.ProcessCommit is null && wine.ProcessCommitPeak is null && wine.CommitFree is null);
        }
        else Assert.True(r.Process is null && r.ProcessCommit is null && r.RamFree is null && r.CommitFree is null);
    }
}
