// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>Once-per-mod-and-thing warnings for values outside Kiln's tested range.</summary>
internal static class SoftLimits
{
    private static readonly ConditionalWeakTable<object, ConcurrentDictionary<string, byte>> Seen = new();

    /// <summary>Logs <paramref name="message"/> at <see cref="LogLevel.Warn"/> once per calling mod (or explicit
    /// <paramref name="scope"/>, or current backend when neither is set) and <paramref name="key"/>. The line starts with the
    /// mod's id; a caller that gives only a <paramref name="scope"/> and a <paramref name="sink"/> says itself whose it is.</summary>
    internal static bool WarnOnce(string key, Func<string> message, ModContext? mod = null, object? scope = null,
        Action<string>? sink = null)
    {
        var caller = mod ?? ModContext.CurrentMod;
        var bucket = (object?)caller ?? scope ?? Backend.Current;
        var table = Seen.GetOrCreateValue(bucket);
        if (!table.TryAdd(key, 0)) return false;
        var text = message();
        if ((mod is not null || sink is null) && caller?.Info.Id is { Length: > 0 } id) text = $"{id}: {text}";
        if (sink is not null) sink(text);
        else Backend.Current.Log(0, LogLevel.Warn, text);
        return true;
    }

    internal static void ResetForTest(object? bucket = null)
    {
        if (bucket is not null) Seen.Remove(bucket);
        else Seen.Clear();
    }
}
