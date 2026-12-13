// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.BlockTests;

/// <summary>CreatureHandle.DisplayName (sweep s3 decision): the block's Name, else the game creature's name on a game
/// body, else the block's name as words. Never null, never the mod:name id.</summary>
[Collection(nameof(CreatureDisplayNameTests))]
public sealed class CreatureDisplayNameTests : IDisposable
{
    private readonly Func<string, (string Name, DisplayNameSource Source)?>? _gameName = CreatureHandle.GameNameOverride;
    public void Dispose() => CreatureHandle.GameNameOverride = _gameName;

    private static CreatureHandle Lower(string mod, string key, CreatureBlock block) =>
        Assert.IsType<CreatureHandle>(Compiler.Lower(new ModBlocks(mod, 1), key, block).Handle);

    [Fact]
    public void The_blocks_own_name_comes_first()
    {
        var asked = 0;
        CreatureHandle.GameNameOverride = _ => { asked++; return ("Vukah", DisplayNameSource.Catalog); };
        var handle = Lower("creature-name-test", "war-horse", new CreatureBlock { Name = "  Old Grey\t", Body = Bodies.Vukah });
        Assert.Equal("Old Grey", handle.DisplayName);
        Assert.Equal(DisplayNameSource.Mod, handle.DisplayNameSource);
        Assert.Equal(0, asked);
    }

    [Fact]
    public void A_game_body_without_a_name_takes_the_game_creatures_name()
    {
        string? template = null;
        CreatureHandle.GameNameOverride = t => { template = t; return ("Vukah Warrior", DisplayNameSource.Game); };
        var handle = Lower("creature-name-test", "war-horse", new CreatureBlock { Name = " ", Body = Bodies.Vukah });
        Assert.Equal("Vukah Warrior", handle.DisplayName);
        Assert.Equal(DisplayNameSource.Game, handle.DisplayNameSource);
        Assert.Equal(Bodies.Vukah.Template, template);
    }

    [Fact]
    public void Without_a_game_name_the_block_name_becomes_words_never_the_id()
    {
        CreatureHandle.GameNameOverride = _ => null;
        var handle = Lower("creature-name-test", "war-horse", new CreatureBlock { Body = Bodies.Vukah });
        Assert.Equal("War Horse", handle.DisplayName);
        Assert.Equal(DisplayNameSource.Derived, handle.DisplayNameSource);
        Assert.NotEqual(handle.ToString(), handle.DisplayName);
        Assert.DoesNotContain(':', handle.DisplayName);
    }

    [Fact]
    public void A_body_of_the_mods_own_is_never_named_after_a_game_creature()
    {
        // A body of its own is a new template (no game template to ask): the chain skips the game's name.
        CreatureHandle.GameNameOverride = _ => ("Vukah", DisplayNameSource.Catalog);
        Assert.Equal(("War Horse", DisplayNameSource.Derived), CreatureHandle.NameOf(null, "war-horse", gameTemplate: null));
        Assert.Equal(("Warhorse Mk2", DisplayNameSource.Derived), CreatureHandle.NameOf("", "warhorse_mk2", null));
        Assert.Equal(("Vukah", DisplayNameSource.Catalog), CreatureHandle.NameOf(null, "war-horse", "Enemy_Vukah_Melee"));
        // a blank game name is no name
        CreatureHandle.GameNameOverride = _ => (" ", DisplayNameSource.Game);
        Assert.Equal(("War Horse", DisplayNameSource.Derived), CreatureHandle.NameOf(null, "war-horse", "Enemy_Vukah_Melee"));
    }

    [Fact]
    public void With_no_creature_catalog_the_name_is_still_readable()
    {
        // No override and no native creatures service in the host: the catalog is not there to ask.
        var handle = Lower("creature-name-test", "cave-bear", new CreatureBlock { Body = Bodies.Vukah });
        Assert.Equal("Cave Bear", handle.DisplayName);
        Assert.Equal(DisplayNameSource.Derived, handle.DisplayNameSource);
    }
}
