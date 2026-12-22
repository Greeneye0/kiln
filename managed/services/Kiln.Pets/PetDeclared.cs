// SPDX-License-Identifier: MIT
// Kiln's own declared registries over Kiln.Pets' data (schema/registry/kiln/itemCosts.json and clearance.json;
// docs/kiln/modding/registries/declared.md). Both are read-only binder registries; Kiln.Pets gives their entries under
// Kiln's owner (KilnDeclared, the one way a kiln: registry's entries are given) and takes nothing back:
//  - kiln:itemCosts: what each registered pet definition's revive charges (<definition>.revive): its item, as Kiln's
//    declared registries name items, and its count. A snapshot of the definitions: nothing is quoted, taken or refunded.
//  - kiln:clearance: the measured path clearance profile PetClearance accepts for each registered definition's pets where a
//    server world runs: one whose body still matches, of this game build before any other (its row names the build it was
//    measured on), the server's before the defining mod's before Kiln's, a creature's before a body's (PetClearance.For).
//    A creature profile by its creature's id and scale, a body
//    profile by a hash of its body and scale. A test's or the calibration lab's forced profile is no calibration: left out.
// The pets' service tick gives them when a definition came, changed or went with its mod, and looks again every 10 s (a
// clearance file, the game build, a body or an item's name can change). Unresolved costs wait for their item.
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
    private static readonly object Gate = new();
    private static long? _server;
    private static readonly HashSet<string> Warned = new(StringComparer.Ordinal);
    private static int _dirty = 1;
    private static double _due = double.NegativeInfinity;
    private static string _costs = "{}", _clearance = "{}";  // the entries the registries last took

    /// <summary>Whether a server world runs here: only a server's pets walk routes, and the server's clearance file is this
    /// process's own only there. Tests set it.</summary>
    internal static Func<bool> ServerWorld { get; set; } = DefaultServerWorld;

    internal static Func<ItemId, (string Name, Guid Guid, bool Game)?> Lookup { get; set; } = LookupItem;

    /// <summary>A definition came, changed or went: the next pets tick gives the registries again.</summary>
    internal static void Changed() => Volatile.Write(ref _dirty, 1);

    /// <summary>The pets' service tick (tick thread): the registries' entries when a definition changed or the recheck is due.</summary>
    internal static void Step()
    {
        var now = PetClearance.Clock();
        lock (Gate)
        {
            long? server = ServerWorld() ? Lifecycle.ServerSession : null;
            if (Volatile.Read(ref _dirty) == 0 && server == _server && now < _due) return;
            Interlocked.Exchange(ref _dirty, 0);
            _server = server;
            _due = now + PetClearance.RecheckSeconds;
            if (PetsRuntime.RegisteredPets == 0 && _costs == "{}" && _clearance == "{}") return;
            var defs = PetsRuntime.DeclaredDefinitions();
            Give(Costs, CostEntries(defs), ref _costs);
            Give(Clearance, server.HasValue ? ClearanceEntries(defs) : new JsonObject(), ref _clearance);
        }
    }

    // The hosted world can stop without another server tick.
    internal static void ServerStopped()
    {
        lock (Gate)
        {
            _server = null;
            Give(Clearance, new JsonObject(), ref _clearance);
            Changed();
        }
    }

    private static void Give(string registry, JsonObject entries, ref string given)
    {
        var text = entries.ToJsonString();
        if (text == given) return;
        try
        {
            if (KilnDeclared.Provide(registry, entries) is { } why)
            {
                if (!why.Contains("not here", StringComparison.Ordinal)) Warn(registry + "\n" + why, $"Kiln.Pets: {registry} did not take Kiln's entries: {why}");
                return;
            }
            given = text;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Warn(registry + e.GetType().Name, $"Kiln.Pets: {registry} could not be given: {e.Message}");
        }
    }

    /// <summary>kiln:itemCosts' entries: each definition's revive cost, by <c>&lt;definition&gt;.revive</c>. A definition whose revive
    /// is off charges nothing and has none; a cost whose item is not readable here yet waits for the next look.</summary>
    private static JsonObject CostEntries(IReadOnlyList<PetsRuntime.Registration> defs)
    {
        var entries = new JsonObject();
        foreach (var registration in defs)
        {
            var d = registration.Definition;
            if (registration.PendingCost || !d.Revive.Allowed || d.Revive.Cost is not { } cost) continue;
            try
            {
                if (Lookup(cost.Item) is not { } info) continue;
                var item = info.Game ? ItemRegistryNames.GameRef(info.Name, cost.Item.Value, info.Guid)
                    : ContentNames.ItemRefOf(cost.Item.Value, info.Guid, (long)(PetClearance.RecheckSeconds * 1000));
                if (!RegistryId.IsValid(item)) continue;
                entries[d.Id + ".revive"] = new JsonObject { ["item"] = item, ["count"] = cost.Count };
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Warn(Costs + e.GetType().Name, $"Kiln.Pets: {d.Id}'s cost item could not be read: {e.Message}");
            }
        }
        return entries;
    }

    /// <summary>kiln:clearance's entries: the profile PetClearance accepts for each definition's pets. Definitions that share a
    /// profile's id share its entry; where two answer it differently (a mod's own file for its pets), the higher source of the
    /// two (the server's, a mod's, Kiln's) is the entry, between two mods the first definition's by id. Tick thread.</summary>
    private static JsonObject ClearanceEntries(IReadOnlyList<PetsRuntime.Registration> defs)
    {
        var chosen = new Dictionary<string, (int Rank, JsonObject Entry)>(StringComparer.Ordinal);
        foreach (var registration in defs)
        {
            var d = registration.Definition;
            PetClearanceEntry? p;
            try { p = PetClearance.Accepted(d, out _); }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Warn(Clearance + e.GetType().Name, $"Kiln.Pets: {d.Id}'s calibration could not be read: {e.Message}");
                continue;
            }
            if (p is null || PetClearance.SourceKind(p) is not { } source) continue;
            var id = p.ByBody ? BodyId(p) : CreatureId(d.Creature, p.Scale);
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

    // The item catalog first, then the game's data (a dedicated server has it at content ready, before its world runs), as
    // Kiln.Blocks' pet blocks find a cost's item by name.
    private static (string Name, Guid Guid, bool Game)? LookupItem(ItemId item)
    {
        var game = ItemCatalog.Ships(item.Value) || GameNames.ItemGuid(item).HasValue;
        try
        {
            if (Items.Available && Items.Get(item) is { } info) return (info.Name, info.Guid, game);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException or KilnUnavailableException)
        {
            // the game's data below
        }
        try
        {
            return Content.Items.Get(item) is { } entry ? (entry.Name, entry.Guid, game) : null;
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
        _costs = _clearance = "{}";
        _server = null;
        lock (Warned) Warned.Clear();
        Volatile.Write(ref _dirty, 1);
        _due = double.NegativeInfinity;
        ServerWorld = DefaultServerWorld;
        Lookup = LookupItem;
    }
}
