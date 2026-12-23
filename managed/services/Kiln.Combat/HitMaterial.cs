// SPDX-License-Identifier: MIT
// The two numbers a hit's sound and sparks go by (since 0.2.0-dev.33.28): the game's keen::MaterialFeedbackId of what hit and of
// what was hit, in the hit's record. The game picks what is played by the pair, on every player's game
// (docs/kiln/services/combat.md "Materials"). Words and names: Data/hit-materials.tsv, made from the game's data by
// tools/kfc (kfc.py hit-materials).
using System.Globalization;

namespace Kiln;

/// <summary>What a hit struck, or what struck it, as the game knows it: the game picks a hit's sound and sparks by the two. A
/// player's is the chest armour they are SEEN in; a creature's comes from its kind. Since 0.2.0-dev.33.28.</summary>
/// <param name="Id">The game's number (<c>keen::MaterialFeedbackId</c>).</param>
public readonly record struct HitMaterial(uint Id)
{
    /// <summary>The game's own word ("armor_plate", "armor_flesh", "player_armor_chainmail", "weapon_blade", "terrain_stone");
    /// "" for a number Kiln's table does not have (a later game's).</summary>
    public string Word => Table.ById.TryGetValue(Id, out var row) ? row.Word : "";

    /// <summary>A name to show: "Plate armour", "Flesh", "Chain mail"; "Material 0x..." for a number without a word.</summary>
    public string DisplayName => Table.ById.TryGetValue(Id, out var row) ? row.Name : $"Material 0x{Id:x8}";

    /// <summary>True for plate and chain mail and the armoured foggers, what the game calls armoured; false for everything else
    /// Kiln knows (leather is not: a player with no chest armour is leather too); null for a number without a word.</summary>
    public bool? IsArmour => Table.ById.TryGetValue(Id, out var row) ? row.Armour : null;

    /// <summary>The plate of the game's armoured creatures ("armor_plate"): a blade on it rings and sparks.</summary>
    public static HitMaterial PlateArmour => new(0x8c53e584);

    /// <summary>A player's chain mail ("player_armor_chainmail").</summary>
    public static HitMaterial ChainMail => new(0xc47e0dcd);

    /// <summary>The leather of the game's creatures ("armor_leather").</summary>
    public static HitMaterial Leather => new(0x292c445f);

    /// <summary>Flesh, what most animals are ("armor_flesh").</summary>
    public static HitMaterial Flesh => new(0x66bd5f4d);

    /// <summary>Every material Kiln has a word for, sorted by word.</summary>
    public static IReadOnlyList<HitMaterial> All => Table.All;

    /// <summary>The material with this word (any case). Several materials share a word (the terrain's): the one of the lowest
    /// number.</summary>
    public static bool TryFind(string word, out HitMaterial material)
    {
        ArgumentNullException.ThrowIfNull(word);
        return Table.ByWord.TryGetValue(word, out material);
    }

    /// <summary><see cref="TryFind"/>, throwing <see cref="ArgumentException"/> for a word the game has not.</summary>
    public static HitMaterial Of(string word) => TryFind(word, out var material) ? material
        : throw new ArgumentException($"the game has no hit material \"{word}\" (HitMaterial.All lists them)", nameof(word));

    /// <summary>The material of a number; null for 0, which is none.</summary>
    public static HitMaterial? FromId(uint id) => id == 0 ? null : new HitMaterial(id);

    /// <inheritdoc cref="DisplayName"/>
    public override string ToString() => DisplayName;

    private static class Table
    {
        internal static readonly Dictionary<uint, (string Word, string Name, bool Armour)> ById = [];
        internal static readonly Dictionary<string, HitMaterial> ByWord = new(StringComparer.OrdinalIgnoreCase);
        internal static readonly IReadOnlyList<HitMaterial> All = Load();

        private static IReadOnlyList<HitMaterial> Load()
        {
            using var s = typeof(HitMaterial).Assembly.GetManifestResourceStream("Kiln.Combat.hit-materials.tsv")
                ?? throw new InvalidOperationException("Kiln.Combat.hit-materials.tsv is missing from the assembly");
            using var text = new StreamReader(s);
            var all = new List<HitMaterial>();
            while (text.ReadLine() is { } line)
            {
                if (line.Length == 0 || line[0] == '#') continue;
                var cell = line.Split('\t');
                var id = uint.Parse(cell[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                ById[id] = (cell[1], cell[2], cell[3] == "1");
                // the file is sorted by word, then number: the first of a word is the one of the lowest number
                ByWord.TryAdd(cell[1], new HitMaterial(id));
                all.Add(new HitMaterial(id));
            }
            return all.AsReadOnly();
        }
    }
}
