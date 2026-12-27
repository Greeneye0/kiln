// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Text.Json.Nodes;
using Kiln;

namespace SwAirCurrents;

public sealed class SwAirCurrentsMod : Mod
{
    private AirCurrent? _current;

    public override void OnLoad()
    {
        Commands.Register("sw-air-currents", OnCommand, usage: "<on|pace|off>",
            description: "Switch AirCurrents on/off and measure simultaneous server step pace");
    }

    public override void OnUnload()
    {
        _current?.Dispose();
        _current = null;
    }

    private void OnCommand(CommandContext ctx)
    {
        var verb = ctx.Args.Count > 0 ? ctx.Args[0].ToLowerInvariant() : "";
        if (verb == "pace") { _ = MeasurePace(); return; }
        try
        {
            if (verb == "on")
            {
                var p = ctx.Source.IsPlayer && !ctx.Source.Player.IsNone ? ctx.Source.Player
                    : Players.All.FirstOrDefault(x => x.InGame)?.Entity ?? EntityId.None;
                var pos = !p.IsNone && World.Position(p) is { } wp ? wp : new WorldPosition(0, 100, 0);
                _current?.Dispose();
                _current = AirCurrents.Create(new AirColumn(pos, pos.Y + 40.0, 8.0, 15.0, 60.0));
                var data = new JsonObject
                {
                    ["cap"] = Capabilities.Is(AirCurrents.Capability),
                    ["clock"] = AirCurrents.Clock,
                    ["id"] = (long)_current.Info.Id,
                    ["own_count"] = AirCurrents.Own.Count,
                };
                Log.Info($"sw-air-currents: SWITCHED_ON {data.ToJsonString()}");
                Log.Info("sw-air-currents: DONE");
            }
            else if (verb == "off")
            {
                _current?.Dispose();
                _current = null;
                var data = new JsonObject { ["own_count"] = AirCurrents.Own.Count };
                Log.Info($"sw-air-currents: OFF {data.ToJsonString()}");
                Log.Info("sw-air-currents: DONE");
            }
            else Log.Info($"sw-air-currents: FAILED unknown verb '{verb}'");
        }
        catch (Exception ex) { Log.Info($"sw-air-currents: FAILED {ex.GetType().Name}: {ex.Message}"); }
    }

    private async Task MeasurePace()
    {
        try
        {
            const int ticks = 120;
            var gaps = new double[ticks];
            await Context.Scheduler.NextTick();
            var total = Stopwatch.StartNew();
            var prev = total.Elapsed.TotalMilliseconds;
            for (var i = 0; i < ticks; i++)
            {
                await Context.Scheduler.NextTick();
                var now = total.Elapsed.TotalMilliseconds;
                gaps[i] = now - prev;
                prev = now;
            }
            var elapsedMs = total.Elapsed.TotalMilliseconds;
            Array.Sort(gaps);
            var meanMs = elapsedMs / ticks;
            var p95Ms = gaps[(int)(ticks * 0.95)];
            var stepsPerS = elapsedMs > 0 ? ticks / (elapsedMs / 1000.0) : 0.0;
            var data = new JsonObject
            {
                ["ticks"] = ticks,
                ["elapsed_ms"] = Math.Round(elapsedMs, 1),
                ["mean_ms"] = Math.Round(meanMs, 2),
                ["p95_ms"] = Math.Round(p95Ms, 2),
                ["steps_per_s"] = Math.Round(stepsPerS, 1),
            };
            Log.Info($"sw-air-currents: STEP_PACE {data.ToJsonString()}");
            Log.Info("sw-air-currents: DONE");
        }
        catch (Exception ex) { Log.Info($"sw-air-currents: FAILED {ex.GetType().Name}: {ex.Message}"); }
    }
}
