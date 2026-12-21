// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>What <see cref="Sound.ReplacementOf"/> reads (since 1.0): each mod's <see cref="Sound.Replace"/> in force, by cue. Kept per
/// loaded mod instance and dropped with it (the table holds the mod weakly; kiln.assets reverts the mod's overrides at its unload),
/// so nothing subscribes to its unload. Any thread: the read finds its mod as the 1.0 any-thread reads do (its tick frame, else
/// the mod whose code calls).</summary>
internal static class SoundReplacements
{
    private static readonly object Gate = new();
    private static readonly ConditionalWeakTable<ModContext, Dictionary<Guid, SoundId>> ByMod = new();

    /// <summary>After a <see cref="Sound.Replace"/> took: the calling mod's cue plays <paramref name="replacement"/>.</summary>
    public static void Note(SoundId cue, SoundId replacement)
    {
        if (!ModContext.TryCaller("Sound.Replace", out var mod) || mod is null) return;
        lock (Gate) ByMod.GetOrCreateValue(mod)[cue.Cue] = replacement;
    }

    /// <summary>After a <see cref="Sound.Restore"/>: the calling mod's override of the cue is gone.</summary>
    public static void Forget(SoundId cue)
    {
        if (!ModContext.TryCaller("Sound.Restore", out var mod) || mod is null) return;
        lock (Gate)
            if (ByMod.TryGetValue(mod, out var cues)) cues.Remove(cue.Cue);
    }

    /// <summary>The calling mod's replacement of <paramref name="cue"/>, or null: none, no mod, or a late call of one that unloaded.
    /// <paramref name="calling"/>: the assembly of the code that called <see cref="Sound.ReplacementOf"/>.</summary>
    public static SoundId? Of(SoundId cue, System.Reflection.Assembly calling)
    {
        if (cue.IsNone || !Reader(calling, out var mod) || mod is null) return null;
        lock (Gate) return ByMod.TryGetValue(mod, out var cues) && cues.TryGetValue(cue.Cue, out var r) ? r : null;
    }

    // The mod whose code reads, as Markers.Get and Network.HandshakeProperty find it: its tick frame (TryCaller), else the mod whose
    // load context holds the calling code (its own thread or task, where no mod is on the thread). False for a late call, from
    // either: the read answers null.
    private static bool Reader(System.Reflection.Assembly calling, out ModContext? mod)
    {
        const string api = "Sound.ReplacementOf";
        if (!ModContext.TryCaller(api, out mod)) return false;
        if (mod is not null) return true;
        mod = ModContext.OwnerOfAssembly(calling);
        return !ModContext.LateCall(api, mod);
    }
}
