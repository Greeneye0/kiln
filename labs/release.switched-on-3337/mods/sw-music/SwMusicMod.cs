// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using Kiln;

namespace SwMusic;

public sealed class SwMusicMod : Mod
{
    private IDisposable? _hold;

    public override void OnLoad()
    {
        Commands.Register("sw-music", OnCommand, usage: "<on|off>", description: "Switch Audio.HoldGameMusicFor on/off");
    }

    public override void OnUnload()
    {
        _hold?.Dispose();
        _hold = null;
    }

    private void OnCommand(CommandContext ctx)
    {
        var verb = ctx.Args.Count > 0 ? ctx.Args[0].ToLowerInvariant() : "";
        try
        {
            if (verb == "on")
            {
                var p = ctx.Source.IsPlayer && !ctx.Source.Player.IsNone ? ctx.Source.Player
                    : Players.All.FirstOrDefault(x => x.InGame)?.Entity ?? EntityId.None;
                _hold?.Dispose();
                _hold = Audio.HoldGameMusicFor(p, 0.25f, TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(200),
                    TimeSpan.FromSeconds(60), "switched-on-3337");
                Log.Info($"sw-music: SWITCHED_ON {new JsonObject { ["held"] = true }.ToJsonString()}");
                Log.Info("sw-music: DONE");
            }
            else if (verb == "off")
            {
                _hold?.Dispose();
                _hold = null;
                Log.Info($"sw-music: OFF {new JsonObject { ["ok"] = true }.ToJsonString()}");
                Log.Info("sw-music: DONE");
            }
            else Log.Info($"sw-music: FAILED unknown verb '{verb}'");
        }
        catch (Exception ex) { Log.Info($"sw-music: FAILED {ex.GetType().Name}: {ex.Message}"); }
    }
}
