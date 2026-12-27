// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using Kiln;

namespace SwFarRange;

public sealed class SwFarRangeMod : Mod
{
    private const string TargetTemplate = "Enemy_Vukah_Slinger";

    public override void OnLoad()
    {
        Commands.Register("sw-far-range", OnCommand, usage: "<on|off>", description: "Switch farCulling edit on/off");
    }

    public override void OnUnload()
    {
        try { Content.Templates.Get(TargetTemplate)?.Reset("farCulling"); } catch { }
    }

    private void OnCommand(CommandContext ctx)
    {
        var verb = ctx.Args.Count > 0 ? ctx.Args[0].ToLowerInvariant() : "";
        try
        {
            var t = Content.Templates.Get(TargetTemplate)
                ?? throw new InvalidOperationException($"template {TargetTemplate} not found");
            if (verb == "on")
            {
                t.Set("farCulling", true);
                var data = new JsonObject
                {
                    ["cap"] = Capabilities.Is("gamedata.template_flags"),
                    ["far_set"] = t.Get("farCulling").Bool,
                };
                Log.Info($"sw-far-range: SWITCHED_ON {data.ToJsonString()}");
                Log.Info("sw-far-range: DONE");
            }
            else if (verb == "off")
            {
                t.Reset("farCulling");
                var data = new JsonObject { ["far_restored"] = !t.Get("farCulling").Bool };
                Log.Info($"sw-far-range: OFF {data.ToJsonString()}");
                Log.Info("sw-far-range: DONE");
            }
            else Log.Info($"sw-far-range: FAILED unknown verb '{verb}'");
        }
        catch (Exception ex) { Log.Info($"sw-far-range: FAILED {ex.GetType().Name}: {ex.Message}"); }
    }
}
