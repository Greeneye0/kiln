// SPDX-License-Identifier: MIT
// kiln.internal.resource_rules (native/services/content/include/kiln_resource_rules.h): kiln.content composes Overrides' field
// edits of a resource with its data rules. It keeps the resource's bytes without rules and the edits, and the block the game reads
// holds the bytes without rules, then the edits made before the world started, the rules' current values, and the edits made while
// the world runs (an edited copy is served only over an override another mod put while the world runs). At the world's end the rules
// go, so the next world applies each rule once. Without the table (no kiln.content, or a Kiln without this lane), Overrides copies
// the served bytes once (ResourceCopy), as before.
//
// Lock order: kiln.content's store lock, then Overrides' Gate. A pack section's code (Content.RegisterSection) runs under the
// store lock and may call Overrides (ReflectedResource.Original, Set); put and remove take the store lock; a mod's own code under
// Gate (an Overrides.Claim's apply or restore) may take it too (a Content write, a field change). So every Overrides path that puts
// through kiln.content holds both and never waits for one while it holds the other (Overrides.EnterFields), with two exceptions:
// a thread whose kiln.content code already holds the store lock (a pack section's) waits for Gate and says so, and a field change
// inside an apply or restore waits for the store lock only while no thread that holds it waits for Gate, else it is refused. The
// lock is taken as a read takes it: the Gate's Content writes waiting on the thread land where they did before 1.0, not at a field
// change.
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe class ResourceRules
{
    public const string Name = "kiln.internal.resource_rules";
    public const uint Version = 1;
    private const uint Forget = 1;
    private const int Ok = 0, InvalidArgument = 1, NotFound = 2, Unavailable = 3, BufferTooSmall = 5;
    private const int WhyCapacity = 512;

    /// <summary>KilnResourceEdit: one field edit (24 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct Edit
    {
        public ulong Id;
        public uint Offset;
        public uint Size;
        public byte* Bytes;
    }

    /// <summary>KilnResourceRulesApi v1.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<ResourceStore.Key*, void*, nuint, nuint*, byte*, nuint, int> Read;
        public delegate* unmanaged[Cdecl]<ulong, ResourceStore.Key*, void*, nuint, Edit*, nuint, byte*, nuint, int> Put;
        public delegate* unmanaged[Cdecl]<ulong, ResourceStore.Key*, uint, int> Remove;
        public delegate* unmanaged[Cdecl]<ResourceStore.Key*, void*, nuint, nuint*, byte*, nuint, int> Copy;   // the Gate's, not ours
        public delegate* unmanaged[Cdecl]<void> Hold;
        public delegate* unmanaged[Cdecl]<void> Release;
        public delegate* unmanaged[Cdecl]<int> TryHold;
        public delegate* unmanaged[Cdecl]<int> HeldHere;
    }

    // An internal table that is often not there (no kiln.content: a client-only setup, the test kit) is no missing capability:
    // asked for directly, not through Services.Get, which would report it.
    private static Table* T
    {
        get
        {
            var t = (Table*)Backend.Current.Service(Name, Version);
            return t != null && t->Header.Version == Version && t->Header.Size >= (uint)sizeof(Table) && t->Read != null && t->Put != null &&
                   t->Remove != null && t->Hold != null && t->Release != null && t->TryHold != null && t->HeldHere != null
                ? t
                : null;
        }
    }

    internal enum Outcome
    {
        Ok,
        /// <summary>The resource is not served.</summary>
        NotFound,
        /// <summary>kiln.content can't compose it (no table, no kiln.assets, a type outside the game's reflection): the earlier path.</summary>
        Unavailable,
        /// <summary>Refused, nothing changed: a list that can't be read, or an edit in a list a data rule replaced. The text names it.</summary>
        Refused,
        /// <summary>kiln.assets did not take it, or another override of the resource is served. The text says which.</summary>
        Failed,
    }

    private static Outcome Of(int rc) => rc switch
    {
        Ok => Outcome.Ok,
        NotFound => Outcome.NotFound,
        Unavailable => Outcome.Unavailable,
        InvalidArgument => Outcome.Refused,
        _ => Outcome.Failed,
    };

    private static string Text(byte* why)
    {
        var n = 0;
        while (n < WhyCapacity && why[n] != 0) n++;
        return n == 0 ? "" : System.Text.Encoding.UTF8.GetString(why, n);
    }

    /// <summary>The resource's bytes without what data rules changed in them, every list they refer to inside them; of a
    /// resource with edits, its bytes without rules with every edit in.</summary>
    public static Outcome Read(ResourceId id, out byte[]? bytes, out string why)
    {
        bytes = null;
        why = "";
        var t = T;
        if (t == null) return Outcome.Unavailable;
        var k = ResourceStore.MakeKey(id);
        var w = stackalloc byte[WhyCapacity];
        w[0] = 0;
        nuint n = 0;
        var rc = t->Read(&k, null, 0, &n, w, WhyCapacity);
        for (var attempt = 0; rc == BufferTooSmall && attempt < 3; attempt++)
        {
            if (n > int.MaxValue / 2)
            {
                why = $"kiln.content gives {n} bytes for it";
                return Outcome.Failed;
            }
            var buffer = new byte[(int)n];
            fixed (byte* p = buffer) rc = t->Read(&k, p, (nuint)buffer.Length, &n, w, WhyCapacity);
            if (rc == Ok && n <= (nuint)buffer.Length) bytes = n == (nuint)buffer.Length ? buffer : buffer.AsSpan(0, (int)n).ToArray();
        }
        if (rc == Ok && bytes == null) bytes = [];
        why = Text(w);
        return Of(rc);
    }

    /// <summary>What the resource serves now (data rules' values and edits in), every list it refers to outside its own bytes
    /// brought behind them and its offset corrected. Leaf locks only on the native side.</summary>
    public static Outcome Copy(ResourceId id, int sizeHint, out byte[]? bytes, out string why)
    {
        bytes = null;
        why = "";
        var t = T;
        if (t == null || t->Copy == null) return Outcome.Unavailable;
        var k = ResourceStore.MakeKey(id);
        var w = stackalloc byte[WhyCapacity];
        w[0] = 0;
        var initial = Math.Min(Math.Max(Math.Max(sizeHint, 0) + 4096, 4096), int.MaxValue / 2);
        var buffer = GC.AllocateUninitializedArray<byte>(initial);
        nuint n = 0;
        int rc;
        fixed (byte* p = buffer) rc = t->Copy(&k, p, (nuint)buffer.Length, &n, w, WhyCapacity);
        for (var attempt = 0; rc == BufferTooSmall && attempt < 3; attempt++)
        {
            if (n > int.MaxValue / 2)
            {
                why = $"kiln.content gives {n} bytes for it";
                return Outcome.Failed;
            }
            buffer = GC.AllocateUninitializedArray<byte>((int)n);
            fixed (byte* p = buffer) rc = t->Copy(&k, p, (nuint)buffer.Length, &n, w, WhyCapacity);
        }
        if (rc == Ok)
        {
            if (n > (nuint)buffer.Length)
            {
                why = $"kiln.content gives {n} bytes for a {buffer.Length}-byte buffer";
                return Outcome.Failed;
            }
            bytes = n == 0 ? [] : n == (nuint)buffer.Length ? buffer : buffer.AsSpan(0, (int)n).ToArray();
        }
        why = Text(w);
        return Of(rc);
    }

    /// <summary>Serves <paramref name="original"/> (what <see cref="Read"/> gave) with <paramref name="edits"/> in and the data
    /// rules' current values, for <paramref name="owner"/>; kiln.content keeps following the rules until <see cref="Remove"/>.
    /// Every edit of the resource each time; an edit's Id is its own number (an edit with an Id seen before keeps its place
    /// before or during the world).</summary>
    public static Outcome Put(ulong owner, ResourceId id, byte[] original, IReadOnlyList<(long Id, int Offset, byte[] Bytes)> edits, out string why)
    {
        why = "";
        var t = T;
        if (t == null) return Outcome.Unavailable;
        var k = ResourceStore.MakeKey(id);
        var w = stackalloc byte[WhyCapacity];
        w[0] = 0;
        var pins = new GCHandle[edits.Count];
        var rows = new Edit[edits.Count];
        try
        {
            for (var i = 0; i < edits.Count; i++)
            {
                pins[i] = GCHandle.Alloc(edits[i].Bytes, GCHandleType.Pinned);
                rows[i] = new Edit
                {
                    Id = (ulong)edits[i].Id, Offset = (uint)edits[i].Offset, Size = (uint)edits[i].Bytes.Length,
                    Bytes = (byte*)pins[i].AddrOfPinnedObject(),
                };
            }
            int rc;
            fixed (byte* p = original)
            fixed (Edit* e = rows)
                rc = t->Put(owner, &k, p, (nuint)original.Length, e, (nuint)rows.Length, w, WhyCapacity);
            why = Text(w);
            return Of(rc);
        }
        finally
        {
            foreach (var pin in pins)
                if (pin.IsAllocated) pin.Free();
        }
    }

    /// <summary>kiln.content's store lock on this thread until the result is disposed (recursive; nothing without the table).
    /// Taken before Overrides' Gate on every path that may put through kiln.content (the lock order above).</summary>
    public static Held Hold()
    {
        var t = T;
        if (t == null) return default;
        t->Hold();
        return new Held(t);
    }

    /// <summary>True when kiln.content composes field edits here (the table is there): Overrides takes its store lock.</summary>
    public static bool Present => T != null;

    /// <summary>As <see cref="Hold"/> when the store lock is free or this thread holds it; false at once when another thread
    /// holds it (<paramref name="held"/> holds nothing then). True without the table (nothing to hold).</summary>
    public static bool TryHold(out Held held)
    {
        held = default;
        var t = T;
        if (t == null) return true;
        if (t->TryHold() == 0) return false;
        held = new Held(t);
        return true;
    }

    /// <summary>This thread holds kiln.content's store lock: its code runs a pack section's (a mod's) under it, or a hold.</summary>
    public static bool HeldHere()
    {
        var t = T;
        return t != null && t->HeldHere() != 0;
    }

    /// <summary>A <see cref="Hold"/>: Dispose lets the store lock go, on the thread that took it. Dispose it once (a using).</summary>
    internal readonly struct Held : IDisposable
    {
        private readonly Table* _table;
        public Held(Table* table) => _table = table;

        public void Dispose()
        {
            if (_table != null) _table->Release();
        }
    }

    /// <summary><paramref name="owner"/> holds no edit of the resource any more. While a world runs and the rules lie on a block
    /// kiln.content put, the resource keeps them until that world ends. <paramref name="forget"/>: the record goes now (the
    /// resource's mod registered it again).</summary>
    public static Outcome Remove(ulong owner, ResourceId id, bool forget)
    {
        var t = T;
        if (t == null) return Outcome.Unavailable;
        var k = ResourceStore.MakeKey(id);
        return Of(t->Remove(owner, &k, forget ? Forget : 0));
    }
}
