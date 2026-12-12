// SPDX-License-Identifier: MIT
// Console only, in a disposable lab. The observation command never grants anything, including on a rejoin.
using System.Security.Cryptography;
using System.Text.Json;
using Kiln;

namespace ServerCharactersTest;

public sealed partial class ServerCharactersTestMod : Mod
{
    private const string TestItem = "Consumable_Potion_Health_T1";
    private bool _busy;

    public override void OnLoad()
    {
        Commands.Register("sc-proof", _ => { Observe(); }, CommandPermission.Console);
        Commands.Register("sc-advance", c => { _ = Advance(); }, CommandPermission.Console);
        Commands.Register("sc-perks", c => { _ = PerkProof(observe: false); }, CommandPermission.Console);
        Commands.Register("sc-perkcheck", c => { _ = PerkProof(observe: true); }, CommandPermission.Console);
    }

    private static Player Solo()
    {
        var player = Players.All.Single(p => p.InGame && !p.Entity.IsNone);
        if (player.CharacterId == Guid.Empty || player.Handle == 0)
            throw new InvalidOperationException("The lab needs a connected player with a saved character.");
        return player;
    }

    private void Observe()
    {
        try { Snapshot(Solo()); }
        catch (Exception e) { Log.Error($"sc-proof: failed {e.Message}"); }
    }

    private bool Snapshot(Player p)
    {
        var stats = Progression.Get(p.Entity);
        if (stats is not { HasLevel: true, HasSkills: true }) throw new InvalidOperationException("Missing progression.");
        var bag = Items.Read(p.Entity);
        if (bag is not { Initialized: true }) throw new InvalidOperationException("Missing inventory.");
        var gear = Items.CaptureSet(p.Entity);
        if (!gear.Ok || gear.Set is null) throw new InvalidOperationException(gear.Reason);
        var journal = Journal.States(p.Entity);
        if (journal.Count == 0) throw new InvalidOperationException("No journal catalog.");
        var steps = journal.SelectMany(q => q.Steps).ToArray();
        var personalSteps = steps.Where(s => !s.Step.Visible.IsEmpty &&
            Knowledge.TryQuery(p.Entity, s.Step.Visible, KnowledgeMode.Personal) == true).ToArray();
        var evidence = new
        {
            enabled = ServerCharacters.Enabled,
            character = Convert.ToHexString(SHA256.HashData(p.CharacterId.ToByteArray()))[..16],
            stats.Level, stats.Experience, stats.SkillPoints, stats.UnlockedNodes, bag.UsedSlots,
            equipment = gear.Set.Entries.Count(e => e.Selection is not EmptyEquipment),
            inventory = bag.Slots.Where(s => !s.IsEmpty).Select(s => new { s.DisplayName, s.Count }),
            journalCount = journal.Count,
            visibleSteps = steps.Where(s => s.Visible == true).Select(s => s.Step.EntryId).ToArray(),
            personalSteps = personalSteps.Select(s => s.Step.EntryId).ToArray(),
            rewarded = journal.Count(q => q.Rewarded == true),
            personal = Knowledge.For(p).List().Count(k => k.IsSet)
        };
        Log.Info("sc-proof: " + JsonSerializer.Serialize(evidence));
        return stats.Level == 1 && stats.Experience == 0 && stats.UnlockedNodes == 0 &&
            stats.SkillPoints == 0 && bag.UsedSlots == 0 && evidence.equipment == 0 &&
            evidence.rewarded == 0 && personalSteps.Length == 0;
    }

    private async Task Advance()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var p = Solo();
            var id = p.CharacterId;
            void CheckPlayer()
            {
                var now = Solo();
                if (!ServerCharacters.Enabled || now.Handle != p.Handle || now.CharacterId != id ||
                    now.Entity != p.Entity || ServerCharacters.Get(now) is null)
                    throw new InvalidOperationException("Expected the same active server character.");
            }

            CheckPlayer();
            if (!Snapshot(p))
                throw new InvalidOperationException("Expected a fresh character before granting progress.");
            // Choose a genuine step whose visibility depends solely on a player Bool. Leave world progress untouched.
            var step = Journal.States(p.Entity).SelectMany(q => q.Steps).First(s =>
                s.Visible == false && s.Step.Visible is { Type: KnowledgeQueryType.SimpleBool, Compare: KnowledgeCompare.Equals, CompareValue: 1 } &&
                Knowledge.Info(s.Step.Visible.Id) is { IsPlayer: true, IsWorld: false } &&
                !Knowledge.For(p).Has(s.Step.Visible.Id));
            var xp = await Progression.AddExperience(p.Entity, 17);
            if (!xp.Ok) throw new InvalidOperationException(xp.Reason);
            CheckPlayer();
            var give = await Items.Give(p.Entity, TestItem, 2);
            if (!give.Ok || give.Done != 2) throw new InvalidOperationException(give.Message);
            CheckPlayer();
            var grant = await Knowledge.For(p).Grant(step.Step.Visible.Id);
            if (!grant.Ok) throw new InvalidOperationException(grant.ToString());
            CheckPlayer();
            if (!Knowledge.Query(p.Entity, step.Step.Visible, KnowledgeMode.Personal))
                throw new InvalidOperationException("Quest step still hidden after grant.");
            var save = await Saves.Request();
            if (!save.Success) throw new InvalidOperationException(save.Error);
            CheckPlayer();
            Snapshot(p);
            Log.Info($"sc-advance: world revision {save.Revision}, visible step {step.Step.EntryId}");
        }
        catch (Exception e) { Log.Error($"sc-advance: failed {e.Message}"); }
        finally { _busy = false; }
    }
}
