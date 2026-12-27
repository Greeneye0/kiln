// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using Kiln;

namespace SwSecondaryBtn;

public sealed class SwSecondaryBtnMod : Mod
{
    private PlayerInputSession? _session;
    private int _polls;

    public override void OnLoad()
    {
        Commands.Register("sw-secondary-btn", OnCommand, usage: "<on|off>", description: "Switch SecondaryButton reader on/off");
        Context.Tick.Post += OnPost;
    }

    public override void OnUnload()
    {
        Context.Tick.Post -= OnPost;
        _session = null;
    }

    private void OnPost(in TickInfo tick)
    {
        if (_session is not { } s) return;
        _ = PlayerStates.InputOf(s);
        _polls++;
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
                _session = p.IsNone ? null : PlayerStates.InputSessionOf(p);
                _polls = 0;
                var sample = _session is { } s ? PlayerStates.InputOf(s) : default;
                var data = new JsonObject
                {
                    ["has_field"] = PlayerStates.InputFields.HasFlag(PlayerInputFields.SecondaryButton),
                    ["fresh_ok"] = sample.Status == PlayerInputStatus.Fresh && sample.Fields.HasFlag(PlayerInputFields.SecondaryButton),
                    ["status"] = sample.Status.ToString(),
                };
                Log.Info($"sw-secondary-btn: SWITCHED_ON {data.ToJsonString()}");
                Log.Info("sw-secondary-btn: DONE");
            }
            else if (verb == "off")
            {
                var polls = _polls;
                _session = null;
                Log.Info($"sw-secondary-btn: OFF {new JsonObject { ["polls"] = polls }.ToJsonString()}");
                Log.Info("sw-secondary-btn: DONE");
            }
            else Log.Info($"sw-secondary-btn: FAILED unknown verb '{verb}'");
        }
        catch (Exception ex) { Log.Info($"sw-secondary-btn: FAILED {ex.GetType().Name}: {ex.Message}"); }
    }
}
