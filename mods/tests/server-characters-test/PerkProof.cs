// SPDX-License-Identifier: MIT
// Disposable dedicated lab, one saved server character. Run sc-perks once with an empty inventory.
// Rejoin without changing gear, then run sc-perkcheck. The latter never grants, writes or requests a save.
using System.Diagnostics;
using System.Security.Cryptography;
using Kiln;

namespace ServerCharactersTest;

public sealed partial class ServerCharactersTestMod
{
    private const string Armour = "Armor_T2_Warrior_Tank_Chest";
    private const string Ice = "game:perk_damage_ice";

    // Both are Legendary copies of the same type. One unlocked enhancement versus zero identifies
    // the target independently of the override, inventory order and entity IDs after rejoin.
    private static string[] VerifyPair(Player p, ItemId type, string? expected,
        ItemInstanceRef target = default, ItemInstanceRef control = default, string[]? baseline = null)
    {
        if (Items.Read(p.Entity) is not { Initialized: true } bag)
            throw new InvalidOperationException("Inventory is not ready.");
        var copies = bag.Slots.Where(s => !s.IsEmpty && s.Item == type).ToArray();
        if (copies.Length != 2 || copies.Any(s => s.Count != 1 || s.Ref.IsNone) || copies[0].Ref == copies[1].Ref)
            throw new InvalidOperationException($"Need two distinct stamped {Armour} copies, found {copies.Length} slots.");
        var pair = copies.Select(s => Items.GearOf(s.Ref) ?? throw new InvalidOperationException("Missing gear read."))
            .OrderBy(g => g.Unlocked).ToArray();
        var (plain, changed) = (pair[0], pair[1]);
        if (plain.Unlocked != 0 || changed.Unlocked != 1 ||
            pair.Any(g => g.Rarity != ItemRarity.Legendary || g.Enhancements != 5 || g.Perks.Count != 5 ||
                          g.Perks.Any(s => !s.TypeHasSlot || !s.Available)))
            throw new InvalidOperationException($"Expected five slots on both copies, got {plain.Unlocked}/{plain.Enhancements} and {changed.Unlocked}/{changed.Enhancements}.");
        if (!target.IsNone && (changed.Item != target || plain.Item != control))
            throw new InvalidOperationException("The original copies changed or exchanged roles.");

        var inherited = plain.Perks.Select(s => s.Perk?.Value
            ?? throw new InvalidOperationException($"Missing default name at slot {s.Index}.")).ToArray();
        if (plain.Perks.Any(s => s.IsOverridden) || inherited.Contains(Ice) ||
            (baseline != null && !baseline.SequenceEqual(inherited)))
            throw new InvalidOperationException("The control changed or the type already carries the test perk.");
        for (int i = 0; i < inherited.Length; i++)
        {
            var slot = changed.Perks[i];
            bool custom = i == 0 && expected != null;
            var want = custom ? expected : inherited[i];
            if (slot.IsOverridden != custom || slot.Perk?.Value != want)
                throw new InvalidOperationException($"Target slot {i} expected {want} override={custom}, read {slot.Perk?.Value ?? "null"} override={slot.IsOverridden}.");
        }
        return inherited;
    }

    private async Task PerkProof(bool observe)
    {
        string command = observe ? "sc-perkcheck" : "sc-perks";
        if (_busy) { Log.Error($"{command}: failed, another lab command is busy."); return; }
        _busy = true;
        string phase = "session";
        try
        {
            var p = Solo();
            var character = p.CharacterId;
            if (!ServerCharacters.Enabled || ServerCharacters.Get(p) is not { Info.Pending: false } active)
                throw new InvalidOperationException("Need an active saved server character without a pending reset.");
            void CheckPlayer()
            {
                var now = Solo();
                if (Players.Connected.Count != 1 || now.Handle != p.Handle || now.JoinedStep != p.JoinedStep ||
                    now.Entity != p.Entity || now.CharacterId != character || !ServerCharacters.Enabled ||
                    ServerCharacters.Get(now) is not { Info.Pending: false } current || current.Info.Key != active.Info.Key)
                    throw new InvalidOperationException("Expected the same solo server character and connection.");
            }

            CheckPlayer();
            var type = Items.Lookup(Armour)?.Id ?? throw new InvalidOperationException($"Unknown item {Armour}.");
            var who = Convert.ToHexString(SHA256.HashData(character.ToByteArray()))[..16];
            string proof = $"character={who} item={Armour} copies=2 slots=5 target=1/5 control=0/5";
            if (observe)
            {
                phase = "read after rejoin";
                var wait = Stopwatch.StartNew();
                while (true)
                {
                    CheckPlayer();
                    try
                    {
                        var defaults = VerifyPair(p, type, Ice);
                        Log.Info($"{command}: PASS {proof} slot0={Ice} control0={defaults[0]} overrides=1/0");
                        return;
                    }
                    catch (InvalidOperationException e) when (wait.Elapsed < TimeSpan.FromSeconds(30))
                    {
                        // The game can publish its inventory before instance data has reattached.
                        phase = $"waiting for restore ({e.Message})";
                        await Task.Delay(250);
                    }
                }
            }

            phase = "fresh inventory";
            if (!Items.PerkWriteAvailable || !Items.GearOptionsAvailable)
                throw new InvalidOperationException("Perk writes or gear options unavailable.");
            if (Items.Read(p.Entity) is not { Initialized: true, UsedSlots: 0 } fresh || fresh.FreeSlots() < 2)
                throw new InvalidOperationException("Need an empty inventory with two free slots.");
            var equipment = Items.CaptureSet(p.Entity);
            if (!equipment.Ok || equipment.Set == null || equipment.Set.Entries.Any(e => e.Selection is not EmptyEquipment))
                throw new InvalidOperationException(equipment.Reason ?? "Expected empty equipment.");

            async Task<ItemInstanceRef> Give(int unlocked)
            {
                phase = $"give {unlocked}/5";
                CheckPlayer();
                var gear = new Gear(Rarity: ItemRarity.Legendary) { Unlocked = unlocked };
                var result = await Items.Give(p.Entity, type, 1, gear, GiveOptions.NoMerge).WaitAsync(TimeSpan.FromSeconds(15));
                CheckPlayer();
                if (!result.Ok || result.Done != 1 || result.Changes.Count != 1 || result.Changes[0].Ref.IsNone)
                    throw new InvalidOperationException($"Failed to grant one stamped copy ({result.Status}, {result.Message}).");
                return result.Changes[0].Ref;
            }

            var target = await Give(1);
            var control = await Give(0);
            phase = "baseline";
            await Context.Scheduler.NextTick();
            CheckPlayer();
            var baseline = VerifyPair(p, type, null, target, control);
            async Task Write(string step, string? expected, Func<Task<GearResult>> apply)
            {
                phase = step;
                CheckPlayer();
                var result = await apply().WaitAsync(TimeSpan.FromSeconds(10));
                CheckPlayer();
                if (!result.Ok || result.After == null || result.Changed != GearChanges.Perks || result.Kept != (expected != null))
                    throw new InvalidOperationException($"{result.Status} {result.Reason} changes={result.Changed} kept={result.Kept}");
                VerifyPair(p, type, expected, target, control, baseline);
            }

            await Write("suppress", "none", () => Items.SetPerk(target, 0, "none"));
            await Write("inherit", null, () => Items.SetPerk(target, 0, null));
            await Write("assign", Ice, () => Items.SetPerks(target, [Ice, null, null, null, null]));
            phase = "world save";
            CheckPlayer();
            var save = await Saves.Request().WaitAsync(TimeSpan.FromSeconds(65));
            if (!save.Success) throw new InvalidOperationException(save.Error ?? "World save failed.");
            CheckPlayer();
            VerifyPair(p, type, Ice, target, control, baseline);
            Log.Info($"{command}: PASS {proof} none=ok null=ok slot0={Ice} control0={baseline[0]} overrides=1/0 kept=true revision={save.Revision}");
        }
        catch (Exception e) { Log.Error($"{command}: failed at {phase}: {e.Message}"); }
        finally { _busy = false; }
    }
}
