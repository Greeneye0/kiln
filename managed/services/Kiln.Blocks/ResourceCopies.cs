// SPDX-License-Identifier: MIT
// Boot resource copies (docs/kiln/modding/resource-patches.md, "Resource copies"): a mod's own changed copy of a game
// resource (such as a keen::VfxResource), served under a new GUID before the game reads its resources while leaving the
// original byte-for-byte untouched. Staged in Mod.OnBoot with BootDefinitions.For(boot).Define(name, new ResourceCopyBlock { ... }),
// or written in blocks/*.json ("resourceCopies"). Read back at runtime via ResourceCopies (kiln.resource_copies v1).
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kiln;

/// <summary>A mod's own changed copy of a game resource, made before the game reads its resources and served under a new
/// GUID while leaving the original untouched. Stage it in <see cref="Mod.OnBoot"/>:
/// <c>BootDefinitions.For(boot).Define("soft-dragon-fire", new ResourceCopyBlock { ... })</c>, or write it in
/// <c>blocks/*.json</c> under <c>"resourceCopies"</c>.
/// <para>Supports resource types the game looks up by GUID (such as <c>keen::VfxResource</c>,
/// <c>keen::RenderMaterialResource</c>, <c>keen::RenderModel</c>, <c>keen::SoundResource</c>,
/// <c>keen::ecs::TemplateResource</c>). Types the game loads only from a registry list or singleton table are refused with
/// the reason and what to use instead. If a field moved after a game update, Kiln warns and serves the unmodified base
/// resource under the copy's GUID instead of a broken copy.</para>
/// <para>Since mod API 0.2.80 (0.2.0-dev.33.37).</para></summary>
/// <example>
/// <code>
/// BootDefinitions.For(boot).Define("soft-dragon-fire", new ResourceCopyBlock
/// {
///     Resource = Guid.Parse("129ddc47-de2b-485d-88fb-79a861718878"),
///     Type = ResourceCopies.VfxType,
///     Set = { ["particles[25].maxCount"] = 64 },
/// });
/// </code>
/// </example>
public sealed record ResourceCopyBlock : IBlock
{
    /// <summary>The base game resource's GUID to copy from (read before any <c>resourcePatches</c> of this start run).</summary>
    public Guid Resource { get; init; }

    /// <summary>The resource's qualified type name, such as <c>keen::VfxResource</c>.</summary>
    public string Type { get; init; } = "";

    /// <summary>Optional GUID for the copy. When omitted, Kiln derives a deterministic GUID from the mod id, copy name and type
    /// (<see cref="ResourceCopies.DeriveGuid"/>; for <c>keen::VfxResource</c> this matches <see cref="VfxId.Named(string, string)"/>).
    /// Must differ from <see cref="Resource"/> and from every game resource or other copy's GUID.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? Guid { get; init; }

    /// <summary>The part index; 0 for nearly every type.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int Part { get; init; }

    /// <summary>Declares every effect of this copy client-local. Dedicated server processes skip it; clients, including hosts,
    /// apply it normally. False (the default) keeps shared behavior and is omitted from the document.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Personal { get; init; }

    /// <summary>Member path to value, using the same syntax and operations as <see cref="ResourcePatchBlock.Set"/>.</summary>
    public Dictionary<string, ResourceValue> Set { get; init; } = new(StringComparer.Ordinal);

    /// <summary>Zero-based particle indices to leave out of a VFX copy after other edits. A child and its emitter
    /// form one layer. An index past the end makes the entire copy fall back to the original.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<int>? OmitVfxLayers { get; init; }

    /// <summary>A template's components to take out, by type name.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? RemoveComponents { get; init; }

    /// <summary>Components of the game's types a template copy gets, zeroed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? AddComponents { get; init; }

    /// <summary>List path to values added at its end.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, ResourceListAppend>? Append { get; init; }

    /// <summary>Component type name to the GUID of another template it is copied from, whole.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, Guid>? CopyComponents { get; init; }

    /// <summary>List paths made empty, any element type.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Clear { get; init; }

    /// <summary>List path to the elements taken out of it, by member values or plain values.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, ResourceListRemove>? Remove { get; init; }

    /// <summary>List path to the values it holds afterwards, exactly.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, ResourceListReplace>? Replace { get; init; }

    /// <summary>What kiln.content would refuse in the copy's shape that Kiln.Blocks can see first; null when nothing.</summary>
    internal string? Problem()
    {
        if (Resource == System.Guid.Empty) return "resource: must be a non-empty base resource GUID";
        if (string.IsNullOrWhiteSpace(Type)) return "type: must name the resource's qualified type (e.g. keen::VfxResource)";
        if (Part < 0) return "part: must be 0 or greater";
        if (OmitVfxLayers != null && (Type != ResourceCopies.VfxType || OmitVfxLayers.Any(i => i < 0)))
            return "omitVfxLayers: use non-negative particle indices on a keen::VfxResource";
        if (Guid is { } g)
        {
            if (g == System.Guid.Empty) return "guid: must be a non-empty GUID when set";
            if (g == Resource) return "guid: a resource copy cannot use the base resource's own GUID (omit Guid for a derived GUID, or use ResourcePatchBlock)";
        }
        if (ResourceCopies.RegistryListedReason(Type) is { } reason)
            return $"UnsupportedCopyType: {Type} is {reason}";
        foreach (var (path, append) in Append ?? [])
        {
            if (append is null || append.Values is null || append.Values.Count == 0) return $"append \"{path}\": no values";
            if (append.Values.Any(v => v.IsChange))
                return $"append \"{path}\": a value is a number, a bool or an enum member's name, not a change of the game's value ({{ mul, add, min, max }})";
        }
        foreach (var (path, replace) in Replace ?? [])
        {
            if (replace is null || replace.Values is null || replace.Values.Count == 0) return $"replace \"{path}\": no values (Clear empties a list)";
            if (replace.Values.Any(v => v.IsChange))
                return $"replace \"{path}\": a value is a number, a bool or an enum member's name, not a change of the game's value ({{ mul, add, min, max }})";
        }
        foreach (var (path, remove) in Remove ?? [])
        {
            var where = remove?.Where is { Count: > 0 };
            var values = remove?.Values is { Count: > 0 };
            if (string.IsNullOrEmpty(path)) return "remove: a list path is empty";
            if (where == values) return $"remove \"{path}\": name the elements by their members (Where) or by value (Values), one of them";
            if ((remove!.Where?.Values.Any(v => v.IsChange) ?? false) || (remove.Values?.Any(v => v.IsChange) ?? false))
                return $"remove \"{path}\": a value is a number, a bool or an enum member's name, not a change of the game's value ({{ mul, add, min, max }})";
        }
        if (Clear?.Any(string.IsNullOrEmpty) == true) return "clear: a list path is empty";
        foreach (var (name, list) in new[] { ("removeComponents", RemoveComponents), ("addComponents", AddComponents) })
            if (list?.Any(string.IsNullOrEmpty) == true) return $"{name}: a component's type name is empty";
        foreach (var (name, from) in CopyComponents ?? [])
        {
            if (string.IsNullOrEmpty(name)) return "copyComponents: a component's type name is empty";
            if (from == System.Guid.Empty) return $"copyComponents \"{name}\": the template it is copied from is the empty GUID";
            if (from == Resource) return $"copyComponents \"{name}\": a component is copied from another template, not the base resource";
        }
        return null;
    }
}

/// <summary>Read-back of one boot resource copy in this process (from <c>kiln.resource_copies</c> v1). Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
/// <param name="Mod">The mod that defined the copy.</param>
/// <param name="Name">The copy's name inside its mod.</param>
/// <param name="Guid">The GUID under which the copy is served.</param>
/// <param name="BaseResource">The base game resource GUID the copy was made from.</param>
/// <param name="Type">The resource's qualified type name (e.g. <c>keen::VfxResource</c>).</param>
/// <param name="Part">The part index (usually 0).</param>
/// <param name="Personal">Whether the copy was declared client-local.</param>
/// <param name="Served">True when the copy was served into <c>kiln.assets</c> in this process.</param>
/// <param name="AllFieldsFit">True when every requested edit fit this game build (false when a field moved and the plain
/// unmodified base was served instead, or when serving failed). A ClientOnly row has no edits to check on the server.</param>
/// <param name="UsedFallback">True when a field moved or did not fit in this game build and Kiln served the plain unmodified
/// base resource under <paramref name="Guid"/> instead.</param>
/// <param name="ClientOnly">True on a dedicated server for a client-only resource type (such as <c>keen::VfxResource</c>):
/// recorded for read-back and parameter layouts here, served on Kiln clients.</param>
/// <param name="Changes">How many field writes or structural edits were applied to the copy (0 on plain copy or fallback).</param>
/// <param name="DataBytes">For <c>keen::VfxResource</c>, the copy's <c>gpuResourceData</c> size in bytes counted in
/// <c>kiln.vfx</c>'s effect data store; 0 for other types or when not served locally.</param>
/// <param name="Warning">Why Kiln fell back to the unmodified base, or null.</param>
/// <param name="Error">Why serving failed (e.g. missing base or existing GUID collision), or null.</param>
public sealed record ResourceCopyInfo(
    string Mod,
    string Name,
    Guid Guid,
    Guid BaseResource,
    string Type,
    int Part,
    bool Personal,
    bool Served,
    bool AllFieldsFit,
    bool UsedFallback,
    bool ClientOnly,
    int Changes,
    int DataBytes,
    string? Warning = null,
    string? Error = null)
{
    /// <summary><c>mod:name</c>, as blocks and other mods name it.</summary>
    public string QualifiedName => $"{Mod}:{Name}";

    /// <summary>What players or logs call this copy, never null or empty.</summary>
    public string DisplayName => DisplayNames.FromDebugName(Name ?? "") is { Length: > 0 } n ? n : Name ?? "";
}

/// <summary>Read-back and identity helpers for boot resource copies (<see cref="ResourceCopyBlock"/> and
/// <c>"resourceCopies"</c> in <c>blocks/*.json</c>). Reads <c>kiln.resource_copies</c> v1 on any thread. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
public static class ResourceCopies
{
    /// <summary>Qualified type name of game VFX resources (<c>keen::VfxResource</c>).</summary>
    public const string VfxType = "keen::VfxResource";

    /// <summary>True when <c>kiln.resource_copies</c> v1 is available in this process.</summary>
    [AnyThread]
    public static bool Available => ResourceCopiesNative.Here;

    /// <summary>Every boot resource copy recorded in this process: whose, of what, its GUID, whether it was served, and
    /// whether every field fit (or fell back to the unmodified base). Empty when none exist or before resources-ready.</summary>
    [AnyThread]
    public static IReadOnlyList<ResourceCopyInfo> All() => Read().Copies;

    /// <summary>What kiln.content answered: the copies, and before the game's resources are up the ones to come.</summary>
    internal sealed record Answer(bool Applied, IReadOnlyList<ResourceCopyInfo> Copies, IReadOnlyList<(string Mod, string Name, string Type, Guid Guid)> Planned)
    {
        /// <summary>Tests: the stand-in for the native table this came from.</summary>
        public Func<string?>? Source { get; init; }
    }

    // The copies are made once in a process, so the first answer after that stays: a play that names its effect by VfxIdOf parses nothing.
    private static volatile Answer? _made;

    private static Answer Read()
    {
        var source = ResourceCopiesNative.StateOverrideForTests;
        if (_made is { } made && ReferenceEquals(made.Source, source)) return made;
        var answer = ResourceCopiesReader.From(ResourceCopiesNative.State()) with { Source = source };
        if (answer.Applied) _made = answer;
        return answer;
    }

    private static (string? Mod, string Name) Split(string name, string? mod)
    {
        var colon = name.IndexOf(':');
        return colon > 0 ? (name[..colon], name[(colon + 1)..]) : (mod, name);
    }

    /// <summary>Finds one boot resource copy by name (<c>"soft-dragon-fire"</c> in <paramref name="mod"/> or the calling mod,
    /// or <c>"mod:name"</c>), or null when none matches.</summary>
    [AnyThread]
    public static ResourceCopyInfo? Find(string name, string? mod = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var (owner, local) = Split(name, mod);
        owner ??= BlocksBridge.CallerModId;
        if (string.IsNullOrEmpty(owner)) return null;
        return All().FirstOrDefault(c => string.Equals(c.Mod, owner, StringComparison.Ordinal) &&
                                         string.Equals(c.Name, local, StringComparison.Ordinal));
    }

    /// <summary>Finds one boot resource copy by its served GUID, or null when none matches. Copies of different types or
    /// parts can share a GUID: name the <paramref name="type"/> (such as <see cref="VfxType"/>) to ask for that one. Without
    /// it the first is given.</summary>
    [AnyThread]
    public static ResourceCopyInfo? Find(Guid guid, string? type = null) =>
        guid == Guid.Empty ? null : All().FirstOrDefault(c => c.Guid == guid && (type is null || string.Equals(c.Type, type, StringComparison.Ordinal)));

    /// <summary>The deterministic GUID Kiln assigns to a copy when <see cref="ResourceCopyBlock.Guid"/> is omitted:
    /// UUIDv5 under Kiln's block namespace with kind <c>"vfx"</c> for <see cref="VfxType"/> (matching
    /// <see cref="VfxId.Named(string, string)"/>) and <c>"resourceCopy"</c> for other types.</summary>
    [AnyThread]
    public static Guid DeriveGuid(string modId, string name, string type)
    {
        ArgumentException.ThrowIfNullOrEmpty(modId);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(type);
        var kind = string.Equals(type, VfxType, StringComparison.Ordinal) ? "vfx" : "resourceCopy";
        return BlockIds.Derive(modId, kind, name);
    }

    /// <summary>The <see cref="VfxId"/> of a copied game VFX (<see cref="VfxType"/>): the GUID the copy was given, else
    /// <see cref="DeriveGuid"/>. Works from <c>OnLoad</c> on, also before the copy is made. In <c>OnBoot</c> only a copy
    /// without a GUID of its own is known here. Cheap enough for every play. Pass to <see cref="Vfx"/> play calls,
    /// <see cref="Vfx.Layout"/> or <see cref="VfxCloneExtensions.WithVfxParameters"/>.</summary>
    /// <exception cref="InvalidOperationException">Kiln recorded a failure serving this effect.</exception>
    [AnyThread]
    public static VfxId VfxIdOf(string modId, string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(modId);
        ArgumentException.ThrowIfNullOrEmpty(name);
        var (owner, local) = Split(name, modId);
        var state = Read();
        foreach (var info in state.Copies)
        {
            if (info.Mod != owner || info.Name != local || info.Type != VfxType) continue;
            if (!info.Served && !info.ClientOnly)
                throw new InvalidOperationException($"{info.QualifiedName}: {info.Error ?? "this effect copy was not served"}");
            return VfxId.Of(info.Guid);
        }
        foreach (var planned in state.Planned)
            if (planned.Mod == owner && planned.Name == local && planned.Type == VfxType) return VfxId.Of(planned.Guid);
        return VfxId.Of(DeriveGuid(owner!, local, VfxType));
    }

    /// <inheritdoc cref="VfxIdOf(string, string)"/>
    [AnyThread]
    public static VfxId VfxIdOf(ModContext mod, string name)
    {
        ArgumentNullException.ThrowIfNull(mod);
        return VfxIdOf(mod.Info.Id, name);
    }

    // Matches native/services/content/resource_copy.hpp registry_listed_reason().
    internal static string? RegistryListedReason(string type) => type switch
    {
        "keen::ItemInfo" =>
            "found by the game only through ItemRegistryResource's item list; a copy under a new GUID is never loaded (define an item block or Content.DefineItem instead)",
        "keen::RecipeInfo" =>
            "found by the game only through RecipeRegistryResource's recipe list; a copy under a new GUID is never loaded (define a recipe block or Content.DefineRecipe instead)",
        "keen::Perk" =>
            "found by the game only through PerkRegistry (indexed from its perk list); a copy under a new GUID is never registered (define a perk block or clone a perk with Content.Clone instead)",
        "keen::actor::ActorSequenceResource" =>
            "found by the game only through ActionSequenceRegistry (indexed from its sequence list); a copy under a new GUID is never registered (clone a sequence with Content.Clone instead)",
        "keen::BuffType" or "keen::BuffTypeCollectionResource" =>
            "buffs are found only inside the single BuffTypeCollectionResource; a copy under a new GUID is never read (define a status block or clone a buff instead)",
        "keen::BalancingTable" or "keen::SkillTreeResource" or "keen::ItemRegistryResource" or
        "keen::RecipeRegistryResource" or "keen::LootableItemsResource" or
        "keen::DefaultLootLabelCollectionResource" or "keen::EnemyArsenalRegistryResource" or
        "keen::GameKnowledgeResource" or "keen::LocaTagCollectionResource" or
        "keen::FbUiBundle" or "keen::SceneResource" or "keen::WaterWorldResource" =>
            "read by the game as a single table or registry list under one fixed key; a copy under a new GUID is never read (use resourcePatches to change the game's resource)",
        _ => null,
    };
}

/// <summary>Parses <c>kiln.resource_copies</c> state JSON (pure: tested offline).</summary>
internal static class ResourceCopiesReader
{
    internal static ResourceCopies.Answer From(string? json)
    {
        if (string.IsNullOrEmpty(json)) return new(false, [], []);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var applied = root.TryGetProperty("applied", out var done) && done.ValueKind == JsonValueKind.True;
        var planned = new List<(string, string, string, Guid)>();
        if (root.TryGetProperty("planned", out var toCome) && toCome.ValueKind == JsonValueKind.Array)
            foreach (var p in toCome.EnumerateArray())
                if (p.TryGetProperty("guid", out var id) && Guid.TryParse(id.GetString(), out var to))
                    planned.Add((p.GetProperty("mod").GetString() ?? "", p.GetProperty("name").GetString() ?? "", p.GetProperty("type").GetString() ?? "", to));
        if (!root.TryGetProperty("copies", out var copies) || copies.ValueKind != JsonValueKind.Array) return new(applied, [], planned);
        var list = new List<ResourceCopyInfo>();
        foreach (var c in copies.EnumerateArray())
        {
            if (c.ValueKind != JsonValueKind.Object) continue;
            if (!c.TryGetProperty("guid", out var gEl) || !Guid.TryParse(gEl.GetString(), out var guid)) continue;
            if (!c.TryGetProperty("base", out var bEl) || !Guid.TryParse(bEl.GetString(), out var baseGuid)) continue;
            static string Str(JsonElement o, string k) => o.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            static string? OptStr(JsonElement o, string k) => o.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            static bool Bool(JsonElement o, string k) => o.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.True;
            static int Int(JsonElement o, string k) => o.TryGetProperty(k, out var v) && v.TryGetInt32(out var n) ? n : 0;
            list.Add(new ResourceCopyInfo(
                Mod: Str(c, "mod"),
                Name: Str(c, "name"),
                Guid: guid,
                BaseResource: baseGuid,
                Type: Str(c, "type"),
                Part: Int(c, "part"),
                Personal: Bool(c, "personal"),
                Served: Bool(c, "served"),
                AllFieldsFit: Bool(c, "allFieldsFit"),
                UsedFallback: Bool(c, "fallback"),
                ClientOnly: Bool(c, "clientOnly"),
                Changes: Int(c, "changes"),
                DataBytes: Int(c, "dataBytes"),
                Warning: OptStr(c, "warning"),
                Error: OptStr(c, "error")));
        }
        return new(applied, list.AsReadOnly(), planned);
    }
}
