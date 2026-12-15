// SPDX-License-Identifier: MIT
using System.Text.Json;
using Xunit;
using static Kiln.InstanceHarness;
using static Kiln.LibrarySaveStatus;

namespace Kiln;

[Collection("instance data")]
public sealed partial class LibraryDomainTests : IDisposable
{
    private readonly InstanceHarness _h = new(Guid.NewGuid().ToString());
    private readonly FakeSavesTable _native = new();
    private readonly Action<string>? _hook = WorldStore.IoHook;
    private readonly string _file;
    private static readonly LibrarySchema V1 = new(1, new('a', 64)), V2 = new(2, new('b', 64)), V3 = new(3, new('c', 64));
    private static readonly Guid Apple = Guid.Parse("8483001a-db60-422c-a5ab-cfa06a21fa60");
    private static readonly Guid Pear = Guid.Parse("ac0c2d74-3748-4436-a6a9-e5f96d7770a3");
    private static LibraryValue Wallet() => new([100], [new(Apple, "orchard:apple", []), new(Pear, "farm:pear", [], true)], [Apple]);
    private static LibrarySavedDomain Domain => new(Store, "market", "wallet");
    private static WorldStore.Bundle Bundle => Store.FindBundle(Domain.Scope)!;
    private static string Raw(string key = "record") => Bundle.Keys[key].Json!;

    public LibraryDomainTests()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_h.Root, "savegame")).FullName;
        FakeSavesTable.Paths[SavesNative.PathSaveDir] = dir;
        _file = FakeSavesTable.Paths[SavesNative.PathWorldFile] = Path.Combine(dir, "world0.ksd");
        FakeSavesTable.Paths[SavesNative.PathBackups] = Path.Combine(_h.Root, "backups");
        Store.OnWorldLoaded(Store.WorldId, 0, 0, newWorld: true);
    }
    public void Dispose()
    {
        WorldStore.IoHook = _hook;
        _native.Dispose();
        _h.Dispose();
    }

    private void Save(uint rev, bool shutdown = false)
    {
        _h.WriteCurrentWorld(rev);
        if (shutdown) _h.SaveFirstStagingOnly(rev, SaveReason.Shutdown);
        else _h.Save(rev);
    }
    private void Restart(uint rev, DataMatch expected = DataMatch.Exact) =>
        Assert.Equal(expected, _h.Restart(rev, new FakeInstanceWorld(), tick: false));

    private static LibraryValue Read(LibrarySchema schema)
    {
        Assert.Equal(Current, Domain.Read(schema, out var result));
        return Assert.IsType<LibraryValue>(result);
    }
    private void Start()
    {
        Assert.Equal(Missing, Domain.Read(V1, out _));
        Assert.Equal(Pending, Domain.Initialize(V1, Wallet()));
        Assert.Equal(Pending, Domain.Read(V1, out _));
        Assert.Equal(Refused, Domain.Initialize(V1, Wallet()));
        Save(40);
        Assert.Equal(100, Read(V1).Bytes[0]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RestoringAnActualMatchingPairClearsTheAmbiguityAndAllowsOneMigration(bool staged)
    {
        Start();
        Save(41);
        var before = SavesBackups.Create("before", 41, 1041, SaveReason.Request);
        var original = Raw();
        if (staged) { _h.StageOnly(42); Written(); }
        _h.WriteCurrentWorld(42);
        Restart(42, staged ? DataMatch.Staged : DataMatch.Older);
        Save(43);
        Restart(43);
        int calls = 0;
        var upgrade = new LibraryMigration(V1, V2, x =>
        {
            calls++;
            return x with { Bytes = [0, x.Bytes[0]] };
        });
        Assert.Equal(Quarantined, Domain.Migrate(V2, upgrade));
        Assert.Equal(Quarantined, Domain.Read(V1, out _));
        Assert.Equal(0, calls);
        Assert.Equal(original, Raw());
        Assert.Equal(41u, SavesBackups.StageRestore("before").Revision);
        Assert.True(SavesBackups.CancelRestore());
        // Emulate the cold restore into a fresh private test folder. Copying the
        // manifest and blobs without the world is insufficient, even with Exact.
        var source = Path.Combine(before.Directory, "worlds", Store.WorldId!);
        var dest = Path.Combine(_h.Root, "recovered");
        foreach (var path in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var file = Path.Combine(dest, Path.GetRelativePath(source, path));
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.Copy(path, file);
        }
        OpenFolder(dest, Store.WorldId!);
        Restart(41);
        Assert.Equal(Pending, Domain.Migrate(V2, upgrade));
        Assert.Equal(0, calls);
        File.Copy(Path.Combine(before.Directory, "savegame", "world0.ksd"), _file, overwrite: true);
        Restart(41);
        Assert.Equal(100, Read(V1).Bytes[0]);
        Assert.Equal(Pending, Domain.Migrate(V2, upgrade));
        Save(42);
        Restart(42);
        Assert.Equal(Current, Domain.Migrate(V2, upgrade));
        Assert.Equal(1, calls);
        Assert.Equal(original, Raw("prior"));
        Assert.Equal(new byte[] { 0, 100 }, Read(V2).Bytes);
    }

    [Fact]
    public void TheCompletePathIsValidatedBeforeAnyProviderCodeAndAnEvictedOwnerCannotPublish()
    {
        Start();
        var original = Raw();
        int calls = 0;
        var start = new LibraryMigration(V1, V2, x => { calls++; Restart(40); return x; });
        Assert.Equal(Incompatible, Domain.Migrate(V3, start, new(V1, V2, x => x)));
        Assert.Equal(0, calls);
        Assert.Equal(Stale, Domain.Migrate(V2, start));
        Assert.Equal(1, calls);
        Assert.Equal(original, Raw());
        Assert.Equal(100, Read(V1).Bytes[0]);
    }

    [Fact]
    public void StableIdentitiesFailClosedWithoutReplacingTheOnlyCopy()
    {
        Assert.Throws<ArgumentException>(() => new LibrarySavedDomain(Store, "market", "../wallet"));
        Assert.Equal(Refused, Domain.Initialize(V1 with { Fingerprint = new('A', 64) }, Wallet()));
        Assert.Equal(Refused, Domain.Initialize(V1, Wallet() with { References = [Pear] }));
        Assert.Equal(Refused, Domain.Initialize(V1, Wallet() with { Entries = [null!] }));
        Start();
        var original = Raw();
        var copy = Read(V1);
        copy.Bytes[0]++;
        copy.Entries[0] = copy.Entries[1];
        Assert.Equal(100, Read(V1).Bytes[0]);
        Assert.Equal(Incompatible, Domain.Read(V1 with { Fingerprint = V2.Fingerprint }, out _));
        Assert.Equal(Incompatible, Domain.Migrate(V3, new LibraryMigration(V1, V3, x => x)));
        Assert.Equal(Refused, Domain.Migrate(V3, new(V1, V2, x => x), new(V2, V3, x =>
        {
            x.Bytes[0] = 0;
            throw new InvalidDataException();
        })));
        foreach (var mutation in new Func<LibraryValue, LibraryValue>[]
        {
            x => x with { Entries = [x.Entries[0]] },
            x => x with { Entries = [.. x.Entries, new(Pear, "farm:grape", [])] },
            x => x with { Entries = [.. x.Entries, new(Guid.NewGuid(), "farm:pear", [])] },
            x => x with { Entries = [x.Entries[0], x.Entries[1] with { Retired = false }] },
            x => x with { Entries = [new(Apple, "farm:red", ["orchard:apple"]), x.Entries[1]] },
            x => x with { Entries = [new(Apple, "orchard:red", []), x.Entries[1]] },
            x => x with { Entries = [new(Apple, "orchard:red", ["orchard:apple", "farm:stolen"]), x.Entries[1]] },
            x => x with { Entries = [new(Guid.NewGuid(), "orchard:apple", []), x.Entries[1]] },
            x => x with { References = [Guid.NewGuid()] },
            x => x with { Bytes = new byte[262145] },
        })
        {
            Assert.Equal(Refused, Domain.Migrate(V2, new LibraryMigration(V1, V2, mutation)));
            Assert.Equal(original, Raw());
            Assert.Single(Bundle.Keys);
        }
        Save(41);
        Restart(41);
        Assert.Equal(original, Raw());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnExplicitOrderedMigrationOnlyRunsOnceAndKeepsItsPriorBytes(bool shutdown)
    {
        Start();
        var old = Domain;
        var prior = Raw();
        int calls = 0;
        var first = new LibraryMigration(V1, V2, x =>
        {
            calls++;
            Assert.Equal(Refused, Domain.Migrate(V2, new LibraryMigration(V1, V2, y => y)));
            x.Entries[0] = new(Apple, "orchard:red", ["orchard:apple"]);
            return x;
        });
        var second = new LibraryMigration(V2, V3, x =>
        {
            calls++;
            return x with { Bytes = [1, x.Bytes[0]] };
        });
        Assert.Equal(Pending, Domain.Migrate(V3, first, second));
        Assert.Equal(Pending, Domain.Migrate(V3, first, second));
        Assert.Equal(Pending, Domain.Read(V3, out var unavailable));
        Assert.Null(unavailable);
        Assert.Equal(prior, Raw("prior"));
        Save(41, shutdown);
        Restart(41);
        Assert.Equal(Stale, old.Read(V1, out _));
        Assert.Equal(Current, Domain.Migrate(V3, first, second));
        Assert.Equal(2, calls);
        Assert.Equal(prior, Raw("prior"));
        Assert.Equal(40u, JsonDocument.Parse(Raw("migration")).RootElement.GetProperty("Revision").GetUInt32());
        var migrated = Read(V3);
        Assert.Equal(new byte[] { 1, 100 }, migrated.Bytes);
        Assert.Equal(Apple, Assert.Single(migrated.References));
        Assert.Equal("orchard:red", migrated.Entries[0].Name);
        Assert.Equal("orchard:apple", Assert.Single(migrated.Entries[0].FormerNames));
        Assert.Equal(Incompatible, Domain.Migrate(V1, first));
        Assert.Equal(Incompatible, Domain.Migrate(V3 with { Fingerprint = V2.Fingerprint }));
        Assert.Equal(Incompatible, Domain.Read(V1, out _));
        Assert.Equal(Refused, Domain.Initialize(V1, Wallet()));
    }

    [Fact]
    public void BeforeStagingKeepsOriginalWhileUnconfirmedMigrationRemainsQuarantined()
    {
        Start();
        var initial = Raw();
        var convert = new LibraryMigration(V1, V2, x => x with { Bytes = [x.Bytes[0], 0] });
        Assert.Equal(Pending, Domain.Migrate(V2, convert));
        Restart(40);
        Assert.Equal(initial, Raw());
        Assert.Equal(100, Read(V1).Bytes[0]);
        Assert.Equal(Pending, Domain.Migrate(V2, convert));
        _h.StageOnly(41);
        Written();
        _h.WriteCurrentWorld(41);
        Restart(41, DataMatch.Staged);
        Assert.Equal(Quarantined, Domain.Read(V2, out _));
        Save(42);
        Restart(42);
        Assert.Equal(Quarantined, Domain.Migrate(V2, convert));
        Assert.Equal(initial, Raw("prior"));
        Assert.Equal(Refused, Domain.Initialize(V1, Wallet()));
    }

    [Theory]
    [InlineData("future.proof")]
    [InlineData("receipt.sale-42")]
    [InlineData("migration")]
    [InlineData("prior")]
    public void AnInconsistentOrNewerEnvelopeStaysOpaqueAndDoesNotAuthorizeAnotherMigration(string key)
    {
        Start();
        Assert.Equal(Pending, Domain.Migrate(V2, new LibraryMigration(V1, V2, x => x)));
        Bundle.Keys[key] = new() { Json = """{"future":true}""" };
        Save(41);
        Restart(41);
        Assert.NotEqual(Current, Domain.Read(V2, out _));
        Assert.NotEqual(Pending, Domain.Migrate(V3, new LibraryMigration(V2, V3, x => x)));
        Save(42);
        Restart(42);
        Assert.Equal("""{"future":true}""", Raw(key));
    }
}
