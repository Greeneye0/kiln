// SPDX-License-Identifier: MIT
// ABI mirror of kiln.render's held-weapon mesh glow tail (native/core/abi/services/kiln_render.h, 0.2.0-dev.33.10,
// offsets 352..384). Probed cleanly by header size so dedicated servers and older kiln-ui DLLs degrade cleanly.
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

internal static unsafe class VisualsGlowNative
{
    public const string RenderService = "kiln.render";
    // kiln-game-value: not a game value: Kiln's own kiln.render C ABI offsets (native/core/abi/services/kiln_render.h)
    public const uint GlowTailOffset = 352;
    public const uint GlowTableSize = 384;

    [StructLayout(LayoutKind.Sequential)]
    public struct GlowEntry
    {
        public uint Size;
        public uint Entity;
        public uint Rgb;
        public float Intensity;
        public float PulseSpeed;
        public float PulseMinFactor;
        public uint Flags;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct GlowStatusData
    {
        public uint Size;
        public byte Available;
        public byte ShaderOn;
        public byte TapInstalled;
        public byte Staged;
        public uint ShadersPatched;
        public uint Targets;
        public uint Applied;
        public uint Reserved;
        public ulong Uploads;
        public ulong Marks;
        public fixed byte Detail[152];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct GlowTail
    {
        public delegate* unmanaged[Cdecl]<ulong, GlowEntry*, int> Set;
        public delegate* unmanaged[Cdecl]<ulong, uint, int> Clear;
        public delegate* unmanaged[Cdecl]<ulong, int> ClearOwner;
        public delegate* unmanaged[Cdecl]<GlowStatusData*, int> Status;
    }

    private static Lazy<nint> _renderTable = new(Lookup);

    private static nint Lookup() => (nint)Services.Get<ServiceHeader>(RenderService, 1);

    internal static void Reset() => Volatile.Write(ref _renderTable, new Lazy<nint>(Lookup));

    public static GlowTail* Tail
    {
        get
        {
            var hdr = (ServiceHeader*)Volatile.Read(ref _renderTable).Value;
            if (hdr == null || hdr->Size < GlowTableSize) return null;
            var tail = (GlowTail*)((byte*)hdr + GlowTailOffset);
            return tail->Set != null && tail->Clear != null && tail->ClearOwner != null && tail->Status != null ? tail : null;
        }
    }

    public static bool TryStatus(out GlowStatusData status)
    {
        status = new GlowStatusData { Size = (uint)sizeof(GlowStatusData) };
        var tail = Tail;
        if (tail == null) return false;
        fixed (GlowStatusData* p = &status)
            return tail->Status(p) == VisualsNative.Ok;
    }

    public static string DetailText(in GlowStatusData status)
    {
        fixed (byte* p = status.Detail)
        {
            var len = 0;
            while (len < 152 && p[len] != 0) len++;
            return len == 0 ? string.Empty : Encoding.UTF8.GetString(p, len);
        }
    }

    public static GlowEntry ToNative(uint entityId, in WeaponGlow glow) => new()
    {
        Size = (uint)sizeof(GlowEntry),
        Entity = entityId,
        Rgb = glow.Rgb24,
        Intensity = glow.Intensity,
        PulseSpeed = glow.PulseSpeed,
        PulseMinFactor = glow.PulseSpeed > 0f ? glow.PulseMinFactor : 1f,
        Flags = 0,
        Reserved = 0,
    };
}
