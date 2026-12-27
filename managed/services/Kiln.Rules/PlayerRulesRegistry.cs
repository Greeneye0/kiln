// SPDX-License-Identifier: MIT
// kiln:playerRules (schema/registry/kiln/playerRules.json; the Gate's declared registries, DESIGN 6.2, lane G13): the named rule
// sets (Rules.Preset) as entries of Kiln's own declared registry: kiln:<name> for Kiln's own (creative), server:<name> for the
// server's rules/<name>.json, <mod>:<name> for one a mod defines. A data pack or code edits a preset's rules; Rules.Preset gives
// the preset with the registry's values (Resolve, at RulesPresets.Get's boundary). The server's limits (rules.json) still bound
// what a preset grants. Without kiln.content's declared registries a preset is as it is defined.
using System.Text.Json;
using System.Text.Json.Nodes;
using Kiln.Registry;

#pragma warning disable KILNX031

namespace Kiln;

internal static class PlayerRulesRegistry
{
    internal const string Name = "kiln:playerRules";
    // the schema's fields: the rules that are one value except SkillCost, which the schema does not have yet, plus the
    // glideTurn struct below (the other struct rules GlideBoost, GlideSteer, Water and LootReach stay the preset's)
    internal static readonly string[] Fields =
    [
        "flyAnywhere", "flightCarriesBody", "buildOutsideBases", "ignoreNoBuildZones", "ignoreEnemiesNearby", "buildInShroud",
        "ignoreBasePermissions", "ignoreTooFarAway", "ignoreAreaOccupied", "ignoreSurfaceAngle", "ignoreTerrainMaterial", "buildInWater",
        AltarFlags, "ignoreActiveAltarRemovalInhibitors",
        "keepBuildsOutsideBases", "buildCost", "buildRefund", "keepConsumables", "digDamage", "invulnerable",
        "noFallDamage", "minHealth", "minStamina", "minMana", "freezeShroudTimer", "minShroudTime", "unlimitedGliding", "glideSink", "noClip",
        "noGlider", "fallSpeed",  // since 0.2.0-dev.32.12
        "airJumps", "airJumpSpeed", "updraftsPerFlight", "noLandingRoll", "instantPickup",  // since 1.0
        "flightPose", "flightVerticalSpeed", "flightVerticalSprintFactor",  // since 1.0 (schema 0.1.6)
        "characterFlight", "characterFlightTakeoff", "freeCrafting",  // since 1.0 (schema 0.1.6)
        "digRadius", "rakeRadius", "overgrowthRadius", "decayRadius", "mineAnyMaterial",  // since 0.2.0-dev.32.16
        "playerCompassDistance", "playerNameplateDistance", "playerNearDistance",
        "travelFromShroud", "travelWhileFalling", "travelWhileGliding", "travelUnderWater", "travelWaitForGround",  // since 1.0
    ];
    private const string AltarFlags = "activeAltarPlacement";
    private static readonly string[] GlideTurnFields = ["factor", "factorWhileBack", "diveOnHeldForward"];  // since 1.0 (struct glideTurn)

    // The enum fields. The registry's names are the C# enum's in lowerCamel (off, unlimited, buildingArea; jump, flightKey;
    // superman, hover, none, levitate); PlayerRules' JSON writes the enum's own names (BuildingArea, FlightKey, Levitate).
    private static readonly Dictionary<string, EnumNames> Enums = new()
    {
        ["characterFlight"] = EnumNames.Of<CharacterFlightMode>(),
        ["characterFlightTakeoff"] = EnumNames.Of<CharacterFlightTakeoff>(),
        ["flightPose"] = EnumNames.Of<FlightPose>(),
    };

    /// <summary>One enum's names both ways. <see cref="ToRegistry"/>: the registry's name for the enum's own name, null for a
    /// value the enum does not define (a number). <see cref="ToOwn"/>: the enum's own name for a registry name, letters only (no
    /// numbers, no comma lists) in any case, null for a name the enum does not define.</summary>
    private sealed record EnumNames(Func<string, string?> ToRegistry, Func<string, string?> ToOwn)
    {
        public static EnumNames Of<T>() where T : struct, Enum => new(
            own => own.All(char.IsAsciiLetter) && Enum.TryParse(own, false, out T v) && Enum.IsDefined(v)
                ? JsonNamingPolicy.CamelCase.ConvertName(v.ToString()) : null,
            name => name.All(char.IsAsciiLetter) && Enum.TryParse(name, true, out T v) && Enum.IsDefined(v) ? v.ToString() : null);
    }

    private static readonly ActiveAltarPlacementRules[] PlacementFlags = Enum.GetValues<ActiveAltarPlacementRules>();
    private static readonly object Gate = new();
    private static string _given = "";
    private static string? _lastRefusal;
    private static IDisposable? _watch;
    private static volatile DeclaredRegistryValues? _values;
    [ThreadStatic] private static bool _inside;

    /// <summary>The Kiln id of a preset: its source's namespace and its name in lower case.</summary>
    internal static string IdOf(string name, string source) => $"{source}:{name.ToLowerInvariant()}";

    /// <summary>The preset <paramref name="name"/> as the registry resolves it (null: there is none). Gives the registry the
    /// presets first when they changed.</summary>
    internal static PlayerRules? Resolve(string name, PlayerRules? rules, Func<string, PlayerRules?> get, IReadOnlyList<string> names, Func<string, string> sourceOf)
    {
        if (rules is null || _inside) return rules;
        _inside = true;
        try
        {
            var v = Give(get, names, sourceOf);
            if (v is null || !v.Staged) return rules;
            var id = IdOf(name, sourceOf(name));
            if (!v.Contains(id)) return rules;
            var json = JsonNode.Parse(rules.ToJson()) as JsonObject ?? [];
            var changed = false;
            foreach (var f in Fields)
            {
                var now = v.Value(id, f);
                if (now is null) continue;
                // Registry flags are an array of names. The PlayerRules JSON converter takes a comma-separated enum.
                if (f == AltarFlags && now is JsonArray flags)
                    now = JsonValue.Create(flags.Count == 0 ? nameof(ActiveAltarPlacementRules.None)
                        : string.Join(", ", flags.Select(v => v?.ToString())));
                // An enum name the rules do not know keeps the preset's value, as every value the rules refuse.
                if (Enums.TryGetValue(f, out var map))
                {
                    if (now is not JsonValue given || !given.TryGetValue(out string? text) || map.ToOwn(text) is not { } own) continue;
                    now = JsonValue.Create(own);
                }
                if (JsonNode.DeepEquals(json[f], now)) continue;
                json[f] = now.DeepClone();
                changed = true;
            }
            foreach (var sub in GlideTurnFields)
            {
                var now = v.Value(id, "glideTurn." + sub);
                if (now is null) continue;
                var gt = json["glideTurn"] as JsonObject;
                if (gt is not null && JsonNode.DeepEquals(gt[sub], now)) continue;
                gt ??= (JsonObject)(json["glideTurn"] = new JsonObject());
                gt[sub] = now.DeepClone();
                changed = true;
            }
            if (!changed) return rules;
            var resolved = PlayerRules.FromJson(json.ToJsonString());
            return resolved.Problems().Count == 0 ? resolved : rules;  // values the rules refuse keep the preset's
        }
        catch (System.Text.Json.JsonException) { return rules; }
        finally { _inside = false; }
    }

    private static DeclaredRegistryValues? Give(Func<string, PlayerRules?> get, IReadOnlyList<string> names, Func<string, string> sourceOf)
    {
        if (DeclaredNative.Backend() is null) return null;  // presets also work without kiln.content
        var entries = new JsonObject();
        foreach (var n in names)
        {
            PlayerRules? r;
            try { r = get(n); }
            catch (System.Text.Json.JsonException) { continue; }  // a server file that does not read: the preset says so itself
            if (r is null || JsonNode.Parse(r.ToJson()) is not JsonObject j) continue;
            var e = new JsonObject();
            foreach (var f in Fields)
            {
                if (j[f] is not { } x) continue;
                if (f == AltarFlags && r.ActiveAltarPlacement is { } mask)
                {
                    var flagNames = new JsonArray();
                    foreach (var flag in PlacementFlags)
                        if (flag != ActiveAltarPlacementRules.None && mask.HasFlag(flag))
                            flagNames.Add(JsonNamingPolicy.CamelCase.ConvertName(flag.ToString()));
                    e[f] = flagNames;
                }
                else if (Enums.TryGetValue(f, out var map))
                {
                    // a value the enum does not define has no registry name: the entry leaves it out, and the preset keeps it
                    if (x is JsonValue own && own.TryGetValue(out string? ownName) && map.ToRegistry(ownName) is { } registryName)
                        e[f] = registryName;
                }
                else e[f] = x.DeepClone();
            }
            if (j["glideTurn"] is JsonObject gt)
                foreach (var sub in GlideTurnFields)
                    if (gt[sub] is { } gx) e["glideTurn." + sub] = gx.DeepClone();
            var id = IdOf(n, sourceOf(n));
            if (id.Length <= 256 && id.Split(':')[1].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) entries[id] = e;
        }
        var text = entries.ToJsonString();
        lock (Gate)
        {
            if (text != _given)
            {
                if (KilnDeclared.Provide(Name, entries) is { } why)
                {
                    // Retry on each lookup, but report a repeated refusal only once. The staged values belong to older presets.
                    if (why != _lastRefusal)
                        RulesRuntime.Log(LogLevel.Warn, $"{Name} rejected the preset list. Registry edits are skipped for all presets. {why}");
                    _lastRefusal = why;
                    return null;
                }
                _watch ??= KilnDeclared.Watch(Name, v => _values = v);
                _values = KilnDeclared.Values(Name);
                _given = text;
            }
            _lastRefusal = null;
            return _values;
        }
    }
}
