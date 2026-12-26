// SPDX-License-Identifier: MIT
#pragma warning disable KILNX031 // Kiln's registries are experimental: Kiln.Admin follows them release by release
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kiln.Registry;

namespace Kiln.Admin;

/// <summary>Kept registry edits (docs/kiln/launcher/admin-protocol.md "Item edits and progression rules"): item stat edits
/// by the items registry's own field names, and the progression rules (level cap and skill points per level from the
/// balance registry, the skill unlock cost as a Kiln.Rules rule for everyone). Kept in
/// <c>kiln/data/kiln-admin/registry-edits.json</c>; Kiln.Admin writes the same edits as a data pack's registry section in
/// its own folder (<c>content/registry-edits.json</c>), which Kiln's registry stage reads at every start (fields that
/// apply at a restart included), and applies a field that applies now or at world load at once too, as a live registry
/// change. Kiln.Admin itself has no OnRegistry: a server without edits keeps its lazy registry start.</summary>
internal static partial class Ops
{
    internal const string RegistryEditsFile = "registry-edits.json";
    internal const string RegistryEditsPack = "registry-edits.json";  // in <Kiln.Admin's folder>/content/
    private const int MaxItemEdits = 512;

    /// <summary>Kiln.Admin's own mod folder (kiln/mods/kiln-admin), set at load.</summary>
    internal static string ModDirectory { get; set; } = "";

    /// <summary>The kept edits.</summary>
    internal sealed class RegistryEdits
    {
        public int Format { get; set; } = 1;
        public List<ItemEdit> Items { get; set; } = [];
        public int? LevelCap { get; set; }
        public int? SkillPointsPerLevel { get; set; }
        public double? SkillCost { get; set; }
    }

    /// <summary>One item field: the item's Kiln id, the field's path in the items registry, the value as in a data pack.</summary>
    internal sealed record ItemEdit(string Item, string Field, JsonNode? Value);

    private static readonly JsonSerializerOptions EditsJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
    };

    private static RegistryEdits _edits = new();
    private static readonly Dictionary<(string Item, string Field), IDisposable> LiveEdits = [];  // RegistryChange handles
    private static IDisposable? _skillCostRule;  // Kiln.Rules' RuleSet for everyone
    // the item fields this start's registry stage read from the pack: their values stay until the next start
    private static readonly HashSet<(string Item, string Field)> StartEdits = [];
    private static Logger? _editsLog;

    internal static bool RegisterItemEditsSafe(Bridge bridge, Logger log)
    {
        try
        {
            return RegisterItemEdits(bridge, log);
        }
        catch (Exception e) when (e is FileNotFoundException or FileLoadException or TypeLoadException or MissingMethodException)
        {
            log.Info($"item edit and progression rule ops off: Kiln.Registry or Kiln.Rules is not available ({e.GetType().Name})");
            return false;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool RegisterItemEdits(Bridge bridge, Logger log)
    {
        _editsLog = log;
        LiveEdits.Clear();
        StartEdits.Clear();
        _skillCostRule = null;
        _edits = LoadEdits(log);
        // a pack that was there as the kept edits say is the one the start read
        if (SyncPack(log, atLoad: true)) foreach (var i in _edits.Items) StartEdits.Add((i.Item, i.Field));
        ApplySkillCost(log);

        // {} -> [{item, field, value, applies}]
        bridge.Register("item_edits_list", _ => ItemEditsJson());
        // {item, field, value} -> {item, field, value, applies, live, edits}
        bridge.Register("item_edits_set", req =>
        {
            var item = ItemIdOf(req);
            var (field, spec, path) = ItemFieldOf(req);
            var value = EditValue(spec, path, req["value"]);
            var edits = _edits.Items.Where(e => !(e.Item == item && e.Field == field)).ToList();
            if (edits.Count >= MaxItemEdits) throw new AdminError($"at most {MaxItemEdits} item edits");
            edits.Add(new ItemEdit(item, field, value));
            var before = _edits.Items;
            _edits.Items = [.. edits.OrderBy(e => e.Item, StringComparer.Ordinal).ThenBy(e => e.Field, StringComparer.Ordinal)];
            SaveEdits(() => _edits.Items = before);
            log.Info($"kiln-admin: item edit {item} {field} = {value?.ToJsonString()} ({AppliesName(spec.Applies)})");
            var live = spec.Applies == RegistryApplies.Restart ? null : LiveItemEdit(item, field, path, value);
            return new JsonObject
            {
                ["item"] = item, ["field"] = field, ["value"] = value?.DeepClone(), ["applies"] = AppliesName(spec.Applies),
                ["live"] = live, ["edits"] = ItemEditsJson(),
            };
        });
        // {item, field} -> {removed, applies, live, edits}
        bridge.Register("item_edits_remove", req =>
        {
            var item = ItemIdOf(req);
            var (field, spec, _) = ItemFieldOf(req);
            var before = _edits.Items.ToList();
            var n = _edits.Items.RemoveAll(e => e.Item == item && e.Field == field);
            if (n == 0) throw new AdminError($"no edit of {item} {field}");
            SaveEdits(() => _edits.Items = before);
            log.Info($"kiln-admin: item edit {item} {field} removed ({AppliesName(spec.Applies)})");
            JsonObject? live = null;
            if (LiveEdits.Remove((item, field), out var change)) live = RevertLive(change);
            return new JsonObject
            {
                ["removed"] = true, ["item"] = item, ["field"] = field, ["applies"] = AppliesName(spec.Applies),
                // a start-time value stays until the next start (the registry stage read the pack then): a live revert
                // goes back to it, not to the game's value
                ["live"] = live, ["untilRestart"] = spec.Applies == RegistryApplies.Restart || StartEdits.Contains((item, field)),
                ["edits"] = ItemEditsJson(),
            };
        });
        // {item?} -> the items registry's editable single-value fields [{field, type, applies, min, max, values?, unit?}]
        bridge.Register("item_edit_fields", _ => new JsonArray([.. EditableItemFields().Select(f => (JsonNode)FieldSpecJson(f.Spec, f.Path))]));

        // {} -> {levelCap, skillPointsPerLevel, skillCost, applies{...}, limits{...}}
        bridge.Register("progression_rules_get", _ => ProgressionRulesJson());
        // {levelCap? (null clears), skillPointsPerLevel? (null clears), skillCost?: 1 | 0.5 | 0} -> as progression_rules_get
        bridge.Register("progression_rules_set", req =>
        {
            var e = _edits;
            int? cap = e.LevelCap, points = e.SkillPointsPerLevel;
            var cost = e.SkillCost;
            if (req.ContainsKey("levelCap")) cap = BalanceInt(req, "levelCap", 1, 1000);
            if (req.ContainsKey("skillPointsPerLevel")) points = BalanceInt(req, "skillPointsPerLevel", 0, 100);
            if (req.ContainsKey("skillCost"))
            {
                if (req["skillCost"] is not JsonValue v || !v.TryGetValue<double>(out var c) || (c != 1 && c != 0.5 && c != 0))
                    throw new AdminError("skillCost is 1 (the game's price), 0.5 (half) or 0 (free)");
                cost = c == 1 ? null : c;
            }
            if (!req.ContainsKey("levelCap") && !req.ContainsKey("skillPointsPerLevel") && !req.ContainsKey("skillCost"))
                throw new AdminError("give levelCap, skillPointsPerLevel or skillCost");
            var changed = (cap, points, cost) != (e.LevelCap, e.SkillPointsPerLevel, e.SkillCost);
            var before = (e.LevelCap, e.SkillPointsPerLevel, e.SkillCost);
            e.LevelCap = cap;
            e.SkillPointsPerLevel = points;
            e.SkillCost = cost;
            if (changed)
            {
                SaveEdits(() => (e.LevelCap, e.SkillPointsPerLevel, e.SkillCost) = before);
                log.Info($"kiln-admin: progression rules: level cap {cap?.ToString() ?? "the game's"}, skill points per level " +
                         $"{points?.ToString() ?? "the game's"} (both at the next restart), skill unlock cost {(cost is { } x ? $"x{x}" : "the game's")} (now)");
                ApplySkillCost(log);
            }
            return ProgressionRulesJson();
        });
        log.Info($"item edit and progression rule ops are on ({_edits.Items.Count} item edit(s) kept)");
        return true;
    }

    // ------------------------------------------------------------------------------------------------ the store --

    private static string EditsPath => Path.Combine(DataDirectory, RegistryEditsFile);

    private static RegistryEdits LoadEdits(Logger log)
    {
        try
        {
            if (!File.Exists(EditsPath)) return new RegistryEdits();
            var e = JsonSerializer.Deserialize<RegistryEdits>(File.ReadAllText(EditsPath), EditsJson) ?? new RegistryEdits();
            if (e.Format != 1) throw new JsonException($"format {e.Format} is not 1");
            // drop what this Kiln cannot take (a field gone from the schema): kept in the file until the next change
            e.Items = [.. e.Items.Where(i => i.Item is { Length: > 0 } && RegistrySchema.Find("items." + i.Field) is not null).Take(MaxItemEdits)];
            return e;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            log.Warn($"{EditsPath}: {ex.Message}; no edits are applied until it is fixed or a new edit replaces it");
            return new RegistryEdits();
        }
    }

    // undo: puts the in-memory edits back when the kept file can't be written, so the op fails having changed nothing
    // (nothing is live yet then: each op applies its live change after this)
    private static void SaveEdits(Action undo)
    {
        try
        {
            Bridge.WriteAtomic(EditsPath, JsonSerializer.Serialize(_edits, EditsJson));
        }
        catch
        {
            undo();
            throw;
        }
        SyncPack(_editsLog, atLoad: false);
    }

    /// <summary>The data pack the registry stage reads at start: the kept edits as a registry section, in its <c>final</c>
    /// stage, so an admin's edit wins over every mod's <c>alter</c> of the same field whatever the load order (Kiln.Admin
    /// loads early: in <c>alter</c>, any later mod's edit replaced it at every start while the panel listed it as kept). A
    /// later mod's own <c>final</c> and <c>Content.*</c> code still sit above it, and registry.json names them.</summary>
    internal static JsonObject PackOf(RegistryEdits e)
    {
        var edits = new JsonArray();
        foreach (var i in e.Items)
            edits.Add(new JsonObject
            {
                ["registry"] = "items", ["select"] = new JsonObject { ["id"] = i.Item }, ["field"] = i.Field, ["op"] = i.Value?.DeepClone(),
            });
        if (e.LevelCap is { } cap)
            edits.Add(new JsonObject { ["registry"] = "balance", ["select"] = new JsonObject { ["id"] = "game:balance" }, ["field"] = "levelCap", ["op"] = cap });
        if (e.SkillPointsPerLevel is { } pts)
            edits.Add(new JsonObject
            {
                ["registry"] = "balance", ["select"] = new JsonObject { ["id"] = "game:balance" }, ["field"] = "skillPointsPerLevel", ["op"] = pts,
            });
        return new JsonObject { ["registry"] = new JsonObject { ["final"] = edits } };
    }

    // Writes (or removes) the pack. At load, a pack that differs from the kept edits (a Kiln update replaced this folder)
    // is written again, and its now / world-load fields are applied live; its restart fields wait for the next start.
    // True when the pack on disk already was the kept edits (at load: the one this start's registry stage read).
    private static bool SyncPack(Logger? log, bool atLoad)
    {
        if (ModDirectory.Length == 0) return false;
        var path = Path.Combine(ModDirectory, "content", RegistryEditsPack);
        var empty = _edits.Items.Count == 0 && _edits.LevelCap is null && _edits.SkillPointsPerLevel is null;
        try
        {
            if (empty)
            {
                if (File.Exists(path)) File.Delete(path);
                return false;
            }
            var text = "// Written by Kiln.Admin from kiln/data/kiln-admin/registry-edits.json (item edits and progression rules).\n" +
                       "// Edit them in the admin panel; changes made here are overwritten.\n" + PackOf(_edits).ToJsonString(EditsJson);
            if (File.Exists(path) && File.ReadAllText(path) == text) return true;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            Bridge.WriteAtomic(path, text);
            if (!atLoad) return false;
            log?.Warn($"{path} was missing or different from the kept edits (a Kiln update?): written again; " +
                      "item fields that apply now or at world load are applied now, the level cap, skill points and other restart fields at the next start");
            foreach (var i in _edits.Items)
                if (RegistrySchema.Find("items." + i.Field) is { Applies: not RegistryApplies.Restart } spec)
                    LiveItemEdit(i.Item, i.Field, PathOf(spec), i.Value);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.Warn($"{path}: {e.Message}; the kept edits apply at the next start only once it can be written");
        }
        return false;
    }

    // ------------------------------------------------------------------------------------------------ fields -----

    private sealed record EditableField(RegistryFieldSpec Spec, PropertyInfo[] Path);

    private static List<EditableField>? _itemFields;

    /// <summary>The items registry's single-value fields with a typed setter on ItemEntry (directly or one group down).</summary>
    private static List<EditableField> EditableItemFields()
    {
        if (_itemFields is not null) return _itemFields;
        var list = new List<EditableField>();
        void Walk(Type t, PropertyInfo[] path, int depth)
        {
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                var attr = p.GetCustomAttribute<RegistryFieldAttribute>();
                if (attr is not null)
                {
                    if (p.CanWrite && p.SetMethod?.IsPublic == true && RegistrySchema.Find(attr.Field) is { ReadOnly: false } spec &&
                        spec.Type is RegistryFieldType.Int or RegistryFieldType.Float or RegistryFieldType.Bool or RegistryFieldType.Enum
                            or RegistryFieldType.Time && !spec.Field.Contains('['))
                        list.Add(new EditableField(spec, [.. path, p]));
                }
                else if (depth == 0 && !p.PropertyType.IsPrimitive && p.PropertyType.Namespace == "Kiln.Registry" && p.GetIndexParameters().Length == 0)
                {
                    Walk(p.PropertyType, [.. path, p], depth + 1);
                }
            }
        }
        Walk(typeof(ItemEntry), [], 0);
        return _itemFields = [.. list.OrderBy(f => f.Spec.Field, StringComparer.Ordinal)];
    }

    private static PropertyInfo[] PathOf(RegistryFieldSpec spec) =>
        EditableItemFields().First(f => f.Spec.Field == spec.Field).Path;

    private static JsonObject FieldSpecJson(RegistryFieldSpec s, PropertyInfo[] _)
    {
        var o = new JsonObject
        {
            ["field"] = s.Path, ["type"] = s.Type.ToString().ToLowerInvariant(), ["applies"] = AppliesName(s.Applies),
            ["min"] = s.Min, ["max"] = s.Max, ["unit"] = s.Unit, ["joinedClient"] = s.JoinedClient,
        };
        if (s.Type == RegistryFieldType.Enum) o["values"] = new JsonArray([.. s.Values.Select(v => (JsonNode)v)]);
        return o;
    }

    private static string AppliesName(RegistryApplies a) => a switch
    {
        RegistryApplies.Now => "now", RegistryApplies.WorldLoad => "worldLoad", _ => "restart",
    };

    private static string ItemIdOf(JsonObject req)
    {
        var text = req["item"] is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : throw new AdminError("item must be an item's Kiln id");
        if (!text.Contains(':')) text = "game:" + text.ToLowerInvariant();
        if (!RegistryId.TryParse(text, out var id) || id.Value!.Length > 128) throw new AdminError($"'{text}' is not a Kiln id (game:<name> or <mod>:<name>)");
        return id.Value;
    }

    private static (string Field, RegistryFieldSpec Spec, PropertyInfo[] Path) ItemFieldOf(JsonObject req)
    {
        var text = req["field"] is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : throw new AdminError("field must be an items field (maxStack, damage.cut, ...)");
        var q = text.StartsWith("items.", StringComparison.Ordinal) ? text : "items." + text;
        var f = EditableItemFields().FirstOrDefault(x => x.Spec.Field == q)
            ?? throw new AdminError(RegistrySchema.Find(q) is null ? $"items has no field '{text}'" : $"items.{text} cannot be edited here (read-only, a list or a reference)");
        return (f.Spec.Path, f.Spec, f.Path);
    }

    // The value as a data pack writes it (numbers, true/false, an enum's Kiln name, seconds), checked against the field.
    private static JsonNode EditValue(RegistryFieldSpec spec, PropertyInfo[] path, JsonNode? node)
    {
        if (node is not JsonValue v) throw new AdminError($"value of {spec.Field} must be a single value");
        switch (spec.Type)
        {
            case RegistryFieldType.Bool:
                return v.TryGetValue<bool>(out var b) ? System.Text.Json.Nodes.JsonValue.Create(b) : throw new AdminError($"{spec.Field} is true or false");
            case RegistryFieldType.Enum:
                var name = v.TryGetValue<string>(out var t) ? spec.Values.FirstOrDefault(x => string.Equals(x, t, StringComparison.OrdinalIgnoreCase)) : null;
                return name is not null ? System.Text.Json.Nodes.JsonValue.Create(name) : throw new AdminError($"{spec.Field} is one of {string.Join(", ", spec.Values)}");
            default:
                if (!v.TryGetValue<double>(out var d) || !double.IsFinite(d)) throw new AdminError($"{spec.Field} must be a number");
                if (spec.Type == RegistryFieldType.Int && (d != Math.Floor(d) || Math.Abs(d) > int.MaxValue)) throw new AdminError($"{spec.Field} is a whole number");
                if (spec.Min is { } min && d < min) throw new AdminError($"{spec.Field} is at least {min.ToString(CultureInfo.InvariantCulture)}");
                if (spec.Max is { } max && d > max) throw new AdminError($"{spec.Field} is at most {max.ToString(CultureInfo.InvariantCulture)}");
                _ = path;
                return spec.Type == RegistryFieldType.Int ? System.Text.Json.Nodes.JsonValue.Create((long)d) : System.Text.Json.Nodes.JsonValue.Create(d);
        }
    }

    /// <summary>The kept value as the typed registry property takes it (a number kept as a whole number reads as one).</summary>
    internal static object ClrValue(Type t, RegistryFieldSpec spec, JsonNode? value)
    {
        var v = (JsonValue)value!;
        if (t == typeof(bool)) return v.GetValue<bool>();
        if (t.IsEnum) return Enum.ToObject(t, spec.Values.ToList().FindIndex(x => x == v.GetValue<string>()));
        // the value may hold a long (set from an op) or a double (read back from the file): through its JSON text
        var d = double.Parse(v.ToJsonString(), CultureInfo.InvariantCulture);
        if (t == typeof(TimeSpan)) return TimeSpan.FromSeconds(d);
        if (t == typeof(int)) return checked((int)d);
        if (t == typeof(long)) return (long)d;
        if (t == typeof(float)) return (float)d;
        return d;
    }

    // A field that applies now or at world load, at once: one live registry change per item field (a later set replaces it).
    private static JsonObject LiveItemEdit(string item, string field, PropertyInfo[] path, JsonNode? value)
    {
        if (LiveEdits.Remove((item, field), out var old)) RevertLive(old);
        if (!Kiln.Registry.Registry.Available)
            return new JsonObject { ["applied"] = false, ["reason"] = "the registry is not ready here: the edit applies at the next start" };
        try
        {
            var spec = RegistrySchema.Find("items." + field)!;
            var change = Kiln.Registry.Registry.Change(view =>
            {
                object target = view.Items[item];
                for (var i = 0; i < path.Length - 1; i++) target = path[i].GetValue(target)!;
                var leaf = path[^1];
                leaf.SetValue(target, ClrValue(leaf.PropertyType, spec, value));
            });
            LiveEdits[(item, field)] = new LiveChange(change);
            var r = change.Result;
            return new JsonObject { ["applied"] = r.Ok, ["outcome"] = r.Outcome.ToString(), ["reason"] = r.Reason };
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException or TargetInvocationException)
        {
            var why = (e as TargetInvocationException)?.InnerException?.Message ?? e.Message;
            return new JsonObject { ["applied"] = false, ["reason"] = why + " (the edit is kept and applies at the next start)" };
        }
    }

    private sealed class LiveChange(Kiln.Registry.RegistryChange change) : IDisposable
    {
        public Kiln.Registry.RegistryChange Change => change;
        public void Dispose() => change.Revert();
    }

    private static JsonObject RevertLive(IDisposable handle)
    {
        try
        {
            var r = ((LiveChange)handle).Change.Revert();
            return new JsonObject { ["reverted"] = r.Ok, ["outcome"] = r.Outcome.ToString(), ["reason"] = r.Reason };
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            return new JsonObject { ["reverted"] = false, ["reason"] = e.Message };
        }
    }

    private static JsonArray ItemEditsJson() => new([.. _edits.Items.Select(e => (JsonNode)new JsonObject
    {
        ["item"] = e.Item, ["field"] = e.Field, ["value"] = e.Value?.DeepClone(),
        ["applies"] = RegistrySchema.Find("items." + e.Field) is { } s ? AppliesName(s.Applies) : "restart",
    })]);

    // ------------------------------------------------------------------------------------------------ progression -

    private static int? BalanceInt(JsonObject req, string key, int lo, int hi)
    {
        if (req[key] is null) return null;  // null: back to the game's value
        var spec = RegistrySchema.Find("balance." + key);
        var min = Math.Max(lo, spec?.Min is { } a ? (int)Math.Ceiling(a) : lo);
        var max = Math.Min(hi, spec?.Max is { } b ? (int)Math.Floor(b) : hi);
        if (req[key] is not JsonValue v || !v.TryGetValue<double>(out var d) || d != Math.Floor(d) || d < min || d > max)
            throw new AdminError($"{key} is a whole number {min} to {max}, or null for the game's");
        return (int)d;
    }

    private static JsonObject ProgressionRulesJson()
    {
        var e = _edits;
        JsonNode? game = null;
        try
        {
            if (Kiln.Registry.Registry.Available)
            {
                int cap = 0, pts = 0;
                Kiln.Registry.Registry.Read(view =>
                {
                    cap = view.Balance.LevelCap;
                    pts = view.Balance.SkillPointsPerLevel;
                });
                game = new JsonObject { ["levelCap"] = cap, ["skillPointsPerLevel"] = pts };
            }
        }
        catch (Exception ex) when (ex is KilnUnavailableException or InvalidOperationException or ArgumentException)
        {
            game = null;
        }
        return new JsonObject
        {
            ["levelCap"] = e.LevelCap, ["skillPointsPerLevel"] = e.SkillPointsPerLevel, ["skillCost"] = e.SkillCost ?? 1,
            ["applies"] = new JsonObject { ["levelCap"] = "restart", ["skillPointsPerLevel"] = "restart", ["skillCost"] = "now" },
            // what this start runs with (the level cap and points read at start)
            ["running"] = game,
            ["skillCostNote"] = "a player's game needs Kiln 0.2.0-dev.31.33 or later for its skill screen to allow the cheaper unlocks; " +
                                "a game without Kiln may show \"not enough points\" and not send them",
        };
    }

    // The skill unlock cost for everyone: one Kiln.Rules rule set (kiln-admin:progression) while it is not the game's.
    private static void ApplySkillCost(Logger log)
    {
        try
        {
            SkillCostRule(_edits.SkillCost);
        }
        catch (Exception e) when (e is FileNotFoundException or FileLoadException or TypeLoadException or MissingMethodException)
        {
            if (_edits.SkillCost is not null) log.Warn($"the skill unlock cost rule needs Kiln.Rules ({e.GetType().Name}): not applied");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SkillCostRule(double? cost)
    {
        if (_skillCostRule is RuleSet { Active: true } set && cost is { } same && set.Rules.SkillCost == same) return;
        _skillCostRule?.Dispose();
        _skillCostRule = cost is { } c ? Kiln.Rules.Apply(RuleScope.Everyone, new PlayerRules { SkillCost = c }, label: "kiln-admin:progression") : null;
    }
}
