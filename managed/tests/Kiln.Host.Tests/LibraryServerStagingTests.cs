// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Host.Tests;

public sealed class LibraryServerStagingTests : ModsFixture
{
    private string Staged => Path.Combine(Root, "staged");
    private StagedProbation Tracker() => new(Staged, ModsDir, (_, _) => { });

    [Fact]
    public void PendingInMemoryOrAwaitingRollbackOnDiskCannotBeMistakenForIdle()
    {
        var probation = Directory.CreateDirectory(Path.Combine(Staged, "probation"));
        var record = Path.Combine(probation.FullName, "mod.test.json");
        File.WriteAllText(record, """{"unit":"mod.test","state":"pending"}""");
        var tracker = Tracker();
        Assert.False(tracker.IdleForLibraryReload());
        File.Delete(record);
        Assert.False(tracker.IdleForLibraryReload());
        tracker.Failed(Path.Combine(ModsDir, "test"), "OnLoad failed");
        Assert.Empty(tracker.Watched);
        Assert.Contains("failed", File.ReadAllText(record));
        Assert.False(tracker.IdleForLibraryReload());
    }

    [Theory]
    [InlineData("mods")]
    [InlineData("kiln")]
    [InlineData("probation")]
    [InlineData("tx")]
    [InlineData("rollback")]
    [InlineData("attempts")]
    public void AnUnfinishedUnitBlocksEvenWithoutARecognizedRecord(string name)
    {
        var tracker = Tracker();
        Assert.True(tracker.IdleForLibraryReload());
        var folder = Directory.CreateDirectory(Path.Combine(Staged, name));
        Assert.True(tracker.IdleForLibraryReload());
        var file = Path.Combine(folder.FullName, "partial.tmp");
        File.WriteAllText(file, "unrecognized");
        Assert.False(tracker.IdleForLibraryReload());
        Assert.Equal("unrecognized", File.ReadAllText(file));
    }

    [Fact]
    public void NonstandardStagingLayoutDoesNotConferIdleStatus()
    {
        var tracker = Tracker();
        File.WriteAllText(Staged, "not a directory");
        Assert.False(tracker.IdleForLibraryReload());
        File.Delete(Staged);
        var unknown = Directory.CreateDirectory(Path.Combine(Staged, "unknown"));
        Assert.False(tracker.IdleForLibraryReload());
        unknown.Delete();
        if (!OperatingSystem.IsWindows())
        {
            var destination = Directory.CreateDirectory(Path.Combine(Root, "unrelated"));
            var link = Directory.CreateSymbolicLink(Path.Combine(Staged, "probation"), destination.FullName);
            try { Assert.False(tracker.IdleForLibraryReload()); }
            finally { link.Delete(); }
        }
    }
}
