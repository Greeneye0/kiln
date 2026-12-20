// SPDX-License-Identifier: MIT
// Kiln's own declared registries over Kiln.Blocks' data (the Gate, DESIGN 6.2, lane G13; schema/registry/kiln/*.json):
//  - kiln:rarityRolls: every rarity roll block's rule (<mod>:<block>), its sources and weights editable by data packs and code;
//    RarityRollRuntime resolves the rules with the registry's values (Effective) before it sets them in kiln.items.
//  - kiln:lootTables: every loot table block (<mod>:<block>), its rolls, pick and stacks' counts, chances and weights editable;
//    a roll of the table uses the registry's values (LootPlan.Roll asks Override).
//  - kiln:toolFamilies: every building tool family kiln.tools accepted (ToolFamilyRuntime.Publish), kiln:tool_<tool item id>:
//    its tool and pool items' 32-bit ids, how many materials its pool holds and what its two actions do. Read-only: Kiln
//    gives the entries and takes nothing back (a family is its mod's definition).
// The blocks are the registries' base (the binder's entries, kiln.registry.declared): a block defined, reloaded or removed gives
// the entries again; the registry composes every mod's edits on top and Kiln takes the result back. Without kiln.content's
// declared registries (an older one, the test kit) every block acts as it is.
using System.Text.Json.Nodes;
using Kiln.Registry;

// Kiln.Registry's declared registries are experimental (KILNX031); Kiln's own binders use them by design
#pragma warning disable KILNX031

namespace Kiln;

internal static class RarityRollRegistry
{
    internal const string Name = "kiln:rarityRolls";
    private static readonly object Gate = new();
    private static string _given = "";
    private static IDisposable? _watch;
    private static Dictionary<string, (ItemSource Sources, Dictionary<Rarity, double> Weights)> _resolved = new(StringComparer.Ordinal);
    private static long _changes;

    /// <summary>Grows whenever the registry's values change (RarityRollRuntime resolves again).</summary>
    internal static long Changes => Interlocked.Read(ref _changes);

    internal static string IdOf(RarityRollRuntime.Def d) => d.Id.ToLowerInvariant();

    /// <summary>The rules as the registry resolves them: each def's block with the registry's sources and weights. Gives the
    /// registry the blocks first when they changed. Tick thread.</summary>
    internal static IReadOnlyList<RarityRollRuntime.Def> Apply(IReadOnlyList<RarityRollRuntime.Def> defs)
    {
        var entries = new JsonObject();
        foreach (var d in defs)
        {
            var w = RarityRollRuntime.WeightsOf(d.Block);
            entries[IdOf(d)] = new JsonObject
            {
                ["sources"] = new JsonArray(SourceNames(d.Block.Sources).Select(n => (JsonNode?)n).ToArray()),
                ["weights"] = new JsonObject { ["common"] = w[0], ["uncommon"] = w[1], ["rare"] = w[2], ["epic"] = w[3], ["legendary"] = w[4] },
                ["items"] = d.Block.Items.Count,
            };
        }
        var text = entries.ToJsonString();
        bool give;
        lock (Gate) { give = text != _given; _given = text; }
        if (give)
        {
            EnsureWatch();
            if (KilnDeclared.Provide(Name, entries) is { } why) BlocksBridge.Log(LogLevel.Warn, $"rarity rolls: {Name} did not take the rules: {why}");
            Take(KilnDeclared.Values(Name));
        }
        Dictionary<string, (ItemSource Sources, Dictionary<Rarity, double> Weights)> resolved;
        lock (Gate) resolved = _resolved;
        if (resolved.Count == 0) return defs;
        return defs.Select(d => resolved.TryGetValue(IdOf(d), out var r) ? d with { Block = d.Block with { Sources = r.Sources, Weights = r.Weights } } : d).ToList();
    }

    private static IEnumerable<string> SourceNames(ItemSource s)
    {
        if (s.HasFlag(ItemSource.Craft)) yield return "craft";
        if (s.HasFlag(ItemSource.Loot)) yield return "loot";
        if (s.HasFlag(ItemSource.Give)) yield return "give";
    }

    private static void EnsureWatch()
    {
        lock (Gate)
            _watch ??= KilnDeclared.Watch(Name, Take);
    }

    // The registry's values: a rule whose sources would be none or whose weights all 0 keeps its block's (the rule's checks).
    private static void Take(DeclaredRegistryValues? v)
    {
        if (v is null || !v.Staged) return;
        var next = new Dictionary<string, (ItemSource Sources, Dictionary<Rarity, double> Weights)>(StringComparer.Ordinal);
        foreach (var id in v.Ids)
        {
            var sources = ItemSource.None;
            foreach (var n in v.Get<string[]>(id, "sources", []))
                sources |= n switch { "craft" => ItemSource.Craft, "loot" => ItemSource.Loot, "give" => ItemSource.Give, _ => ItemSource.None };
            var weights = new Dictionary<Rarity, double>
            {
                [Rarity.Common] = v.Get(id, "weights.common", 0.0), [Rarity.Uncommon] = v.Get(id, "weights.uncommon", 0.0),
                [Rarity.Rare] = v.Get(id, "weights.rare", 0.0), [Rarity.Epic] = v.Get(id, "weights.epic", 0.0),
                [Rarity.Legendary] = v.Get(id, "weights.legendary", 0.0),
            };
            if (sources == ItemSource.None || weights.Values.All(w => w <= 0)) continue;
            next[id] = (sources, weights);
        }
        Dictionary<string, (ItemSource Sources, Dictionary<Rarity, double> Weights)> before;
        lock (Gate) before = _resolved;
        foreach (var (id, r) in next)
            if (!before.TryGetValue(id, out var was) || was.Sources != r.Sources || !was.Weights.OrderBy(k => k.Key).SequenceEqual(r.Weights.OrderBy(k => k.Key)))
                BlocksBridge.Log(LogLevel.Info, $"rarity rolls: {Name} gives {id}: {string.Join(", ", r.Weights.Select(w => $"{w.Key.ToString().ToLowerInvariant()} {w.Value:0.###}"))} ({r.Sources})");
        lock (Gate) _resolved = next;
        Interlocked.Increment(ref _changes);
    }

    internal static void ResetForTests()
    {
        lock (Gate) { _given = ""; _resolved = new(StringComparer.Ordinal); _watch?.Dispose(); _watch = null; }
    }
}

internal static class LootTableRegistry
{
    internal const string Name = "kiln:lootTables";
    private static readonly object Gate = new();
    private static readonly Dictionary<string, (string Mod, LootPlan Plan)> Tables = new(StringComparer.Ordinal);
    private static readonly Dictionary<LootPlan, LootPlan> Overrides = new(ReferenceEqualityComparer.Instance);
    private static string _given = "";
    private static IDisposable? _watch;

    /// <summary>A loot table block is defined (or defined again): its plan is the registry's entry &lt;mod&gt;:&lt;block&gt;.</summary>
    internal static void Register(string mod, string name, LootPlan plan)
    {
        lock (Gate) Tables[$"{mod}:{name}".ToLowerInvariant()] = (mod, plan);
        Give();
    }

    /// <summary>A mod's blocks are reset (reload, unload): its tables leave the registry.</summary>
    internal static void Forget(string mod)
    {
        lock (Gate)
            foreach (var k in Tables.Where(t => t.Value.Mod == mod).Select(t => t.Key).ToList()) Tables.Remove(k);
        Give();
    }

    /// <summary>The plan of the loot table <c>"mod:name"</c> (any case), or null while no loaded mod has it (a loot chest's
    /// <see cref="LootChestPolicy.Table"/>, since 0.2.0-dev.32.16).</summary>
    internal static LootPlan? Find(string id)
    {
        lock (Gate) return Tables.TryGetValue(id.Trim().ToLowerInvariant(), out var t) ? t.Plan : null;
    }

    /// <summary>The plan a roll of <paramref name="plan"/> uses: the registry's values where they differ from the block's.</summary>
    internal static LootPlan Override(LootPlan plan)
    {
        lock (Gate) return Overrides.TryGetValue(plan, out var o) ? o : plan;
    }

    internal static string ItemId(string gameName)
    {
        var dot = gameName.IndexOf('.');
        var lower = gameName.ToLowerInvariant();
        return dot > 0 ? $"{lower[..dot]}:{lower[(dot + 1)..]}" : "game:" + lower;
    }

    private static void Give()
    {
        var entries = new JsonObject();
        lock (Gate)
            foreach (var (id, (_, plan)) in Tables)
                entries[id] = new JsonObject
                {
                    ["rolls"] = plan.Rolls,
                    ["pick"] = plan.Pick == LootPick.One ? "one" : "each",
                    ["entries"] = new JsonArray(plan.Entries.Take(256).Select(e => (JsonNode?)new JsonObject
                    {
                        ["item"] = ItemId(e.Item), ["countMin"] = e.Min, ["countMax"] = e.Max, ["chance"] = e.Chance, ["weight"] = e.Weight,
                    }).ToArray()),
                };
        var text = entries.ToJsonString();
        lock (Gate)
        {
            if (text == _given) return;
            _given = text;
            _watch ??= KilnDeclared.Watch(Name, Take);
        }
        if (KilnDeclared.Provide(Name, entries) is { } why && !why.Contains("not here", StringComparison.Ordinal))
            BlocksBridge.Log(LogLevel.Warn, $"blocks: {Name} did not take the loot tables: {why}");
        Take(KilnDeclared.Values(Name));
    }

    // Each table's plan as the registry resolved it; values the table's checks would refuse keep the block's.
    private static void Take(DeclaredRegistryValues? v)
    {
        if (v is null || !v.Staged) return;
        var next = new Dictionary<LootPlan, LootPlan>(ReferenceEqualityComparer.Instance);
        lock (Gate)
            foreach (var (id, (_, plan)) in Tables)
            {
                if (!v.Contains(id)) continue;
                var rolls = Math.Clamp(v.Get(id, "rolls", plan.Rolls), 1, 64);
                var pick = v.Get(id, "pick", plan.Pick == LootPick.One ? "one" : "each") == "one" ? LootPick.One : LootPick.Each;
                var list = v.Value(id, "entries") as JsonArray;
                // review-gate-g13 R13: the stacks are a list a pack may append to or remove from (ops "list"); the block's stack at a
                // place takes that place's numbers only while the list still holds the block's stacks there (a removed stack handed
                // its numbers to the next one)
                var given = Math.Min(plan.Entries.Count, 256);
                if (list is not null && (list.Count != given ||
                    !plan.Entries.Take(given).Select((e, i) => list[i] is JsonObject o && o["item"]?.GetValue<string>() == ItemId(e.Item)).All(x => x)))
                {
                    BlocksBridge.Log(LogLevel.Warn, $"blocks: {Name}: {id}'s stacks were added to or removed from ({list.Count} in the list, {given} in the block): " +
                        "the table keeps the block's stacks; edit a stack's numbers by its place (entries[i].chance)");
                    list = null;
                }
                var entries = plan.Entries.Select((e, i) =>
                {
                    if (list is null || i >= list.Count || list[i] is not JsonObject o) return e;
                    var min = (int?)o["countMin"]?.GetValue<double>() ?? e.Min;
                    var max = (int?)o["countMax"]?.GetValue<double>() ?? e.Max;
                    var chance = o["chance"]?.GetValue<double>() ?? e.Chance;
                    var weight = o["weight"]?.GetValue<double>() ?? e.Weight;
                    if (min is < 1 or > 65535 || max < min || max > 65535 || chance is < 0 or > 1 || weight < 0) return e;
                    return e with { Min = min, Max = max, Chance = chance, Weight = weight };
                }).ToList();
                if (pick == LootPick.One && entries.All(e => e.Weight <= 0)) continue;
                var same = rolls == plan.Rolls && pick == plan.Pick && entries.SequenceEqual(plan.Entries);
                if (!same) next[plan] = new LootPlan { Label = plan.Label, Entries = entries, Rolls = rolls, Pick = pick };
                if (!same && (!Overrides.TryGetValue(plan, out var was) || was.Rolls != rolls || was.Pick != pick || !was.Entries.SequenceEqual(entries)))
                    BlocksBridge.Log(LogLevel.Info, $"blocks: {Name} gives {id}: rolls {rolls}, pick {(pick == LootPick.One ? "one" : "each")}, " +
                        string.Join("; ", entries.Select(e => $"{e.Item} {e.Min}-{e.Max} chance {e.Chance:0.###} weight {e.Weight:0.###}")));
            }
        lock (Gate)
        {
            Overrides.Clear();
            foreach (var (k, o) in next) Overrides[k] = o;
        }
    }

    internal static void ResetForTests()
    {
        lock (Gate) { Tables.Clear(); Overrides.Clear(); _given = ""; _watch?.Dispose(); _watch = null; }
    }
}

internal static class ToolFamilyRegistry
{
    internal const string Name = "kiln:toolFamilies";
    private static readonly object Gate = new();
    // The accepted handles are the source of truth. Retrying a snapshot never defines or removes a tool.
    private static readonly List<(string Mod, ulong Owner, ulong Handle, ToolFamilyDefinition Family)> Handles = [];
    private static string _given = "{}";
    private static bool _giving;
    private static volatile bool _pending;

    internal static void Accepted(string mod, ulong owner, ulong handle, ToolFamilyDefinition family)
    {
        lock (Gate)
        {
            Handles.Add((mod, owner, handle, family));
            _pending = true;
        }
        Retry();
    }

    internal static List<(ulong Owner, ulong Handle)> Forget(string mod, ulong? owner, ulong? dataOwner)
    {
        List<(ulong Owner, ulong Handle)> removed = [];
        lock (Gate)
        {
            Handles.RemoveAll(h =>
            {
                if (h.Mod != mod || (owner.HasValue && h.Owner != owner && h.Owner != dataOwner)) return false;
                removed.Add((h.Owner, h.Handle));
                return true;
            });
            if (removed.Count != 0) _pending = true;
        }
        return removed;
    }

    private static string ActionName(ToolFamilyAction a) => a.Action?.Mode switch { TerrainToolMode.Add => "add", TerrainToolMode.Remove => "remove", _ => "none" };

    // Also called by the existing blocks data tick. Never hold Gate across the declared registry's change callbacks.
    internal static void Retry()
    {
        if (!_pending) return;
        var entries = new JsonObject();
        lock (Gate)
        {
            if (_giving || !_pending) return;
            foreach (var (_, _, _, f) in Handles.OrderBy(h => BlockIds.Fnv(h.Family.Identity)))
            {
                var tool = BlockIds.Fnv(f.Identity);
                entries[$"kiln:tool_{tool:x8}"] = new JsonObject
                {
                    ["tool"] = (long)tool, ["pool"] = (long)f.Pool, ["materials"] = f.Materials.Length,
                    ["primary"] = ActionName(f.Primary), ["secondary"] = ActionName(f.Secondary),
                };
            }
            _pending = false;
            _giving = true;
        }
        try
        {
            var text = entries.ToJsonString();
            if (text == _given) return;
            if (KilnDeclared.Provide(Name, entries) is { } why)
            {
                _pending = true;
                if (!why.Contains("not here", StringComparison.Ordinal)) Warn(why);
                return;
            }
            _given = text;
            _lastWarning = null;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _pending = true;
            Warn(e.Message);
        }
        finally { lock (Gate) _giving = false; }
    }

    private static string? _lastWarning;
    private static void Warn(string why)
    {
        if (_lastWarning == why) return;
        _lastWarning = why;
        BlocksBridge.Log(LogLevel.Warn, $"blocks: {Name} did not take the tool families: {why}");
    }

    internal static void ResetForTests()
    {
        lock (Gate) { Handles.Clear(); _given = "{}"; _pending = false; _lastWarning = null; }
    }
}
