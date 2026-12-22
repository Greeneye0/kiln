// SPDX-License-Identifier: MIT
// ABI mirror of kiln.render's whole-character overlay tail (native/core/abi/services/kiln_render.h, 1.0, offsets
// 384..424). Probed by header size, so dedicated servers and older kiln-ui DLLs degrade cleanly.
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

internal static unsafe class VisualsOverlayNative
{
    // kiln-game-value: not a game value: Kiln's own kiln.render C ABI offsets (native/core/abi/services/kiln_render.h)
    public const uint TailOffset = 384;
    public const uint TableSize = 424;
    // kiln-game-value: not a game value: KILN_RENDER_OVERLAY_FADE (kiln_render.h)
    public const uint FlagFade = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct Layer
    {
        public uint Size;
        public uint Flags;
        public ulong Image;
        public uint Rgb;
        public float Opacity;
        public float Cover;
        public float Roughness;
        public float Tile;
        public float Softness;
        public float From;
        public float To;
        public ulong StartMs;
        public uint FadeMs;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct StatusData
    {
        public uint Size;
        public byte Available;
        public byte ShaderOn;
        public byte TapInstalled;
        public byte Staged;
        public uint Characters;
        public uint Applied;
        public uint Images;
        public uint Pages;
        public ulong Uploads;
        public uint Reason;
        public fixed byte Detail[156];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Tail
    {
        public delegate* unmanaged[Cdecl]<ulong, void*, nuint, ulong*, int> ImageCreate;
        public delegate* unmanaged[Cdecl]<ulong, ulong, int> ImageDestroy;
        public delegate* unmanaged[Cdecl]<ulong, uint, Layer*, uint, int> Set;
        public delegate* unmanaged[Cdecl]<ulong, int> ClearOwner;
        public delegate* unmanaged[Cdecl]<StatusData*, int> Status;
    }

    private static Lazy<nint> _renderTable = new(Lookup);

    private static nint Lookup() => (nint)Services.Get<ServiceHeader>(VisualsGlowNative.RenderService, 1);

    internal static void Reset() => Volatile.Write(ref _renderTable, new Lazy<nint>(Lookup));

    public static Tail* Table
    {
        get
        {
            var hdr = (ServiceHeader*)Volatile.Read(ref _renderTable).Value;
            if (hdr == null || hdr->Size < TableSize) return null;
            var tail = (Tail*)((byte*)hdr + TailOffset);
            return tail->ImageCreate != null && tail->ImageDestroy != null && tail->Set != null && tail->ClearOwner != null &&
                   tail->Status != null ? tail : null;
        }
    }

    public static bool TryStatus(out StatusData status)
    {
        status = new StatusData { Size = (uint)sizeof(StatusData) };
        var tail = Table;
        if (tail == null) return false;
        fixed (StatusData* p = &status)
            return tail->Status(p) == VisualsNative.Ok;
    }

    public static string DetailText(in StatusData status)
    {
        fixed (byte* p = status.Detail)
        {
            var len = 0;
            while (len < 156 && p[len] != 0) len++;
            return len == 0 ? string.Empty : Encoding.UTF8.GetString(p, len);
        }
    }
}
