// SPDX-License-Identifier: MIT
// Lab probe for players.slot-reuse:
//   /slotlab setup        (Bot A): pins creatureState.invulnerable via Kiln.Gate with GateKey.Of(EntityId),
//                         applies Rules.Apply(bot, PlayerRules.Creative), casts a 10-minute cooldown ability,
//                         sets a Ui.ShieldBars shield source, makes one journaled Build edit, and deals 10 damage.
//                         Intentionally keeps GateHold and RuleSet references undisposed across Bot A's logout.
//   /slotlab check-b      (Bot B in A's freed slot): reads invulnerability/rules, cooldown, shield and Build
//                         history/undo, then deals 10 damage and reports what B observes.
//   /slotlab check-a-back (Bot A in a new slot): checks cooldown, cast refusal and Build history/undo on A.
// Lines: "slot-reuse-lab: SETUP|CHECK_B|CHECK_A_BACK {json}", then "slot-reuse-lab: DONE" (or "FAILED ...").
using System.Globalization;
using System.Text.Json.Nodes;
using Kiln;

namespace SlotReuseLab;

public sealed class SlotReuseLabMod : Mod
{
    private const string AbilityId = "slot-reuse-lab:long-cd";
    private const int ShieldAmount = 40;
    private const int DamageAmount = 10;

    private AbilityHandle? _ability;
    private CellBox _box;
    private Voxel _before, _placed;
    private EntityId _ben;
    // Intentionally held undisposed across Bot A's logout so Kiln's own leave cleanup is exercised.
    private readonly List<GateHold> _gateHolds = [];
    private readonly List<RuleSet> _ruleSets = [];

    public override void OnLoad()
    {
        _ability = Abilities.Register(new AbilityDefinition
        {
            Id = AbilityId,
            DisplayName = "Slot Reuse Cooldown",
            Cooldown = TimeSpan.FromMinutes(10),
            CastTime = TimeSpan.FromMinutes(5),
            OnCast = static _ => Task.CompletedTask,
        });
        Commands.Register("slotlab", OnCommand, CommandPermission.Everyone,
            "setup|check-b|check-a-back",
            "lab: verify per-player state across slot reuse");
    }

    public override void OnUnload()
    {
        foreach (var h in _gateHolds) h.Dispose();
        _gateHolds.Clear();
        foreach (var r in _ruleSets) r.Dispose();
        _ruleSets.Clear();
        _ability?.Dispose();
        _ability = null;
    }

    private void OnCommand(CommandContext ctx)
    {
        if (!ctx.Source.IsPlayer || ctx.Count == 0)
        {
            ctx.Reply("for a player");
            return;
        }
        var verb = ctx.Args[0];
        var player = ctx.Source.Player;
        ctx.Reply("started");
        _ = RunAsync(verb, player);
    }

    private async Task RunAsync(string verb, EntityId bot)
    {
        try
        {
            switch (verb)
            {
                case "setup":
                    await DoSetup(bot);
                    break;
                case "check-b":
                    await DoCheckB(bot);
                    break;
                case "check-a-back":
                    await DoCheckABack(bot);
                    break;
                default:
                    Log.Info($"slot-reuse-lab: FAILED unknown verb '{verb}'");
                    return;
            }
            Log.Info("slot-reuse-lab: DONE");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Info($"slot-reuse-lab: FAILED {verb}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task Steps(int n)
    {
        for (int i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    private static JsonObject IdentityJson(EntityId bot)
    {
        var p = Players.Find(bot);
        return new JsonObject
        {
            ["entity"] = bot.Value,
            ["slot"] = p?.Slot ?? -1,
            ["name"] = p?.Name ?? "",
            ["account"] = (p?.AccountId ?? 0UL).ToString(CultureInfo.InvariantCulture),
            ["handle"] = p?.Handle ?? 0u,
        };
    }

    private async Task DoSetup(EntityId bot)
    {
        // 1. Pin creatureState.invulnerable via Kiln.Gate using bare GateKey.Of(EntityId).
        var hold = Gate.Hold(CreatureState.Invulnerable, GateKey.Of(bot), GateHoldKind.Pin, true);
        _gateHolds.Add(hold);
        var holdRes = await hold.Ticket.Result;
        await Context.Scheduler.NextTick();

        // 2. Apply PlayerRules.Creative to this player.
        var ruleSet = Rules.Apply(bot, PlayerRules.Creative, label: "slot-reuse-creative");
        _ruleSets.Add(ruleSet);
        await Steps(3);

        // 3. Cast a long-cooldown ability.
        var cast = Abilities.Cast(bot, AbilityId);
        var cdLeftMs = (long)Abilities.CooldownLeft(bot, AbilityId).TotalMilliseconds;

        // 4. Set a shield source on this player.
        Ui.ShieldBars.Set(bot, ShieldAmount, new Color(255, 200, 90));
        var shield = Ui.ShieldBars.Get(bot);

        // 5. Make one 1x1x1 block edit through Build with undo history attributed to this player.
        var pos = World.Position(bot) ?? throw new InvalidOperationException("player has no position");
        var cell = Build.CellOf(pos);
        var box = new CellBox(cell.X + 2, cell.Y + 2, cell.Z, 1, 1, 1);
        var before = await Build.ReadAsync(box);
        await Context.Scheduler.NextTick();
        var want = (before[0].Raw & 0xff) == 2 ? Voxel.Of(3) : Voxel.Of(2);
        var opts = new BuildOptions
        {
            Actor = bot,
            Journal = true,
            Flags = BuildFlags.InBases,
            Label = "slot-reuse-edit",
        };
        var buildRes = await Build.WriteAsync(box, [want], opts);
        await Context.Scheduler.NextTick();
        var journalOwner = Build.JournalOwner(opts);
        var historyCount = Build.History(journalOwner).Count;
        _box = box;
        _before = before[0];
        _placed = want;
        var undone = await Build.Undo(journalOwner);
        await Steps(2);
        var restored = await Build.ReadAsync(box);
        await Steps(1);

        // 6. Deal 10 damage and read back health and invulnerability state.
        var hpBefore = Combat.GetHealth(bot)?.Current ?? -1;
        var hit = await Combat.Damage(bot, DamageAmount);
        await Steps(3);
        var hpAfter = Combat.GetHealth(bot)?.Current ?? -1;
        var gateInvuln = Gate.Read(CreatureState.Invulnerable, GateKey.Of(bot));
        var rulesEff = Rules.Of(bot);
        var combatInvuln = Combat.IsInvulnerable(bot);

        var data = IdentityJson(bot);
        data["gate_hold_ok"] = hold.Ok;
        data["gate_applied"] = holdRes.Ok;
        data["gate_outcome"] = holdRes.Outcome.ToString();
        data["gate_invuln"] = gateInvuln;
        data["rules_invuln"] = rulesEff.Invulnerable;
        data["rules_min_health"] = rulesEff.MinHealth;
        data["combat_invuln"] = combatInvuln;
        data["cast_ok"] = cast.Ok;
        data["cd_left_ms"] = cdLeftMs;
        data["shield"] = shield;
        data["build_changed"] = buildRes.CellsChanged;
        data["journal_owner"] = journalOwner;
        data["history_count"] = historyCount;
        data["undone"] = undone?.Complete == true && restored[0].Raw == _before.Raw;
        data["redo_count"] = Build.RedoHistory(journalOwner).Count;
        data["hp_before"] = hpBefore;
        data["hp_after"] = hpAfter;
        data["hit_state"] = hit.State.ToString();
        data["damage_applied"] = hit.Applied;
        Log.Info($"slot-reuse-lab: SETUP {data.ToJsonString()}");
    }

    private async Task DoCheckB(EntityId bot)
    {
        _ben = bot;
        var gateInvuln = Gate.Read(CreatureState.Invulnerable, GateKey.Of(bot));
        var combatInvuln = Combat.IsInvulnerable(bot);
        var rulesEff = Rules.Of(bot);
        var cdLeftMs = (long)Abilities.CooldownLeft(bot, AbilityId).TotalMilliseconds;
        var cast = Abilities.Cast(bot, AbilityId);
        var shield = Ui.ShieldBars.Get(bot);

        var opts = new BuildOptions { Actor = bot };
        var journalOwner = Build.JournalOwner(opts);
        var historyCount = Build.History(journalOwner).Count;
        var slotHistoryCount = Build.History($"player:{bot.Value}").Count;
        var redoRes = await Build.Redo(journalOwner);
        await Steps(1);
        var cells = await Build.ReadAsync(_box);
        await Steps(1);
        var undoRes = await Build.Undo(journalOwner);
        await Context.Scheduler.NextTick();

        var hpBefore = Combat.GetHealth(bot)?.Current ?? -1;
        var hit = await Combat.Damage(bot, DamageAmount);
        await Steps(5);
        var hpAfter = Combat.GetHealth(bot)?.Current ?? -1;

        var data = IdentityJson(bot);
        data["gate_invuln"] = gateInvuln;
        data["combat_invuln"] = combatInvuln;
        data["rules_invuln"] = rulesEff.Invulnerable;
        data["rules_min_health"] = rulesEff.MinHealth;
        data["cd_left_ms"] = cdLeftMs;
        data["cast_ok"] = cast.Ok;
        data["shield"] = shield;
        data["journal_owner"] = journalOwner;
        data["history_count"] = historyCount;
        data["slot_history_count"] = slotHistoryCount;
        data["redo_empty"] = redoRes is null && cells[0].Raw == _before.Raw;
        data["undo_null"] = undoRes is null;
        data["hp_before"] = hpBefore;
        data["hp_after"] = hpAfter;
        data["hit_before"] = hit.HealthBefore;
        data["hit_after"] = hit.HealthAfter;
        data["hit_lost"] = hit.HealthBefore - hit.HealthAfter;
        data["hit_state"] = hit.State.ToString();
        data["damage_applied"] = hit.Applied;
        Log.Info($"slot-reuse-lab: CHECK_B {data.ToJsonString()}");
    }

    private async Task DoCheckABack(EntityId bot)
    {
        var cdLeftMs = (long)Abilities.CooldownLeft(bot, AbilityId).TotalMilliseconds;
        var cast = Abilities.Cast(bot, AbilityId);

        var opts = new BuildOptions { Actor = bot };
        var journalOwner = Build.JournalOwner(opts);
        var redoCount = Build.RedoHistory(journalOwner).Count;
        var redo = await Build.Redo(journalOwner);
        await Steps(1);
        var cells = await Build.ReadAsync(_box);
        await Steps(1);
        var historyCount = Build.History(journalOwner).Count;
        var undoRes = await Build.Undo(journalOwner);
        await Context.Scheduler.NextTick();
        var historyAfterUndo = Build.History(journalOwner).Count;

        var data = IdentityJson(bot);
        data["cd_left_ms"] = cdLeftMs;
        data["cast_ok"] = cast.Ok;
        data["cast_blocked"] = !cast.Ok;
        data["cast_reason"] = cast.Reason ?? "";
        data["redo_count"] = redoCount;
        data["redone"] = redo?.Complete == true && cells[0].Raw == _placed.Raw;
        data["ben_shield"] = Ui.ShieldBars.Get(_ben);
        data["journal_owner"] = journalOwner;
        data["history_count"] = historyCount;
        data["undo_ok"] = undoRes is not null;
        data["undo_complete"] = undoRes?.Complete ?? false;
        data["undo_cells_restored"] = undoRes?.CellsRestored ?? 0;
        data["history_after_undo"] = historyAfterUndo;
        data["gate_invuln"] = Gate.Read(CreatureState.Invulnerable, GateKey.Of(bot));
        data["rules_invuln"] = Rules.Of(bot).Invulnerable;
        data["shield"] = Ui.ShieldBars.Get(bot);
        Log.Info($"slot-reuse-lab: CHECK_A_BACK {data.ToJsonString()}");
    }
}
