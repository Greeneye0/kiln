// SPDX-License-Identifier: MIT
// The LOADING event and WorldStore.Peek (Loading.cs): handled once per load while the game's load waits, after a hosted
// game's previous world closed, reading the save's own files; the world's store is never opened, loaded or closed for it.
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln;

[Collection("instance data")]
public sealed unsafe class LoadingEventTests : IDisposable
{
    private const string Scope = "world/kiln.content";
    private readonly string _data = Directory.CreateTempSubdirectory("kiln-loading-").FullName;
    private FakeSavesTable _native;
    private readonly List<(string World, uint Revision, string? Read)> _heard = [];
    private readonly Action<LoadingSave> _hear;
    private readonly Action<string>? _hook = WorldStore.IoHook;
    private readonly List<string> _io = [];
    private ulong _seq = 1000;

    public LoadingEventTests()
    {
        SavesRuntime.EndSession();
        _native = new FakeSavesTable(hosted: true, loading: true);
        FakeSavesTable.Paths[SavesNative.PathData] = _data;
        _hear = save => _heard.Add((save.World, save.Revision, Read(save)));
        SavesRuntime.Loading += _hear;
    }

    public void Dispose()
    {
        WorldStore.IoHook = _hook;
        SavesRuntime.Loading -= _hear;
        SavesRuntime.EndSession();
        _native.Dispose();
        Directory.Delete(_data, recursive: true);
    }

    private static string? Read(LoadingSave save) =>
        save.Peek(Scope) is { } found && found.TryGetValue(Scope, out var doc) ? doc["keys"]!["missing-content"]!.GetValue<string>() : null;

    private void Loading(Guid world, uint revision, uint unix = 900)
    {
        var ev = new SavesNative.Event { Kind = SavesNative.EvLoading, Seq = ++_seq, Revision = revision, WorldUnix = unix, Flags = SavesNative.FlagHasGuid };
        Assert.True(world.TryWriteBytes(new Span<byte>(ev.Guid, 16)));
        Invoke("Dispatch", ev);
    }

    private static void Invoke(string name, params object[] args) =>
        typeof(SavesRuntime).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, args);

    /// <summary>A save's record as Kiln.Saves writes it: one blob and the manifest that names it.</summary>
    private string Write(Guid world, uint revision, string value, uint unix = 900, bool pending = false)
    {
        var root = Path.Combine(_data, world.ToString());
        var blob = Encoding.UTF8.GetBytes(new JsonObject { ["format"] = 1, ["scope"] = Scope, ["keys"] = new JsonObject { ["missing-content"] = value } }.ToJsonString());
        var sha = Convert.ToHexStringLower(SHA256.HashData(blob));
        var path = WorldStore.BlobPath(root, sha);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, blob);
        var manifest = pending ? WorldStore.PendingPath(root, revision) : WorldStore.CommittedPath(root, revision, unix);
        Directory.CreateDirectory(Path.GetDirectoryName(manifest)!);
        File.WriteAllText(manifest, new JsonObject
        {
            ["format"] = 1, ["world"] = world.ToString(), ["revision"] = revision, ["worldUnix"] = pending ? 0 : unix,
            ["state"] = pending ? "pending" : "committed",
            ["bundles"] = new JsonObject { [Scope] = new JsonObject { ["sha256"] = sha, ["size"] = blob.Length } },
        }.ToJsonString());
        return manifest;
    }

    private static void Untouched(int session, string? world)
    {
        Assert.Equal(session, SavesRuntime.Store.Session);  // no load and no close
        Assert.Equal(world, SavesRuntime.Store.WorldId);
    }

    [Fact]
    public void TheEventReadsTheSavesOwnFilesWithoutOpeningTheStore()
    {
        var world = Guid.NewGuid();
        Write(world, 7, "seven");
        var session = SavesRuntime.Store.Session;
        WorldStore.IoHook = _io.Add;
        Loading(world, 7);
        Assert.Equal((world.ToString(), 7u, "seven"), Assert.Single(_heard));
        Assert.Equal([_seq], FakeSavesTable.Taken);
        Assert.Equal([_seq], FakeSavesTable.Finished);
        Untouched(session, null);
        Assert.All(_io, op => Assert.Contains(op, new[] { "list", "read" }));
    }

    [Fact]
    public void AnEarlierRevisionsRecordIsNotThisSaves()
    {
        var world = Guid.NewGuid();
        Write(world, 6, "six");
        Loading(world, 7);
        Assert.Null(Assert.Single(_heard).Read);
    }

    [Fact]
    public void AMissingOrCutShortRecordReadsAsNone()
    {
        var world = Guid.NewGuid();
        Loading(world, 3);  // no folder at all
        Assert.Null(_heard[0].Read);
        Assert.False(Directory.Exists(Path.Combine(_data, world.ToString())));  // nothing is made

        var manifest = Write(world, 3, "three");
        File.WriteAllText(manifest, File.ReadAllText(manifest)[..40]);
        Loading(world, 3);
        Assert.Null(_heard[1].Read);
        Assert.True(File.Exists(manifest));  // nothing is removed or renamed

        manifest = Write(world, 4, "four");
        var blob = Directory.GetFiles(Path.Combine(_data, world.ToString(), "blobs"), "*.json", SearchOption.AllDirectories)
            .Single(f => File.ReadAllText(f).Contains("four"));
        File.WriteAllText(blob, "{\"format\":1");
        Loading(world, 4);
        Assert.Null(_heard[2].Read);

        Write(world, 4, "staged", pending: true);  // a whole staging of the same revision serves
        Loading(world, 4);
        Assert.Equal("staged", _heard[3].Read);
    }

    [Fact]
    public void AFileThatIsHeldForAMomentIsReadAgain()
    {
        var world = Guid.NewGuid();
        Write(world, 7, "seven");
        var held = 2;
        WorldStore.IoHook = op => { if (op == "read" && held-- > 0) throw new IOException("The process cannot access the file"); };
        Loading(world, 7);
        Assert.Equal("seven", Assert.Single(_heard).Read);
    }

    [Fact]
    public void ARecordThatCannotBeReadIsSaidAndHoldsTheLoadForAShortTimeOnly()
    {
        var world = Guid.NewGuid();
        Write(world, 7, "seven");
        var tries = 0;
        WorldStore.IoHook = op =>
        {
            if (op == "list") tries++;
            if (op == "read") throw new IOException("The process cannot access the file");
        };
        var root = Path.Combine(_data, world.ToString());
        Assert.Null(WorldStore.Peek(root, world.ToString(), 7, 900, [Scope], out var why));
        Assert.Equal(4, tries);  // tried again a few times, not for as long as the file is held
        Assert.Contains("cannot access", why, StringComparison.Ordinal);

        // nothing written for this save is no failure, and is not tried again
        WorldStore.IoHook = _io.Add;
        Assert.Null(WorldStore.Peek(root, world.ToString(), 8, 900, [Scope], out why));
        Assert.Null(why);
        Assert.Equal(["list"], _io);
        Assert.Null(WorldStore.Peek(Path.Combine(_data, "none"), world.ToString(), 8, 900, [Scope], out why));
        Assert.Null(why);
    }

    [Fact]
    public void AHostedGameWaitsForThePreviousWorldToClose()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        Write(second, 2, "two");
        SavesRuntime.LabWorldLoaded(first.ToString(), 1, 900, newWorld: false);
        var session = SavesRuntime.Store.Session;
        Loading(second, 2);
        Assert.Empty(_heard);
        Assert.Empty(FakeSavesTable.Taken);
        Untouched(session, first.ToString());

        Invoke("Pump");
        Assert.Empty(_heard);  // still open
        SavesRuntime.LabCloseWorld();
        session = SavesRuntime.Store.Session;
        Invoke("Pump");
        Assert.Equal((second.ToString(), 2u, "two"), Assert.Single(_heard));
        Invoke("Pump");
        Assert.Single(_heard);  // once
        Untouched(session, null);
    }

    [Fact]
    public void TheSameWorldHostedAgainReadsWhatItsCloseWrote()
    {
        var world = Guid.NewGuid();
        Write(world, 1, "one");
        SavesRuntime.LabWorldLoaded(world.ToString(), 1, 900, newWorld: false);
        Loading(world, 2, 901);
        Assert.Empty(_heard);
        Write(world, 2, "two", unix: 901);  // the close's last save
        SavesRuntime.LabCloseWorld();
        Invoke("Pump");
        Assert.Equal((world.ToString(), 2u, "two"), Assert.Single(_heard));
    }

    [Fact]
    public void ADedicatedServerHandlesItWithItsOwnWorldOpen()
    {
        _native.Dispose();
        _native = new FakeSavesTable(loading: true);  // a dedicated server's kiln.saves
        FakeSavesTable.Paths[SavesNative.PathData] = _data;
        var world = Guid.NewGuid();
        Write(world, 5, "five");
        SavesRuntime.LabWorldLoaded(world.ToString(), 5, 900, newWorld: false);
        var session = SavesRuntime.Store.Session;
        Loading(world, 5);
        Assert.Equal((world.ToString(), 5u, "five"), Assert.Single(_heard));
        Untouched(session, world.ToString());
    }

    [Fact]
    public void ALoadThatReadOnGetsNothing()
    {
        FakeSavesTable.WindowOpen = false;
        Loading(Guid.NewGuid(), 1);
        Assert.Empty(_heard);
        Assert.Empty(FakeSavesTable.Finished);
    }

    [Fact]
    public void AFailedOrCancelledLoadLeavesNoEventBehind()
    {
        var first = Guid.NewGuid();
        var open = Guid.NewGuid();
        var second = Guid.NewGuid();
        SavesRuntime.LabWorldLoaded(open.ToString(), 1, 900, newWorld: false);
        Loading(first, 1);   // waits for the close; its load fails or is cancelled meanwhile
        Loading(second, 1);  // the next world's load replaces it
        SavesRuntime.LabCloseWorld();
        Invoke("Pump");
        Assert.Equal(second.ToString(), Assert.Single(_heard).World);

        SavesRuntime.LabWorldLoaded(open.ToString(), 1, 900, newWorld: false);
        Loading(first, 1);
        var loaded = new SavesNative.Event { Kind = SavesNative.EvLoaded, Seq = ++_seq, Revision = 1, Flags = SavesNative.FlagHasGuid };
        Assert.True(first.TryWriteBytes(new Span<byte>(loaded.Guid, 16)));
        Invoke("Dispatch", loaded);  // the game read the save: too late for it
        SavesRuntime.LabCloseWorld();
        Invoke("Pump");
        Assert.Single(_heard);
    }

    [Fact]
    public void ANewWorldWithoutAnIdentityGetsNothingAndAFailingHandlerStillAnswers()
    {
        var ev = new SavesNative.Event { Kind = SavesNative.EvLoading, Seq = ++_seq, Revision = 0 };
        Invoke("Dispatch", ev);
        Assert.Empty(_heard);
        Assert.Empty(FakeSavesTable.Taken);

        Action<LoadingSave> broken = _ => throw new InvalidOperationException("broken");
        SavesRuntime.Loading += broken;
        try
        {
            Loading(Guid.NewGuid(), 1);
        }
        finally { SavesRuntime.Loading -= broken; }
        Assert.Single(_heard);
        Assert.Equal([_seq], FakeSavesTable.Finished);
    }
}
