// SPDX-License-Identifier: MIT
// /rays [seconds] (since 1.0, kiln#387): who used kiln.queries' shared ray budget, for server owners. A step is 1/25 s on a
// dedicated server and 1/60 s in a hosted game, so one reading would mostly read zero when someone types the command: it
// adds up every step's Queries.RayUsage() over the next seconds (default 5, 1 to 60) and replies once: the totals, how
// many steps ran out, the busiest step and each user's share. Admin level (node kiln-admin.command.rays); chat, the
// console folder and kilnctl cmd (at most 8 seconds there: the folder writes its result after 10 s, with or without a reply).
using System.Globalization;
using System.Runtime.CompilerServices;

namespace Kiln.Admin;

internal static partial class Ops
{
    internal static bool RegisterRaysSafe(TickEvents ticks, Scheduler scheduler, Logger log)
    {
        try
        {
            return RegisterRays(ticks, scheduler, log);
        }
        catch (Exception e) when (e is FileNotFoundException or FileLoadException or TypeLoadException or MissingMethodException)
        {
            log.Info($"/rays off: {e.GetType().Name}");
            return false;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool RegisterRays(TickEvents ticks, Scheduler scheduler, Logger log)
    {
        // Bound here, not first in the step handler: a Kiln whose Kiln.Queries has no RayUsage leaves /rays off
        // (RegisterRaysSafe), instead of a fault in every step once someone runs it.
        Func<RayBudgetUsage?> read = Queries.RayUsage;
        Commands.RegisterAll(new RayCommands(ticks, scheduler, read));
        log.Info("chat command: /rays (the ray budget's use)");
        return true;
    }
}

/// <summary>/rays: the shared ray budget's use over the next seconds. <paramref name="ticks"/> gives each step (its
/// <see cref="TickEvents.Pre"/>, where the step before is finished); <paramref name="scheduler"/> the tick thread for
/// the reply; <paramref name="read"/> is <see cref="Queries.RayUsage"/>.</summary>
internal sealed class RayCommands(TickEvents ticks, Scheduler scheduler, Func<RayBudgetUsage?> read)
{
    internal const int DefaultSeconds = 5, MaxSeconds = 60;

    /// <summary>The most a line from the console folder (kilnctl cmd too) may ask for. The folder writes a command's result
    /// once it has ended, or after 10 s without its reply (Kiln.Chat's ConsoleControl.WaitForRunning).</summary>
    internal const int MaxConsoleSeconds = 8;

    [Command("rays", Description = "who used the shared ray budget: /rays [seconds] adds up the next seconds' steps (default 5, at most 60)",
        Permission = CommandPermission.Admin)]
    private async Task Rays(CommandContext c, int seconds = DefaultSeconds)
    {
        if (seconds is < 1 or > MaxSeconds) throw new CommandException($"seconds: 1 to {MaxSeconds}");
        // A dashboard's command line shows only what a command answers at once (command_run).
        if (c.Source.Kind == CommandSourceKind.Remote)
            throw new CommandException("/rays answers after some seconds, which a dashboard does not wait for: run it in the chat, the console folder or with kilnctl cmd");
        if ((c.Source.IsHostConsole || c.Source.Player.IsNone) && seconds > MaxConsoleSeconds)
            throw new CommandException($"seconds: at most {MaxConsoleSeconds} from the console, which stops waiting for the answer after 10; from the chat up to {MaxSeconds}");
        var tally = new RayTally(TimeSpan.FromSeconds(seconds));
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TickHandler? step = null;
        step = (in TickInfo t) =>
        {
            bool over;
            try
            {
                over = tally.Add(t.WallDelta, RayTally.Of(read()));
            }
            catch (Exception e)
            {
                ticks.Pre -= step;
                done.TrySetException(e);
                return;
            }
            if (!over) return;
            ticks.Pre -= step;
            done.TrySetResult();
        };
        ticks.Pre += step;
        await done.Task;
        await scheduler.NextTick();  // the reply from the tick thread, where the command began
        foreach (var line in tally.Lines()) c.Reply(line);
    }
}

/// <summary>A user's share of one step's reading: <see cref="RayBudgetUser"/>'s values.</summary>
internal readonly record struct RayUse(string Name, string? ModId, int Rays, int Refused, TimeSpan Time);

/// <summary>One step's reading (<see cref="Queries.RayUsage"/>), as <see cref="RayTally"/> takes it.</summary>
internal sealed record RayReading(ulong Step, int Rays, int Refused, TimeSpan Time, int MaxRays, TimeSpan MaxTime, IReadOnlyList<RayUse> Users);

/// <summary>Adds up the ray budget's readings, one a step, for <see cref="RayCommands"/>: totals, steps that ran out, the
/// busiest step and each user's sums (a mod by its id, others by name). Tick thread.</summary>
internal sealed class RayTally(TimeSpan length)
{
    /// <summary>Users named one by one; the rest are counted in one line.</summary>
    internal const int MaxUsersShown = 10;

    private sealed class Sum(string name, string? modId, int order)
    {
        public readonly string Name = name;
        public readonly string? ModId = modId;
        public readonly int Order = order;
        public long Rays, Refused;
        public TimeSpan Time;
    }

    private readonly Dictionary<string, Sum> _users = new(StringComparer.Ordinal);
    private TimeSpan _elapsed, _time;
    private long _rays, _refused;
    private int _steps, _ranOut;
    private ulong _last;
    private RayReading? _busiest, _latest;

    internal static RayReading? Of(RayBudgetUsage? u) => u is null ? null
        : new(u.Step, u.Rays, u.Refused, u.Time, u.MaxRays, u.MaxTime, [.. u.Users.Select(x => new RayUse(x.DisplayName, x.ModId, x.Rays, x.Refused, x.Time))]);

    /// <summary>A step went by (<paramref name="elapsed"/> of wall time) with its reading of the step before (null: none,
    /// as with no world running). A step already counted is not counted again. True once the time is up.</summary>
    internal bool Add(TimeSpan elapsed, RayReading? r)
    {
        _elapsed += elapsed;
        if (r is { Step: > 0 } && r.Step > _last)
        {
            _last = r.Step;
            _latest = r;
            _steps++;
            _rays += r.Rays;
            _refused += r.Refused;
            _time += r.Time;
            if (r.Refused > 0) _ranOut++;
            if (r.Rays + r.Refused > 0 && (_busiest is null || r.Rays > _busiest.Rays || r.Rays == _busiest.Rays && r.Time > _busiest.Time)) _busiest = r;
            foreach (var u in r.Users)
            {
                var key = u.ModId ?? u.Name;
                if (!_users.TryGetValue(key, out var s)) _users[key] = s = new Sum(u.Name, u.ModId, _users.Count);
                s.Rays += u.Rays;
                s.Refused += u.Refused;
                s.Time += u.Time;
            }
        }
        return _elapsed >= length;
    }

    /// <summary>The reply: one line of totals, then (when anything was used) the steps that ran out, the busiest step and
    /// the users, most rays first.</summary>
    internal IEnumerable<string> Lines()
    {
        var span = string.Create(CultureInfo.InvariantCulture, $"{_elapsed.TotalSeconds:0.0} s");
        if (_latest is not { } limits)
        {
            yield return $"rays: no reading in {span}: no world runs, or kiln.queries has no ray budget here";
            yield break;
        }
        var per = $"a step may use {N(limits.MaxRays, "ray")} and {Time(limits.MaxTime)}";
        if (_rays == 0 && _refused == 0)
        {
            yield return $"rays in {span} ({N(_steps, "step")}): none used ({per})";
            yield break;
        }
        yield return $"rays in {span} ({N(_steps, "step")}): {N(_rays, "ray")}, {_refused} refused, {Time(_time)} ray time ({per})";
        yield return _ranOut == 0 ? "the budget never ran out" : $"the budget ran out in {_ranOut} of {N(_steps, "step")}";
        if (_busiest is { } b) yield return $"busiest step {b.Step}: {N(b.Rays, "ray")}, {b.Refused} refused, {Time(b.Time)}";
        var users = _users.Values.OrderByDescending(s => s.Rays).ThenByDescending(s => s.Refused).ThenBy(s => s.Order).ToList();
        foreach (var s in users.Take(MaxUsersShown))
            yield return $"  {(s.ModId is null || s.ModId == s.Name ? s.Name : $"{s.Name} ({s.ModId})")}: {N(s.Rays, "ray")}, {s.Refused} refused, {Time(s.Time)}";
        if (users.Count > MaxUsersShown) yield return $"  and {users.Count - MaxUsersShown} more";
    }

    private static string N(long n, string what) => n == 1 ? $"1 {what}" : $"{n} {what}s";

    private static string Time(TimeSpan t) => t < TimeSpan.FromMilliseconds(1)
        ? string.Create(CultureInfo.InvariantCulture, $"{t.TotalMicroseconds:0} µs")
        : string.Create(CultureInfo.InvariantCulture, $"{t.TotalMilliseconds:0.0} ms");
}
