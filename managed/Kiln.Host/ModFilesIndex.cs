// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Globalization;

namespace Kiln.Host;

/// <summary>The per-process native mod file index, <c>kiln/state/mod-files-&lt;pid&gt;.json</c>: one file for each game or
/// server process that published package content. Native readers open only their own process's file, so a file whose
/// process has ended is garbage. <see cref="Prune"/> removes those at the next start; without it the folder grew by one file
/// for every game start, and the support report counted each of them.</summary>
internal static class ModFilesIndex
{
    internal const string Prefix = "mod-files-", Suffix = ".json", Temp = ".tmp";

    /// <summary>A process that started more than this after the index's last write is a later process that reused the
    /// pid, not the writer (the writer starts before its first write). The margin keeps a coarse start time (a jiffy on
    /// Linux, Wine's clock) from ever condemning a running game's file.</summary>
    internal static readonly TimeSpan ReuseMargin = TimeSpan.FromSeconds(60);

    /// <summary>Under Wine (Proton, the Steam Deck, a server on Linux) a file whose writer is not proven running goes only once it
    /// is this old. Each Wine prefix has a wineserver and pids of its own: a game started from another prefix on the same folder
    /// is invisible here, and its pid may name an unrelated process of this prefix (they start low and collide). Its index,
    /// rewritten at each publish, must not go while it runs: without it, kiln.playeranim and kiln.worldtables fall back to the
    /// folder scan and miss its package mods at the next world load. A day keeps any such game's file through a session and
    /// still keeps the folder to one day's starts. On Windows every process of the PC is visible: no wait.</summary>
    internal static readonly TimeSpan UnseenMinAge = TimeSpan.FromHours(24);

    private static readonly Lazy<bool> UnderWine = new(() => HostRuntime.WineVersion().Length > 0);

    internal static string PathFor(string state, int pid) => Path.Combine(state, Prefix + pid.ToString(CultureInfo.InvariantCulture) + Suffix);

    /// <summary>The pid in <c>mod-files-&lt;pid&gt;.json</c> or <c>mod-files-&lt;pid&gt;.json.tmp</c> (a write that was cut short), or null
    /// for any other name.</summary>
    internal static int? PidOf(string fileName)
    {
        if (!fileName.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        var rest = fileName.AsSpan(Prefix.Length);
        if (rest.EndsWith(Temp, StringComparison.Ordinal)) rest = rest[..^Temp.Length];
        if (!rest.EndsWith(Suffix, StringComparison.Ordinal)) return null;
        var digits = rest[..^Suffix.Length];
        if (digits.IsEmpty || digits.Length > 10) return null;
        foreach (var c in digits) if (c is < '0' or > '9') return null;
        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) && pid > 0 ? pid : null;
    }

    /// <summary>Whether the process that wrote an index at <paramref name="writtenUtc"/> is still running. When the process
    /// cannot be inspected (another user's, another Wine prefix's) the answer is yes: only a file proven stale is removed.</summary>
    internal static bool WriterRunning(int pid, DateTime writtenUtc)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited) return false;
            // A pid the system gave to a later process: that process started well after the index was last written.
            return process.StartTime.ToUniversalTime() <= writtenUtc + ReuseMargin;
        }
        catch (ArgumentException) { return false; } // no process has this id
        catch (Exception) { return true; }          // cannot tell (access denied, a vanished /proc entry): keep the file
    }

    /// <summary>Deletes the index files that earlier game or server processes left in <paramref name="state"/>. Never
    /// <paramref name="ownPid"/>'s file and never one whose process is still running (two clients on one PC); under Wine none
    /// younger than <see cref="UnseenMinAge"/> either (<paramref name="minAge"/>: tests). Best effort: a file that cannot be
    /// deleted now is tried again at the next start. Returns how many files it removed.</summary>
    internal static int Prune(string state, int ownPid, Func<int, DateTime, bool>? writerRunning = null, TimeSpan? minAge = null)
    {
        writerRunning ??= WriterRunning;
        var floor = minAge ?? (UnderWine.Value ? UnseenMinAge : TimeSpan.Zero);
        var now = DateTime.UtcNow;
        var removed = 0;
        try
        {
            if (!Directory.Exists(state)) return 0;
            foreach (var path in Directory.EnumerateFiles(state, Prefix + "*").ToArray())
            {
                if (PidOf(Path.GetFileName(path)) is not { } pid || pid == ownPid) continue;
                try
                {
                    var written = File.GetLastWriteTimeUtc(path);
                    if (now - written < floor || writerRunning(pid, written)) continue;
                    File.Delete(path);
                    removed++;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return removed;
    }
}
