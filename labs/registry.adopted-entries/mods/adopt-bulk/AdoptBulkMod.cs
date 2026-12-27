// SPDX-License-Identifier: MIT
// Lab mod: defines 1,000 clones through kiln.gamedata define (959 buffs, 20 perks, 20 creatures) and 1 StatusBlock.
using System.Text.Json.Nodes;
using Kiln;

namespace AdoptBulk;

public sealed class AdoptBulkMod : Mod
{
    private const string BuffBase = "0x1b940242";
    private const string PerkBase = "Perk_Max_Adder_Health_T7";
    private const string CreatureBase = "Enemy_Vukah_Melee";

    public const int BuffCount = 959;
    public const int PerkCount = 20;
    public const int CreatureCount = 20;

    public override void OnLoad()
    {
        if (!Content.GameDataAvailable)
        {
            Log.Warn("adopt-bulk: GameData unavailable");
            return;
        }

        int ok = 0;
        for (int i = 0; i < BuffCount; i++)
        {
            var guid = Guid.Parse($"b1003339-0001-4000-8000-{i:x12}");
            Content.Buffs.Define(new GameDataClone
            {
                Guid = guid,
                Name = $"adopt-bulk.bulk_buff_{i:D4}",
                DisplayName = $"Bulk Buff {i:D4}",
                Base = BuffBase,
                Fields = new Dictionary<string, JsonNode?>
                {
                    ["defaultLifeTime"] = JsonValue.Create(60),
                    ["hideInUi"] = JsonValue.Create(true),
                    ["isSaved"] = JsonValue.Create(false),
                },
            });
            ok++;
        }

        for (int i = 0; i < PerkCount; i++)
        {
            var guid = Guid.Parse($"b1003339-0002-4000-8000-{i:x12}");
            Content.Perks.Define(new GameDataClone
            {
                Guid = guid,
                Name = $"adopt-bulk.bulk_perk_{i:D2}",
                DisplayName = $"Bulk Perk {i:D2}",
                Base = PerkBase,
            });
            ok++;
        }

        for (int i = 0; i < CreatureCount; i++)
        {
            var guid = Guid.Parse($"b1003339-0003-4000-8000-{i:x12}");
            Content.Templates.Define(new GameDataClone
            {
                Guid = guid,
                Name = $"adopt-bulk.bulk_creature_{i:D2}",
                Base = CreatureBase,
            });
            ok++;
        }

        if (Blocks.Available)
        {
            Blocks.Define("bulk-aura", new StatusBlock
            {
                Name = "Bulk Block Aura",
                Seconds = 45,
                Kind = StatusKind.Buff,
            });
            ok++;
        }

        Log.Info($"adopt-bulk: defined {ok} clones");
    }
}
