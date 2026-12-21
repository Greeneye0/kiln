// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>Reads and writes the game process's memory, and applies byte patches (access transformers) that are
/// restored automatically when the mod unloads.</summary>
/// <remarks>Since 0.2.0-dev.32 these answer through the Gate's raw tier (the Native tier): a write and a patch are the
/// mod's raw entries (its owner, the bytes before and after, the memory's class, Conflicts), a read is a raw view (counted
/// against the mod's frame-read budget). Prefer a registry field (<c>Kiln.Gate</c>, <c>GateRaw</c> for raw places): the
/// KILN140 analyzer hint names the form.</remarks>
[RequiresCapability(HooksCaps.Service)]
public static unsafe class Memory
{
    /// <summary>Reads <typeparamref name="T"/> from <paramref name="address"/>. Throws when the memory is
    /// unreadable.</summary>
    public static T Read<T>(nuint address) where T : unmanaged
        => TryRead<T>(address, out var v) ? v
            : throw new InvalidOperationException($"Memory.Read<{typeof(T).Name}> at 0x{address:X} faulted");

    /// <summary>Reads <typeparamref name="T"/> from <paramref name="address"/> like <see cref="Read{T}"/> but returns
    /// false instead of throwing when the memory is unreadable. Still throws when there is no calling mod.</summary>
    public static bool TryRead<T>(nuint address, out T value) where T : unmanaged
    {
        var mod = HooksGate.RequireMod("Memory.Read");
        var t = HooksNative.Require("Memory.Read");
        T v = default;
        var rc = ReadAs(mod, t, address, &v, (nuint)sizeof(T));
        value = v;
        return rc == HooksNative.Ok;
    }

    /// <summary>Copies <paramref name="count"/> bytes from <paramref name="address"/>.</summary>
    public static byte[] ReadBytes(nuint address, int count)
    {
        var mod = HooksGate.RequireMod("Memory.ReadBytes");
        var t = HooksNative.Require("Memory.ReadBytes");
        var buf = new byte[count];
        fixed (byte* p = buf)
            if (ReadAs(mod, t, address, p, (nuint)count) != HooksNative.Ok)
                throw new InvalidOperationException($"Memory.ReadBytes at 0x{address:X} faulted");
        return buf;
    }

    /// <summary>Writes <typeparamref name="T"/> to <paramref name="address"/>, as the mod's raw entry of the Gate. A mod
    /// built before the Gate: the write lands at once, as before, and is put back when the mod unloads if the memory still
    /// holds what it wrote (a value the game or another mod changed since stays). A mod built for the Gate: it lands at
    /// the Gate's next turn (at once on the world's thread) and is refused for memory that is not game data. Use
    /// <see cref="Patch"/> for code. A late call (code of the mod after it unloaded: from a thread, a timer or an await)
    /// writes nothing: nothing would put it back (since 1.0). Code Kiln runs for the mod as it unloads gets the checks
    /// above (no kiln.hooks on this build), then writes nothing either (since 1.0).</summary>
    public static void Write<T>(nuint address, T value) where T : unmanaged
    {
        // a late call (code of the mod after it unloaded: its thread, a timer, an await) writes nothing. The retired instance's
        // own call (Kiln running its code as it unloads) makes 0.2.0-dev.33.23's checks (a mod, the service) and then writes
        // nothing, logged once (R6, For R6 C9, rule (b)): its write would outlive it; the native refusal of a revoked owner
        // ("faulted") is not reproduced
        if (!ModContext.TryCallerOrRetired("Memory.Write", out _)) return;
        var mod = HooksGate.RequireMod("Memory.Write");
        var t = HooksNative.Require("Memory.Write");
        if (ModContext.LateCall("Memory.Write", mod)) return;  // the retired instance, after the checks
        var o = HooksNative.Owned;
        var rc = o != null ? o->WriteOwned(mod.Owner, address, &value, (nuint)sizeof(T)) : t->Write(address, &value, (nuint)sizeof(T));
        if (rc != HooksNative.Ok)
            throw new InvalidOperationException($"Memory.Write<{typeof(T).Name}> at 0x{address:X} faulted");
    }

    /// <summary>Overwrites bytes at <paramref name="address"/>, remembering the originals; restored when the handle
    /// is removed or the mod unloads. The canonical access transformer.</summary>
    public static HookHandle Patch(nuint address, params byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length == 0) throw new ArgumentException("no bytes", nameof(bytes));
        var mod = HooksGate.RequireMod("Memory.Patch");
        var t = HooksNative.Require("Memory.Patch");
        ulong native = 0;
        int rc;
        fixed (byte* p = bytes) rc = t->Patch(mod.Owner, address, p, (nuint)bytes.Length, &native);
        if (rc != HooksNative.Ok)
            throw new InvalidOperationException($"Memory.Patch at 0x{address:X}: {HooksNative.Describe(rc)}");
        HooksGate.Track(mod);
        mod.Log.Info($"hooks: patched {bytes.Length} byte(s) at 0x{address:X}");
        return new HookHandle(0, native);
    }

    // the mod's own read (a Gate raw view) on a core with read_owned, else the old read
    private static int ReadAs(ModContext mod, HooksNative.Table* t, nuint address, void* into, nuint count)
    {
        var o = HooksNative.Owned;
        return o != null && count <= HooksNative.OwnedReadMax ? o->ReadOwned(mod.Owner, address, into, count) : t->Read(address, into, count);
    }
}
