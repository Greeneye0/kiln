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
        IEnumerable<(EntityRef Wearer, ItemInstanceRef Ref, uint Item)> Worn();

        /// <summary>The names of the unlocked perks of an item, with their enhancement slot.</summary>
        IEnumerable<(int Slot, string Perk)> Unlocked(ItemInstanceRef item);

        bool CanEnd { get; }
        EntityRef Current(EntityId id);
        bool Reassigned(EntityRef wearer);
        EntityId Start(Wanted what);
        void End(EntityId helper);
    }

    private sealed class RealGame : IGame
    {
        public IEnumerable<(EntityRef, ItemInstanceRef, uint)> Worn()
        {
            if (CloakSlots.Slot is not { } slot || !Players.Available) yield break;
            foreach (var player in Players.All)
                if (player.InGame && !player.Entity.IsNone && !player.IsDead && slot.Equipped(player.Entity) is { } cloak)
                    yield return (((PlayerRef)player).Entity, cloak.Ref, cloak.Item.Value);
        }

        public bool CanEnd => Spawn.Available && Capabilities.Is(AffixRuntime.DestroyCapability) && Capabilities.Is("identity.entities");
        public EntityRef Current(EntityId id) => EntityRef.Of(id);
        public bool Reassigned(EntityRef wearer) => World.Exists(wearer.Id) && !wearer.IsAlive;
        public void End(EntityId helper) => Spawn.Destroy(helper);

        public EntityId Start(Wanted what)
        {
            if (World.Position(what.Wearer) is not { } at) return default;
            // Like the affix pass, use the tick-thread spawn. RunProgram returns its result synchronously.
            return Abilities.RunProgram(what.Program, at, new ImpactOptions { Root = what.Wearer, Tag = "blocks-cloak" })
                .GetAwaiter().GetResult();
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
    internal static bool IsArmor(uint id) => _cloaks.ContainsKey(id);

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

    internal readonly record struct ProgramKey(EntityRef Actor, uint Item, int Slot, Guid Program);
    internal readonly record struct Wanted(ProgramKey Key, string Name)
    {
        internal EntityId Wearer => Key.Actor.Id;
        internal Guid Program => Key.Program;
    }

    /// <summary>The cloak's own program has slot -1. Two slots with the same perk act twice, as on the game's gear.
    /// A reload can keep the same item id and change the program between two passes.</summary>
    internal static void Collect(List<Wanted> into)
    {
        var (cloaks, perks) = (_cloaks, _perks);
        if (cloaks.IsEmpty) return;
        foreach (var (wearer, item, id) in Game.Worn())
        {
            if (!wearer.HasSerial || !cloaks.TryGetValue(id, out var cloak)) continue;
            if (cloak.Program is { } program) into.Add(new(new(wearer, id, -1, program), cloak.Name));
            if (perks.IsEmpty) continue;
            foreach (var (slot, name) in Game.Unlocked(item))
                if (perks.TryGetValue(name, out var perk))
                    into.Add(new(new(wearer, id, slot, perk.Program!.Value), $"{cloak.Name}, {name}"));
        }
    }

    private static readonly Dictionary<ProgramKey, EntityRef> Running = [];
    private static readonly List<Wanted> WantedNow = [];
    private static readonly HashSet<ProgramKey> Seen = [];
    private static readonly HashSet<EntityId> Waiting = [];
    private static bool _warned;

    internal static void ResetWorld()
    {
        Running.Clear();
        WantedNow.Clear();
        Seen.Clear();
        Waiting.Clear();
        _warned = false;
    }

    // A helper's shutdown subtracts from its root. End obsolete programs before starting replacements. Keep
    // an unconfirmed removal for the next pass, including after the last mod goes. Never subtract from the
    // next occupant of a player id or destroy the next occupant of a helper id.
    internal static void Pump()
    {
        if (!Any && Running.Count == 0) return;
        if (!Game.CanEnd) return;
        WantedNow.Clear();
        Seen.Clear();
        Waiting.Clear();
        try
        {
            Collect(WantedNow);
            foreach (var w in WantedNow) Seen.Add(w.Key);
            foreach (var (key, helper) in Running)
            {
                var current = Game.Current(helper.Id);
                if (current.IsNone || current.HasSerial && helper.HasSerial && current != helper)
                {
                    Running.Remove(key);
                    continue;
                }
                if (Seen.Contains(key)) continue;
                if (!helper.HasSerial || current != helper || Game.Reassigned(key.Actor))
                {
                    Waiting.Add(key.Actor.Id);
                    continue;
                }
                try
                {
                    Game.End(helper.Id);
                    Running.Remove(key);
                }
                catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException or SpawnException)
                {
                    Waiting.Add(key.Actor.Id);
                    Warn($"cannot end {helper} yet: {e.Message}");
                }
            }
            foreach (var w in WantedNow)
            {
                if (Running.ContainsKey(w.Key) || Waiting.Contains(w.Wearer)) continue;
                var id = Game.Start(w);
                if (id.IsNone) continue;
                // Only this tick is it safe to remove an unstamped spawn. If removal fails keep the key so
                // the next pass cannot start a second copy on top of the first.
                Running[w.Key] = new(id, 0);
                try
                {
                    if (Game.Current(id) is { HasSerial: true } stamped) Running[w.Key] = stamped;
                }
                finally
                {
                    if (!Running[w.Key].HasSerial)
                    {
                        Game.End(id);
                        Running.Remove(w.Key);
                        Warn($"{w.Name} could not run without a spawn stamp");
                    }
                }
            }
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException or SpawnException)
        {
            Warn(e.Message);
        }
    }

    private static void Warn(string why)
    {
        if (_warned) return;
        _warned = true;
        BlocksBridge.Log(LogLevel.Warn, $"blocks: retrying worn cloak programs: {why}");
    }
}
