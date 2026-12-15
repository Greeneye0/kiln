// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using System.IO.Compression;
using Xunit;

namespace Kiln.Host.Tests;

public sealed partial class LibraryIntegrationTests : ModsFixture
{
    private string Sample(string project, bool packed, string? folder = null)
    {
        var id = project == "LateFailure" ? "late-failure" : project.ToLowerInvariant();
        var label = folder ?? id;
        if (!packed) return Install(project, label);
        var file = Path.Combine(ModsDir, label + ".kiln");
        if (Environment.GetEnvironmentVariable("KILN_LIBRARY_PACKAGES") is { Length: > 0 } dir
            && (project is not ("LateFailure" or "Compass") || Directory.EnumerateFiles(dir, id + "-*.kiln").Any()))
            File.Copy(Assert.Single(Directory.EnumerateFiles(dir, id + "-*.kiln")), file);
        else
        {
            var from = Install(project, label);
            ZipFile.CreateFromDirectory(from, file);
            Directory.Delete(from, true);
        }
        return file;
    }

    private static ModManagerOptions Options => new() { Libraries = LibraryTarget.Fixture };

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void IndependentPackagesGetOneOrderedQuoteAndTwoFinalObservations(bool packed, bool reverse)
    {
        string[] names = ["Market", "Guild", "Shop", "Loyalty", "Ledger"];
        for (var i = 0; i < names.Length; i++)
            Sample(names[i], packed, "pkg" + (reverse ? names.Length - i : i));

        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        Assert.True(manager.Mods.Count == names.Length, host.Dump());
        manager.Pre(Tick(1), []); // no world yet
        Assert.False(host.Has("Shop quote ="), host.Dump());
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "test-world");
        manager.Pre(Tick(2), []);
        Assert.True(host.Has("Shop quote = 85 gold"), host.Dump());
        Assert.Single(host.Lines, line => line.Contains("Guild saw 85 gold"));
        Assert.Single(host.Lines, line => line.Contains("Ledger saw 85 gold"));
        Assert.All(manager.Mods, mod => Assert.Equal(0, mod.Faults));
        manager.UnloadAll("done");
        Assert.Empty(manager.Mods);
    }

    [Fact]
    public void MissingOptionalProviderStillRunsTheBaseAndExplainsTheMissingFeature()
    {
        Sample("Ledger", true);
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "test-world");
        manager.Pre(Tick(1), []);
        Assert.True(host.Has("Ledger tick active"), host.Dump());
        Assert.True(host.Has("Ledger works without prices. MissingDependency"), host.Dump());
        Assert.False(host.Has("Ledger saw"), host.Dump());
        manager.UnloadAll("done");
    }

    [Fact]
    public void OneUnchangedOptionalConsumerWorksBeforeDuringAndAfterAnInstallation()
    {
        var ledger = Sample("Ledger", true);
        var original = System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(ledger));
        foreach (var active in new[] { false, true, false })
        {
            var provider = active ? Sample("Market", true) : null;
            var buyer = active ? Sample("Shop", true) : null;
            var host = new FakeHost();
            using (var manager = NewManager(host, Options))
            {
                manager.LoadAll();
                manager.LibraryWorldChanged(LibraryRole.Authority, 1, "test-world");
                manager.Pre(Tick(1), []);
                Assert.True(host.Has("Ledger tick active"), host.Dump());
                Assert.Equal(active ? 1 : 0, host.Lines.Count(line => line.Contains("Ledger saw 100 gold")));
                Assert.Equal(!active, host.Has("Ledger works without prices. MissingDependency"));
                manager.UnloadAll("done");
            }
            if (provider is not null) File.Delete(provider);
            if (buyer is not null) File.Delete(buyer);
            Assert.Equal(original, System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(ledger)));
        }
    }

    [Fact]
    public void AnOrdinaryHostAndOneThatLostItsBindingCannotConstructTheSamples()
    {
        Sample("Market", false);
        Sample("Shop", true);
        foreach (var options in new[] { new ModManagerOptions(), new ModManagerOptions { Libraries = LibraryTarget.Fixture with { Binding = 2 } } })
        {
            var host = new FakeHost();
            using var manager = NewManager(host, options);
            Assert.Empty(manager.RegistryCandidates());
            manager.LoadAll();
            Assert.Empty(manager.Mods);
            Assert.Empty(host.OwnerIds);
        }
    }
}
