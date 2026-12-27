// SPDX-License-Identifier: MIT
// Lab probe for players.saved-clones:
//  1. Explicit Debuff clone (clone of 0xc3c07632, isSaved=true, despawnOnDeath=false, 600s) and
//     explicit Buff clone (clone of 0x3cac43b2, isSaved=true, despawnOnDeath=false, 600s) save and
//     return across leave + kept-character rejoin with their remaining time.
//  2. Inherited-true Buff clone (clone of saved 0x3cac43b2 without setting isSaved), explicit-false
//     Buff clone, and unsaved Debuff clone stay unsaved.
//  3. With 20 unsaved Buff filler clones saturating the 16-row physical window and putting the
//     128-slot Buff bank to use, 6 of the game's own saved Buff effects save, survive leave +
//     kept-character rejoin, and return with matching IDs and remaining times.
using System.Text.Json.Nodes;
using Kiln;

namespace SavedClonesLab;

public sealed class SavedClonesLabMod : Mod
{
    private const string BaseDebuff = "0xc3c07632";      // Blood Magic Cooldown: Debuff slot
    private const string BaseSavedBuff = "0x3cac43b2";   // Flask of the Fell: Buff slot, stock isSaved=true
    private const string BaseFillerBuff = "0x1b940242";  // Paw's Touch: Buff slot

    private static readonly uint[] StockSavedBuffs =
    [
        0xde2de3b3,
        0xfa042af9,
        0x3cac43b2,
        0xff24634f,
        0xf7393647,
        0xc26f2842,
    ];

    private const int FillerCount = 20;

    private static readonly Guid DebuffExplicitGuid = new("c10e3339-0000-4000-8000-000000000001");
    private static readonly Guid BuffExplicitGuid = new("c10e3339-0000-4000-8000-000000000002");
    private static readonly Guid BuffInheritedGuid = new("c10e3339-0000-4000-8000-000000000003");
    private static readonly Guid BuffExplicitFalseGuid = new("c10e3339-0000-4000-8000-000000000004");
    private static readonly Guid DebuffUnsavedGuid = new("c10e3339-0000-4000-8000-000000000005");

    private sealed record CloneSpec(Guid Guid, uint Id, string Name, bool ExpectedSaved);

    private readonly List<CloneSpec> _all = new(5 + FillerCount);
    private readonly List<CloneSpec> _fillers = new(FillerCount);
    private uint _debuffExpId, _buffExpId, _buffInhId, _buffFalseId, _debuffUnsavedId;
    private int _definedOk;

    public override void OnLoad()
    {
        DefineClones();
        Content.OnReady(_ => OnContentReady());
        Commands.Register("scl", OnCommand,
            usage: "<caps|setup-clones|inspect-clones|setup-bank|inspect-bank>",
            description: "Saved buff clones lab probe commands");
    }

    private void DefineClones()
    {
        if (!Content.GameDataAvailable)
        {
            Log.Warn("saved-clones-lab: Content.GameDataAvailable is false at OnLoad");
            return;
        }

        uint DefineOne(Guid guid, string name, string disp, string baseId, Dictionary<string, JsonNode?> fields, bool expectSaved, bool filler = false)
        {
            var id = Abilities.IdOf(guid);
            try
            {
                Content.Buffs.Define(new GameDataClone
                {
                    Guid = guid,
                    Name = name,
                    DisplayName = disp,
                    Base = baseId,
                    Fields = fields,
                });
                _definedOk++;
            }
            catch (Exception ex)
            {
                Log.Warn($"saved-clones-lab: define {name} failed: {ex.Message}");
            }
            var spec = new CloneSpec(guid, id, name, expectSaved);
            _all.Add(spec);
            if (filler) _fillers.Add(spec);
            return id;
        }

        _debuffExpId = DefineOne(DebuffExplicitGuid, "SCL_DebuffExplicit", "Lab Saved Debuff", BaseDebuff,
            new Dictionary<string, JsonNode?>
            {
                ["defaultLifeTime"] = JsonValue.Create(600),
                ["isSaved"] = JsonValue.Create(true),
                ["despawnOnDeath"] = JsonValue.Create(false),
                ["hideInUi"] = JsonValue.Create(false),
            }, expectSaved: true);

        _buffExpId = DefineOne(BuffExplicitGuid, "SCL_BuffExplicit", "Lab Saved Buff", BaseSavedBuff,
            new Dictionary<string, JsonNode?>
            {
                ["defaultLifeTime"] = JsonValue.Create(600),
                ["isSaved"] = JsonValue.Create(true),
                ["despawnOnDeath"] = JsonValue.Create(false),
                ["hideInUi"] = JsonValue.Create(false),
            }, expectSaved: true);

        // Clone of stock saved Buff WITHOUT setting isSaved: inherits isSaved=true, must stay unsaved.
        _buffInhId = DefineOne(BuffInheritedGuid, "SCL_BuffInherited", "Lab Inherited Buff", BaseSavedBuff,
            new Dictionary<string, JsonNode?>
            {
                ["defaultLifeTime"] = JsonValue.Create(600),
                ["despawnOnDeath"] = JsonValue.Create(false),
            }, expectSaved: false);

        // Clone of stock saved Buff explicitly overriding isSaved=false.
        _buffFalseId = DefineOne(BuffExplicitFalseGuid, "SCL_BuffExplicitFalse", "Lab Explicit False Buff", BaseSavedBuff,
            new Dictionary<string, JsonNode?>
            {
                ["defaultLifeTime"] = JsonValue.Create(600),
                ["isSaved"] = JsonValue.Create(false),
            }, expectSaved: false);

        // Clone of Debuff without setting isSaved.
        _debuffUnsavedId = DefineOne(DebuffUnsavedGuid, "SCL_DebuffUnsaved", "Lab Unsaved Debuff", BaseDebuff,
            new Dictionary<string, JsonNode?>
            {
                ["defaultLifeTime"] = JsonValue.Create(600),
            }, expectSaved: false);

        for (int i = 0; i < FillerCount; i++)
        {
            var g = Guid.Parse($"c10e3339-0000-4000-8000-{0x100 + i:x12}");
            DefineOne(g, $"SCL_Fill_{i:D2}", $"Lab Fill {i:D2}", BaseFillerBuff,
                new Dictionary<string, JsonNode?>
                {
                    ["defaultLifeTime"] = JsonValue.Create(600),
                    ["hideInUi"] = JsonValue.Create(true),
                    ["isSaved"] = JsonValue.Create(false),
                    ["hideDurationInUi"] = JsonValue.Create(true),
                    ["despawnOnDeath"] = JsonValue.Create(true),
                }, expectSaved: false, filler: true);
        }
    }

    private void OnContentReady()
    {
        try
        {
            var ours = new HashSet<Guid>(_all.Select(c => c.Guid));
            var entries = Content.Buffs.Definitions().Where(d => ours.Contains(d.Guid)).ToArray();
            int registered = entries.Count(d => d.State == "registered" && !d.IsPlaceholder);
            int savedMatch = _all.Count(c => Abilities.IsBuffSaved(c.Id) == c.ExpectedSaved);
            var firstErr = entries.FirstOrDefault(d => d.Error != null)?.Error;
            var o = new JsonObject
            {
                ["defined"] = _definedOk,
                ["total"] = _all.Count,
                ["registered"] = registered,
                ["saved_flag_match"] = savedMatch,
                ["first_error"] = firstErr,
            };
            Log.Info($"saved-clones-lab: DEFS {o.ToJsonString()}");
        }
        catch (Exception ex)
        {
            Log.Warn($"saved-clones-lab: OnContentReady error: {ex.Message}");
        }
    }

    private void OnCommand(CommandContext ctx)
    {
        var verb = ctx.Args.Count > 0 ? ctx.Args[0].ToLowerInvariant() : "";
        var player = ResolvePlayer(ctx);
        if (player.IsNone)
        {
            Log.Info($"saved-clones-lab: FAILED no active player for '{verb}'");
            return;
        }
        _ = RunAsync(verb, player);
    }

    private static EntityId ResolvePlayer(CommandContext ctx)
    {
        if (ctx.Source.IsPlayer && !ctx.Source.Player.IsNone) return ctx.Source.Player;
        return Players.All.FirstOrDefault(p => p.InGame && !p.Entity.IsNone)?.Entity ?? EntityId.None;
    }

    private async Task Steps(int n)
    {
        for (int i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    private async Task RunAsync(string verb, EntityId player)
    {
        try
        {
            switch (verb)
            {
                case "caps":
                    DoCaps(player);
                    break;
                case "setup-clones":
                    await DoSetupClones(player);
                    break;
                case "inspect-clones":
                    await DoInspectClones(player);
                    break;
                case "setup-bank":
                    await DoSetupBank(player);
                    break;
                case "inspect-bank":
                    await DoInspectBank(player);
                    break;
                default:
                    Log.Info($"saved-clones-lab: FAILED unknown verb '{verb}'");
                    return;
            }
            Log.Info("saved-clones-lab: DONE");
        }
        catch (Exception ex)
        {
            Log.Info($"saved-clones-lab: FAILED {verb}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void DoCaps(EntityId player)
    {
        var cloneCap = Capabilities.Get("gamedata.buff_clone_save");
        var roomCap = Capabilities.Get("gamedata.expanded_buff_slots");
        var budget = Content.Buffs.GetSlotBudget(player);
        var o = new JsonObject
        {
            ["buff_clone_save"] = cloneCap.State.ToString(),
            ["expanded_buff_slots"] = roomCap.State.ToString(),
            ["budget_ok"] = budget.Ok,
            ["expanded"] = budget.Expanded,
            ["capacity"] = budget.Capacity,
            ["debuff_exp_saved"] = Abilities.IsBuffSaved(_debuffExpId),
            ["buff_exp_saved"] = Abilities.IsBuffSaved(_buffExpId),
            ["buff_inh_saved"] = Abilities.IsBuffSaved(_buffInhId),
            ["buff_false_saved"] = Abilities.IsBuffSaved(_buffFalseId),
            ["debuff_unsaved_saved"] = Abilities.IsBuffSaved(_debuffUnsavedId),
            ["all_stock_saved"] = StockSavedBuffs.All(id => Abilities.IsBuffSaved(id)),
        };
        Log.Info($"saved-clones-lab: CAPS {o.ToJsonString()}");
    }

    private JsonObject BuildClonesSnapshot(EntityId player)
    {
        var active = Abilities.BuffsOf(player);
        EntityBuff? Find(uint id) => active.FirstOrDefault(b => b.Id == id);
        static double Rem(EntityBuff? b) => b?.Remaining?.TotalSeconds ?? -1.0;

        var dExp = Find(_debuffExpId);
        var bExp = Find(_buffExpId);
        var bInh = Find(_buffInhId);
        var bFalse = Find(_buffFalseId);
        var dUns = Find(_debuffUnsavedId);

        return new JsonObject
        {
            ["entity"] = player.Value,
            ["debuff_exp_id"] = _debuffExpId.ToString("x8"),
            ["buff_exp_id"] = _buffExpId.ToString("x8"),
            ["buff_inh_id"] = _buffInhId.ToString("x8"),
            ["buff_false_id"] = _buffFalseId.ToString("x8"),
            ["debuff_unsaved_id"] = _debuffUnsavedId.ToString("x8"),
            ["debuff_exp_present"] = dExp is not null,
            ["debuff_exp_slot"] = dExp?.Slot ?? "",
            ["debuff_exp_rem"] = Math.Round(Rem(dExp), 2),
            ["buff_exp_present"] = bExp is not null,
            ["buff_exp_slot"] = bExp?.Slot ?? "",
            ["buff_exp_rem"] = Math.Round(Rem(bExp), 2),
            ["buff_inh_present"] = bInh is not null,
            ["buff_inh_rem"] = Math.Round(Rem(bInh), 2),
            ["buff_false_present"] = bFalse is not null,
            ["debuff_unsaved_present"] = dUns is not null,
        };
    }

    private async Task DoSetupClones(EntityId player)
    {
        await Abilities.ApplyBuff(player, DebuffExplicitGuid);
        await Abilities.ApplyBuff(player, BuffExplicitGuid);
        await Abilities.ApplyBuff(player, BuffInheritedGuid);
        await Abilities.ApplyBuff(player, BuffExplicitFalseGuid);
        await Abilities.ApplyBuff(player, DebuffUnsavedGuid);
        await Steps(15);
        Log.Info($"saved-clones-lab: CLONES_BEFORE {BuildClonesSnapshot(player).ToJsonString()}");
    }

    private async Task DoInspectClones(EntityId player)
    {
        await Steps(15);
        Log.Info($"saved-clones-lab: CLONES_AFTER {BuildClonesSnapshot(player).ToJsonString()}");
    }

    private JsonObject BuildBankSnapshot(EntityId player)
    {
        var active = Abilities.BuffsOf(player);
        var budget = Content.Buffs.GetSlotBudget(player);
        var fillerIds = new HashSet<uint>(_fillers.Select(f => f.Id));
        var stock = new JsonObject();
        foreach (var id in StockSavedBuffs)
        {
            var found = active.FirstOrDefault(b => b.Id == id);
            stock[id.ToString("x8")] = new JsonObject
            {
                ["present"] = found is not null,
                ["slot"] = found?.Slot ?? "",
                ["rem"] = Math.Round(found?.Remaining?.TotalSeconds ?? -1.0, 2),
            };
        }
        return new JsonObject
        {
            ["entity"] = player.Value,
            ["budget_ok"] = budget.Ok,
            ["expanded"] = budget.Expanded,
            ["capacity"] = budget.Capacity,
            ["used"] = budget.Used,
            ["window_used"] = budget.WindowUsed,
            ["bank_used"] = budget.BankUsed,
            ["fill_present"] = active.Count(b => fillerIds.Contains(b.Id)),
            ["stock"] = stock,
        };
    }

    private async Task DoSetupBank(EntityId player)
    {
        for (int i = 0; i < _fillers.Count; i++)
        {
            await Abilities.ApplyBuff(player, _fillers[i].Guid);
            if ((i + 1) % 8 == 0) await Context.Scheduler.NextTick();
        }
        foreach (var id in StockSavedBuffs)
            await Abilities.ApplyBuffById(player, id);
        await Steps(15);
        Log.Info($"saved-clones-lab: BANK_BEFORE {BuildBankSnapshot(player).ToJsonString()}");
    }

    private async Task DoInspectBank(EntityId player)
    {
        await Steps(15);
        Log.Info($"saved-clones-lab: BANK_AFTER {BuildBankSnapshot(player).ToJsonString()}");
    }
}
