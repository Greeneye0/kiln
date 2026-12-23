// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>The one line kiln.log gets when memory runs short. Kiln sets no heap limit, so there is no "share of the limit"
/// to watch: it is written when an <see cref="OutOfMemoryException"/> reaches Kiln's own code (Kiln.Saves, a mod's fault),
/// or when the machine's memory in use reaches the mark from which .NET counts it as full (90 % and more): once, until it was
/// below the mark again. At most one line in ten minutes. Never throws.</summary>
internal static class MemoryWarning
{
    /// <param name="Heap">What the managed heap holds.</param>
    /// <param name="Load">The machine's memory in use at the last collection.</param>
    /// <param name="High">From here .NET counts the machine as full; 0 before the first collection.</param>
    /// <param name="Total">What the heap may use: the machine's memory, or an admin's lower DOTNET_GCHeapHardLimit.</param>
    internal readonly record struct Reading(long Heap, long Load, long High, long Total);

    internal const long EveryMs = 10 * 60_000;

    /// <summary>Tests put their own readings and clock.</summary>
    internal static Func<Reading> Read = Now;
    internal static Func<long> Clock = static () => Environment.TickCount64;

    private static readonly object Gate = new();
    private static long? _last;
    private static bool _fullSaid;

    /// <summary>Whether <paramref name="e"/> is, or wraps, an out-of-memory error.</summary>
    internal static bool IsOutOfMemory(Exception? e)
    {
        for (var depth = 0; e is not null && depth < 8; depth++, e = e.InnerException)
            if (e is OutOfMemoryException) return true;
        return false;
    }

    /// <summary>The periodic look (kiln.log's stats): the line when the machine's memory is nearly full, else null.</summary>
    internal static string? Check() => Line(thrown: false);

    /// <summary>An exception reached Kiln's own code: the line when it is an out-of-memory error, else null.</summary>
    internal static string? Thrown(Exception? e) => IsOutOfMemory(e) ? Line(thrown: true) : null;

    internal static void Reset()
    {
        lock (Gate) (_last, _fullSaid) = (null, false);
        Read = Now;
        Clock = static () => Environment.TickCount64;
    }

    private static Reading Now()
    {
        var gc = GC.GetGCMemoryInfo();
        return new(GC.GetTotalMemory(false), gc.MemoryLoadBytes, gc.HighMemoryLoadThresholdBytes, gc.TotalAvailableMemoryBytes);
    }

    private static string? Line(bool thrown)
    {
        try
        {
            var r = Read();
            lock (Gate)
            {
                if (!thrown)
                {
                    if (r.High <= 0 || r.Load < r.High) _fullSaid = false;
                    if (r.High <= 0 || r.Load < r.High || _fullSaid) return null;
                }
                var now = Clock();
                if (_last is { } last && now - last < EveryMs) return null;
                // a limit under the machine's own "full" mark is an admin's, not the machine's size
                var total = r.Total < r.High ? "a heap limit of " + Gb(r.Total) + " set for this process" : Gb(r.Total) + " in the machine";
                var (what, then) = thrown ? ("an out-of-memory error reached Kiln", "mod data may not be saved")
                    : ("the machine's memory is nearly full", "if it runs out, mod data may not be saved");
                var line = string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"memory: {what}: the .NET heap holds {r.Heap / 1048576.0:F0} MB, {Gb(r.Load)} of memory is in use, {total}; {then}");
                _last = now;  // only with the line made: without memory for it, the next error says it
                if (!thrown) _fullSaid = true;
                return line;
            }
        }
        catch (OutOfMemoryException)
        {
            return null;  // no memory for the line either
        }
    }

    private static string Gb(long bytes) => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{bytes / 1073741824.0:F1} GB");
}
