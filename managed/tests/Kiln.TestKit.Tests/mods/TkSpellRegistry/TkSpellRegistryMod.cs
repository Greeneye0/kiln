// SPDX-License-Identifier: MIT
// 0.2.0-dev.32 round 2: offline authoring of the buffs (magnitude, tick interval), abilities (length), impacts and items.launch
// fields: relative edits over seeded values, as mods/samples/SpellRegistry makes them in a game; dev.32 J1c: impacts.radius and gravity,
// items.gem, buff, bonus and restore.
using Kiln;
using Kiln.Registry;
using DataRegistry = Kiln.Registry.Registries;

namespace TestMods;

public sealed class TkSpellRegistryMod : Mod
{
    public override void OnRegistry(RegistryContext context)
    {
        DataRegistry.For(context).Alter(stage =>
        {
            var burn = stage.Buffs["game:buff_748645cd"];
            burn.Magnitude = burn.Magnitude * 2;
            burn.Tick.Interval = TimeSpan.FromSeconds(burn.Tick.Interval.TotalSeconds / 2);
            // dev.32 R2d: the raw map, one config by its id, typed by its kind on the buff (a Sint32 config no named field names)
            if (burn.Configs[0x33333333] is { Kind: RegistryRawKind.Sint32 } extra) burn.Configs.Set(0x33333333, extra.Number + 1);
            var cast = stage.Abilities["game:attack_player_staff_fixedanim_fireball_fast"];
            cast.Length = cast.Length - TimeSpan.FromSeconds(0.5);
            var bolt = stage.Impacts["game:projectile_player_staff_fireball_1"];
            if (bolt.Kind == ImpactKind.Projectile) bolt.Lifetime = TimeSpan.FromSeconds(8);
            bolt.PushBack = ImpactPushBack.Big;
            var spell = stage.Items["game:ammo_t1_spell_fire_ball_lvl10"];
            spell.Launch.Speed = spell.Launch.Speed + 10;
            // dev.32 J1c: an impact's size and gravity, a gem's numbers, a food's buff and bonus, a potion's heal
            bolt.Radius = bolt.Radius * 2;
            bolt.Gravity = 0;
            var gem = stage.Items["game:t1_gem_gemofbleeding"];
            gem.Gem.Damage = gem.Gem.Damage + 6;
            gem.Gem.DebuffDuration = gem.Gem.DebuffDuration * 1.5;
            var coffee = stage.Items["game:food_t6_dish_hydration_coffeeblack"];
            coffee.Buff.Duration = TimeSpan.FromMinutes(90);
            coffee.Bonus.Stamina = coffee.Bonus.Stamina + 20;
            coffee.Bonus.MeleeDamage = 0.1;
            var potion = stage.Items["game:consumable_potion_health_t4"];
            potion.Restore.Health = potion.Restore.Health * 1.25;
            var bandage = stage.Items["game:consumable_bandage_t1"];
            bandage.Restore.HealthShare = 0.1;
        });
    }
}
