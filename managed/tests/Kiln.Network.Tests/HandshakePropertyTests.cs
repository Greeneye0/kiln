// SPDX-License-Identifier: MIT
// Network.HandshakeProperty, the read-back of Network.SetHandshakeProperty (Kiln 1.0, contract section 5): what the handshake
// sends for a key, kept by key alone (the last setter's, a mod's or Kiln's), with whose it is; the provider only for the mod
// that set it; null for a key nobody set, once its setter unloaded, and for a late call of a mod that already unloaded. The
// read never runs a provider.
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
    public void ReadsBackTheSettersOwnProviderWithoutRunningIt()
    {
        var runs = 0;
        Func<string> hash = () => { runs++; return "abc"; };
        const string key = Prefix + "hash";

        Assert.Null(As(_ada, () => NetworkApi.HandshakeProperty(key)));      // nothing set the key
        As(_ada, () => NetworkApi.SetHandshakeProperty(key, hash));
        var info = As(_ada, () => NetworkApi.HandshakeProperty(key))!;
        Assert.Equal(key, info.Key);
        Assert.Equal("ada-mod", info.Mod);
        Assert.True(info.Mine);
        Assert.Same(hash, info.Provider);                                    // the do's own terms, for its own mod
        Assert.Equal("ada-mod: " + key, info.DisplayName);
        Assert.Null(As(_ada, () => NetworkApi.HandshakeProperty(key + ".other")));
        Assert.Null(As(_ada, () => NetworkApi.HandshakeProperty(Prefix + "HASH")));  // ordinal keys, as the wire compares them
        Assert.Equal(0, runs);                                              // the read never runs it

        Func<string> next = () => "def";
        As(_ada, () => NetworkApi.SetHandshakeProperty(key, next));            // set again: the new provider
        Assert.Same(next, As(_ada, () => NetworkApi.HandshakeProperty(key))!.Provider);
    }

    [Fact]
    public void KeysAreKeptByKeyAloneAndAnotherOwnersProviderIsNeverHandedOut()
    {
        const string key = Prefix + "shared";
        Func<string> adas = () => "ada", bos = () => "bo", kilns = () => "kiln";

        As(_ada, () => NetworkApi.SetHandshakeProperty(key, adas));
        var seenByBo = As(_bo, () => NetworkApi.HandshakeProperty(key))!;     // another mod's key: whose, not its code
        Assert.Equal(("ada-mod", false), (seenByBo.Mod, seenByBo.Mine));
        Assert.Null(seenByBo.Provider);
        var seenByKiln = As(null, () => NetworkApi.HandshakeProperty(key))!;  // Kiln's own call: no mod's code either
        Assert.Equal(("ada-mod", false), (seenByKiln.Mod, seenByKiln.Mine));
        Assert.Null(seenByKiln.Provider);

        As(_bo, () => NetworkApi.SetHandshakeProperty(key, bos));              // the last setter wins, for every reader
        var seenByAda = As(_ada, () => NetworkApi.HandshakeProperty(key))!;
        Assert.Equal(("bo-mod", false), (seenByAda.Mod, seenByAda.Mine));    // how a mod sees that its own is not in force
        Assert.Null(seenByAda.Provider);
        Assert.Same(bos, As(_bo, () => NetworkApi.HandshakeProperty(key))!.Provider);

        As(null, () => NetworkApi.SetHandshakeProperty(Prefix + "kiln", kilns));  // Kiln's own key
        var kiln = As(_ada, () => NetworkApi.HandshakeProperty(Prefix + "kiln"))!;
        Assert.Equal(((string?)null, false), (kiln.Mod, kiln.Mine));
        Assert.Null(kiln.Provider);
        Assert.Equal("Kiln: " + Prefix + "kiln", kiln.DisplayName);
        Assert.False(As(null, () => NetworkApi.HandshakeProperty(Prefix + "kiln"))!.Mine);  // false outside mod code
    }

    [Fact]
    public void TheSettersUnloadTakesItsKeysAndLeavesTheOthers()
    {
        Func<string> adas = () => "ada", bos = () => "bo";
        As(_ada, () => NetworkApi.SetHandshakeProperty(Prefix + "ada", adas));
        As(_bo, () => NetworkApi.SetHandshakeProperty(Prefix + "bo", bos));

        _ada.Retire();
        Assert.Null(As(_bo, () => NetworkApi.HandshakeProperty(Prefix + "ada")));
        Assert.Same(bos, As(_bo, () => NetworkApi.HandshakeProperty(Prefix + "bo"))!.Provider);

        var again = NewLoad("ada-mod", 7103);                                // the same mod loaded again starts without it
        try
        {
            Assert.Null(As(again, () => NetworkApi.HandshakeProperty(Prefix + "ada")));
            As(again, () => NetworkApi.SetHandshakeProperty(Prefix + "ada", adas));
            Assert.True(As(again, () => NetworkApi.HandshakeProperty(Prefix + "ada"))!.Mine);  // the new load's own
        }
        finally { again.Retire(); }
    }

    [Fact]
    public void ALateCallReadsNothingAndChangesNothing()
    {
        const string key = Prefix + "late";
        Func<string> bos = () => "bo";
        As(_bo, () => NetworkApi.SetHandshakeProperty(key, bos));               // a live mod's key, there for any other reader

        var seen = new List<HandshakePropertyInfo?>();
        LateCalls.LateCall(_ada, () => { lock (seen) seen.Add(NetworkApi.HandshakeProperty(key)); }, () => NetEngine.PropertyOf(key));

        Assert.Equal(3, seen.Count);                                         // on the tick, on a worker, under its flow
        Assert.All(seen, f => Assert.Null(f));
        Assert.Same(bos, As(_bo, () => NetworkApi.HandshakeProperty(key))!.Provider);  // the live mod still reads it
    }

    [Fact]
    public void ANullKeyThrows()
    {
        Assert.Throws<ArgumentNullException>(() => As(_ada, () => NetworkApi.HandshakeProperty(null!)));
        Assert.NotNull(typeof(NetworkApi).GetMethod(nameof(NetworkApi.HandshakeProperty))!.GetCustomAttribute<AnyThreadAttribute>());
    }

    [Fact]
    public void TheDisplayNameIsNeverEmpty()
    {
        Assert.Equal("Kiln", new HandshakePropertyInfo { Key = "k" }.DisplayName);
        Assert.Equal("Kiln", new HandshakePropertyInfo { Key = "k", DisplayName = "" }.DisplayName);
        Assert.Equal("Kiln", new HandshakePropertyInfo { Key = "k", DisplayName = null! }.DisplayName);
    }
}
