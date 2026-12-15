// SPDX-License-Identifier: MIT
// Villager combat bodies (since 0.2.0-dev.31.33; docs/kiln/services/villager-bodies.md, evidence docs/re/villager-combat.md): which
// of the game's villagers can fight in this start. Staged in Mod.OnBoot like a block, or written in blocks/*.json
// ("villagerCombat"); kiln.content checks it in the boot generation's prepare and gives each named villager's template a combat
// body there (native/services/content/villagercombat.hpp), only while kiln.combat's villager death guard is on. Not compiled
// by Kiln.Blocks: the record is the document kiln.content reads.
namespace Kiln;

/// <summary>Which of the game's villagers can fight in this start: their templates get a combat body before the game starts
/// (the enemy brain of a tuning premade, health, hit colliders beside their own, the player's hit reactions and a health bar),
/// and their animation graph the player's moves of <see cref="Styles"/>. Stage it in <see cref="Mod.OnBoot"/>:
/// <c>BootDefinitions.For(boot).Define("sidekicks", new VillagerCombatBlock { Villagers = ["game:townsfolk_male_villager_01_gunthergaleforth"] })</c>,
/// or write it in a blocks file under <c>"villagerCombat"</c>. Needs <c>"boot": true</c>, <c>"side": "both"</c> and
/// <c>"clients": "mod"</c> in kiln.mod.json (every client needs the same bodies), and the capability <c>villagers.combat.body</c>.
/// A villager with a body is still a civilian: he fights only when a mod orders it (<c>VillagerCombat.Fight</c>). Kiln keeps him
/// alive: a lethal hit leaves him at 1 health and he goes down; he never dies, and he never hits players. Without kiln.combat's
/// villager death guard in this process no villager gets a body (the start keeps the game's villagers). A save made with bodies
/// loads without them as plain villagers, and the other way round.</summary>
/// <example>
/// <code>
/// public override void OnBoot(BootContext boot) =>
///     BootDefinitions.For(boot).Define("sidekicks", new VillagerCombatBlock
///     {
///         Villagers = ["game:townsfolk_male_villager_01_gunthergaleforth", "game:townsfolk_female_villager_01_hannahreed"],
///         Styles = [VillagerFightStyle.SwordAndShield, VillagerFightStyle.Greatsword],
///     });
/// </code>
/// </example>
public sealed record VillagerCombatBlock : IBlock
{
    /// <summary>The brains (tuning premades of <see cref="AIs"/>) a villager can fight with.</summary>
    internal static readonly string[] Brains = ["companion", "vukah", "scavenger", "heavy"];

    /// <summary>The villagers, by creatures registry id: <c>"game:"</c> and the template's name in lower case
    /// (<c>"game:townsfolk_male_villager_01_gunthergaleforth"</c>). At least one. This build takes the 39 villagers on the
    /// player's skeleton (the townsfolk, the crafters' assistants, the fisher, Mei-Yin, Loraine and the Alchemist's 8k copies);
    /// or name an <see cref="NpcBlock"/> based on one of them by <c>mod:originalBlockName</c> (its <see cref="NpcBlock.Was"/>
    /// if renamed). Crafters with their own skeleton and authored models cannot use the player's moves.</summary>
    public IReadOnlyList<string> Villagers { get; init; } = [];

    /// <summary>The move sets his graph gets (kiln.playeranim's villager merge); a fight order picks one of them. Default: sword and
    /// shield. Several blocks naming one villager add up their styles.</summary>
    public IReadOnlyList<VillagerFightStyle> Styles { get; init; } = [VillagerFightStyle.SwordAndShield];

    /// <summary>The tuning premade his enemy brain comes from (<see cref="AIs"/>): <c>"companion"</c> (the default: the game's own
    /// player-ally fighter), <c>"vukah"</c>, <c>"scavenger"</c> or <c>"heavy"</c>. Whatever the premade, he does not roam,
    /// investigate, flee, call for help or taunt. One villager has one brain in a start: two blocks with two brains for him
    /// refuse the later mod.</summary>
    public string Brain { get; init; } = "companion";

    /// <summary>What kiln.content would refuse in the block's shape, as Kiln.Blocks can see it first; null when nothing. Which
    /// villagers this build takes is kiln.content's to say (the boot generation's prepare names the block).</summary>
    internal string? Problem()
    {
        if (Villagers is null || Villagers.Count == 0) return "Villagers names at least one villager (\"game:<template name>\")";
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < Villagers.Count; i++)
        {
            var v = Villagers[i];
            if (string.IsNullOrWhiteSpace(v)) return $"Villagers[{i}] is empty: a villager is \"game:<template name>\"";
            if (!seen.Add(v)) return $"Villagers[{i}]: {v} is named twice";
        }
        return FightProblem(Brain, Styles);
    }

    internal static string? FightProblem(string brain, IReadOnlyList<VillagerFightStyle> styles)
    {
        if (styles is null || styles.Count == 0) return "Styles names at least one fight style";
        var seen = new HashSet<VillagerFightStyle>();
        for (var i = 0; i < styles.Count; i++)
        {
            if (!Enum.IsDefined(styles[i])) return $"Styles[{i}]: {(int)styles[i]} is not a fight style";
            if (!seen.Add(styles[i])) return $"Styles[{i}]: {styles[i]} is named twice";
        }
        if (brain is null || Array.IndexOf(Brains, brain.ToLowerInvariant()) < 0)
            return $"Brain \"{brain}\" is not a brain a villager fights with ({string.Join(", ", Brains)})";
        return null;
    }
}

/// <summary>A combat body for one <see cref="NpcBlock"/> clone. The original and its other clones stay as they were.
/// The villager needs the same death guard as a <see cref="VillagerCombatBlock"/>. Without it the clone stays a civilian.</summary>
public sealed record NpcCombat
{
    /// <inheritdoc cref="VillagerCombatBlock.Styles"/>
    public IReadOnlyList<VillagerFightStyle> Styles { get; init; } = [VillagerFightStyle.SwordAndShield];

    /// <inheritdoc cref="VillagerCombatBlock.Brain"/>
    public string Brain { get; init; } = "companion";
}
