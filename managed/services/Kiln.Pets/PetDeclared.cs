// SPDX-License-Identifier: MIT
// Kiln's own declared registries over Kiln.Pets' data (schema/registry/kiln/itemCosts.json and clearance.json;
// docs/kiln/modding/registries/declared.md). Both are read-only binder registries; Kiln.Pets gives their entries under
// Kiln's owner (KilnDeclared, the one way a kiln: registry's entries are given) and takes nothing back:
//  - kiln:itemCosts: what each registered pet definition's revive charges (<definition>.revive): its item, as Kiln's
//    declared registries name items, and its count. A snapshot of the definitions: nothing is quoted, taken or refunded.
//  - kiln:clearance: the measured path clearance profile PetClearance accepts for each registered definition's pets where a
//    server world runs: one of this game build whose body still matches, the server's before the defining mod's before
//    Kiln's, a creature's before a body's (PetClearance.For). A creature profile by its creature's id and scale, a body
//    profile by a hash of its body and scale. A test's or the calibration lab's forced profile is no calibration: left out.
// The pets' service tick gives them when a definition came, changed or went with its mod, and looks again every 10 s (a
// clearance file, the game build, a body or an item's name can change). An entry that cannot be named yet (its item not
// readable here, an id the declared host cannot hold) stays out until it can: nothing is made up.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Kiln.Registry;

// Kiln.Registry's declared registries are experimental (KILNX031); Kiln's own binders use them by design
#pragma warning disable KILNX031

namespace Kiln;

internal static class PetDeclared
{
    internal const string Costs = "kiln:itemCosts";
    internal const string Clearance = "kiln:clearance";
    private const double RecheckSeconds = 10;

    private static readonly object Gate = new();
    private static readonly HashSet<string> Warned = new(StringComparer.Ordinal);
    private static int _dirty = 1;
    private static double _due = double.NegativeInfinity;
    private static string _costs = "{}", _clearance = "{}";  // the entries the registries last took

    /// <summary>Whether a server world runs here: only a server's pets walk routes, and the server's clearance file is this
    /// process's own only there. Tests set it.</summary>
    internal static Func<bool> ServerWorld { get; set; } = DefaultServerWorld;

    /// <summary>An item's game name (its debug name, <c>&lt;mod&gt;.&lt;name&gt;</c> for a mod's; "" when it has none), or null
    /// while it is not readable here. Tests set it.</summary>
    internal static Func<ItemId, string?> ItemName { get; set; } = GameName;

    /// <summary>A definition came, changed or went: the next pets tick gives the registries again.</summary>
    internal static void Changed() => Volatile.Write(ref _dirty, 1);

    /// <summary>The pets' service tick (tick thread): the registries' entries when a definition changed or the recheck is due.</summary>
    internal static void Step()
    {
        var now = PetClearance.Clock();
        if (Volatile.Read(ref _dirty) == 0 && now < _due) return;
        Volatile.Write(ref _dirty, 0);
        _due = now + RecheckSeconds;
        try { Publish(); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Warn("publish:" + e.GetType().Name, $"Kiln.Pets: {Costs} and {Clearance} were not given: {e.Message}");
        }
    }

    /// <summary>Both registries' entries as the definitions are now. Tick thread.</summary>
    internal static void Publish()
    {
        var defs = PetsRuntime.AllDefinitions();
        lock (Gate)
        {
            Give(Costs, CostEntries(defs), ref _costs);
            Give(Clearance, ServerWorld() ? ClearanceEntries(defs) : new JsonObject(), ref _clearance);
        }
    }

    private static void Give(string registry, JsonObject entries, ref string given)
    {
        var text = entries.ToJsonString();
        if (text == given) return;
        if (KilnDeclared.Provide(registry, entries) is { } why)
        {
            // not taken: given again at the next look (no declared registries here, an older kiln.content or a test kit, is
            // nothing to warn about)
            if (!why.Contains("not here", StringComparison.Ordinal)) Warn(registry + "\n" + why, $"Kiln.Pets: {registry} did not take Kiln's entries: {why}");
            return;
        }
        given = text;
    }

    /// <summary>kiln:itemCosts' entries: each definition's revive cost, by <c>&lt;definition&gt;.revive</c>. A definition whose revive
    /// is off charges nothing and has none; a cost whose item is not readable here yet waits for the next look.</summary>
    internal static JsonObject CostEntries(IReadOnlyList<PetDefinition> defs)
    {
        var entries = new JsonObject();
        foreach (var d in defs)
        {
            if (!d.Revive.Allowed || d.Revive.Cost is not { } cost) continue;
            var id = d.Id + ".revive";
            if (!Holdable(Costs, id) || ItemRef(cost.Item) is not { } item) continue;
            entries[id] = new JsonObject { ["item"] = item, ["count"] = cost.Count };
        }
        return entries;
    }

    /// <summary>kiln:clearance's entries: the profile PetClearance accepts for each definition's pets. Definitions that share a
    /// profile's id share its entry; where two answer it differently (a mod's own file for its pets), the higher source of the
    /// two (the server's, a mod's, Kiln's) is the entry, between two mods the first definition's by id. Tick thread.</summary>
    internal static JsonObject ClearanceEntries(IReadOnlyList<PetDefinition> defs)
    {
        var chosen = new Dictionary<string, (int Rank, JsonObject Entry)>(StringComparer.Ordinal);
        foreach (var d in defs)
        {
            if (PetClearance.Accepted(d, out _) is not { } p || PetClearance.SourceKind(p) is not { } source) continue;
            var id = p.ByBody ? BodyId(p) : CreatureId(d.Creature, p.Scale);
            if (!Holdable(Clearance, id)) continue;
            var rank = source switch { "server" => 0, "mod" => 1, _ => 2 };
            if (chosen.TryGetValue(id, out var have) && have.Rank <= rank) continue;
            chosen[id] = (rank, new JsonObject
            {
                ["scale"] = p.Scale, ["build"] = p.Game, ["horizontalSpace"] = p.Profile.HorizontalSpace, ["verticalSpace"] = p.Profile.VerticalSpace,
                ["byBody"] = p.ByBody, ["source"] = source,
            });
        }
        var entries = new JsonObject();
        foreach (var (id, c) in chosen.OrderBy(x => x.Key, StringComparer.Ordinal)) entries[id] = c.Entry;
        return entries;
    }

    /// <summary>A creature profile's id: the creature's Kiln id, <c>.s&lt;scale x 100&gt;</c> when the scale is not 1.</summary>
    internal static string CreatureId(string creature, double scale)
    {
        var id = creature.ToLowerInvariant();
        return Math.Abs(scale - 1) < 1e-9 ? id : id + ".s" + Math.Round(scale * 100, 1).ToString("0.#", CultureInfo.InvariantCulture);
    }

    /// <summary>A body profile's id: <c>kiln:body_</c> and 16 hex digits of the SHA-256 of its scale and measured body (walker
    /// radius and height, collider width and height, template scale), each as the shortest invariant text of its number.</summary>
    internal static string BodyId(PetClearanceEntry p)
    {
        var b = p.Body;
        var text = string.Join("|", new[] { p.Scale, b.WalkerRadius, b.WalkerHeight, b.ColliderWidth, b.ColliderHeight, b.TemplateScale }
            .Select(x => x.ToString("R", CultureInfo.InvariantCulture)));
        return "kiln:body_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
    }

    // The declared host's entry ids (declared.cpp entry_id_ok): the one id grammar, without a clash suffix.
    private static bool Holdable(string registry, string id)
    {
        if (RegistryId.IsValid(id) && !id.Contains('~')) return true;
        Warn(registry + "\n" + id, $"Kiln.Pets: {registry} cannot hold an entry {id} (a declared registry's ids are <mod>:<name> in lower case, without '~'): it is left out");
        return false;
    }

    // An item as Kiln's declared registries name it (ItemRegistryNames.RefOf, kiln:lootTables' rule); null while it is not
    // readable here (no item 0; a block's cost that waits for content ready names no item yet).
    private static string? ItemRef(ItemId item) =>
        item.Value != 0 && ItemName(item) is { } name ? ItemRegistryNames.RefOf(name, item.Value) : null;

    // The item catalog first, then the game's data (a dedicated server has it at content ready, before its world runs), as
    // Kiln.Blocks' pet blocks find a cost's item by name.
    private static string? GameName(ItemId item)
    {
        try
        {
            if (Items.Available && Items.Get(item) is { } info) return info.Name;
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException or KilnUnavailableException)
        {
            // the game's data below
        }
        try
        {
            return Content.Items.Get(item)?.Name;
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException or KilnUnavailableException or KeyNotFoundException)
        {
            return null;
        }
    }

    private static bool DefaultServerWorld() => Lifecycle.IsServerRunning;

    private static void Warn(string key, string text)
    {
        lock (Warned)
            if (!Warned.Add(key)) return;
        PetsRuntime.Log(LogLevel.Warn, text);
    }

    internal static void ResetForTests()
    {
        lock (Gate) { _costs = "{}"; _clearance = "{}"; }
        lock (Warned) Warned.Clear();
        Volatile.Write(ref _dirty, 1);
        _due = double.NegativeInfinity;
        ServerWorld = DefaultServerWorld;
        ItemName = GameName;
    }
}
