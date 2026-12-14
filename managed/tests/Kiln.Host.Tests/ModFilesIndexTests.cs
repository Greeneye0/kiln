// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.IO.Compression;
using Kiln.Host;
using Xunit;

namespace Kiln.Host.Tests;

/// <summary>kiln/state/mod-files-&lt;pid&gt;.json is written at every game start; the next start removes the files of
/// processes that have ended (HTR's folder held ten, and the support report counted each).</summary>
public sealed class ModFilesIndexTests : ModsFixture
{
    private const string Rows = """{"format":1,"mods":[]}""";
    private readonly List<Process> _children = [];
    private string State => Path.Combine(Root, "state");

    public override void Dispose()
    {
        foreach (var p in _children) { try { if (!p.HasExited) p.Kill(true); } catch (Exception) { } p.Dispose(); }
        base.Dispose();
    }

    private Process Spawn(bool waits)
    {
        var windows = OperatingSystem.IsWindows();
        var info = windows
            ? (waits ? new ProcessStartInfo("ping", "-n 120 127.0.0.1") : new ProcessStartInfo("cmd", "/c exit 0"))
            : new ProcessStartInfo("sleep", waits ? "120" : "0");
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        info.RedirectStandardOutput = true;
        var p = Process.Start(info)!;
        _children.Add(p);
        return p;
    }

    /// <summary>A pid that nothing runs: a child that was started and has exited.</summary>
    private int DeadPid()
    {
        var p = Spawn(waits: false);
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return p.Id;
    }

    private string Index(int pid, DateTime? written = null, string suffix = "")
    {
        Directory.CreateDirectory(State);
        var path = ModFilesIndex.PathFor(State, pid) + suffix;
        File.WriteAllText(path, Rows);
        if (written is { } at) File.SetLastWriteTimeUtc(path, at);
        return path;
    }

    private string[] Names() => Directory.Exists(State)
        ? Directory.EnumerateFiles(State).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray()! : [];

    [Theory]
    [InlineData("mod-files-1.json", 1)]
    [InlineData("mod-files-4242.json", 4242)]
    [InlineData("mod-files-4242.json.tmp", 4242)]
    [InlineData("mod-files-.json", null)]
    [InlineData("mod-files-0.json", null)]
    [InlineData("mod-files-12x.json", null)]
    [InlineData("mod-files--5.json", null)]
    [InlineData("mod-files-99999999999.json", null)]
    [InlineData("mod-files-7.json.bak", null)]
    [InlineData("mod-files-7.txt", null)]
    [InlineData("mod-files.json", null)]
    [InlineData("kept-mod-files-7.json", null)]
    [InlineData("registry.json", null)]
    public void Only_the_index_file_names_have_a_pid(string name, int? pid) => Assert.Equal(pid, ModFilesIndex.PidOf(name));

    [Fact]
    public void Prune_removes_files_of_processes_that_ended_and_keeps_everything_else()
    {
        var own = Index(1000);
        var ended = Index(2000);
        var endedTemp = Index(2001, suffix: ".tmp");
        var running = Index(3000);
        var other = Path.Combine(State, "registry.json");
        File.WriteAllText(other, "{}");
        var odd = Path.Combine(State, "mod-files-notes.json");
        File.WriteAllText(odd, "mine");

        var removed = ModFilesIndex.Prune(State, 1000, (pid, _) => pid == 3000);

        Assert.Equal(2, removed);
        Assert.False(File.Exists(ended));
        Assert.False(File.Exists(endedTemp));
        Assert.True(File.Exists(own), "the running process's own file stays");
        Assert.True(File.Exists(running), "another running game's file stays");
        Assert.True(File.Exists(other));
        Assert.True(File.Exists(odd), "a file that is not an index is none of its business");
    }

    [Fact]
    public void Prune_never_removes_its_own_file_even_when_told_the_process_has_ended()
    {
        var own = Index(Environment.ProcessId);
        Assert.Equal(0, ModFilesIndex.Prune(State, Environment.ProcessId, (_, _) => false));
        Assert.True(File.Exists(own));
    }

    [Fact]
    public void Prune_asks_after_the_file_last_write_time()
    {
        var at = new DateTime(2026, 12, 10, 8, 0, 0, DateTimeKind.Utc);
        Index(2000, at);
        DateTime? seen = null;
        ModFilesIndex.Prune(State, 1, (_, written) => { seen = written; return true; });
        Assert.Equal(at, seen);
    }

    [Fact]
    public void Under_wine_a_file_whose_writer_is_not_seen_running_goes_only_once_it_is_a_day_old()
    {
        // Each Wine prefix has its own wineserver and pids: a game started from another prefix on this folder is invisible here.
        // Its index, rewritten at each publish, stays through a session; a day-old file of an unseen writer goes.
        var fresh = Index(2000, DateTime.UtcNow.AddHours(-23));
        var old = Index(2001, DateTime.UtcNow.AddHours(-25));
        var runningOld = Index(3000, DateTime.UtcNow.AddHours(-48));
        var asked = new List<int>();
        var removed = ModFilesIndex.Prune(State, 1, (pid, _) => { asked.Add(pid); return pid == 3000; }, ModFilesIndex.UnseenMinAge);
        Assert.Equal(1, removed);
        Assert.True(File.Exists(fresh), "an unseen writer's fresh file stays");
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(runningOld), "a writer seen running keeps its file at any age");
        Assert.Equal(new[] { 2001, 3000 }, asked.Order().ToArray());  // a file too young to go is not looked up at all
        Assert.Equal(TimeSpan.FromHours(24), ModFilesIndex.UnseenMinAge);
    }

    [Fact]
    public void Prune_with_no_state_folder_does_nothing()
    {
        Assert.False(Directory.Exists(State));
        Assert.Equal(0, ModFilesIndex.Prune(State, 1));
        Assert.False(Directory.Exists(State));
    }

    [Fact]
    public void A_pid_with_no_process_is_stale_and_a_running_one_is_not()
    {
        var now = DateTime.UtcNow;
        Assert.False(ModFilesIndex.WriterRunning(DeadPid(), now));
        var live = Spawn(waits: true);
        Assert.True(ModFilesIndex.WriterRunning(live.Id, now));
        Assert.True(ModFilesIndex.WriterRunning(Environment.ProcessId, now));
    }

    [Fact]
    public void A_pid_a_later_process_reused_is_stale_but_a_game_that_wrote_after_it_started_is_not()
    {
        var live = Spawn(waits: true);
        // Written an hour before this process existed: the writer was an earlier process, the pid has been reused.
        Assert.False(ModFilesIndex.WriterRunning(live.Id, DateTime.UtcNow.AddHours(-1)));
        // Written just after it started (the game writes its index during boot) and hours ago, for a game left running.
        Assert.True(ModFilesIndex.WriterRunning(live.Id, DateTime.UtcNow));
        Assert.True(ModFilesIndex.WriterRunning(live.Id, DateTime.UtcNow.AddSeconds(-30)));
    }

    [Fact]
    public void Prune_with_real_processes_removes_the_ended_game_and_the_reused_pid_only()
    {
        var ended = Index(DeadPid());
        var reused = Index(Spawn(waits: true).Id, DateTime.UtcNow.AddHours(-1));
        var otherGame = Index(Spawn(waits: true).Id);
        var own = Index(Environment.ProcessId);

        Assert.Equal(2, ModFilesIndex.Prune(State, Environment.ProcessId));

        Assert.False(File.Exists(ended));
        Assert.False(File.Exists(reused));
        Assert.True(File.Exists(otherGame), "a second client on the same PC keeps its index");
        Assert.True(File.Exists(own));
    }

    [Fact]
    public void Prune_finishes_the_folder_when_one_file_cannot_be_removed()
    {
        var kept = Index(2000);
        var gone = Index(2001);
        // A file that is held open without sharing cannot be deleted on Windows; elsewhere this is an ordinary delete.
        using var held = OperatingSystem.IsWindows() ? new FileStream(kept, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
        var removed = ModFilesIndex.Prune(State, 1, (_, _) => false);
        Assert.False(File.Exists(gone));
        Assert.Equal(held is null ? 2 : 1, removed);
        Assert.Equal(held is not null, File.Exists(kept));
    }

    [Fact]
    public void Starting_the_host_sheds_the_files_of_earlier_starts_and_writes_its_own()
    {
        var stale = new[] { Index(DeadPid()), Index(DeadPid()), Index(DeadPid(), suffix: ".tmp") };
        var otherGame = Index(Spawn(waits: true).Id);
        var folder = Directory.CreateDirectory(Path.Combine(Root, "src")).FullName;
        File.WriteAllText(Path.Combine(folder, Manifest.FileName), """{"id":"packed","version":"1.0.0","apiVersion":"0.2","side":"both"}""");
        ZipFile.CreateFromDirectory(folder, Path.Combine(ModsDir, "packed.kiln"));

        var host = new FakeHost();
        PackageContentBootstrap.Prepare(host, ModsDir, DataDir, HostProfile.Legacy);

        Assert.All(stale, p => Assert.False(File.Exists(p), p));
        Assert.True(File.Exists(otherGame), "a second client's index stays");
        var own = ModFilesIndex.PathFor(State, Environment.ProcessId);
        Assert.True(File.Exists(own));
        Assert.Contains("packed", File.ReadAllText(own));
        Assert.True(host.Has("removed 3 file(s)"), host.Dump());
        Assert.Equal(2, Names().Length);
    }

    [Fact]
    public void An_install_without_packages_sheds_the_old_files_too_and_writes_none()
    {
        var stale = Index(DeadPid());
        using var mods = NewManager(new FakeHost());
        mods.LoadAll();
        Assert.False(File.Exists(stale));
        Assert.Empty(Names());
    }

    [Fact]
    public void Ten_leftover_files_from_earlier_starts_are_gone_after_one_start()
    {
        // Ten earlier starts, as on HTR's PC: each is a process that has ended.
        for (var i = 0; i < 10; i++) Index(DeadPid());
        var host = new FakeHost();
        using var mods = NewManager(host);
        mods.LoadAll();
        Assert.Empty(Names());
        Assert.True(host.Has("removed 10 file(s)"), host.Dump());
    }
}
