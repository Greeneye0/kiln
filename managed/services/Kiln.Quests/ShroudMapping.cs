// SPDX-License-Identifier: MIT
// The knowledge and patch tables are from Greeneye0's Deshrouded 1.1.0 (root_knowledge.h,
// area_data.h, MIT, Copyright (c) 2026 Greeneye0). One patch has no knowledge, so no ShroudRoot.Id.
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe class ShroudMapping
{
    // Wire v1: keep this order. The game assigns knowledge ids and mapping ids independently.
    internal static readonly (uint Knowledge, uint Patch)[] Roots =
    [
        (0x7740B10C, 0xBD41BFF8),
        (0x38E8C5FF, 0xCD5AD928),
        (0xC83B6005, 0x96A7BD85),
        (0xDB2DC931, 0xD02DFE16),
        (0x024F06D9, 0x588FAEBF),
        (0x87DED9AF, 0x4E2C8A15),
        (0x357DD467, 0xFC64C5E7),
        (0xE95A1881, 0xC1F6F253),
        (0xD8CD2F65, 0xBC370CC6),
        (0x5C5DD206, 0xDF0F40EC),
        (0xEA2D5118, 0x4E634D00),
        (0x6FC8C221, 0x0FCE0C92),
        (0x7B3D64FD, 0x76B3CA2E),
        (0x68D95D0F, 0xA4D08F2E),
        (0x7CE91C0E, 0xE20A4B65),
        (0xC0DAA742, 0x3590DFB9),
        (0xC8DE45C9, 0x033DA8E4),
        (0xCC3C6154, 0x49A90173),
        (0xE5648A16, 0xE5D14543),
        (0x84B80EF5, 0x3C33F4F1),
        (0x7654D075, 0xDF0D8525),
        (0x6D31A7DB, 0x2399C3EB),
        (0xCA2EDB80, 0xABF0F83F),
        (0x5BEDBB6A, 0x5261952F),
        (0x9452A4C5, 0x033C10BF),
        (0xC84E8434, 0x941F1E5E),
        (0xA9155F77, 0x3AEFA4A6),
        (0x649FD895, 0xC8C55464),
        (0xB916774B, 0xCA4B478F),
        (0xC3FFE900, 0xCC13A078),
        (0xEC08D681, 0xC44A4AC3),
        (0xDC16A158, 0x97115B9C),
        (0x6F31EA8D, 0x6CF8F2CE),
        (0x94381BBF, 0x52730455),
        (0x4E955CFB, 0xC334EF8F),
        (0x314008B1, 0x03A8803C),
        (0x15C99F39, 0xC03D54CD),
        (0x65552840, 0x0C4CCB34),
        (0xA2F247FE, 0xF97774F1),
        (0x27AD2010, 0xC3CEE94C),
        (0x2AC79887, 0x65BA2AA5),
        (0x289C8EDD, 0x7E959D07),
        (0x7F0135B4, 0x266D1571),
        (0x6080BB9A, 0x5CA39706),
        (0x95C07490, 0x4D128E65),
        (0x395C3165, 0xAF49C1B2),
        (0x96003638, 0x11F05043),
        (0x4C6F49ED, 0x79FAF21E),
        (0xF9DE1CB3, 0x2CD0A2EF),
        (0xCC04EDD9, 0x08F31112),
        (0xAE50251A, 0x69E13B10),
        (0x70A52ED5, 0x0DC80FB2),
        (0x2404A9C4, 0xA011EC31),
        (0x5F65DB5B, 0xB2413306),
        (0x07C73BB6, 0xDF1DDA6D),
        (0x5DE5CF37, 0x26CDB740),
        (0x00EC3C3E, 0xF0F79D4D),
        (0x01165547, 0x4307214D),
        (0x90BCFC91, 0x194EEFB4),
        (0xFF394330, 0xE236BC95),
        (0x04EBD93A, 0x7EC306A2),
        (0x764EFC94, 0x10F14BE7),
        (0xC40473B5, 0x77EE0EB9),
        (0x849B5690, 0xE52A2578),
        (0x210664FD, 0x0D7DBE6B),
        (0xE2877408, 0xF53ABECF),
        (0xFD9382B2, 0x02E948F6),
        (0xE4056B9F, 0x4FA28FE3),
        (0x6534DC35, 0xC190B72E),
        (0x31B8C7FE, 0x8CDAEB0C),
        (0x77EAF0C9, 0x0E2B6A89),
        (0x4C61CC17, 0x6A90906E),
        (0xC27C2FE0, 0xD4567426),
        (0x8BD4FF61, 0x132113B4),
        (0xB27E37E0, 0x844222B0),
        (0xFFC50181, 0xCDE9A13D),
        (0x8503F8F0, 0xFEF9A3E3),
        (0x71812F9C, 0x8BEBCD4B),
    ];

    private static readonly Dictionary<uint, int> ByKnowledge =
        Roots.Select((pair, i) => (pair.Knowledge, i)).ToDictionary(pair => pair.Knowledge, pair => pair.i);

    internal static int Index(ShroudRoot root) => ByKnowledge.GetValueOrDefault(root.Destruction.Id, -1);

    [StructLayout(LayoutKind.Explicit)]
    private struct Table
    {
        [FieldOffset(0)] public ServiceHeader Header;
        [FieldOffset(240)] public delegate* unmanaged[Cdecl]<uint, uint, uint*, byte*, uint, byte*, int> Patches;
    }

    private static bool Ask(uint kind, uint session, uint* ids, byte* choices, int n, byte* game)
    {
        var t = Services.Get<Table>("kiln.queries", 1);
        return t != null && t->Header.Size >= sizeof(Table) && t->Patches != null &&
               t->Patches(kind, session, ids, choices, (uint)n, game) == 0;
    }

    internal static bool Read(uint session, ReadOnlySpan<uint> ids, Span<byte> game)
    {
        if (ids.Length == 0 || ids.Length > game.Length) return false;
        fixed (uint* p = ids)
        fixed (byte* g = game)
            return Ask(0, session, p, null, ids.Length, g);
    }

    internal static bool Replace(uint kind, uint session, ReadOnlySpan<byte> votes)
    {
        if (votes.Length > Roots.Length) return false;
        uint* ids = stackalloc uint[Roots.Length];
        byte* values = stackalloc byte[Roots.Length];
        int n = 0;
        for (int i = 0; i < votes.Length; ++i)
        {
            if (votes[i] == 0) continue;
            ids[n] = Roots[i].Patch;
            values[n++] = (byte)(votes[i] - 1);
        }
        return Ask(kind, session, ids, values, n, null);
    }
}
