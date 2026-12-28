// SPDX-License-Identifier: MIT
// kiln.visuals' call for the figure in the game's character preview (KilnVisualsFigureApi, kiln_visuals.h; since 0.2.0-dev.33.42).
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe class CharacterEditorPartsNative
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Part
    {
        internal uint Slot, Item;
    }

    /// <summary>KilnVisualsFigure (40 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct Figure
    {
        internal uint Size, Kind, Flags, Entity, List, SaveSlot, Count, Reserved;
        internal Part* Parts;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        internal VisualsNative.TablePlaced Placed;
        private nint _wings;  // 1.0's row: not in this release
        internal delegate* unmanaged[Cdecl]<ulong, Figure*, uint*, int> Figure;
    }

    // kiln-game-value: not a game value: Kiln's own KILN_VISUALS_FIGURE_* (kiln_visuals.h)
    private const uint KindNone = 0, KindEditor = 1, KindOwn = 2, FlagRows = 1, Barber = 0xffffffff;

    private static readonly object Gate = new();
    private static ulong _owner;
    private static bool _listed;

    /// <summary>The table, or null when kiln.visuals is missing or older.</summary>
    internal static Table* T
    {
        get
        {
            var t = VisualsNative.T;
            return t != null && t->Header.Version >= 2 && t->Header.Size >= (uint)sizeof(Table) && ((Table*)t)->Figure != null ? (Table*)t : null;
        }
    }

    /// <summary>Puts <paramref name="parts"/> on the figure. False: native didn't take them. <paramref name="left"/>: something
    /// of the last ones is still on a figure the game hasn't updated since; ask again.</summary>
    internal static bool Show(FigureParts parts, out bool left)
    {
        left = false;
        var t = T;
        if (t == null) return parts.IsGame;
        lock (Gate)
        {
            if (_owner == 0) _owner = Backend.Current.OwnerCreate("kiln.visuals.preview_parts");
            // The list first: the figure never wears one that isn't there yet.
            if (parts.Draw is not null)
            {
                if (BodyPartNative.WriteCode(CharacterEditorParts.ListId, parts.Draw) != VisualsNative.Ok) return false;
                _listed = true;
            }
            uint still = 0;
            var rows = new Part[parts.Items.Length];
            for (var i = 0; i < rows.Length; i++) rows[i] = new Part { Slot = parts.Items[i].Slot, Item = parts.Items[i].Item };
            int code;
            fixed (Part* p = rows)
            {
                var figure = new Figure
                {
                    Size = (uint)sizeof(Figure), Kind = parts.IsGame ? KindNone : parts.Own.IsNone ? KindEditor : KindOwn,
                    Flags = parts.Own.IsNone ? FlagRows : 0, Entity = parts.Own.Value,
                    List = parts.Own.IsNone ? parts.Draw is null ? 0 : CharacterEditorParts.ListId : parts.Own.Value,
                    SaveSlot = parts.SaveSlot ?? Barber, Count = (uint)rows.Length, Parts = p,
                };
                code = t->Figure(_owner, &figure, &still);
            }
            if (_listed && (parts.Draw is null || code != VisualsNative.Ok))
            {
                BodyPartNative.WriteCode(CharacterEditorParts.ListId, null);
                _listed = false;
            }
            left = still != 0;
            return code == VisualsNative.Ok;
        }
    }
}
