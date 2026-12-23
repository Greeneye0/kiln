// SPDX-License-Identifier: MIT
// Settings the server reads for each player ([Personal(ServerReads = true)], docs/kiln/config.md): which entries are
// marked, what the server answers (the player's own, the declared default, a locked value) and the change event.
using System.Text.Json;
using Xunit;

namespace Kiln.Api.Tests;

public enum RideCamera
{
    Full,
    Calm,
    Off,
}

public sealed class RiderConfig
{
    [Personal("how much the riding camera moves", ServerReads = true)]
    public RideCamera FlightCamera { get; set; } = RideCamera.Full;

    [Range(0, 10)]
    [Personal(ServerReads = true)]
    public int Shake { get; set; } = 4;

    [Personal(ServerReads = true)]
    public List<string> Muted { get; set; } = ["none"];

    [Personal("only here")]
    public bool HudHint { get; set; } = true;

    public string Secret { get; set; } = "keep";

    public RiderSounds Sounds { get; set; } = new();

    [Synced, Personal(ServerReads = true)]
    public int Stamina { get; set; } = 100;
}

[Personal("ears", ServerReads = true)]
public sealed class RiderSounds
{
    public double Volume { get; set; } = 1.0;

    [Personal("not the server's business")]
    public bool Subtitles { get; set; }
}

public sealed class PlayerSettingsTests : KilnTest
{
    private static readonly EntityId Alice = new(4001), Bob = new(4002);

    private ModConfig<RiderConfig> Register() => As(NewMod("horse"), () => Config.Register<RiderConfig>(ConfigKind.Common));

    private static void Sends(EntityId player, string config, string json)
    {
        using var doc = JsonDocument.Parse(json);
        PlayerSettings.Receive(player, new Dictionary<string, JsonElement> { [config] = doc.RootElement });
    }

    public override void Dispose()
    {
        PlayerSettings.Forget(Alice);
        PlayerSettings.Forget(Bob);
        base.Dispose();
    }

    [Fact]
    public void Only_marked_entries_are_the_servers_to_read_and_the_innermost_mark_counts()
    {
        var cfg = Register();
        Assert.Equal(["flightCamera", "shake", "muted", "sounds.volume", "stamina"], cfg.ServerReadPaths);
        Assert.Equal(cfg.ServerReadPaths, cfg.Entries.Where(e => e.ServerReads).Select(e => e.Path));
        var snapshot = cfg.SchemaSnapshot()["entries"]!.AsArray();
        Assert.Equal(cfg.ServerReadPaths, snapshot.Where(e => e!["serverReads"]?.GetValue<bool>() == true).Select(e => e!["path"]!.GetValue<string>()));
        Assert.Equal("not the server's business", cfg.Entries.Single(e => e.Path == "sounds.subtitles").Personal);
        Assert.Throws<InvalidOperationException>(() => cfg.PlayerValue(Alice, "secret"));
        Assert.Throws<InvalidOperationException>(() => cfg.PlayerValue(Alice, "hudHint"));
        Assert.Throws<InvalidOperationException>(() => cfg.PlayerValue(Alice, "sounds.subtitles"));
        Assert.Throws<KeyNotFoundException>(() => cfg.PlayerValue(Alice, "nope"));
    }

    [Fact]
    public void A_player_who_sent_nothing_has_the_declared_default_not_the_servers_value()
    {
        var cfg = Register();
        Assert.True(cfg.TrySet("flightCamera", RideCamera.Off, out _));  // the server's own file
        Assert.Equal(RideCamera.Full, cfg.PlayerValue<RideCamera>(Alice, "flightCamera"));
        Assert.Equal(PlayerSettingSource.Default, cfg.PlayerValueSource(Alice, "flightCamera"));
        Assert.Equal(["none"], cfg.PlayerValue<List<string>>(Alice, "muted"));
    }

    [Fact]
    public void A_players_own_values_are_theirs_alone()
    {
        var cfg = Register();
        Sends(Alice, "horse", """{"flightCamera":"Calm","shake":0,"muted":["neigh"],"sounds":{"volume":0.25}}""");
        Assert.Equal(RideCamera.Calm, cfg.PlayerValue<RideCamera>(Alice, "flightCamera"));
        Assert.Equal(0, cfg.PlayerValue<int>(Alice, "shake"));
        Assert.Equal(["neigh"], cfg.PlayerValue<List<string>>(Alice, "muted"));
        Assert.Equal(0.25, cfg.PlayerValue<double>(Alice, "sounds.volume"));
        Assert.Equal(PlayerSettingSource.Player, cfg.PlayerValueSource(Alice, "shake"));
        Assert.Equal(RideCamera.Full, cfg.PlayerValue<RideCamera>(Bob, "flightCamera"));
        Assert.Equal(RideCamera.Full, cfg.Value.FlightCamera);  // the server's running values are untouched
        Assert.Throws<InvalidCastException>(() => cfg.PlayerValue<bool>(Alice, "shake"));

        // what a later message leaves out is back to the default; a value this server's entry refuses is the default too
        Sends(Alice, "horse", """{"shake":99,"flightCamera":"Sideways"}""");
        Assert.Equal(4, cfg.PlayerValue<int>(Alice, "shake"));
        Assert.Equal(RideCamera.Full, cfg.PlayerValue<RideCamera>(Alice, "flightCamera"));
        Assert.Equal(1.0, cfg.PlayerValue<double>(Alice, "sounds.volume"));

        Sends(Alice, "horse", """{"shake":7}""");
        PlayerSettings.Forget(Alice);
        Assert.Equal(4, cfg.PlayerValue<int>(Alice, "shake"));
    }

    [Fact]
    public void A_locked_value_wins()
    {
        var cfg = Register();
        Sends(Alice, "horse", """{"shake":9,"stamina":1}""");
        Assert.Equal((100, PlayerSettingSource.Locked), (cfg.PlayerValue<int>(Alice, "stamina"), cfg.PlayerValueSource(Alice, "stamina")));  // [Synced]
        Assert.Equal(9, cfg.PlayerValue<int>(Alice, "shake"));
        Assert.True(ConfigLocks.File!.TrySet("lock", new List<string> { "horse:shake" }, out var error), error);
        Assert.Equal((4, PlayerSettingSource.Locked), (cfg.PlayerValue<int>(Alice, "shake"), cfg.PlayerValueSource(Alice, "shake")));
        Assert.True(cfg.TrySet("shake", 2, out _));
        Assert.Equal(2, cfg.PlayerValue<int>(Alice, "shake"));
    }

    [Fact]
    public void The_server_hears_about_a_change_and_only_a_change()
    {
        var cfg = Register();
        var seen = new List<(EntityId, string, object?, PlayerSettingSource)>();
        using var sub = Events.On<PlayerSettingChangedEvent>(e => seen.Add((e.Player, e.Path, e.Value, e.Source)));
        Sends(Alice, "horse", """{"flightCamera":"Full","shake":4}""");  // the defaults: nothing new
        Assert.Empty(seen);
        Sends(Alice, "horse", """{"flightCamera":"Calm","shake":4}""");
        Assert.Equal([(Alice, "flightCamera", (object?)RideCamera.Calm, PlayerSettingSource.Player)], seen);
        seen.Clear();
        Sends(Alice, "horse", """{"flightCamera":"Calm","shake":4}""");
        PlayerSettings.Refresh(EntityId.None);
        Assert.Empty(seen);

        // an admin's lock changes what the player has without a message from them
        Assert.True(ConfigLocks.File!.TrySet("lock", new List<string> { "horse:flightCamera" }, out var error), error);
        PlayerSettings.Refresh(EntityId.None);
        Assert.Equal([(Alice, "flightCamera", (object?)RideCamera.Full, PlayerSettingSource.Locked)], seen);
        seen.Clear();
        Assert.True(ConfigLocks.File!.TrySet("lock", new List<string>(), out error), error);
        PlayerSettings.Refresh(EntityId.None);
        Assert.Equal([(Alice, "flightCamera", (object?)RideCamera.Calm, PlayerSettingSource.Player)], seen);
    }

    [Fact]
    public void Reading_is_for_the_tick_thread()
    {
        var cfg = Register();
        Backend.TickThread = false;
        Assert.Throws<InvalidOperationException>(() => cfg.PlayerValue(Alice, "shake"));
        Backend.TickThread = true;
    }
}
