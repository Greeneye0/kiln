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
