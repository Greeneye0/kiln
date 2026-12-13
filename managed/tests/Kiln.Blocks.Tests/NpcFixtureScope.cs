// SPDX-License-Identifier: MIT
using System.Reflection;

namespace Kiln.BlockTests;

// Blocks tests are serialized. Lowering an arsenal can post work even without CommitAfter.
// Keep another fixture's work out of simulated server ticks and discard our own without running it.
internal sealed class NpcFixtureScope : IDisposable
{
    private const BindingFlags Fields = BindingFlags.Static | BindingFlags.NonPublic;
    private static readonly List<(ModBlocks Mod, string Block, Action Run)> Pending =
        (List<(ModBlocks, string, Action)>)typeof(NpcServerSide).GetField("Pending", Fields)!.GetValue(null)!;
    private static readonly Dictionary<string, NpcCreature> Variants =
        (Dictionary<string, NpcCreature>)typeof(NpcRuntime).GetField("ByVariant", Fields)!.GetValue(null)!;

    private readonly (Func<bool>, Func<bool>, Func<bool>) _hooks =
        (NpcServerSide.OnTickThread, NpcServerSide.IsClient, NpcServerSide.ServerRunning);
    private readonly (ModBlocks, string, Action)[] _pending = Pending.ToArray();
    private readonly Dictionary<string, NpcCreature> _variants = new(Variants);
    private readonly Dictionary<string, Func<NpcView, EntityId, bool>> _filters = new(AiRuntime.Filters);
    private readonly IPetBrains? _brains = PetsRuntime.Brains;

    private readonly IPetCreatureSource? _source;
    private readonly Func<string, bool> _inUse = PetsRuntime.InUse;

    internal NpcFixtureScope(bool pets = false)
    {
        if (pets) _source = PetCreatures.Source;
        Pending.Clear();
    }

    public void Dispose()
    {
        (NpcServerSide.OnTickThread, NpcServerSide.IsClient, NpcServerSide.ServerRunning) = _hooks;
        Pending.Clear();
        Pending.AddRange(_pending);
        foreach (var mod in Variants.Values.Select(c => c.Mod).Except(_variants.Values.Select(c => c.Mod)))
        {
            AiRuntime.Retire(mod);
            LootRuntime.Forget(mod);
        }
        Variants.Clear();
        foreach (var (id, creature) in _variants) Variants.Add(id, creature);
        AiRuntime.Filters.Clear();
        foreach (var (name, filter) in _filters) AiRuntime.Filters.Add(name, filter);
        PetsRuntime.Brains = _brains;
        if (_source != null)
        {
            PetsRuntime.ResetForTests();
            PetsRuntime.InUse = _inUse;
            PetCreatures.ResetForTests();
            PetCreatures.Source = _source;
        }
    }
}
