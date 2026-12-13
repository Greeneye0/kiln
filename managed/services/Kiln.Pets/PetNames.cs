// SPDX-License-Identifier: MIT
// A pet's name for players (PetSnapshot.DisplayName, PetViewEntry.DisplayName; docs/kiln/modding/display-names.md): a pet
// is a mod's thing, so its own name is the one its definition gives (PetDefinition.Name, a PetBlock's Name: Mod); without
// one it is its body's name, the creature's DisplayName (a game creature: Kiln's creature catalog, else made from the
// template name; a creature block: its Name, then its game body's catalog name, then its key in words). Otherwise use a
// name made from the definition id's name part ("my-mod:hound" is "Hound"). Never null, empty or an id as it stands.
namespace Kiln;

internal static class PetNames
{
    /// <summary>The name of a pet of <paramref name="definitionId"/> whose definition here is <paramref name="definition"/>
    /// (null: not defined in this session). Any thread; never waits (the creature is resolved once, then remembered).</summary>
    internal static (string Name, DisplayNameSource Source) Of(PetDefinition? definition, string definitionId)
    {
        if (DisplayNames.Clean(definition?.Name) is { } own) return (own, DisplayNameSource.Mod);
        if (definition is not null && PetCreatures.NameOf(definition.Creature) is { } body) return body;
        return (Derived(definitionId), DisplayNameSource.Derived);
    }

    /// <summary>The name made from a definition id: its name part (after the mod id) as <see cref="DisplayNames.FromDebugName"/>
    /// makes it ("my-mod:hound": "Hound"), else the whole id's, else "Unnamed".</summary>
    internal static string Derived(string? definitionId)
    {
        var colon = definitionId?.IndexOf(':') ?? -1;
        return DisplayNames.Derived(colon >= 0 ? definitionId![(colon + 1)..] : definitionId, definitionId);
    }

    /// <summary>What a snapshot or view entry shows: its <paramref name="label"/> (the name Kiln gave it), else (empty, or the
    /// definition id itself, as a Kiln before 0.2.0-dev.32's final release labelled a pet whose definition has no name) the
    /// name made from <paramref name="definitionId"/>. Never null or empty.</summary>
    internal static string Shown(string? label, string? definitionId) =>
        IsName(label, definitionId) ? DisplayNames.Clean(label)! : Derived(definitionId);

    /// <summary>The source of <see cref="Shown"/>: <paramref name="source"/> for a real label, <see cref="DisplayNameSource.Derived"/>
    /// for one made from the definition id.</summary>
    internal static DisplayNameSource ShownSource(string? label, string? definitionId, DisplayNameSource source) =>
        IsName(label, definitionId) ? source : DisplayNameSource.Derived;

    private static bool IsName(string? label, string? definitionId) =>
        DisplayNames.Clean(label) is { } l && !string.Equals(l, definitionId, StringComparison.Ordinal);
}
