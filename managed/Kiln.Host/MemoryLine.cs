// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Kiln.Host;

/// <summary>What the process and the machine hold, in bytes. Null is a value that could not be read: the line leaves it out
/// and never guesses it.</summary>
internal readonly record struct MemoryReading
{
    /// <summary>The process's working set, now and at its highest.</summary>
    public long? Process { get; init; }
    public long? ProcessPeak { get; init; }
    /// <summary>What Windows has promised the process, in RAM or in the page file, now and at its highest: it goes on growing
    /// where a full machine makes the working set smaller. Left out under Wine.</summary>
    public long? ProcessCommit { get; init; }
    public long? ProcessCommitPeak { get; init; }
    /// <summary>The .NET runtime's committed memory at its last collection: Kiln's managed code and every mod's heap.</summary>
    public long? Dotnet { get; init; }
    /// <summary>What Kiln holds outside that heap: mod packages read in, the cooked files it serves, the effect files.</summary>
    public long? Packages { get; init; }
    public long? Cooked { get; init; }
    public long? Effects { get; init; }
    public long? RamFree { get; init; }
    public long? RamTotal { get; init; }
    /// <summary>What Windows can still promise to programs. Wine has no such limit: left out there.</summary>
    public long? CommitFree { get; init; }
    public long? VideoUsed { get; init; }
    public long? VideoBudget { get; init; }
    /// <summary>The graphics memory the game's own log lines add up to.</summary>
    public long? GameVideo { get; init; }
    public int ModelsMissed { get; init; }
    public int TexturesMissed { get; init; }

    /// <summary>Packages, cooked files and effects together; null unless all three are known.</summary>
    public long? KilnHeld => Packages + Cooked + Effects;
}

/// <summary>What Kiln holds for one mod.</summary>
internal readonly record struct ModMemory(string Id, string Name, long Package, long Cooked, long Effects)
{
    public long Total => Package + Cooked + Effects;
}

/// <summary>The words of the memory lines in kiln.log. Kiln Doctor reads <see cref="Start"/> lines (crates/kiln-manage,
/// doctor/model_room.rs).</summary>
internal static class MemoryLine
{
    public const string Start = "memory use: ";
    private const int ModsNamed = 10;

    public static string Amount(long bytes) => bytes >= 1L << 30
        ? (bytes / (double)(1L << 30)).ToString("F1", CultureInfo.InvariantCulture) + " GB"
        : ((bytes + (1L << 19)) >> 20).ToString(CultureInfo.InvariantCulture) + " MB";

    private static string? Kinds(long? packages, long? cooked, long? effects)
    {
        var parts = new List<string>(3);
        if (packages is { } p) parts.Add("packages " + Amount(p));
        if (cooked is { } c) parts.Add("cooked files " + Amount(c));
        if (effects is { } e) parts.Add("effects " + Amount(e));
        return parts.Count == 0 ? null : string.Join(", ", parts);
    }

    /// <summary>The minute line; "" when nothing could be read.</summary>
    public static string Text(MemoryReading r)
    {
        var parts = new List<string>(10);
        if (r.Process is { } process)
        {
            var more = new List<string>(2);
            if (r.ProcessPeak is { } peak) more.Add("peak " + Amount(peak));
            if (r.ProcessCommit is { } own) more.Add("committed " + Amount(own));
            parts.Add($"process {Amount(process)}" + (more.Count == 0 ? "" : $" ({string.Join(", ", more)})"));
        }
        if (r.Dotnet is { } dotnet) parts.Add($".NET {Amount(dotnet)}");
        if (Kinds(r.Packages, r.Cooked, r.Effects) is { } kinds) parts.Add(r.KilnHeld is { } all ? $"Kiln {Amount(all)} ({kinds})" : $"Kiln ({kinds})");
        if (r.RamFree is { } free) parts.Add(r.RamTotal is { } total ? $"RAM free {Amount(free)} of {Amount(total)}" : $"RAM free {Amount(free)}");
        if (r.CommitFree is { } commit) parts.Add($"commit free {Amount(commit)}");
        if (r.VideoUsed is { } used)
            parts.Add(r.VideoBudget is { } budget ? $"video memory {Amount(used)} used of a {Amount(budget)} budget" : $"video memory {Amount(used)} used");
        if (r.GameVideo is { } game) parts.Add($"the game's own video memory {Amount(game)}");
        if (r.ModelsMissed > 0) parts.Add(r.ModelsMissed == 1 ? "no room for 1 model" : $"no room for {r.ModelsMissed} models");
        if (r.TexturesMissed > 0) parts.Add(r.TexturesMissed == 1 ? "1 texture not made" : $"{r.TexturesMissed} textures not made");
        return parts.Count == 0 ? "" : Start + string.Join(", ", parts);
    }

    /// <summary>What Kiln holds by mod, the largest first and at most ten by name; null when it holds nothing for any.</summary>
    public static string? ByMod(IReadOnlyList<ModMemory> mods, double readMs)
    {
        var held = mods.Where(m => m.Total > 0).OrderByDescending(m => m.Total).ThenBy(m => m.Name, StringComparer.Ordinal).ToList();
        if (held.Count == 0) return null;
        static long? Some(long bytes) => bytes > 0 ? bytes : null;
        var line = "memory by mod, largest first: " + string.Join(", ",
            held.Take(ModsNamed).Select(m => $"{m.Name} {Amount(m.Total)} ({Kinds(Some(m.Package), Some(m.Cooked), Some(m.Effects))})"));
        if (held.Count > ModsNamed)
        {
            var rest = held.Count - ModsNamed;
            line += $"; and {rest} more {(rest == 1 ? "mod" : "mods")}, {Amount(held.Skip(ModsNamed).Sum(m => m.Total))} together";
        }
        return line + $" (read in {readMs.ToString("F1", CultureInfo.InvariantCulture)} ms)";
    }
}

/// <summary>At the start, once the mods are loaded, when a world starts and once a minute, never on a game thread
/// (Entry.cs): the memory line, once per start the line by mod, and the session's peaks in <c>kiln/state/memory.json</c>
/// (rewritten when one grew; no mod's name): <c>{"format":1,"side":"client"|"server","started":UTC,"updated":UTC,
/// "peaks":{"process","commit","dotnet","kiln","video","gameVideo"},"ramTotal","videoBudget"}</c>, bytes, a value that was never
/// read left out. One call at a time.</summary>
internal sealed class MemoryAccount(Func<MemoryReading> read, Func<IReadOnlyList<ModMemory>> byMod, Action<string> log,
    string? stateFile, string side, Action<string, string> write)
{
    private static readonly string[] PeakNames = ["process", "commit", "dotnet", "kiln", "video", "gameVideo"];
    private readonly DateTime _started = DateTime.UtcNow;
    private readonly long?[] _peaks = new long?[6];
    private bool _saidMods, _saidFailure;
    private volatile string? _last;

    /// <summary>The latest minute line, for a crash report (any thread); null before the first.</summary>
    public string? Last => _last;

    public void Minute()
    {
        var start = Stopwatch.GetTimestamp();
        MemoryReading r;
        try { r = read(); }
        catch (Exception e)
        {
            Failed(e);
            return;
        }
        if (MemoryLine.Text(r) is { Length: > 0 } line) log(_last = line);
        if (!_saidMods)
        {
            try
            {
                var mods = byMod();
                if (MemoryLine.ByMod(mods, Stopwatch.GetElapsedTime(start).TotalMilliseconds) is { } said)
                {
                    _saidMods = true;
                    log(said);
                }
            }
            catch (Exception e) { Failed(e); }
        }
        try { Save(r); }
        catch (Exception e) { Failed(e); }
    }

    private void Failed(Exception e)
    {
        if (_saidFailure) return;
        _saidFailure = true;
        log($"memory line: a part could not be read ({e.GetType().Name}: {e.Message})");
    }

    private void Save(MemoryReading r)
    {
        long?[] now = [r.ProcessPeak ?? r.Process, r.ProcessCommitPeak ?? r.ProcessCommit, r.Dotnet, r.KilnHeld, r.VideoUsed, r.GameVideo];
        var grew = false;
        for (var i = 0; i < now.Length; i++)
            if (now[i] is { } value && !(_peaks[i] >= value))
            {
                _peaks[i] = value;
                grew = true;
            }
        if (!grew || stateFile is null) return;
        var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteNumber("format", 1);
            json.WriteString("side", side);
            json.WriteString("started", _started);
            json.WriteString("updated", DateTime.UtcNow);
            json.WriteStartObject("peaks");
            for (var i = 0; i < _peaks.Length; i++)
                if (_peaks[i] is { } peak) json.WriteNumber(PeakNames[i], peak);
            json.WriteEndObject();
            if (r.RamTotal is { } ram) json.WriteNumber("ramTotal", ram);
            if (r.VideoBudget is { } budget) json.WriteNumber("videoBudget", budget);
            json.WriteEndObject();
        }
        write(stateFile, Encoding.UTF8.GetString(buffer.ToArray()));
    }
}
