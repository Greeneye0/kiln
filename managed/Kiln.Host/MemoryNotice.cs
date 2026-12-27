// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text.Json;

namespace Kiln.Host;

/// <summary>Peaks saved by the previous session in <c>kiln/state/memory.json</c> (written by <see cref="MemoryAccount"/>).
/// Every field is in bytes; null means that value was never read and must not be guessed.</summary>
internal readonly record struct PreviousMemory
{
    public string? Side { get; init; }
    public long? Process { get; init; }
    public long? Commit { get; init; }
    public long? Dotnet { get; init; }
    public long? Kiln { get; init; }
    public long? Video { get; init; }
    public long? GameVideo { get; init; }
    public long? RamTotal { get; init; }
    public long? VideoBudget { get; init; }

    /// <summary>Reads <paramref name="path"/> if present and valid format 1; returns null when missing or unreadable.</summary>
    public static PreviousMemory? TryRead(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        try { return Parse(File.ReadAllText(path)); }
        catch { return null; }
    }

    internal static PreviousMemory? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("format", out var fmt) || fmt.ValueKind != JsonValueKind.Number || fmt.GetInt32() != 1)
                return null;
            var side = root.TryGetProperty("side", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            long? Num(JsonElement parent, string name) =>
                parent.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) && n > 0 ? n : null;
            long? proc = null, commit = null, dotnet = null, kiln = null, video = null, gameVideo = null;
            if (root.TryGetProperty("peaks", out var peaks) && peaks.ValueKind == JsonValueKind.Object)
            {
                proc = Num(peaks, "process");
                commit = Num(peaks, "commit");
                dotnet = Num(peaks, "dotnet");
                // Zero is a valid measurement for an empty set of files.
                kiln = peaks.TryGetProperty("kiln", out var files) && files.ValueKind == JsonValueKind.Number
                    && files.TryGetInt64(out var bytes) && bytes >= 0 ? bytes : null;
                video = Num(peaks, "video");
                gameVideo = Num(peaks, "gameVideo");
            }
            return new PreviousMemory
            {
                Side = side,
                Process = proc,
                Commit = commit,
                Dotnet = dotnet,
                Kiln = kiln,
                Video = video,
                GameVideo = gameVideo,
                RamTotal = Num(root, "ramTotal"),
                VideoBudget = Num(root, "videoBudget"),
            };
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>One startup line for <c>kiln.log</c> comparing what the machine has free with the previous session's peak plus
/// what Kiln and the loaded mods hold. Never blocks a start, never guesses unreadable values, and never suggests turning
/// off or removing a mod.</summary>
internal static class MemoryNotice
{
    public const string Prefix = "memory check: ";
    /// <summary>Shortages below 1 GiB are logged as info only; shortages of 1 GiB or more warn.</summary>
    public const long WarnThresholdBytes = 1L << 30;
    /// <summary>Headroom added to the Windows commit limit need (0.5 GiB).</summary>
    public const long CommitHeadroomBytes = 512L << 20;

    internal readonly record struct Verdict(string Line, bool Warn);

    /// <summary>Builds the single startup check line. Returns null if nothing could be read.</summary>
    /// <param name="side">"client" or "server". Dedicated servers check RAM only.</param>
    /// <param name="wine">True under Wine/Proton: no Windows commit limit; compare against free RAM plus free swap.</param>
    /// <param name="steamDeck">True on Steam Deck: RAM and video memory share one pool.</param>
    /// <param name="previous">Previous session peaks from <c>kiln/state/memory.json</c>; null before any recorded session.</param>
    /// <param name="start">Machine memory read at Kiln start (before the world loads), with what the game held then.</param>
    /// <param name="now">Memory read once mods are loaded, with what the game holds now.</param>
    public static Verdict? Evaluate(string side, bool wine, bool steamDeck, PreviousMemory? previous, MemoryReading start, MemoryReading now)
    {
        var isServer = string.Equals(side, "server", StringComparison.OrdinalIgnoreCase);
        var prev = previous is { } p && (p.Side is null || string.Equals(p.Side, side, StringComparison.OrdinalIgnoreCase))
            ? p : (PreviousMemory?)null;

        var currentKiln = now.KilnHeld + now.Dotnet;
        var prevKiln = prev?.Kiln + prev?.Dotnet;
        // Both readings are taken in the running game: what it holds at the reading that gave a free amount is already gone
        // from that amount, so of the last peak only the rest is still to come. Each free amount goes with its own reading.
        var ramReading = (wine ? start.RamPlusSwapFree : start.RamFree) is not null ? start : now;
        var ramAvail = wine ? ramReading.RamPlusSwapFree : ramReading.RamFree;
        var ramHeld = ramReading.Process ?? 0;
        var shared = steamDeck && !isServer;
        var ramLabel = shared ? "shared memory free" : wine ? "RAM + swap free" : "RAM free";
        var sharedVideo = shared ? prev?.Video ?? prev?.GameVideo : 0;

        var parts = new List<string>(6);
        var hints = new List<string>(2);
        var warn = false;

        if (currentKiln is { } held)
            parts.Add($"Kiln and mods hold {MemoryLine.Amount(held)}");
        else if (now.Dotnet is { } managed)
            parts.Add($".NET holds {MemoryLine.Amount(managed)}");

        // 1. RAM (or RAM + swap on Proton, or unified RAM + video on Steam Deck)
        if (prev?.Process is { } prevProc && ramAvail is { } freeRam && sharedVideo is { } extra
            && prevKiln is >= 0 && prevProc >= prevKiln.Value && currentKiln is { } current)
        {
            var need = Math.Max(0, prevProc - prevKiln.Value + current + extra - ramHeld);
            var shortBy = need > freeRam ? need - freeRam : 0;
            if (shortBy >= WarnThresholdBytes)
            {
                warn = true;
                parts.Add($"{ramLabel} {MemoryLine.Amount(freeRam)}, need about {MemoryLine.Amount(need)} ({MemoryLine.Amount(shortBy)} short)");
                hints.Add(isServer ? "closing other programs or giving the server more memory helps" : "closing other programs helps");
            }
            else if (shortBy > 0)
            {
                parts.Add($"{ramLabel} {MemoryLine.Amount(freeRam)}, need about {MemoryLine.Amount(need)} ({MemoryLine.Amount(shortBy)} short)");
            }
            else
            {
                parts.Add($"{ramLabel} {MemoryLine.Amount(freeRam)}, need about {MemoryLine.Amount(need)}");
            }
        }
        else if (ramAvail is { } freeOnly)
        {
            parts.Add($"{ramLabel} {MemoryLine.Amount(freeOnly)}");
        }

        // 2. Windows commit limit (Windows client only: dedicated server checks RAM only, Wine/Proton has no commit limit)
        if (!isServer && !wine)
        {
            var commitReading = start.CommitFree is not null ? start : now;
            var commitFree = commitReading.CommitFree;
            var commitHeld = commitReading.ProcessCommit ?? 0;
            var prevCommit = prev?.Commit;
            if (prevCommit is { } pc && commitFree is { } cf && prevKiln is >= 0
                && pc >= prevKiln.Value && currentKiln is { } currentCommit)
            {
                var commitNeed = Math.Max(0, pc - prevKiln.Value + currentCommit + CommitHeadroomBytes - commitHeld);
                var shortBy = commitNeed > cf ? commitNeed - cf : 0;
                if (shortBy >= WarnThresholdBytes)
                {
                    warn = true;
                    parts.Add($"Windows commit free {MemoryLine.Amount(cf)}, need about {MemoryLine.Amount(commitNeed)} ({MemoryLine.Amount(shortBy)} short)");
                    hints.Add("let Windows manage the page file size, or close other programs");
                }
                else if (shortBy > 0)
                {
                    parts.Add($"Windows commit free {MemoryLine.Amount(cf)}, need about {MemoryLine.Amount(commitNeed)} ({MemoryLine.Amount(shortBy)} short)");
                }
                else
                {
                    parts.Add($"Windows commit free {MemoryLine.Amount(cf)}, need about {MemoryLine.Amount(commitNeed)}");
                }
            }
            else if (commitFree is { } cfOnly)
            {
                parts.Add($"Windows commit free {MemoryLine.Amount(cfOnly)}");
            }
        }

        // 3. Video memory (non-Deck client only; dedicated servers check RAM only)
        if (!isServer && !steamDeck)
        {
            var videoBudget = now.VideoBudget ?? start.VideoBudget;
            var prevVideo = prev?.Video ?? prev?.GameVideo;
            if (prevVideo is { } pv && videoBudget is { } vb)
            {
                var shortBy = pv > vb ? pv - vb : 0;
                if (shortBy >= WarnThresholdBytes)
                {
                    warn = true;
                    parts.Add($"video memory budget {MemoryLine.Amount(vb)}, last peak {MemoryLine.Amount(pv)} ({MemoryLine.Amount(shortBy)} short)");
                    if (!hints.Contains("closing other programs helps")) hints.Add("closing other programs helps");
                }
                else if (shortBy > 0)
                {
                    parts.Add($"video memory budget {MemoryLine.Amount(vb)}, last peak {MemoryLine.Amount(pv)} ({MemoryLine.Amount(shortBy)} short)");
                }
                else
                {
                    parts.Add($"video memory budget {MemoryLine.Amount(vb)}, last peak {MemoryLine.Amount(pv)}");
                }
            }
            else if (videoBudget is { } vbOnly)
            {
                parts.Add($"video memory budget {MemoryLine.Amount(vbOnly)}");
            }
        }

        if (parts.Count == 0) return null;

        var line = Prefix + string.Join(", ", parts);
        if (prev is null || (prev.Value.Process is null && prev.Value.Commit is null && prev.Value.Video is null && prev.Value.GameVideo is null))
            line += " (no earlier session peak recorded yet)";
        else if (hints.Count > 0)
            line += "; " + string.Join("; ", hints);

        return new Verdict(line, warn);
    }
}
