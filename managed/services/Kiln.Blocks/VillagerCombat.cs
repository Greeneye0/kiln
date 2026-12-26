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
    /// (<c>"game:townsfolk_male_villager_01_gunthergaleforth"</c>). At least one. Since 1.0 the eight crafters with their own
    /// skeletons can fight alongside the 39 templates on the player's skeleton. Name a game villager
    /// or name an <see cref="NpcBlock"/> based on one of them by <c>mod:originalBlockName</c> (its <see cref="NpcBlock.Was"/>
    /// if renamed). Authored models are excluded.</summary>
    public IReadOnlyList<string> Villagers { get; init; } = [];

    /// <summary>The move sets his graph gets (kiln.playeranim's villager merge); a fight order picks one of them. Default: sword and
    /// shield. Several blocks naming one villager add up their styles.</summary>
    public IReadOnlyList<VillagerFightStyle> Styles { get; init; } = [VillagerFightStyle.SwordAndShield];

    /// <summary>The tuning premade his enemy brain comes from (<see cref="AIs"/>): <c>"companion"</c> (the default: the game's own
    /// player-ally fighter), <c>"vukah"</c>, <c>"scavenger"</c> or <c>"heavy"</c>. Whatever the premade, he does not roam,
    /// flee, call for help or taunt (and investigates hits from behind without Awareness). One villager has one brain in a start:
    /// two blocks with two brains for him refuse the later mod.</summary>
    public string Brain { get; init; } = "companion";

    // Kept in lockstep with native/services/villager_templates.h kVillagers.
    private static readonly HashSet<string> SupportedTemplates = new(StringComparer.OrdinalIgnoreCase)
    {
        "Base_NPC", "3ab20e24-b9a5-4f64-96bf-f748bf66d6cb",
        "Base_NPC_Crafting_Assistants", "f8be3063-09c9-442e-ae3c-a007cba73d83",
        "Base_NPC_Player_Equipment_Slots", "1f0db5f7-7a4d-4849-8b0c-7949911c1168",
        "Base_NPC_Townfolk", "8f86c68d-363a-4c6f-91c9-91c35056bbeb",
        "Base_NPC_Workshop", "86add079-eaa8-471c-8000-c38e33dacbbd",
        "Base_NPC_Workshop_wth_Inventory", "bb1a4e10-c913-487b-9ebe-47b6fd32a8c0",
        "_DEPRECATED_NPC_Workshop_Alchemist01_Backup", "1eb7fdbc-4f44-41be-833c-7f299befb0c2",
        "_DEPRECATED_NPC_Workshop_Alchemist_8k", "4d7be21b-7817-42d5-b957-8e5b455469aa",
        "NPC_Workshop_Alchemist_8k_Version2", "ddd39ee9-6d9f-4568-a806-4f9696713dfc",
        "NPC_Workshop_Alchemist_8k_Version3", "e857d114-0adb-4c7e-a5bc-e1c1eb1bd358",
        "NPC_Workshop_Alchemist_8k_Version4", "8e83e16f-1e02-4b91-8f8a-02aab715f8bb",
        "NPC_Workshop_Alchemist_8k_Version5", "1e547c26-c1f8-49e6-8dd3-da5338c19dab",
        "NPC_Workshop_Alchemist_Assistant_01", "27e2fb44-4975-4b61-988d-c7b4e16ed325",
        "NPC_Workshop_ancientResearcher_LoraineCrim", "35afe333-75a0-45ec-90d4-5abddb08fdc5",
        "NPC_Workshop_Bard_Assistant_01", "ff6cd2cf-b566-482c-ba14-075d1a918b3d",
        "NPC_Workshop_Blacksmith_Assistant_01", "04d42ed2-beb4-4013-8f10-5d63efae2015",
        "NPC_Workshop_Carpenter_Assistant_01", "31ff0824-2c28-4934-a236-d3aa5c0306b9",
        "NPC_Workshop_ChineseNewYear_Trader", "877ab652-90f8-45da-8865-70e4e0fedc57",
        "NPC_Workshop_cryptKeeper_Assistant_01", "aa51d579-d35f-433e-be91-d4f7133d62c5",
        "NPC_Workshop_Farmer_Assistant_01", "a6bab01b-a848-4645-84fb-6ae22b532eb0",
        "NPC_Workshop_Fisher_Trader", "e7666cd3-e530-4f9d-9586-519e4ab969dc",
        "NPC_Workshop_Hunter_Assistant_01", "e3736dff-0ad2-47fc-903c-66c1775836e8",
        "NPC_Workshop_townsfolk_test_01", "dbf61cb6-68af-4f00-9de8-9be65edbfc8b",
        "test_Townsfolk_Female_01", "e413c5e8-5555-45fe-a776-3075d7081cbd",
        "test_Townsfolk_Female_02", "cffcaf28-142b-47bb-b385-647fece4f984",
        "test_Townsfolk_Female_03", "2a1de535-c633-439c-abbb-78b31f4ca6c1",
        "test_Townsfolk_Male_01", "8bd1dac4-91a5-4287-93c1-7481a4211fce",
        "test_Townsfolk_Male_02", "5a6266dc-0339-445a-8f96-53b446a96533",
        "test_Townsfolk_Male_03", "2a8818f4-2a65-41de-9538-808a426110db",
        "Townsfolk_Female_villager_01_HannahReed", "ac5e08e0-0bdb-4300-b7db-dad887c7f4c5",
        "Townsfolk_Female_villager_02_MarianneReed", "cbd5d62a-6d98-4dd2-9191-9cf40d0439b7",
        "Townsfolk_Female_villager_03_GabrielleFairburn", "6051343d-b1c5-4808-b7f2-d289b372b253",
        "Townsfolk_Female_villager_04_KaoriConway", "c07a9bae-55cb-40f7-9122-110af9ad5830",
        "Townsfolk_Male_villager_01_GuntherGaleforth", "f3cc3b73-23b6-46a9-85bc-cabdfe509174",
        "Townsfolk_Male_villager_02_RamoneJones", "fe2ce3af-e771-4179-9450-f2dee8d21209",
        "Townsfolk_Male_villager_03_OscarGodwin", "fd891f44-670d-468d-b900-e89183bd707e",
        "Townsfolk_Male_villager_04_AntonGodwin", "fd4f51df-9a4a-4822-b762-c0344f03926f",
        "Townsfolk_Male_villager_05_RobertGibson", "13472018-9ec8-479c-a4b2-317c1c56c4c2",
        "Townsfolk_Male_villager_06_HugoVanderhall", "bfac95dd-ed74-4dc0-a252-c1c837f53fbb",
        "NPC_Workshop_Alchemist01", "7456862b-53fe-4b94-8a75-d3079afc9323",
        "NPC_Workshop_Barber01", "f63dc05f-88ed-4f5a-9640-1d19d980bb37",
        "NPC_Workshop_Bard01", "23a61977-ae52-443d-ab6f-23826a2cda5a",
        "NPC_Workshop_Blacksmith01", "c313f0a8-ed2e-444e-8384-a540f6bbd98e",
        "NPC_Workshop_Blacksmith_8k_Version2", "09782bbc-9f4c-4df0-b7b4-d3381ad53e44",
        "NPC_Workshop_Blacksmith_8k_Version3", "cc15eebc-372f-4c02-8179-2b79f425b83f",
        "NPC_Workshop_Blacksmith_8k_Version4", "03707fe1-845f-4a91-90d5-16e5016fc2a9",
        "NPC_Workshop_Blacksmith_8k_Version5", "f6785012-13e7-4915-ab4b-a95a636fe9a8",
        "NPC_Workshop_Carpenter01", "8045836c-0647-4a0a-9a00-7d299b4599f8",
        "NPC_Workshop_Carpenter_8k_Version2", "4e0c8632-d21c-4a11-a4d2-e84c7f31528d",
        "NPC_Workshop_Carpenter_8k_Version3", "739ce872-4542-4ef6-8972-cfcd2bcc39f8",
        "NPC_Workshop_Carpenter_8k_Version4", "944fc463-c3ef-4631-b49c-2703aa7671c3",
        "NPC_Workshop_Carpenter_8k_Version5", "7c3ce31a-41dc-47fa-97a4-16426cae45d3",
        "NPC_Workshop_Farmer01", "1b533365-f465-42e0-a51f-7d66e9cf3659",
        "NPC_Workshop_Hunter01", "a6db3870-a426-494e-a203-64789389e7d7",
        "NPC_Workshop_cryptKeeper01", "b61da3e5-b8f2-4933-84f8-48e7ecfcba39",
        "_DEPRECATED_NPC_Workshop_Alchemist_knowledgeTest", "65b59a27-1c1f-42f1-998b-b27c79ac281d",
        "_DEPRECATED_NPC_Workshop_Blacksmith_8k", "b991d804-31c0-4ca8-afc8-e155265ed596",
        "_DEPRECATED_NPC_Workshop_Carpenter_8k", "5c23593b-6d51-4b53-9d5b-40dc8fa33e64",
    };

    /// <summary>True when <paramref name="template"/> is one of the 58 game villager templates (by template name or GUID).</summary>
    internal static bool SupportsTemplate(string? template) => !string.IsNullOrWhiteSpace(template) && SupportedTemplates.Contains(template);

    /// <summary>What kiln.content would refuse in the block's shape, as Kiln.Blocks can see it first; null when nothing. Which
    /// villagers this build takes is kiln.content's to say (the boot generation's prepare names the block).</summary>
    internal string? Problem()
    {
        if (Villagers is null || Villagers.Count == 0) return "Villagers names at least one villager (\"game:<template name>\")";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < Villagers.Count; i++)
        {
            var v = Villagers[i];
            if (string.IsNullOrWhiteSpace(v)) return $"Villagers[{i}] is empty: a villager is \"game:<template name>\"";
            var key = v.StartsWith("game:", StringComparison.OrdinalIgnoreCase) ? v.ToLowerInvariant() : v;
            if (!seen.Add(key)) return $"Villagers[{i}]: {v} is named twice";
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
