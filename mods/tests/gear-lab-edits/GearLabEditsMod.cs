// SPDX-License-Identifier: MIT
// Lab only (lane attr-gear review): what gear-lab-test checks on a running server with a lab bot. Inert without
// kiln/data/gear-lab-edits/enable.
//  - blocks: a sword with Health +50 (a main-hand weapon's bonus), a wand with overcharge 0.5 and multishot 3, the same with
//    the spread motion and multishot 2 (four projectiles), and a plain wand (no overcharge: the control);
//  - the items registry on the game's own items: the T1 sword gets Health +40 (a config and tooltip row it lacks) and attack
//    speed 1.25; the T1 fire wand gets overcharge 0.6 (the game's 0.12), mana regeneration 5 (the game's 4) and mana +30 (added).
// gear-lab-test unloads this mod and checks that the game's configs and rows are back.
using Kiln;
using Kiln.Registry;

namespace GearLabEdits;

// World load and hot reload only: the edits are the world's live changes, which the mod's unload takes back. (Edits a GameStart pass
// composed are the start's and stay until the next start: lab run 1 of the review.)
[RegistryEntryPoints(RegistryEntryPoint.WorldLoad | RegistryEntryPoint.HotReload)]
public sealed class GearLabEditsMod : Mod
{
    private bool Enabled => File.Exists(Path.Combine(Context.DataDirectory, "enable"));

    public override void OnLoad()
    {
        if (!Enabled) { Log.Info("gear-lab-edits: INFO inert (data/gear-lab-edits/enable)"); return; }
        ProjectileBlock Bolt(float damage) => new() { Speed = 40, Look = ProjectileLook.Fireball, OnHit = [new EffectBlock { Damage = Damage.Fire(damage) }] };
        Blocks.Define("hp-sword", new WeaponBlock
        {
            Name = "Lab Health Sword", Class = WeaponClass.Sword,
            Stats = new WeaponStats { Level = 5, Power = 10, Bonus = new Dictionary<EquipBonus, double> { [EquipBonus.Health] = 50 } },
        });
        Blocks.Define("oc-wand", new WandBlock
        {
            Name = "Lab Overcharge Wand",
            Stats = new WeaponStats { Level = 5, Overcharge = 0.5 },
            Primary = new WandAttack { Cast = new CastBlock { ManaCost = 1 }, Multishot = 3, Delivery = Bolt(90) },
        });
        Blocks.Define("spread-wand", new WandBlock
        {
            Name = "Lab Spread Wand",
            Stats = new WeaponStats { Level = 5, Overcharge = 0.5 },
            Primary = new WandAttack { Cast = new CastBlock { ManaCost = 1 }, Moves = WandMoves.Spread, Multishot = 2, Delivery = Bolt(80) },
        });
        // attr-gear review, after the attr-custom merge: a bow with two extra arrows (Combat.OnRelease), a sword with a mod attribute bonus
        Blocks.Define("x-bow", new WeaponBlock
        {
            Name = "Lab Extra Arrow Bow", Class = WeaponClass.Bow,
            Stats = new WeaponStats { Level = 5, ExtraArrows = 2 },
        });
        var focus = Attributes.Define("focus", new() { DisplayName = "Lab Focus", Format = AttributeFormat.Points });
        Blocks.Define("focus-sword", new WeaponBlock
        {
            Name = "Lab Focus Sword", Class = WeaponClass.Sword,
            Stats = new WeaponStats { Level = 5, Power = 10, Bonus = new Dictionary<EquipBonus, double> { [EquipBonus.Of(focus)] = 5 } },
        });
        Blocks.Define("plain-wand", new WandBlock
        {
            Name = "Lab Plain Wand",
            Stats = new WeaponStats { Level = 5 },
            Primary = new WandAttack { Cast = new CastBlock { ManaCost = 1 }, Delivery = Bolt(30) },
        });
        Log.Info("gear-lab-edits: INFO loaded");
    }

    public override void OnRegistry(RegistryContext context)
    {
        if (!Enabled || !Registries.Available) return;
        Registries.For(context).Alter(stage =>
        {
            var sword = stage.Items["game:weapon_t1_1h_sword_01"];
            sword.Bonus(EquipBonus.Health, 40);
            sword.AttackSpeed = 1.25;
            var wand = stage.Items["game:weapon_t1_1h_wand_01_fire"];
            wand.Overcharge = 0.6;
            wand.Bonus(EquipBonus.ManaRegen, 5);   // the wand has 4: its row follows
            wand.Bonus(EquipBonus.Mana, 30);       // the wand has none: the config and its row are added
            stage.Items["game:material_t1_wood_logs"].MaxStack = 777;   // a field older than this lane: the control for the unload
        });
    }
}
