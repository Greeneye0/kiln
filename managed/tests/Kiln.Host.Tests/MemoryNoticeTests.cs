// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Host.Tests;

/// <summary>Startup memory check line for kiln.log (client Windows, Wine/Proton, Steam Deck, dedicated server).</summary>
public sealed class MemoryNoticeTests : IDisposable
{
    private const long MB = 1L << 20, GB = 1L << 30;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kiln-memnotice-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private static readonly string[] ForbiddenWords =
    [
        "remove", "turn off", "switch off", "uninstall", "disable", "take out",
    ];

    private static void AssertNeverSuggestsRemovingMods(string line)
    {
        var low = line.ToLowerInvariant();
        foreach (var word in ForbiddenWords)
            Assert.DoesNotContain(word, low);
    }

    [Fact]
    public void Previous_memory_json_is_read_before_overwrite_and_ignores_missing_or_bad_files()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "memory.json");
        File.WriteAllText(path, """
            {"format":1,"side":"client","started":"2026-12-25T10:00:00Z","updated":"2026-12-25T10:30:00Z",
             "peaks":{"process":10737418240,"commit":12884901888,"dotnet":167772160,"kiln":1073741824,"video":7516192768,"gameVideo":6442450944},
             "ramTotal":34359738368,"videoBudget":12884901888}
            """);

        var account = new MemoryAccount(
            () => new() { Dotnet = 100 * MB },
            () => [],
            _ => { },
            path,
            "client",
            (p, text) => File.WriteAllText(p, text));

        // Previous peaks were read before Minute() overwrote memory.json
        account.Minute();
        Assert.NotNull(account.Previous);
        Assert.Equal(10 * GB, account.Previous!.Value.Process);
        Assert.Equal(12 * GB, account.Previous!.Value.Commit);
        Assert.Equal(7 * GB, account.Previous!.Value.Video);
        Assert.Equal(6 * GB, account.Previous!.Value.GameVideo);

        Assert.Null(PreviousMemory.TryRead(Path.Combine(_dir, "does-not-exist.json")));
        Assert.Null(PreviousMemory.Parse("not json"));
        Assert.Null(PreviousMemory.Parse("""{"format":2,"peaks":{"process":1000}}"""));
    }

    [Fact]
    public void Without_a_previous_session_it_never_guesses_and_never_warns()
    {
        var now = new MemoryReading { Dotnet = 160 * MB, Packages = 0, Cooked = 240 * MB, Effects = 0, RamFree = 6 * GB, CommitFree = 8 * GB, VideoBudget = 8 * GB };
        var v = MemoryNotice.Evaluate("client", wine: false, steamDeck: false, previous: null, now, now);
        Assert.NotNull(v);
        Assert.False(v!.Value.Warn);
        Assert.StartsWith("memory check: ", v.Value.Line);
        Assert.Contains("Kiln and mods hold 400 MB", v.Value.Line);
        Assert.Contains("no earlier session peak recorded yet", v.Value.Line);
        Assert.DoesNotContain("short", v.Value.Line);
        AssertNeverSuggestsRemovingMods(v.Value.Line);
    }

    [Fact]
    public void Unreadable_values_are_left_out_and_all_null_returns_null()
    {
        Assert.Null(MemoryNotice.Evaluate("client", wine: false, steamDeck: false, previous: null, new(), new()));
        var prev = new PreviousMemory { Side = "client", Process = 10 * GB, Video = 7 * GB };
        // RAM free is unreadable, video budget unreadable: no comparison, no guess
        var v = MemoryNotice.Evaluate("client", wine: false, steamDeck: false, prev, new(), new() { Dotnet = 200 * MB });
        Assert.NotNull(v);
        Assert.False(v!.Value.Warn);
        Assert.DoesNotContain("RAM", v.Value.Line);
        Assert.DoesNotContain("video", v.Value.Line);
        Assert.DoesNotContain("commit", v.Value.Line);
    }

    [Fact]
    public void A_working_set_is_not_a_commit_peak_and_missing_swap_is_not_zero()
    {
        var prev = new PreviousMemory { Side = "client", Process = 10 * GB, Dotnet = 150 * MB, Kiln = 0 };
        var start = new MemoryReading { CommitFree = GB, RamFree = GB };
        var now = new MemoryReading { Dotnet = 150 * MB, Packages = 0, Cooked = 0, Effects = 0 };
        var win = MemoryNotice.Evaluate("client", false, false, prev, start, now)!.Value;
        Assert.DoesNotContain("page file", win.Line);
        var proton = MemoryNotice.Evaluate("client", true, false, prev, start, now)!.Value;
        Assert.False(proton.Warn);
        var deck = MemoryNotice.Evaluate("client", true, true, prev, start with { RamPlusSwapFree = GB }, now)!.Value;
        Assert.False(deck.Warn);
        var missing = MemoryNotice.Evaluate("client", false, false, prev with { Kiln = null }, start, now)!.Value;
        Assert.False(missing.Warn);
        Assert.Equal(0L, PreviousMemory.Parse("""{"format":1,"peaks":{"kiln":0}}""")!.Value.Kiln);
    }

    [Fact]
    public void Windows_client_warns_when_ram_commit_or_video_is_short_by_at_least_1_GB()
    {
        // Last session: 10 GB process (9 GB game + 1 GB Kiln/dotnet), 11 GB commit, 7.5 GB video
        var prev = new PreviousMemory { Side = "client", Process = 10 * GB, Commit = 11 * GB, Dotnet = 200 * MB, Kiln = 824 * MB, Video = 7 * GB + 512 * MB };
        // Current mods: 2 GB Kiln/dotnet -> need 11 GB RAM, 12.5 GB commit, 7.5 GB video
        var start = new MemoryReading { RamFree = 9 * GB, CommitFree = 9 * GB, VideoBudget = 6 * GB };
        var now = new MemoryReading { Dotnet = 200 * MB, Packages = 0, Cooked = 1848 * MB, Effects = 0, RamFree = 8 * GB, CommitFree = 8 * GB, VideoBudget = 6 * GB };
        var v = MemoryNotice.Evaluate("client", wine: false, steamDeck: false, prev, start, now);
        Assert.NotNull(v);
        Assert.True(v!.Value.Warn);
        Assert.Contains("RAM free 9.0 GB, need about 11.0 GB (2.0 GB short)", v.Value.Line);
        Assert.Contains("Windows commit free 9.0 GB, need about 12.5 GB (3.5 GB short)", v.Value.Line);
        Assert.Contains("video memory budget 6.0 GB, last peak 7.5 GB (1.5 GB short)", v.Value.Line);
        Assert.Contains("let Windows manage the page file size", v.Value.Line);
        AssertNeverSuggestsRemovingMods(v.Value.Line);
    }

    /// <summary>The first reading is taken in the running game: what the game holds then is already gone from the free amount,
    /// so of the last peak only the rest is still to come.</summary>
    [Fact]
    public void What_the_game_holds_at_the_reading_is_not_counted_twice()
    {
        // Last session: 10 GB process (Kiln and .NET 1 GB of it), 10 GB commit. At the reading the game holds 1.5 GB, 1 GB committed.
        var prev = new PreviousMemory { Side = "client", Process = 10 * GB, Commit = 10 * GB, Dotnet = 200 * MB, Kiln = 824 * MB };
        var start = new MemoryReading { Process = GB + 512 * MB, ProcessCommit = GB, RamFree = 9 * GB, CommitFree = 10 * GB };
        var now = new MemoryReading { Dotnet = 200 * MB, Packages = 0, Cooked = 824 * MB, Effects = 0 };
        var v = MemoryNotice.Evaluate("client", wine: false, steamDeck: false, prev, start, now)!.Value;
        // RAM: 10 GB - 1.5 GB held = 8.5 GB to come; commit: 10 GB + 0.5 GB headroom - 1 GB held = 9.5 GB
        Assert.False(v.Warn);
        Assert.Contains("RAM free 9.0 GB, need about 8.5 GB", v.Line);
        Assert.Contains("Windows commit free 10.0 GB, need about 9.5 GB", v.Line);
        Assert.DoesNotContain("short", v.Line);

        // Without a reading at Kiln start, the one with the mods loaded goes with its own process size.
        var late = now with { Process = 3 * GB, RamFree = 7 * GB + 512 * MB };
        var l = MemoryNotice.Evaluate("client", wine: false, steamDeck: false, prev, new MemoryReading(), late)!.Value;
        Assert.Contains("RAM free 7.5 GB, need about 7.0 GB", l.Line);
        Assert.False(l.Warn);
    }

    [Fact]
    public void Under_1_GB_short_is_logged_as_info_only()
    {
        var prev = new PreviousMemory { Side = "client", Process = 10 * GB, Commit = 10 * GB, Dotnet = 200 * MB, Kiln = 824 * MB };
        // Need 10 GB RAM, free 9.4 GB (0.6 GB short < 1 GB); commit need 10.5 GB, free 20 GB
        var start = new MemoryReading { RamFree = 9 * GB + 410 * MB, CommitFree = 20 * GB };
        var now = new MemoryReading { Dotnet = 200 * MB, Packages = 0, Cooked = 824 * MB, Effects = 0 };
        var v = MemoryNotice.Evaluate("client", wine: false, steamDeck: false, prev, start, now);
        Assert.NotNull(v);
        Assert.False(v!.Value.Warn);
        Assert.Contains("short", v.Value.Line);
        AssertNeverSuggestsRemovingMods(v.Value.Line);
    }

    [Fact]
    public void Proton_compares_with_ram_plus_swap_and_never_mentions_commit()
    {
        var prev = new PreviousMemory { Side = "client", Process = 10 * GB, Dotnet = 200 * MB, Kiln = 824 * MB };
        // Free RAM alone is 6 GB (would look short), but RAM + swap is 14 GB -> fits
        var start = new MemoryReading { RamFree = 6 * GB, RamPlusSwapFree = 14 * GB, CommitFree = null };
        var now = new MemoryReading { Dotnet = 200 * MB, Packages = 0, Cooked = 824 * MB, Effects = 0 };
        var v = MemoryNotice.Evaluate("client", wine: true, steamDeck: false, prev, start, now);
        Assert.NotNull(v);
        Assert.False(v!.Value.Warn);
        Assert.Contains("RAM + swap free 14.0 GB", v.Value.Line);
        Assert.DoesNotContain("commit", v.Value.Line, StringComparison.OrdinalIgnoreCase);
        AssertNeverSuggestsRemovingMods(v.Value.Line);
    }

    [Fact]
    public void Steam_deck_combines_ram_and_video_into_one_shared_pool()
    {
        var prev = new PreviousMemory { Side = "client", Process = 8 * GB, Dotnet = 200 * MB, Kiln = 824 * MB, GameVideo = 4 * GB };
        // Unified need: (8 - 1) + 1 + 4 = 12 GB; shared free 9.5 GB -> 2.5 GB short
        var start = new MemoryReading { RamFree = 9 * GB + 512 * MB, RamPlusSwapFree = 9 * GB + 512 * MB };
        var now = new MemoryReading { Dotnet = 200 * MB, Packages = 0, Cooked = 824 * MB, Effects = 0 };
        var v = MemoryNotice.Evaluate("client", wine: true, steamDeck: true, prev, start, now);
        Assert.NotNull(v);
        Assert.True(v!.Value.Warn);
        Assert.Contains("shared memory free 9.5 GB, need about 12.0 GB (2.5 GB short)", v.Value.Line);
        Assert.DoesNotContain("video memory budget", v.Value.Line);
        Assert.DoesNotContain("commit", v.Value.Line, StringComparison.OrdinalIgnoreCase);
        AssertNeverSuggestsRemovingMods(v.Value.Line);
    }

    [Fact]
    public void Dedicated_server_checks_ram_only()
    {
        var prev = new PreviousMemory { Side = "server", Process = 6 * GB, Commit = 6 * GB, Dotnet = 100 * MB, Kiln = 400 * MB, Video = 4 * GB };
        var start = new MemoryReading { RamFree = 4 * GB, CommitFree = 3 * GB, VideoBudget = 2 * GB };
        var now = new MemoryReading { Dotnet = 100 * MB, Packages = 0, Cooked = 400 * MB, Effects = 0 };
        var v = MemoryNotice.Evaluate("server", wine: false, steamDeck: false, prev, start, now);
        Assert.NotNull(v);
        Assert.True(v!.Value.Warn);
        Assert.Contains("RAM free 4.0 GB, need about 6.0 GB (2.0 GB short)", v.Value.Line);
        Assert.DoesNotContain("commit", v.Value.Line, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("video", v.Value.Line, StringComparison.OrdinalIgnoreCase);
        AssertNeverSuggestsRemovingMods(v.Value.Line);
    }
}
