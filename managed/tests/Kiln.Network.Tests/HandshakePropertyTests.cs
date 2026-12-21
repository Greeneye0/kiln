// SPDX-License-Identifier: MIT
// Network.HandshakeProperty, the read-back of Network.SetHandshakeProperty (Kiln 1.0, contract section 5): the provider the
// handshake runs for a key, kept by key alone (the last setter's, a mod's or Kiln's), null for a key nobody set, once its
// setter unloaded, and for a late call of a mod that already unloaded. The read never runs the provider.
extern alias netapi;
using System.Reflection;
using Kiln.TestKit;
using Xunit;
using NetworkApi = netapi::Kiln.Network;  // the class: this project's namespace Kiln.Network hides the name

namespace Kiln.Network.Tests;

[Collection(nameof(SteamGuardRelayTests))]  // Backend.Current and NetEngine's property table: never at once with the others
public sealed class HandshakePropertyTests : IDisposable
{
    private const string Prefix = "kiln-test.handshake-property.";

    private readonly IKilnBackend _previous = Backend.Current;
    private readonly ModContext? _outer = ModContext.CurrentMod;
    private readonly ModContext _ada, _bo;

    public HandshakePropertyTests()
    {
        Backend.Current = new SteamMessagesTests.FakeBackend();
        _ada = NewLoad("ada-mod", 7101);
        _bo = NewLoad("bo-mod", 7102);
    }

    public void Dispose()
    {
        _ada.Retire();
        _bo.Retire();
        ModContext.CurrentMod = _outer;
        Backend.Current = _previous;
        // Kiln's own keys (no owner) stay for the process: take every key of this class out again
        var properties = (System.Collections.IDictionary)typeof(NetEngine)
            .GetField("Properties", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        foreach (var key in properties.Keys.Cast<string>().Where(k => k.StartsWith(Prefix, StringComparison.Ordinal)).ToList())
            properties.Remove(key);
    }

    private static ModContext NewLoad(string id, ulong owner) =>
        HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", Path.GetTempPath()), owner, Path.GetTempPath());

    private static T As<T>(ModContext? mod, Func<T> call)
    {
        var previous = ModContext.CurrentMod;
        ModContext.CurrentMod = mod;
        try { return call(); }
        finally { ModContext.CurrentMod = previous; }
    }

    private static void As(ModContext? mod, Action call) => As(mod, () => { call(); return 0; });

    [Fact]
    public void ReadsBackTheProviderSetForTheKeyWithoutRunningIt()
    {
        var runs = 0;
        Func<string> hash = () => { runs++; return "abc"; };
        const string key = Prefix + "hash";

        Assert.Null(As(_ada, () => NetworkApi.HandshakeProperty(key)));      // nothing set the key
        As(_ada, () => NetworkApi.SetHandshakeProperty(key, hash));
        Assert.Same(hash, As(_ada, () => NetworkApi.HandshakeProperty(key)));
        Assert.Null(As(_ada, () => NetworkApi.HandshakeProperty(key + ".other")));
        Assert.Null(As(_ada, () => NetworkApi.HandshakeProperty(Prefix + "HASH")));  // ordinal keys, as the wire compares them
        Assert.Equal(0, runs);                                              // the read never runs it

        Func<string> next = () => "def";
        As(_ada, () => NetworkApi.SetHandshakeProperty(key, next));            // set again: the new provider
        Assert.Same(next, As(_ada, () => NetworkApi.HandshakeProperty(key)));
    }

    [Fact]
    public void KeysAreKeptByKeyAloneSoEveryModReadsTheProviderInForce()
    {
        const string key = Prefix + "shared";
        Func<string> adas = () => "ada", bos = () => "bo", kilns = () => "kiln";

        As(_ada, () => NetworkApi.SetHandshakeProperty(key, adas));
        Assert.Same(adas, As(_bo, () => NetworkApi.HandshakeProperty(key)));   // another mod's key reads its provider
        Assert.Same(adas, As(null, () => NetworkApi.HandshakeProperty(key)));  // so does Kiln's own call

        As(_bo, () => NetworkApi.SetHandshakeProperty(key, bos));              // the last setter wins, for every reader
        Assert.Same(bos, As(_ada, () => NetworkApi.HandshakeProperty(key)));
        Assert.NotSame(adas, As(_ada, () => NetworkApi.HandshakeProperty(key)));  // how a mod sees that its own is not in force

        As(null, () => NetworkApi.SetHandshakeProperty(Prefix + "kiln", kilns));  // Kiln's own key
        Assert.Same(kilns, As(_ada, () => NetworkApi.HandshakeProperty(Prefix + "kiln")));
    }

    [Fact]
    public void TheSettersUnloadTakesItsKeysAndLeavesTheOthers()
    {
        Func<string> adas = () => "ada", bos = () => "bo";
        As(_ada, () => NetworkApi.SetHandshakeProperty(Prefix + "ada", adas));
        As(_bo, () => NetworkApi.SetHandshakeProperty(Prefix + "bo", bos));

        _ada.Retire();
        Assert.Null(As(_bo, () => NetworkApi.HandshakeProperty(Prefix + "ada")));
        Assert.Same(bos, As(_bo, () => NetworkApi.HandshakeProperty(Prefix + "bo")));

        var again = NewLoad("ada-mod", 7103);                                // the same mod loaded again starts without it
        try { Assert.Null(As(again, () => NetworkApi.HandshakeProperty(Prefix + "ada"))); }
        finally { again.Retire(); }
    }

    [Fact]
    public void ALateCallReadsNothingAndChangesNothing()
    {
        const string key = Prefix + "late";
        Func<string> bos = () => "bo";
        As(_bo, () => NetworkApi.SetHandshakeProperty(key, bos));               // a live mod's key, there for any other reader

        var seen = new List<Func<string>?>();
        LateCalls.LateCall(_ada, () => { lock (seen) seen.Add(NetworkApi.HandshakeProperty(key)); }, () => NetEngine.PropertyOf(key));

        Assert.Equal(3, seen.Count);                                         // on the tick, on a worker, under its flow
        Assert.All(seen, f => Assert.Null(f));
        Assert.Same(bos, As(_bo, () => NetworkApi.HandshakeProperty(key)));    // the live mod still reads it
    }

    [Fact]
    public void ANullKeyThrows()
    {
        Assert.Throws<ArgumentNullException>(() => As(_ada, () => NetworkApi.HandshakeProperty(null!)));
        Assert.NotNull(typeof(NetworkApi).GetMethod(nameof(NetworkApi.HandshakeProperty))!.GetCustomAttribute<AnyThreadAttribute>());
    }
}
