// SPDX-License-Identifier: MIT
// What a worn cloak gives (1.0). The game starts an item's equipment program and its perks only for its own equipment slots, and
// a cloak is in Kiln's (CloakSlots.cs). So BlockRuntime's equipment pass, which keeps the OnHit programs of worn weapons
// running, asks here which programs the worn cloaks want: the cloak's own (stats, OnHitTaken: CloakCompiler.cs) and those of its
// unlocked perks. Each runs with the wearer as its root and is destroyed when the cloak comes off; its shutdown code takes the
// stats back.
using System.Collections.Immutable;

namespace Kiln;

internal static class CloakRuntime
{
    /// <summary>What the pass reads of the game. Tests replace it.</summary>
    internal interface IGame
    {
        /// <summary>The players in the game with a cloak in the slot.</summary>
        IEnumerable<(EntityId Wearer, ItemInstanceRef Ref, uint Item)> Worn();

        /// <summary>The names of the unlocked perks of an item, with their enhancement slot.</summary>
        IEnumerable<(int Slot, string Perk)> Unlocked(ItemInstanceRef item);
    }

    private sealed class RealGame : IGame
    {
        public IEnumerable<(EntityId, ItemInstanceRef, uint)> Worn()
        {
            if (CloakSlots.Slot is not { } slot || !Players.Available) yield break;
            foreach (var player in Players.All)
                if (player.InGame && !player.Entity.IsNone && slot.Equipped(player.Entity) is { } cloak)
                    yield return (player.Entity, cloak.Ref, cloak.Item.Value);
        }

        public IEnumerable<(int, string)> Unlocked(ItemInstanceRef item)
        {
            if (item.IsNone || Items.GearOf(item) is not { HasEnhancementSlots: true } gear) yield break;
            foreach (var perk in gear.Perks)
                if (perk is { Unlocked: true, PerkName: { } name })
                    yield return (perk.Index, name);
        }
    }

    internal static readonly IGame Real = new RealGame();
    internal static IGame Game = Real;

    private sealed record Runs(ModBlocks Mod, Guid? Program, string Name);

    private static readonly object Gate = new();
    // Replaced whole: the pass reads them without the lock.
    private static volatile ImmutableDictionary<uint, Runs> _cloaks = ImmutableDictionary<uint, Runs>.Empty;
    private static volatile ImmutableDictionary<string, Runs> _perks = ImmutableDictionary<string, Runs>.Empty;

    /// <summary>Whether a mod has a cloak with stats: without one the pass costs this read.</summary>
    internal static bool Any => !_cloaks.IsEmpty;

    internal static void Add(ModBlocks mod, uint item, Guid? program, string name)
    {
        lock (Gate) _cloaks = _cloaks.SetItem(item, new(mod.Authored, program, name));
        BlockRuntime.EnsureTick();
    }

    /// <summary>A mod's perk: what it runs, should a cloak have it.</summary>
    internal static void AddPerk(ModBlocks mod, string perk, Guid program)
    {
        lock (Gate) _perks = _perks.SetItem(perk, new(mod.Authored, program, perk));
    }

    internal static void Forget(ModBlocks mod)
    {
        lock (Gate)
        {
            _cloaks = _cloaks.RemoveRange(_cloaks.Where(c => ReferenceEquals(c.Value.Mod, mod)).Select(c => c.Key));
            _perks = _perks.RemoveRange(_perks.Where(p => ReferenceEquals(p.Value.Mod, mod)).Select(p => p.Key));
        }
    }

    internal readonly record struct Wanted(EntityId Wearer, uint Key, Guid Program, string Name);

    /// <summary>The programs that should run now. The key tells them apart on one wearer: the cloak's item for its own, one mixed
    /// from the cloak, the perk and its slot for a perk (the same perk twice acts twice, as on the game's gear).</summary>
    internal static void Collect(List<Wanted> into)
    {
        var (cloaks, perks) = (_cloaks, _perks);
        if (cloaks.IsEmpty) return;
        foreach (var (wearer, item, id) in Game.Worn())
        {
            if (!cloaks.TryGetValue(id, out var cloak)) continue;   // only a look, or its mod is gone
            if (cloak.Program is { } program) into.Add(new(wearer, id, program, cloak.Name));
            if (perks.IsEmpty) continue;
            foreach (var (slot, name) in Game.Unlocked(item))
                if (perks.TryGetValue(name, out var perk))
                    into.Add(new(wearer, BlockIds.Fnv(System.Text.Encoding.UTF8.GetBytes($"{id:x8}|{slot}|{name}")), perk.Program!.Value, $"{cloak.Name}, {name}"));
        }
    }
}
