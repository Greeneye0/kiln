// SPDX-License-Identifier: MIT
// Mirror of kiln.internal.saves.furniture v1 (native/services/saves/saves_furniture_internal.h; Kiln-internal, checked with
// layout_size), which kiln.saves hands Kiln.Saves (kiln_saves.h gate_table): furniture the game already has that holds items.
// Kiln.Blocks says which pieces and what they get; kiln.saves writes a filled one as one of the game's own storage boxes and
// makes it that piece again at a load.
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>A piece that holds items from now on: its template, the item that places it, and the parts it gets when it comes out of a save filled.</summary>
/// <param name="Setup">Which of <paramref name="Parts"/> is the inventory's, and <paramref name="SlotsAt"/> the byte of it that says how many slots.</param>
/// <param name="State">Which of them says whether it is empty, and <paramref name="EmptyAt"/> the byte of it that does.</param>
/// <param name="Title">The name the mod gives such a piece until a player does; null: none. A piece that holds nothing and has only this name is saved as the
/// game always saved it.</param>
internal sealed record SavedFurniture(Guid Template, uint Item, int Slots, IReadOnlyList<(uint Kind, byte[] Bytes)> Parts, int Setup, int SlotsAt, int State, int EmptyAt,
    string? Title = null);

/// <summary>How the saving of filled furniture stands: 0 nothing asked for yet, 1 on, 2 off.</summary>
internal readonly record struct SavedFurnitureStatus(uint State, ulong Boxed, ulong Returned, ulong Stayed, ulong Refused, ulong Kept);

internal static unsafe class SavesFurnitureNative
{
    public const string Name = "kiln.internal.saves.furniture";
    public const uint Version = 1;
    internal const string TooOld = "kiln.saves here is too old to keep what furniture holds";

    [StructLayout(LayoutKind.Sequential)]
    internal struct Part
    {
        public uint Kind, Size;
        public byte* Bytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Piece
    {
        public Guid Template;
        public uint Item, Slots, Setup, SlotsAt;
        public Part* Parts;
        public uint PartCount, State, EmptyAt, Reserved;
        public ulong Title;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Box
    {
        public Guid Template;
        public uint Slots;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Status
    {
        public uint Size, State;
        public ulong Boxed, Returned, Stayed, Refused, Kept;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Api
    {
        public ServiceHeader Header;
        public uint LayoutSize, Reserved;
        public delegate* unmanaged[Cdecl]<Piece*, uint, Box*, uint, int> Set;
        public delegate* unmanaged[Cdecl]<uint, uint, int> Track;
        public delegate* unmanaged[Cdecl]<Status*, int> ReadStatus;
        public delegate* unmanaged[Cdecl]<byte*, nuint, nuint> Why;
    }

    private static Api* Table()
    {
        if (SavesNative.T == null) return null;
        var a = (Api*)SavesNative.GateTable(Name, Version);
        return a != null && a->LayoutSize >= (uint)sizeof(Api) && a->Header.Size >= (uint)sizeof(Api) && a->Set != null && a->Track != null &&
            a->ReadStatus != null && a->Why != null ? a : null;
    }

    /// <summary>These pieces hold items from now on, and no others get to. Null: it counts. Else why no piece may be given storage. The world that is read after
    /// this has its boxes back as what they were; the boxes of one read before stay boxes until the next time.</summary>
    public static string? Set(IReadOnlyList<SavedFurniture> pieces, IReadOnlyList<(Guid Template, int Slots)> boxes)
    {
        var api = Table();
        if (api == null) return pieces.Count == 0 ? null : TooOld;
        var held = new List<GCHandle>();
        try
        {
            var all = new Piece[pieces.Count];
            for (var i = 0; i < all.Length; i++)
            {
                var p = pieces[i];
                var parts = GC.AllocateUninitializedArray<Part>(p.Parts.Count, pinned: true);
                held.Add(GCHandle.Alloc(parts));
                for (var k = 0; k < parts.Length; k++)
                {
                    var bytes = GCHandle.Alloc(p.Parts[k].Bytes, GCHandleType.Pinned);
                    held.Add(bytes);
                    parts[k] = new Part { Kind = p.Parts[k].Kind, Size = (uint)p.Parts[k].Bytes.Length, Bytes = (byte*)bytes.AddrOfPinnedObject() };
                }
                all[i] = new Piece
                {
                    Template = p.Template, Item = p.Item, Slots = (uint)p.Slots, Setup = (uint)p.Setup, SlotsAt = (uint)p.SlotsAt,
                    Parts = parts.Length > 0 ? (Part*)Marshal.UnsafeAddrOfPinnedArrayElement(parts, 0) : null, PartCount = (uint)parts.Length,
                    State = (uint)p.State, EmptyAt = (uint)p.EmptyAt, Title = NameId(p.Title),
                };
            }
            var with = boxes.Select(b => new Box { Template = b.Template, Slots = (uint)b.Slots }).ToArray();
            int rc;
            fixed (Piece* a = all)
            fixed (Box* b = with)
                rc = api->Set(a, (uint)all.Length, b, (uint)with.Length);
            return rc == 0 ? null : ReadWhy(api) is { Length: > 0 } why ? why : $"kiln.saves refused it (kiln error {rc})";
        }
        finally
        {
            foreach (var h in held) h.Free();
        }
    }

    /// <summary>A placed piece that has storage now: the game's undo leaves it while it holds something. False ends that (it left the world).</summary>
    public static bool Track(uint entity, bool on)
    {
        var api = Table();
        return api != null && api->Track(entity, on ? 1u : 0u) == 0;
    }

    public static SavedFurnitureStatus? Read()
    {
        var api = Table();
        if (api == null) return null;
        var s = new Status { Size = (uint)sizeof(Status) };
        return api->ReadStatus(&s) == 0 ? new SavedFurnitureStatus(s.State, s.Boxed, s.Returned, s.Stayed, s.Refused, s.Kept) : null;
    }

    /// <summary>Why it is off, or null.</summary>
    public static string? Off()
    {
        var api = Table();
        if (api == null) return TooOld;
        return Read() is { State: 2 } ? ReadWhy(api) is { Length: > 0 } why ? why : "kiln.saves can't keep what furniture holds here" : null;
    }

    /// <summary>A name as the game keeps it: the FNV-1a 64 of its UTF-8 text. 0: none.</summary>
    internal static ulong NameId(string? name)
    {
        if (string.IsNullOrEmpty(name)) return 0;
        var id = 0xcbf29ce484222325ul;
        foreach (var b in System.Text.Encoding.UTF8.GetBytes(name)) id = (id ^ b) * 0x100000001b3ul;
        return id;
    }

    private static string ReadWhy(Api* api)
    {
        var text = stackalloc byte[512];
        var n = (int)Math.Min(api->Why(text, 512), 512);
        return System.Text.Encoding.UTF8.GetString(text, n);
    }
}
