// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Text.Json.Nodes;
using Kiln;

namespace SwCatch;

public sealed class SwCatchMod : Mod
{
    private EntityId _body;
    private RideSessionId _ride;

    public override void OnLoad()
    {
        Commands.Register("sw-catch", OnCommand, usage: "<on|off>", description: "Switch RideSeat.EaseIn on/off");
    }

    public override void OnUnload() => Cleanup();

    private void Cleanup()
    {
        if (_ride != default) { try { _ = RideSeats.End(_ride); } catch { } _ride = default; }
        if (!_body.IsNone && Spawn.Exists(_body)) { try { Spawn.Destroy(_body); } catch { } _body = default; }
    }

    private void OnCommand(CommandContext ctx)
    {
        var verb = ctx.Args.Count > 0 ? ctx.Args[0].ToLowerInvariant() : "";
        if (verb == "on") _ = TurnOn(ctx);
        else if (verb == "off")
        {
            Cleanup();
            Log.Info($"sw-catch: OFF {new JsonObject { ["ok"] = true }.ToJsonString()}");
            Log.Info("sw-catch: DONE");
        }
        else Log.Info($"sw-catch: FAILED unknown verb '{verb}'");
    }

    private async Task TurnOn(CommandContext ctx)
    {
        try
        {
            Cleanup();
            var player = ctx.Source.IsPlayer && !ctx.Source.Player.IsNone ? ctx.Source.Player
                : Players.All.FirstOrDefault(x => x.InGame)?.Entity ?? EntityId.None;
            if (player.IsNone || World.Position(player) is not { } pos) { Log.Info("sw-catch: FAILED no player"); return; }
            _body = await Spawn.Entity("Enemy_Vukah_Melee", new WorldPosition(pos.X + 2.0, pos.Y, pos.Z), 0f,
                new SpawnOptions { Tag = "sw-catch", Flags = SpawnFlags.Transient | SpawnFlags.NoTrack });
            for (var i = 0; i < 8; i++) await Context.Scheduler.NextTick();
            var cap = Attachments.Capture(EntityRef.Of(_body))
                ?? throw new InvalidOperationException("could not capture seat body");
            var seat = new RideSeat(cap, new AttachmentOffset(new Vector3(0f, 1.5f, 0f), Quaternion.Identity), 6f, true)
            {
                EaseIn = new AttachmentEase(TimeSpan.FromSeconds(0.35)),
            };
            var snap = RideSeats.Board(seat, player);
            _ride = snap.Id;
            for (var i = 0; i < 10; i++) await Context.Scheduler.NextTick();
            var live = RideSeats.Inspect(_ride);
            if (live.Id == default) live = snap;
            var data = new JsonObject
            {
                ["status"] = live.Status.ToString(),
                ["has_ease"] = live.EaseIn is not null,
                ["boarded"] = live.Status is RideStatus.Boarding or RideStatus.Active,
            };
            Log.Info($"sw-catch: SWITCHED_ON {data.ToJsonString()}");
            Log.Info("sw-catch: DONE");
        }
        catch (Exception ex) { Log.Info($"sw-catch: FAILED {ex.GetType().Name}: {ex.Message}"); }
    }
}
