// SPDX-License-Identifier: MIT
// The engine behind Affixes (dev.27).
//
// Definitions: affixes and pools by "mod:name", gone when their mod unloads (the rolls on items stay). They are blocks:
// the block compiler registers them here (AffixCompiler.cs), whichever route defined them (Blocks.Define, blocks/*.json,
// Affixes.Define/DefinePool/Load), so the id is "mod:name" in every route.
// Storage: one item data key of Kiln's own (owner "kiln-affixes", key "affixes", synced to players near the item): the
// item's rolls as { "Rolls": [ { "Id", "Name", "Stat", "Tier", "Value" } ] }.
// Effect: a pass about twice a second derives, for every player, the stat changes of what is worn and in hand, and makes
// what Kiln holds on the player equal to it. One stat change is one instance of a Kiln Impact program on the game's
// generic impact entity: applyAttributeValue(attribute, op, value) on the player in its code, the matching
// revertApplyAttributeValue in its shutdown code, which the game runs when the entity is destroyed. That is the pair the
// game's own buffs use (docs/re/impact.md), with the attribute, the op and the value as config values of the instance,
// so two programs (whole numbers and shares) serve every stat and every value.
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Kiln;

/// <summary>The rolls of one item, as they are stored and sent. Stored data is not trusted (a save edited by hand,
/// another version's bytes): <see cref="AffixDataConverter"/> reads every shape, keeps what reads as rolls and says what
/// did not (<see cref="Problem"/>), and writes a value it read back exactly as it was.</summary>
[JsonConverter(typeof(AffixDataConverter))]
internal sealed class AffixData
{
    public List<AffixRoll> Rolls { get; set; } = [];

    /// <summary>What of the stored JSON did not read as rolls, said once per item by the pass; null: all of it did.</summary>
    public string? Problem { get; set; }

    /// <summary>The stored JSON this value was read from: written back as it is (a save keeps the bytes it found).</summary>
    public string? Raw { get; set; }
}

/// <summary>{ "Rolls": [ { "Id", "Name", "Stat", "Tier", "Value" } ] }, read leniently: a value that is not an object,
/// Rolls that are null or not a list, an entry that is null or not an object, without an id, a second entry of one id,
/// a field of another type, or text that is no text (half a surrogate pair written as an escape): the entry (or the
/// whole value) is left out and named in <see cref="AffixData.Problem"/>. A stored <c>null</c> is read here too. Never
/// throws for what a JSON value holds: the store reads every item's slot before the pass sees one, so an exception here
/// would stop the pass for everybody. Writes what Kiln wrote before this reader existed, byte for byte.</summary>
internal sealed class AffixDataConverter : JsonConverter<AffixData>
{
    // a stored null comes here as well (else the store makes an empty value without Raw and writes {"Rolls":[]} back)
    public override bool HandleNull => true;

    public override AffixData Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
    {
        using var doc = JsonDocument.ParseValue(ref r);
        var root = doc.RootElement;
        var data = new AffixData { Raw = root.GetRawText() };
        var problems = new List<string>();
        try
        {
            if (root.ValueKind != JsonValueKind.Object) problems.Add($"the value is {Shape(root)}, not an object with Rolls");
            else if (!root.TryGetProperty("Rolls", out var rolls) || rolls.ValueKind != JsonValueKind.Array) problems.Add($"Rolls is {(rolls.ValueKind == JsonValueKind.Undefined ? "missing" : Shape(rolls))}, not a list");
            else
            {
                var n = 0;
                foreach (var e in rolls.EnumerateArray())
                {
                    n++;
                    try
                    {
                        if (e.ValueKind != JsonValueKind.Object) { problems.Add($"roll {n} is {Shape(e)}"); continue; }
                        if (!Text(e, "Id", out var id) || string.IsNullOrEmpty(id)) { problems.Add($"roll {n} has no id"); continue; }
                        if (data.Rolls.Any(x => x.Id == id)) { problems.Add($"{id} is there twice (the first counts)"); continue; }
                        if (!Text(e, "Name", out var name) || !Text(e, "Stat", out var stat) || !Number(e, "Tier", out var tier) || tier != Math.Floor(tier) || Math.Abs(tier) > int.MaxValue
                            || !e.TryGetProperty("Value", out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out var value) || !double.IsFinite(value))
                        {
                            problems.Add($"roll {n} ({id}) has a field that is not what a roll holds");
                            continue;
                        }
                        data.Rolls.Add(new AffixRoll { Id = id, Name = name ?? "", Stat = stat ?? "", Tier = (int)tier, Value = value });
                    }
                    catch (Exception x)
                    {
                        // text that cannot be read as text (a lone surrogate escape) throws from the element, not from the parse
                        problems.Add($"roll {n} could not be read ({x.GetType().Name})");
                    }
                }
            }
        }
        catch (Exception x)
        {
            data.Rolls.Clear();
            problems.Add($"the value could not be read ({x.GetType().Name})");
        }
        data.Problem = problems.Count == 0 ? null : string.Join("; ", problems);
        return data;
    }

    // a string field, or none (null in the result); false: one of another type
    private static bool Text(JsonElement e, string name, out string? text)
    {
        text = null;
        if (!e.TryGetProperty(name, out var p) || p.ValueKind == JsonValueKind.Null) return true;
        if (p.ValueKind != JsonValueKind.String) return false;
        text = p.GetString();
        return true;
    }

    // a number field, or none (0); false: one of another type
    private static bool Number(JsonElement e, string name, out double number)
    {
        number = 0;
        if (!e.TryGetProperty(name, out var p)) return true;
        return p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out number);
    }

    private static string Shape(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Array => "a list", JsonValueKind.String => "a string", JsonValueKind.Number => "a number", JsonValueKind.Object => "an object", _ => e.GetRawText(),
    };

    public override void Write(Utf8JsonWriter w, AffixData v, JsonSerializerOptions o)
    {
        if (v is null)
        {
            w.WriteNullValue();
            return;
        }
        if (v.Raw is { } raw)
        {
            w.WriteRawValue(raw, skipInputValidation: true);
            return;
        }
        // what the serializer wrote for AffixData before this converter: PascalCase, these five fields in this order
        w.WriteStartObject();
        w.WritePropertyName("Rolls");
        w.WriteStartArray();
        foreach (var a in v.Rolls)
        {
            w.WriteStartObject();
            w.WriteString("Id", a.Id);
            w.WriteString("Name", a.Name);
            w.WriteString("Stat", a.Stat);
            w.WriteNumber("Tier", a.Tier);
            w.WriteNumber("Value", a.Value);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteEndObject();
    }
}

internal sealed class AffixRoll
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Stat { get; set; } = "";
    public int Tier { get; set; }
    public double Value { get; set; }
}

internal sealed record AffixDef(string Id, string Mod, AffixHandle Handle, AffixBlock Block);

internal sealed record PoolDef(string Id, string Mod, AffixPoolHandle Handle, AffixPoolBlock Block, IReadOnlyList<(string Affix, double Weight)> Entries);

internal static partial class AffixRuntime
{
    internal const int PollEverySteps = 10, CapsEverySteps = 25, ProbeTimeoutSteps = 50;
    internal const uint ProbeTag = 0xAF1C0001;
    private const uint ProgramType = 0xd4922d88;

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,63}$")]
    private static partial Regex NameRule();

    private static readonly JsonSerializerOptions FileJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private sealed class FileModel
    {
        public int Format { get; set; }
        public Dictionary<string, AffixBlock>? Affixes { get; set; }
        public Dictionary<string, AffixPoolBlock>? Pools { get; set; }
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<string, AffixDef> Defs = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, PoolDef> Pools = new(StringComparer.Ordinal);
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    private static ModContext? _owner;
    private static bool _started;

    /// <summary>How near an item's holder a player's game gets its rolls, in metres: a chest one stands at, a player one meets.</summary>
    internal const double SyncRadius = 16;

    // ------------------------------------------------------------------------------------------- definitions ----

    /// <summary>The check of a definition (<see cref="Affixes.Define"/>, <see cref="Affixes.DefinePool"/>,
    /// <see cref="Affixes.Load"/>): true for a late call with the gone mod on the thread, a boot-time author's code after its
    /// OnBoot (<paramref name="late"/> that mod; logged once, before the tick check): the member defines nothing and answers an
    /// inert handle (<see cref="Inert"/>). It defined in 33.23, so a throw would be new (DECISIONS 1.0, "Late calls never get a
    /// new throw on a thread"). With no mod on the thread under a gone mod's flow (a thread, a timer or an await of a mod that
    /// unloaded, which threw in 33.23 as well) it throws that the mod has unloaded. Otherwise false after the 33.23 checks: the
    /// tick thread and a mod's code. The retired instance's own call (Kiln running the mod's code as it unloads) is not late
    /// here: it goes on as in 33.23, to the definition and Blocks.Define's "must be called from live mod code" (DECISIONS 1.0,
    /// "the retired instance keeps its 33.23 throw everywhere").</summary>
    internal static bool LateDefinition(string api, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ModContext? late)
    {
        if (!ModContext.TryCallerOrRetired(api, out late))
            return late is not null ? true : throw new InvalidOperationException($"{api}: the mod has unloaded; it is called by code of the mod that outlived it (a thread, a timer or an await)");
        Services.RequireTickThread(api);
        if (late is null) throw new InvalidOperationException($"{api} must be called from a mod's code (OnLoad or its handlers)");
        late = null;
        return false;
    }

    /// <summary>Blocks.Define's check for an affix or a pool: the inert handle <see cref="Affixes.Define"/> and
    /// <see cref="Affixes.DefinePool"/> answer the same caller (a boot-time author's code after its OnBoot), so the two routes
    /// to one affix agree (DECISIONS 1.0, 12-21 1:53 PM); null for every other caller, whom Blocks.Define's own checks answer as
    /// in 33.23 (the retired instance's own call and no mod on the thread: "must be called from live mod code"). The whole
    /// call does nothing then, ledger included, as Affixes.Define's does: an affix makes nothing in the game, so its
    /// registration and the mod's ledger are all a definition is.</summary>
    internal static BlockHandle? LateBlock(string name, IBlock block) =>
        block is AffixBlock or AffixPoolBlock && !ModContext.TryCallerOrRetired("Blocks.Define", out var late) && late is not null
            ? Inert(late, name, block)
            : null;

    /// <summary>The answer of a late definition: a handle of nothing defined, kept nowhere (<see cref="Affixes.Find"/> and
    /// <see cref="Blocks.Find"/> find none), that remembers its gone mod weakly for the line its members log. Its members never
    /// throw (DECISIONS 1.0, "inert handles never throw"): <see cref="Affixes.Roll"/> of such a pool answers not Ok
    /// (<see cref="InertRoll"/>).</summary>
    internal static BlockHandle Inert(ModContext late, string? name, IBlock block) => block switch
    {
        AffixBlock a => new AffixHandle(late.Info.Id, name ?? "", a) { LateOf = new(late) },
        AffixPoolBlock p => new AffixPoolHandle(late.Info.Id, name ?? "", p) { LateOf = new(late) },
        _ => throw new ArgumentException("an affix or an affix pool", nameof(block)),
    };

    /// <summary>A roll of a pool of nothing defined (<see cref="Inert"/>): nothing is read, rolled or written, whoever calls and
    /// on whichever thread; logged once per mod (the gone one) as its late call. Not Ok: the mod has unloaded, the pool was not
    /// defined. <see cref="AffixResult.Affixes"/> is empty, as the item was not read.</summary>
    internal static AffixResult InertRoll(ItemInstanceRef item, AffixPoolHandle pool)
    {
        ModContext.LateCall("Affixes.Roll", pool.LateOf!.TryGetTarget(out var late) ? late : null);
        return new AffixResult(item, [], $"affix pool {pool.Id} was not defined: the mod has unloaded (a late DefinePool defines nothing)");
    }

    /// <summary>"name" of the calling mod as "mod:name"; "mod:name" as it is.</summary>
    internal static string Qualify(string name) =>
        name.Contains(':') ? name : ModContext.CurrentMod is { } mod ? $"{mod.Info.Id}:{name}" : name;

    internal static AffixDef? FindAffix(string id)
    {
        lock (Gate) return Defs.GetValueOrDefault(id);
    }

    internal static PoolDef? FindPool(string id)
    {
        lock (Gate) return Pools.GetValueOrDefault(id);
    }

    private static void Watch(ModContext mod)
    {
        lock (Gate)
            if (!Watched.Add(mod)) return;
        // refused when the mod is gone: nothing is subscribed on it (it would never run); its blocks' reset forgets what it
        // defined (Forget)
        if (!mod.TryOnRetiring(() =>
        {
            var id = mod.Info.Id;
            lock (Gate)
            {
                Watched.Remove(mod);
                foreach (var k in Defs.Where(d => d.Value.Mod == id).Select(d => d.Key).ToArray()) Defs.Remove(k);
                foreach (var k in Pools.Where(d => d.Value.Mod == id).Select(d => d.Key).ToArray()) Pools.Remove(k);
            }
            _dirty = true;  // its affixes stop acting at the next pass
        }))
            lock (Gate) Watched.Remove(mod);
    }

    /// <summary>The live instance of the mod that defined something: its unload takes the mod's definitions. A data file
    /// compiled on Kiln's own tick finds it by the mod's id; with none (a test, a mod whose blocks are reset first) the
    /// mod's blocks' reset forgets them (<see cref="Forget"/>).</summary>
    private static void WatchOwner(string mod)
    {
        var live = ModContext.CurrentMod is { } c && c.Info.Id == mod ? c : Mods.Get(mod)?.Info is { } info ? ModContext.FindLive(info) : null;
        if (live != null) Watch(live);
    }

    /// <summary>A mod's blocks were reset (it reloads, or unloaded): its affixes and pools go, as at its unload.</summary>
    internal static void Forget(string mod)
    {
        lock (Gate)
        {
            foreach (var k in Defs.Where(d => d.Value.Mod == mod).Select(d => d.Key).ToArray()) Defs.Remove(k);
            foreach (var k in Pools.Where(d => d.Value.Mod == mod).Select(d => d.Key).ToArray()) Pools.Remove(k);
        }
        _dirty = true;
    }

    /// <summary>An affix block compiled (Compiler.DefineAffix): it is the mod's affix by its id from now on, whichever route
    /// defined it. The same id again replaces the earlier one.</summary>
    internal static void Register(AffixHandle handle)
    {
        WatchOwner(handle.Mod);
        lock (Gate) Defs[handle.Id] = new AffixDef(handle.Id, handle.Mod, handle, handle.Block);
        EnsureStarted();
        _dirty = true;
    }

    /// <summary>A pool block compiled, with its entries resolved to affix ids.</summary>
    internal static void Register(AffixPoolHandle handle, IReadOnlyList<(string Affix, double Weight)> entries)
    {
        WatchOwner(handle.Mod);
        lock (Gate) Pools[handle.Id] = new PoolDef(handle.Id, handle.Mod, handle, handle.Block, entries);
        EnsureStarted();
    }

    /// <summary>An affix's or a pool's name: stricter than a block's, as it is half of the id rolls keep.</summary>
    internal static void CheckName(string what, string name)
    {
        if (name is null || !NameRule().IsMatch(name)) throw new BlockError(what, null, "a name is lower-case letters, digits, '-' and '_', at most 64, starting with a letter or digit");
    }

    /// <summary>What is wrong with an affix, by field: <see cref="BlockError"/>.</summary>
    internal static void CheckAffix(string what, AffixBlock block)
    {
        if (string.IsNullOrWhiteSpace(block.Name) || block.Name.Length > 64) throw new BlockError(what, "name", "the display name is 1 to 64 characters");
        if (block.Stat is null) throw new BlockError(what, "stat", "an affix changes a stat");
        if (block.Group is { } g && (g.Length == 0 || g.Length > 64)) throw new BlockError(what, "group", "a group is 1 to 64 characters");
        if (block.Tiers is not { Count: >= 1 and <= 16 }) throw new BlockError(what, "tiers", "an affix has 1 to 16 tiers");
        for (var i = 0; i < block.Tiers.Count; i++)
        {
            var t = block.Tiers[i] ?? throw new BlockError(what, $"tiers[{i}]", "a tier is missing");
            var at = $"tiers[{i}]";
            if (!double.IsFinite(t.Min) || !double.IsFinite(t.Max)) throw new BlockError(what, at, "min and max are numbers");
            if (Math.Abs(t.Min) > MaxValue || Math.Abs(t.Max) > MaxValue) throw new BlockError(what, at, $"{t.Min} to {t.Max}: a value is at most {MaxValue:0} either way");
            if (t.Min == 0 || t.Max == 0 || Math.Sign(t.Min) != Math.Sign(t.Max)) throw new BlockError(what, at, $"{t.Min} to {t.Max}: a range never holds 0 (0 changes nothing) and keeps one sign");
            if (t.Max < t.Min) throw new BlockError(what, $"{at}.max", $"{t.Max} is less than min {t.Min}");
            if (block.Stat.Whole && (t.Min != Math.Floor(t.Min) || t.Max != Math.Floor(t.Max))) throw new BlockError(what, at, $"{block.Stat.Key} takes whole numbers");
            if (t.Step is { } step && (!double.IsFinite(step) || step <= 0 || (block.Stat.Whole && step != Math.Floor(step)))) throw new BlockError(what, $"{at}.step", $"{step}: a step is more than 0{(block.Stat.Whole ? ", and whole for this stat" : "")}");
            if (!double.IsFinite(t.Weight) || t.Weight < 0) throw new BlockError(what, $"{at}.weight", $"{t.Weight}: a weight is 0 or more");
            if (t.MinItemLevel < 0) throw new BlockError(what, $"{at}.minItemLevel", $"{t.MinItemLevel}: an item level is 0 or more");
        }
        if (block.Tiers.All(t => t.Weight <= 0)) throw new BlockError(what, "tiers", "no tier has a weight above 0: nothing could roll");
        if (!block.Tiers.Any(t => t.MinItemLevel == 0 && t.Weight > 0))
            throw new BlockError(what, "tiers", "no tier with a weight above 0 rolls at every item level: give one such tier minItemLevel 0, so the affix can roll on any item of its pool");
    }

    /// <summary>What is wrong with a pool, by field; its entries as affix ids with their weights. <paramref name="resolve"/>
    /// finds an entry's affix (as written, and the field) the way the block route does: null when it is not defined.</summary>
    internal static List<(string Affix, double Weight)> CheckPool(string what, string mod, AffixPoolBlock block, Func<string, string, AffixHandle?> resolve)
    {
        if (block.Affixes is not { Count: >= 1 and <= 256 }) throw new BlockError(what, "affixes", "a pool has 1 to 256 affixes");
        if (block.Min < 0 || block.Min > Affixes.MaxPerItem) throw new BlockError(what, "min", $"{block.Min}: 0 to {Affixes.MaxPerItem}");
        if (block.Max < block.Min || block.Max > Affixes.MaxPerItem) throw new BlockError(what, "max", $"{block.Max}: at least min ({block.Min}), at most {Affixes.MaxPerItem}");
        if (block.Items is { Count: 0 }) throw new BlockError(what, "items", "lists no item: name at least one, or leave it out for any item");
        var entries = new List<(string, double)>();
        var groups = new List<AffixBlock>();
        for (var i = 0; i < block.Affixes.Count; i++)
        {
            var e = block.Affixes[i] ?? throw new BlockError(what, $"affixes[{i}]", "an entry is missing");
            if (string.IsNullOrWhiteSpace(e.Affix)) throw new BlockError(what, $"affixes[{i}].affix", "an entry names an affix");
            var id = e.Affix.Contains(':') ? e.Affix : $"{mod}:{e.Affix}";
            var def = resolve(e.Affix, $"affixes[{i}].affix")
                      ?? throw new BlockError(what, $"affixes[{i}].affix", $"no affix \"{id}\" is defined (define the affixes before the pool in code, or in a blocks/*.json file of this mod; is the other mod loaded before this one?)");
            if (!double.IsFinite(e.Weight) || e.Weight < 0) throw new BlockError(what, $"affixes[{i}].weight", $"{e.Weight}: a weight is 0 or more");
            if (entries.Any(x => x.Item1 == def.Id)) throw new BlockError(what, $"affixes[{i}].affix", $"\"{def.Id}\" is in the pool twice");
            entries.Add((def.Id, e.Weight));
            if (e.Weight > 0) groups.Add(def.Block);
        }
        if (entries.All(e => e.Item2 <= 0)) throw new BlockError(what, "affixes", "no entry has a weight above 0: nothing could roll");
        var most = MostDifferent(groups);
        if (block.Min > most)
            throw new BlockError(what, "min", $"{block.Min}: the pool can give at most {most} different affixes (entries with a weight above 0, one per group), so a roll could never reach its minimum");
        return entries;
    }

    /// <summary>How many different affixes one roll can give at most from these: one per group, every one without a group.</summary>
    private static int MostDifferent(IEnumerable<AffixBlock> defs)
    {
        var groups = new HashSet<string>(StringComparer.Ordinal);
        var n = 0;
        foreach (var d in defs)
            if (d.Group is not { } g || groups.Add(g)) n++;
        return n;
    }

    /// <summary><see cref="Affixes.Load"/>: the file's own format (unchanged), each affix and pool defined as a block of the
    /// calling mod, the affixes first.</summary>
    internal static AffixFile Load(string json)
    {
        FileModel file;
        try
        {
            file = JsonSerializer.Deserialize<FileModel>(json, FileJson) ?? throw new JsonException("the file is empty");
        }
        catch (JsonException e)
        {
            throw new BlockError("affix file", e.Path, e.Message);
        }
        if (file.Format != 1) throw new BlockError("affix file", "format", $"{file.Format}: this Kiln reads format 1");
        var affixes = (file.Affixes ?? []).Select(a => DefineAffix(a.Key, a.Value ?? throw new BlockError($"affix {a.Key}", null, "is null"))).ToList();
        var pools = (file.Pools ?? []).Select(p => DefinePool(p.Key, p.Value ?? throw new BlockError($"affix pool {p.Key}", null, "is null"))).ToList();
        return new AffixFile(affixes, pools);
    }

    /// <summary><see cref="Affixes.Define"/>'s and <see cref="Affixes.Load"/>'s registration: the block route, with the affix
    /// name rule said first (a name a block would take, "Bad Name", is refused as an affix's).</summary>
    internal static AffixHandle DefineAffix(string name, AffixBlock block)
    {
        CheckName($"affix {name}", name);
        return Blocks.Define(name, block);
    }

    /// <summary>The same for a pool.</summary>
    internal static AffixPoolHandle DefinePool(string name, AffixPoolBlock block)
    {
        CheckName($"affix pool {name}", name);
        return Blocks.Define(name, block);
    }

    // ------------------------------------------------------------------------------------------------ storage ----

    private static ModContext Owner => _owner ??= HostAccess.CreateContext(
        new ModInfo(Affixes.DataMod, "Kiln affixes", "1.0.0", Path.Combine(KilnDir(), "host")), 0, Path.Combine(KilnDir(), "data", Affixes.DataMod));

    private static string KilnDir()
    {
        var host = Path.GetDirectoryName(typeof(AffixRuntime).Assembly.Location) ?? ".";
        return Path.GetDirectoryName(host) ?? host;
    }

    /// <summary>The item data key of the rolls, Kiln's own. Asked for at every use: the same name gives the same key, and a
    /// store that started over (the test kit's next session) gets it declared again. Tick thread.</summary>
    private static InstanceKey<AffixData> Key
    {
        get
        {
            var outer = ModAttribution.Capture();
            outer.SwitchTo(Owner);
            try
            {
                return InstanceData.Key<AffixData>(Affixes.DataKey, new InstanceKeyOptions { Sync = InstanceSync.Nearby, NearbyRadius = SyncRadius });
            }
            finally
            {
                outer.Restore();
            }
        }
    }

    /// <summary>Runs a call of the item API: the tick thread, the engine started, and item data's refusal named as affixes'.</summary>
    internal static T Guarded<T>(string api, Func<InstanceKey<AffixData>, T> body)
    {
        Services.RequireTickThread(api);
        EnsureStarted();
        try
        {
            return body(Key);
        }
        catch (KilnUnavailableException e) when (e.Capability != Affixes.Capability)
        {
            throw new KilnUnavailableException(Affixes.Capability, $"needs {e.Capability}: {e.Reason ?? "off"}", e);
        }
    }

    internal static IReadOnlyList<RolledAffix> Read(ItemInstanceRef item, InstanceKey<AffixData> key) =>
        item.TryGetReadOnly(key, out var data) ? ToRolled(data) : [];

    private static IReadOnlyList<RolledAffix> ToRolled(AffixData data) =>
        data.Rolls.Where(r => r is { Id.Length: > 0 }).Select(r => new RolledAffix(r.Id, r.Name, r.Stat, r.Tier, r.Value)).ToList();

    /// <summary>The server's JSON of an item's rolls, on a client; null when it is not that.</summary>
    internal static IReadOnlyList<RolledAffix>? Parse(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<AffixData>(json) is { } data ? ToRolled(data) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The <see cref="AffixesChangedEvent"/>s of affix writes, one per item while one is being dispatched.</summary>
    internal static readonly ChangeNotices<AffixesChangedEvent, ItemInstanceRef> ChangedNotices = new("kiln.blocks affixes");

    /// <summary>Takes the item's rolls off in item data: false when the store had nothing to take (the item changed since it
    /// was read). A seam: the offline tests make the store refuse.</summary>
    internal static Func<ItemInstanceRef, InstanceKey<AffixData>, bool> RemoveData = static (item, key) => item.Remove(key);

    private static AffixResult Write(ItemInstanceRef item, InstanceKey<AffixData> key, IReadOnlyList<RolledAffix> before, IReadOnlyList<RolledAffix> now)
    {
        // nothing changed then: no event, and the caller says so (Remove and Clear answer false, the others Ok = false)
        if (now.Count == 0 && !RemoveData(item, key)) return new AffixResult(item, before, "the item's affixes were not taken off: its item data had none any more");
        if (now.Count > 0) item.SetOwned(key, new AffixData { Rolls = now.Select(a => new AffixRoll { Id = a.Affix, Name = a.Name, Stat = a.Stat, Tier = a.Tier, Value = a.Value }).ToList() });
        _dirty = true;  // what is worn may act differently now: the next step's pass sees it
        // through the change-notice queue: a handler that writes the item again (Affixes.Set(e.Item, e.Now)) gets its own
        // event at the next step, never recursively (docs/kiln/modding/contract.md, "Change events")
        if (Events.HasSubscribers<AffixesChangedEvent>()) ChangedNotices.Post(item, new AffixesChangedEvent(item, before, now), item.Entity.Id);
        return new AffixResult(item, now, null);
    }

    private static ArgumentException Stale(ItemInstanceRef item) =>
        new($"{item} is stale: the item is gone, or its id belongs to another item now", nameof(item));

    /// <summary>The item's level, for the tiers that ask one (0 when it cannot be read): kiln.items' read of the slot it
    /// sits in. A seam: the offline tests have no kiln.items.</summary>
    internal static Func<ItemInstanceRef, int> LevelOf = static item =>
    {
        if (item.Location() is not { IsPlaced: true } at) return 0;
        return Items.Read(at.Holder)?.Slots.FirstOrDefault(s => s.Slot == at.Slot)?.Level ?? 0;
    };

    private static double RollValue(AffixTier tier, Stat stat, Random rng)
    {
        var step = tier.Step ?? (stat.Whole ? 1 : 0.01);
        var steps = (int)Math.Floor((tier.Max - tier.Min) / step + 1e-9);
        var v = tier.Min + step * rng.Next(0, steps + 1);
        return stat.Whole ? Math.Round(v) : Math.Round(v, 6);
    }

    private static T? Pick<T>(IReadOnlyList<(T Item, double Weight)> from, Random rng) where T : class
    {
        var total = from.Sum(x => Math.Max(0, x.Weight));
        if (total <= 0) return null;
        var at = rng.NextDouble() * total;
        foreach (var (item, weight) in from)
        {
            if (weight <= 0) continue;
            at -= weight;
            if (at < 0) return item;
        }
        return from.Last(x => x.Weight > 0).Item;
    }

    private static RolledAffix? RollOne(AffixDef def, int level, Random rng)
    {
        var tiers = new List<(AffixTier, double)>();
        for (var i = 0; i < def.Block.Tiers.Count; i++)
            if (def.Block.Tiers[i].MinItemLevel <= level) tiers.Add((def.Block.Tiers[i], def.Block.Tiers[i].Weight));
        if (Pick(tiers, rng) is not { } tier) return null;
        var index = 0;
        for (var i = 0; i < def.Block.Tiers.Count; i++)
            if (ReferenceEquals(def.Block.Tiers[i], tier)) index = i;
        return new RolledAffix(def.Id, def.Block.Name, def.Block.Stat.Key, index + 1, RollValue(tier, def.Block.Stat, rng));
    }

    private static readonly HashSet<string> NotedItems = new(StringComparer.Ordinal);

    private static bool Allows(PoolDef pool, ItemId item)
    {
        if (pool.Block.Items is not { } items) return true;
        foreach (var r in items)
        {
            var id = LootRuntime.IdOf(r.Value) ?? LootRuntime.IdOf($"{pool.Mod}.{r.Value}");
            if (id is null)
            {
                bool first;
                lock (Gate) first = NotedItems.Add($"{pool.Id}|{r.Value}");
                if (first) Backend.Current.Log(0, LogLevel.Warn, $"affixes: pool {pool.Id}: {RunningGame.NoNamed("item", r.Value)}, or not yet; it rolls on none");  // b-332
                continue;
            }
            if (id.Value == item.Value) return true;
        }
        return false;
    }

    internal static AffixResult Roll(ItemInstanceRef item, InstanceKey<AffixData> key, AffixPoolHandle handle, Random rng, bool replace)
    {
        var pool = FindPool(handle.Id);
        if (pool is null || !ReferenceEquals(pool.Handle, handle))
            throw new ArgumentException($"affix pool {handle.Id} belongs to a mod instance that has unloaded; define it again", nameof(handle));
        if (item.IsNone) throw new ArgumentException("no item (ItemInstanceRef.None)", nameof(item));
        var before = Read(item, key);
        if (!Allows(pool, item.Item)) return new AffixResult(item, before, $"pool {pool.Id} is not for item type {item.Item}");
        if (before.Count > 0 && !replace) return new AffixResult(item, before, "the item already has affixes (replace: true rolls again)");
        var level = LevelOf(item);
        var left = new List<(AffixDef, double)>();
        var unloaded = new List<string>();
        foreach (var (id, weight) in pool.Entries)
        {
            if (FindAffix(id) is { } def) left.Add((def, weight));
            else if (weight > 0) unloaded.Add(id);  // an affix whose mod has unloaded since does not come up
        }
        var count = rng.Next(pool.Block.Min, pool.Block.Max + 1);
        var rolled = new List<RolledAffix>();
        var groups = new HashSet<string>(StringComparer.Ordinal);
        var noTier = new List<string>();
        // every entry is tried until the count is reached, so a roll that stops short gave all the pool allows here
        while (rolled.Count < count && Pick(left, rng) is { } def)
        {
            left.RemoveAll(x => ReferenceEquals(x.Item1, def));
            if (def.Block.Group is { } g && groups.Contains(g)) continue;
            if (RollOne(def, level, rng) is not { } one)
            {
                noTier.Add(def.Id);  // no tier for this item level
                continue;
            }
            if (def.Block.Group is { } group) groups.Add(group);
            rolled.Add(one);
        }
        if (rolled.Count < pool.Block.Min)
        {
            var why = new List<string>();
            if (unloaded.Count > 0) why.Add($"not loaded: {string.Join(", ", unloaded)}");
            if (noTier.Count > 0) why.Add($"no tier for item level {level}: {string.Join(", ", noTier)}");
            if (why.Count == 0) why.Add("the rest share a group with one already rolled");
            return new AffixResult(item, before, $"pool {pool.Id} asks at least {pool.Block.Min} affixes, and only {rolled.Count} can roll on this item now ({string.Join("; ", why)})");
        }
        if (rolled.Count == 0 && before.Count == 0) return new AffixResult(item, before, null);  // the pool gave nothing this time: nothing to store
        return Write(item, key, before, rolled);
    }

    /// <summary>The most an affix value is, either way: whole points or a share. Far beyond any of the game's stats, and well
    /// inside what the stat program's float holds (a stored 1e100 would be infinity there).</summary>
    internal const double MaxValue = 1_000_000;

    private static void CheckValue(double value, bool whole, string name)
    {
        if (!double.IsFinite(value) || value == 0) throw new ArgumentException($"{value} is no affix value: a number that is not 0", name);
        if (Math.Abs(value) > MaxValue) throw new ArgumentException($"{value}: an affix value is at most {MaxValue:0} either way", name);
        if (whole && value != Math.Floor(value)) throw new ArgumentException($"{value}: this stat takes whole numbers", name);
    }

    internal static AffixResult Add(ItemInstanceRef item, InstanceKey<AffixData> key, string id, int tier, double? value, Random rng)
    {
        var def = FindAffix(id) ?? throw new ArgumentException($"no loaded mod defines an affix \"{id}\"", "affix");
        if (tier < 1 || tier > def.Block.Tiers.Count) throw new ArgumentException($"affix {id} has tiers 1 to {def.Block.Tiers.Count}, not {tier}", nameof(tier));
        if (item.IsNone) throw new ArgumentException("no item (ItemInstanceRef.None)", nameof(item));
        var v = value ?? RollValue(def.Block.Tiers[tier - 1], def.Block.Stat, rng);
        CheckValue(v, def.Block.Stat.Whole, nameof(value));
        var before = Read(item, key);
        if (before.Any(a => a.Affix == id)) return new AffixResult(item, before, $"the item already has {id}");
        if (def.Block.Group is { } g && before.FirstOrDefault(a => FindAffix(a.Affix)?.Block.Group == g) is { } same)
            return new AffixResult(item, before, $"the item already has {same.Affix}, of the same group \"{g}\"");
        if (before.Count >= Affixes.MaxPerItem) return new AffixResult(item, before, $"the item has {before.Count} affixes already (at most {Affixes.MaxPerItem})");
        return Write(item, key, before, [.. before, new RolledAffix(id, def.Block.Name, def.Block.Stat.Key, tier, v)]);
    }

    internal static AffixResult Set(ItemInstanceRef item, InstanceKey<AffixData> key, IReadOnlyList<RolledAffix> affixes)
    {
        if (item.IsNone) throw new ArgumentException("no item (ItemInstanceRef.None)", nameof(item));
        if (affixes.Count > Affixes.MaxPerItem) throw new ArgumentException($"{affixes.Count} affixes; an item carries at most {Affixes.MaxPerItem}", nameof(affixes));
        foreach (var a in affixes)
        {
            if (a is null) throw new ArgumentException("an affix is null", nameof(affixes));
            var colon = a.Affix?.IndexOf(':') ?? -1;
            if (colon <= 0 || colon == a.Affix!.Length - 1) throw new ArgumentException($"\"{a.Affix}\" is no affix id: \"mod:name\"", nameof(affixes));
            if (affixes.Count(x => x.Affix == a.Affix) > 1) throw new ArgumentException($"{a.Affix} is in the list twice", nameof(affixes));
            CheckValue(a.Value, FindAffix(a.Affix)?.Block.Stat.Whole ?? false, nameof(affixes));
        }
        var before = Read(item, key);
        if (affixes.Count == 0 && before.Count == 0) return new AffixResult(item, before, null);
        return Write(item, key, before, affixes.ToList());
    }

    /// <summary>Takes one affix (or all: <paramref name="id"/> null) off the item. False: nothing to take.</summary>
    internal static bool Remove(ItemInstanceRef item, InstanceKey<AffixData> key, string? id)
    {
        if (item.IsNone) throw new ArgumentException("no item (ItemInstanceRef.None)", nameof(item));
        var before = Read(item, key);
        var now = id is null ? [] : before.Where(a => a.Affix != id).ToList();
        if (now.Count == before.Count) return false;
        // true only when something went: a write the store refused leaves the item as it was
        return Write(item, key, before, now).Ok;
    }
}
