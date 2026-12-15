// SPDX-License-Identifier: MIT
using Xunit;
using static Kiln.InstanceHarness;

namespace Kiln;

[Collection("instance data")]
public sealed class LibrarySaveProofTests : IDisposable
{
    private readonly InstanceHarness _h = new(Guid.NewGuid().ToString());
    private readonly FakeSavesTable _native = new();
    private readonly Action<string>? _hook = WorldStore.IoHook;
    private readonly string _file;
    private const string Scope = "library/market/wallet";

    public LibrarySaveProofTests()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_h.Root, "savegame")).FullName;
        FakeSavesTable.Paths[SavesNative.PathSaveDir] = dir;
        _file = FakeSavesTable.Paths[SavesNative.PathWorldFile] = Path.Combine(dir, "world0.ksd");
    }
    public void Dispose()
    {
        WorldStore.IoHook = _hook;
        _native.Dispose();
        _h.Dispose();
    }

    [Fact]
    public void MissingOrReplacedWorldEvidenceIsNeverAnEmptyWalletOrConfirmation()
    {
        Assert.False(Store.CanStartLibraryDomain(Scope));
        Store.OnWorldLoaded(Store.WorldId, 0, 0, newWorld: true);
        Assert.True(Store.CanStartLibraryDomain(Scope));
        var b = Store.GetBundleRaw(Scope, "kiln:library");
        b.Keys["record"] = new() { Json = """{"balance":50}""" };
        Assert.False(Store.CanStartLibraryDomain(Scope));
        _h.WriteCurrentWorld(1);
        _h.Save(1);
        Assert.Equal(1u, Store.ConfirmLibraryBundle(b)?.Revision);
        FakeSavesTable.WriteWorldHeader(_file, Guid.NewGuid(), 1, 1001);
        Assert.Null(Store.ConfirmLibraryBundle(b));
        _h.WriteCurrentWorld(1);
        Assert.Equal(DataMatch.Exact, _h.Restart(1, new FakeInstanceWorld(), tick: false));
        Assert.Null(Store.ConfirmLibraryBundle(b));
        b = Store.FindBundle(Scope)!;
        Assert.Equal(1u, Store.ConfirmLibraryBundle(b)?.Revision);
        b.Keys["record"].Json = """{"balance":900}""";
        Assert.Null(Store.ConfirmLibraryBundle(b));
        _h.WriteCurrentWorld(2);
        _h.StageOnly(2);
        Written();
        Assert.Null(Store.ConfirmLibraryBundle(b));
        File.Delete(WorldStore.PendingPath(_h.Root, 2));
        File.Delete(WorldStore.CommittedPath(_h.Root, 1, 1001));
        Assert.Equal(DataMatch.None, _h.Restart(2, new FakeInstanceWorld(), tick: false));
        Assert.False(Store.CanStartLibraryDomain(Scope));
    }

    [Fact]
    public void WriterFailureCannotConfirmAnExactLookingInMemoryResult()
    {
        var b = Store.GetBundleRaw(Scope, "kiln:library");
        b.Keys["record"] = new() { Json = """{"balance":50}""" };
        _h.WriteCurrentWorld(41);
        _h.Save(41);
        Assert.NotNull(Store.ConfirmLibraryBundle(b));
        b.Keys["record"].Json = """{"balance":45}""";
        _h.WriteCurrentWorld(42);
        WorldStore.IoHook = operation =>
        {
            if (operation == "create") throw new IOException("simulated disk failure");
        };
        try { _h.Save(42); }
        finally { WorldStore.IoHook = _hook; }
        Assert.Equal(DataMatch.Exact, Store.Match);
        Assert.True(Store.Writer.WriteFailed(_h.Root, 42));
        Assert.Null(Store.ConfirmLibraryBundle(b));
        Assert.Equal(DataMatch.Older, _h.Restart(42, new FakeInstanceWorld(), tick: false));
        Assert.Null(Store.ConfirmLibraryBundle(Store.FindBundle(Scope)!));
    }

    [Fact]
    public void EarlierStagingOfTheSameWorldStampCannotProveTheCurrentState()
    {
        var b = Store.GetBundleRaw(Scope, "kiln:library");
        b.Keys["record"] = new() { Json = "1" };
        _h.WriteCurrentWorld(41);
        _h.Save(41);
        var manifest = WorldStore.CommittedPath(_h.Root, 41, 1041);
        var first = File.ReadAllBytes(manifest);
        b.Keys["record"].Json = "2";
        _h.Save(41);
        Assert.NotNull(Store.ConfirmLibraryBundle(b));
        File.WriteAllBytes(manifest, first);
        Assert.Null(Store.ConfirmLibraryBundle(b));
        b.Keys["record"].Json = "1";
        Assert.Null(Store.ConfirmLibraryBundle(b));
    }
}
