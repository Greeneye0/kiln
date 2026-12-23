// SPDX-License-Identifier: MIT
// A pet's name for players (owner 11-29: every type that names a game thing has DisplayName, never null or empty, with its
// DisplayNameSource; docs/kiln/modding/display-names.md): its definition's Name (Mod), else its body's name (the
// creature's: Kiln's creature catalog, else made from its template name. A block uses its Name, then its game body's
// catalog name, then its key in words), else one made from the definition id. PetSnapshot.Label and
// PetViewEntry.Label carry the same name; the view's wire carries the source (flags bits 5-6) and a client of a view from an
// older server still never shows the id.
using Kiln;
using Xunit;

namespace Kiln.PetsTests;

public sealed class PetDisplayNameTests : IDisposable
{
    /// <summary>Game creatures with names for players and where they come from, as kiln.creatures' catalog gives them.</summary>
    private sealed class NamedCreatures : IPetCreatureSource
    {
        public bool Ready { get; set; } = true;
        public bool Throws { get; set; }
        public int Resolves;

        public PetCreatureInfo? Resolve(string id, out string? reason)
        {
            Resolves++;
            if (Throws) throw new KilnUnavailableException("kiln.creatures", "the creature catalog went away");
            reason = null;
            switch (id)
            {
                case "game:enemy_wildbeast_wolf":
                    return new PetCreatureInfo(id, new Guid("11111111-0000-0000-0000-000000000001"), null, 25, "Fen Wolf", NameSource: DisplayNameSource.Catalog);
                case "game:animal_wildlife_dog":
                    return new PetCreatureInfo(id, new Guid("88888888-0000-0000-0000-000000000008"), null, 10, "Wildlife Dog", null, CreatureKind.Wildlife,
                        DisplayNameSource.Derived);
                default:
                    reason = $"CreatureUnknown: the game has no creature {id} on this build";
                    return null;
            }
        }
    }

    private readonly FakeWorld _world = new();
    private readonly FakeStore _store = new();
    private readonly PetRoster _roster;
    private readonly NamedCreatures _creatures = new();
    private readonly CharacterKey _a = new(0xA, new Guid("aaaaaaaa-0000-0000-0000-00000000000a"));

    public PetDisplayNameTests()
    {
        PetsRuntime.ResetForTests();
        PetCreatures.ResetForTests();
        PetCreatures.Source = _creatures;
        Assert.True(Pets.DefineAs(new PetDefinition { Id = "mod-a:hound", Creature = "game:enemy_wildbeast_wolf", Name = "Rex" }, "mod-a").Ok);
        Assert.True(Pets.DefineAs(new PetDefinition { Id = "mod-a:wolf", Creature = "game:enemy_wildbeast_wolf" }, "mod-a").Ok);
        Assert.True(Pets.DefineAs(new PetDefinition { Id = "mod-a:pup", Creature = "game:animal_wildlife_dog" }, "mod-a").Ok);
        PetsRuntime.DrainEventsForTests(out _);
        _roster = new PetRoster(_world, _store) { Post = _ => { } };
    }

    public void Dispose()
    {
        _roster.Detach();
        PetsRuntime.ResetForTests();
        PetCreatures.ResetForTests();
    }

    private PetSnapshot Grant(string def)
    {
        var t = _roster.Submit(new PetRoster.Op { Kind = PetRoster.Kind.Grant, OperationId = Guid.NewGuid(), OwnerKey = _a, Definition = def, Payload = "grant|" + def });
        for (var i = 0; i < 20 && !t.IsCompleted; i++)
        {
            _roster.Step();
            _world.Step++;
            _world.Now += 1 / 60.0;
        }
        Assert.True(t.IsCompleted && t.Result.Ok, t.Result.Reason);
        return t.Result.Pet!;
    }

    [Fact]
    public void A_pet_is_named_by_its_definitions_Name_first()
    {
        var p = Grant("mod-a:hound");
        Assert.Equal("Rex", p.DisplayName);
        Assert.Equal(DisplayNameSource.Mod, p.DisplayNameSource);
        Assert.Equal(p.DisplayName, p.Label);                         // Label is the same name
    }

    [Fact]
    public void Without_a_Name_a_pet_is_named_by_its_creature_never_by_its_definition_id()
    {
        var wolf = Grant("mod-a:wolf");
        Assert.Equal("Fen Wolf", wolf.DisplayName);                    // the creature's catalog name (red: the definition id)
        Assert.Equal(DisplayNameSource.Catalog, wolf.DisplayNameSource);
        Assert.Equal("Fen Wolf", wolf.Label);
        var pup = Grant("mod-a:pup");
        Assert.Equal("Wildlife Dog", pup.DisplayName);                 // a creature the catalog does not name: its made name
        Assert.Equal(DisplayNameSource.Derived, pup.DisplayNameSource);
        Assert.DoesNotContain(":", pup.Label);
    }

    [Fact]
    public void A_creature_is_resolved_once_for_its_name()
    {
        var p = Grant("mod-a:wolf");
        var n = _creatures.Resolves;
        for (var i = 0; i < 5; i++) Assert.Equal("Fen Wolf", _roster.Get(p.Id)!.DisplayName);
        Assert.Equal(n, _creatures.Resolves);                          // remembered: no catalog search per snapshot
    }

    [Fact]
    public void A_dormant_pet_or_one_whose_creature_is_not_readable_yet_has_a_name_made_from_its_definition_id()
    {
        _creatures.Ready = false;                                      // a client before its content is ready
        PetCreatures.Source = _creatures;                              // (forgets what was resolved)
        var p = Grant("mod-a:wolf");
        Assert.Equal("Wolf", p.DisplayName);                           // "mod-a:wolf": its name part, made readable
        Assert.Equal(DisplayNameSource.Derived, p.DisplayNameSource);
        _creatures.Ready = true;                                       // not remembered while unreadable: named once it is
        Assert.Equal("Fen Wolf", _roster.Get(p.Id)!.DisplayName);
        Assert.Equal(("Hound", DisplayNameSource.Derived), PetNames.Of(null, "other-mod:hound"));   // no definition here
    }

    [Fact]
    public void A_creature_lookup_that_fails_never_fails_the_pet_it_names()
    {
        var p = Grant("mod-a:hound");                                  // named by its definition: no lookup
        _creatures.Throws = true;
        PetCreatures.Source = _creatures;                              // (forgets what was resolved)
        var wolf = Grant("mod-a:wolf");                                // the request completes; the name waits
        Assert.Equal(("Wolf", DisplayNameSource.Derived), (wolf.DisplayName, wolf.DisplayNameSource));
        Assert.Equal("Rex", _roster.Get(p.Id)!.DisplayName);
        _creatures.Throws = false;                                     // not remembered: named once the lookup works
        Assert.Equal("Fen Wolf", _roster.Get(wolf.Id)!.DisplayName);
    }

    [Fact]
    public void The_owners_view_carries_the_name_and_its_source_across_the_wire()
    {
        Grant("mod-a:wolf");
        Grant("mod-a:hound");
        var entries = _roster.ViewOf(_a);
        Assert.Equal(new[] { "Fen Wolf", "Rex" }, entries.Select(e => e.DisplayName).Order().ToArray());
        var sent = new PetOwnerView(1, 2, 3, entries);
        var back = PetViewCodec.Read(PetViewCodec.Write(sent), out var error)!;
        Assert.Null(error);
        back = PetViewCodec.ReadOrders(PetViewCodec.WriteOrders(sent), out _)!.Into(back);   // what the orders do is message 4
        Assert.Equal(entries, back.Entries);
        Assert.Equal(DisplayNameSource.Catalog, back.Entries.Single(e => e.Label == "Fen Wolf").DisplayNameSource);
        Assert.Equal(DisplayNameSource.Mod, back.Entries.Single(e => e.Label == "Rex").DisplayNameSource);
    }

    [Fact]
    public void A_view_from_a_server_that_labelled_pets_by_definition_id_still_shows_a_name()
    {
        // a server before dev.32's final release: Label is the definition id when the definition has no Name, no source bits
        var old = new PetViewEntry { Id = new PetId(Guid.NewGuid()), Definition = "mod-a:hound", Label = "mod-a:hound" };
        var back = PetViewCodec.Read(PetViewCodec.Write(new PetOwnerView(1, 2, 3, [old])), out _)!.Entries[0];
        Assert.Equal("Hound", back.DisplayName);
        Assert.Equal(DisplayNameSource.Derived, back.DisplayNameSource);
        // the source rides in flags bits 5-6 (bits a reader before them never looked at); without them it reads as Derived
        var named = old with { Label = "Rex", DisplayNameSource = DisplayNameSource.Mod };
        var bytes = PetViewCodec.Write(new PetOwnerView(1, 2, 3, [named]));
        var flagsAt = 30 + 16 + 1 + "mod-a:hound".Length + 1 + "Rex".Length + 4;
        Assert.Equal((int)DisplayNameSource.Mod << 5, bytes[flagsAt] & 0b0110_0000);
        bytes[flagsAt] &= 0b1001_1111;
        var plain = PetViewCodec.Read(bytes, out _)!.Entries[0];
        Assert.Equal(("Rex", DisplayNameSource.Derived), (plain.DisplayName, plain.DisplayNameSource));
        Assert.Equal(named with { DisplayNameSource = DisplayNameSource.Derived }, plain);
    }

    [Fact]
    public void A_snapshot_or_entry_made_by_hand_is_never_unnamed()
    {
        Assert.Equal("Unnamed", new PetSnapshot().DisplayName);
        Assert.Equal("Hound", new PetSnapshot { Definition = "mod-a:hound" }.DisplayName);
        Assert.Equal("Hound", new PetViewEntry { Definition = "mod-a:hound", Label = "  " }.DisplayName);
        Assert.Equal(DisplayNameSource.Derived, new PetSnapshot { Definition = "mod-a:hound", DisplayNameSource = DisplayNameSource.Mod }.DisplayNameSource);
        Assert.Equal("Rex", new PetViewEntry { Definition = "mod-a:hound", Label = "<b>Rex</b>" }.DisplayName);
    }

    [Fact]
    public void Pets_use_the_registered_creature_label_and_source()
    {
        PetCreatures.RegisterBlock("mod-a:shadow-wolf", "mod-a:shadow-wolf", Guid.NewGuid(), "mod-a:shadow-wolf", 20, "Shadow Wolf", DisplayNameSource.Derived);
        Assert.True(Pets.DefineAs(new PetDefinition { Id = "mod-a:shade", Creature = "mod-a:shadow-wolf" }, "mod-a").Ok);
        var p = Grant("mod-a:shade");
        Assert.Equal("Shadow Wolf", p.DisplayName);
        Assert.Equal(DisplayNameSource.Derived, p.DisplayNameSource);
        PetCreatures.RegisterBlock("mod-a:shadow-wolf", "mod-a:shadow-wolf", Guid.NewGuid(), "mod-a:shadow-wolf", 20, "Nightfang");
        Assert.Equal(("Nightfang", DisplayNameSource.Mod), PetCreatures.NameOf("mod-a:shadow-wolf"));
    }
}
