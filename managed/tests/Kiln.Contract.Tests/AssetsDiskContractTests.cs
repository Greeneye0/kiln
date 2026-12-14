// SPDX-License-Identifier: MIT
// assets.disk_container (since 0.2.0-dev.33.3): kiln.assets serves mod blobs from a real file the game's I/O ring reads
// (native/services/assets/container_disk.h; kiln.json "ioRing": "disk"). Nothing of it is a managed member: AddBlob and
// OverrideBlob keep their contract (assets.content), a mod learns the path from the capability row, and a blob kiln.assets
// could not write and read back is refused (KILN_ERR_UNAVAILABLE) before anything lists it, never reported added.
// The native half (extents, read-back, refusal, the gate) is native/services/assets/tests/test_container_disk.cpp,
// test_store.cpp and test_ioring_gate.cpp.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

/// <summary>Kiln.Assets' blobs with the disk container, by the contract.</summary>
public sealed unsafe class AssetsDiskContractTests : ContractTest
{
    private static readonly FieldInfo Cached = typeof(Assets).GetField("_table", BindingFlags.NonPublic | BindingFlags.Static)!;
    private static int _addResult, _overrideResult, _adds;
    private static ulong _reverted;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Add(ulong owner, void* bytes, nuint size, AssetsNative.ContentHash* hash)
    {
        _adds++;
        if (_addResult == AssetsNative.Ok) *hash = new AssetsNative.ContentHash { Size = (uint)size, H0 = 0xD15C };
        return _addResult;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Override(ulong owner, AssetsNative.ContentHash* hash, void* bytes, nuint size) => _overrideResult;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Revert(ulong owner) => _reverted = owner;

    [Fact]
    public void The_disk_container_adds_no_managed_member()
    {
        // the blobs keep their contract: the disk path is how kiln.assets serves them, not a new call
        AssertRequires(Method(typeof(Assets), "AddBlob", typeof(byte[])), "assets.content");
        AssertRequires(Method(typeof(Assets), "OverrideBlob", typeof(ContentHash), typeof(byte[])), "assets.content");
        var disk = typeof(Assets).Assembly.GetExportedTypes()
            .SelectMany(t => t.GetMembers(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(m => m.Name.Contains("Disk", StringComparison.Ordinal) || m.Name.Contains("IoRing", StringComparison.Ordinal))
            .Select(m => $"{m.DeclaringType?.Name}.{m.Name}");
        Assert.Empty(disk);
    }

    [Fact]
    public void With_no_service_the_disk_container_row_is_off()
    {
        StartRows(typeof(Assets).Assembly);
        Assert.False(Capabilities.Is("assets.disk_container"));  // kiln.assets reports it when it serves the file
        Assert.False(Capabilities.Is("assets.content"));
    }

    [Fact]
    public void A_blob_kiln_assets_could_not_write_is_refused_and_never_listed()
    {
        var t = (AssetsNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(AssetsNative.Table));
        t->Header = new ServiceHeader { Size = (uint)sizeof(AssetsNative.Table), Version = AssetsNative.Version };  // v1: blob_add
        t->BlobAdd = &Add;
        t->BlobOverride = &Override;
        t->RevertOwner = &Revert;  // the mod's unload hands its registrations back
        Backend.Tables[AssetsNative.Service] = (nint)t;
        Cached.SetValue(null, Pointer.Box(null, typeof(AssetsNative.Table*)));
        var mod = HostAccess.CreateContext(new ModInfo("disky", "Disky", "1.0.0", "."), 91, ".");
        var previous = HostAccess.Current;
        HostAccess.Current = mod;
        try
        {
            _addResult = AssetsNative.Unavailable;  // the disk write or its read-back failed: KILN_ERR_UNAVAILABLE
            _overrideResult = AssetsNative.Unavailable;
            var e = Assert.Throws<KilnUnavailableException>(() => Assets.AddBlob(new byte[300]));
            Assert.Equal("assets.content", e.Capability);
            e = Assert.Throws<KilnUnavailableException>(() => Assets.OverrideBlob(new ContentHash(4, 1, 2, 3), [1, 2, 3, 4]));
            Assert.Equal("assets.content", e.Capability);
            Assert.Empty(Assets.ListAllBlobs());  // never reported as added or overridden

            _addResult = AssetsNative.Ok;  // written and read back: added and listed
            var hash = Assets.AddBlob(new byte[300]);
            Assert.Equal((300u, 0xD15Cu), (hash.Size, hash.H0));
            Assert.Equal(2, _adds);
            var listed = Assert.Single(Assets.ListAllBlobs());
            Assert.Equal(hash, listed.Hash);
        }
        finally
        {
            HostAccess.Current = previous;
            mod.Retire();  // its records go with it, and kiln.assets is told
            Cached.SetValue(null, Pointer.Box(null, typeof(AssetsNative.Table*)));
            Backend.Tables.Remove(AssetsNative.Service);
            NativeMemory.Free(t);
        }
        Assert.Empty(Assets.ListAllBlobs());
        Assert.Equal(mod.Owner, _reverted);
    }
}
