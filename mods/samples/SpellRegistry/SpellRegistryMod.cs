// SPDX-License-Identifier: MIT
// Spell registry example (dev.32): the buffs, abilities and impacts registries from C#. content/spell-registry.json moves Fireball
// I's release and payment, shortens the cast and speeds up its projectile, and makes Light Burst's first blast push harder (the
// Fireball's explosion has no push-back of its own: impacts.pushBack reads null there and refuses an edit); this code makes the
// Poisoned debuff (game:buff_5f425faf, 5 s in the game) last as long as a setting says when nothing that applies it gives its own
// time, makes the weakest burn (game:buff_748645cd) burn harder and faster, at game start and again whenever the world loads or the
// mod is reloaded, and logs what the registry reads. The burn's raw map (buffs.configs, the raw tier) shows one config by the game's
// id: Kiln proves the edit's read, write and revert, never what the config does.
using Kiln;
using Kiln.Registry;

namespace SpellRegistry;

[RegistryEntryPoints(RegistryEntryPoint.GameStart | RegistryEntryPoint.WorldLoad | RegistryEntryPoint.HotReload)]
public sealed class SpellRegistryMod : Mod
{
    public sealed class Settings
    {
        /// <summary>Poisoned's duration in seconds.</summary>
        [Range(1, 600)] public int PoisonedSeconds { get; set; } = 20;
        /// <summary>The weakest burn's fire damage per tick (the game's 3).</summary>
        [Range(1, 100)] public int BurnDamage { get; set; } = 5;
    }

    public override void OnRegistry(RegistryContext context)
    {
        if (!Capabilities.Is("kiln.registry"))
        {
            Log.Warn($"Kiln's registries are not available here ({Capabilities.Why("kiln.registry")}): Poisoned keeps the game's duration");
            return;
        }
        var settings = Config.Register<Settings>().Value;
        var registry = Registries.For(context);
        registry.Alter(stage =>
        {
            var poisoned = stage.Buffs["game:buff_5f425faf"];
            poisoned.Duration = TimeSpan.FromSeconds(settings.PoisonedSeconds);
            // a burn's magnitude is its fire damage per tick (a whole number: a fraction is refused); it ticks a third faster
            var burn = stage.Buffs["game:buff_748645cd"];
            burn.Magnitude = settings.BurnDamage;
            burn.Tick.Interval = TimeSpan.FromSeconds(burn.Tick.Interval.TotalSeconds * 0.75);
            // raw (at your own risk): every config the burn carries by the game's id, each with its own kind; a time config no named
            // field names (0xf76e2e08, 0.05 s in the game) is doubled. Its meaning is the burn's program's, not Kiln's to promise.
            if (burn.Configs[0xf76e2e08] is { Kind: RegistryRawKind.Time, Value: TimeSpan extra }) burn.Configs.Set(0xf76e2e08, extra * 2);
            var cast = stage.Abilities["game:attack_player_staff_fixedanim_fireball_fast"];
            var bolt = stage.Impacts["game:projectile_player_staff_fireball_1"];
            Log.Info($"Poisoned lasts {poisoned.Duration.TotalSeconds:0} s ({poisoned.Kind}, applied again: {poisoned.Stacking}); the burn deals {burn.Magnitude} " +
                     $"every {burn.Tick.Interval.TotalSeconds:0.00} s; Fireball I's cast releases at {cast.Timing.Release.TotalSeconds:0.00} s " +
                     $"(its sound at {cast.Timing.Sound.TotalSeconds:0.00} s, its hand flash at {cast.Timing.Effect.TotalSeconds:0.00} s) and lasts " +
                     $"{cast.Length.TotalSeconds:0.00} s; its {bolt.Kind} lives {bolt.Lifetime.TotalSeconds:0.0} s; the burn carries {burn.Configs.Count} raw configs");
        });
    }
}
