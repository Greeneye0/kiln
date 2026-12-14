// SPDX-License-Identifier: MIT
// Kiln's translation of a pet's creature (a Kiln id) to what a body is made from. Mods name a creature only by its Kiln
// id: a game creature of the creatures registry ("game:<template debug name in lower case>", "game:<name>~<8 hex>" for a
// name two templates share, "game:template_<8 hex>" for a template with no name: the registry's id rules,
// docs/kiln/modding/registries/creatures.md) or a creature block of a mod ("<mod>:<block>", registered here by
// Kiln.Blocks). The template behind it is Kiln's part alone; a mod never sees it.
namespace Kiln;

/// <summary>What Kiln knows of a pet's creature: its Kiln id and what a body is made from (internal).</summary>
/// <param name="Id">The Kiln id as the definition names it.</param>
/// <param name="Template">The template a body spawns from.</param>
/// <param name="Variant">A creature block's kiln.creatures variant (a body spawns through it); null for a game creature.</param>
/// <param name="LevelMax">The creature's highest level; 0 when unknown.</param>
/// <param name="DisplayName">Its name for owners when the definition gives none: a name for players, never a debug name as
/// it stands. A creature block follows its handle's display name.</param>
/// <param name="Problem">Why no body may be made of it (null: it may): a villager, a boss.</param>
/// <param name="Kind">What it is: an enemy (fights through the game's enemy AI), wildlife or a farm animal (walks, never
/// fights: no combat AI), as kiln.creatures' catalog says. A creature block is an enemy body.</param>
/// <param name="NameSource">Where <paramref name="DisplayName"/> comes from (a game creature: Kiln's creature catalog, else
/// derived from its template name. A creature block uses its mod's <c>Name</c>, then its game body's catalog name,
/// then its block key in words).</param>
internal sealed record PetCreatureInfo(string Id, Guid Template, string? Variant, int LevelMax, string DisplayName, string? Problem = null,
    CreatureKind Kind = CreatureKind.Enemy, DisplayNameSource NameSource = DisplayNameSource.Derived)
{
    /// <summary>The game's enemy AI fights for it (an attack order, EngineGuard); wildlife and farm animals have none.</summary>
    public bool CanFight => Kind == CreatureKind.Enemy;
}

/// <summary>Resolves creature Kiln ids. Tests replace <see cref="PetCreatures.Source"/>.</summary>
internal interface IPetCreatureSource
{
    /// <summary>False while the game's creatures are not readable here yet (a client's OnLoad, before content is ready):
    /// a definition then waits for its first body to be checked.</summary>
    bool Ready { get; }
    /// <summary>The creature, or null with <paramref name="reason"/>.</summary>
    PetCreatureInfo? Resolve(string id, out string? reason);
}

internal static class PetCreatures
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, PetCreatureInfo> Blocks = new(StringComparer.Ordinal);
    // the names of game creatures already resolved (null: the game has no such creature), so a pet's name is no catalog
    // search per snapshot; cleared with the blocks and when a test swaps the source
    private static readonly Dictionary<string, (string Name, DisplayNameSource Source)?> Names = new(StringComparer.Ordinal);
    private const int MaxNames = 4096;
    private static IPetCreatureSource _source = new GameCreatureSource();

    /// <summary>The source of game creatures (the creature catalog of kiln.creatures); tests set their own.</summary>
    internal static IPetCreatureSource Source
    {
        get => Volatile.Read(ref _source);
        set
        {
            lock (Gate)
            {
                _source = value;
                Names.Clear();
            }
        }
    }

    /// <summary>Kiln.Blocks: a creature block a pet may name, by its Kiln id <c>&lt;mod&gt;:&lt;block&gt;</c>.
    /// <paramref name="displayName"/> is its name for players, from <paramref name="source"/> (the block's own <c>Name</c>:
    /// <see cref="DisplayNameSource.Mod"/>, a game body's name from the catalog, or the block key in words).</summary>
    internal static PetCreatureInfo RegisterBlock(string id, string variant, Guid template, string templateName, int levelMax, string displayName,
        DisplayNameSource source = DisplayNameSource.Mod)
    {
        var block = new PetCreatureInfo(id, template, variant, levelMax, displayName, NameSource: source);
        lock (Gate) Blocks[id] = block;
        return block;
    }

    // A later registration for this id owns its own name, template and level limit.
    internal static void RefreshBlock(PetCreatureInfo registered, CreatureTemplate? template, string name, DisplayNameSource source)
    {
        lock (Gate)
            if (Blocks.TryGetValue(registered.Id, out var current) && ReferenceEquals(current, registered))
                Blocks[registered.Id] = registered with
                {
                    Template = template?.Id ?? registered.Template,
                    LevelMax = template?.LevelMax ?? registered.LevelMax,
                    DisplayName = name,
                    NameSource = source,
                };
    }

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            Blocks.Clear();
            Names.Clear();
        }
        Source = new GameCreatureSource();
    }

    /// <summary>The creature's name for players (<see cref="PetCreatureInfo.DisplayName"/> and its source), or null while it
    /// cannot be resolved here (the game's creatures not readable yet, no such creature or block). A game creature is resolved
    /// once and remembered; any thread.</summary>
    internal static (string Name, DisplayNameSource Source)? NameOf(string id)
    {
        IPetCreatureSource source;
        lock (Gate)
        {
            if (Blocks.TryGetValue(id, out var block)) return DisplayNames.Clean(block.DisplayName) is { } named ? (named, block.NameSource) : null;
            if (Names.TryGetValue(id, out var known)) return known;
            source = _source;
        }
        (string, DisplayNameSource)? name;
        try
        {
            if (!id.StartsWith("game:", StringComparison.Ordinal) || !source.Ready) return null;   // not cached: asked again later
            name = source.Resolve(id, out _) is { } info && DisplayNames.Clean(info.DisplayName) is { } shown ? (shown, info.NameSource) : null;
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException or KilnUnavailableException)
        {
            return null;   // a name never fails a snapshot: the definition id's name meanwhile, asked again later
        }
        lock (Gate)
        {
            if (!ReferenceEquals(source, _source)) return name;    // swapped meanwhile (tests): not remembered
            if (Names.Count >= MaxNames) Names.Clear();
            Names[id] = name;
        }
        return name;
    }

    /// <summary>True when the id names a creature block Kiln.Blocks registered.</summary>
    internal static bool IsBlock(string id)
    {
        lock (Gate) return Blocks.ContainsKey(id);
    }

    /// <summary>The creature, or null with the reason (<c>CreatureUnknown: ...</c>, <c>CreatureAmbiguous: ...</c>).</summary>
    internal static PetCreatureInfo? Resolve(string id, out string? reason)
    {
        lock (Gate)
            if (Blocks.TryGetValue(id, out var block))
            {
                reason = null;
                return block;
            }
        if (!id.StartsWith("game:", StringComparison.Ordinal))
        {
            reason = $"CreatureUnknown: no creature block \"{id}\" is defined (a pet names a game creature as game:<name>, or a creature block of a loaded mod)";
            return null;
        }
        return Source.Resolve(id, out reason);
    }

    /// <summary>Why a game creature of <paramref name="kind"/> cannot be a pet (null: it can): enemies, wildlife and farm
    /// animals walk and can be pets (PETS-2: wildlife and farm pets); villagers and creatures of no known kind cannot, nor
    /// can a boss.</summary>
    internal static string? ProblemOf(string id, CreatureKind kind, bool boss) => kind switch
    {
        CreatureKind.Enemy or CreatureKind.Wildlife or CreatureKind.Animal => boss ? $"CreatureUnsupported: {id} is a boss" : null,
        _ => $"CreatureUnsupported: {id} is {kind.ToString().ToLowerInvariant()}, and pets are enemies, wildlife or farm animals that walk in this Kiln",
    };

    /// <summary>The registry's id rules over a list of (template, name): the template a <c>game:</c> id names.</summary>
    internal static (Guid Template, string? Reason) Match(string id, IEnumerable<(Guid Template, string Name)> templates)
    {
        var name = id["game:".Length..];
        string? hex = null;
        var tilde = name.IndexOf('~');
        if (tilde >= 0)
        {
            hex = name[(tilde + 1)..];
            name = name[..tilde];
        }
        bool unnamed = hex is null && name.StartsWith("template_", StringComparison.Ordinal) && name.Length == "template_".Length + 8;
        if (unnamed) hex = name["template_".Length..];
        var found = new List<Guid>();
        foreach (var (g, n) in templates)
        {
            var ok = unnamed ? string.IsNullOrEmpty(n) : string.Equals(n, name, StringComparison.OrdinalIgnoreCase);
            if (!ok) continue;
            if (hex is not null && !g.ToString("N").StartsWith(hex, StringComparison.OrdinalIgnoreCase)) continue;
            found.Add(g);
        }
        return found.Count switch
        {
            1 => (found[0], null),
            0 => (Guid.Empty, $"CreatureUnknown: {RunningGame.NoNamed("creature", id)}"),  // b-332: the code stays
            _ => (Guid.Empty, $"CreatureAmbiguous: {found.Count} templates are named {name}; name one as game:{name}~<first 8 hex digits of its GUID> (the creatures registry's id)"),
        };
    }

    /// <summary>The game's creature catalog (kiln.creatures).</summary>
    private sealed class GameCreatureSource : IPetCreatureSource
    {
        public bool Ready => Creatures.Available && Creatures.Templates.Count > 0;

        public PetCreatureInfo? Resolve(string id, out string? reason)
        {
            if (!Ready)
            {
                reason = "CreatureUnknown: the game's creatures are not readable here yet";
                return null;
            }
            var all = Creatures.Templates;
            var (g, why) = Match(id, all.Select(t => (t.Id, t.Name)));
            if (why is not null)
            {
                reason = why;
                return null;
            }
            var t = Creatures.Template(g)!;
            reason = null;
            // CreatureTemplate.DisplayName: Kiln's catalog, else made from the template name (never empty since 0.2.0-dev.31.35)
            return new PetCreatureInfo(id, g, null, t.LevelMax, t.DisplayName, ProblemOf(id, t.Kind, t.IsBoss), t.Kind, t.DisplayNameSource);
        }
    }
}
