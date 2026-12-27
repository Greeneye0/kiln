// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Host.Tests;

public sealed class StateFileTests : ModsFixture
{
    [Fact]
    public void Neither_report_leaves_a_temporary_file_when_the_rename_fails()
    {
        var host = new FakeHost();
        var state = Directory.CreateDirectory(Path.Combine(LogsDir, "mods.txt")).FullName;
        var json = Directory.CreateDirectory(Path.Combine(LogsDir, "mods.json")).FullName;
        using var mods = NewManager(host, new ModManagerOptions
        {
            KilnVersion = host.Version, HasFeature = host.HasFeature, StateFile = state, ModsJsonFile = json,
        });
        mods.LoadAll();
        Assert.Empty(Directory.EnumerateFiles(LogsDir, "mods.*.tmp"));
    }

    [Fact]
    public void Neither_report_replaces_an_existing_temporary_file()
    {
        var host = new FakeHost();
        var state = Path.Combine(LogsDir, "mods.txt");
        var json = Path.Combine(LogsDir, "mods.json");
        Directory.CreateDirectory(LogsDir);
        foreach (var file in new[] { state, json }) File.WriteAllText(file + ".tmp", "mine");
        using var mods = NewManager(host, new ModManagerOptions
        {
            KilnVersion = host.Version, HasFeature = host.HasFeature, StateFile = state, ModsJsonFile = json,
        });
        mods.LoadAll();
        foreach (var file in new[] { state, json })
        {
            Assert.True(File.Exists(file));
            Assert.Equal("mine", File.ReadAllText(file + ".tmp"));
        }
    }

    /// <summary>mods.txt is best effort (only crash reports read it): one that cannot be replaced (read-only, a user's or a
    /// backup tool's doing) is skipped like a busy one, its temporary file goes, and the load goes on with mods.json
    /// written.</summary>
    [Fact]
    public void A_read_only_state_file_does_not_stop_the_load()
    {
        var host = new FakeHost();
        WriteManifest("odd", """{"id":"odd","version":"1.0.0","apiVersion":"0.2","features":["no.such.feature"]}""");
        var state = Path.Combine(LogsDir, "mods.txt");
        Directory.CreateDirectory(LogsDir);
        File.WriteAllText(state, "old");
        File.SetAttributes(state, FileAttributes.ReadOnly);
        try
        {
            var json = Path.Combine(Root, "state", "mods.json");
            using var mods = NewManager(host, new ModManagerOptions
            {
                KilnVersion = host.Version, HasFeature = host.HasFeature, StateFile = state, ModsJsonFile = json,
            });
            mods.LoadAll();
            Assert.True(File.Exists(json));
            Assert.Equal("old", File.ReadAllText(state));
            Assert.False(File.Exists(state + ".tmp"));
        }
        finally
        {
            File.SetAttributes(state, FileAttributes.Normal);
        }
    }
}
