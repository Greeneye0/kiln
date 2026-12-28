// SPDX-License-Identifier: MIT
// Lab only (lane modattr-equip): a second mod's add to the same item and attribute, Focus +2 on the game's T1 sword over
// modattr-equip-edits' +3: the registry composes the two adds (5). modattr-equip-test unloads this mod: 3 again. Inert without
// kiln/data/modattr-equip-more/enable.
using Kiln;
using Kiln.Registry;

namespace ModAttrEquipMore;

[RegistryEntryPoints(RegistryEntryPoint.WorldLoad | RegistryEntryPoint.HotReload)]
public sealed class ModAttrEquipMoreMod : Mod
{
    private bool Enabled => File.Exists(Path.Combine(Context.DataDirectory, "enable"));

    public override void OnLoad() => Log.Info(Enabled ? "modattr-equip-more: INFO loaded" : "modattr-equip-more: INFO inert");

    public override void OnRegistry(RegistryContext context)
    {
        if (!Enabled || !Registries.Available || Attributes.FindMod("modattr-equip-edits:focus") is not { } focus) return;
        Registries.For(context).Alter(stage =>
        {
            foreach (var sword in stage.Items.Select("game:weapon_t1_1h_sword_01")) sword.AddBonus(EquipBonus.Of(focus), 2);
        });
    }
}
