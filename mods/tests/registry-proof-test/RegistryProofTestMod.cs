// SPDX-License-Identifier: MIT
// Lab-only: the live half of the registry proof producer (kilnctl regproof; regmap/README.md "The proof"). Never shipped
// (tools/package/stage.sh builds no mods/tests) and never a mod-author example: it reaches kiln.registry.live through the same
// internal bridge as registry-live-native-test, and reads Kiln's regmap, which no mod should.
//
// With <kiln>/data/content/registry/proof/request.json, at the world's first content ready, for every mapped field of the live
// registries (items, recipes, loot, drops; since dev.32 creatures, arsenals and perks, whose entries are kiln.gamedata's, lootRules and
// randomLoot (kiln.content kinds 5 and 6), skills in
// RegistryProofTestMod.Skills.cs, buffs and abilities in RegistryProofTestMod.GameData.cs) it takes one entry that reads, and:
//   - reads the value through the schema (kiln.registry.live read), the row's members raw (Content.* by the game's member
//     paths), and the SHA-256 of the entry's resource bytes (kiln.assets);
//   - writes a probe value through kiln.registry.live (begin, submit, commit: the public mapping guard), reads it back
//     through the schema and raw again;
//   - reverts the change through kiln.registry.live and hashes the resource bytes again;
// then writes content/registry/proof/roundtrip-<side>-live.json (registry-roundtrip format 1, generation live, regmapDigest).
// Read-only fields are read only. A field it finds no probe for gets no sample (kilnctl calls it unproven, never proven), and
// the log says why no entry gave one ("registry-proof-test: no sample of <field>": read refusals, no probe...).
// The boot generation and the values export are kiln.content's (registry/proof.cpp, the same request file).
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kiln;

namespace RegistryProofTest;

public sealed unsafe partial class RegistryProofTestMod : Mod
{
    [StructLayout(LayoutKind.Sequential)] private struct Str { public byte* Ptr; public nuint Len; }
    [StructLayout(LayoutKind.Sequential)] private struct Reply
    {
        public uint Size, Outcome, Accepted, Refused, Skipped, Reserved;
        public ulong World, Generation;
        public fixed byte Reason[192];
    }
    private const uint Manual = 4, Applied = 0, Refused = 2, Reverted = 5;
    private static readonly string[] Live = { "items", "recipes", "loot", "drops", "creatures", "arsenals", "perks", "lootRules", "randomLoot", "storage",
                                                     "movement",  // movement: 0.2.0-dev.32.1 (the player templates; boot and live rows, as storage)
                                                     "fishing" };  // 1.0: its catch and spot templates (live rows); spawn tables are boot rows
    private byte* _table;
    private ulong _owner;
    private int _pass, _fail;
    private bool _ran;
    private string _kiln = "";

    // Why a field has no sample, in Kiln words: kilnctl makes it the record's unproven reason, which kiln.content shows inside
    // parentheses ("... is not proven for game build <b> (<reason>)"), so no parentheses of their own (review3 N2).
    private const string NoDropTables = "no drop table was loaded in the lab's world; the game loads them as players need them";
    // every entry the lab read holds no value of the field (recipes.station on f0d824be): nothing to round-trip (review3 N1)
    private const string NoValue = "no entry the lab read has a value of it on this build, so there was nothing to round-trip";

    private void Check(bool ok, string text)
    {
        if (ok) ++_pass; else ++_fail;
        Log.Info($"registry-proof-test: {(ok ? "PASS" : "FAIL")} {text}");
    }

    // Phase 1 at the world's first content ready: every live registry but the drop tables. Phase 2 once the world runs (the
    // game loads a drop table when something needs it: Spawn puts a few of the game's loot containers next to a container of
    // the lab's world, whose default_inventory program acquires their tables), then the drop rows and the loot rolls; the suite
    // is written once, at the end, and SUMMARY follows it.
    public override void OnLoad() => Content.OnReady(e =>
    {
        if (_ran || e.Reload) return;
        _ran = true;
        var later = false;
        try { later = Run(); }
        catch (Exception x) { Check(false, x.ToString()); }
        finally { if (!later) Summary(); }
        if (later) _ = Later();
    });

    private void Summary() => Log.Info($"registry-proof-test: SUMMARY registry-proof-test: {_pass} PASS, {_fail} FAIL");

    // ---- the native table ----
    private static Str S(byte[] b, byte* p) => new() { Ptr = p, Len = (nuint)b.Length };

    private string? Read(string registry, string id, string field) => Read(registry, id, field, out _);

    private string? Read(string registry, string id, string field, out int rc)
    {
        var r = Encoding.UTF8.GetBytes(registry); var i = Encoding.UTF8.GetBytes(id); var f = Encoding.UTF8.GetBytes(field);
        var fn = *(delegate* unmanaged[Cdecl]<ulong, Str, Str, Str, byte*, nuint, nuint*, int>*)(_table + 40);
        rc = -1;
        for (var cap = 4096; cap <= 1 << 24; cap *= 8)
        {
            var buf = new byte[cap];
            nuint len = 0;
            fixed (byte* rp = r, ip = i, fp = f, bp = buf) rc = fn(_owner, S(r, rp), S(i, ip), S(f, fp), bp, (nuint)cap, &len);
            if (rc == 0) return Encoding.UTF8.GetString(buf, 0, (int)Math.Min(len, (nuint)(cap - 1)));
            if (len < (nuint)cap) return null; // an error, not a short buffer
        }
        return null;
    }

    private (bool Ok, string Why, bool ExactRefusal) Change(string registry, string id, string field, JsonNode value, out ulong handle) =>
        Change(new JsonArray(Edit(registry, id, field, value)), out handle);

    private static JsonObject Edit(string registry, string select, string field, JsonNode value) =>
        new() { ["registry"] = registry, ["select"] = select, ["field"] = field, ["op"] = value.DeepClone() };

    /// <summary>One Manual transaction of <paramref name="edits"/> (all or nothing), committed; the handle reverts it.</summary>
    private (bool Ok, string Why, bool ExactRefusal) Change(JsonArray edits, out ulong handle)
    {
        handle = 0;
        ulong h = 0;
        var begin = *(delegate* unmanaged[Cdecl]<ulong, uint, ulong*, int>*)(_table + 8);
        var rc = begin(_owner, Manual, &h);
        if (rc != 0 || h == 0) return (false, $"begin rc={rc}", false);
        var ir = new JsonObject { ["ir"] = 1, ["mod"] = "registry-proof-test", ["stage"] = "alter", ["source"] = "registry-proof",
            ["edits"] = edits.DeepClone() };
        var bytes = Encoding.UTF8.GetBytes(ir.ToJsonString());
        var reply = new Reply { Size = (uint)sizeof(Reply) };
        var submit = *(delegate* unmanaged[Cdecl]<ulong, ulong, Str, Reply*, byte*, nuint, nuint*, int>*)(_table + 16);
        fixed (byte* p = bytes) rc = submit(_owner, h, S(bytes, p), &reply, null, 0, null);
        if (rc != 0 || reply.Accepted != (uint)edits.Count) { Finish(h, true); return (false, $"submit rc={rc} accepted={reply.Accepted} refused={reply.Refused}: {Why(reply)}", IsExactRefusal(reply)); }
        var commit = Finish(h, false);
        if (commit.Outcome != Applied) { Finish(h, true); return (false, $"commit outcome={commit.Outcome}: {Why(commit)}", IsExactRefusal(commit)); }
        handle = h;
        return (true, "", false);
    }

    private Reply Finish(ulong handle, bool revert)
    {
        var reply = new Reply { Size = (uint)sizeof(Reply) };
        var fn = *(delegate* unmanaged[Cdecl]<ulong, ulong, Reply*, int>*)(_table + (revert ? 32 : 24));
        fn(_owner, handle, &reply);
        return reply;
    }

    private static bool IsExactRefusal(Reply r) => r.Outcome == Refused && Why(r).StartsWith("not_exact: ", StringComparison.Ordinal);

    private static string Why(Reply r) => Encoding.UTF8.GetString(r.Reason, 192).TrimEnd('\0');

    // ---- the game's side ----
    /// <summary>An entry the producer samples: kiln.content's (items, recipes, loot, drops) or, since dev.32, kiln.gamedata's
    /// (creatures: the templates; arsenals; perks), read raw by the game's member paths the same way.</summary>
    private sealed record Probed(Guid Guid, string Name, uint Id, ContentEntry? Content, GameDataEntry? Data)
    {
        public static Probed Of(ContentEntry e) => new(e.Guid, e.Name, e.Id, e, null);
        public static Probed Of(GameDataEntry e) => new(e.Guid, e.Name, e.Id, null, e);
        public ContentValue Get(string path) => Data is { } d ? d.Get(path) : Content!.Get(path);
    }

    /// <summary>The kiln.gamedata section of a dev.32 registry, or null for kiln.content's.</summary>
    private static GameDataRegistry? DataOf(string name) => name switch
    {
        "creatures" => Content.Templates, "arsenals" => Content.Arsenals, "perks" => Content.Perks,
        "storage" => Content.Templates, "skills" => Content.Skills,  // dev.32 R3c: a container's template; the skill tree's nodes
        "movement" => Content.Templates,  // 0.2.0-dev.32.1: a player template
        "fishing" => Content.Templates,  // 1.0: the id table names the catch and spot templates among them
        _ => null,
    };

    private static IEnumerable<Probed> RegistryOf(string name) => DataOf(name) is { } data
        ? data.Select(Probed.Of)
        : (name switch
        {
            "items" => Content.Items, "recipes" => Content.Recipes, "loot" => Content.Loot,
            // kiln.content serves the random-loot rules and tables as kinds 5 and 6 (KILN_CONTENT_LOOT_RULES / RANDOM_LOOT); Content
            // has no public property for them (the registries are their API), so the lab reaches them by kind, as it reaches
            // kiln.registry.live through the internal bridge
            "lootRules" => ByKind(5), "randomLoot" => ByKind(6),
            _ => Content.Drops,
        }).Select(Probed.Of);

    private static ContentRegistry ByKind(int kind) =>
        (ContentRegistry)Activator.CreateInstance(typeof(ContentRegistry), BindingFlags.Instance | BindingFlags.NonPublic, null,
            new object[] { (ContentKind)kind }, CultureInfo.InvariantCulture)!;

    /// <summary>The resource type an entry of the registry is in, and whether every entry shares one resource (an array entry).</summary>
    private static (string Type, bool Shared) ResourceTypeOf(string registry) => registry switch
    {
        "items" => ("keen::ItemInfo", false),
        "drops" => ("keen::ecs::DefaultInventoryResource", false),
        "recipes" => ("keen::RecipeRegistryResource", true),
        "creatures" => ("keen::ecs::TemplateResource", false),
        "perks" => ("keen::Perk", false),
        "arsenals" => ("keen::enemy::EnemyArsenalRegistryResource", true),
        "storage" => ("keen::ecs::TemplateResource", false),
        "movement" => ("keen::ecs::TemplateResource", false),  // 0.2.0-dev.32.1
        "fishing" => ("keen::ecs::TemplateResource", false),  // 1.0
        "skills" => ("keen::SkillTreeResource", true),
        "randomLoot" => ("keen::DefaultLootLabelCollectionResource", true),  // a label table; a world table: Scene below
        _ => ("keen::LootableItemsResource", true),
    };

    private static AssetKey? ResourceOf(string registry, Probed e)
    {
        // a world table lives in the scene resource its name starts with
        if (registry == "randomLoot" && e.Name.StartsWith("world_", StringComparison.Ordinal)) return Scene(e.Name);
        var (type, shared) = ResourceTypeOf(registry);
        return shared ? First(type) : new AssetKey(e.Guid, type);
        static AssetKey? Scene(string name)
        {
            var head = name.Length >= 14 ? name.Substring(6, 8) : "";
            foreach (var k in Assets.ListResources(Assets.TypeHash("keen::SceneRandomLootResource")))
                if (k.Guid.ToString().StartsWith(head, StringComparison.OrdinalIgnoreCase)) return k;
            return null;
        }
        static AssetKey? First(string type)
        {
            var keys = Assets.ListResources(Assets.TypeHash(type));
            return keys.Length > 0 ? keys[0] : null;
        }
    }

    private static string? BytesSha(AssetKey? key)
    {
        if (key is not { } k) return null;
        var b = Assets.ReadResource(k);
        return b is null ? null : Convert.ToHexStringLower(SHA256.HashData(b));
    }

    /// <summary>A member read raw by the game's path: a number, a bool, an enum's name, a GUID; null when the path is not
    /// a scalar the content reader takes (then the sample says so and kilnctl does not count it as compared).</summary>
    private static JsonNode? Raw(Probed e, string path)
    {
        var tries = RawPaths(path);
        for (var i = 0; i < tries.Count; ++i)
        {
            ContentValue v;
            try { v = e.Get(tries[i]); }
            catch (Exception) { continue; }
            if (i > 0 && v.Type != ContentValueType.Bool) return null; // the fallback only stands for a one-flag struct
            return RawValue(v);
        }
        return null;
    }

    /// <summary>An item's impact config member (<c>impactValues.0x&lt;config id&gt;.value</c>) as the game has it now, through
    /// kiln.gamedata (kiln.content's flat schema has no config paths): its kind tells a Sint32 config from a float one. Null
    /// when the item has no such config or kiln.gamedata cannot read it (no evidence, never guessed).</summary>
    private static ContentValue? ConfigValue(Probed e, string path)
    {
        try
        {
            if (e.Data is { } d) return d.Get(path);  // a perk's value: its own config
            foreach (var g in new[] { Content.ItemData.Get(e.Guid), Content.ItemData.Get(e.Name) })
                if (g is not null && g.Guid == e.Guid) return g.Get(path);
        }
        catch (Exception) { }
        return null;
    }


    /// <summary>An impactConfig row's config "shown" (perks.value): the entry's one whole-number or fractional config, as the
    /// key kiln.gamedata gives it in the entry's configurations (<paramref name="configs"/>, GetJson of the row's path: {"name":
    /// {"$config": "Sint32ImpactConfig", "value": 6}}); null when the entry has none or more than one (no guess).</summary>
    private static string? ShownConfig(JsonNode? configs) => ShownEntry(configs)?.Key;

    /// <summary>The entry's one whole-number or fractional config as kiln.gamedata gives it: (its key, its type, its value);
    /// null when there is none or more than one.</summary>
    private static (string Key, ContentValueType Type, JsonNode? Value)? ShownEntry(JsonNode? configs)
    {
        // GetJson of a path gives the member wrapped ({"path", "type", "address", "value": {...}}): its value is the configurations
        if (configs is JsonObject w && w["value"] is JsonObject inner && w.ContainsKey("path")) configs = inner;
        if (configs is not JsonObject o) return null;
        var numeric = o.Where(p => p.Value is JsonObject c && ((string?)c["$config"])?.Split("::")[^1] is "Sint32ImpactConfig" or "FloatImpactConfig").ToList();
        if (numeric.Count != 1) return null;
        var (key, node) = (numeric[0].Key, (JsonObject)numeric[0].Value!);
        var type = ((string?)node["$config"])!.EndsWith("Sint32ImpactConfig", StringComparison.Ordinal) ? ContentValueType.Int : ContentValueType.Float;
        return (key, type, node["value"]?.DeepClone());
    }

    /// <summary>A perk's one value, kind and raw value, read from its configurations as kiln.gamedata gives them (never by a
    /// path through the config's name: a name several config ids share can lead to another config of the same entry; lab,
    /// f0d824be: two perks).</summary>
    private static (ContentValueType Type, JsonNode? Value)? ShownOf(Probed e, string configsPath)
    {
        try { return e.Data is { } d && ShownEntry(d.GetJson(configsPath)) is { } x ? (x.Type, x.Value) : null; }
        catch (Exception) { return null; }
    }

    /// <summary>The member path of an impactConfig row's value on one entry: a named config's (items' costs); null for "shown".</summary>
    private static string? ConfigPathOf(Probed e, JsonObject row, string configsPath) =>
        (string?)row["config"] != "shown" ? ConfigMemberPath(configsPath, (string?)row["config"]) : null;

    /// <summary>A named config's raw member path: its value (<c>impactValues.0x&lt;id&gt;.value</c>), or the member a row names
    /// after the id (dev.32 R3c: <c>configValues.0x0a0c87e7.scaleFactor</c>, a scaled config's growth); null for no id.</summary>
    internal static string? ConfigMemberPath(string configsPath, string? config) =>
        ConfigId(config) is { } id ? configsPath + "." + id + (id.Contains('.', StringComparison.Ordinal) ? "" : ".value") : null;

    /// <summary>The kind (kilnctl's: "sint32", "float", "scaledSint32", ...; null when it cannot be read) and raw value of an
    /// impactConfig row on one entry. dev.32 J1c: a named config's kind is its type's, as kiln.gamedata gives the config
    /// (<see cref="KindOfConfigType"/>), so a scaled config is never counted or probed as a plain one of the same storage.</summary>
    private static (string? Kind, JsonNode? Raw)? ConfigOf(Probed e, JsonObject row, string configsPath)
    {
        if ((string?)row["config"] == "shown")
            return ShownOf(e, configsPath) is { } sh ? (sh.Type == ContentValueType.Int ? "sint32" : "float", sh.Value) : null;
        if (ConfigPathOf(e, row, configsPath) is not { } path || ConfigValue(e, path) is not { } v) return null;
        // TM2: a member of the config ("0x<id>.<member>") is the kind of its own storage, not its config's type
        if (!path.EndsWith(".value", StringComparison.Ordinal)) return (MemberKindOf(MemberTypeOf(e, path)), RawValue(v));
        return (KindOfConfigType(ConfigTypeOf(e, path[..^".value".Length]), v.Name is not null), RawValue(v));
    }

    /// <summary>The game's type of the config at <paramref name="configPath"/> (<c>impactValues.0x&lt;id&gt;</c>) on one entry, as
    /// kiln.gamedata gives it (GetJson's "configType": a config named by its id reads as its value, whose "type" is the value's);
    /// null when it cannot be read.</summary>
    private static string? ConfigTypeOf(Probed e, string configPath)
    {
        try
        {
            if (e.Data is { } d) return ConfigTypeIn(d.GetJson(configPath));
            foreach (var g in new[] { Content.ItemData.Get(e.Guid), Content.ItemData.Get(e.Name) })
                if (g is not null && g.Guid == e.Guid) return ConfigTypeIn(g.GetJson(configPath));
        }
        catch (Exception) { }
        return null;
    }

    /// <summary>The config's own type in kiln.gamedata's JSON of a config path (lab f0d824be: "type" is its value's, keen::sint32,
    /// so every entry counted unknown before this read "configType").</summary>
    internal static string? ConfigTypeIn(JsonNode? json) => json is JsonObject o ? (string?)o["configType"] : null;

    /// <summary>dev.32 J1c: an impact config's kind by its type (namespaces or not), kilnctl's CONFIG_KIND_TABLE
    /// (runner/kilnctl roundtrip.rs): a scaled config (a gem's values, grown with its level) is a kind of its own, as its value
    /// lies elsewhere than a plain one's; an enum config (its value has a name; one type per enum) is "enum"; any other type is
    /// no kind kilnctl knows (null: counted unknown, never guessed from the value).</summary>
    internal static string? KindOfConfigType(string? type, bool named) => type?.Split("::")[^1] switch
    {
        "Sint32ImpactConfig" => "sint32",
        "FloatImpactConfig" => "float",
        "TimeImpactConfig" => "time",
        "Uint32ImpactConfig" => "uint32",
        "ScaledSint32ImpactConfig" => "scaledSint32",
        "ScaledFloatImpactConfig" => "scaledFloat",
        "ScaledTimeImpactConfig" => "scaledTime",
        "ScaledUint32ImpactConfig" => "scaledUint32",
        // debuff-perkhits (32.37): a buff reference (items.debuff), probed with another buff and compared through its reference
        "BuffImpactConfig" => "buff",
        null => null,
        _ => named ? "enum" : null,
    };

    /// <summary>The sampling modes of an impactConfig row: per kind one round trip, and for a whole-number kind its fractional
    /// refusal too ("&lt;kind&gt;-refusal").</summary>
    internal static string[] ConfigModes() => new[] { "sint32", "sint32-refusal", "float", "time", "enum", "uint32", "uint32-refusal",
        "uint32-negative", "scaledSint32", "scaledSint32-refusal", "scaledFloat", "scaledTime", "scaledUint32", "scaledUint32-refusal",
        "scaledUint32-negative", "buff" };

    /// <summary>The kind a sampling mode probes ("uint32" for "uint32-refusal" and "uint32-negative").</summary>
    internal static string KindOfMode(string mode) =>
        mode.EndsWith("-refusal", StringComparison.Ordinal) ? mode[..^"-refusal".Length]
        : mode.EndsWith("-negative", StringComparison.Ordinal) ? mode[..^"-negative".Length] : mode;

    /// <summary>A mode whose probe the binder must refuse: a whole kind's fraction ("-refusal"), an unsigned kind's -1 ("-negative",
    /// TM2's config-kind design: J1c's table plus R3c's rule, owner 11-27).</summary>
    internal static bool IsRefusalMode(string mode) =>
        mode.EndsWith("-refusal", StringComparison.Ordinal) || mode.EndsWith("-negative", StringComparison.Ordinal);

    /// <summary>The probe a config-kind mode writes, or null for the row's usual probe (a fraction's, a time's, an enum's): a whole
    /// kind's round trip one up; its refusal half a step up from the value (review of R3c: a value of 0, as the ScaledUint32 skill
    /// amount, has no fractional 1.25 x); an unsigned kind's negative -1, whatever the value.</summary>
    internal static JsonNode? ConfigModeProbe(string mode, JsonNode? read)
    {
        if (read is not JsonValue v || !v.TryGetValue<double>(out var x)) return null;
        var kind = KindOfMode(mode);
        if (!IsWholeKind(kind)) return null;
        if (mode == kind) return JsonValue.Create(x + (x < int.MaxValue ? 1 : -1));
        if (mode.EndsWith("-refusal", StringComparison.Ordinal)) return JsonValue.Create(Math.Floor(x) + 0.5);
        return kind is "uint32" or "scaledUint32" ? JsonValue.Create(-1.0) : null;
    }

    /// <summary>Why a negative probe was refused: "not_fit" for the game's storage (kiln.registry.live's encode: a negative number
    /// for an unsigned value is refused, never wrapped), "not_in_range" for the field's schema range (nothing negative reaches the
    /// binder), "" for anything else.</summary>
    internal static string NegativeRefusalCode(string why) =>
        why.Contains("does not fit the game's storage of this field", StringComparison.Ordinal) ? "not_fit"
        : why.Contains("is outside the field's range", StringComparison.Ordinal) ? "not_in_range" : "";

    /// <summary>The kind of a config member a row names after the id (TM2, R3c's <c>0x0a0c87e7.scaleFactor</c>): its own storage,
    /// as kiln.gamedata's GetJson "type" gives it (<c>keen::float32</c>: float); another storage is no kind (counted unknown).</summary>
    internal static string? MemberKindOf(string? valueType) => valueType?.Split("::")[^1] switch
    {
        "float32" => "float",
        "sint32" => "sint32",
        "uint32" => "uint32",
        _ => null,
    };

    /// <summary>The game's type of a config member (kiln.gamedata's GetJson "type"), or null.</summary>
    private static string? MemberTypeOf(Probed e, string path)
    {
        try
        {
            var entry = e.Data ?? new[] { Content.ItemData.Get(e.Guid), Content.ItemData.Get(e.Name) }.FirstOrDefault(g => g is not null && g.Guid == e.Guid);
            return entry?.GetJson(path) is JsonObject o ? (string?)o["type"] : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>A whole-number kind: its binder refuses fractions (not_exact), so it needs a whole round trip and that refusal.</summary>
    internal static bool IsWholeKind(string kind) => kind is "sint32" or "uint32" or "scaledSint32" or "scaledUint32";

    /// <summary>The config kind of an id table entry Content's enumeration does not list: kiln.gamedata by the table's GUID text
    /// in either byte order (kiln.content's guid_text and .NET's), its value at <paramref name="path"/> and its config's type.</summary>
    private static string? ConfigKindOf(string guidText, string path)
    {
        try
        {
            var keys = new List<string> { guidText };
            var hex = guidText.Replace("-", "", StringComparison.Ordinal);
            if (hex.Length == 32) keys.Add(new Guid(Convert.FromHexString(hex)).ToString());
            foreach (var k in keys)
                if (Content.ItemData.Get(k) is { } g)
                    return path.EndsWith(".value", StringComparison.Ordinal)
                        ? KindOfConfigType(ConfigTypeIn(g.GetJson(path[..^".value".Length])), g.Get(path).Name is not null)
                        : MemberKindOf(g.GetJson(path) is JsonObject o ? (string?)o["type"] : null);  // a member of the config (TM2)
        }
        catch (Exception) { }
        return null;
    }

    /// <summary>The kind of an entry's impact config (coordinator ruling, 2026-11-23: evidence only for the kinds the build
    /// has): "sint32", "float", "unknown" (the entry holds the value, but its config kind cannot be read), "notInWorld" (the
    /// entry is in the build's id table but not in the lab's world, so nothing reads it: never counted as "no config";
    /// kilnctl asks the values export whether it holds one, review3 S1), or null (the entry has no such config).</summary>
    private static string? ConfigKind(string? kind, bool holdsValue, bool inWorld) => kind switch
    {
        { } k => k,
        null when !holdsValue => inWorld ? null : "notInWorld",
        _ => "unknown",
    };

    /// <summary>The paths a member is read raw by, in order: the path itself, and for "<c>x.isSet</c>" also "<c>x</c>",
    /// where reflection exposes a struct whose only scalar is that flag (GemSlotOverride {isSet}, items.socket), as
    /// kiln.registry.live binds it.</summary>
    private static IReadOnlyList<string> RawPaths(string path)
    {
        const string flag = ".isSet";
        return path.EndsWith(flag, StringComparison.Ordinal) && path.Length > flag.Length
            ? new[] { path, path[..^flag.Length] } : new[] { path };
    }

    private static JsonNode? RawValue(ContentValue v)
    {
        try
        {
            return v.Type switch
            {
                ContentValueType.Bool => JsonValue.Create(v.Bool),
                ContentValueType.Int when v.Name is { } n => n.Contains(',') ? new JsonArray(n.Split(',').Select(x => (JsonNode)JsonValue.Create(x.Trim())!).ToArray()) : JsonValue.Create(n),
                ContentValueType.Int => JsonValue.Create(v.Integer),
                ContentValueType.Float => JsonValue.Create(v.Number),
                ContentValueType.Time => JsonValue.Create((long)Math.Round(v.Number * 1e9)),
                ContentValueType.Guid => JsonValue.Create(v.Guid.ToString()),
                _ => null,
            };
        }
        catch (Exception) { return null; }
    }

    /// <summary>A count of a recipe's first input or output stack (<c>input[0]</c>, <c>output[0]</c>), which Content.Get does
    /// not address: the stacks as the game has them now (ContentEntry.Inputs / Outputs, kiln.content's read of the game's
    /// lists); null for any other member (not read, never guessed).</summary>
    private static JsonNode? StackRaw(Probed p, string list, string leaf)
    {
        try
        {
            if (p.Content is not { } e) return null;
            var stacks = list switch { "input" => e.Inputs, "output" => e.Outputs, _ => null };
            return stacks is { Count: > 0 } && leaf == "count" ? JsonValue.Create((long)stacks[0].Count) : null;
        }
        catch (Exception) { return null; }
    }

    // ---- probes: another value the field takes, in Kiln's terms ----
    // the conversions kilnctl compares raw (roundtrip.rs raw_kind): a member that cannot be read raw stays null (missing
    // evidence), never the resource digest (review2 N5: impactConfig)
    private static readonly HashSet<string> Compared = new() { "int", "float", "bool", "time", "enum", "flags", "optionalEnum", "formula", "impactConfig",
                                                               "tooltipRow" };  // attr-gear: a tooltip row's number

    /// <summary>A live refusal that shows the mapping disagrees with the build (review2 S6): the schema or the regmap lacks the
    /// field, a game member or enum value is missing, a member is not writable. kilnctl files such a sample as changed. Guard
    /// refusals (Unproven, Unmapped, RestartRequired, not_exact), range refusals and entry-specific ones are missing
    /// evidence instead (no sample).</summary>
    private static bool IsDisagreement(string reason)
    {
        if (reason.Length == 0) return false;
        foreach (var guard in new[] { "Unproven: ", "Unmapped: ", "RestartRequired", "not_exact: " })
            if (reason.Contains(guard, StringComparison.Ordinal)) return false;
        foreach (var structural in new[] { "not a field of the schema", "no regmap row", "is missing on this game build", "is not writable on this game build",
                                           "is not a writable member on this game build", " is not a value of " })
            if (reason.Contains(structural, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>The ids a reference field's probe may take (64 at most): the referenced table's Kiln ids (items, input
    /// categories, perks, skills for a release's skill references); creatures.favoriteBait's are the bait templates only (game:foodbait_*: the live binder refuses any
    /// other template, TM3); a field of no known table has none.</summary>
    internal static IReadOnlyList<string> RefIds(JsonObject idTables, string leafName)
    {
        // attr-gear R4: a release's skill references (abilities' releases[].skill, .forbiddenSkill) name skill nodes
        // spells-registry-builder (items 0.1.11): a spell item's links, probed with ids of their kind (a staff projectile, a staff cast,
        // any buff) so the round trip writes a value the game reads the same way
        var table = leafName switch { "item" => "items", "category" => "inputCategories", "perks" => "perks", "favoriteBait" => "templates",
                                      "placedTemplate" => "templates", "ability" => "abilities", "debuff" => "buffs",
                                      "skill" or "forbiddenSkill" => "skills", _ => "" };
        if (table.Length == 0) return new List<string>();
        var all = idTables[table]?.AsObject().Select(p => (string?)p.Value).Where(v => v != null).Cast<string>() ?? Enumerable.Empty<string>();
        if (leafName == "favoriteBait") all = all.Where(v => v.StartsWith("game:foodbait_", StringComparison.Ordinal));
        if (leafName == "placedTemplate") all = all.Where(v => v.StartsWith("game:projectile_player_staff_", StringComparison.Ordinal));
        if (leafName == "ability") all = all.Where(v => v.StartsWith("game:attack_player_staff_", StringComparison.Ordinal));
        // review (debuff-perkhits): the game's buffs by their 32-bit id, the only Kiln ids kilnctl's buffRef compare can judge (a clone's
        // or a mod's buff has a name of its own)
        if (leafName == "debuff") all = all.Where(v => v.StartsWith("game:buff_", StringComparison.Ordinal));
        return all.Take(64).ToList();
    }

    private static JsonNode? Probe(JsonNode? v, JsonObject row, IReadOnlyList<string> otherIds)
    {
        var conv = (string?)row["conv"] ?? "";
        var values = (row["values"] as JsonObject)?.Select(p => p.Key).ToList() ?? new List<string>();
        switch (conv)
        {
            case "int": case "stackCount": case "formula": case "toolWear":  // G11b: a tool's wear per debit, 1 -> 2
                return v is JsonValue n && n.TryGetValue<double>(out var d) ? JsonValue.Create((long)d + 1) : null;
            case "impactConfig": // float-config probe: fractional even when the current value happens to be whole
                return v is JsonValue ic && ic.TryGetValue<double>(out var c) ? JsonValue.Create(Math.Floor(c) + (c == Math.Floor(c) + 0.5 ? 1.5 : 0.5)) : null;
            case "float": case "actionSpeed":  // attr-gear: an item's attack speed factor, 1 -> 1.25
            case "fishingCatchCount":  // 1.0: a catch template's count factor, 1 -> 1.25
                return v is JsonValue f && f.TryGetValue<double>(out var x) ? JsonValue.Create(x == 0 ? 1.0 : Math.Round(x * 1.25, 4)) : null;
            case "visibilityRange":  // dev.33.37: a creature's visibility range in metres (0 = game rule -> 250 m; non-zero -> +50 m)
                return v is JsonValue vr && vr.TryGetValue<double>(out var vd) ? JsonValue.Create(vd == 0 ? 250.0 : vd + 50.0) : null;
            case "tooltipRow":  // attr-gear: a row's value in whole ms (a Duration row), so the row's number reads back exactly
                return v is JsonValue tr && tr.TryGetValue<double>(out var rs) ? JsonValue.Create(rs == 0 ? 1.0 : Math.Round(rs * 1.25, 3)) : null;
            case "time":
                return v is JsonValue t && t.TryGetValue<double>(out var s) ? JsonValue.Create(s + 1) : null;
            case "bool": case "flag": // a flag row (one named bit of a bitmask: creatures.tameable) reads and writes as a bool
                return v is JsonValue b && b.TryGetValue<bool>(out var bb) ? JsonValue.Create(!bb) : null;
            case "enum":
                return values.FirstOrDefault(k => k != (string?)v) is { } other ? JsonValue.Create(other) : null;
            case "optionalEnum":
                return (string?)v == "none" ? (values.FirstOrDefault(k => k != "none") is { } o ? JsonValue.Create(o) : null) : JsonValue.Create("none");
            case "flags":
            {
                var have = (v as JsonArray)?.Select(x => (string?)x).Where(x => x != null).Cast<string>().ToList() ?? new List<string>();
                var add = values.FirstOrDefault(k => !have.Contains(k));
                var next = add != null ? have.Append(add).ToList() : have.Skip(1).ToList();
                return new JsonArray(next.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
            }
            case "unlock":
                return v is JsonValue u && u.TryGetValue<string>(out var us) ? JsonValue.Create(us == "always" ? "game" : "always") : null;
            case "ref": // another id of the referenced table (items, input categories); a reference without ids at hand gets no probe
                return v is JsonValue rv && rv.TryGetValue<string>(out var cur) && otherIds.FirstOrDefault(i => i != cur) is { } r ? JsonValue.Create(r) : null;
            case "refList": // the same list with its last reference swapped for another of the table (a count change is not probed)
            {
                if (v is not JsonArray a || a.Count == 0 || a[^1] is not JsonValue lv || !lv.TryGetValue<string>(out var last)) return null;
                if (otherIds.FirstOrDefault(i => i != last) is not { } swap) return null;
                var copy = (JsonArray)a.DeepClone();
                copy[^1] = JsonValue.Create(swap);
                return copy;
            }
            case "inventoryWalk":
            {
                // The full list is read back, but SampleEdits submits only the changed stack leaf.
                if (v is not JsonArray { Count: > 0 } a || a[0] is not JsonObject first ||
                    Leaf(first, "count.max") is not JsonValue limit || !limit.TryGetValue<long>(out var max)) return null;
                var copy = (JsonArray)a.DeepClone();
                SetLeaf(copy[0]!.AsObject(), "count.max", JsonValue.Create(max + 1));
                return copy;
            }
            case "list":
            {
                if (v is not JsonArray a || a.Count == 0) return null;
                var copy = (JsonArray)a.DeepClone();
                if (copy[0] is JsonObject el)
                {
                    // a count first (+1 stays in its range), then a weight; a chance (0..1) halves, or becomes 0.5 from 0
                    foreach (var k in new[] { "count", "count.max", "max", "count.min", "min", "weight", "chance" })
                        if (el[k] is JsonValue lv && lv.TryGetValue<double>(out var num))
                        {
                            el[k] = k == "chance" ? JsonValue.Create(num == 0 ? 0.5 : Math.Round(num * 0.5, 6))
                                : num == Math.Floor(num) ? JsonValue.Create((long)num + 1) : JsonValue.Create(Math.Round(num * 1.25, 4));
                            return copy;
                        }
                    return null;
                }
                if (copy[0] is not JsonValue ev || !ev.TryGetValue<double>(out var e0)) return null;
                copy[0] = e0 == Math.Floor(e0) ? JsonValue.Create((long)e0 + 1) : JsonValue.Create(Math.Round(e0 * 1.25, 4));
                return copy;
            }
            default: return null; // anything else: no probe here (unproven, never guessed)
        }
    }

    /// <summary>The probe of a field over what the entry reads and its raw members: <see cref="Probe"/>, except that an
    /// optional enum read as "none" takes the first rarity whose game enum differs from the enum below the switch (raw
    /// [switch, enum]), so the round trip writes both members, not the switch alone (review registry-proof: "common" over an
    /// entry whose enum below was already Common).</summary>
    private static JsonNode? ProbeOf(JsonNode? v, JsonArray? raw, JsonObject row, IReadOnlyList<string> otherIds)
    {
        if ((string?)row["conv"] == "optionalEnum" && (string?)v == "none" && row["values"] is JsonObject values &&
            raw is { Count: 2 } && raw[1] is JsonValue below && below.TryGetValue<string>(out var enumBelow))
            foreach (var (kiln, game) in values)
                if (kiln != "none" && game is JsonValue g && g.TryGetValue<string>(out var name) && !string.Equals(name, enumBelow, StringComparison.OrdinalIgnoreCase))
                    return JsonValue.Create(kiln);
        // spells-registry-builder: a reference config (items.debuff) is probed as a reference, another id of its table
        if ((string?)row["conv"] == "impactConfig" && otherIds.Count > 0 && v is JsonValue rv && rv.TryGetValue<string>(out var cur))
            return otherIds.FirstOrDefault(i => i != cur) is { } other ? JsonValue.Create(other) : null;
        return Probe(v, row, otherIds);
    }

    private static string Digest(string common)
    {
        var sb = new StringBuilder();
        foreach (var f in Directory.GetFiles(common, "*.json").Select(Path.GetFileName).Order(StringComparer.Ordinal))
            sb.Append(f).Append('\n').Append(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(common, f!))))).Append('\n');
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    // what phase 1 gathered, for phase 2 and the suite
    private string _proof = "", _side = "server", _exe = "";
    private JsonObject _ids = new();
    private readonly JsonArray _samples = new(), _effects = new();
    private readonly JsonObject _kinds = new(), _notInWorld = new(), _unsampled = new();
    private readonly List<EntityId> _spawned = new();
    private WorldPosition? _at;

    /// <summary>Phase 1. True when phase 2 follows (it then writes the suite and the summary).</summary>
    private bool Run()
    {
        _kiln = Path.GetFullPath(Path.Combine(Context.Info.Directory, "..", ".."));
        var proof = _proof = Path.Combine(_kiln, "data", "content", "registry", "proof");
        if (!File.Exists(Path.Combine(proof, "request.json")))
        {
            Log.Info("registry-proof-test: no content/registry/proof/request.json: nothing to prove (lab only)");
            return false;
        }
        var bridge = typeof(Content).Assembly.GetType("Kiln.BlocksBridge");
        _table = (byte*)(nint)(bridge?.GetMethod("ServiceTable", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?
            .Invoke(null, new object[] { "kiln.registry.live", 1u }) ?? (nint)0);
        _owner = (ulong)(typeof(ModContext).GetProperty("Owner", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(Context) ?? 0UL);
        Check(_table != null && *(uint*)_table >= 56 && _owner != 0, "kiln.registry.live v1 and the mod's owner");
        if (_table == null || *(uint*)_table < 56 || _owner == 0) return false;
        var stateFile = Path.Combine(_kiln, "state", "registry.json");
        if (!File.Exists(stateFile)) { Log.Info("registry-proof-test: unproven: no registry state yet"); return false; }
        var state = JsonNode.Parse(File.ReadAllText(stateFile))!;
        var side = _side = (string?)state["regmap"]?["side"] ?? "server";
        var exe = _exe = (string?)state["regmap"]?["exeSha256"] ?? "";
        var idsFile = Path.Combine(_kiln, "data", "content", "registry", $"ids-{side}-{exe}.json");
        if (!File.Exists(idsFile)) { Log.Info("registry-proof-test: unproven: no id table yet"); return false; }
        var ids = _ids = JsonNode.Parse(File.ReadAllText(idsFile))!["registries"]!.AsObject();
        Check(exe.Length == 64, $"the running build {exe}");
        foreach (var registry in Live.Where(r => r != "drops")) SampleRegistry(registry);
        SampleSkills();  // dev.32: kiln.gamedata's skills section (RegistryProofTestMod.Skills.cs)
        SampleRegistry("skills", row => (string?)row["conv"] == "impactConfig");  // dev.32 R3c: amount, amountPerLevel (config kinds)
        foreach (var registry in GameDataLive) SampleGameData(registry);  // dev.32: kiln.gamedata's entries (RegistryProofTestMod.GameData.cs)
        return true;
    }

    /// <summary>Every mapped row of one live registry over the entries Content lists now (a field it gets no sample of: the
    /// log says why, and <see cref="_unsampled"/> where the producer knows why in Kiln words).</summary>
    private void SampleRegistry(string registry, Func<JsonObject, bool>? rowFilter = null)
    {
        var (ids, samples, kinds, notInWorld, unsampled) = (_ids, _samples, _kinds, _notInWorld, _unsampled);
        {
            var map = JsonNode.Parse(File.ReadAllText(Path.Combine(_kiln, "regmap", "common", registry + ".json")))!;
            var table = ids[registry]?.AsObject();
            if (table is null) { Log.Info($"registry-proof-test: unproven: {registry}: no id table yet"); return; }
            // the registry's entries with their Kiln ids (GUID, else "#<32-bit id>")
            var entries = new List<(Probed E, string Id)>();
            var seen = 0;
            foreach (var e in RegistryOf(registry))
            {
                var id = (string?)table[e.Guid.ToString()] ?? (string?)table[BytesText(e.Guid)] ?? (string?)table["#" + e.Id.ToString(CultureInfo.InvariantCulture)];
                if (id != null) entries.Add((e, id));
                ++seen;
            }
            Log.Info($"registry-proof-test: {registry}: {seen} game entries, {entries.Count} with a Kiln id (of {table.Count})");
            if (registry == "drops" && entries.Count == 0 && table.Count > 0)
            {
                // review2 S5: the game loads drop tables as players need them; the id table names them all. Try its entries
                // through kiln.registry.live: a table the live back-end can read would be sampled once Content lists it.
                var rcs = new SortedDictionary<int, int>();
                var readable = 0;
                foreach (var idNode in table.Select(p => p.Value).Take(50))
                {
                    if ((string?)idNode is not { } id) continue;
                    if (Read(registry, id, "entries", out var rc) != null) ++readable;
                    else rcs[rc] = rcs.GetValueOrDefault(rc) + 1;
                }
                Log.Info($"registry-proof-test: drops: Content lists no drop table; of the id table's first {Math.Min(50, table.Count)}, {readable} read live" +
                         (rcs.Count > 0 ? ", refused " + string.Join(", ", rcs.Select(p => $"rc={p.Key} x{p.Value}")) : ""));
                if (readable == 0)
                    foreach (var (field, rowNode) in map["rows"]!.AsObject())
                        if ((string?)rowNode?["state"] != "unmapped")
                            unsampled[$"{registry}.{field}"] = _noTables;
            }
            var hasBoot = map["rows"]!.AsObject().Any(p => (string?)p.Value?["backend"] == "boot");
            foreach (var (field, rowNode) in map["rows"]!.AsObject())
            {
                var row = rowNode!.AsObject();
                var paths = row["paths"]?.AsArray().Select(p => (string)p!).ToList() ?? new List<string>();
                // G11b: a Kiln-valued row (items.toolWear) names no game member: sampled through its Kiln service (ToolWearRaw)
                if ((string?)row["state"] == "unmapped" || (paths.Count == 0 && !IsKilnValued((string?)row["conv"]))) continue;
                var backend = (string?)row["backend"] ?? "";
                JsonObject? counted = null;
                if (!LiveSuiteRow(backend, hasBoot) || (rowFilter != null && !rowFilter(row))) continue;
                if ((string?)row["conv"] == "configMap")
                {
                    // attr-gear R2: a kiln.content registry's raw map (items.configs): its keys counted and sampled as a gamedata
                    // registry's are, over the items' kiln.gamedata entries; and the add of a key an item lacks, taken back
                    SampleItemConfigs(registry, field, paths[0], entries, table);
                    continue;
                }
                if ((string?)row["conv"] == "impactConfig")
                    kinds[$"{registry}.{field}"] = counted = CountKinds(registry, field, row, paths, entries, table, notInWorld);
                // Never infer the config's representation from whether its current value is whole. dev.32 J1c: every kind the
                // build has for the row (the scaled ones too), each by its own entries
                foreach (var mode in counted is null ? new[] { "" }
                             : ConfigModes().Where(m => (int?)counted[KindOfMode(m)] is > 0 || KindOfMode(m) is "sint32" or "float").ToArray())
                {
                    var sample = SampleOf(registry, field, row, paths, backend, entries, map["rows"]!.AsObject(), ids, mode, unsampled);
                    if (sample != null) samples.Add(sample);
                }
            }
        }
    }

    private void WriteSuite()
    {
        var doc = new JsonObject { ["format"] = 1, ["kind"] = "registry-roundtrip", ["side"] = _side, ["exeSha256"] = _exe, ["generation"] = "live",
            ["regmapDigest"] = Digest(Path.Combine(_kiln, "regmap", "common")), ["constants"] = Constants(_ids), ["kinds"] = _kinds, ["notInWorld"] = _notInWorld,
            ["unsampled"] = _unsampled, ["samples"] = _samples, ["effects"] = _effects };
        Directory.CreateDirectory(_proof);
        var path = Path.Combine(_proof, $"roundtrip-{_side}-live.json");
        File.WriteAllText(path + ".tmp", doc.ToJsonString());
        File.Move(path + ".tmp", path, true);
        Log.Info($"registry-proof-test: {(_samples.Count == 0 ? "unproven: no evidence; " : "")}wrote {_samples.Count} live samples and {_effects.Count} roll effects to {path}");
    }

    /// <summary>How many of the build's entries (every entry of the id table, also those Content's enumeration does not list)
    /// hold an impact config in each kind: { "sint32": n, "float": n, "unknown": n, "notInWorld": n }. kilnctl requires
    /// evidence only for the kinds present; an entry that holds the value but whose kind cannot be read is "unknown" (never
    /// assumed absent). An entry the lab's world does not hold and nothing reads is "notInWorld", its id added to
    /// <paramref name="notInWorld"/> under the field: kilnctl checks the counts against the values export (review3 S1).</summary>
    private JsonObject CountKinds(string registry, string field, JsonObject row, List<string> paths, List<(Probed E, string Id)> entries,
                                  JsonObject table, JsonObject notInWorld)
    {
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal) { ["sint32"] = 0, ["float"] = 0, ["uint32"] = 0, ["unknown"] = 0, ["notInWorld"] = 0 };
        var outside = new JsonArray();
        var shown = (string?)row["config"] == "shown";
        if (!shown && ConfigId((string?)row["config"]) is not { } configId)
        {
            Log.Info($"registry-proof-test: {registry}.{field}: Kiln has no config id for {(string?)row["config"]}: its kinds are not counted");
            return new JsonObject { ["unknown"] = table.Count };
        }
        var byKey = new Dictionary<string, Probed>(StringComparer.OrdinalIgnoreCase);
        foreach (var (e, _) in entries)
        {
            if (e.Guid != Guid.Empty) { byKey[e.Guid.ToString()] = e; byKey[BytesText(e.Guid)] = e; }
            byKey["#" + e.Id.ToString(CultureInfo.InvariantCulture)] = e;  // an entry the id table names by its 32-bit id (a skill node)
        }
        foreach (var (key, idNode) in table)
        {
            if ((string?)idNode is not { } id) continue;
            var text = Read(registry, id, field);
            var holds = text != null && JsonNode.Parse(text) is JsonValue jv && jv.TryGetValue<double>(out _);
            var inWorld = byKey.TryGetValue(key, out var e);
            var path = inWorld || shown ? null : ConfigPathOf(new Probed(Guid.Empty, "", 0, null, null), row, paths[0]);
            var cfg = inWorld ? ConfigOf(e!, row, paths[0]) : null;
            var ofKind = inWorld ? cfg?.Kind : path is null ? null : ConfigKindOf(key, path);
            // an entry whose config reads but whose kind does not (a type kilnctl does not know) is unknown, never absent
            if (ConfigKind(ofKind, holds || cfg is not null, inWorld) is not { } kind) continue;
            counts[kind] = counts.GetValueOrDefault(kind) + 1;
            if (kind == "notInWorld") outside.Add(id);
        }
        notInWorld[$"{registry}.{field}"] = outside;
        Log.Info($"registry-proof-test: {registry}.{field}: config kinds over {table.Count} entries: " + string.Join(", ", counts.Select(p => $"{p.Key} {p.Value}")));
        var o = new JsonObject();
        foreach (var (k, v) in counts) o[k] = v;
        return o;
    }

    /// <summary>The game's config id of a Kiln impact config name (Kiln's translation, docs/kiln/services/gamedata.md); null for
    /// a name Kiln has no id for (no probe, never another config's id).</summary>
    private static string? ConfigId(string? config) => config switch
    {
        "ManaCost" => "0xaf236ece",
        "StaminaCost" => "0x727d7f78",
        // dev.32 J1c: a row that names its config by id (items.gem.damage's 0x5e34f09b), as regmap_check.py takes it; TM2 (R3c): or a
        // member of it (skills.amountPerLevel's 0x0a0c87e7.scaleFactor)
        { } c when System.Text.RegularExpressions.Regex.IsMatch(c, @"^0x[0-9a-f]{8}(\.[A-Za-z_][A-Za-z0-9_]*)?$") => c,
        _ => null,
    };

    /// <summary>G11b: items.toolWear's raw value, what kiln.items' per-use debit applies for the item now (kiln.toolwear status:
    /// the registry's value above the rules); -1 for the game's own one-point debit. Null when kiln.toolwear does not answer.</summary>
    private static JsonNode? ToolWearRaw(uint item)
    {
        try { return JsonValue.Create(Items.ToolWearStatus(new ItemId(item)).PerDebit ?? -1); }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException) { return null; }
    }

    /// <summary>A Kiln-valued row (items.toolWear; attr-gear: items.attackSpeed; 1.0: creatures.visibilityRange and
    /// fishing.catchCountFactor): no game member, its Kiln service's reading.</summary>
    internal static bool IsKilnValued(string? conv) => conv is "toolWear" or "actionSpeed" or "visibilityRange" or "fishingCatchCount";

    /// <summary>1.0: fishing.catchCountFactor's raw value, the factor kiln.fishing holds for the catch template (1: none).
    /// Null when kiln.fishing does not answer.</summary>
    private static JsonNode? CatchCountRaw(Guid template)
    {
        try
        {
            var read = typeof(Fishing).GetMethod("RegistryFactor", BindingFlags.NonPublic | BindingFlags.Static);
            return read?.Invoke(null, new object[] { template }) is float f ? JsonValue.Create((double)f) : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>dev.33.37: creatures.visibilityRange's raw value, kiln.world.relevance's effective custom visibility range for the
    /// template in metres (0: the game's own rule). Null when kiln.world.relevance is not available.</summary>
    private static JsonNode? VisibilityRangeRaw(Guid template)
    {
        try { return World.RelevanceRangeAvailable ? JsonValue.Create((double)World.GetTemplateVisibilityRange(template)) : null; }
        catch (Exception) { return null; }
    }

    /// <summary>attr-gear: items.attackSpeed's raw value, kiln.combat's registry factor for the item in effect (1: none), read
    /// after kiln.combat's own check of its registry table (it follows the table at its next service tick otherwise). Null when
    /// kiln.combat does not answer.</summary>
    private static JsonNode? ActionSpeedRaw(uint item)
    {
        try
        {
            typeof(ActionSpeed).Assembly.GetType("Kiln.ActionSpeedState")?.GetMethod("CheckRegistry", BindingFlags.NonPublic | BindingFlags.Static)?.Invoke(null, null);
            return JsonValue.Create(ActionSpeed.GetItem(new ItemId(item)));
        }
        catch (Exception) { return null; }
    }

    /// <summary>attr-gear: a tooltipRow row's loca id (its "row", 0x and 8 hex digits), 0 when it has none.</summary>
    internal static uint RowLoca(JsonObject row) =>
        (string?)row["row"] is { Length: 10 } t && uint.TryParse(t.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v) ? v : 0;

    /// <summary>attr-gear: the number of the item's tooltip row with this loca id as the game holds it now (Content.TooltipValues:
    /// the item's uiValues list in effect), null when the item has none.</summary>
    private static JsonNode? TooltipRowRaw(Probed e, uint loca)
    {
        try { return Content.TooltipValues(new ItemId(e.Id)).FirstOrDefault(r => r.LocaId == loca) is { } r ? JsonValue.Create((long)r.Raw) : null; }
        catch (Exception) { return null; }
    }

    /// <summary>A Kiln-valued row's raw values (items.toolWear): its one reading as it is (already a JSON value; null when the
    /// service did not answer).</summary>
    internal static JsonArray KilnRaw(JsonNode? reading) => new(reading);

    private static (bool Ok, bool Pending, int? PerDebit, string Reason) ToolWearStateOf(uint item)
    {
        try { return Items.ToolWearStatus(new ItemId(item)) is var s ? (s.Ok, s.Pending, s.PerDebit, s.Reason) : default; }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException) { return (false, false, null, e.Message); }
    }

    /// <summary>INT3b: why no tool is an items.toolWear candidate (kiln.toolwear status of every entry), and whether to sample it
    /// again once kiln.items has read the game's items: any tool still pending (PendingContent: the first pass runs at registries
    /// ready, before the items are read). The reasons by their token ("UnsupportedTool x4209"); a tool under an older rule is
    /// "an older rule".</summary>
    internal static (bool Later, string Why) ToolWearNoCandidate(IReadOnlyList<(bool Ok, bool Pending, int? PerDebit, string Reason)> states)
    {
        var why = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var (ok, _, perDebit, reason) in states)
        {
            var k = ok ? (perDebit is null ? "a candidate" : "an older rule") : reason.Length == 0 ? "no reason" : reason.Split(':')[0].Trim();
            why[k] = why.GetValueOrDefault(k) + 1;
        }
        return (states.Any(x => x.Pending), string.Join(", ", why.Select(p => $"{p.Key} x{p.Value}")));
    }

    private bool _toolWearLater;  // INT3b: items.toolWear's tools were pending at the first pass: sampled again in phase 2

    /// <summary>A probe that is a whole number (kilnctl takes only a fractional probe as float evidence and as a Sint32
    /// refusal).</summary>
    internal static bool IsWhole(JsonNode? probe) =>
        probe is JsonValue v && v.TryGetValue<double>(out var d) && Math.Abs(d - Math.Round(d)) == 0;

    /// <summary>Whether the live suite samples a row: its live rows; a registry with boot rows (storage) has its boot and
    /// read-only rows sampled in the boot generation (registry/proof.cpp), other registries' read-only rows here too.</summary>
    internal static bool LiveSuiteRow(string backend, bool registryHasBoot) => backend == "live" || (backend != "boot" && !registryHasBoot);

    private JsonObject Constants(JsonObject ids)
    {
        var o = new JsonObject();
        var bal = ids["balance"]?.AsObject().Select(p => (string?)p.Value).FirstOrDefault();
        if (bal is null) return o;
        foreach (var k in new[] { "gear.seed", "gear.creep", "gear.armorOffset", "gear.armorGradient" })
            if (Read("balance", bal, k) is { } t && double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) o[k] = d;
        return o;
    }

    // Live drop tables keep their stacks. Even a replacement with the same items in the same order is refused.
    // Use the public indexed field for both the list round trip and each leaf, including a lower chance retry.
    private static JsonArray SampleEdits(string registry, string id, string field, JsonNode whole, JsonNode probe)
    {
        if (registry == "drops")
        {
            if (field == "entries")
                return new JsonArray(Edit(registry, id, "entries[0].count.max", Leaf(probe[0]!.AsObject(), "count.max")!));
            return new JsonArray(Edit(registry, id, field.Replace("[]", "[0]"), probe));
        }
        var index = field.IndexOf("[].", StringComparison.Ordinal);
        if (index < 0) return new JsonArray(Edit(registry, id, field, probe));
        var copy = (JsonArray)whole.DeepClone();
        SetLeaf(copy[0]!.AsObject(), field[(index + 3)..], probe);
        return new JsonArray(Edit(registry, id, field[..index], copy));
    }

    /// <summary>One sample of a field: the first entry that reads (and, for a writable field, takes a probe).</summary>
    private JsonObject? SampleOf(string registry, string field, JsonObject row, List<string> paths, string backend,
                                 List<(Probed E, string Id)> entries, JsonObject rows, JsonObject idTables, string mode = "",
                                 JsonObject? unsampled = null)
    {
        var q = $"{registry}.{field}";
        var element = field.Contains("[].");
        var list = element ? field[..field.IndexOf("[].", StringComparison.Ordinal)] : "";
        var listPath = element ? ((string?)rows[list]?["paths"]?[0] ?? "") : "";
        var rawPaths = paths.Select(p => !element ? p : registry == "drops" ? $"[0].{p}" : $"{listPath}[0].{p}").ToList();
        var conv = (string?)row["conv"] ?? "";
        var leafName = element ? field[(field.IndexOf("[].", StringComparison.Ordinal) + 3)..] : field;
        // the table a reference names (the schema's target): items, input categories, perks, a bait template; others get no probe
        var table = conv is "ref" or "refList" || leafName == "debuff" ? leafName switch { "item" => "items", "category" => "inputCategories", "perks" => "perks", "favoriteBait" => "templates",
            "placedTemplate" => "templates", "ability" => "abilities", "debuff" => "buffs", _ => "" } : "";
        IReadOnlyList<string> ids = table.Length > 0 ? RefIds(idTables, leafName) : new List<string>();
        if (conv == "impactConfig" && (string?)row["config"] != "shown" && ConfigId((string?)row["config"]) is null)
        {
            Log.Info($"registry-proof-test: no sample of {q}: Kiln has no config id for {(string?)row["config"]}");
            return null;
        }
        // a structured value (list, reference, unlock...) is not one scalar member: its raw view is the entry's resource bytes;
        // a scalar of a recipe's list element (outputs[].count), which Content.Get does not address, from the game's stacks
        JsonArray RawOf(Probed e, AssetKey? key) => conv == "toolWear" ? KilnRaw(ToolWearRaw(e.Id)) :
            conv == "actionSpeed" ? KilnRaw(ActionSpeedRaw(e.Id)) :                         // attr-gear: kiln.combat's factor in effect
            conv == "visibilityRange" ? KilnRaw(VisibilityRangeRaw(e.Guid)) :               // dev.33.37: kiln.world.relevance's range in metres
            conv == "fishingCatchCount" ? KilnRaw(CatchCountRaw(e.Guid)) :                  // 1.0: kiln.fishing's factor
            conv == "tooltipRow" ? new JsonArray(TooltipRowRaw(e, RowLoca(row))) :         // attr-gear: the item's row by its loca id
            new(rawPaths.Select((p, i) => FlagsRaw(conv, conv == "impactConfig" ? ConfigOf(e, row, paths[0])?.Raw : Raw(e, p)) ?? (registry == "recipes" && element && Compared.Contains(conv) ? StackRaw(e, listPath, paths[i]) : null)
                ?? (Compared.Contains(conv) ? null : JsonValue.Create("resource:" + BytesSha(key)))).ToArray());
        var tries = 0;
        var why = new SortedDictionary<string, int>(StringComparer.Ordinal); // why the entries tried gave no sample (the log, when none did)
        void Skip(string reason) => why[reason] = why.GetValueOrDefault(reason) + 1;
        // a cost config is on few items (about 150 of 4,213): every entry is looked at for one of each kind
        // a creature's field is on some creatures only (a size of its own, an enemy's sight): every creature is looked at
        // attr-gear: a tooltip row is on some items only (the Attack Speed row on 405 of 4386): every item is looked at
        var candidates = mode.Length > 0 || DataOf(registry) != null || conv == "tooltipRow" ? entries : entries.Take(400);
        // a reference table the id table does not list (perks, input categories: their ids are written only when a model
        // decodes references): other ids of the same table as this field reads them on other entries (Kiln's own ids)
        if (table.Length > 0 && ids.Count == 0 && !element)
            ids = candidates.Select(x => Read(registry, x.Id, field)).Where(t => t != null).SelectMany(t => JsonNode.Parse(t!) switch
                {
                    JsonArray a => a.Select(n => n is JsonValue v && v.TryGetValue<string>(out var r) ? r : null),
                    JsonValue v when v.TryGetValue<string>(out var r) => new[] { r },
                    _ => Array.Empty<string?>(),
                }).Where(r => r != null).Cast<string>().Distinct().Take(64).ToList();
        if (backend != "live" && conv == "bool") candidates = candidates.OrderByDescending(x => Read(registry, x.Id, element ? list : field) == "true");
        // G11b: items.toolWear takes a value for a tool with an item entity and durability of its own, without an older tool wear
        // rule (whose cost kiln.items would report beside the registry's base)
        if (conv == "toolWear")
        {
            var states = entries.Select(x => (x.E, x.Id, S: ToolWearStateOf(x.E.Id))).ToList();
            candidates = states.Where(x => x.S is { Ok: true, PerDebit: null }).Select(x => (x.E, x.Id)).ToList();
            if (!candidates.Any())
            {
                var (later, reasons) = ToolWearNoCandidate(states.Select(x => x.S).ToList());
                _toolWearLater = later;
                Log.Info($"registry-proof-test: no sample of {q} ({entries.Count} entries) {(later ? "yet" : "")}: no tool is a candidate ({reasons})" +
                         (later ? "; sampled again once kiln.items has read the game's items" : ""));
                return null;
            }
        }
        foreach (var (e, id) in candidates)
        {
            if (mode.Length > 0)
            {
                if (ConfigOf(e, row, paths[0]) is not { Kind: { } kind }) { Skip("config kind unreadable"); continue; }
                if (kind != KindOfMode(mode)) continue;
            }
            var readText = Read(registry, id, element ? list : field, out var rc);
            if (readText is null) { Skip($"read rc={rc}"); continue; }
            var whole = JsonNode.Parse(readText);
            JsonNode? read = whole;
            if (registry == "drops" && whole is JsonArray dl && dl.Any(x => x is JsonObject o && ((string?)o["item"])?.StartsWith('#') == true))
            {
                Skip("a random-loot stack (no item) in the table"); // its item reads as no Kiln id: a table of plain stacks is sampled
                continue;
            }
            if (element)
            {
                if (whole is not JsonArray a || a.Count == 0 || a[0] is not JsonObject el) { Skip("an empty list"); continue; }
                read = Leaf(el, leafName);
                if (read is null) { Skip("element 0 has none"); continue; }
            }
            if (read is null || (read is JsonArray ra && ra.Count == 0)) { Skip("null or empty"); continue; }
            var s = new JsonObject { ["field"] = q, ["entry"] = id, ["element"] = element ? 0 : null, ["read"] = read.DeepClone() };
            var key = ResourceOf(registry, e);
            s["rawBefore"] = RawOf(e, key);
            var before = BytesSha(key);
            s["bytesBefore"] = before;
            if (backend != "live") return s; // read-only (and none): read only
            // a whole-number kind's round trip one more, its refusal half a step up, an unsigned kind's -1 (ConfigModeProbe); else
            // the row's usual probe (a fraction's, a time's)
            var probe = (mode.Length > 0 ? ConfigModeProbe(mode, read) : null) ?? ProbeOf(read, s["rawBefore"] as JsonArray, row, ids);
            if (mode.Length > 0) s["configKind"] = KindOfMode(mode);
            if (probe is null || JsonNode.DeepEquals(probe, read)) { Skip("no probe"); continue; } // another entry may take one
            // a fractional kind's round trip and a whole kind's refusal need a fraction (review of R3c: a whole probe is no evidence)
            if ((mode is "float" or "scaledFloat" || mode.EndsWith("-refusal", StringComparison.Ordinal)) && IsWhole(probe)) { Skip("a whole probe (no fractional evidence)"); continue; }
            var (ok, refusal, exactRefusal) = Change(SampleEdits(registry, id, field, whole!, probe), out var handle);
            // a float at the top of its range (a chance of 1.0): the parse refuses 1.25 x, sometimes without a reason text
            if (!ok && mode.Length == 0 && !IsDisagreement(refusal) && LowerProbe(read, row) is { } lower && !JsonNode.DeepEquals(lower, read))
            {
                probe = lower;  // the same entry with 0.75 x
                (ok, refusal, exactRefusal) = Change(SampleEdits(registry, id, field, whole!, probe), out handle);
            }
            // registry-followups 4: a save check refused the probe (a levels.min raised narrows the item's level range): the other
            // way on the same entry; an entry that cannot go that way is skipped without counting as a failed try (it says
            // nothing about the mapping), so the producer looks on to an entry that can (gear has a lowest level of 2 or more)
            if (!ok && mode.Length == 0 && IsSaveCheck(refusal))
            {
                if (SaveCheckProbe(read, row, refusal) is { } other && !JsonNode.DeepEquals(other, read))
                {
                    probe = other;
                    (ok, refusal, exactRefusal) = Change(SampleEdits(registry, id, field, whole!, probe), out handle);
                }
                if (!ok && IsSaveCheck(refusal)) { Skip("a save check refused the probe"); continue; }
            }
            s["probe"] = probe.DeepClone();
            if (IsRefusalMode(mode))
            {
                // a fraction refused with the exactness token; an unsigned kind's negative refused for its storage (never wrapped),
                // or by the field's schema range before it
                var negativeCode = mode.EndsWith("-negative", StringComparison.Ordinal) && !ok ? NegativeRefusalCode(refusal) : "";
                s["expectRefused"] = true;
                s["refused"] = !ok && (mode.EndsWith("-negative", StringComparison.Ordinal) ? negativeCode.Length > 0 : exactRefusal);
                s["refusalCode"] = mode.EndsWith("-negative", StringComparison.Ordinal) ? negativeCode : exactRefusal ? "not_exact" : "";
                s["refusalReason"] = refusal;
                s["readBack"] = JsonNode.Parse(Read(registry, id, field) ?? "null");
                s["rawAfter"] = RawOf(e, key);
                if (ok) s["reverted"] = Finish(handle, true).Outcome == Reverted;
                s["bytesAfter"] = BytesSha(key);
                return s; // accepting 2.5 on Sint32 is changed, even if its rounded read-back happens to equal the base
            }
            if (!ok && IsDisagreement(refusal))
            {
                // the mapping disagrees with the build: a sample with the error (kilnctl: changed), not missing evidence
                s["error"] = "the live back-end refused the probe: " + refusal;
                return s;
            }
            if (!ok)
            {
                // An entry without this config, an unmapped row or an out-of-range probe supplies no evidence.
                // Expected Sint32 refusals above are different: their exactness contract is explicitly tested.
                Skip("probe refused: " + refusal);
                if (++tries >= 20) break;
                continue;
            }
            var back = Read(registry, id, element ? list : field);
            var backNode = back is null ? null : JsonNode.Parse(back);
            s["readBack"] = element && backNode is JsonArray ba && ba.Count > 0 && ba[0] is JsonObject bel
                ? Leaf(bel, leafName)?.DeepClone() : backNode?.DeepClone();
            s["rawAfter"] = RawOf(e, key);
            var revert = Finish(handle, true);
            s["reverted"] = revert.Outcome == Reverted;
            s["bytesAfter"] = BytesSha(key);
            return s;
        }
        Log.Info($"registry-proof-test: no sample of {q} ({entries.Count} entries): " + (why.Count == 0 ? "no entry" : string.Join(", ", why.Select(p => $"{p.Key} x{p.Value}")))
                     + (backend == "live" && why.Count == 1 && why.Keys.First().StartsWith("read rc=", StringComparison.Ordinal) ? WriteWhy(registry, entries[0].Id, field, conv) : ""));
        if (unsampled != null && why.Count == 1 && why.ContainsKey("null or empty") && unsampled[q] is null) unsampled[q] = NoValue;
        return null; // no entry took a probe: unproven, not a disproof
    }

    /// <summary>Why kiln.registry.live refuses a live field it reads for no entry: one write of a value the field takes (a bool's
    /// true, unlock's always), its refusal for the log; reverted at once if it applies. Never a sample.</summary>
    private string WriteWhy(string registry, string id, string field, string conv)
    {
        JsonNode? v = conv switch { "bool" => JsonValue.Create(true), "unlock" => JsonValue.Create("always"), _ => null };
        if (v is null) return "";
        var (ok, refusal, _) = Change(registry, id, field, v, out var handle);
        if (!ok) return $"; a write to {id} is refused: {refusal}";
        Finish(handle, true);
        return $"; a write to {id} applies (reverted at once): the read alone fails";
    }

    /// <summary>The GUID's 16 bytes in memory order as GUID text (kiln.content's guid_text), next to .NET's ToString,
    /// which turns the first three groups around.</summary>
    private static string BytesText(Guid g)
    {
        var h = Convert.ToHexStringLower(g.ToByteArray());
        return $"{h[..8]}-{h[8..12]}-{h[12..16]}-{h[16..20]}-{h[20..]}";
    }

    /// <summary>An element's leaf: a flat key with dots first (kiln.registry.live's struct values: a drop entry's
    /// <c>"count.min"</c>), else nested objects.</summary>
    private static JsonNode? Leaf(JsonObject el, string leaf)
    {
        if (el.ContainsKey(leaf)) return el[leaf];
        JsonNode? cur = el;
        foreach (var part in leaf.Split('.')) cur = (cur as JsonObject)?[part];
        return cur;
    }

    private static void SetLeaf(JsonObject el, string leaf, JsonNode value)
    {
        if (el.ContainsKey(leaf) || !leaf.Contains('.')) { el[leaf] = value.DeepClone(); return; }
        var parts = leaf.Split('.');
        var cur = el;
        for (var i = 0; i < parts.Length - 1; i++) cur = (JsonObject)cur[parts[i]]!;
        cur[parts[^1]] = value.DeepClone();
    }

    /// <summary>A flags row's raw member as the list of the game's names (also one name or none); other rows as they are.</summary>
    private static JsonNode? FlagsRaw(string conv, JsonNode? raw) =>
        conv == "flags" && raw is JsonValue v && v.TryGetValue<string>(out var names) ? FlagNames(names) : raw;

    /// <summary>A bitmask's raw value: the list of the game's names kiln.content gives as text ("Common,Rare", "Epic", "").</summary>
    private static JsonArray FlagNames(string names) =>
        new(names.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(n => (JsonNode)JsonValue.Create(n)!).ToArray());

    /// <summary>A refusal of the registry's save checks (registry/saves.h: "&lt;place&gt;: saves: ... this edit was not applied"): the
    /// probe would change what saves hold in a way Kiln refuses (an item's level range narrowed), which says nothing about the
    /// mapping. Known by the place's ": saves: " alone: kiln.registry.live's reply cuts its reason to 192 bytes, so the end of
    /// the sentence is often not there (the 31.x lab run).</summary>
    private static bool IsSaveCheck(string refusal) => refusal.Contains(": saves: ", StringComparison.Ordinal);

    /// <summary>The probe the other way after a save check refused one (registry-followups 4): a whole number one lower, at 1 or
    /// more (a lowest level raised narrows the range; lowered, it widens it). Null for any other refusal, a fraction, or a
    /// number that cannot go lower.</summary>
    private static JsonNode? SaveCheckProbe(JsonNode? v, JsonObject row, string refusal) =>
        IsSaveCheck(refusal) && (string?)row["conv"] is "int" or "stackCount" && v is JsonValue n && n.TryGetValue<double>(out var d) &&
        d == Math.Floor(d) && d - 1 >= 1 ? JsonValue.Create((long)d - 1) : null;

    /// <summary>A second probe for a float the field's range refused at 1.25 x (a chance of 1.0, a block of 1.0): 0.75 x.
    /// Null for every other conversion (no second guess).</summary>
    private static JsonNode? LowerProbe(JsonNode? v, JsonObject row) =>
        (string?)row["conv"] == "float" && v is JsonValue f && f.TryGetValue<double>(out var x) && x != 0 ? JsonValue.Create(Math.Round(x * 0.75, 6)) : null;

    /// <summary>A loot roll's scaled stack (0x16db30 on 26430253): n x the world's loot amount, at least 1, at most
    /// <paramref name="maxScaled"/> (for a whole product; the game rounds a fraction up by chance).</summary>
    private static int ScaledCount(int n, double amount, int maxScaled) =>
        Math.Min(Math.Max((int)Math.Round(n * amount, MidpointRounding.AwayFromZero), 1), maxScaled);
}
