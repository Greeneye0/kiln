// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using static Kiln.ServerCharacterWire;

namespace Kiln;

// Kiln.Quests depends on Kiln.Saves, so it registers these operations at load. The caller executes
// the returned change to the per-character quest book only when it accepts the entire candidate.
internal interface IServerCharacterJournal
{
    void Prepare() { }
    void ValidateRecords(JsonElement records);
    Action? Apply(CharacterKey key, ServerCharacterWire current, ServerCharacterWire original, PartRule? quests, PartRule? knowledge);
    (JsonElement Quests, JsonElement Knowledge) Capture(CharacterKey key, IReadOnlyDictionary<uint, uint> entries);
    int Points(IReadOnlyDictionary<uint, uint> entries);
}

// Kiln.Visuals depends on Kiln.Saves, so it registers this at load. It reads the names of a typed appearance against its
// look catalog (CharacterCatalog). The 38-byte data form needs no catalog.
internal interface IServerCharacterLooks
{
    // Throws InvalidDataException for a name the catalog doesn't have.
    void Validate(AppearanceNames names);

    // The 38 creator bytes: current (38 bytes) with the named preset, then each named part, applied.
    byte[] Apply(AppearanceNames names, byte[] current);

    // The same for a character: the bytes keep the game's own looks, and a mod's look named (a preset, colour, hairstyle
    // or body part block) goes into Kiln's look overlay, which `overlay` writes into the character's carried data once that
    // is in place (after the profile's mod data). Only the named fields change there (a preset names every field and the
    // body parts). Null: nothing to write.
    byte[] Apply(CharacterKey key, AppearanceNames names, byte[] current, out Action? overlay)
    {
        overlay = null;
        return Apply(names, current);
    }

    // What raw 38-byte data without names, or a reset, does to Kiln's look overlay. Raw data sets every field the bytes
    // hold, so the overlay's fields for them and its body parts go; the body shape stays (the bytes have no place for it:
    // a profile gives it with "shape"). That runs before the profile's mod data (CharacterBuild.LookClear), so a captured
    // profile, whose mod data holds the look layer the captured bytes go with, gets that layer back. A reset (keepShape
    // false) clears the whole overlay, after the mod data (CharacterBuild.LookCommit). Null: nothing to write.
    Action? ClearOverlay(CharacterKey key, bool keepShape) => null;

    // The body shape (char-1b-body) lives in the look overlay Kiln carries with the character, not in the 38 bytes: the
    // returned commit saves it there (a read-modify-write of the overlay) once the upload is committed, after the profile's
    // mod data and the named looks' overlay. Called after validation.
    Action CommitShape(CharacterKey key, ShapeFactors shape) =>
        throw new NotSupportedException("Kiln.Visuals is unavailable for a server character's body shape.");

    // The character's carried body shape for a captured profile (null: the game's size, or none known).
    ShapeFactors? CaptureShape(CharacterKey key) => null;
}

// A typed body shape (char-1b-body, Kiln's BodyShape): "appearance": {"set": {"shape": {"height": 1.2, "width": 1.1}}}.
// Every factor finite and above 0; a factor left out follows the height.
internal sealed record ShapeFactors(float Height = 1f, float? Width = null, float? Labels = null, float? Colliders = null,
    float? Step = null, float? Camera = null)
{
    internal IEnumerable<float> All() => new float?[] { Height, Width, Labels, Colliders, Step, Camera }.OfType<float>();
    internal bool IsNormal => All().All(f => f == 1f);
}

// A typed appearance: names from the look catalog; null leaves that part as it is.
internal sealed record AppearanceNames(string? Body = null, string? Preset = null, string? Voice = null, string? Hair = null,
    string? Beard = null, string? HairColor = null, string? BeardColor = null, string? Skin = null, string? EyeBrows = null,
    string? Eyes = null, IReadOnlyDictionary<string, string>? Parts = null)
{
    internal IEnumerable<string> All()
    {
        foreach (var s in new[] { Body, Preset, Voice, Hair, Beard, HairColor, BeardColor, Skin, EyeBrows, Eyes })
            if (s is not null) yield return s;
        if (Parts is not null)
        {
            foreach (var kv in Parts)
            {
                yield return kv.Key;
                yield return kv.Value;
            }
        }
    }
}

internal sealed partial class ServerCharacterCodec : IServerCharacterCodec
{
    [ModuleInitializer]
    internal static void Register() => ServerCharacterParts.Codec = new ServerCharacterCodec();

    internal static IServerCharacterJournal? Journal { get; set; }
    internal static void PrepareJournal() =>
        (Journal ?? throw new NotSupportedException("Kiln.Quests is unavailable for server characters.")).Prepare();

    internal static IServerCharacterLooks? Looks { get; set; }

    internal IServerCharacterLooks? LooksOverride { get; init; }
    private IServerCharacterLooks LookCatalog => LooksOverride ?? Looks ?? LoadLooks() ??
        throw new NotSupportedException("Kiln.Visuals is unavailable for a named server character appearance.");

    // Kiln.Visuals registers in its module initializer, which runs only once something touches the assembly.
    private static IServerCharacterLooks? LoadLooks()
    {
        if (Type.GetType("Kiln.ProfileLooks, Kiln.Visuals") is { } t) RuntimeHelpers.RunModuleConstructor(t.Module.ModuleHandle);
        return Looks;
    }

    internal IServerCharacterJournal? JournalOverride { get; init; }
    private IServerCharacterJournal Books => JournalOverride ?? Journal ??
        throw new NotSupportedException("Kiln.Quests is unavailable for server characters.");

    internal Func<IReadOnlyList<RespawnPoint>> SpawnPoints { get; init; } = Players.ServerCharacterSpawns;
    internal Func<int, (uint Needed, int Cap)> LevelInfo { get; init; } = Progression.Diagnostics.ExperienceForLevel;
    internal Func<int> PointsPerLevel { get; init; } = () => Progression.Status?.SkillPointsPerLevel ??
        throw new NotSupportedException("The level skill point table is unavailable.");
    internal Func<IReadOnlyList<SkillNode>> SkillTree { get; init; } = () => Progression.Tree;
    internal Func<SkillNode, string> SkillName { get; init; } = EnglishSkillName;
    internal Func<IReadOnlyList<ItemInfo>> Catalog { get; init; } = () => Items.All;

    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    private sealed record AppearanceValue(byte[]? Data = null, string? Body = null, string? Preset = null, string? Voice = null,
        string? Hair = null, string? Beard = null, string? HairColor = null, string? BeardColor = null, string? Skin = null,
        string? EyeBrows = null, string? Eyes = null, ShapeFactors? Shape = null, Dictionary<string, string>? Parts = null)
    {
        internal AppearanceNames? Names()
        {
            if (Parts is { Count: 0 })
                throw new InvalidDataException("Appearance parts must not be empty.");
            var names = new AppearanceNames(Body, Preset, Voice, Hair, Beard, HairColor, BeardColor, Skin, EyeBrows, Eyes, Parts);
            return names.All().Any() ? names : null;
        }
    }
    private sealed record BuffValue(byte[] Data, string Hunger = "0", float[]? Attributes = null);
    private sealed record LevelValue(int Level, uint Xp = 0);
    private sealed record SkillValue(string Name, int Level = 1);
    private sealed record BuildValue(SkillValue[] Nodes, int? Unspent = null);
    private sealed record SpawnValue(string Kind, double? X = null, double? Y = null, double? Z = null);
    internal sealed record QuestValues(Dictionary<string, uint> Values, JsonElement? Records = null);
    internal sealed record KnowledgeValues(Dictionary<string, uint> Values, bool Full = false);

    internal static T Read<T>(PartRule rule) where T : class =>
        rule.Value?.Deserialize<T>(Json) ?? throw new InvalidDataException("A set rule needs a value.");

    private static PartRule Set<T>(T value) => new(PartMode.Set, JsonSerializer.SerializeToElement(value, Json));

    private static void CheckName(string name)
    {
        Require(!string.IsNullOrWhiteSpace(name) && name == name.Trim() && !name.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && !uint.TryParse(name, out _), "Use a non-empty name instead of a numeric id.");
    }

    // Names apply over the data, or over the character's own appearance (what keep would keep) when there is no data. A
    // shape alone keeps the character's own appearance too (the shape is not in the 38 bytes: CommitShape saves it). Raw
    // data without names clears the overlay's fields the bytes hold (ClearOverlay, `clear`: before the profile's mod data).
    private byte[] AppearanceOf(CharacterKey key, AppearanceValue value, byte[] original, out Action? overlay, out Action? clear)
    {
        overlay = null;
        clear = null;
        if (value.Names() is { } names)
            return LookCatalog.Apply(key, names, value.Data ?? ServerCharacterWire.Read(original, p => p == CharacterPart.Appearance).Appearance, out overlay);
        if (value.Data is { } raw)
        {
            clear = (LooksOverride ?? Looks ?? LoadLooks())?.ClearOverlay(key, keepShape: true);
            return raw;
        }
        return value.Shape is not null
            ? ServerCharacterWire.Read(original, p => p == CharacterPart.Appearance).Appearance
            : throw new InvalidDataException("Appearance needs data, a shape or at least one name.");
    }

    private static void CheckShape(ShapeFactors shape) =>
        Require(shape.All().All(f => float.IsFinite(f) && f > 0f), "Every body shape factor must be finite and above 0.");

    private static long Hunger(BuffValue value) => long.Parse(value.Hunger, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);

    public void Validate(CharacterPart part, PartRule rule)
    {
        Require(part != CharacterPart.ModData && Enum.IsDefined(part), "Unknown character part.");
        if (rule.Mode != PartMode.Set)
        {
            Require(rule.Mode is PartMode.Keep or PartMode.Reset && rule.Value == null, "Only set accepts a value.");
            return;
        }
        switch (part)
        {
            case CharacterPart.Quests:
                var quests = Read<QuestValues>(rule);
                foreach (var name in quests.Values.Keys) CheckName(name);
                if (quests.Records is { } records) Books.ValidateRecords(records);
                break;
            case CharacterPart.Knowledge:
                foreach (var name in Read<KnowledgeValues>(rule).Values.Keys) CheckName(name);
                break;
            case CharacterPart.Level:
                Require(Read<LevelValue>(rule).Level > 0, "Level must be positive.");
                break;
            case CharacterPart.Skills:
                var build = Read<BuildValue>(rule);
                Require(build.Unspent is null or >= 0 && build.Nodes.Length <= 256, "Invalid skill points or node count.");
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var skill in build.Nodes)
                {
                    if (skill == null) throw new InvalidDataException("Missing skill node.");
                    CheckName(skill.Name);
                    Require(names.Add(skill.Name) && skill.Level is >= 0 and <= 255, "Duplicate skill or invalid node level.");
                }
                break;
            case CharacterPart.Inventory:
                InventoryOf(Read<InventoryValue>(rule), null);
                break;
            case CharacterPart.Equipment:
                EquipmentOf(Read<EquipmentValue>(rule), null);
                break;
            case CharacterPart.Appearance:
                var look = Read<AppearanceValue>(rule);
                Require(look.Data is null || look.Data.Length == 38, "Appearance data must be the 38 creator bytes.");
                if (look.Shape is { } shape) CheckShape(shape);
                if (look.Names() is { } named)
                {
                    foreach (var name in named.All()) CheckName(name);
                    LookCatalog.Validate(named);
                }
                else Require(look.Data != null || look.Shape != null, "Appearance needs data, a shape or at least one name.");
                break;
            case CharacterPart.Buffs:
                var buffs = Read<BuffValue>(rule);
                ValidateBuffs(buffs.Data);
                _ = Hunger(buffs);
                Require(buffs.Attributes == null || buffs.Attributes.Length == 5 &&
                    buffs.Attributes.All(a => a is >= 0 and <= 1), "Expected five normalized character attributes.");
                break;
            case CharacterPart.Spawn:
                var spawn = Read<SpawnValue>(rule);
                Require(spawn.Kind == "start" ? spawn.X == null && spawn.Y == null && spawn.Z == null :
                    spawn.Kind is "base" or "savePoint" && spawn.X != null && spawn.Y != null && spawn.Z != null,
                    "Use start, or a base or savePoint with x, y, z.");
                break;
        }
    }

    private void CheckLevel(LevelValue level)
    {
        var (needed, cap) = LevelInfo(level.Level);
        Require(level.Level <= cap && (level.Level == cap ? level.Xp == 0 : level.Xp < needed),
            $"Level or XP is outside the server's progression table (cap {cap}).");
    }

    public int? Level(byte[] current)
    {
        try { return ServerCharacterWire.Read(current).Level; }
        catch (Exception e) when (e is IOException or InvalidDataException or NotSupportedException) { return null; }
    }

    public CharacterBuild Build(CharacterKey key, byte[] current, byte[] original, IReadOnlyDictionary<CharacterPart, PartRule> rules)
    {
        var results = new Dictionary<CharacterPart, CharacterPartResult>();
        static CharacterPartResult Error(CharacterPart part, Exception e) => new(part,
            e is NotSupportedException ? CharacterPartStatus.Unsupported : CharacterPartStatus.Failed, e.Message);
        ServerCharacterWire target, source;
        try
        {
            // A complete creation always starts blank. In particular fresh reads only the
            // revision and 38 creator bytes, even if the client supplied edited progress.
            var create = ReferenceEquals(current, original) &&
                CharacterProfiles.Names.Values.All(p => p == CharacterPart.ModData || rules.ContainsKey(p));
            bool Keep(CharacterPart part) => rules.GetValueOrDefault(part)?.Mode == PartMode.Keep;
            source = create || rules.Keys.Any(p => p != CharacterPart.Spawn && Keep(p))
                ? ServerCharacterWire.Read(original, Keep)
                : new();
            target = create ? new() { Version = source.Version } : ServerCharacterWire.Read(current);
        }
        catch (Exception e) { return new(null, rules.Keys.Select(part => Error(part, e)).ToList()); }

        Action? commit = null, lookCommit = null, shapeCommit = null, lookClear = null;
        uint? scene = null;
        ItemNames? items = null;
        foreach (var (part, rule) in rules)
        {
            try
            {
                Validate(part, rule);
                var input = rule.Mode == PartMode.Keep ? source : new ServerCharacterWire();
                var set = rule.Mode == PartMode.Set;
                switch (part)
                {
                    case CharacterPart.Level:
                        if (set)
                        {
                            var level = Read<LevelValue>(rule);
                            CheckLevel(level);
                            target.Level = level.Level;
                            target.Xp = level.Xp;
                        }
                        else (target.Level, target.Xp) = (input.Level, input.Xp);
                        break;
                    case CharacterPart.Inventory:
                        target.Inventory = set ? InventoryOf(Read<InventoryValue>(rule), items ??= new(Catalog())) : input.Inventory;
                        break;
                    case CharacterPart.Equipment:
                        target.Equipment = set ? EquipmentOf(Read<EquipmentValue>(rule), items ??= new(Catalog())) : input.Equipment;
                        break;
                    case CharacterPart.Appearance:
                        if (set)
                        {
                            var look = Read<AppearanceValue>(rule);
                            target.Appearance = AppearanceOf(key, look, original, out lookCommit, out lookClear);
                            if (look.Shape is { } shape) shapeCommit = LookCatalog.CommitShape(key, shape);
                        }
                        else
                        {
                            target.Appearance = input.Appearance;
                            if (rule.Mode == PartMode.Reset)
                                lookCommit = (LooksOverride ?? Looks ?? LoadLooks())?.ClearOverlay(key, keepShape: false);
                        }
                        break;
                    case CharacterPart.Buffs:
                        if (set)
                        {
                            var buffs = Read<BuffValue>(rule);
                            input.Buffs = buffs.Data;
                            input.Hunger = Hunger(buffs);
                            if (buffs.Attributes != null) input.Attributes = buffs.Attributes;
                        }
                        if (target.Version < 6 && input.Hunger != 0)
                            throw new NotSupportedException("Revision 5 cannot store a hunger timer.");
                        (target.Buffs, target.Hunger, target.Attributes) = (input.Buffs, input.Hunger, input.Attributes);
                        break;
                    case CharacterPart.Skills:
                        if (!set) target.Skills = input.Skills;
                        break;
                    case CharacterPart.Spawn:
                        scene = ResolveSpawn(rule);
                        break;
                }
                results[part] = new(part, CharacterPartStatus.Applied);
            }
            catch (Exception e) { results[part] = Error(part, e); }
        }

        var journal = rules.Keys.Where(p => p is CharacterPart.Quests or CharacterPart.Knowledge).ToArray();
        if (journal.Length > 0 && journal.All(p => results[p].Status == CharacterPartStatus.Applied))
        {
            try
            {
                commit = Books.Apply(key, target, source, rules.GetValueOrDefault(CharacterPart.Quests),
                    rules.GetValueOrDefault(CharacterPart.Knowledge));
            }
            catch (Exception e) { foreach (var part in journal) results[part] = Error(part, e); }
        }
        // The game derives unspent points from level, player knowledge and spent points. Check after
        // all three have been applied, independently of the order of the rules in JSON.
        if (rules.GetValueOrDefault(CharacterPart.Skills) is { Mode: PartMode.Set } skills &&
            results[CharacterPart.Skills].Status == CharacterPartStatus.Applied)
        {
            try { ApplySkills(target, Read<BuildValue>(skills)); }
            catch (Exception e) { results[CharacterPart.Skills] = Error(CharacterPart.Skills, e); }
        }
        else if (target.Skills.Count > 0 && results.Values.All(r => r.Status == CharacterPartStatus.Applied))
        {
            // The game silently resets an over-budget tree on login. A partial reset must
            // preserve the other parts or fail, including when only the point budget changed.
            var budget = rules.Keys.Where(p => p is CharacterPart.Skills or CharacterPart.Level or CharacterPart.Knowledge or CharacterPart.Quests);
            if (budget.Any())
            {
                try { CheckSavedSkills(target); }
                catch (Exception e) { foreach (var part in budget) results[part] = Error(part, e); }
            }
        }
        // The look layer is carried data, which the profile's mod data replaces: the named looks' overlay and then the body
        // shape (each a fresh read of the overlay) run after it, in CharacterBuild.LookCommit; the journal commit stays first.
        // Raw data's clear runs before the mod data (CharacterBuild.LookClear): mod data that holds the layer (a capture)
        // brings back the layer its bytes go with.
        if (shapeCommit is { } saveShape) lookCommit = lookCommit is { } named ? () => { named(); saveShape(); } : saveShape;
        return results.Values.Any(r => r.Status != CharacterPartStatus.Applied)
            ? new(null, [.. results.Values])
            : new(target.Write(), [.. results.Values], commit, scene, lookCommit, lookClear);
    }

    // The dedicated server may select a spawn before the client is asked for the character body.
    // Both callers have validated the rule. The upload resolves it again before committing anything.
    public uint? ResolveSpawn(PartRule rule) => rule.Mode switch
    {
        PartMode.Keep => null,
        PartMode.Reset => 0u,
        PartMode.Set => ResolveSpawn(Read<SpawnValue>(rule)),
        _ => throw new InvalidDataException("Invalid spawn rule."),
    };

    private uint ResolveSpawn(SpawnValue spawn)
    {
        if (spawn.Kind == "start") return 0;
        var kind = spawn.Kind == "base" ? RespawnKind.Base : RespawnKind.SavePoint;
        var matches = SpawnPoints().Where(p => p.Kind == kind && p.Position == new WorldPosition(
            spawn.X!.Value, spawn.Y!.Value, spawn.Z!.Value)).ToList();
        return matches.Count == 1 ? matches[0].SceneId :
            throw new NotSupportedException("Expected one loaded spawn point of this kind at the given position.");
    }

    private SpawnValue CaptureSpawn(uint? scene)
    {
        if (scene == 0) return new("start");
        if (scene == null || SpawnPoints().FirstOrDefault(p => p.SceneId == scene) is not { } spawn)
            throw new NotSupportedException("The server character's spawn point is unavailable.");
        return new(spawn.Kind == RespawnKind.Base ? "base" : "savePoint", spawn.Position.X, spawn.Position.Y, spawn.Position.Z);
    }

    public IReadOnlyDictionary<CharacterPart, PartRule> Capture(CharacterKey key, byte[] current, uint? scene = null)
    {
        var c = ServerCharacterWire.Read(current);
        var items = new ItemNames(Catalog());
        var (quests, knowledge) = Books.Capture(key, c.Knowledge);
        // Capture uses the same catalog checks as set. Do not save a profile that this
        // server would refuse on the next login.
        var level = new LevelValue(c.Level, c.Xp);
        CheckLevel(level);
        var inventory = CaptureInventory(c.Inventory, items);
        var equipment = CaptureEquipment(c.Equipment, items);
        _ = InventoryOf(inventory, items);
        _ = EquipmentOf(equipment, items);
        var spawn = CaptureSpawn(scene);
        _ = ResolveSpawn(spawn);
        var result = new Dictionary<CharacterPart, PartRule>
        {
            [CharacterPart.Quests] = new(PartMode.Set, quests),
            [CharacterPart.Knowledge] = new(PartMode.Set, knowledge),
            [CharacterPart.Level] = Set(level),
            [CharacterPart.Skills] = Set(CaptureSkills(c)),
            [CharacterPart.Inventory] = Set(inventory),
            [CharacterPart.Equipment] = Set(equipment),
            [CharacterPart.Appearance] = Set(new AppearanceValue(c.Appearance, Shape: (LooksOverride ?? Looks ?? LoadLooks())?.CaptureShape(key))),
            [CharacterPart.Buffs] = Set(new BuffValue(c.Buffs, c.Hunger.ToString(CultureInfo.InvariantCulture), c.Attributes)),
            [CharacterPart.Spawn] = Set(spawn),
        };
        foreach (var (part, rule) in result) Validate(part, rule);
        return result;
    }
}
