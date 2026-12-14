// SPDX-License-Identifier: MIT
#pragma warning disable KILNX031
using Kiln;
using Kiln.Registry;
using DataRegistry = Kiln.Registry.Registries;

namespace TestMods;

// 0.2.0-dev.33.3 F: one game item's own name by its exact id (the other ice bolt levels keep the game's shared name)
public sealed class TkGameTextMod : Mod
{
    public static string FuelStatus() => Capabilities.Get("registry.items.fuel.burnTime").Reason.DisplayName();

    public override void OnRegistry(RegistryContext context)
    {
        var registry = DataRegistry.For(context);
        registry.Alter(stage => stage.Items.SetTexts(RegistryId.Game("ammo_t1_spell_ice_bolt_lvl5"),
            new RegistryTexts { Name = new() { ["en"] = "Frost Lance", ["de"] = "Frostlanze" } }));
    }
}
