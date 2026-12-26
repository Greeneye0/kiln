// SPDX-License-Identifier: MIT
// Token_SkillPoint (4071457557 / 0xf2ad8315, ItemCategory.Currency) has no gameplay effect in any inventory:
// on players the game routes it to an unsaved 8-slot Currency page that no UI reads, and SkillPointsTotal never
// inspects inventories. Give unspent skill points via Progression.GiveSkillPoints instead for players.
namespace Kiln;

internal static class SkillPointItems
{
    internal const uint ItemId = 4071457557u;
    internal const int MaxProgressionRequest = 1000;
    internal const string NoMoreSkillPoints = "The game has no more skill points to give. A higher level brings more.";

    internal static bool IsSkillPoint(ItemId item) => item.Value == ItemId;

    internal static Task<ItemsResult> Give(ModContext? mod, EntityId target, int count, GiveOptions options)
    {
        var item = new ItemId(ItemId);
        if (count is < 1 or > 100000)
            return Task.FromResult(ItemsResult.Fail(ItemsStatus.Invalid, target, item, 0, "count must be 1-100000"));
        if (target.IsNone)
            return Task.FromResult(ItemsResult.Fail(ItemsStatus.Invalid, default, item, count, "no entity"));

        InventoryContents? inv = null;
        try { inv = Items.Read(target); } catch (Exception) { }
        if (inv is { Initialized: true, IsPlayer: false })
            return Task.FromResult(ItemsResult.Fail(ItemsStatus.Refused, target, item, count,
                "Skill points can only be given to a player."));

        if (!Progression.Available)
            return Task.FromResult(ItemsResult.Fail(ItemsStatus.Unavailable, target, item, count,
                "Skill points cannot be given on this server build (kiln.progression is unavailable)."));

        if (Progression.Status is { SkillKnowledge: false } or { Program: false })
            return Task.FromResult(ItemsResult.Fail(ItemsStatus.Unavailable, target, item, count,
                "Skill points cannot be given on this server build (kiln.progression skill-point knowledge is unavailable)."));

        var snap = Progression.Get(target);
        if (snap is null)
            return Task.FromResult(ItemsResult.Fail(ItemsStatus.NoInventory, target, item, count,
                "That player is not in the game."));
        if (!snap.HasKnowledge)
            return Task.FromResult(ItemsResult.Fail(ItemsStatus.Unavailable, target, item, count,
                "This player's skill-point knowledge is not loaded yet."));

        var givable = Math.Max(0, snap.GivableSkillPoints);
        var dry = options.HasFlag(GiveOptions.DryRun);
        var all = options.HasFlag(GiveOptions.AllOrNothing);
        if (givable == 0)
            return Task.FromResult(new ItemsResult(ItemsStatus.NoRoom, target, item, count, 0, [], NoMoreSkillPoints, 0, 0, dry));
        if (all && givable < count)
            return Task.FromResult(new ItemsResult(ItemsStatus.NoRoom, target, item, count, 0, [],
                $"Only {givable} more skill point(s) can be given; {count} requested. A higher level brings more.", 0, 0, dry));

        var ask = Math.Min(count, MaxProgressionRequest);
        if (dry)
        {
            var would = Math.Min(ask, givable);
            if (would >= count)
                return Task.FromResult(new ItemsResult(ItemsStatus.Done, target, item, count, count, [], "", 0, 0, true));
            return Task.FromResult(new ItemsResult(ItemsStatus.Partial, target, item, count, would, [],
                Shortfall(givable - would, ask < count && would == ask, null), 0, 0, true));
        }

        return GiveAsync(target, item, count, ask, mod);
    }

    private static async Task<ItemsResult> GiveAsync(EntityId target, ItemId item, int count, int ask, ModContext? mod)
    {
        var pr = await Progression.GiveSkillPoints(target, ask);
        var result = ToItemsResult(target, item, count, ask, pr);
        ItemsEvents.Completed(false, result, mod);
        return result;
    }

    internal static ItemsResult ToItemsResult(EntityId target, ItemId item, int count, int ask, ProgressionResult pr)
    {
        if (pr.Applied >= count)
            return new ItemsResult(ItemsStatus.Done, target, item, count, pr.Applied, [], pr.Reason, 0, pr.Steps, false);

        if (pr.Applied > 0)
        {
            int? remaining = pr.After is { HasKnowledge: true } after ? Math.Max(0, after.GivableSkillPoints)
                : pr.Before is { HasKnowledge: true } before ? Math.Max(0, before.GivableSkillPoints - pr.Applied)
                : null;
            var why = pr.Reason.Contains("did not accept", StringComparison.OrdinalIgnoreCase)
                ? pr.Reason
                : Shortfall(remaining, ask < count && pr.Applied == ask, pr.Reason);
            return new ItemsResult(ItemsStatus.Partial, target, item, count, pr.Applied, [], why, 0, pr.Steps, false);
        }

        if (pr.Status == "not_found")
            return new ItemsResult(ItemsStatus.NoInventory, target, item, count, 0, [],
                pr.Reason.Length > 0 ? pr.Reason : "That player is not in the game.", 0, pr.Steps, false);

        if (pr.Status == "busy")
            return new ItemsResult(ItemsStatus.Unavailable, target, item, count, 0, [],
                pr.Reason.Length > 0 ? pr.Reason : "Too many progression changes are waiting; try again in a moment.", 0, pr.Steps, false);

        if (pr.Reason.Contains("no unowned skill-point reward fits", StringComparison.OrdinalIgnoreCase))
        {
            int? remaining = (pr.After ?? pr.Before) is { HasKnowledge: true } s ? Math.Max(0, s.GivableSkillPoints) : null;
            if (remaining is > 0)
                return new ItemsResult(ItemsStatus.Refused, target, item, count, 0, [],
                    $"Only larger skill-point rewards remain ({remaining.Value} left); try taking more at once.", 0, pr.Steps, false);
            return new ItemsResult(ItemsStatus.NoRoom, target, item, count, 0, [], NoMoreSkillPoints, 0, pr.Steps, false);
        }

        if (pr.Status == "unavailable")
            return new ItemsResult(ItemsStatus.Unavailable, target, item, count, 0, [],
                pr.Reason.Length > 0 ? pr.Reason : "Skill points cannot be given on this server build.", 0, pr.Steps, false);

        return new ItemsResult(ItemsStatus.Refused, target, item, count, 0, [],
            pr.Reason.Length > 0 ? pr.Reason : "Could not give skill points.", 0, pr.Steps, false);
    }

    private static string Shortfall(int? remaining, bool hitMaxRequest, string? fallback)
    {
        if (remaining == 0) return NoMoreSkillPoints;
        if (hitMaxRequest) return $"At most {MaxProgressionRequest} skill points can be given at once.";
        if (remaining is > 0) return $"Only larger skill-point rewards remain ({remaining.Value} left); try taking more at once.";
        return !string.IsNullOrEmpty(fallback) ? fallback : NoMoreSkillPoints;
    }
}
