// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Text.Json;
using Xunit;

namespace Kiln;

// Exercise the real world store and the upload/leave callbacks with a tiny fake two-field entity.
// The format and the native client echo have separate tests in their own services.
[Collection("instance data")]
public sealed partial class ServerCharacterTests : IDisposable
{
    private static readonly CharacterKey Hero = InstanceHarness.Hero;
    private static readonly CharacterKey Other = new(Hero.Account, Guid.NewGuid());
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;
    private static readonly FieldInfo State = typeof(ServerCharacters).GetField("_status", Hidden)!;
    private static readonly FieldInfo Options = typeof(ServerCharacters).GetField("_options", Hidden)!;
    private readonly object? _oldState = State.GetValue(null), _oldOptions = Options.GetValue(null);
    private readonly string _oldRoot = KilnPaths.Root;
    private readonly string? _oldConfig = (string?)typeof(KilnPaths).GetField("_config", Hidden)!.GetValue(null);
    private readonly InstanceHarness _world = new();
    private readonly IServerCharacterCodec? _oldCodec = ServerCharacterParts.Codec;
    private readonly Codec _codec = new();

    private sealed class Codec : IServerCharacterCodec
    {
        internal bool Reject, FailCommit;
        internal int Calls, Commits;
        internal uint Scene = 37;
        internal Action<CharacterKey>? OnCommit, OnLookCommit, OnLookClear;
        public uint? ResolveSpawn(PartRule rule) => rule.Mode switch
        {
            PartMode.Keep => null,
            PartMode.Reset => 0,
            _ => Scene,
        };
        public CharacterBuild Build(CharacterKey key, byte[] current, byte[] original, IReadOnlyDictionary<CharacterPart, PartRule> rules)
        {
            Calls++;
            var bytes = current.ToArray();
            if (rules.ContainsKey(CharacterPart.Level)) bytes[0] = 1;
            if (rules.ContainsKey(CharacterPart.Inventory)) bytes[1] = 0;
            if (rules.ContainsKey(CharacterPart.Appearance)) bytes[2] = original[2];
            return new(bytes, rules.Keys.Select(p => Reject && p == CharacterPart.Inventory
                ? new CharacterPartResult(p, CharacterPartStatus.Unsupported, "bag unavailable")
                : new CharacterPartResult(p, CharacterPartStatus.Applied)).ToArray(),
                () => { if (FailCommit) throw new InvalidOperationException("Journal write failed"); OnCommit?.Invoke(key); Commits++; },
                rules.TryGetValue(CharacterPart.Spawn, out var spawn) ? ResolveSpawn(spawn) : null,
                OnLookCommit is { } look ? () => look(key) : null,
                OnLookClear is { } clear ? () => clear(key) : null);
        }

        public IReadOnlyDictionary<CharacterPart, PartRule> Capture(CharacterKey key, byte[] current, uint? scene) =>
            throw new NotSupportedException();
        public void Validate(CharacterPart part, PartRule rule)
        {
            if (rule.Value is not { ValueKind: JsonValueKind.Object }) throw new InvalidDataException("Expected an object.");
        }
        public int? Level(byte[] current) => current[0];
    }

    public ServerCharacterTests()
    {
        ServerCharacterParts.Codec = _codec;
        typeof(KilnPaths).GetProperty("Root")!.SetValue(null, _world.Root);
        typeof(KilnPaths).GetProperty("Config")!.SetValue(null, null); // Use this world's private config even with a profile override.
        State.SetValue(null, new ServerCharactersStatus(true, true, null));
        Options.SetValue(null, new ServerCharacterOptions());
    }

    public void Dispose()
    {
        State.SetValue(null, _oldState);
        Options.SetValue(null, _oldOptions);
        typeof(KilnPaths).GetProperty("Root")!.SetValue(null, _oldRoot);
        typeof(KilnPaths).GetProperty("Config")!.SetValue(null, _oldConfig);
        ServerCharacterParts.Codec = _oldCodec;
        _world.Dispose();
    }

    private ServerCharacterManager Open(string key = "character", string mode = "persist")
    {
        var options = new ServerCharacterOptions { Key = key, Mode = mode };
        Options.SetValue(null, options);
        return new(_world.Root, options) { Connected = _ => true, Spawn = (_, _) => null };
    }

    [Fact]
    public void SettingsAreOffByDefaultAndChoosePlayerThenRoleThenDefault()
    {
        Assert.False(ServerCharacterOptions.Parse("{}").Enabled);
        var p = CharacterProfiles.Fresh();
        foreach (var name in new[] { "member", "guest", "builder" }) CharacterProfiles.Save(p with { Name = name });
        var settings = ServerCharacterOptions.Parse("""
            {"enabled":true,"key":"account","mode":"everyJoin",
             "profile":{"default":"fresh","players":{"11":"member","22":"guest"},"roles":{"Builders":"builder"}}}
            """);
        Assert.Equal("member", settings.Profile.Select(11, 22, ["Builders"]));
        Assert.Equal("guest", settings.Profile.Select(10, 22, ["Builders"]));
        Assert.Equal("builder", settings.Profile.Select(10, 12, ["Builders"]));
        Assert.Equal("fresh", settings.Profile.Select(10, 12, []));
        Assert.Equal("account", settings.Key);
        Assert.Equal("everyJoin", settings.Mode);
        ServerCharacters.SaveOptionsJson("""{"enabled":true}""");
        Assert.True(ServerCharacterOptions.Parse(ServerCharacters.ReadOptionsJson()).Enabled);
        Assert.Throws<InvalidDataException>(() => ServerCharacters.SaveOptionsJson("""{"key":"steam"}"""));
        Assert.True(ServerCharacterOptions.Parse(ServerCharacters.ReadOptionsJson()).Enabled);
    }

    private static string Repo([System.Runtime.CompilerServices.CallerFilePath] string self = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(self)!, "..", "..", ".."));

    // docs/kiln/services/server-characters.md, "Your server already has players": the guide's own two files, read by the real
    // loaders and played by the real codec. Every byte of the character a player brings must reach the server.
    [Fact]
    public void TheGuidesProfileForAServerWithPlayersLosesNothing()
    {
        var guide = File.ReadAllText(Path.Combine(Repo(), "docs", "kiln", "services", "server-characters.md")).ReplaceLineEndings("\n");
        var section = guide[guide.IndexOf("## Your server already has players", StringComparison.Ordinal)..];
        Assert.True(guide.IndexOf("## Your server already has players", StringComparison.Ordinal) <
            guide.IndexOf("## Start everyone fresh", StringComparison.Ordinal));
        var json = section.Split("```json\n").Skip(1).Take(2).Select(b => b[..b.IndexOf("```", StringComparison.Ordinal)]).ToArray();

        // the schema knows every part, and the example names every part: one left out would follow fresh
        using var schema = JsonDocument.Parse(File.ReadAllText(Path.Combine(Repo(), "schema", "character-profile.schema.json")));
        using var example = JsonDocument.Parse(json[0]);
        var root = schema.RootElement.GetProperty("properties");
        Assert.Equal(root.EnumerateObject().Select(p => p.Name).Order(), example.RootElement.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(root.GetProperty("parts").GetProperty("properties").EnumerateObject().Select(p => p.Name).Order(),
            example.RootElement.GetProperty("parts").EnumerateObject().Select(p => p.Name).Order());

        var (codec, brought) = ServerCharacterCodecTests.RealCharacter(Hero);
        ServerCharacterParts.Codec = codec;
        CharacterProfiles.SaveJson(json[0]);
        var profile = CharacterProfiles.Load("keep-everything")!;
        Assert.All(CharacterProfiles.Names.Values, part => Assert.Equal(PartMode.Keep, profile.Parts[part].Mode));
        var options = ServerCharacterOptions.Parse(json[1], startup: true);
        Assert.True(options.Enabled);
        Assert.Equal("keep-everything", options.Profile.Select(1, 2, ["Anyone"]));
        Options.SetValue(null, options);
        var spawns = 0;
        ServerCharacterManager Start() => new(_world.Root, options) { Connected = _ => true, Spawn = (_, _) => { spawns++; return null; } };

        var server = Start();
        Assert.Null(server.PlanSpawn(1, Hero, "Hero", null));
        Assert.Equal(brought, server.Join(1, Hero, "Hero", null, brought));
        Assert.Equal(brought, server.Store.Read(Hero)!.Upload);
        Assert.Equal(0, spawns);   // the world's own spawn point stays
        Assert.Equal(PartMode.Keep, server.TakeImportRule(1, Hero)!.Mode);   // every mod's carried data may come along

        // the next visit plays the server's copy, whatever the player's file says by then
        var later = ServerCharacterWire.Read(brought);
        later.Level = 12;
        server.Save(1, Hero, later.Write(), true);
        Assert.Equal(later.Write(), Start().Join(2, Hero, "Hero", null, brought));
    }

    [Theory]
    [InlineData("""{"enabled":true,"enabled":false}""")]
    [InlineData("""{"enable":true}""")]
    [InlineData("""{"mode":"always"}""")]
    [InlineData("""{"profile":null}""")]
    [InlineData("""{"profile":{"players":{"0":"fresh"}}}""")]
    [InlineData("""{"profile":{"default":"../escape"}}""")]
    [InlineData("""{"profile":{"roles":{"group":"nonexistent"}}}""")]
    public void InvalidSettingsDoNotSilentlyEnableDefaults(string json)
    {
        var ex = Record.Exception(() => ServerCharacterOptions.Parse(json));
        Assert.True(ex is InvalidDataException or JsonException, ex?.ToString() ?? "Invalid settings accepted.");
    }

    [Fact]
    public void FreshResetsEverythingExceptAppearanceAndSavedProfilesAreDetached()
    {
        var p = CharacterProfiles.Load("fresh")!;
        Assert.Equal(10, p.Parts.Count);
        foreach (var (part, entry) in p.Parts)
            Assert.Equal(part == CharacterPart.Appearance ? PartMode.Keep : PartMode.Reset, entry.Mode);
        Assert.Throws<InvalidDataException>(() => CharacterProfiles.Save(p));
        var custom = CharacterProfiles.Parse("""
            {"name":"start","displayName":"Start","revision":4,
             "parts":{"skills":"keep","level":{"set":{"level":2}},"modData":{"set":{"mod-a":"keep","mod-b":"reset"}}}}
            """);
        CharacterProfiles.Save(custom);
        Assert.Equal(CharacterProfiles.Serialize(custom), CharacterProfiles.ReadJson("start"));
        Assert.Equal(PartMode.Keep, custom.Parts[CharacterPart.Skills].Mode);
        Assert.Equal(PartMode.Reset, custom.Parts[CharacterPart.Inventory].Mode);
        Assert.Equal(2, custom.Parts[CharacterPart.Level].Value!.Value.GetProperty("level").GetInt32());
        var rule = custom.Parts[CharacterPart.ModData];
        Assert.True(ServerModData.NeedsOffer(rule));
        Assert.True(ServerModData.Keeps(rule, "mod-a"));
        Assert.False(ServerModData.Keeps(rule, "mod-b"));
        Assert.False(ServerModData.Keeps(rule, "unlisted"));
    }

    [Theory]
    [InlineData("""{"inventory":"clear"}""")]
    [InlineData("""{"quests":{"set":null}}""")]
    [InlineData("""{"level":{"set":1}}""")]
    [InlineData("""{"skills":{"set":{},"reset":true}}""")]
    [InlineData("""{"spwan":"reset"}""")]
    [InlineData("""{"modData":{"set":{"invalid/mod":"keep"}}}""")]
    [InlineData("""{"modData":{"set":{"some-mod":"skip"}}}""")]
    public void IncorrectRulesIdentifyWhyTheyAreRefused(string parts)
    {
        var ex = Assert.Throws<InvalidDataException>(() => CharacterProfiles.Parse(
            """{"name":"test","displayName":"Test","revision":1,"parts":""" + parts + "}"));
        Assert.NotEmpty(ex.Message);
    }

    [Fact]
    public void AtomicOverwriteKeepsThePreviousSaveAndThreeReadableBackups()
    {
        var store = Open().Store;
        void Write(byte level) => store.Write(Hero, "Hero", "fresh", 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 5, level, [level, 0, 255]);
        for (byte i = 1; i <= 5; i++) Write(i);
        var path = store.FileName(Hero);
        for (int i = 1; i <= 3; ++i) Assert.Equal(5 - i, File.ReadAllBytes(path + "." + i)[^3]);
        Assert.False(File.Exists(path + ".4"));
        var previous = WorldStore.IoHook;
        try
        {
            int rename = 0;
            WorldStore.IoHook = op => { if (op == "rename" && ++rename == 2) throw new IOException("Interrupted write"); };
            Assert.Throws<IOException>(() => Write(6));
        }
        finally { WorldStore.IoHook = previous; }
        Assert.Equal(new byte[] { 5, 0, 255 }, store.Read(Hero)!.Upload);
        File.WriteAllText(path + ".tmp-123", "incomplete");
        var backup = new Dictionary<string, string>();
        ServerCharacterStore.Backup(_world.Root, "test", backup.Add);
        Assert.Equal(4, backup.Count);
        Assert.Equal(Path.Combine("worlds", "test", "server-characters", Path.GetFileName(path)), backup[path]);
        Assert.True(store.Delete(Hero));
        Assert.Empty(store.List());
        Assert.False(File.Exists(path + ".1"));
    }

    [Fact]
    public void CorruptOrCrossAccountDataIsNeverOverwrittenOrReturned()
    {
        var manager = Open();
        manager.Join(1, Hero, "Hero", null, [8, 2, 1]);
        var store = manager.Store;
        Assert.Throws<InvalidDataException>(() => store.Read(new CharacterKey(45, Hero.Id)));
        var path = store.FileName(Hero);
        var bytes = File.ReadAllBytes(path);
        bytes[^1] ^= 1;
        File.WriteAllBytes(path, bytes);
        Assert.Throws<InvalidDataException>(() => store.Read(Hero));
        Assert.Throws<InvalidDataException>(() => manager.Save(1, Hero, [2, 3, 1], false));
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Empty(new ServerCharacterStore(Path.Combine(_world.Root, "another-world"), false).List());
    }

    [Fact]
    public void ProgressSurvivesSavesLeaveAndRestartWithoutReadingTheReturnedUpload()
    {
        var manager = Open();
        var initial = new byte[] { 30, 20, 5 };
        using var created = Events.On<ServerCharacterCreatedEvent>(e => _world.Events.Add(e));
        using var saved = Events.On<ServerCharacterSavedEvent>(e => _world.Events.Add(e));
        Assert.Equal(new byte[] { 1, 0, 5 }, manager.Join(1, Hero, "Hero", null, initial));
        Assert.Equal(new byte[] { 30, 20, 5 }, initial);
        var result = Assert.Single(_world.Of<ServerCharacterCreatedEvent>());
        Assert.Equal(10, result.Parts.Count);
        Assert.All(result.Parts, p => Assert.Equal(CharacterPartStatus.Applied, p.Status));
        manager.Save(1, Hero, [2, 1, 5], false);
        manager.Save(1, Hero, [3, 5, 5], true, scene: 123);
        Assert.Equal([false, true], _world.Of<ServerCharacterSavedEvent>().Select(e => e.Final));
        Assert.False(manager.Delete(Hero));
        Assert.Throws<InvalidDataException>(() => manager.Save(1, Other, [1, 2, 3], true));
        var restart = Open();
        Assert.Equal(new byte[] { 3, 5, 5 }, restart.Join(2, Hero, "Hero", null, [255, 255, 6]));
        Assert.Equal(1, _codec.Calls);
        Assert.Equal(123u, restart.Store.Read(Hero)!.Header.RespawnScene);
        Assert.Equal(new byte[] { 1, 0, 7 }, restart.Join(3, Other, "Hero", null, [77, 99, 7]));
        Assert.Equal(2, restart.Store.List().Count());
    }

    [Fact]
    public void PendingPartialResetSurvivesSubsequentSavesAndOnlyChangesSelectedParts()
    {
        var manager = Open();
        manager.Join(1, Hero, "Hero", null, [30, 7, 4]);
        var result = manager.Schedule(Hero, null, [CharacterPart.Inventory]);
        Assert.True(result.Ok && result.Pending);
        Assert.Null(((IKilnResult)result).Reason);
        Assert.Empty(result.Parts);
        manager.Save(1, Hero, [10, 40, 6], true);
        var pending = manager.Store.Read(Hero)!;
        Assert.True(ServerCharacterManager.Info(pending).Pending);
        Assert.Equal(new byte[] { 10, 40, 6 }, pending.Upload);
        var restart = Open();
        Assert.Equal(new byte[] { 10, 0, 6 }, restart.Join(2, Hero, "Hero", null, [255, 255, 5]));
        Assert.Null(restart.Store.Read(Hero)!.Header.Pending);
    }

    [Fact]
    public void UnsupportedFailedAndMissingSpawnCannotReplaceOrConsumeAQueuedSave()
    {
        var manager = Open();
        manager.Join(1, Hero, "Hero", null, [6, 0, 9]);
        manager.Save(1, Hero, [8, 2, 9], true);
        manager.Schedule(Hero, null, []);
        _codec.Reject = true;
        Assert.Contains("Inventory=Unsupported", Assert.Throws<InvalidDataException>(() => Open().Join(2, Hero, "Hero", null, [3, 2, 7])).Message);
        _codec.Reject = false;
        var blocked = Open();
        blocked.Spawn = (_, _) => "no spawn symbol";
        Assert.Throws<NotSupportedException>(() => blocked.Join(2, Hero, "Hero", null, [3, 2, 7]));
        _codec.FailCommit = true;
        Assert.Throws<InvalidOperationException>(() => Open().Join(2, Hero, "Hero", null, [3, 2, 7]));
        var remaining = manager.Store.Read(Hero)!;
        Assert.NotNull(remaining.Header.Pending);
        Assert.Equal(new byte[] { 8, 2, 9 }, remaining.Upload);
        var path = manager.Store.FileName(Hero);
        Assert.Equal(File.ReadAllBytes(path), File.ReadAllBytes(path + ".1"));
        Assert.Throws<InvalidOperationException>(() => Open().Join(3, Other, "Other", null, [3, 2, 7]));
        Assert.Null(manager.Store.Read(Other));
    }

    [Fact]
    public void EveryJoinReappliesTheProfileAndAccountModeKeepsTheActualGuid()
    {
        var first = Open("account");
        first.Join(1, Hero, "Hero", null, [20, 9, 1]);
        first.Save(1, Hero, [19, 5, 1], true);
        Assert.Throws<InvalidOperationException>(() => first.Join(2, Other, "Other", null, [5, 2, 7]));
        var second = Open("account");
        Assert.Equal(new byte[] { 19, 5, 1 }, second.Join(2, Other, "Other", null, [5, 2, 7]));
        second.Save(2, Other, [21, 6, 1], true);
        Assert.Equal(Other, Assert.Single(second.Store.List()).Key);
        var arena = Open("account", "everyJoin");
        Assert.Equal(new byte[] { 1, 0, 8 }, arena.Join(3, Hero, "Hero", null, [90, 8, 8]));
        Assert.Equal(Hero, Assert.Single(arena.Store.List()).Key);
        Assert.Empty(Open().Store.List());
    }

    [Fact]
    public void CarriedDataIsIsolatedWhenDisabledAndServerSessionsNeverPushEvenOnLeave()
    {
        var status = State.GetValue(null);
        State.SetValue(null, new ServerCharactersStatus(false, false, null));
        CharacterStore.Replace(Hero, new Dictionary<string, Dictionary<string, string>> { ["old"] = new() { ["points"] = "85" } });
        var oldStorage = PlayerStorageStore.Scope(Hero);
        State.SetValue(null, status);
        Assert.Empty(CharacterStore.Snapshot(Hero));
        Assert.NotEqual(oldStorage, PlayerStorageStore.Scope(Hero));
        var manager = Open("account");
        manager.Join(1, Hero, "Hero", null, [15, 2, 1]);
        ServerModData.Apply(Hero, new PartRule(PartMode.Set, JsonSerializer.SerializeToElement(new { rewards = new { points = 7 } })));
        Assert.Equal("7", CharacterStore.Snapshot(Other)["rewards"]["points"]);
        Assert.Equal(7, ServerModData.Capture(Hero).Value!.Value.GetProperty("rewards").GetProperty("points").GetInt32());
        var type = typeof(CharacterSync).GetNestedType("Session", Hidden)!;
        var session = Activator.CreateInstance(type, Hidden, null, [Hero, new EntityId(1), "Hero"], null)!;
        type.GetField("ServerOwned", Hidden)!.SetValue(session, true);
        type.GetField("Speaks", Hidden)!.SetValue(session, true);
        type.GetField("Local", Hidden)!.SetValue(session, true);
        foreach (var final in new[] { false, true })
            typeof(CharacterSync).GetMethod("Push", Hidden)!.Invoke(null, [session, final]);
        Assert.Null(type.GetField("Sent", Hidden)!.GetValue(session));
        Assert.False(File.Exists(CharacterSidecar.PathOf(Hero.Id)));
        manager.Connected = _ => false;
        Assert.True(manager.Delete(Hero));
        Assert.Empty(CharacterStore.Snapshot(Other));
        State.SetValue(null, new ServerCharactersStatus(false, false, null));
        Assert.Equal("85", CharacterStore.Snapshot(Hero)["old"]["points"]);
    }

    [Fact]
    public void DisabledStartupIgnoresRemovedProfileButAnEnabledServerRefusesIt()
    {
        Assert.False(ServerCharacterOptions.AtStartup("""{"enabled":false,"profile":{"default":"gone"}}""").Enabled);
        Assert.False(ServerCharacterOptions.AtStartup("""{"profile":{"default":"gone"}}""").Enabled);
        Assert.Throws<JsonException>(() => ServerCharacterOptions.AtStartup("""{"enable":true}"""));
        Assert.Throws<InvalidDataException>(() => ServerCharacterOptions.AtStartup("""{"enabled":true,"profile":{"default":"gone"}}"""));
        Assert.Throws<JsonException>(() => ServerCharacterOptions.AtStartup("""{"enabled":true,"enabled":false}"""));
    }

    [Fact]
    public void ASecondUploadBeforeTheRosterScanCannotRetireTheFirstCharacter()
    {
        var server = Open();
        server.Connected = _ => false;
        server.Join(1, Hero, "First", null, [3, 2, 1]);
        server.Join(2, Other, "Second", null, [5, 4, 3]);
        server.Save(1, Hero, [7, 6, 1], true);
        Assert.Equal(7, server.Store.Read(Hero)!.Header.Level);
    }

    [Fact]
    public void AccountSwitchRetainsSpawnAndWritesActualIdBeforeTheNextWorldSave()
    {
        var server = Open("account");
        server.Join(1, Hero, "First", null, [3, 2, 1]);
        server.Save(1, Hero, [7, 6, 1], true, scene: 93);
        var next = Open("account");
        uint? spawn = null;
        next.Spawn = (_, scene) => { spawn = scene; return null; };
        Assert.Equal(new byte[] { 7, 6, 1 }, next.Join(2, Other, "Second", null, [33, 99, 2]));
        Assert.Equal(93u, spawn);
        var afterCrash = Assert.Single(Open("account").Store.List());
        Assert.Equal(Other, afterCrash.Key);
        Assert.Equal("Second", afterCrash.Header.Name);
        Assert.Equal(new byte[] { 7, 6, 1 }, afterCrash.Upload);
    }

    [Theory]
    [InlineData("character")]
    [InlineData("account")]
    public void ServerOwnedStorage_ignores_even_a_paired_personal_offer_with_pending_items(string mode)
    {
        Open(mode);
        var storage = InstanceHarness.Store.Storage;
        var local = PlayerStorageDocument.Empty(ServerCharacters.DataKey(Hero).Id);
        local.Capture("server", 1, PlayerStorageDocumentTests.Storages(2), new());
        InstanceHarness.Store.GetBundleRaw(PlayerStorageStore.Scope(Hero), PlayerStorageStore.Mod)
            .Keys[PlayerStorageStore.Key] = new WorldStore.Slot { Json = local.Write(32) };
        var personal = PlayerStorageDocument.Empty(Hero.Id);
        personal.Capture("matching", 2, new(), PlayerStorageDocumentTests.Storages(7));
        var result = storage.Join(Hero, new EntityId(1), "matching", personal.Write(8), true, local: true)!;
        Assert.Equal("server", result.Source);
        Assert.False(result.Paired);
        Assert.Equal(2, result.Pair["storages"]!["mod:bag"]!["records"]![0]!["s"]!.GetValue<int>());
        Assert.Null(storage.Carried(Hero));

        // Even a local decode failure in the server-owned namespace has no travelling marker.
        local.Data["current"]!["storages"]!["mod:bag"]!["records"]![0]!["b64"] = "truncated";
        InstanceHarness.Store.GetBundleRaw(PlayerStorageStore.Scope(Hero), PlayerStorageStore.Mod)
            .Keys[PlayerStorageStore.Key] = new WorldStore.Slot { Json = local.Write(32) };
        var rejected = storage.Read(Hero)!;
        Assert.Single(rejected.Data["quarantine"]!.AsArray());
        Assert.Null(rejected.Data["current"]!["emptyFallback"]);
    }

    [Fact]
    public void InventoryResetDropsServerStorageAndCannotReadTheOriginalPersonalBag()
    {
        var server = Open("account");
        var storage = InstanceHarness.Store.Storage;
        var scope = PlayerStorageStore.Scope(Hero);
        var document = PlayerStorageDocument.Empty(ServerCharacters.DataKey(Hero).Id);
        var data = InstanceHarness.Store.GetBundleRaw(scope, PlayerStorageStore.Mod);
        data.Keys[PlayerStorageStore.Key] = new WorldStore.Slot { Json = document.Write(8) };
        Assert.Equal(scope, PlayerStorageStore.Scope(Other));
        Assert.False(storage.Read(Other)!.ReadOnly);
        server.Join(1, Other, "Second", null, [5, 4, 3]);
        Assert.Null(storage.Read(Hero));
    }

    [Fact]
    public void ExplicitKeepAllowsOneFilteredOfferAndRefusesDisabledImports()
    {
        var profile = CharacterProfiles.Parse("""
            {"name":"special","displayName":"Special","revision":2,
              "parts":{"modData":{"set":{"game":"keep","prizes":{"score":23}}}}}
            """);
        using var handler = Events.On<ServerCharacterCreatingEvent>(e => e.Profile = profile);
        var server = Open();
        server.Join(1, Hero, "Hero", null, [1, 2, 3]);
        Assert.Equal("special", server.Store.Read(Hero)!.Header.Profile);
        Assert.Null(server.TakeImportRule(1, Other));
        var rule = server.TakeImportRule(1, Hero);
        Assert.NotNull(rule);
        Assert.True(ServerModData.Keeps(rule, "game"));
        Assert.False(ServerModData.Keeps(rule, "prizes"));
        Assert.Null(server.TakeImportRule(1, Hero));
        var type = typeof(CharacterSync).GetNestedType("Session", Hidden)!;
        var session = Activator.CreateInstance(type, Hidden, null, [Hero, new EntityId(1), "Hero"], null)!;
        type.GetField("ServerOwned", Hidden)!.SetValue(session, true);
        type.GetField("ImportRule", Hidden)!.SetValue(session, rule);
        var offered = new Dictionary<string, Dictionary<string, string>>
        {
            ["game"] = new() { ["points"] = "5", ["mod-values.carried.v1"] = "999" },
            ["prizes"] = new() { ["score"] = "99" },
            ["other"] = new() { ["score"] = "99" },
        };
        var result = (CharResult)typeof(CharacterSync).GetMethod("Decide", Hidden)!.Invoke(null, [session, 1L, offered])!;
        Assert.True(result.Accepted);
        var carried = CharacterStore.Snapshot(Hero);
        Assert.Equal("5", carried["game"]["points"]);
        Assert.False(carried["game"].ContainsKey("mod-values.carried.v1"));
        var sessions = (System.Collections.IDictionary)typeof(CharacterSync).GetField("Sessions", Hidden)!.GetValue(null)!;
        sessions.Add(1u, session);
        try
        {
            Assert.Null(CharacterSync.ValueImport(Other, consume: true));
            Assert.Equal(rule, CharacterSync.ValueImport(Hero, consume: false));
            Assert.Equal(rule, CharacterSync.ValueImport(Hero, consume: true));
            Assert.Null(CharacterSync.ValueImport(Hero, consume: true));
            Assert.Null(CharacterSync.ValueImport(Hero, consume: false));
        }
        finally { sessions.Remove(1u); }
        Assert.Equal("23", carried["prizes"]["score"]);
        Assert.False(carried.ContainsKey("other"));
        Assert.Null(type.GetField("Sent", Hidden)!.GetValue(session));
        Assert.False((bool)type.GetField("Speaks", Hidden)!.GetValue(session)!);
        var resumed = Open();
        resumed.Join(2, Hero, "Hero", null, [9, 8, 7]);
        Assert.Null(resumed.TakeImportRule(2, Hero));
        Directory.CreateDirectory(KilnPaths.Config);
        File.WriteAllText(Path.Combine(KilnPaths.Config, "characters.json"), """{"importProgress":false}""");
        Assert.Contains("ModData=Unsupported", Assert.Throws<InvalidDataException>(() =>
            Open().Join(3, Other, "Other", null, [3, 2, 1])).Message);
        Assert.Null(server.Store.Read(Other));
    }

    [Fact]
    public void PendingPartialResetKeepsAccountSpawnAndOfflinePlayersLoseTheirSession()
    {
        var server = Open("account");
        server.Join(1, Hero, "First", null, [3, 2, 1]);
        server.Save(1, Hero, [7, 6, 1], true, scene: 93);
        server.Schedule(Hero, null, [CharacterPart.Inventory]);
        var next = Open("account");
        uint? spawn = null;
        next.Spawn = (_, scene) => { spawn = scene; return null; };
        Assert.Equal(new byte[] { 7, 0, 1 }, next.Join(2, Other, "Second", null, [33, 99, 2]));
        Assert.Equal(93u, spawn);
        Assert.Equal(Other, next.SessionKey(2, Other.Account));
        next.Connected = _ => false;
        Assert.Null(next.SessionKey(2, Other.Account));
    }

    [Fact]
    public void EveryJoinWithPendingResetStillSelectsTheCurrentProfile()
    {
        var server = Open();
        using (Events.On<ServerCharacterCreatingEvent>(e => e.Profile = e.Profile with { Name = "original" }))
            server.Join(1, Hero, "First", null, [3, 2, 1]);
        server.Schedule(Hero, null, [CharacterPart.Inventory]);
        var arena = Open(mode: "everyJoin");
        arena.Join(2, Hero, "Second", null, [4, 3, 2]);
        Assert.Equal("fresh", arena.Store.Read(Hero)!.Header.Profile);
    }

    [Fact]
    public void ResetAndCaptureUseAuthoritativeCarriedValuesAndPreserveWorldValues()
    {
        const string authority = "mod-values.carried-authority.v1";
        const string projection = "mod-values.carried.v1";
        const string world = "mod-values.world.v1";
        var server = Open();
        server.Join(1, Hero, "First", null, [3, 2, 1]);
        CharacterStore.WriteOwned(CharacterData.WorldPrefix, Hero, "vault", authority, """{"value":7}""");
        CharacterStore.WriteOwned(CharacterData.CarriedPrefix, Hero, "vault", projection, """{"value":99}""");
        CharacterStore.WriteOwned(CharacterData.CarriedPrefix, Hero, "stray", projection, """{"value":8}""");
        CharacterStore.WriteOwned(CharacterData.WorldPrefix, Hero, "vault", world, """{"value":4}""");
        CharacterStore.WriteOwned(CharacterData.WorldPrefix, Other, "vault", authority, """{"value":1}""");
        var captured = ServerModData.Capture(Hero);
        ServerModData.Apply(Hero, new(PartMode.Reset));
        Assert.Null(CharacterStore.ReadOwned(CharacterData.WorldPrefix, Hero, "vault", authority));
        Assert.Null(CharacterStore.ReadOwned(CharacterData.CarriedPrefix, Hero, "vault", projection));
        Assert.Equal("""{"value":4}""", CharacterStore.ReadOwned(CharacterData.WorldPrefix, Hero, "vault", world));
        Assert.Equal("""{"value":1}""", CharacterStore.ReadOwned(CharacterData.WorldPrefix, Other, "vault", authority));
        ServerModData.Apply(Hero, captured);
        Assert.Equal("""{"value":7}""", CharacterStore.ReadOwned(CharacterData.WorldPrefix, Hero, "vault", authority));
        Assert.Equal("""{"value":7}""", CharacterStore.ReadOwned(CharacterData.CarriedPrefix, Hero, "vault", projection));
        Assert.Null(CharacterStore.ReadOwned(CharacterData.WorldPrefix, Hero, "stray", authority));
        Assert.Null(CharacterStore.ReadOwned(CharacterData.CarriedPrefix, Hero, "stray", projection));
    }

    [Fact]
    public void MalformedPendingResetCannotSilentlyClearARequest()
    {
        var server = Open();
        server.Join(1, Hero, "First", null, [3, 2, 1]);
        server.Schedule(Hero, null, [CharacterPart.Inventory]);
        var path = server.Store.FileName(Hero);
        var bytes = File.ReadAllBytes(path);
        int split = Array.IndexOf(bytes, (byte)'\n');
        var header = System.Text.Json.Nodes.JsonNode.Parse(bytes.AsSpan(0, split))!;
        header["pending"]!["parts"] = new System.Text.Json.Nodes.JsonArray(777);
        File.WriteAllBytes(path, [.. JsonSerializer.SerializeToUtf8Bytes(header), .. bytes[split..]]);
        Assert.Throws<InvalidDataException>(() => server.Store.Read(Hero));
    }

    [Fact]
    public void OrdinaryCharacterHellosStayCompatibleAndExplicitKeepRoundTrips()
    {
        var hello = new CharHello(Hero.Id, null, true, 100, 0);
        Assert.DoesNotContain("ImportMods", JsonSerializer.Serialize(hello));
        var keep = hello with { ImportMods = ["fish"] };
        Assert.Equal(["fish"], JsonSerializer.Deserialize<CharHello>(JsonSerializer.Serialize(keep))!.ImportMods);
        var names = Enumerable.Range(0, 150).ToDictionary(i => new string('a', 120) + i, _ => "keep");
        Assert.Throws<InvalidDataException>(() => ServerModData.Validate(new(PartMode.Set, JsonSerializer.SerializeToElement(names))));
    }

    [Fact]
    public void SwitchingLocalCharactersRetiresThePreviousAccountStorageVisit()
    {
        Open("account");
        var storage = InstanceHarness.Store.Storage;
        storage.Join(Hero, new EntityId(1), "first", null, false);
        Assert.NotNull(storage.Listing(new EntityId(1)));
        storage.Join(Other, new EntityId(2), "next", null, false);
        Assert.Null(storage.Listing(new EntityId(1)));
        Assert.NotNull(storage.Listing(new EntityId(2)));
    }

    [Fact]
    public void AccountOverridePrecedesRoleLookupBeforeTheFirstRosterScan()
    {
        CharacterProfiles.Save(CharacterProfiles.Fresh() with { Name = "guest" });
        var options = new ServerCharacterOptions();
        options.Profile.Roles["Builders"] = "fresh";
        options.Profile.Players[Hero.Account.ToString(System.Globalization.CultureInfo.InvariantCulture)] = "guest";
        var server = new ServerCharacterManager(_world.Root, options) { Connected = _ => true, Spawn = (_, _) => null };
        server.Join(1, Hero, "First", null, [3, 2, 1]);
        Assert.Equal("guest", server.Store.Read(Hero)!.Header.Profile);
        Assert.Throws<InvalidOperationException>(() =>
            server.Join(2, new CharacterKey(Hero.Account + 1, Other.Id), "Second", null, [3, 2, 1]));
    }

    [Fact]
    public void EarlySpawnChoosesFreshOnlyOnceAndWaitsForTheRealUploadToCommit()
    {
        var server = Open();
        var created = 0;
        var selecting = 0;
        using var choosing = Events.On<ServerCharacterCreatingEvent>(e =>
        {
            selecting++;
            e.Profile = e.Profile with { Name = "picked" };
        });
        using var after = Events.On<ServerCharacterCreatedEvent>(_ => created++);
        CharacterStore.Replace(Hero, new Dictionary<string, Dictionary<string, string>> { ["old"] = new() { ["points"] = "8" } });
        uint? applied = null;
        server.Spawn = (_, scene) => { applied = scene; return null; };
        Assert.Equal(0u, server.PlanSpawn(1, Hero, "Hero", null));
        Assert.Equal(0u, server.PlanSpawn(1, Hero, "Hero", null));
        Assert.Throws<InvalidDataException>(() => server.Join(1, Hero, "Hero", null, []));
        Assert.Null(server.Store.Read(Hero));
        Assert.Null(server.SessionKey(1, Hero.Account));
        Assert.Null(applied);
        Assert.Equal("8", CharacterStore.Snapshot(Hero)["old"]["points"]);
        Assert.Equal((1, 0, 0, 0), (selecting, created, _codec.Calls, _codec.Commits));
        Assert.Equal(new byte[] { 1, 0, 4 }, server.Join(1, Hero, "Hero", null, [13, 8, 4]));
        Assert.Equal(0u, applied);
        Assert.Equal("picked", server.Store.Read(Hero)!.Header.Profile);
        Assert.Empty(CharacterStore.Snapshot(Hero));
        Assert.Equal((1, 1, 1, 1), (selecting, created, _codec.Calls, _codec.Commits));
    }

    [Fact]
    public void EarlySpawnRejectsAnIdentityOrSceneChangeWithoutWriting()
    {
        var server = Open();
        var profile = CharacterProfiles.Parse("""
            {"name":"camp","displayName":"Camp","revision":1,"parts":{"spawn":{"set":{"kind":"base","x":1,"y":2,"z":3}}}}
            """);
        using var choose = Events.On<ServerCharacterCreatingEvent>(e => e.Profile = profile);
        Assert.Equal(37u, server.PlanSpawn(1, Hero, "Hero", null));
        Assert.Throws<InvalidOperationException>(() => server.PlanSpawn(1, Other, "Other", null));
        Assert.Throws<InvalidOperationException>(() => server.Join(1, Other, "Other", null, [13, 8, 4]));
        Assert.Null(server.Store.Read(Other));
        Assert.Equal(37u, server.PlanSpawn(2, Hero, "Hero", null));
        _codec.Scene = 38;
        Assert.Throws<InvalidOperationException>(() => server.Join(2, Hero, "Hero", null, [13, 8, 4]));
        Assert.Null(server.Store.Read(Hero));
        Assert.Equal(0, _codec.Commits);
    }

    [Fact]
    public void EarlySpawnResumesAccountAndPreservesSceneThroughAnUnrelatedReset()
    {
        var first = Open("account");
        first.Join(1, Hero, "First", null, [3, 2, 1]);
        first.Save(1, Hero, [7, 6, 1], true, scene: 93);
        int selecting = 0;
        using var choose = Events.On<ServerCharacterCreatingEvent>(_ => selecting++);
        var server = Open("account");
        Assert.Equal(93u, server.PlanSpawn(2, Other, "Other", null));
        Assert.Equal(Hero, server.Store.Read(Other)!.Key);
        Assert.False(server.Delete(Hero));
        Assert.Throws<InvalidOperationException>(() => server.PlanSpawn(3, Hero, "First", null));
        server.Schedule(Hero, null, [CharacterPart.Inventory]);
        Assert.Throws<InvalidOperationException>(() => server.Join(2, Other, "Other", null, [1, 8, 3]));
        Assert.NotNull(server.Store.Read(Hero)!.Header.Pending);
        Assert.Equal(93u, server.PlanSpawn(4, Other, "Other", null));
        Assert.Equal(new byte[] { 7, 0, 1 }, server.Join(4, Other, "Other", null, [1, 8, 3]));
        Assert.Equal(93u, server.Store.Read(Other)!.Header.RespawnScene);
        Assert.Equal(0, selecting);
    }

    [Fact]
    public void EarlySpawnKeepsWorldChoiceAndDiscardsADisconnectedPlan()
    {
        var server = Open();
        var profile = CharacterProfiles.Parse("""
            {"name":"keep","displayName":"Keep","revision":1,"parts":{"spawn":"keep"}}
            """);
        using (Events.On<ServerCharacterCreatingEvent>(e => e.Profile = profile))
            Assert.Null(server.PlanSpawn(1, Hero, "Hero", null));
        server.Connected = h => h != 1;
        Assert.Equal(0u, server.PlanSpawn(2, Hero, "Hero", null));
        server.Join(2, Hero, "Hero", null, [5, 5, 5]);
        var resumed = Open();
        Assert.Null(resumed.PlanSpawn(3, Hero, "Hero", null));
        Assert.Equal(new byte[] { 1, 0, 5 }, resumed.Join(3, Hero, "Hero", null, [6, 6, 6]));
    }

    [Fact]
    public void ProfileModDataResetRunsBetweenJournalAndLookCommitsSoAppearanceOverlaySurvives()
    {
        var manager = Open();
        CharacterStore.Replace(Hero, new Dictionary<string, Dictionary<string, string>>
        {
            ["old-mod"] = new() { ["score"] = "99" },
            ["kiln-looks"] = new() { ["look"] = "{\"Hair\":1}" },
        });
        var order = new List<string>();
        // The journal commits before modData, as it did before look overlays: it still sees the old carried data.
        _codec.OnCommit = key =>
        {
            order.Add("journal");
            Assert.True(CharacterStore.Snapshot(key).ContainsKey("old-mod"));
        };
        // Kiln's look overlay commits after modData's reset, so the reset can't wipe the look the profile names.
        _codec.OnLookCommit = key =>
        {
            order.Add("look");
            Assert.False(CharacterStore.Snapshot(key).ContainsKey("old-mod"));
            CharacterStore.Merge(key, new Dictionary<string, Dictionary<string, string>>
            {
                ["kiln-looks"] = new() { ["look"] = "{\"Parts\":{\"Chest\":1234}}" },
            });
        };
        try
        {
            manager.Join(1, Hero, "Hero", null, [10, 5, 2]);
            var snap = CharacterStore.Snapshot(Hero);
            Assert.False(snap.ContainsKey("old-mod"));
            Assert.Equal("{\"Parts\":{\"Chest\":1234}}", snap["kiln-looks"]["look"]);
            Assert.Equal(["journal", "look"], order);
        }
        finally
        {
            _codec.OnCommit = null;
            _codec.OnLookCommit = null;
        }
    }

    [Fact]
    public void RawAppearanceDataClearsTheLookLayerBeforeModDataSoACapturedProfileKeepsItsLooks()
    {
        // A captured profile: the character's raw appearance bytes and its carried data, Kiln's look layer among it (a
        // mod hairstyle, a custom chest, a size). Raw data takes the layer's looks out (LookClear, as ProfileLooks does),
        // but before modData, which brings back the layer the captured bytes go with; the shape's commit comes after it.
        const string captured = """{"Hair":3735928559,"Parts":{"Chest":1234},"Shape":{"Height":1.2}}""";
        var profile = CharacterProfiles.Parse("""
            {"name":"captured","displayName":"Captured","revision":1,
              "parts":{"modData":{"set":{"kiln-looks":{"look":CAPTURED},"other-mod":{"score":7}}}}}
            """.Replace("CAPTURED", captured, StringComparison.Ordinal));
        using var handler = Events.On<ServerCharacterCreatingEvent>(e => e.Profile = profile);
        var manager = Open();
        CharacterStore.Replace(Hero, new Dictionary<string, Dictionary<string, string>>
        {
            ["kiln-looks"] = new() { ["look"] = """{"Hair":1}""" },
        });
        var order = new List<string>();
        _codec.OnCommit = _ => order.Add("journal");
        _codec.OnLookClear = key =>
        {
            order.Add("clear");
            Assert.False(CharacterStore.Snapshot(key).ContainsKey("other-mod"));   // before modData
            CharacterStore.Merge(key, new Dictionary<string, Dictionary<string, string>>
            {
                ["kiln-looks"] = new() { ["look"] = """{"Shape":{"Height":1.5}}""" },
            });
        };
        _codec.OnLookCommit = key =>
        {
            order.Add("look");
            Assert.Equal(captured, CharacterStore.Snapshot(key)["kiln-looks"]["look"]);   // modData's layer, not the clear's
        };
        try
        {
            manager.Join(1, Hero, "Hero", null, [10, 5, 2]);
            var snap = CharacterStore.Snapshot(Hero);
            Assert.Equal(captured, snap["kiln-looks"]["look"]);
            Assert.Equal("7", snap["other-mod"]["score"]);
            Assert.Equal(["journal", "clear", "look"], order);
        }
        finally
        {
            _codec.OnCommit = null;
            _codec.OnLookClear = null;
            _codec.OnLookCommit = null;
        }
    }

    [Fact]
    public void AFailedJournalCommitLeavesCarriedModDataAndTheLookUntouched()
    {
        var manager = Open();
        var carried = new Dictionary<string, Dictionary<string, string>>
        {
            ["old-mod"] = new() { ["score"] = "99" },
            ["kiln-looks"] = new() { ["look"] = "{\"Hair\":1}" },
        };
        CharacterStore.Replace(Hero, carried);
        var looks = 0;
        _codec.OnLookCommit = _ => looks++;
        _codec.OnLookClear = _ => looks++;
        _codec.FailCommit = true;
        try
        {
            Assert.Throws<InvalidOperationException>(() => manager.Join(1, Hero, "Hero", null, [10, 5, 2]));
            var snap = CharacterStore.Snapshot(Hero);
            Assert.Equal("99", snap["old-mod"]["score"]);
            Assert.Equal("{\"Hair\":1}", snap["kiln-looks"]["look"]);
            Assert.Equal(0, looks);
            Assert.Null(manager.Store.Read(Hero));
        }
        finally
        {
            _codec.FailCommit = false;
            _codec.OnLookCommit = null;
            _codec.OnLookClear = null;
        }
    }

    [Fact]
    public void ClientHelloClearsWhenServerPeerCloses()
    {
        try
        {
            var peer = (NetPeer)Activator.CreateInstance(typeof(NetPeer), Hidden, null, [uint.MaxValue], null)!;
            typeof(NetPeer).GetProperty(nameof(NetPeer.State))!.SetValue(peer, NetPeerState.Ready);
            var ctx = (NetContext)Activator.CreateInstance(typeof(NetContext), Hidden, null, [null, peer, NetDirection.ToClient], null)!;
            var onHello = typeof(CharacterSync).GetMethod("OnHello", Hidden)!;
            var worldId = "11111111-2222-3333-4444-555555555555";
            onHello.Invoke(null, [new CharHello(Hero.Id, worldId, false, 1024, 0), ctx]);
            Assert.Equal(Hero.Id, CharacterSync.ClientCharacter);
            Assert.Equal(worldId, CharacterSync.ClientWorld);
            typeof(NetPeer).GetProperty(nameof(NetPeer.State))!.SetValue(peer, NetPeerState.Closed);
            Assert.Equal(Guid.Empty, CharacterSync.ClientCharacter);
            Assert.Null(CharacterSync.ClientWorld);
        }
        finally
        {
            CharacterSync.ResetClientHelloForTests();
        }
    }
}
