// SPDX-License-Identifier: MIT
// Lab probe for rules.air-currents (mod API 0.2.80 / 33.37):
// Exercises AirCurrents.Create, Update, Dispose, AnnouncedTo, All, Own, Clock, Notice, For(player), validation, and
// 33.37 vs 33.36 client isolation.
using System.Text.Json;
using System.Text.Json.Nodes;
using Kiln;

namespace AirCurrentsLab;

public sealed class AirCurrentsLabMod : Mod
{
    private AirCurrent? _current;
    private WorldPosition _foot;

    public override void OnLoad()
    {
        Commands.Register("airprobe", OnCommand,
            usage: "<baseline|create|before-confirm|after-confirm|update|dispose>",
            description: "Probe AirCurrents scheduling and client support");
    }

    public override void OnUnload()
    {
        _current?.Dispose();
        _current = null;
    }

    private void Tell(string kind, JsonObject payload) =>
        Log.Info($"air-currents-lab: {kind} {payload.ToJsonString(new JsonSerializerOptions { WriteIndented = false })}");

    private static EntityId ByName(string name)
    {
        foreach (var p in Players.All)
            if (p.InGame && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                return p.Entity;
        return EntityId.None;
    }

    private static EntityId ResolveCaller(CommandContext ctx)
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
                case "baseline":
                    HandleBaseline(ctx);
                    break;
                case "create":
                    HandleCreate(ctx);
                    break;
                case "before-confirm":
                    HandleBeforeConfirm(ctx);
                    break;
                case "after-confirm":
                    HandleAfterConfirm(ctx);
                    break;
                case "update":
                    HandleUpdate();
                    break;
                case "dispose":
                    HandleDispose(ctx);
                    break;
                default:
                    Log.Info($"air-currents-lab: FAILED unknown verb '{verb}'");
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Info($"air-currents-lab: FAILED {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void HandleBaseline(CommandContext ctx)
    {
        var ada = ctx.Args.Count > 1 ? ByName(ctx.Args[1]) : ResolveCaller(ctx);
        var bea = ctx.Args.Count > 2 ? ByName(ctx.Args[2]) : EntityId.None;
        _foot = World.Position(ada) ?? new WorldPosition(100, 100, 100);

        bool badCeiling = false;
        try { using var _ = AirCurrents.Create(new AirColumn(_foot, _foot.Y, 6, 10, 10)); }
        catch (ArgumentException) { badCeiling = true; }

        bool badRadius = false;
        try { using var _ = AirCurrents.Create(new AirColumn(_foot, _foot.Y + 20, 0, 10, 10)); }
        catch (ArgumentException) { badRadius = true; }

        bool badDuration = false;
        try { using var _ = AirCurrents.Create(new AirColumn(_foot, _foot.Y + 20, 6, 10, 0)); }
        catch (ArgumentException) { badDuration = true; }

        Tell("BASELINE", new JsonObject
        {
            ["clock"] = AirCurrents.Clock,
            ["notice"] = Math.Round(AirCurrents.Notice, 3),
            ["ada_support"] = AirCurrents.For(ada).Support.ToString(),
            ["bea_support"] = AirCurrents.For(bea).Support.ToString(),
            ["all_count"] = AirCurrents.All.Count,
            ["bad_ceiling_threw"] = badCeiling,
            ["bad_radius_threw"] = badRadius,
            ["bad_duration_threw"] = badDuration,
        });
        Log.Info("air-currents-lab: DONE");
    }

    private void HandleCreate(CommandContext ctx)
    {
        var caller = ResolveCaller(ctx);
        _foot = World.Position(caller) ?? _foot;
        var clockBefore = AirCurrents.Clock;
        var col = new AirColumn(_foot, _foot.Y + 40.0, 8.0, 15.0, 20.0)
        {
            SoftEdge = 2.0,
            SoftTop = 3.0,
            RampIn = 0.5,
            RampOut = 0.5,
        };
        _current = AirCurrents.Create(col);
        var info = _current.Info;

        Tell("CREATE", new JsonObject
        {
            ["id"] = (long)info.Id,
            ["owner"] = info.Owner,
            ["active"] = _current.Active,
            ["all_count"] = AirCurrents.All.Count,
            ["own_count"] = AirCurrents.Own.Count,
            ["start_after_clock"] = info.StartClock > clockBefore && info.EndClock > info.StartClock,
        });
        Log.Info("air-currents-lab: DONE");
    }

    private void HandleBeforeConfirm(CommandContext ctx)
    {
        var ada = ctx.Args.Count > 1 ? ByName(ctx.Args[1]) : ResolveCaller(ctx);
        var bea = ctx.Args.Count > 2 ? ByName(ctx.Args[2]) : EntityId.None;

        Tell("BEFORE_CONFIRM", new JsonObject
        {
            ["ada_support"] = AirCurrents.For(ada).Support.ToString(),
            ["bea_support"] = AirCurrents.For(bea).Support.ToString(),
            ["ada_announced"] = AirCurrents.AnnouncedTo(ada).Count,
            ["bea_announced"] = AirCurrents.AnnouncedTo(bea).Count,
        });
        Log.Info("air-currents-lab: DONE");
    }

    private void HandleAfterConfirm(CommandContext ctx)
    {
        var ada = ctx.Args.Count > 1 ? ByName(ctx.Args[1]) : ResolveCaller(ctx);
        var r = AirCurrents.For(ada);
        Tell("AFTER_CONFIRM", new JsonObject
        {
            ["ada_support"] = r.Support.ToString(),
            ["disagreements"] = r.Disagreements,
        });
        Log.Info("air-currents-lab: DONE");
    }

    private void HandleUpdate()
    {
        if (_current is null) { Log.Info("air-currents-lab: FAILED no current"); return; }
        var ok = _current.Update(new AirColumn(_foot, _foot.Y + 50.0, 10.0, 18.0, 15.0));
        Tell("UPDATE", new JsonObject
        {
            ["ok"] = ok,
            ["speed"] = _current.Info.Column.Speed,
            ["radius"] = _current.Info.Column.Radius,
        });
        Log.Info("air-currents-lab: DONE");
    }

    private void HandleDispose(CommandContext ctx)
    {
        if (_current is null) { Log.Info("air-currents-lab: FAILED no current"); return; }
        _current.Dispose();
        var active = _current.Active;
        var withdrawn = _current.Info.Withdrawn;
        var updateAfter = _current.Update(new AirColumn(_foot, _foot.Y + 30.0, 5.0, 12.0, 10.0));
        var ownCount = AirCurrents.Own.Count;
        _current = null;

        // Targeted control: a current meant only for 33.36 Bea must not send to Ada or Bea.
        var bea = ctx.Args.Count > 1 ? ByName(ctx.Args[1]) : EntityId.None;
        if (!bea.IsNone)
        {
            using var beaOnly = AirCurrents.Create(new AirColumn(_foot, _foot.Y + 25.0, 6.0, 12.0, 10.0), [bea]);
        }

        Tell("DISPOSE", new JsonObject
        {
            ["active"] = active,
            ["withdrawn"] = withdrawn,
            ["own_count"] = ownCount,
            ["update_after_dispose"] = updateAfter,
        });
        Log.Info("air-currents-lab: DONE");
    }
}
