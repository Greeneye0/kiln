// SPDX-License-Identifier: MIT
// The read-back of EmfLua.Provide and EmfLua.Hook (Kiln 1.0, contract section 5; lane do-get L9): EmfLua.Exports (one mod's),
// EmfLua.AllExports (every loaded mod's) and EmfLua.FindExport say which EMF Lua exports are registered and whose each is,
// never the handler. Another mod reads them too; the owner reads Mine; they go at the owner's unload; a late call reads
// nothing; a mod's own thread reads its own.
using System.Reflection;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Host.Tests;

public sealed class EmfLuaExportReadsTests : ModsFixture
{
    // Mods.All and Mods.Get as Kiln.Host answers them, for the mods of this test
    private sealed class Listed(params ModContext[] mods) : IModsBackend
    {
        public IReadOnlyList<ModEntry> All =>
            mods.Select((m, i) => new ModEntry(m.Info.Id, m.Info.Name, "1", m.Info.Directory, m.Info.Side, ModState.Loaded, null, [], i, m.Info)).ToList();
        public ModSide Side => ModSide.Server;
        public ModEntry? Get(string id) => All.FirstOrDefault(e => e.Id == id);
        public ModStats Stats(string id) => default;
        public bool Send(ModContext? sender, string targetId, string method, object? payload) => false;
        public Task<ModOperationResult> Request(ModOperation op, string arg) => throw new NotSupportedException();
        public void Request(ModOperation op, string arg, Action<ModOperationResult> done, ModContext? caller) => throw new NotSupportedException();
    }

    private readonly ModContext? _outer = HostAccess.Current;
    private readonly ModContext _ada, _bo;

    public EmfLuaExportReadsTests()
    {
        _ada = HostAccess.CreateContext(new ModInfo("l9-ada", "Ada's Lua", "1", Root), 9731, DataDir);
        _bo = HostAccess.CreateContext(new ModInfo("l9-bo", "", "1", Root), 9732, DataDir);
        ModsBackend.Current = new Listed(_bo, _ada);
        // registered as the mods' OnLoad registers them
        As(_ada, () =>
        {
            _ada.EmfLua.Provide("api.quote", 1, (_, value) => value);
            _ = _ada.EmfLua.Hook("events.done", 2);
        });
        As(_bo, () => _bo.EmfLua.Provide("api.price", 3, (_, value) => value));
    }

    public override void Dispose()
    {
        _ada.Retire();
        _bo.Retire();
        HostAccess.Current = _outer;
        base.Dispose();
    }

    private static T As<T>(ModContext? mod, Func<T> call)
    {
        var previous = HostAccess.Current;
        HostAccess.Current = mod;
        try { return call(); }
        finally { HostAccess.Current = previous; }
    }

    private static void As(ModContext? mod, Action call) => As(mod, () => { call(); return 0; });

    [Fact]
    public void AModsExportsReadBackWithWhoseTheyAreAndNoHandler()
    {
        var own = As(_ada, () => _ada.EmfLua.Exports);
        Assert.Equal(2, own.Count);
        var quote = Assert.Single(own, e => !e.Hook);
        Assert.Equal(("l9-ada:api.quote", "api.quote", 1, LibraryRole.Authority, "l9-ada", true, "Ada's Lua: api.quote v1"),
            (quote.Name, quote.Member, quote.Major, quote.Role, quote.Mod, quote.Mine, quote.DisplayName));
        var done = Assert.Single(own, e => e.Hook);
        Assert.Equal(("l9-ada:events.done", 2, true), (done.Name, done.Major, done.Mine));

        Assert.All(As(_bo, () => _ada.EmfLua.Exports), e => Assert.False(e.Mine));  // another mod reads them, not Mine
        Assert.All(As(null, () => _ada.EmfLua.Exports), e => Assert.False(e.Mine)); // Kiln's own read
        Assert.Equal("l9-bo: api.price v3", Assert.Single(As(_ada, () => _bo.EmfLua.Exports)).DisplayName);  // no name: the id
    }

    [Fact]
    public void AllExportsAndFindExportReadEveryLoadedModsExports()
    {
        var all = As(_bo, () => EmfLua.AllExports);
        Assert.Equal(new[] { "l9-ada:api.quote", "l9-ada:events.done", "l9-bo:api.price" }, all.Select(e => e.Name));  // by mod id
        Assert.Equal(new[] { false, false, true }, all.Select(e => e.Mine));
        Assert.All(all, e => Assert.False(string.IsNullOrEmpty(e.DisplayName)));

        var found = As(_bo, () => EmfLua.FindExport("l9-ada:api.quote", 1))!;
        Assert.Equal(("l9-ada", false, false), (found.Mod, found.Mine, found.Hook));
        Assert.True(As(_ada, () => EmfLua.FindExport("l9-ada:api.quote", 1))!.Mine);
        Assert.True(As(_bo, () => EmfLua.FindExport("l9-ada:events.done", 2))!.Hook);
        Assert.Null(As(_bo, () => EmfLua.FindExport("l9-ada:api.quote", 2)));                       // another major
        Assert.Null(As(_bo, () => EmfLua.FindExport("l9-ada:api.quote", 1, LibraryRole.Client)));   // another role
        Assert.Null(As(_bo, () => EmfLua.FindExport("l9-nobody:api.quote", 1)));
        Assert.Null(As(_bo, () => EmfLua.FindExport("api.quote", 1)));                              // a full name has its mod id
        Assert.Throws<ArgumentNullException>(() => EmfLua.FindExport(null!, 1));
    }

    // AllExports and FindExport walk every loaded mod and never make an EmfLua for one that has none (EmfLuaIfMade): a read
    // leaves each mod as it found it.
    [Fact]
    public void TheReadsMakeNoEmfLuaForAModThatHasNone()
    {
        var cy = HostAccess.CreateContext(new ModInfo("l9-cy", "Cy", "1", Root), 9733, DataDir);
        try
        {
            ModsBackend.Current = new Listed(_bo, _ada, cy);
            Assert.Null(cy.EmfLuaIfMade);
            Assert.Equal(3, As(_bo, () => EmfLua.AllExports).Count);
            Assert.Null(As(_bo, () => EmfLua.FindExport("l9-cy:api.none", 1)));
            Assert.Null(cy.EmfLuaIfMade);
        }
        finally { cy.Retire(); }
    }

    [Fact]
    public void TheOwnersUnloadTakesItsExports()
    {
        var ada = _ada.EmfLua;
        _ada.Retire();
        Assert.Empty(As(_bo, () => ada.Exports));
        Assert.DoesNotContain(As(_bo, () => EmfLua.AllExports), e => e.Mod == "l9-ada");
        Assert.Null(As(_bo, () => EmfLua.FindExport("l9-ada:api.quote", 1)));
        Assert.Single(As(_bo, () => EmfLua.AllExports));
    }

    [Fact]
    public void ALateCallReadsNothing()
    {
        var bo = _bo.EmfLua;
        var counts = new List<int>();
        LateCalls.LateCall(_ada, () =>
        {
            lock (counts)
            {
                counts.Add(bo.Exports.Count);
                counts.Add(EmfLua.AllExports.Count);
                counts.Add(EmfLua.FindExport("l9-bo:api.price", 3) is null ? 0 : 1);
            }
        }, () => As(_bo, () => EmfLua.AllExports.Count));

        Assert.Equal(new int[3 * 3], counts);                               // on the tick, on a worker, under its flow: none
        Assert.Single(As(_bo, () => bo.Exports));
    }

    // [AnyThread]: a mod's own code on a thread of its own (no mod on it, nothing flowed) reads its exports Mine.
    [Fact]
    public void AModsOwnThreadReadsItsOwnExportsMine()
    {
        var alc = new System.Runtime.Loader.AssemblyLoadContext("emf-lua-export-reads-mod", isCollectible: true);
        try
        {
            var code = alc.LoadFromAssemblyPath(typeof(EmfLuaExportBareThreadReads).Assembly.Location);
            ModContext.Remember(code, _ada);
            var read = code.GetType(typeof(EmfLuaExportBareThreadReads).FullName!)!.GetMethod(nameof(EmfLuaExportBareThreadReads.All))!;

            var seen = (IReadOnlyList<EmfLuaExportInfo>)read.Invoke(null, null)!;
            Assert.Equal(new[] { true, true, false }, seen.Select(e => e.Mine));
            Assert.All(EmfLuaExportBareThreadReads.All(), e => Assert.False(e.Mine));  // the same code in no mod's load context

            _ada.Retire();                                                         // its thread outlives it: a late call
            Assert.Empty((IReadOnlyList<EmfLuaExportInfo>)read.Invoke(null, null)!);
        }
        finally { alc.Unload(); }
    }

    [Fact]
    public void TheRecordHoldsNoCodeAndTheReadsAreNotInlined()
    {
        Assert.All(typeof(EmfLuaExportInfo).GetProperties(), p =>
            Assert.False(typeof(Delegate).IsAssignableFrom(p.PropertyType) || p.PropertyType == typeof(ModContext) || p.PropertyType == typeof(EmfLua), p.Name));
        Assert.Equal("EMF Lua export", new EmfLuaExportInfo { Name = "", Member = "", Mod = "" }.DisplayName);
        Assert.Equal("EMF Lua export", new EmfLuaExportInfo { Name = "", Member = "", Mod = "", DisplayName = "" }.DisplayName);
        var flags = BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;
        foreach (var name in new[] { "get_Exports", "get_AllExports", "FindExport" })
            Assert.True(typeof(EmfLua).GetMethod(name, flags)!.MethodImplementationFlags.HasFlag(MethodImplAttributes.NoInlining), name);
    }
}

/// <summary>EmfLua.AllExports on a thread of its own with nothing flowed to it. <see cref="EmfLuaExportReadsTests"/> also loads this
/// assembly again in a collectible load context that names a mod, and calls it there.</summary>
public static class EmfLuaExportBareThreadReads
{
    public static IReadOnlyList<EmfLuaExportInfo> All()
    {
        IReadOnlyList<EmfLuaExportInfo> seen = [];
        Thread thread;
        using (ExecutionContext.SuppressFlow())
        {
            thread = new Thread(() => seen = EmfLua.AllExports);
            thread.Start();
        }
        thread.Join();
        return seen;
    }
}
