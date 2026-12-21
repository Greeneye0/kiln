// SPDX-License-Identifier: MIT
// The hosted-world check of NativeTaming.PlaceBait (taming.native_bait; out/v1-bait/SWITCH-ON.md, "Hosted check"). A
// server mod: on a game client it loads with each world the game hosts and unloads when that world closes. The host types
// /bait-host in chat near a wild animal the game can tame. Kiln places that animal's favourite bait in front of it
// (PlaceBait with no spot) and kiln.log says what became of it, one "bait-host:" line per stage:
//   bait-host: loaded; ...    OnLoad, with the row as it is then (a hosted world's mods load before the world runs: waiting)
//   bait-host: row ...        the row taming.native_bait each time it changes (Available once the world runs, its save loaded)
//   bait-host: placed: ...    PlaceBait took it; the bait is pending until the animal chooses it
//   bait-host: refused: ...   PlaceBait threw (its exception, and the row with its reason)
//   bait-host: chosen: ...    the task answered the bait: the animal chose it
//   bait-host: none: ...      the task answered none; Kiln's own line just before it says why (NotSensed, BaitGone, ...)
//   bait-host: eaten: ...     a chosen bait was eaten (NativeBaitEatenEvent), with or without a step
//   bait-host: gone: ...      a chosen bait went without a meal (a pickup, or another animal's)
//   bait-host: progress: ...  Kiln's watch saw any animal's taming change (NativeTamingProgressEvent), in this world
//   bait-host: tamed: ...     Kiln's watch saw the game tame any animal (NativeTamedEvent), in this world
// "/bait-host row" logs the row only. On a dedicated server only an admin may place; in a world a game hosts, anyone in it.
// The mod takes or gives no item, writes nothing and has no hook (it never decides what becomes of a tamed animal).
using Kiln;

namespace BaitHostTest;

public sealed class BaitHostTestMod : Mod
{
    private const double Reach = 40;   // metres from the player to the animal

    private sealed class Watch
    {
        public required EntityId Creature;
        public required Task<EntityId> Task;
        public EntityId Bait;
        public ulong Gone;
    }

    private readonly List<Watch> _watches = new();
    private string _row = "";

    private void Say(string line) => Log.Info("bait-host: " + line);

    private static string Row()
    {
        var r = Capabilities.Get(NativeTaming.BaitCapability);
        return $"row {r.Name} {r.State}{(r.ReasonText.Length > 0 ? $" ({r.Reason}: {r.ReasonText})" : "")}";
    }

    private static string State(EntityId creature)
    {
        try
        {
            return NativeTaming.Read(creature) is { } s ? $"{creature} {s.Phase}, progress {s.Progress} of {s.Required}" : $"{creature} is gone";
        }
        catch (Exception x) when (x is KilnUnavailableException or InvalidOperationException) { return $"{creature} unread: {x.Message}"; }
    }

    public override void OnLoad()
    {
        Commands.Register("bait-host", Run, CommandPermission.Everyone, "[row]",
            "places the favourite bait of the nearest wild animal the game can tame (NativeTaming.PlaceBait) and logs its fate");
        Events.On<NativeBaitEatenEvent>(e =>
        {
            foreach (var w in _watches.Where(w => !w.Bait.IsNone && w.Bait == e.Bait).ToList())
            {
                Say($"eaten: bait {e.Bait} by {e.Creature} ({(e.Counted ? "a step" : "no step")}); {State(w.Creature)}");
                _watches.Remove(w);
            }
        });
        // every change Kiln's watch reports in this world: none for an animal of another world (a host's earlier world)
        Events.On<NativeTamingProgressEvent>(e => Say($"progress: {e} by {e.By?.ToString() ?? "nobody named"}; {e.CreatureId ?? "?"}"));
        Events.On<NativeTamedEvent>(e => Say($"tamed: {e} by {e.TamedBy?.ToString() ?? "nobody named"}; {e.CreatureId ?? "?"}"));
        Context.Tick.Pre += (in TickInfo t) => Follow(t.Step);
        _row = Row();
        Say($"loaded; host {Game.IsHost}; {_row}");
    }

    public override void OnUnload() =>
        Say($"unloading with {_watches.Count(w => w.Bait.IsNone)} placement(s) pending and {_watches.Count(w => !w.Bait.IsNone)} chosen bait(s) watched; {Row()}");

    private void Run(CommandContext c)
    {
        void Reply(string line)
        {
            c.Reply(line);
            Say(line);
        }

        if (c.Count > 0 && c.Args[0] == "row")
        {
            Reply(Row());
            return;
        }
        try
        {
            // left installed on a dedicated server, it never lets every player make free baits
            if (!Game.IsHost && !c.Source.IsAdmin)
            {
                Reply("refused: on a dedicated server only an admin may place one");
                return;
            }
            if (!c.Source.IsPlayer || World.Position(c.Source.Player) is not { } me)
            {
                Reply("refused: run it as a player in game (the host)");
                return;
            }
            var best = EntityId.None;
            var near = Reach;
            NativeTamingState? pick = null;
            foreach (var e in World.Find("DynamicWildlife"))
            {
                if (NativeTaming.Read(e) is not { Tameable: true, Phase: NativeTamingPhase.Wild } s || s.BaitTemplate == Guid.Empty ||
                    s.Progress >= s.Required || !s.Bait.IsNone || World.Position(e) is not { } at) continue;
                double dx = at.X - me.X, dy = at.Y - me.Y, dz = at.Z - me.Z;
                var d = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                if (d < near) (best, near, pick) = (e, d, s);
            }
            if (pick is null)
            {
                Reply($"no wild animal the game can tame within {Reach} m that has no bait now; {Row()}");
                return;
            }
            Task<EntityId> task;
            try { task = NativeTaming.PlaceBait(best); }
            catch (Exception x)
            {
                Reply($"refused: {x.GetType().Name}: {x.Message}; {Row()}");
                return;
            }
            _watches.Add(new Watch { Creature = best, Task = task });
            Reply($"placed: the favourite bait of {best} ({pick.CreatureId ?? "?"}, {near:0.0} m from you), pending until it chooses; {Row()}");
        }
        catch (Exception x)
        {
            Reply($"FAIL {x.GetType().Name}: {x.Message}");
        }
    }

    // Every 5 steps: the row when it changed, a task that answered, a chosen bait that is gone. NativeBaitEatenEvent can come
    // a little after the bait is gone (Kiln's watch looks every 5 steps), so "gone" is said only once 60 steps passed without it.
    private void Follow(ulong step)
    {
        if (step % 5 != 0) return;
        if (Row() is var row && row != _row)
        {
            _row = row;
            Say(row);
        }
        if (_watches.Count == 0) return;
        foreach (var w in _watches.ToList())
        {
            try
            {
                if (w.Bait.IsNone)
                {
                    if (!w.Task.IsCompleted) continue;
                    _watches.Remove(w);
                    if (!w.Task.IsCompletedSuccessfully) Say($"FAIL the task of {w.Creature} ended {w.Task.Status}: {w.Task.Exception?.GetBaseException().Message}");
                    else if (w.Task.Result.IsNone) Say($"none: {w.Creature} did not take it (Kiln's line just before, \"NativeTaming.PlaceBait (bait-host-test): <word>: ...\", says why); {State(w.Creature)}");
                    else
                    {
                        w.Bait = w.Task.Result;
                        _watches.Add(w);
                        Say($"chosen: {w.Creature} chose bait {w.Bait}; {State(w.Creature)}");
                    }
                    continue;
                }
                if (World.Exists(w.Bait)) w.Gone = 0;
                else if (w.Gone == 0) w.Gone = step;
                else if (step - w.Gone >= 60)
                {
                    _watches.Remove(w);
                    Say($"gone: bait {w.Bait} went without a meal of {w.Creature} (a pickup, or another animal's); {State(w.Creature)}");
                }
            }
            catch (Exception x)
            {
                _watches.Remove(w);
                Say($"FAIL following {w.Creature}: {x.GetType().Name}: {x.Message}");
            }
        }
    }
}
