// SPDX-License-Identifier: MIT
// blocks/*.json: the same blocks, the same shape. A file has one object per kind, block name -> block; a field that takes a block takes
// it inline or by name. System.Text.Json fills the same records C# writes, so every block type works here with no loader code of its
// own. Errors name the file, the block and the field; the file's other blocks still load.
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kiln;

internal static class BlockJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        AllowOutOfOrderMetadataProperties = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase), new Vec3Converter(), new QuatConverter(), new NativeRefJsonConverter() },
    };

    /// <summary>The strict options every block is read with (Kinds/KindJson.cs clones them per registered kind).</summary>
    internal static JsonSerializerOptions SharedOptions => Options;

    /// <summary>The record type of every section: what Kiln compiles itself.</summary>
    internal static IEnumerable<Type> KindTypes()
    {
        foreach (var (_, make) in Kinds)
            yield return make.Method.IsGenericMethod ? make.Method.GetGenericArguments()[0] : make.Method.Name == nameof(MakeVfx) ? typeof(VfxBlock) : typeof(MaterialBlock);
    }

    /// <summary>The blocks/*.json section of a record type (BootDefinitions names a kind it refuses); null for none.</summary>
    internal static string? SectionOf(Type type)
    {
        foreach (var (section, make) in Kinds)
            if ((make.Method.IsGenericMethod ? make.Method.GetGenericArguments()[0] : make.Method.Name == nameof(MakeVfx) ? typeof(VfxBlock) : typeof(MaterialBlock)) == type)
                return section;
        return null;
    }

    private static readonly JsonDocumentOptions Doc = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    // The limits of a mod's own blocks/ folder, as in native/services/vfx/generated.h.
    internal const int MaxEntries = 4096, MaxFiles = 256, MaxFileBytes = 16 << 20;
    internal const long MaxTotalBytes = 64L << 20;

    private static readonly (string Section, Func<ModBlocks, string, JsonElement, BlockHandle> Make)[] Kinds =
    [
        ("statuses", Make<StatusBlock>), ("effects", Make<EffectBlock>), ("spells", Make<SpellBlock>), ("weapons", Make<WeaponBlock>), ("vfx", MakeVfx), ("materials", MakeMaterial), ("screenEffects", Make<ScreenEffectBlock>), ("sounds", Make<SoundBlock>), .. WorldJson.Kinds, .. ItemJson.Kinds, .. AbilityJson.Kinds, .. FurnitureJson.Kinds, .. NpcJson.Kinds, .. QuestBlockJson.Kinds, .. UiJson.Kinds,
        .. RoutineJson.Kinds, .. PetJson.Kinds, .. TamingBlockJson.Kinds,
        ("buildingTools", Make<BuildingToolBlock>), ("terrainBrushes", Make<TerrainBrushBlock>), ("toolMaterialPools", Make<ToolMaterialPoolBlock>),
        ("affixes", Make<AffixBlock>), ("affixPools", Make<AffixPoolBlock>), ("rarityRolls", Make<RarityRollBlock>), ("rarityUpgrades", Make<RarityUpgradeBlock>),
        ("gameFurniture", Make<GameFurnitureBlock>),
        ("characterColors", Make<CharacterColorBlock>), ("characterPresets", Make<CharacterPresetBlock>),
    ];

    /// <summary>One block as blocks/*.json writes it (tests).</summary>
    internal static T Parse<T>(string json) where T : class, IBlock => JsonSerializer.Deserialize<T>(json, Options) ?? throw new JsonException("null");

    internal static BlockHandle Make<T>(ModBlocks mod, string name, JsonElement e) where T : class, IBlock =>
        Compiler.Define(mod, name, e.Deserialize<T>(Options) ?? throw new JsonException("null"));

    private static BlockHandle MakeVfx(ModBlocks mod, string name, JsonElement e) => MakeBuilderBlock<VfxBlock>(mod, name, e);
    private static BlockHandle MakeMaterial(ModBlocks mod, string name, JsonElement e) => MakeBuilderBlock<MaterialBlock>(mod, name, e);

    // kiln.vfx read these sections at boot. Give the builder the same text, only for this
    // definition. A failed parse or validation must not pass it to a retry from code.
    private static BlockHandle MakeBuilderBlock<T>(ModBlocks mod, string name, JsonElement e) where T : class, IBlock
    {
        mod.VfxRaw[name] = e.GetRawText();
        try { return Make<T>(mod, name, e); }
        finally { mod.VfxRaw.Remove(name); }
    }

    // Read binds each pending data name to DataEntry.Compile. Inspect the selected entry
    // without running it. A forward reference in a particle must not register a material.
    internal static bool IsTransparentMaterial(ModBlocks mod, string name) =>
        mod.Authored.Pending.TryGetValue(name, out var pending) && pending.Target is DataEntry { Section: "materials" } entry
            ? entry.IsSurface
            : mod.TryHandle(name, out var handle) && handle is MaterialBlockHandle { Block.Kind: MaterialKind.Transparent };

    private static IEnumerable<string> BlockNames(string directory, bool followLinks)
    {
        if (followLinks)
        {
            foreach (var file in Directory.EnumerateFileSystemEntries(Path.Combine(directory, "blocks")))
                yield return Path.GetFileName(file);
            yield break;
        }
        using var dir = ModFileDirectory.OpenPackage(directory, "blocks");
        if (dir is not null) foreach (var entry in dir.Entries()) yield return entry.Name;
    }

    /// <summary>Reads a mod's blocks/*.json and compiles nothing yet: each block waits, and a reference by name compiles it. So the mod's code can name its data files'
    /// blocks from its first <see cref="Blocks.Define{T}"/> on, and a data block can name a block its code defined before.</summary>
    public static void Read(ModBlocks mod, string directory, bool duringRegistration = false)
    {
        directory = ModFiles.ContentDirectory(directory, out var followLinks);
        if (mod.Data != null) return;
        var data = mod.Data = new DataFiles();
        var dir = Path.Combine(directory, "blocks");
        if (!Directory.Exists(dir)) return;
        var docs = data.Docs;
        var entries = data.Entries;
        var unsupportedFormat = new HashSet<string>();
        // A mod's folder is input from the internet. The bounds are the ones kiln.vfx's boot reader has for the same
        // files (native/services/vfx/generated.h), so both sides refuse the same folders: the listing stops at
        // MaxEntries (never the whole listing of a folder with millions of names), at most MaxFiles JSON files of
        // MaxFileBytes each and MaxTotalBytes in all. Folder mods follow their deployment links; package content
        // refuses links (BakedFiles.Read). Nesting is bounded by the JSON reader itself (64).
        var names = new List<string>();
        try
        {
            var seen = 0;
            foreach (var name in BlockNames(directory, followLinks))
            {
                if (++seen > MaxEntries)
                {
                    Fail(mod, $"blocks/ holds more than {MaxEntries} entries: none of its block files are read");
                    return;
                }
                if (name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) names.Add(name);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Fail(mod, $"blocks/ could not be listed: {e.Message}");
            return;
        }
        if (names.Count > MaxFiles)
        {
            Fail(mod, $"blocks/ holds {names.Count} JSON files, more than {MaxFiles}: none are read");
            return;
        }
        long total = 0;
        foreach (var fileName in names.OrderBy(x => x, StringComparer.Ordinal))
        {
            var rel = $"blocks/{fileName}";
            try
            {
                var text = ReadFile(directory, rel, followLinks);
                if (text is null)
                {
                    Fail(mod, $"{rel} is not read: it is larger than {MaxFileBytes >> 20} MiB, reached through a link, or could not be opened");
                    continue;
                }
                total += text.Length;
                if (total > MaxTotalBytes)
                {
                    Fail(mod, $"{rel} and the files after it are not read: blocks/ holds more than {MaxTotalBytes >> 20} MiB of block files");
                    break;
                }
                var doc = JsonDocument.Parse(text, Doc);
                docs.Add(doc);
                foreach (var p in doc.RootElement.EnumerateObject())
                {
                    if (p.Name is "format" or "comment" or "$schema") continue;
                    // resource patches and copies are not blocks: kiln.content reads these sections itself, in a boot generation (docs/kiln/modding/resource-patches.md)
                    if (p.Name is "resourcePatches" or "baseRules" or "villagerCombat") continue;  // baseRules (0.2.0-dev.31), villagerCombat (0.2.0-dev.31.33): kiln.content's too
                    if (p.Name == "resourceCopies")
                    {
                        if (p.Value.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var entry in p.Value.EnumerateObject())
                            {
                                if (entry.Value.ValueKind != JsonValueKind.Object) continue;
                                if (!entry.Value.TryGetProperty("resource", out var resEl) || resEl.ValueKind != JsonValueKind.String || !Guid.TryParse(resEl.GetString(), out var baseGuid)) continue;
                                if (!entry.Value.TryGetProperty("type", out var typeEl) || typeEl.ValueKind != JsonValueKind.String || typeEl.GetString() is not { Length: > 0 } copyType) continue;
                                Guid copyGuid;
                                if (entry.Value.TryGetProperty("guid", out var gEl) && gEl.ValueKind != JsonValueKind.Null)  // null: derived, as kiln.content reads it
                                {
                                    if (gEl.ValueKind != JsonValueKind.String || !Guid.TryParse(gEl.GetString(), out copyGuid)) continue;
                                }
                                else
                                    copyGuid = ResourceCopies.DeriveGuid(mod.Id, entry.Name, copyType);
                                mod.ResourceCopies[entry.Name] = (copyGuid, baseGuid, copyType);
                            }
                        }
                        continue;
                    }
                    // other mods' stats this mod's UI blocks show (dossier 09 §4.3): a declared type, not a permission
                    if (p.Name == "statImports")
                    {
                        if (p.Value.ValueKind != JsonValueKind.Array) { Fail(mod, $"{rel}: \"statImports\" is a list of \"mod:id\" names"); continue; }
                        foreach (var item in p.Value.EnumerateArray())
                        {
                            var s = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                            var colon = s?.IndexOf(':') ?? -1;
                            if (s == null || colon <= 0 || colon == s.Length - 1) { Fail(mod, $"{rel}: statImports: {item.GetRawText()} is not \"mod:id\""); continue; }
                            UiStats.Import(mod.Id, new ModValueKey(s[..colon], s[(colon + 1)..]));
                        }
                        continue;
                    }
                    // what kind of buff a buff is (since 0.2.0-dev.32.37): buff -> tags, beside Kiln's table from the game's data
                    if (p.Name == "buffTags")
                    {
                        if (p.Value.ValueKind != JsonValueKind.Object) { Fail(mod, $"{rel}: \"buffTags\" is an object of buff -> list of tags"); continue; }
                        foreach (var entry in p.Value.EnumerateObject())
                        {
                            if (!BuffId.TryParse(entry.Name, out var buff)) { Fail(mod, $"{rel}: buffTags: \"{entry.Name}\" names no buff (0x and 8 hex digits, game:buff_<id> or a GUID; a status of this mod says its own tags)"); continue; }
                            if (entry.Value.ValueKind != JsonValueKind.Array) { Fail(mod, $"{rel}: buffTags.{entry.Name} is a list of tags"); continue; }
                            foreach (var item in entry.Value.EnumerateArray())
                            {
                                if (item.ValueKind != JsonValueKind.String || !BuffTag.TryParse(item.GetString(), out var tag)) { Fail(mod, $"{rel}: buffTags.{entry.Name}: {item.GetRawText()} is no buff tag: a word of letters, digits and -"); continue; }
                                StatusHooks.AddTag(mod.Id, buff, tag);
                            }
                        }
                        continue;
                    }
                    var kind = Kinds.FirstOrDefault(k => k.Section == p.Name);
                    // "provider-mod:plural": a kind another mod registered (Blocks.RegisterKind). Its provider is a dependency, so it loaded first.
                    if (kind.Make == null && KindRegistry.IsExternalSection(p.Name))
                    {
                        if (KindRegistry.FindSection(p.Name) is not { } external)
                        {
                            Fail(mod, $"{rel}: \"{p.Name}\" is a block kind of mod {p.Name[..p.Name.IndexOf(':')]}, and no such kind is registered: is that mod in this mod's dependencies, and loaded?");
                            continue;
                        }
                        kind = (p.Name, (m, name, e) => KindDefine.FromJson(m, external, name, e));
                    }
                    if (kind.Make == null)
                    {
                        Fail(mod, $"{rel}: \"{p.Name}\" is not a kind of block; there are {string.Join(", ", Kinds.Select(k => k.Section))}");
                        continue;
                    }
                    // a section is an object of block name -> block; anything else costs that section, not the file's others or the later files
                    if (p.Value.ValueKind != JsonValueKind.Object)
                    {
                        var shape = p.Value.ValueKind switch { JsonValueKind.Array => "a list", JsonValueKind.String => "a string", JsonValueKind.Number => "a number", _ => p.Value.GetRawText() };
                        Fail(mod, $"{rel}: \"{p.Name}\" is {shape}, not an object of block name -> block: none of its blocks are read");
                        continue;
                    }
                    if (p.Name == "materials" && doc.RootElement.TryGetProperty("format", out var format) &&
                        (format.ValueKind != JsonValueKind.Number || !format.TryGetInt32(out var version) || version != 1))
                        unsupportedFormat.Add(rel);
                    // Boot sees only the last materials object in a file. Keep the
                    // earlier entries for progress, without reserving names or ids.
                    var shadowed = p.Name == "materials" && !p.Value.Equals(doc.RootElement.GetProperty("materials"));
                    foreach (var b in p.Value.EnumerateObject())
                    {
                        var entry = new DataEntry(mod, rel, p.Name, b.Name, b.Value, kind.Make) { ShadowedMaterial = shadowed };
                        if (!shadowed) mod.Pending[entry.Name] = entry.Compile;
                        entries.Add(entry);
                    }
                }
            }
            // A bad root or unreadable sibling must not make an optional registration throw out of OnLoad.
            // Keep the ordinary data pass's interruption and progress semantics.
            catch (Exception e) when (e is JsonException or IOException ||
                                      (duringRegistration && e is InvalidOperationException or UnauthorizedAccessException))
            {
                Fail(mod, $"{rel}: {e.Message}");
            }
        }

        // Boot reads one JSON object per file (last value of a repeated key), then takes
        // the first valid definition across files. A particle can precede even the first
        // rejected definition. Select its pending material without registering anything.
        var materials = entries.Where(e => e.Section == "materials" && !e.ShadowedMaterial).ToArray();
        if (materials.Length == 0) return;
        // A duplicate ordinary name may switch ids via "was", taking a Grid's
        // id or hiding its real owner. Include every name that asks for such an
        // id. Unrelated ordinary redefinitions retain their existing order.
        var gridIds = materials.Where(e => e.IsSurface).Select(e => e.MaterialIdName).ToHashSet();
        var conflicts = materials.Where(e => gridIds.Contains(e.MaterialIdName)).Select(e => e.Name).ToHashSet();
        foreach (var name in conflicts) mod.Pending.TryRemove(name, out _);
        // An OnLoad definition may itself be the first Grid. Keep the same
        // admitted ids for it until the data pass takes over.
        var claimed = data.MaterialOwners;
        var chosen = new HashSet<string>();
        // Ordered JSON replaces a repeated value at the key's first position.
        foreach (var group in materials.GroupBy(e => (e.File, e.Name)))
        {
            var entry = group.Last();
            entry.KeepFirstMaterial = conflicts.Contains(entry.Name);
            if (entry.KeepFirstMaterial)
                foreach (var previous in group) previous.ShadowedMaterial = previous != entry;
            if (chosen.Contains(entry.Name) || !entry.CanSelectMaterial(unsupportedFormat.Contains(entry.File), claimed)) continue;
            chosen.Add(entry.Name);
            if (entry.KeepFirstMaterial) mod.Pending[entry.Name] = entry.Compile;
        }
    }

    // A byte order mark (some Windows editors write one) is not part of the JSON: kiln.vfx skips it at boot, JsonDocument refuses it in a string.
    private static string? ReadFile(string directory, string rel, bool followLinks)
    {
        var text = BakedFiles.Read(directory, rel, MaxFileBytes, followLinks);
        return text is ['\uFEFF', ..] ? text[1..] : text;
    }

    /// <summary>How many blocks <see cref="Read"/> would make an entry for in a mod's blocks/*.json, for progress.json's count only: the same
    /// files, order, bounds and sections (<see cref="Kinds"/>), no side effect, no log line. A file it cannot read or that has another
    /// shape counts 0; any failure of the whole, out of memory included, is the caller's to catch (BlocksStartup: no total).</summary>
    internal static ulong CountEntries(string directory)
    {
        directory = ModFiles.ContentDirectory(directory, out var followLinks);
        var dir = Path.Combine(directory, "blocks");
        if (!Directory.Exists(dir)) return 0;
        var names = new List<string>();
        var seen = 0;
        try
        {
            foreach (var name in BlockNames(directory, followLinks))
            {
                if (++seen > MaxEntries) return 0;
                if (name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) names.Add(name);
            }
        }
        catch (IOException) when (!followLinks) { return 0; }
        if (names.Count > MaxFiles) return 0;
        ulong n = 0;
        long total = 0;
        foreach (var fileName in names.OrderBy(x => x, StringComparer.Ordinal))
        {
            try
            {
                var text = ReadFile(directory, $"blocks/{fileName}", followLinks);
                if (text is null) continue;
                if ((total += text.Length) > MaxTotalBytes) break;
                using var doc = JsonDocument.Parse(text, Doc);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                foreach (var p in doc.RootElement.EnumerateObject())
                    if (p.Value.ValueKind == JsonValueKind.Object && (Kinds.Any(k => k.Section == p.Name) || KindRegistry.FindSection(p.Name) != null))
                        foreach (var _ in p.Value.EnumerateObject()) n++;
            }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
            {
            }
        }
        return n;
    }

    /// <summary>Compiles a mod's blocks/*.json: what <see cref="Read"/> read, or reads it now. Returns how many blocks it defined. Any thread that may touch content (the tick thread).</summary>
    public static int LoadMod(ModBlocks mod, string directory, Action<string, string>? each = null)
    {
        if (mod.DataLoaded) return 0;
        Read(mod, directory);
        using var data = mod.Data!;
        mod.Data = null;
        mod.DataLoaded = true;
        var n = 0;
        var selected = new HashSet<string>();
        var failed = new List<(string Name, string Message)>();
        foreach (var entry in data.Entries)
        {
            var (file, section, name) = (entry.File, entry.Section, entry.Name);
            void Left(string message, string why, string? needs = null, string? label = null)
            {
                mod.Broken[name] = new(label ?? $"{section} {name}", why, needs);
                lock (mod.Errors) mod.Errors.Add(message);
                mod.ReportDirty = true;
                failed.Add((name, message));
            }
            each?.Invoke(section, name);
            if (entry.ShadowedMaterial || entry.KeepFirstMaterial && selected.Contains(name)) continue;
            try
            {
                mod.Compiling.Add(name);
                Compiler.AffixDataPass(mod, name, entry.Compile(), file);
                if (entry.KeepFirstMaterial) selected.Add(name);
                n++;
            }
            catch (JsonException e)
            {
                Left($"{file}: {section}.{name}{(e.Path is { Length: > 1 } p ? p[1..] : "")}: {e.Message}", e.Message);
            }
            catch (BlockError e)
            {
                // "creature fox": the error's own label, without what a part written in place adds to it
                Left($"{file}: {e.Message}", e.Message, e.Needs, e.Block.EndsWith(" " + name, StringComparison.Ordinal) ? e.Block : null);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or InvalidOperationException or KeyNotFoundException)
            {
                Left($"{file}: {section}.{name}: {e.Message}", e.Message);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // anything else of this one block is its error too: the mod's other blocks and files still load
                Left($"{file}: {section}.{name}: {e.GetType().Name}: {e.Message}", $"{e.GetType().Name}: {e.Message}");
            }
            finally
            {
                mod.Compiling.Remove(name);
                // A rejected earlier file must not remove the later pending winner.
                if (!entry.KeepFirstMaterial || selected.Contains(name) ||
                    (mod.Pending.TryGetValue(name, out var pending) && pending.Target == entry))
                    mod.Pending.TryRemove(name, out _);
            }
        }
        LeftOutBlocks.Say(mod, failed);
        return n;
    }

    /// <summary>One block's compile, also when code names it first. The compilers say what is wrong with BlockError (and
    /// the exceptions LoadMod names); an exception of a kind nobody foresaw (a NullReferenceException of a field left
    /// null) becomes that block's BlockError, never the end of the mod's other blocks and files.</summary>
    private static BlockHandle CompileOne(ModBlocks mod, string section, string name, JsonElement value, Func<ModBlocks, string, JsonElement, BlockHandle> make)
    {
        try
        {
            return make(mod, name, value);
        }
        catch (Exception e) when (e is not (JsonException or ArgumentException or NotSupportedException or InvalidOperationException or KeyNotFoundException or OutOfMemoryException))
        {
            throw new BlockError($"{section}.{name}", null, $"could not be compiled: {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>Drop cached data of the old lifetime. A revoked mod owner must never be reused by the next data pass.
    /// A data-only mod's blocks are under an owner of Kiln's own (the host revokes only a code mod's): it is revoked here,
    /// so the mod's layers, definitions and rules go with it as a code mod's do, and the next load makes a new one. Where
    /// the backend cannot revoke (no core), the owner is kept as before.</summary>
    internal static void Unloaded(ModBlocks mod)
    {
        var owner = mod.Owner;
        var ownedByMod = mod.OwnedByMod;
        var load = mod.LoadInfo;
        var service = ownedByMod ? mod.DataOwner : owner;
        if (service is > 0) NewContent.ForgetLooks(service.Value);
        mod.Reset();
        if (mod.Owner != owner || mod.OwnedByMod != ownedByMod || mod.LoadInfo != load) return;

        // Reset and revocation can both run callbacks. Detach first so a new load cannot take
        // the retiring service owner, or have its own owner cleared when the callback returns.
        mod.LoadInfo = null;
        mod.WatchedOwner = null;
        mod.DataOwner = null;
        mod.Owner = 0;
        mod.OwnedByMod = false;
        if (service is not > 0 || RevokeServiceOwner(service.Value)) return;
        if (mod.Owner == 0 && !mod.OwnedByMod) mod.Owner = service.Value;
        else if (mod.OwnedByMod && mod.Owner != service.Value) mod.DataOwner ??= service;
    }

    /// <summary>Revokes a data-only mod's service owner. False: this backend cannot. Tests replace it.</summary>
    internal static Func<ulong, bool> RevokeServiceOwner = owner =>
    {
        try
        {
            if (!Backend.Current.CanRevokeOwners) return false;
            Backend.Current.OwnerRevoke(owner);
            return true;
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException) { return false; }
    };

    // Named lookups and the full data pass must see the same pending definition and the same compiled handle.
    internal sealed class DataEntry(ModBlocks mod, string file, string section, string name, JsonElement value,
        Func<ModBlocks, string, JsonElement, BlockHandle> make)
    {
        internal readonly string File = file, Section = section, Name = name;
        internal JsonElement Value { get; private set; } = value;
        internal bool KeepFirstMaterial, ShadowedMaterial;
        internal bool IsSurface
        {
            get
            {
                if (Section != "materials" || Value.ValueKind != JsonValueKind.Object || !Value.TryGetProperty("kind", out var kind)) return false;
                // Catch every spelling the record would turn into a Grid. CanSelectMaterial
                // checks the canonical spelling before an entry can become pending.
                try { return kind.Deserialize<MaterialKind>(Options) == MaterialKind.Transparent; }
                catch (Exception e) when (e is JsonException or InvalidOperationException) { return false; }
            }
        }
        internal string MaterialIdName
        {
            get
            {
                if (Value.ValueKind != JsonValueKind.Object || !Value.TryGetProperty("was", out var was) || was.ValueKind != JsonValueKind.String) return Name;
                try { return was.GetString() is { Length: > 0 } id ? id : Name; }
                catch (InvalidOperationException) { return Name; } // invalid escaped text, reported when the block is read
            }
        }
        internal Func<ModBlocks, string, JsonElement, BlockHandle> Make = make;
        private BlockHandle? _done;

        internal bool CanSelectMaterial(bool unsupportedFormat, Dictionary<Guid, DataEntry> claimed)
        {
            // Keep the ordinary data pass responsible for reporting errors. Preserve
            // boot's JSON distinctions that the C# record and converters would lose.
            bool Reject(string problem)
            {
                if (KeepFirstMaterial) Make = (_, _, _) => throw new JsonException(problem);
                return false;
            }
            if (unsupportedFormat) return Reject("this Kiln reads format 1");
            if (!Compiler.ValidName(Name)) return false;
            try
            {
                // A typed converter can reject a superseded field before seeing
                // its replacement. Collapse repeated fields before both the
                // preflight and the ordinary compile, retaining key order.
                Value = LastValues(Value);
                var block = Value.Deserialize<MaterialBlock>(Options) ?? throw new JsonException("null");
                if (NullField(Value) is { } missing) return Reject($"{missing}: omit the field instead of writing null");
                if (block.Kind is { } kind && Value.TryGetProperty("kind", out var raw) &&
                    (raw.ValueKind != JsonValueKind.String || !Enum.IsDefined(kind) || !raw.ValueEquals(JsonNamingPolicy.CamelCase.ConvertName(kind.ToString()))))
                    return Reject("kind: expected the material's lower-case name");
                if (block.Was == "") return Reject("was: expected the block's old name");
                if (block.Replaces != null && !Guid.TryParseExact(block.Replaces, "D", out _))
                    return Reject("replaces: expected a game material GUID with dashes");
                // define.cpp uses kHuge for scales and checks the raw number before converting constants to floats.
                if (block.UvScale is { U: > 1e6f } or { V: > 1e6f } || block.Emissive?.Strength > 1e6f || block.Dissolve?.NoiseTiling > 1e6f)
                    return Reject("uvScale, emissive.strength and dissolve.noiseTiling must be at most 1000000");
                if (block.ShaderConstants != null && Value.GetProperty("shaderConstants").EnumerateArray().Any(x => !float.IsFinite((float)x.GetDouble())))
                    return Reject("shaderConstants: expected finite float32 numbers");
                Compiler.CheckMaterial(new BlockContext(mod, $"material {Name}"), block);
                return block.Edits != null || claimed.TryAdd(Compiler.MaterialId(mod.Id, Name, block), this) || Reject("another material already uses this id");
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                return false; // the ordinary data pass reports the original block and field
            }
        }

        // Boot's parser keeps the last value of a repeated member, in the first one's place, inside normal, emissive and dissolve too.
        private static JsonElement LastValues(JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.Object) return value;
            var fields = new Dictionary<string, JsonElement>();
            var changed = false;
            foreach (var field in value.EnumerateObject())
            {
                var last = LastValues(field.Value);
                changed |= fields.ContainsKey(field.Name) || !last.Equals(field.Value);
                fields[field.Name] = last;
            }
            return changed ? JsonSerializer.SerializeToElement(fields) : value;
        }

        private static string? NullField(JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.Object) return null;
            foreach (var field in value.EnumerateObject())
            {
                if (field.Name == "comment") continue;
                if (field.Value.ValueKind == JsonValueKind.Null) return field.Name;
                if (NullField(field.Value) is { } inner) return $"{field.Name}.{inner}";
            }
            return null;
        }

        internal BlockHandle Compile()
        {
            if (_done != null) return _done;
            // A staging attempt may be rolled back. Its handle must never satisfy a later ordinary data pass.
            if (KindTransaction.Current != null) return CompileOne(mod, Section, Name, Value, Make);
            return _done = CompileOne(mod, Section, Name, Value, Make);
        }
    }

    /// <summary>A mod's data files, read: what their blocks are, until each is compiled.</summary>
    internal sealed class DataFiles : IDisposable
    {
        public readonly List<JsonDocument> Docs = new();
        public readonly List<DataEntry> Entries = new();
        public readonly Dictionary<Guid, DataEntry> MaterialOwners = new();

        public void Dispose()
        {
            MaterialOwners.Clear();
            foreach (var d in Docs) d.Dispose();
            Docs.Clear();
        }
    }

    private static void Fail(ModBlocks mod, string message)
    {
        lock (mod.Errors) mod.Errors.Add(message);
        mod.ReportDirty = true;
        BlocksBridge.Log(LogLevel.Error, $"blocks: {mod.Id}: {message}");
    }
}

/// <summary>Started by Kiln.Content when a loaded mod has a blocks/ folder, or by the first <see cref="Blocks.Define{T}"/>:
/// compiles the data files of mods as they load, on the tick thread.</summary>
internal static class BlocksStartup
{
    // The completed pass follows the same ModInfo instance as ModFolders, even when only the service
    // is present. The ledger already tracks the retiring context whenever one is available.
    private static readonly Dictionary<string, ModBlocks> DoneLoads = new(StringComparer.Ordinal);
    private static IDisposable? _tick, _reloads;

    private static ModContext? ContextOf(ModEntry m) => m.Info is { } info && info.Id == m.Id ? ModContext.FindLive(info) : null;

    // A reload may never call Blocks again. Follow the actual load from its first call (even a Ground Aim
    // miss) or its data pass, whichever comes first. A service owner alone still uses the data pass's polling.
    internal static bool WatchLoad(ModBlocks mod, ModContext context)
    {
        var owner = context.Owner;
        var info = context.Info;
        if (info.Id != mod.Id || mod.FromAnotherLoad(info) || (mod.OwnedByMod && mod.Owner != owner)) return false;
        mod.LoadInfo ??= new(info);
        if (mod.WatchedOwner != owner)
        {
            mod.WatchedOwner = owner;
            if (!context.TryOnRetiring(() => Retired(mod, owner, info)))
            {
                Retired(mod, owner, info);
                return false;
            }
        }
        if (context.Alive) return true;
        Retired(mod, owner, info);
        return false;
    }

    // A dependent can ask for this id during its OnLoad, before the reload event or the next tick.
    internal static void Retired(ModBlocks mod, ulong owner, ModInfo? info = null)
    {
        if (mod.WatchedOwner != owner || mod.FromAnotherLoad(info) || (mod.OwnedByMod && mod.Owner != owner)) return;
        mod.RetiredInfo = mod.LoadInfo;
        DoneLoads.Remove(mod.Id);
        Reskins.Unloaded(mod.Id);
        BlockJson.Unloaded(mod);
    }

    // The mod is loaded again: its data files compile again at the next pass, and what its earlier load compiled goes.
    internal static void LoadedAgain(string id)
    {
        DoneLoads.Remove(id);
        var mod = Blocks.AllMods.FirstOrDefault(m => m.Id == id);
        // A new OnLoad that defined blocks already reset/read its data (DataLoaded is still false).
        // Otherwise this is the previous lifetime, even if unload and reload fell between data passes.
        if (mod != null && (!mod.OwnedByMod || mod.DataLoaded))
        {
            Reskins.Unloaded(id);
            BlockJson.Unloaded(mod);
        }
    }
    private static readonly object Gate = new();

    static BlocksStartup()
    {
        Touch();
        Content.BeforeReady += BeforeReady;
    }

    /// <summary>Content is ready (Kiln.Content, before its ready handlers and the missing-content pass): every loaded mod's data files are
    /// compiled now if the data pass has not reached them, so a mod's <c>Content.OnReady</c> handler finds its own blocks
    /// (<see cref="Blocks.Find"/>), and their items are defined before the world's missing items are looked for. Tick thread.</summary>
    internal static void BeforeReady()
    {
        try
        {
            // a mod unloaded and loaded again since the last pass (no ModReloadedEvent yet): its new load's files, not the old load's
            foreach (var m in Mods.All)
                if (m.IsLoaded) FollowLoad(m);
            CompileLoaded();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            BlocksBridge.Log(LogLevel.Warn, $"blocks: compiling the data files before content ready stopped: {e.Message} (the data pass goes on)");
        }
        foreach (var m in Mods.All)
            if (m.IsLoaded) BootHandles.Warm(m.Id);
    }

    public static void Touch()
    {
        lock (Gate) _tick ??= BlocksBridge.AddTick("kiln blocks data", OnTick);
    }

    /// <summary>The mod's code is defining blocks: its data files' names are there for it to use. They compile when named, the rest at the next pass.</summary>
    public static void ReadData(ModBlocks mod)
    {
        if (mod.DataLoaded || mod.Data != null) return;
        var dir = BlocksBridge.ModDirectory(mod.Id);
        if (dir.Length > 0) BlockJson.Read(mod, dir);
    }

    /// <summary>A loaded mod: an unload and a load since the last pass (no ModReloadedEvent) compile this load's files, not
    /// the last one's.</summary>
    internal static void FollowLoad(ModEntry m, ulong? callerOwner = null)
    {
        if (!DoneLoads.TryGetValue(m.Id, out var mod) || Blocks.IsRetired(m)) return;
        // Only Ground Aim follows a Pending snapshot. Its provisional metadata is not the caller's.
        var info = m.IsLoaded ? m.Info : ModContext.CurrentMod?.Info;
        if (mod.FromAnotherLoad(info) || (callerOwner.HasValue && mod.WatchedOwner is { } owner && callerOwner != owner))
            LoadedAgain(m.Id);
        else if (mod.WatchedOwner is null && ContextOf(m) is { } context)
            WatchLoad(mod, context);
    }

    internal static void Reloaded(ModReloadedEvent e)
    {
        Follow(e.Id);
        foreach (var dependent in e.Cascade) Follow(dependent);

        static void Follow(string id)
        {
            // The host posts this after the whole cascade loads. A dependent may already have compiled
            // the new load's data, including selections made by that load's OnLoad.
            if (DoneLoads.TryGetValue(id, out var mod) && mod.LoadInfo != null &&
                Mods.Get(id) is { IsLoaded: true, Info: not null } current)
                FollowLoad(current);
            else LoadedAgain(id);
        }
    }

    // ticks since every mod's OnLoad ran, until the first data pass
    private static int _ticksLoaded;

    private static void OnTick(ulong step)
    {
        // The first data pass runs on the third tick after Mods.LoadAll instead of waiting up to 10 steps for `step % 10 == 3`,
        // so a client reaches "ready" right when the main menu draws; two ticks stay for a mod that defines what its data
        // names in its own first tick, as a server's start always left them (step 3). Afterwards only % 10 == 3.
        if (step % 10 != 3 && (_finished || !Lifecycle.ModsLoaded || ++_ticksLoaded < 3)) return;
        ToolFamilyRegistry.Retry();
        BodyPlaceRegistry.Retry();
        // from the service's own tick, so that the subscription is the service's: a mod's would end with the mod
        _reloads ??= Events.On<ModReloadedEvent>(Reloaded);
        BlockRuntime.WriteReports();
        BlockRuntime.SubscribeSignals();
        AbilityRuntime.Subscribe();
        EffectActions.Subscribe();
        PlayerTriggers.Subscribe();
        BoneClipStates.Subscribe();
        RoutineRuntime.Start(fromTick: true);
        RoutineSaves.Tick();
        RoutineTravelDriver.Tick();
        FollowMods();
        CompileLoaded();
        NpcBodies.Kick();  // the boot build's body rows, and what changed since: NpcBodyBuildChangedEvent
    }

    internal static void FollowMods()
    {
        // An unloaded mod's data files compile again when it is loaded again (a reload clears it through ModReloadedEvent), and its material
        // replacements go (Vfx/Reskins.cs).
        foreach (var m in Mods.All)
            if (m.IsLoaded)
            {
                NpcBodies.ModLoaded(m.Id);
                FollowLoad(m);
                BootHandles.Warm(m.Id);  // a look-up off the tick thread reads the map built here (Blocks.Find)
            }
            // The host lists the active source first. A rejected duplicate still has the same manifest id.
            else if (m.State != ModState.Pending && Mods.Get(m.Id) is not { IsLoaded: true })
            {
                NpcBodies.ModUnloaded(m.Id);  // a Ready body stays until the process ends: RemovalPendingRestart
                DoneLoads.Remove(m.Id);
                Reskins.Unloaded(m.Id);
                var old = Blocks.AllMods.FirstOrDefault(b => b.Id == m.Id);
                if (old != null && (old.DataLoaded || old.Data != null || old.OwnedByMod)) BlockJson.Unloaded(old);
            }
    }

    /// <summary>A mod's data files are still to compile (the next data pass): its routine plans may not be defined yet.</summary>
    internal static bool PassDue => Mods.All.Any(Due);

    private static bool Due(ModEntry m) =>
        m.IsLoaded && m.Directory.Length > 0 && !DoneLoads.ContainsKey(m.Id) && HasBlocksFolder(m) && !Blocks.IsRetired(m);

    // Whether a loaded mod has a blocks/ folder, asked of the disk once per load of the mod (ModFolders), not at every data
    // pass: a mod without one is never Done, so the pass (every 10th step, in the server's Pre) asked the disk once per such
    // mod each time. On a disk that answers slowly that held the hosted world (HTR, 2026-12-10: "kiln blocks data took
    // 366 ms in Pre"). A reload or an unload and a load is a new load (a new ModInfo) and asks again; a blocks/ folder added
    // to a mod that stays loaded compiles at its next reload.
    private static bool HasBlocksFolder(ModEntry m) => ModFolders.Has(m, "blocks");

    // progress.json's step "content" for the start: the blocks of every mod due at the first pass, counted once (best effort), and
    // carried over the passes until every one of those mods was attempted (a mod whose files throw stops a pass, and the mods after
    // it compile at the next one). Then "game" begins. Tick thread only.
    private static bool _counted, _finished;
    private static ulong _done, _total;  // _total 0: no count (unknown)

    /// <summary>The count of one mod's data blocks; a test replaces it.</summary>
    internal static Func<ModEntry, ulong> Counter = CountFor;

    private static ulong CountFor(ModEntry m)
    {
        // read already (its code named its data files): the cached entries give it for nothing
        var cached = Blocks.AllMods.FirstOrDefault(b => b.Id == m.Id);
        if (cached is { DataLoaded: false, Data: { } data }) return (ulong)data.Entries.Count;
        return BlockJson.CountEntries(m.Directory);
    }

    /// <summary>Compiles the data files of every loaded mod not done yet, one mod after the other: marked done, then compiled (a mod whose
    /// files throw stops the pass there, as it always did). Reporting can never come before or prevent a compile: the count is best
    /// effort under every failure (then the step has no total).</summary>
    /// <param name="except">A mod left for a later pass (<see cref="Blocks.Find"/> in that mod's <c>OnLoad</c>: its own files compile by name
    /// then, the rest at the data pass, after its code defined what they name).</param>
    internal static void CompileLoaded(string? except = null)
    {
        if (!Mods.All.Any(m => Due(m) && m.Id != except))
        {
            // Mods.LoadAll may have entered step "content" for a mod that is no longer due by the first pass
            // (e.g. retired or unloaded before the first tick): still finish "content" -> "game" once.
            if (except == null && !_finished && Lifecycle.ModsLoaded && !Mods.All.Any(Due))
            {
                _finished = true;
                if (StartProgress.Step("content", "", "", _done, _total == 0 ? 0 : Math.Max(_total, _done)) == StartProgress.Ok)
                    StartProgress.Step("game", StartProgress.GameLabel(BlocksBridge.IsClient));
            }
            return;
        }
        var reportStart = except == null;
        if (reportStart && !_counted)
        {
            _counted = true;
            try
            {
                foreach (var m in Mods.All.Where(Due).ToList()) _total += Counter(m);
            }
            catch
            {
                _total = 0;  // out of memory or anything else: no total, and the compile goes on
            }
        }
        try
        {
            foreach (var m in Mods.All)
            {
                if (!Due(m) || m.Id == except) continue;
                var context = ContextOf(m);
                var mod = Blocks.ModFor(m.Id, () => BlocksBridge.ServiceOwner($"blocks:{m.Id}"));
                DoneLoads[m.Id] = mod;
                if (m.Info is { } info) mod.LoadInfo ??= new(info);
                if (mod.Owner == 0 && !mod.OwnedByMod) mod.Owner = BlocksBridge.ServiceOwner($"blocks:{m.Id}");
                if (context is not null && !WatchLoad(mod, context))
                {
                    DoneLoads.Remove(m.Id);
                    continue;
                }
                var n = BlockJson.LoadMod(mod, m.Directory,
                    reportStart ? (section, name) => Report($"{m.Id}: {section} {name}") : null);
                BlocksBridge.Log(LogLevel.Info, $"blocks: {m.Id}: {n} block(s) from blocks/*.json, {mod.Errors.Count} error(s)");
            }
        }
        finally
        {
            // every mod of the start attempted (none due any more): the content step is over, "game" begins
            if (reportStart && !_finished && !Mods.All.Any(Due))
            {
                _finished = true;
                if (StartProgress.Step("content", "", "", _done, _total == 0 ? 0 : Math.Max(_total, _done)) == StartProgress.Ok)
                    StartProgress.Step("game", StartProgress.GameLabel(BlocksBridge.IsClient));
            }
        }
    }

    private static void Report(string detail)
    {
        if (_finished) return;
        try
        {
            if (_total == 0)
            {
                _done++;
                StartProgress.Step("content", "", detail);
                return;
            }
            _total = Math.Max(_total, _done + 1);  // a count that came out short never runs backwards
            StartProgress.Step("content", "", detail, _done++, _total);
        }
        catch
        {
        }
    }

    /// <summary>A test drives the service tick directly.</summary>
    internal static void TickForTests(ulong step) => OnTick(step);

    /// <summary>A test starts the process's start again.</summary>
    internal static void ResetStartForTests() => (_counted, _finished, _done, _total, _ticksLoaded) = (false, false, 0, 0, 0);
}
