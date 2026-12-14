// SPDX-License-Identifier: MIT
// RunningGame (b-332): the running game build, named in the messages about a name its game data lacks. A player on a game
// build older than the 2026-12-01 update had a mod name two perks only newer builds have; "the game has no perk" read as a
// bad name in the mod. The record of the running exe is read where the core reads it: the build pack's copy when one stands in.
using Kiln;
using Xunit;

namespace Kiln.BlockTests;

public sealed class RunningGameTests : IDisposable
{
    private const string Sha = "5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kiln-running-game-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        RunningGame.SetForTests(false, null);
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private string Record(string root, string side, string fields)
    {
        var builds = Path.Combine(root, "sigdb", "builds");
        Directory.CreateDirectory(Path.Combine(builds, side));
        File.WriteAllText(Path.Combine(builds, side, Sha + ".json"), $"{{\"sha256\": \"{Sha}\", \"side\": \"{side}\", \"record\": 2{fields}}}");
        return root;
    }

    [Fact]
    public void A_record_gives_the_steam_build_and_the_data_build()
    {
        var root = Record(Path.Combine(_dir, "kiln"), "client", ", \"steam_build\": 26430625, \"svn\": 1287369, \"verified\": true");
        Assert.Equal(new RunningGame.BuildRecord(true, 1287369, 26430625), RunningGame.RecordOf(Path.Combine(root, "sigdb", "builds"), Sha));
        Assert.Equal(default, RunningGame.RecordOf(Path.Combine(_dir, "none"), Sha));   // no record: nothing known
        var server = Record(Path.Combine(_dir, "server"), "server", ", \"steam_build\": 27094742");
        Assert.Equal(27094742L, RunningGame.RecordOf(Path.Combine(server, "sigdb", "builds"), Sha).SteamBuild);   // a dedicated server's record
        File.WriteAllText(Path.Combine(server, "sigdb", "builds", "server", Sha + ".json"), "{ not json");
        Assert.False(RunningGame.RecordOf(Path.Combine(server, "sigdb", "builds"), Sha).Known);
    }

    [Fact]
    public void A_build_pack_record_stands_in_for_the_release_one_as_the_core_reads_it()
    {
        var kiln = Record(Path.Combine(_dir, "kiln"), "client", ", \"steam_build\": 26430625, \"svn\": 1287369");
        var pack = Record(Path.Combine(kiln, "packs", "p"), "client", ", \"steam_build\": 27234833, \"svn\": 1321983");
        var was = KilnPaths.Root;
        try
        {
            KilnPaths.Root = kiln;
            RunningGame.Configure(Sha.ToUpperInvariant());
            Assert.Equal("game build 26430625", RunningGame.BuildName);
            Assert.Equal(1287369, RunningGame.DataBuild);
            RunningGame.Configure(Sha, pack);
            Assert.Equal("game build 27234833", RunningGame.BuildName);
            Assert.Equal(1321983, RunningGame.DataBuild);
            RunningGame.Configure(new string('a', 64));        // Kiln has no record of this exe
            Assert.Equal("an unverified game build", RunningGame.BuildName);
            Assert.Null(RunningGame.DataBuild);
            RunningGame.Configure(null);
            Assert.Equal("an unverified game build", RunningGame.BuildName);
            Record(kiln, "client", ", \"svn\": 1287369");      // a record without a Steam build id
            RunningGame.Configure(Sha);
            Assert.Equal("game exe 5d9ef2f140b8", RunningGame.BuildName);
            // b-332 review: while a pack stands in, only its record counts, as in the core (which chooses a pack only with
            // the exe's record in it): Kiln's own record is not read then.
            File.Delete(Path.Combine(pack, "sigdb", "builds", "client", Sha + ".json"));
            RunningGame.Configure(Sha, pack, "client");
            Assert.Equal("an unverified game build", RunningGame.BuildName);
            Assert.Null(RunningGame.DataBuild);
        }
        finally
        {
            KilnPaths.Root = was;
        }
    }

    [Fact]
    public void Only_a_record_of_this_exe_on_this_side_counts_as_the_core_reads_it()
    {
        var builds = Path.Combine(_dir, "kiln", "sigdb", "builds");
        Record(Path.Combine(_dir, "kiln"), "client", ", \"steam_build\": 26430625");
        Assert.True(RunningGame.RecordOf(builds, Sha, "client").Known);
        Assert.False(RunningGame.RecordOf(builds, Sha, "server").Known);      // the running side's folder only
        var file = Path.Combine(builds, "client", Sha + ".json");
        File.WriteAllText(file, $"{{\"sha256\": \"{new string('b', 64)}\", \"side\": \"client\", \"steam_build\": 26430625}}");
        Assert.False(RunningGame.RecordOf(builds, Sha, "client").Known);      // a record of another exe
        File.WriteAllText(file, $"{{\"sha256\": \"{Sha}\", \"side\": \"server\", \"steam_build\": 26430625}}");
        Assert.False(RunningGame.RecordOf(builds, Sha, "client").Known);      // a record of the other side
        File.WriteAllText(file, $"{{\"sha256\": \"{Sha}\", \"steam_build\": 26430625}}");
        Assert.Equal(26430625L, RunningGame.RecordOf(builds, Sha, "client").SteamBuild);   // no side given: this exe's
        File.WriteAllText(file, $"// a note\n{{\"sha256\": \"{Sha}\", /* kept */ \"side\": \"client\", \"steam_build\": 26430625}}");
        Assert.Equal(26430625L, RunningGame.RecordOf(builds, Sha, "client").SteamBuild);   // comments, as the core allows
    }

    [Fact]
    public void A_missing_name_says_whose_data_lacks_it_which_build_runs_and_that_another_may_have_it()
    {
        RunningGame.SetForTests(true, 1287369, 26430625);
        Assert.Equal("this game build's data has no perk named \"Perk_Resistance_Poison_T2\" (game build 26430625; a newer or older game build may have it)",
                     RunningGame.NoNamed("perk", "Perk_Resistance_Poison_T2"));
        RunningGame.SetForTests(true, null);
        Assert.Equal("this game build's data has no item named \"Item_X\" (an unverified game build; a newer or older game build may have it)",
                     RunningGame.NoNamed("item", "Item_X"));
        RunningGame.SetForTests(false, null);              // tests and tools: no game runs, so no build is named
        Assert.Equal("this game build's data has no status named \"a b\" (a newer or older game build may have it)", RunningGame.NoNamed("status", "a\nb"));
        Assert.Null(RunningGame.BuildName);
    }
}
