// SPDX-License-Identifier: MIT
// The read-back of MapActions.Handle and MapActions.OfferProvider (Kiln 1.0, contract section 5; lane do-get L9):
// MapActions.FindHandler/Handlers and FindOfferProvider/OfferProviders say whose a (mod, id) is, never the handler; another mod
// reads it too; the owner reads Mine; it goes when disposed and at the owner's unload; a late call reads nothing; a mod's own
// thread reads its own.
using System.Reflection;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace MapTests;

public sealed class MapNamedCodeReadsTests : MapTestBase, IDisposable
{
    private readonly ModContext? _outer = ModContext.CurrentMod;
    private readonly ModContext _ada = NewLoad("l9-ada", "Ada's Map", 9711);
    private readonly ModContext _bo = NewLoad("l9-bo", "", 9712);

    public MapNamedCodeReadsTests() => MapMenuModel.TestCaller = null;  // the registrations are the real mods'

    void IDisposable.Dispose()
    {
        _ada.Retire();
        _bo.Retire();
        ModContext.CurrentMod = _outer;
        Dispose();
    }

    private static ModContext NewLoad(string id, string name, ulong owner) =>
        HostAccess.CreateContext(new ModInfo(id, name, "1.0.0", Path.GetTempPath()), owner, Path.GetTempPath());

    private static T As<T>(ModContext? mod, Func<T> call)
    {
        var previous = ModContext.CurrentMod;
        ModContext.CurrentMod = mod;
        try { return call(); }
        finally { ModContext.CurrentMod = previous; }
    }

    [Fact]
    public void AHandlerReadsBackByModAndIdWithWhoseItIsAndNoCode()
    {
        var handle = As(_ada, () => MapActions.Handle("place", MapPermission.AnyPlayer, _ => MapActionResult.Done()));

        var own = As(_ada, () => MapActions.FindHandler("l9-ada", "place"))!;
        Assert.Equal(("place", "l9-ada", true, "Ada's Map: place"), (own.Name, own.Mod, own.Mine, own.DisplayName));
        var seenByBo = As(_bo, () => MapActions.FindHandler("l9-ada", "place"))!;   // another mod: whose, not its handler
        Assert.Equal(("l9-ada", false), (seenByBo.Mod, seenByBo.Mine));
        Assert.False(As(null, () => MapActions.FindHandler("l9-ada", "place"))!.Mine);
        Assert.Null(As(_ada, () => MapActions.FindHandler("l9-bo", "place")));     // ids are per mod
        Assert.Null(As(_ada, () => MapActions.FindOfferProvider("l9-ada", "place"))); // a handler is no provider
        Assert.Contains(As(_bo, () => MapActions.Handlers), h => h.Name == "place" && h.Mod == "l9-ada" && !h.Mine);

        handle.Dispose();                                                            // disposed: no longer declared
        Assert.Null(As(_ada, () => MapActions.FindHandler("l9-ada", "place")));
        Assert.DoesNotContain(As(_ada, () => MapActions.Handlers), h => h.Mod == "l9-ada");
    }

    [Fact]
    public void AnOfferProviderReadsBackTheSameWay()
    {
        var provider = As(_bo, () => MapActions.OfferProvider("give", _ => []));

        var own = As(_bo, () => MapActions.FindOfferProvider("l9-bo", "give"))!;
        Assert.Equal(("give", "l9-bo", true, "l9-bo: give"), (own.Name, own.Mod, own.Mine, own.DisplayName));  // no name: the id
        Assert.False(As(_ada, () => MapActions.FindOfferProvider("l9-bo", "give"))!.Mine);
        Assert.Null(As(_ada, () => MapActions.FindHandler("l9-bo", "give")));
        Assert.Contains(As(_ada, () => MapActions.OfferProviders), p => p.Name == "give" && p.Mod == "l9-bo" && !p.Mine);
        Assert.All(As(_ada, () => MapActions.OfferProviders), p => Assert.False(string.IsNullOrEmpty(p.DisplayName)));

        provider.Dispose();
        Assert.Null(As(_bo, () => MapActions.FindOfferProvider("l9-bo", "give")));
    }

    [Fact]
    public void TheOwnersUnloadTakesItsHandlersAndProviders()
    {
        As(_ada, () => MapActions.Handle("place", MapPermission.AnyPlayer, _ => MapActionResult.Done()));
        As(_ada, () => MapActions.OfferProvider("place", _ => []));
        As(_bo, () => MapActions.Handle("stay", MapPermission.AnyPlayer, _ => MapActionResult.Done()));

        _ada.Retire();
        Assert.Null(As(_bo, () => MapActions.FindHandler("l9-ada", "place")));
        Assert.Null(As(_bo, () => MapActions.FindOfferProvider("l9-ada", "place")));
        Assert.DoesNotContain(As(_bo, () => MapActions.Handlers), h => h.Mod == "l9-ada");
        Assert.DoesNotContain(As(_bo, () => MapActions.OfferProviders), h => h.Mod == "l9-ada");
        Assert.True(As(_bo, () => MapActions.FindHandler("l9-bo", "stay"))!.Mine);
    }

    [Fact]
    public void ALateCallReadsNothing()
    {
        As(_bo, () => MapActions.Handle("late", MapPermission.AnyPlayer, _ => MapActionResult.Done()));
        As(_bo, () => MapActions.OfferProvider("late", _ => []));
        var seen = new List<object?>();
        LateCalls.LateCall(_ada, () =>
        {
            lock (seen)
            {
                seen.Add(MapActions.FindHandler("l9-bo", "late"));
                seen.Add(MapActions.Handlers.Count == 0 ? null : "listed");
                seen.Add(MapActions.FindOfferProvider("l9-bo", "late"));
                seen.Add(MapActions.OfferProviders.Count == 0 ? null : "listed");
            }
        }, () => As(_bo, () => MapActions.Handlers.Count + MapActions.OfferProviders.Count));

        Assert.Equal(3 * 4, seen.Count);                                    // on the tick, on a worker, under its flow
        Assert.All(seen, Assert.Null);
        Assert.True(As(_bo, () => MapActions.FindHandler("l9-bo", "late"))!.Mine);
    }

    // [AnyThread]: a mod's own code on a thread of its own (no mod on it, nothing flowed) reads its entries Mine.
    [Fact]
    public void AModsOwnThreadReadsItsOwnEntriesMine()
    {
        As(_ada, () => MapActions.Handle("own", MapPermission.AnyPlayer, _ => MapActionResult.Done()));
        As(_ada, () => MapActions.OfferProvider("own", _ => []));
        var alc = new System.Runtime.Loader.AssemblyLoadContext("map-named-code-reads-mod", isCollectible: true);
        try
        {
            var code = alc.LoadFromAssemblyPath(typeof(MapNamedCodeBareThreadReads).Assembly.Location);
            ModContext.Remember(code, _ada);
            var type = code.GetType(typeof(MapNamedCodeBareThreadReads).FullName!)!;
            object? Run(string method) => type.GetMethod(method)!.Invoke(null, ["l9-ada", "own"]);

            Assert.True(((NamedCodeInfo?)Run(nameof(MapNamedCodeBareThreadReads.Handler)))?.Mine);
            Assert.True(((NamedCodeInfo?)Run(nameof(MapNamedCodeBareThreadReads.Provider)))?.Mine);
            Assert.False(MapNamedCodeBareThreadReads.Handler("l9-ada", "own")!.Mine);  // the same code in no mod's load context

            _ada.Retire();                                                           // its thread outlives it: a late call
            As(_bo, () => MapActions.Handle("own", MapPermission.AnyPlayer, _ => MapActionResult.Done()));
            Assert.Null(type.GetMethod(nameof(MapNamedCodeBareThreadReads.Handler))!.Invoke(null, ["l9-bo", "own"]));
        }
        finally { alc.Unload(); }
    }

    [Fact]
    public void TheReadsAreNotInlined()
    {
        foreach (var name in new[] { "FindHandler", "get_Handlers", "FindOfferProvider", "get_OfferProviders" })
            Assert.True(typeof(MapActions).GetMethod(name, BindingFlags.Public | BindingFlags.Static)!.MethodImplementationFlags.HasFlag(MethodImplAttributes.NoInlining), name);
        Assert.Throws<ArgumentNullException>(() => MapActions.FindHandler(null!, "x"));
        Assert.Throws<ArgumentNullException>(() => MapActions.FindOfferProvider("x", null!));
    }
}

/// <summary>MapActions' reads on a thread of its own with nothing flowed to it. <see cref="MapNamedCodeReadsTests"/> also loads
/// this assembly again in a collectible load context that names a mod, and calls these there.</summary>
public static class MapNamedCodeBareThreadReads
{
    public static NamedCodeInfo? Handler(string mod, string id) => OnBareThread(() => MapActions.FindHandler(mod, id));

    public static NamedCodeInfo? Provider(string mod, string id) => OnBareThread(() => MapActions.FindOfferProvider(mod, id));

    private static T OnBareThread<T>(Func<T> read)
    {
        T seen = default!;
        Thread thread;
        using (ExecutionContext.SuppressFlow())
        {
            thread = new Thread(() => seen = read());
            thread.Start();
        }
        thread.Join();
        return seen;
    }
}
