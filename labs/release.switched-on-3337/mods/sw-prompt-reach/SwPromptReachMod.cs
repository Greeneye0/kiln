// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using Kiln;

namespace SwPromptReach;

public sealed class SwPromptReachMod : Mod
{
    private EntityId _prop;

    public override void OnLoad()
    {
        Commands.Register("sw-prompt-reach", OnCommand, usage: "<on|off>", description: "Switch OfferOptions.Reach on/off");
    }

    public override void OnUnload() => Cleanup();

    private void Cleanup()
    {
        if (!_prop.IsNone && World.Exists(_prop))
        {
            try { Offers.Remove(_prop); } catch { }
            try { Spawn.Destroy(_prop); } catch { }
        }
        _prop = default;
    }

    private void OnCommand(CommandContext ctx)
    {
        var verb = ctx.Args.Count > 0 ? ctx.Args[0].ToLowerInvariant() : "";
        if (verb == "on") _ = TurnOn(ctx);
        else if (verb == "off")
        {
            Cleanup();
            Log.Info($"sw-prompt-reach: OFF {new JsonObject { ["ok"] = true }.ToJsonString()}");
            Log.Info("sw-prompt-reach: DONE");
        }
        else Log.Info($"sw-prompt-reach: FAILED unknown verb '{verb}'");
    }

    private async Task TurnOn(CommandContext ctx)
    {
        try
        {
            Cleanup();
            var player = ctx.Source.IsPlayer && !ctx.Source.Player.IsNone ? ctx.Source.Player
                : Players.All.FirstOrDefault(x => x.InGame)?.Entity ?? EntityId.None;
            var pos = !player.IsNone && World.Position(player) is { } wp ? wp : new WorldPosition(0, 100, 0);
            _prop = await Spawn.Entity("Enemy_Vukah_Melee", new WorldPosition(pos.X, pos.Y, pos.Z + 2.5), 0f,
                new SpawnOptions { Tag = "sw-prompt-reach", Flags = SpawnFlags.Transient | SpawnFlags.NoTrack });
            for (var i = 0; i < 6; i++) await Context.Scheduler.NextTick();
            Offers.Add(_prop, "Switched-On Prompt", 0, _ => { }, new OfferOptions { Reach = 3.0f, From = OfferOrigin.Skin, RangeMeters = 8 });
            var got = Offers.Get(_prop);
            _ = Offers.PickOf(player);
            var data = new JsonObject
            {
                ["cap"] = Capabilities.Is("gameplay.offer_reach"),
                ["get_reach"] = got?.Reach,
            };
            Log.Info($"sw-prompt-reach: SWITCHED_ON {data.ToJsonString()}");
            Log.Info("sw-prompt-reach: DONE");
        }
        catch (Exception ex) { Log.Info($"sw-prompt-reach: FAILED {ex.GetType().Name}: {ex.Message}"); }
    }
}
