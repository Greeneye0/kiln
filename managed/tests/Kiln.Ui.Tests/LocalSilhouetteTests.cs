// SPDX-License-Identifier: MIT
// Ui.World.LocalSilhouette (api-appearance S, since 0.2.0-dev.33): refused while ui.local_silhouette is off (always, on this build), and the
// leases' rules for when a pass exists: load order, newest first within a mod, disposal shows the layer below, a mod's unload and a new client
// world end its leases, and no lease means no extra pass. The native row: native/services/ui/tests/local_silhouette_test.cpp.
using Xunit;
using Kiln;
using FakeUi = Kiln.FakeUi;

namespace LocalSilhouetteTestSuite;

[Collection(FakeUi.UiSerial.Name)]
public sealed class LocalSilhouetteTests : IDisposable
{
    private static readonly Color Own = new(255, 255, 255, 40), Faint = new(120, 180, 255, 60), Strong = new(120, 180, 255, 160),
        Red = new(255, 64, 64, 90);
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly List<ModContext> _mods = [];
    private uint _world = 5;

    public LocalSilhouetteTests()
    {
        FakeUi.FakeUiTable.Install();
        Backend.Current = new FakeUi.FakeUiTable.Backend();
        UiNative.ResetForTests();
        LocalSilhouettes.ResetForTests();
        LocalSilhouettes.World = () => _world;
    }

    public void Dispose()
    {
        LocalSilhouettes.ResetForTests();
        foreach (var m in _mods) m.Retire();
        Backend.Current = _previous;
        UiNative.ResetForTests();
        FakeUi.FakeUiTable.Free();
    }

    private ModContext Mod(string id, ulong owner, int loadIndex)
    {
        var mod = HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", Path.GetTempPath()), owner, Path.GetTempPath());
        _mods.Add(mod);
        var previous = LocalSilhouettes.LoadIndex;
        LocalSilhouettes.LoadIndex = m => ReferenceEquals(m, mod) ? loadIndex : previous(m);
        return mod;
    }

    private static IDisposable As(ModContext? mod, Color tint)
    {
        var old = HostAccess.Current;
        HostAccess.Current = mod;
        try { return Ui.World.LocalSilhouette(tint); }
        finally { HostAccess.Current = old; }
    }

    private static void On() => LocalSilhouettes.Require = static _ => { };

    [Fact]
    public void It_is_refused_while_the_row_is_off_and_draws_nothing()
    {
        var e = Assert.Throws<KilnUnavailableException>(() => Ui.World.LocalSilhouette(Faint));
        Assert.Equal(Ui.World.LocalSilhouetteCapability, e.Capability);
        Assert.Equal("ui.local_silhouette", Ui.World.LocalSilhouetteCapability);
        Assert.Empty(LocalSilhouettes.Leases);
        Assert.Null(LocalSilhouettes.Top);  // the default: no extra pass
    }

    [Fact]
    public void A_tint_that_never_shows_is_refused_first()
    {
        On();
        Assert.Throws<ArgumentException>(() => Ui.World.LocalSilhouette(new Color(255, 255, 255, 0)));
        Assert.Empty(LocalSilhouettes.Leases);
    }

    [Fact]
    public void Leases_compose_in_load_order_and_disposal_shows_the_layer_below()
    {
        On();
        var early = Mod("early-mod", 301, loadIndex: 1);
        var late = Mod("late-mod", 302, loadIndex: 2);
        var lateLease = As(late, Red);
        var kilnLease = As(null, Own);
        var faint = As(early, Faint);
        var strong = As(early, Strong);
        // Kiln's own first, then the early mod (oldest first), then the late mod: the late mod's draws
        Assert.Equal(new[] { Own, Faint, Strong, Red }, LocalSilhouettes.Leases.Select(l => l.Tint));
        Assert.Equal(Red, LocalSilhouettes.Top);
        lateLease.Dispose();
        Assert.Equal(Strong, LocalSilhouettes.Top);
        lateLease.Dispose();  // twice: nothing
        Assert.Equal(Strong, LocalSilhouettes.Top);
        faint.Dispose();  // a lower layer going away leaves the top one
        Assert.Equal(Strong, LocalSilhouettes.Top);
        strong.Dispose();
        Assert.Equal(Own, LocalSilhouettes.Top);
        kilnLease.Dispose();
        Assert.Null(LocalSilhouettes.Top);
    }

    [Fact]
    public void A_mods_unload_ends_its_leases_and_it_cannot_take_more()
    {
        On();
        var mod = Mod("unloading-mod", 303, loadIndex: 4);
        var kilnLease = As(null, Own);
        As(mod, Faint);
        As(mod, Strong);
        Assert.Equal(Strong, LocalSilhouettes.Top);
        mod.Retire();
        Assert.Equal(Own, LocalSilhouettes.Top);
        Assert.Single(LocalSilhouettes.Leases);
        Assert.Throws<InvalidOperationException>(() => As(mod, Faint));
        kilnLease.Dispose();
    }

    [Fact]
    public void A_new_client_world_ends_every_lease()
    {
        On();
        var mod = Mod("world-mod", 304, loadIndex: 0);
        var lease = (LocalSilhouettes.Lease)As(mod, Faint);
        Assert.Equal(Faint, LocalSilhouettes.Top);
        _world = 6;  // menu, then another hosted or joined game: the lease does not follow
        Assert.Null(LocalSilhouettes.Top);
        Assert.True(lease.Ended);
        Assert.Empty(LocalSilhouettes.Leases);
        lease.Dispose();
        As(mod, Strong);  // a lease taken in the new world draws there
        Assert.Equal(Strong, LocalSilhouettes.Top);
    }
}
