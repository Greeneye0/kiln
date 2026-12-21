// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln;

/// <summary>OwnedEntityRecords.Body and Bodies (since 1.0), the gets of DefineBody: the calling mod's own definitions of this mod
/// load, as given; another mod's read null; nothing after the mod unloads, and its late calls never throw.</summary>
[Collection("instance data")]
public sealed class OwnedEntityBodyReadTests : IDisposable
{
    private static readonly TemplateInfo Horse = new(Guid.Parse("70c1d2e3-f4a5-4b6c-8d7e-9f8a7b6c5d4e"), "Mount_Horse", "Horse",
        TemplateKind.Creature, false, true);
    private readonly InstanceHarness _h = new();
    private readonly List<ModContext> _mods = [];
    private readonly HashSet<ModContext> _retired = [];

    private ModContext NewMod(string id)
    {
        var mod = TestMods.Create(id);
        _mods.Add(mod);
        return mod;
    }

    private static OwnedEntityBodyDefinition Def(string id, double halfWidth = 0.6) => new(id, Horse, 1, halfWidth, 1.2, 1.8);

    private static OwnedEntityBodyDefinition? Body(ModContext mod, string id) => TestMods.As(mod, () => OwnedEntityRecords.Body(id));

    private static IReadOnlyList<OwnedEntityBodyDefinition> Bodies(ModContext mod) => TestMods.As(mod, () => OwnedEntityRecords.Bodies);

    public void Dispose()
    {
        foreach (var mod in _mods)
            if (!_retired.Contains(mod)) TestMods.Retire(mod);  // its definitions go with it
        _h.Dispose();
    }

    [Fact]
    public void DefineBody_reads_back_as_given()
    {
        var mod = NewMod("stable-a");
        Assert.Null(Body(mod, "stable-a:horse"));
        Assert.Empty(Bodies(mod));
        var horse = Def("stable-a:horse");
        var cart = Def("stable-a:cart", 1.5);
        TestMods.As(mod, () =>
        {
            OwnedEntityRecords.DefineBody(horse);
            OwnedEntityRecords.DefineBody(cart);
        });
        Assert.Same(horse, Body(mod, "stable-a:horse"));
        Assert.Equal(cart, Body(mod, "stable-a:cart"));
        Assert.Equal(1.5, Body(mod, "stable-a:cart")!.HalfWidth);
        Assert.Null(Body(mod, "stable-a:mule"));     // never defined
        Assert.Null(Body(mod, "STABLE-A:horse"));    // IDs are exact (ordinal), as DefineBody's
        Assert.Equal(new[] { "stable-a:cart", "stable-a:horse" }, Bodies(mod).Select(b => b.Id).ToArray());  // by ID
        Assert.Throws<ArgumentNullException>(() => Body(mod, null!));
    }

    [Fact]
    public void Each_mod_reads_its_own_bodies()
    {
        var a = NewMod("stable-b");
        var b = NewMod("wagons-b");
        TestMods.As(a, () => OwnedEntityRecords.DefineBody(Def("stable-b:horse")));
        TestMods.As(b, () => OwnedEntityRecords.DefineBody(Def("wagons-b:wagon")));
        Assert.Null(Body(a, "wagons-b:wagon"));  // another mod's definition: not this mod's
        Assert.Null(Body(b, "stable-b:horse"));
        Assert.Equal(new[] { "stable-b:horse" }, Bodies(a).Select(d => d.Id).ToArray());
        Assert.Equal(new[] { "wagons-b:wagon" }, Bodies(b).Select(d => d.Id).ToArray());
        Assert.Null(OwnedEntityRecords.Body("stable-b:horse"));  // no mod: nothing of its own
        Assert.Empty(OwnedEntityRecords.Bodies);
    }

    // R6 (DECISIONS "Late calls R6", rule (b); For R6 B19, C6): code Kiln runs for a mod as it unloads (the retired instance
    // on the thread) gets DefineBody's 0.2.0-dev.33.23 checks and their throws (bounds out of range, an ID the next load
    // registered), then registers nothing, logged once: 33.23 registered a body that nothing removed. Code of the gone mod
    // with no mod on the thread (its own thread, a timer, an await) makes no check and registers nothing.
    [Fact]
    public void The_retired_instances_DefineBody_gets_33_23s_checks_and_then_registers_nothing()
    {
        var old = NewMod("stable-r");
        _retired.Add(old);
        var next = NewMod("stable-r");
        TestMods.As(next, () => OwnedEntityRecords.DefineBody(Def("stable-r:cart")));
        var thrown = new List<string>();
        void Try(OwnedEntityBodyDefinition d)
        {
            try { OwnedEntityRecords.DefineBody(d); }
            catch (ArgumentException e) { lock (thrown) thrown.Add(e.Message); }
        }
        Kiln.TestKit.LateCalls.LateCall(old, () =>
        {
            Try(Def("stable-r:horse", halfWidth: 20));  // bounds out of range
            Try(Def("stable-r:cart"));                   // the next load's
            Try(Def("stable-r:horse"));                  // fine: registers nothing
        }, () => string.Join(",", Bodies(next).Select(b => b.Id)));
        Assert.Equal(4, thrown.Count);  // the retired instance, on the tick and on a worker
        Assert.Equal(2, thrown.Count(m => m.Contains("valid bounds", StringComparison.Ordinal)));
        Assert.Equal(2, thrown.Count(m => m.Contains("owned body 'stable-r:cart' is already registered", StringComparison.Ordinal)));
        TestMods.As(next, () => OwnedEntityRecords.DefineBody(Def("stable-r:horse")));  // free: the retired instance took none
        Assert.Equal(new[] { "stable-r:cart", "stable-r:horse" }, Bodies(next).Select(b => b.Id).ToArray());
    }

    [Fact]
    public void An_unloaded_mod_reads_nothing_and_its_late_calls_never_throw()
    {
        var mod = NewMod("stable-c");
        TestMods.As(mod, () => OwnedEntityRecords.DefineBody(Def("stable-c:horse")));
        Assert.NotNull(Body(mod, "stable-c:horse"));
        TestMods.Retire(mod);
        _retired.Add(mod);
        Assert.Null(Body(mod, "stable-c:horse"));  // a late call: null, no throw
        Assert.Empty(Bodies(mod));
        var again = NewMod("stable-c");  // its next load starts with no definitions
        Assert.Null(Body(again, "stable-c:horse"));
        Assert.Empty(Bodies(again));
        TestMods.As(again, () => OwnedEntityRecords.DefineBody(Def("stable-c:horse")));
        Assert.NotNull(Body(again, "stable-c:horse"));
    }
}
