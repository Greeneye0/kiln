// SPDX-License-Identifier: MIT
// Lab probe for audio.music-hold (mod API 0.2.80 / 33.37):
// Exercises Audio.HoldGameMusicFor (targeted relay + release + idempotent double-dispose + post-leave dispose),
// argument validation, and clean KilnUnavailableException("audio.mixer") for client-only audio APIs on a dedicated server.
using System.Text.Json;
using System.Text.Json.Nodes;
using Kiln;

namespace MusicHoldLab;

public sealed class MusicHoldLabMod : Mod
{
    private IDisposable? _hold;
    private IDisposable? _leaveHold;

    public override void OnLoad()
    {
        Commands.Register("musicprobe", OnCommand,
            usage: "<hold|release|hold-for-leave|dispose-after-leave>",
            description: "Probe Audio.HoldGameMusicFor relay");
    }

    public override void OnUnload()
    {
        _hold?.Dispose();
        _hold = null;
        _leaveHold?.Dispose();
        _leaveHold = null;
    }

    private void Tell(string kind, JsonObject payload) =>
        Log.Info($"music-hold-lab: {kind} {payload.ToJsonString(new JsonSerializerOptions { WriteIndented = false })}");

    private static EntityId ResolvePlayer(CommandContext ctx)
    {
        if (ctx.Source.IsPlayer && !ctx.Source.Player.IsNone) return ctx.Source.Player;
        foreach (var p in Players.All)
            if (p.InGame && !p.Entity.IsNone) return p.Entity;
        return EntityId.None;
    }

    private void OnCommand(CommandContext ctx)
    {
        var verb = ctx.Args.Count > 0 ? ctx.Args[0].ToLowerInvariant() : "";
        try
        {
            switch (verb)
            {
                case "hold":
                    RunHold(ResolvePlayer(ctx));
                    break;
                case "release":
                    _hold?.Dispose();
                    _hold?.Dispose(); // idempotent: must not emit a second release frame
                    _hold = null;
                    Log.Info("music-hold-lab: DONE");
                    break;
                case "hold-for-leave":
                {
                    var player = ResolvePlayer(ctx);
                    if (player.IsNone) { Log.Info("music-hold-lab: FAILED no player"); return; }
                    _leaveHold = Audio.HoldGameMusicFor(player, volume: 0.1f,
                        fadeOut: TimeSpan.FromMilliseconds(200), fadeIn: TimeSpan.FromMilliseconds(300),
                        timeout: TimeSpan.FromSeconds(15), reason: "leave-test");
                    Log.Info("music-hold-lab: DONE");
                    break;
                }
                case "dispose-after-leave":
                    _leaveHold?.Dispose();
                    _leaveHold = null;
                    Tell("AFTER_LEAVE", new JsonObject { ["disposed_ok"] = true });
                    Log.Info("music-hold-lab: DONE");
                    break;
                default:
                    Log.Info($"music-hold-lab: FAILED unknown verb '{verb}'");
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Info($"music-hold-lab: FAILED {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void RunHold(EntityId player)
    {
        if (player.IsNone) { Log.Info("music-hold-lab: FAILED no player"); return; }

        bool noneThrew = false;
        try { using var _ = Audio.HoldGameMusicFor(EntityId.None); }
        catch (ArgumentException) { noneThrew = true; }

        bool nanThrew = false;
        try { using var _ = Audio.HoldGameMusicFor(player, volume: float.NaN); }
        catch (ArgumentOutOfRangeException) { nanThrew = true; }

        bool zeroTimeoutThrew = false;
        try { using var _ = Audio.HoldGameMusicFor(player, timeout: TimeSpan.Zero); }
        catch (ArgumentOutOfRangeException) { zeroTimeoutThrew = true; }

        bool localHoldUnavail = false;
        try { using var _ = Audio.HoldGameMusic(); }
        catch (KilnUnavailableException e) { localHoldUnavail = e.Capability == "audio.mixer"; }

        bool localReadUnavail = false;
        try { _ = Audio.GameMusic; }
        catch (KilnUnavailableException e) { localReadUnavail = e.Capability == "audio.mixer"; }

        var dummyCue = new SoundId(new Guid("11111111-2222-3333-4444-555555555555"));
        bool localGroupUnavail = false;
        try { using var _ = Audio.PlayGroup([new SoundLayer(dummyCue)]); }
        catch (KilnUnavailableException e) { localGroupUnavail = e.Capability == "audio.mixer"; }

        bool localPreloadUnavail = false;
        try { using var _ = Audio.Preload(dummyCue); }
        catch (KilnUnavailableException e) { localPreloadUnavail = e.Capability == "audio.mixer"; }

        Tell("GUARDS", new JsonObject
        {
            ["audio_relay_on"] = Capabilities.Is("audio.relay"),
            ["none_player_threw"] = noneThrew,
            ["nan_vol_threw"] = nanThrew,
            ["zero_timeout_threw"] = zeroTimeoutThrew,
            ["local_hold_unavail"] = localHoldUnavail,
            ["local_read_unavail"] = localReadUnavail,
            ["local_group_unavail"] = localGroupUnavail,
            ["local_preload_unavail"] = localPreloadUnavail,
        });

        _hold = Audio.HoldGameMusicFor(player, volume: 0.25f,
            fadeOut: TimeSpan.FromMilliseconds(500), fadeIn: TimeSpan.FromMilliseconds(750),
            timeout: TimeSpan.FromSeconds(10), reason: "lab-boss");
        Log.Info("music-hold-lab: DONE");
    }
}
