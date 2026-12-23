// SPDX-License-Identifier: MIT
// The "kiln:personal" message (settings a mod marks for the server, docs/kiln/config.md): what leaves a player's PC is
// only the marked entries of mods the server has, and what a server keeps of a message is bounded and well formed.
using Xunit;

namespace Kiln.Network.Tests;

public sealed class SentConfig
{
    [Personal(ServerReads = true)]
    public string Camera { get; set; } = "Full";

    [Personal("yours")]
    public string Name { get; set; } = "private-name";

    public int Secret { get; set; } = 42;
}

public sealed class UnmarkedConfig
{
    public int A { get; set; } = 1;
}

[Collection(nameof(SteamGuardRelayTests))]  // KilnPaths and the config registry: never at once with the engine tests
public sealed class PlayerSettingsSyncTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kiln-personal-" + Guid.NewGuid().ToString("N"));
    private readonly List<ModContext> _mods = [];

    public PlayerSettingsSyncTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "kiln", "config"));
        KilnPaths.Root = Path.Combine(_root, "kiln");
        KilnPaths.Config = null!;
        Config.Reset();
    }

    public void Dispose()
    {
        foreach (var m in _mods) m.Retire();
        Config.Reset();
        KilnPaths.Root = null!;
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private ModConfig<T> Register<T>(string id) where T : class, new()
    {
        var mod = HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", Path.Combine(_root, id)), 7300 + (ulong)_mods.Count, Path.Combine(_root, id));
        _mods.Add(mod);
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = mod;
        try { return Config.Register<T>(ConfigKind.Common); }
        finally { ModContext.CurrentMod = outer; }
    }

    private static HashSet<string> Server(params string[] mods) => new(mods, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void Only_marked_entries_of_the_servers_mods_leave_the_PC()
    {
        Register<SentConfig>("horse");
        Register<SentConfig>("notonserver");
        Register<UnmarkedConfig>("plain");
        var item = Assert.Single(PlayerSettingsSync.Collect(Config.All, Server("horse", "plain")));
        Assert.Equal("horse", item.Id);
        Assert.Equal("""{"camera":"Full"}""", item.Values);
        Assert.Empty(PlayerSettingsSync.Collect(Config.All, Server("plain")));
    }

    [Fact]
    public void The_log_names_the_entries_and_not_what_the_player_typed()
    {
        var cfg = Register<SentConfig>("horse");
        Assert.True(cfg.TrySet("camera", "my own words", out var error), error);
        var items = PlayerSettingsSync.Collect(Config.All, Server("horse"));
        Assert.Contains("my own words", Assert.Single(items).Values);
        Assert.Equal("horse: camera", PlayerSettingsSync.Names(Config.All, items));
    }

    [Fact]
    public void The_message_round_trips()
    {
        var m = new PlayerSettingsSync.Settings(PlayerSettingsSync.Format,
            [new PlayerSettingsSync.Item("horse", """{"camera":"Calm"}"""), new PlayerSettingsSync.Item("ünï", "{}")]);
        var w = new NetWriter();
        m.Encode(w);
        var r = new NetReader(w.ToArray());
        var back = PlayerSettingsSync.Settings.Decode(ref r);
        Assert.Equal(m.Format, back.Format);
        Assert.Equal(m.Items, back.Items);
    }

    [Fact]
    public void A_server_keeps_objects_within_its_limits()
    {
        var kept = PlayerSettingsSync.Parse([new("a", """{"x":1}"""), new("b", "not json"), new("c", "[1]"), new("d", "{}")]);
        Assert.Equal(["a", "d"], kept.Keys.Order(StringComparer.Ordinal));
        var big = "{\"v\":\"" + new string('x', PlayerSettingsSync.MaxChars) + "\"}";
        Assert.Equal(["a"], PlayerSettingsSync.Parse([new("a", "{}"), new("big", big), new("after", "{}")]).Keys);
        var many = Enumerable.Range(0, PlayerSettingsSync.MaxConfigs + 5).Select(k => new PlayerSettingsSync.Item("c" + k, "{}")).ToList();
        Assert.Equal(PlayerSettingsSync.MaxConfigs, PlayerSettingsSync.Parse(many).Count);
    }
}
