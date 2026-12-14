// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Blocks.Tests;

/// <summary>Ask S (api-ranged, since 0.2.0-dev.33.3): VillagerFightRange's names and factories, a game enemy's band read from its
/// template (through VillagerRanged's seams), and the style arsenals' reach variants (through VillagerMoves' writer seam; no
/// native table). The fight flow over the fake game is VillagerFightTests'.</summary>
[Collection("VillagerMoves")]
public sealed class VillagerRangedTests : IDisposable
{
    private readonly Func<Guid, ArsenalSpec, string, Guid> _write = VillagerMoves.Write;
    private readonly Func<string, string, ContentValue?> _field = VillagerRanged.Field;
    private readonly Func<string, string?> _name = VillagerRanged.TemplateName;

    public VillagerRangedTests() => VillagerRanged.Reset();

    public void Dispose()
    {
        VillagerMoves.Write = _write;
        VillagerRanged.Field = _field;
        VillagerRanged.TemplateName = _name;
        VillagerRanged.Reset();
        VillagerMoves.Reset();
    }

    [Fact]
    public void ARangeHasANameAndTheGamesDefaults()
    {
        var r = new VillagerFightRange();
        Assert.Equal("Ranger 10 ± 2 m", r.DisplayName);
        Assert.Equal((VillagerFightClass.Ranger, 10d, 2d, 8d, 2d), (r.Class, r.Preferred, r.Variation, r.Engaged, r.EngagedVariation));
        Assert.Null(r.AttackTo);
        Assert.Equal("Archers", (r with { DisplayName = "Archers" }).DisplayName);
        Assert.Equal("Ranger 10 ± 2 m", (r with { DisplayName = " " }).DisplayName);  // blank falls back, never null
        var m = VillagerFightRange.Mage(12, 3);
        Assert.Equal((VillagerFightClass.Mage, 12d, 3d, 8d, 3d), (m.Class, m.Preferred, m.Variation, m.Engaged, m.EngagedVariation));
        Assert.Equal("Mage 12 ± 3 m", m.DisplayName);
        // the enum is the game's keen::enemy01::EnemyClass
        Assert.Equal((0, 1, 2), ((int)VillagerFightClass.Melee, (int)VillagerFightClass.Ranger, (int)VillagerFightClass.Mage));
        Assert.Equal(("Melee", "Ranger", "Mage", "Unknown"), (VillagerFightClass.Melee.DisplayName(),
            VillagerFightClass.Ranger.DisplayName(), VillagerFightClass.Mage.DisplayName(), ((VillagerFightClass)7).DisplayName()));
    }

    [Fact]
    public void FromTemplateReadsTheGameEnemysClassAndBand()
    {
        // Enemy_Scavenger_Ranger_Crossbow02 in the game's data: Ranger, 10 ± 10, engaged 10 ± 0
        var data = new Dictionary<string, double>
        {
            [VillagerRanged.PreferredPath] = 10, [VillagerRanged.VariationPath] = 10,
            [VillagerRanged.EngagedPath] = 10, [VillagerRanged.EngagedVariationPath] = 0,
        };
        VillagerRanged.Field = (template, path) => template != "Enemy_Scavenger_Ranger_Crossbow02" ? null
            : path == VillagerRanged.ClassPath ? new ContentValue(ContentValueType.Int, 1, 0, Guid.Empty, "Ranger")
            : new ContentValue(ContentValueType.Float, 0, data[path], Guid.Empty, null);
        VillagerRanged.TemplateName = _ => null;
        var r = VillagerFightRange.FromTemplate("Enemy_Scavenger_Ranger_Crossbow02");
        Assert.NotNull(r);
        Assert.Equal((VillagerFightClass.Ranger, 10d, 10d, 10d, 0d), (r!.Class, r.Preferred, r.Variation, r.Engaged, r.EngagedVariation));
        Assert.Equal(DisplayNames.FromDebugName("Enemy_Scavenger_Ranger_Crossbow02"), r.DisplayName);
        Assert.Null(VillagerFightRange.FromTemplate("NoSuchTemplate"));
        Assert.Throws<ArgumentException>(() => VillagerFightRange.FromTemplate(" "));
        // the game's values as they are (no Kiln-side limit); only what the checks refuse is kept inside them
        data[VillagerRanged.PreferredPath] = 500;
        Assert.Equal(500, VillagerFightRange.FromTemplate("Enemy_Scavenger_Ranger_Crossbow02")!.Preferred);
        data[VillagerRanged.PreferredPath] = -3;
        Assert.Equal(0, VillagerFightRange.FromTemplate("Enemy_Scavenger_Ranger_Crossbow02")!.Preferred);
    }

    [Fact]
    public void FromTemplateIsNullForAClassItDoesNotKnowOrAPathTheDataRefuses()
    {
        VillagerRanged.TemplateName = _ => null;
        // a class value outside the game's three is not copied as Mage (or Melee)
        VillagerRanged.Field = (_, path) => path == VillagerRanged.ClassPath
            ? new ContentValue(ContentValueType.Int, 7, 0, Guid.Empty, null)
            : new ContentValue(ContentValueType.Float, 0, 10, Guid.Empty, null);
        Assert.Null(VillagerFightRange.FromTemplate("Enemy_Future_Summoner"));
        VillagerRanged.Field = (_, path) => path == VillagerRanged.ClassPath
            ? new ContentValue(ContentValueType.Int, -1, 0, Guid.Empty, null)
            : new ContentValue(ContentValueType.Float, 0, 10, Guid.Empty, null);
        Assert.Null(VillagerFightRange.FromTemplate("Enemy_Future_Summoner"));
        // kiln.gamedata refuses the path for this template (no Enemy01BehaviorState): no brain, null, not a throw
        VillagerRanged.Field = (template, _) => throw new ArgumentException($"{template}.Enemy01BehaviorState.enemyClass: invalid argument");
        Assert.Null(VillagerFightRange.FromTemplate("Prop_Chest_Wood"));
    }

    [Fact]
    public void WithoutAnAttackBandTheStylesOwnArsenalStays()
    {
        var writes = 0;
        VillagerMoves.Write = (id, _, _) => { writes++; return id; };
        var own = Guid.NewGuid();
        Assert.Equal(own, VillagerRanged.Arsenal(VillagerFightStyle.SwordAndShield, own, null));
        Assert.Equal(own, VillagerRanged.Arsenal(VillagerFightStyle.SwordAndShield, own, VillagerFightRange.Ranger()));
        Assert.Equal(0, writes);
    }

    [Fact]
    public void AnAttackBandIsAReachVariantOfTheStyleWrittenOnce()
    {
        var writes = new List<(Guid Id, ArsenalSpec Spec, string Source)>();
        VillagerMoves.Write = (id, spec, source) => { writes.Add((id, spec, source)); return id; };
        var own = VillagerMoves.Styles[1].Arsenal;
        var band = VillagerFightRange.Ranger() with { AttackFrom = 6.1, AttackTo = 14.13 };
        var id = VillagerRanged.Arsenal(VillagerFightStyle.SwordAndShield, own, band);
        Assert.NotEqual(own, id);
        var (wid, spec, source) = Assert.Single(writes);
        Assert.Equal(id, wid);
        Assert.Equal("kiln:villager-moves/swordAndShield@6-14.25", source);  // kept to a quarter metre
        Assert.Equal(RuleIds.Derive("kiln", "arsenal", "villager-swordAndShield@6-14.25"), id);
        // the style's moves, in their order, each with the band's range
        var moves = VillagerMoves.Spec(VillagerMoves.Styles[1]).Attacks;
        Assert.Equal(moves.Select(a => (a.Name, a.Sequence)), spec.Attacks.Select(a => (a.Name, a.Sequence)));
        Assert.All(spec.Attacks, a => Assert.Equal((6d, 14.25d), (a.MinRange!.Value, a.MaxRange!.Value)));
        // the same band again (rounded alike) is the arsenal written before
        Assert.Equal(id, VillagerRanged.Arsenal(VillagerFightStyle.SwordAndShield, own, band with { AttackFrom = 5.9, AttackTo = 14.2 }));
        Assert.Single(writes);
        // AttackTo alone starts from 0; another style is another arsenal
        var dd = VillagerRanged.Arsenal(VillagerFightStyle.DualDaggers, VillagerMoves.Styles[4].Arsenal, new VillagerFightRange { AttackTo = 9 });
        Assert.Equal("kiln:villager-moves/dualDaggers@0-9", writes[^1].Source);
        Assert.NotEqual(id, dd);
    }

    [Fact]
    public void ReachVariantsHaveNoKilnSideLimit()
    {
        // mods choose their bands (owner: no arbitrary limits on Kiln's side); the arsenal writer's own limits still apply
        var writes = 0;
        VillagerMoves.Write = (id, _, _) => { writes++; return id; };
        var own = VillagerMoves.Styles[0].Arsenal;
        for (var i = 1; i <= 200; i++)
            Assert.NotEqual(own, VillagerRanged.Arsenal(VillagerFightStyle.Unarmed, own, new VillagerFightRange { AttackTo = i * 0.5 }));
        Assert.Equal(200, writes);
        // far past the game's own bands: a sniper at 250 m
        var far = VillagerRanged.Arsenal(VillagerFightStyle.Unarmed, own, new VillagerFightRange { Preferred = 200, AttackFrom = 150, AttackTo = 250 });
        Assert.NotEqual(own, far);
        // one already written still answers, without a write
        Assert.NotEqual(own, VillagerRanged.Arsenal(VillagerFightStyle.Unarmed, own, new VillagerFightRange { AttackTo = 0.5 }));
        Assert.Equal(201, writes);
    }

    [Fact]
    public void TheWritersRefusalPassesThrough()
    {
        VillagerMoves.Write = (_, _, _) => throw new ArgumentException("no such sequence");
        Assert.Throws<ArgumentException>(() =>
            VillagerRanged.Arsenal(VillagerFightStyle.Unarmed, Guid.Empty, new VillagerFightRange { AttackTo = 5 }));
        Assert.True(VillagerFights.Refusal(new ArgumentException()));  // which VillagerFights turns into a refused order
    }
}
