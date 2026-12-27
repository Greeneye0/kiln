// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using Kiln;

namespace SwGrapple;

public sealed class SwGrappleMod : Mod
{
    private GrappleAnchor? _anchor;

    public override void OnLoad()
    {
        Commands.Register("sw-grapple", OnCommand, usage: "<on|off>", description: "Switch GrappleAnchors on/off");
    }

    public override void OnUnload()
    {
        _anchor?.Dispose();
        _anchor = null;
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
                var pos = !p.IsNone && World.Position(p) is { } wp ? wp : new WorldPosition(0, 100, 0);
                _anchor?.Dispose();
                _anchor = GrappleAnchors.Add(new WorldPosition(pos.X, pos.Y + 6.0, pos.Z + 4.0), _ => { });
                var data = new JsonObject
                {
                    ["cap"] = Capabilities.Is("kiln.gameplay.grapple"),
                    ["own_count"] = GrappleAnchors.Own().Count,
                };
                Log.Info($"sw-grapple: SWITCHED_ON {data.ToJsonString()}");
                Log.Info("sw-grapple: DONE");
            }
            else if (verb == "off")
            {
                _anchor?.Dispose();
                _anchor = null;
                var data = new JsonObject { ["own_count"] = GrappleAnchors.Own().Count };
                Log.Info($"sw-grapple: OFF {data.ToJsonString()}");
                Log.Info("sw-grapple: DONE");
            }
            else Log.Info($"sw-grapple: FAILED unknown verb '{verb}'");
        }
        catch (Exception ex) { Log.Info($"sw-grapple: FAILED {ex.GetType().Name}: {ex.Message}"); }
    }
}
