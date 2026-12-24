// SPDX-License-Identifier: MIT
// Which creature templates are elites (CreatureRanks, since 0.2.0-dev.32.37): the game marks elites only in a creature template's name, so the rule reads
// the name for creatures of the enemies' side and a mod's lists put right what it gets wrong. Names are the game's own (native/services/creatures/catalog_data.inc).
using Kiln;
using Xunit;

namespace Kiln.CreaturesTests;

public sealed class CreatureRanksTests
{
    private static CreatureTemplate T(string name, CreatureKind kind = CreatureKind.Enemy, CreatureFlags flags = CreatureFlags.Catalog) =>
        new(Guid.NewGuid(), name, "", kind, flags, Faction.None, 1, 1, 0, Guid.Empty, Guid.Empty, 0, 0, 1, 1, Guid.Empty, Guid.Empty);

    [Theory]
    [InlineData("Enemy_Skeleton_Elite_Melee01_Dungeon")]
    [InlineData("Enemy_Scavenger_Melee_EliteArmored01")]
    [InlineData("Enemy_Vukah_Shaman_Elite_Totem")]
    [InlineData("Enemy_LizardpeopleDrak03_Elite_Melee_Leader")]
    [InlineData("enemy_fogger_elite_black_knight")]
    public void An_enemy_template_with_a_word_that_starts_with_Elite_is_one(string name) => Assert.True(CreatureRanks.IsElite(T(name)));

    [Theory]
    [InlineData("Enemy_Vukah_Melee")]
    [InlineData("Enemy_Scavenger_ColdHeights_Melee_FireElite")]            // the letters only: a miss leaves it stunnable, a match would make an ordinary one immune
    [InlineData("Enemy_Wildbeast_Boar_Summon_Shaman_Elite_Beast")]         // a beast an elite shaman calls: an ordinary boar
    [InlineData("Enemy_Fogger_Heavy_Elite_DEPRECATED")]
    [InlineData("Enemy_Vukah_Melee_Elite_Unarmored_WIP")]
    [InlineData("Player_Companion_Skeleton_Elite_Melee_GemOfGreaterNecromancy")]
    public void An_ordinary_summoned_or_unfinished_template_is_not(string name)
    {
        var ally = name.StartsWith("Player_", StringComparison.Ordinal) ? CreatureFlags.Ally : CreatureFlags.None;
        Assert.False(CreatureRanks.IsElite(T(name, flags: CreatureFlags.Catalog | ally)));
    }

    [Fact]
    public void Only_a_creature_of_the_enemies_side_is_one()
    {
        // a prop, a room or an item whose name says Elite is no creature
        Assert.False(CreatureRanks.IsElite(T("EliteGuardRoom", CreatureKind.None)));
        Assert.False(CreatureRanks.IsElite(T("Prop_EliteGuardRoom_Banner", CreatureKind.None)));
        Assert.False(CreatureRanks.IsElite(T("Villager_Elite_Guard", CreatureKind.Villager)));
        Assert.False(CreatureRanks.IsElite(T("Wildlife_Elite_Stag", CreatureKind.Wildlife)));
        Assert.False(CreatureRanks.IsElite(T("Enemy_Weakspot_Elite_Head", flags: CreatureFlags.Catalog | CreatureFlags.Weakspot)));
        Assert.True(T("Enemy_Skeleton_Elite_Melee01").IsElite);
        Assert.False(T("Enemy_Skeleton_Melee01").IsElite);
        Assert.Throws<ArgumentNullException>(() => CreatureRanks.IsElite(null!));
    }

    [Fact]
    public void A_mods_lists_add_and_take_away_and_end_with_their_handle()
    {
        var before = CreatureRanks.Added;
        var missed = T("Enemy_Probe_Ranks_Fireblade");
        var caught = T("Enemy_Probe_Elite_Ranks_Pup");
        Assert.False(CreatureRanks.IsElite(missed));
        Assert.True(CreatureRanks.IsElite(caught));
        var add = CreatureRanks.AddElite("enemy_probe_ranks_*");             // a glob, any case
        var not = CreatureRanks.AddNotElite("Enemy_Probe_Elite_Ranks_Pup");
        Assert.True(CreatureRanks.IsElite(missed));
        Assert.False(CreatureRanks.IsElite(caught));                          // the take-away beats the rule
        Assert.False(CreatureRanks.IsElite(T("Enemy_Probe_Rank")));           // the glob does not stretch past its letters
        Assert.Equal(before + 2, CreatureRanks.Added);
        not.Dispose();
        not.Dispose();
        Assert.True(CreatureRanks.IsElite(caught));
        add.Dispose();
        Assert.False(CreatureRanks.IsElite(missed));
        Assert.Equal(before, CreatureRanks.Added);
        Assert.Throws<ArgumentException>(() => CreatureRanks.AddElite(" "));
        // Patterns longer than 200 characters are accepted with a warning (W32).
        var longName = new string('a', 201);
        using (CreatureRanks.AddElite(longName))
            Assert.True(CreatureRanks.IsElite(T(longName)));
        Assert.False(CreatureRanks.IsElite(T(longName)));
        using (CreatureRanks.AddNotElite(longName))
            Assert.False(CreatureRanks.IsElite(T(longName)));
    }
    // ---- the rank of a live creature (0.2.0-dev.33.23: Kiln.Blocks' max-health shares, read on the thread that runs the programs)

    [Fact]
    public void A_creatures_rank_comes_from_its_templates_Boss_component_and_name()
    {
        var boss = T("Enemy_Probe_Rank_Fell_Thing", flags: CreatureFlags.Catalog | CreatureFlags.Boss);
        var elite = T("Enemy_Probe_Rank_Elite_Melee");
        var plain = T("Enemy_Probe_Rank_Melee");
        var bossElite = T("Enemy_Probe_Rank_Elite_Boss", flags: CreatureFlags.Catalog | CreatureFlags.Boss);
        var catalog = new[] { boss, elite, plain, bossElite }.ToDictionary(t => t.Id);
        var templates = new Dictionary<uint, Guid> { [5001] = boss.Id, [5002] = elite.Id, [5003] = plain.Id, [5004] = bossElite.Id, [5005] = Guid.NewGuid() };
        var (ofEntity, byId) = (CreatureRanks.TemplateOfEntity, CreatureRanks.TemplateById);
        CreatureRanks.TemplateOfEntity = e => templates.TryGetValue(e.Value, out var g) ? g : null;
        CreatureRanks.TemplateById = g => catalog.GetValueOrDefault(g);
        CreatureRanks.ForgetRanks();
        try
        {
            Assert.Equal(CreatureRank.Boss, CreatureRanks.RankOfEntity(new EntityId(5001)));
            Assert.Equal(CreatureRank.Elite, CreatureRanks.RankOfEntity(new EntityId(5002)));
            Assert.Equal(CreatureRank.Ordinary, CreatureRanks.RankOfEntity(new EntityId(5003)));
            Assert.Equal(CreatureRank.Boss, CreatureRanks.RankOfEntity(new EntityId(5004)));   // a boss named elite: its Boss component wins
            Assert.Equal(CreatureRank.Ordinary, CreatureRanks.RankOfEntity(new EntityId(7)));  // a player
            // not known: no such entity, a template the catalog does not have, no entity at all
            Assert.Null(CreatureRanks.RankOfEntity(new EntityId(5005)));
            Assert.Null(CreatureRanks.RankOfEntity(new EntityId(5999)));
            Assert.Null(CreatureRanks.RankOfEntity(default));
            // a mod's correction reaches ranks already read
            using (CreatureRanks.AddNotElite("Enemy_Probe_Rank_Elite_Melee"))
                Assert.Equal(CreatureRank.Ordinary, CreatureRanks.RankOfEntity(new EntityId(5002)));
            Assert.Equal(CreatureRank.Elite, CreatureRanks.RankOfEntity(new EntityId(5002)));
            // mods read the same rank (CreatureRanks.Of, since 0.2.0-dev.33.23): what a block's elite and boss damage parts use
            Assert.Equal(CreatureRank.Boss, CreatureRanks.Of(new EntityId(5001)));
            Assert.Equal(CreatureRank.Elite, CreatureRanks.Of(new EntityId(5002)));
            Assert.Null(CreatureRanks.Of(new EntityId(5005)));
            Assert.Equal(CreatureRank.Boss, CreatureRanks.Of(bossElite));
            Assert.Equal(CreatureRank.Elite, CreatureRanks.Of(elite));
            Assert.Equal(CreatureRank.Ordinary, CreatureRanks.Of(plain));
            // a read that fails is "not known", never an exception on the programs' thread
            CreatureRanks.TemplateOfEntity = _ => throw new KilnUnavailableException("world.concurrent", "off on this build");
            Assert.Null(CreatureRanks.RankOfEntity(new EntityId(5001)));
            Assert.Null(CreatureRanks.Of(new EntityId(5001)));
        }
        finally
        {
            (CreatureRanks.TemplateOfEntity, CreatureRanks.TemplateById) = (ofEntity, byId);
            CreatureRanks.ForgetRanks();
        }
    }

    [Fact]
    public void A_rank_has_a_name_for_players()
    {
        Assert.Equal("Ordinary", CreatureRank.Ordinary.DisplayName());
        Assert.Equal("Elite", CreatureRank.Elite.DisplayName());
        Assert.Equal("Boss", CreatureRank.Boss.DisplayName());
        Assert.False(string.IsNullOrEmpty(((CreatureRank)9).DisplayName()));
    }
}
