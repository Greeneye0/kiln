// SPDX-License-Identifier: MIT
using System.Text.Json;
using Xunit;
using static Kiln.ServerCharacterWire;

namespace Kiln;

public sealed class ServerCharacterCodecTests
{
    private static readonly CharacterKey Key = new(42, Guid.NewGuid());
    private sealed class Books : IServerCharacterJournal
    {
        public int Commits;
        public CharacterKey Expected = Key;
        public void ValidateRecords(JsonElement records) { }
        public int Points(IReadOnlyDictionary<uint, uint> entries) => 0;
        public Action? Apply(CharacterKey key, ServerCharacterWire current, ServerCharacterWire original, PartRule? quests, PartRule? knowledge)
        {
            Assert.Equal(Expected, key);
            if (knowledge?.Mode == PartMode.Reset) current.Knowledge.Clear();
            if (knowledge?.Mode == PartMode.Keep) current.Knowledge = new(original.Knowledge);
            return () => Commits++;
        }
        public (JsonElement Quests, JsonElement Knowledge) Capture(CharacterKey key, IReadOnlyDictionary<uint, uint> entries) =>
            (JsonSerializer.SerializeToElement(new { values = new { } }), JsonSerializer.SerializeToElement(new { values = new { } }));
    }

    private static ItemInfo Info(uint id, string name) => new(new ItemId(id), name, name, 100, default, default, false,
        0, 100, (byte)id, 0, Guid.NewGuid());

    // Stands in for Kiln.Visuals' look catalog: knows the preset "Preset 07" and writes the body byte.
    private sealed class Looks : IServerCharacterLooks
    {
        public readonly List<(AppearanceNames Names, byte[] Current)> Applied = [];
        public void Validate(AppearanceNames names)
        {
            if (names.Preset is not (null or "Preset 07")) throw new InvalidDataException($"Unknown preset '{names.Preset}'.");
        }
        public byte[] Apply(AppearanceNames names, byte[] current)
        {
            Applied.Add((names, current));
            var bytes = (byte[])current.Clone();
            if (names.Body != null) bytes[0] = names.Body == "male" ? (byte)1 : (byte)0;
            return bytes;
        }
    }

    // For ServerCharacterTests: a real character with a value in every part, and the real codec that builds from it.
    internal static (ServerCharacterCodec Codec, byte[] Upload) RealCharacter(CharacterKey key)
    {
        var hero = Progressed();
        hero.Knowledge[9] = 42;
        hero.Knowledge[3] = 1;
        return (Codec(new Books { Expected = key }), hero.Write());
    }

    private static ServerCharacterCodec Codec(Books? books = null, Looks? looks = null) => new()
    {
        JournalOverride = books ?? new Books(),
        LooksOverride = looks ?? new Looks(),
        LevelInfo = _ => (1000, 50),
        PointsPerLevel = () => 2,
        SkillTree = () =>
        [
            new(10, SkillNodeType.ActiveSkill, 2, 0, 0, 0, 0, 0, 0, 0, 12, 7),
            new(11, SkillNodeType.Attribute, 1, 3, 0, 0, 0, 0, 0, 1, 14, 7),
            new(12, SkillNodeType.Attribute, 1, 3, 0, 0, 0, 0, 0, 2, 16, 7),
        ],
        SkillName = n => n.Id == 10 ? "Double Jump" : "Spark",
        SkillCost = levels => levels.Sum(p => p.Value * (p.Key == 10 ? 2 : 1)),
        SpawnPoints = () => [new(RespawnKind.Base, 37, new EntityId(100), new WorldPosition(1, 2, 3))],
        Catalog = () => [Info(1, "Hat"), Info(2, "Arrow"), Info(3, "Gem") with { Category = ItemCategory.WeaponGem },
            Info(4, "Book"), Info(5, "Coat") with { IsGear = true, LevelMin = 5, LevelMax = 5 }],
        PerkNames = info => info.Id.Value == 5 ? ["game:warmth", "game:frost"] : [],
        SlotName = slot => slot switch { 1 => "Armour_Head", 2 => "Arrow", _ => null },
    };

    private static PartRule Set(string body) => new(PartMode.Set, JsonSerializer.Deserialize<JsonElement>(body));
    private static readonly PartRule Reset = new(PartMode.Reset);
    private static readonly PartRule Keep = new(PartMode.Keep);
    private static readonly byte[] Appearance = Enumerable.Range(1, 38).Select(i => (byte)i).ToArray();

    private static ServerCharacterWire Progressed() => new()
    {
        Version = 6, Appearance = Appearance, Level = 9, Xp = 215, Skills = { [10] = 1, [11] = 2, [12] = 0 },
        Buffs = [1, 0, 0, 0, .. new byte[20], 63, 0, .. new byte[70]], Hunger = -1258,
        Attributes = [0.25f, 1, 1, 0, 1],
        Inventory = new(5, [new(4, 2, 50), new(0, 4, 1, 0, 2, 3, 1, 2, [1, 2, 3, 4], 3, 2, 3, 2)],
            1, [new(1, 3, 1)], [null, 0, null, null], 2, 3, 15, 1, [0, 1, 3, 0]),
        Equipment = { [5] = new(0, 1, 1, Level: 5, SocketId: 0, SocketLevel: 0) },
    };

    [Fact]
    public void EarlySpawnResolvesProfilesWithoutACharacterBody()
    {
        var codec = Codec();
        Assert.Null(codec.ResolveSpawn(Keep));
        Assert.Equal(0u, codec.ResolveSpawn(Reset));
        Assert.Equal(0u, codec.ResolveSpawn(Set("""{"kind":"start"}""")));
        Assert.Equal(37u, codec.ResolveSpawn(Set("""{"kind":"base","x":1,"y":2,"z":3}""")));
        Assert.Throws<NotSupportedException>(() => codec.ResolveSpawn(Set("""{"kind":"base","x":1,"y":2,"z":7}""")));
    }

    [Fact]
    public void ByteExactWireAndCaptureRestoresAllNineParts()
    {
        var bytes = Progressed().Write();
        var codec = Codec();
        Assert.Equal(bytes, ServerCharacterWire.Read(bytes).Write());
        Assert.Equal(9, codec.Level(bytes));
        var profile = codec.Capture(Key, bytes, 37);
        Assert.Equal(9, profile.Count);
        Assert.All(profile.Values, rule => Assert.Equal(PartMode.Set, rule.Mode));
        Assert.Contains("Spark@14,7", profile[CharacterPart.Skills].Value!.Value.ToString());
        var blank = new ServerCharacterWire { Version = 6 }.Write();
        var built = codec.Build(Key, blank, blank, profile);
        Assert.All(built.Parts, p => Assert.True(p.Status == CharacterPartStatus.Applied, p.Reason));
        Assert.Equal(37u, built.Spawn);
        Assert.Equal(bytes, built.Upload);
    }

    [Fact]
    public void FreshKeepsOnlyAppearanceAndDelaysBookUntilCommit()
    {
        var p = Progressed();
        p.Knowledge[9] = 42;
        var original = p.Write();
        var books = new Books();
        var codec = Codec(books);
        var fresh = CharacterProfiles.Fresh().Parts.Where(r => r.Key != CharacterPart.ModData).ToDictionary();
        var expected = new ServerCharacterWire { Version = 6, Appearance = Appearance }.Write();
        var built = codec.Build(Key, original, original, fresh);
        Assert.Equal(9, built.Parts.Count);
        Assert.All(built.Parts, p => Assert.Equal(CharacterPartStatus.Applied, p.Status));
        Assert.Equal(0u, built.Spawn);
        Assert.Equal(0, books.Commits);
        Assert.Equal(expected, built.Upload);
        Assert.Equal(original, p.Write());
        built.Commit!();
        Assert.Equal(1, books.Commits);
    }

    [Fact]
    public void FreshDoesNotConsultEditedProgress()
    {
        var edited = Progressed().Write();
        edited[6 + 14 + 66] = 255; // corrupt the skill count and leave the creator bytes intact
        var fresh = CharacterProfiles.Fresh().Parts.Where(r => r.Key != CharacterPart.ModData).ToDictionary();
        var result = Codec().Build(Key, edited, edited, fresh);
        Assert.Equal(new ServerCharacterWire { Version = 6, Appearance = Appearance }.Write(), result.Upload);
    }

    [Fact]
    public void KeepLevelAndKnowledgeSkipsDiscardedVariableLengthProgress()
    {
        var p = Progressed();
        p.Knowledge[5] = 17;
        var edited = p.Write();
        edited[6 + 14 + 66] = 255; // corrupt the discarded skill count
        var rules = CharacterProfiles.Fresh().Parts.Where(r => r.Key != CharacterPart.ModData).ToDictionary();
        rules[CharacterPart.Level] = rules[CharacterPart.Knowledge] = Keep;
        var built = Codec().Build(Key, edited, edited, rules);
        Assert.Equal(new ServerCharacterWire
        {
            Version = 6, Appearance = Appearance, Level = 9, Xp = 215, Knowledge = { [5] = 17 },
        }.Write(), built.Upload);
    }

    [Fact]
    public void KeepingBuffsAndGearSkipsInvalidBagAndKnowledgeButStillReadsTheHungerTimer()
    {
        var p = Progressed();
        p.Inventory = p.Inventory with { MainPages = 0 };
        var edited = p.Write();
        edited[^4] = 255; // corrupt the discarded knowledge count
        var rules = CharacterProfiles.Fresh().Parts.Where(r => r.Key != CharacterPart.ModData).ToDictionary();
        rules[CharacterPart.Buffs] = rules[CharacterPart.Equipment] = Keep;
        var built = Codec().Build(Key, edited, edited, rules);
        Assert.Equal(new ServerCharacterWire
        {
            Version = 6, Appearance = Appearance, Buffs = p.Buffs, Hunger = p.Hunger, Attributes = p.Attributes,
            Equipment = p.Equipment,
        }.Write(), built.Upload);
    }

    [Fact]
    public void SelectiveLevelResetRejectsLosingRetainedSkills()
    {
        var bytes = Progressed().Write();
        var result = Codec().Build(Key, bytes, bytes, new Dictionary<CharacterPart, PartRule> { [CharacterPart.Level] = Reset });
        Assert.Null(result.Upload);
        Assert.Contains("retained skills", Assert.Single(result.Parts).Reason!);
    }

    [Fact]
    public void DedicatedServerHasTheLauncherEnglishSkillNames()
    {
        var codec = new ServerCharacterCodec();
        var skill = new SkillNode(0xffd5f940, SkillNodeType.ActiveSkill, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        Assert.Equal("Double Jump", codec.SkillName(skill));
    }

    [Fact]
    public void SelectiveResetReadsOnlyRequestedOriginalParts()
    {
        var p = Progressed();
        p.Knowledge[19] = 11;
        p.Knowledge[2] = 0;
        var orig = new ServerCharacterWire { Level = 3, Xp = 5 };
        var built = Codec().Build(Key, p.Write(), orig.Write(), new Dictionary<CharacterPart, PartRule>
        {
            [CharacterPart.Level] = Keep, [CharacterPart.Inventory] = Reset, [CharacterPart.Spawn] = Keep,
        });
        p.Level = 3;
        p.Xp = 5;
        p.Inventory = Bag.Empty;
        Assert.Equal(p.Write(), built.Upload);
        Assert.Null(built.Spawn);
    }

    [Theory]
    [InlineData(CharacterPart.Skills, """{"nodes":[{"name":"Spark"}]}""", CharacterPartStatus.Unsupported)]
    [InlineData(CharacterPart.Skills, """{"nodes":[{"name":"Spark@14,7","level":4}]}""", CharacterPartStatus.Failed)]
    [InlineData(CharacterPart.Skills, """{"nodes":[],"unspent":12}""", CharacterPartStatus.Unsupported)]
    [InlineData(CharacterPart.Spawn, """{"kind":"savePoint","x":1,"y":2,"z":3}""", CharacterPartStatus.Unsupported)]
    [InlineData(CharacterPart.Equipment, """{"slots":{"Shield":{"name":"Hat"}}}""", CharacterPartStatus.Failed)]
    [InlineData(CharacterPart.Inventory, """{"main":[{"name":"Alien"}]}""", CharacterPartStatus.Unsupported)]
    [InlineData(CharacterPart.Level, """{"level":5,"xp":1000}""", CharacterPartStatus.Failed)]
    public void RejectsCandidateWithoutCommittingAnyChanges(CharacterPart part, string json, CharacterPartStatus status)
    {
        var bytes = Progressed().Write();
        var result = Codec().Build(Key, bytes, bytes, new Dictionary<CharacterPart, PartRule>
            { [part] = Set(json), [CharacterPart.Quests] = Reset });
        Assert.Null(result.Upload);
        Assert.Null(result.Commit);
        Assert.Null(result.Spawn);
        Assert.Equal(status, result.Parts.Single(p => p.Part == part).Status);
        Assert.NotEmpty(result.Parts.Single(p => p.Part == part).Reason!);
    }

    [Theory]
    [InlineData(CharacterPart.Inventory, """{"main":[{"name":"Hat","liquid":1}]}""")]
    [InlineData(CharacterPart.Inventory, """{"main":[{"name":"Hat","liquid":3,"maxLiquid":2}]}""")]
    [InlineData(CharacterPart.Inventory, """{"main":[{"name":"Hat","durability":3,"maxDurability":2}]}""")]
    [InlineData(CharacterPart.Inventory, """{"main":[{"name":"Hat","perks":[],"upgrades":1,"maxUpgrades":1}]}""")]
    [InlineData(CharacterPart.Inventory, """{"main":[{"name":"Hat","slot":40}]}""")]
    [InlineData(CharacterPart.Inventory, """{"main":[],"references":{"arrow":0}}""")]
    [InlineData(CharacterPart.Inventory, """{"main":[{"name":"Hat","slot":1},{"name":"Hat","slot":1}]}""")]
    [InlineData(CharacterPart.Inventory, """{"main":[{"name":"0xff"}]}""")]
    [InlineData(CharacterPart.Inventory, """{"main":[{"name":"Hat","id":1}]}""")]
    [InlineData(CharacterPart.Level, """{"level":0}""")]
    [InlineData(CharacterPart.Level, """{"level":1,"level":2}""")]
    [InlineData(CharacterPart.Quests, """{"values":{"4294967295":1}}""")]
    [InlineData(CharacterPart.Buffs, """{"data":"AQAAAA=="}""")]
    [InlineData(CharacterPart.Appearance, """{"data":"AAAAAA=="}""")]
    [InlineData(CharacterPart.Appearance, """{}""")]
    [InlineData(CharacterPart.Appearance, """{"preset":"Nope"}""")]
    [InlineData(CharacterPart.Appearance, """{"preset":"7"}""")]
    [InlineData(CharacterPart.Appearance, """{"skin":" Skin 03"}""")]
    [InlineData(CharacterPart.Appearance, """{"race":"Elf"}""")]
    [InlineData(CharacterPart.Spawn, """{"kind":"base","x":1}""")]
    public void InvalidProfileFailsAtLoad(CharacterPart part, string json) =>
        Assert.ThrowsAny<Exception>(() => Codec().Validate(part, Set(json)));

    [Fact]
    public void NamedAppearanceAppliesOverTheDataOrTheCharactersOwn()
    {
        var bytes = Progressed().Write();
        var looks = new Looks();
        var codec = Codec(looks: looks);
        byte[] Apply(string json)
        {
            var rule = Set(json);
            codec.Validate(CharacterPart.Appearance, rule);
            var built = codec.Build(Key, bytes, bytes, new Dictionary<CharacterPart, PartRule> { [CharacterPart.Appearance] = rule });
            Assert.All(built.Parts, p => Assert.True(p.Status == CharacterPartStatus.Applied, p.Reason));
            return ServerCharacterWire.Read(built.Upload).Appearance;
        }

        var own = Apply("""{"preset":"Preset 07","body":"male"}""");
        byte[] male = [1, .. Appearance[1..]];
        Assert.Equal(male, own);
        Assert.Equal(Appearance, looks.Applied[^1].Current);
        Assert.Equal(new AppearanceNames(Body: "male", Preset: "Preset 07"), looks.Applied[^1].Names);

        var data = new byte[38];
        data[5] = 9;
        var over = Apply($$"""{"data":"{{Convert.ToBase64String(data)}}","body":"male"}""");
        Assert.Equal(data, looks.Applied[^1].Current);
        byte[] maleData = [1, 0, 0, 0, 0, 9, .. new byte[32]];
        Assert.Equal(maleData, over);

        var count = looks.Applied.Count;
        Assert.Equal(data, Apply($$"""{"data":"{{Convert.ToBase64String(data)}}"}"""));
        Assert.Equal(count, looks.Applied.Count); // data alone needs no catalog
        Assert.DoesNotContain("preset", codec.Capture(Key, bytes, 37)[CharacterPart.Appearance].Value!.Value.ToString());
    }

    // Records the order of the look layer's writes.
    private sealed class OrderLooks(List<string> log) : IServerCharacterLooks
    {
        public void Validate(AppearanceNames names) { }
        public byte[] Apply(AppearanceNames names, byte[] current) => (byte[])current.Clone();
        public byte[] Apply(CharacterKey key, AppearanceNames names, byte[] current, out Action? overlay)
        {
            overlay = () => log.Add("looks");
            return (byte[])current.Clone();
        }
        public Action? ClearOverlay(CharacterKey key, bool keepShape) => () => log.Add(keepShape ? "clear-looks" : "clear-all");
        public Action CommitShape(CharacterKey key, ShapeFactors shape) => () => log.Add("shape " + shape.Height.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void TheLookLayerIsWrittenAfterTheJournalNamedLooksFirstThenTheShape()
    {
        var bytes = Progressed().Write();
        var log = new List<string>();
        var codec = new ServerCharacterCodec
        {
            JournalOverride = new Books(), LooksOverride = new OrderLooks(log), LevelInfo = _ => (1000, 50),
            PointsPerLevel = () => 2, SkillTree = () => [], SkillName = _ => "", SkillCost = _ => 0, SpawnPoints = () => [],
            Catalog = () => [], PerkNames = _ => [], SlotName = _ => null,
        };
        CharacterBuild Build(PartRule rule)
        {
            if (rule.Mode == PartMode.Set) codec.Validate(CharacterPart.Appearance, rule);
            var built = codec.Build(Key, bytes, bytes, new Dictionary<CharacterPart, PartRule> { [CharacterPart.Appearance] = rule });
            Assert.All(built.Parts, p => Assert.True(p.Status == CharacterPartStatus.Applied, p.Reason));
            return built;
        }

        // names and a shape: nothing before the upload commits, and nothing in the journal's commit (it runs before the
        // profile's mod data replaces the carried data); LookCommit (after mod data) writes the looks, then the shape
        var built = Build(Set("""{"preset":"Preset 07","shape":{"height":1.2}}"""));
        Assert.Empty(log);
        built.Commit?.Invoke();
        Assert.Empty(log);
        built.LookCommit!();
        Assert.Equal(new[] { "looks", "shape 1.2" }, log);
        Assert.Null(built.LookClear);

        // a shape alone: only the shape
        log.Clear();
        var shapeOnly = Build(Set("""{"shape":{"height":0.9}}"""));
        Assert.Null(shapeOnly.LookClear);
        shapeOnly.LookCommit!();
        Assert.Equal(new[] { "shape 0.9" }, log);

        // raw data and a shape: the data's fields go from the layer (the shape stays) before the profile's mod data
        // (LookClear), so mod data that holds the layer (a captured profile) brings the captured looks back; then the
        // new shape after the mod data (LookCommit)
        log.Clear();
        var raw = Build(Set($$$"""{"data":"{{{Convert.ToBase64String(new byte[38])}}}","shape":{"height":1.1}}"""));
        raw.LookClear!();
        Assert.Equal(new[] { "clear-looks" }, log);
        raw.LookCommit!();
        Assert.Equal(new[] { "clear-looks", "shape 1.1" }, log);

        // reset: the whole layer, after the mod data
        log.Clear();
        var reset = Build(Reset);
        Assert.Null(reset.LookClear);
        reset.LookCommit!();
        Assert.Equal(new[] { "clear-all" }, log);
    }

    private sealed class ShapeLooks : IServerCharacterLooks
    {
        public readonly List<ShapeFactors> Checked = [];
        public void Validate(AppearanceNames names) { }
        public byte[] Apply(AppearanceNames names, byte[] current) => (byte[])current.Clone();
        public void ValidateShape(ShapeFactors shape) => Checked.Add(shape);
    }

    [Fact]
    public void AShapesProportionsAreTypedAndCheckedWithTheProfile()
    {
        var looks = new ShapeLooks();
        var codec = new ServerCharacterCodec { LooksOverride = looks };
        void Validate(string shape) => codec.Validate(CharacterPart.Appearance, Set("{\"shape\":" + shape + "}"));

        Validate("{\"height\":0.8}");
        Assert.Empty(looks.Checked);                       // no proportions: no look catalog is needed
        Validate("{\"height\":0.8,\"proportions\":{\"legs\":{\"length\":0.75,\"thickness\":1.3},\"head\":{}," +
                 "\"bones\":{\"j40\":{\"length\":1.2}}}}");
        var proportions = Assert.Single(looks.Checked).Proportions!;
        Assert.Equal(new SizeFactors(0.75f, 1.3f), proportions.Legs);
        Assert.Equal(new SizeFactors(), proportions.Head);
        Assert.Equal(new SizeFactors(1.2f), proportions.Bones!["j40"]);

        foreach (var bad in new[]
        {
            "{\"proportions\":{\"legs\":{\"length\":0}}}", "{\"proportions\":{\"bones\":{\"j40\":{\"thickness\":-1}}}}",
            "{\"proportions\":{\"bones\":{\"j40\":null}}}", "{\"proportions\":{\"wings\":{}}}",
            "{\"proportions\":{\"legs\":{\"width\":2}}}",
        })
            Assert.ThrowsAny<Exception>(() => Validate(bad));
    }

    [Fact]
    public void NamedAppearancePartsValidateAndCommitLookOverlayWithoutDirtyingGameBytes()
    {
        var bytes = Progressed().Write();
        var commits = 0;
        var cleared = new List<bool>();
        var looks = new OverlayLooks(() => commits++, keepShape => cleared.Add(keepShape));
        var codec = new ServerCharacterCodec
        {
            JournalOverride = new Books(),
            LooksOverride = looks,
            LevelInfo = _ => (1000, 50),
            PointsPerLevel = () => 2,
            SkillTree = () => [],
            SkillName = _ => "",
            SkillCost = _ => 0,
            SpawnPoints = () => [],
            Catalog = () => [],
            PerkNames = _ => [],
            SlotName = _ => null,
        };

        var rule = Set("""{"preset":"Preset 07","parts":{"chest":"demo:elder-chest","hands":"none"}}""");
        codec.Validate(CharacterPart.Appearance, rule);
        var built = codec.Build(Key, bytes, bytes, new Dictionary<CharacterPart, PartRule> { [CharacterPart.Appearance] = rule });
        Assert.All(built.Parts, p => Assert.True(p.Status == CharacterPartStatus.Applied, p.Reason));
        Assert.NotNull(looks.LastParts);
        Assert.Equal("demo:elder-chest", looks.LastParts!["chest"]);
        Assert.Equal("none", looks.LastParts["hands"]);
        Assert.Equal(0, commits);
        // The look overlay is its own commit (run after the profile's modData), never folded into the journal's.
        Assert.Null(built.Commit);
        built.LookCommit!();
        Assert.Equal(1, commits);

        // Data-only appearance clears the overlay's byte fields and parts before the mod data (LookClear) but keeps the
        // shape; reset clears it all after the mod data (LookCommit); keep leaves it.
        var dataOnly = Set($$"""{"data":"{{Convert.ToBase64String(new byte[38])}}"}""");
        var builtData = codec.Build(Key, bytes, bytes, new Dictionary<CharacterPart, PartRule> { [CharacterPart.Appearance] = dataOnly });
        Assert.Empty(cleared);
        Assert.Null(builtData.LookCommit);
        builtData.LookClear!();
        Assert.Equal(new[] { true }, cleared);
        var builtReset = codec.Build(Key, bytes, bytes, new Dictionary<CharacterPart, PartRule> { [CharacterPart.Appearance] = new(PartMode.Reset) });
        Assert.Null(builtReset.LookClear);
        builtReset.LookCommit!();
        Assert.Equal(new[] { true, false }, cleared);
        var builtKeep = codec.Build(Key, bytes, bytes, new Dictionary<CharacterPart, PartRule> { [CharacterPart.Appearance] = new(PartMode.Keep) });
        Assert.Null(builtKeep.LookCommit);
        Assert.Null(builtKeep.LookClear);

        // Reject invalid parts structures (empty, non-string, blank, raw hex).
        Assert.ThrowsAny<Exception>(() => codec.Validate(CharacterPart.Appearance, Set("""{"parts":{}}""")));
        Assert.ThrowsAny<Exception>(() => codec.Validate(CharacterPart.Appearance, Set("""{"parts":{"chest":123}}""")));
        Assert.ThrowsAny<Exception>(() => codec.Validate(CharacterPart.Appearance, Set("""{"parts":{"chest":"0x12345678"}}""")));
        Assert.ThrowsAny<Exception>(() => codec.Validate(CharacterPart.Appearance, Set("""{"parts":{"chest":" spaced"}}""")));
    }

    private sealed class OverlayLooks(Action onCommit, Action<bool> onClear) : IServerCharacterLooks
    {
        public IReadOnlyDictionary<string, string>? LastParts;
        public void Validate(AppearanceNames names)
        {
            if (names.Preset is not (null or "Preset 07")) throw new InvalidDataException($"Unknown preset '{names.Preset}'.");
        }
        public byte[] Apply(AppearanceNames names, byte[] current) => (byte[])current.Clone();
        public byte[] Apply(CharacterKey key, AppearanceNames names, byte[] current, out Action? overlay)
        {
            LastParts = names.Parts;
            overlay = onCommit;
            return (byte[])current.Clone();
        }
        public Action? ClearOverlay(CharacterKey key, bool keepShape) => () => onClear(keepShape);
    }

    [Fact]
    public void CaptureRejectsAnEquipmentSlotThatWouldFailOnRestore()
    {
        var p = Progressed();
        p.Equipment[5] = new(0, 2, 1); // arrow in a head slot
        Assert.Throws<InvalidDataException>(() => Codec().Capture(Key, p.Write(), 37));
    }

    [Fact]
    public void NamedPerksUnlockTheTypesSlotsAndTheLevelIncludesTheirBonus()
    {
        var bytes = Progressed().Write();
        CharacterBuild Apply(string json) => Codec().Build(Key, bytes, bytes,
            new Dictionary<CharacterPart, PartRule> { [CharacterPart.Inventory] = Set(json) });
        var match = Apply("""{"main":[{"name":"Coat","level":6,"perks":["game:warmth"]}]}""");
        var item = Assert.Single(ServerCharacterWire.Read(match.Upload!).Inventory.Main);
        Assert.Equal((byte)1, item.Upgrades);
        Assert.Equal((byte)6, item.Level);
        var wrongOrder = Apply("""{"main":[{"name":"Coat","level":6,"perks":["game:frost"]}]}""");
        Assert.Equal(CharacterPartStatus.Unsupported, Assert.Single(wrongOrder.Parts).Status);
        var badLevel = Apply("""{"main":[{"name":"Coat","level":8,"maxUpgrades":2,"upgrades":1}]}""");
        Assert.Null(badLevel.Upload);
        Assert.Contains("would change the level", Assert.Single(badLevel.Parts).Reason!);
    }

    [Fact]
    public void RejectsUnrecognizedRevisionTruncationAndLengthMismatch()
    {
        var valid = Progressed().Write();
        var codec = Codec();
        for (var i = 0; i < valid.Length; i++) Assert.Null(codec.Level(valid[..i]));
        Assert.Null(codec.Level([.. valid, 0]));
        valid[16] = 7;
        var bad = codec.Build(Key, valid, valid, new Dictionary<CharacterPart, PartRule> { [CharacterPart.Level] = Reset });
        Assert.Null(bad.Upload);
        Assert.Equal(CharacterPartStatus.Unsupported, Assert.Single(bad.Parts).Status);
    }

    // Opt in with a private directory of decompressed S2BH blocks and matching player_knowledge
    // payloads from the RE corpus. The game upload omits the local knowledge container's revision.
    [Fact]
    public void RealCharacterBlocksRoundTrip()
    {
        if (Environment.GetEnvironmentVariable("KILN_CHARACTER_CORPUS") is not { } path) return;
        var seen = new HashSet<int>();
        var files = Directory.GetFiles(path, "*.entity");
        Assert.NotEmpty(files);
        foreach (var file in files)
        {
            var entity = File.ReadAllBytes(file);
            var knowledge = File.ReadAllBytes(Path.ChangeExtension(file, ".knowledge"))[4..];
            using var stream = new MemoryStream();
            using var w = new BinaryWriter(stream);
            w.Write((ushort)0);
            w.Write(entity.Length);
            w.Write(entity);
            w.Write(knowledge.Length);
            w.Write(knowledge);
            var upload = stream.ToArray();
            var data = ServerCharacterWire.Read(upload);
            Assert.Equal(upload, data.Write());
            seen.Add(data.Version);
            var fresh = CharacterProfiles.Fresh().Parts.Where(p => p.Key != CharacterPart.ModData).ToDictionary();
            var created = Codec().Build(Key, upload, upload, fresh);
            Assert.Equal(new ServerCharacterWire { Version = data.Version, Appearance = data.Appearance }.Write(), created.Upload);
        }
        Assert.Contains(5, seen);
        Assert.Contains(6, seen);
    }
}
