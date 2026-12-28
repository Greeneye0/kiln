// SPDX-License-Identifier: MIT
// Lab only (lane modattr-equip): mod attribute bonuses on items as data, which modattr-equip-test checks with a lab bot. Inert
// without kiln/data/modattr-equip-edits/enable.
//  - two mod attributes: focus (Points) and echo (Percent);
//  - a gear block: the focus blade, Focus +4 (a mod's own item: the block path);
//  - the items registry on the game's own items: the T1 sword Focus +3 (an add: modattr-equip-more adds 2 more, the two stack),
//    the T1 greatsword Focus +10, the T1 shield Focus +1 (a two-handed weapon in hand disables the shield: the game's rule), the
//    T2 tank chest Echo +10% and Focus Base +2.
// modattr-equip-test unloads this mod and checks that every bonus is gone.
using Kiln;
using Kiln.Registry;

namespace ModAttrEquipEdits;

// World load and hot reload: the edits are the world's live changes, which the mod's unload takes back.
[RegistryEntryPoints(RegistryEntryPoint.WorldLoad | RegistryEntryPoint.HotReload)]
public sealed class ModAttrEquipEditsMod : Mod
{
    private bool Enabled => File.Exists(Path.Combine(Context.DataDirectory, "enable"));
    private ModAttribute? _focus, _echo;

    public override void OnLoad()
    {
        if (!Enabled) { Log.Info("modattr-equip-edits: INFO inert (data/modattr-equip-edits/enable)"); return; }
        _focus = Attributes.Define("focus", new() { DisplayName = "Lab Focus", Format = AttributeFormat.Points });
        _echo = Attributes.Define("echo", new() { DisplayName = "Lab Echo", Format = AttributeFormat.Percent, Max = 1 });
        Blocks.Define("focus-blade", new WeaponBlock
        {
            Name = "Lab Focus Blade", Class = WeaponClass.Sword,
            Stats = new WeaponStats { Level = 5, Power = 10, Bonus = new Dictionary<EquipBonus, double> { [EquipBonus.Of(_focus)] = 4 } },
        });
        Log.Info($"modattr-equip-edits: INFO loaded: focus 0x{_focus.Id.Value:x8}, echo 0x{_echo.Id.Value:x8}");
    }

    public override void OnRegistry(RegistryContext context)
    {
        if (!Enabled || !Registries.Available || _focus is null || _echo is null) return;
        var focus = _focus;
        var echo = _echo;
        Registries.For(context).Alter(stage =>
        {
            // Select (a pattern of one id): an id this game build lacks edits nothing instead of failing the callback
            foreach (var sword in stage.Items.Select("game:weapon_t1_1h_sword_01")) sword.AddBonus(EquipBonus.Of(focus), 3);
            foreach (var axe in stage.Items.Select("game:weapon_t1_2h_greataxe_01")) axe.Bonus(EquipBonus.Of(focus), 10);
            foreach (var shield in stage.Items.Select("game:shield_t1_dps")) shield.Bonus(EquipBonus.Of(focus), 1);
            foreach (var chest in stage.Items.Select("game:armor_t2_warrior_tank_chest"))
            {
                chest.Bonus(EquipBonus.Of(echo), 0.1);
                chest.Bonus(EquipBonus.Of(focus, ModAttributeSlot.Base), 2);
            }
        });
    }
}
