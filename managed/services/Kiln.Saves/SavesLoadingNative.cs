// SPDX-License-Identifier: MIT
// Mirror of kiln.internal.saves.loading v1 (native/services/saves/saves_loading_internal.h; Kiln-internal, checked with
// layout_size), which kiln.saves hands Kiln.Saves (kiln_saves.h gate_table): the window in which a world being loaded can
// still get what it needs before the game reads its placed things.
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe class SavesLoadingNative
{
    public const string Name = "kiln.internal.saves.loading";
    public const uint Version = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct Api
    {
        public ServiceHeader Header;
        public uint LayoutSize, Reserved;
        public delegate* unmanaged[Cdecl]<ulong, int> Begin;
        public delegate* unmanaged[Cdecl]<ulong, void> Done;
    }

    private static Api* Table()
    {
        if (SavesNative.T == null) return null;
        var a = (Api*)SavesNative.GateTable(Name, Version);
        return a != null && a->LayoutSize >= (uint)sizeof(Api) && a->Header.Size >= (uint)sizeof(Api) && a->Begin != null &&
            a->Done != null ? a : null;
    }

    /// <summary>Takes the LOADING event <paramref name="seq"/>. False: its load went on, or there is no such window; nothing
    /// may be added for that load.</summary>
    public static bool Begin(ulong seq)
    {
        var api = Table();
        return api != null && api->Begin(seq) != 0;
    }

    public static void Done(ulong seq)
    {
        var api = Table();
        if (api != null) api->Done(seq);
    }
}
