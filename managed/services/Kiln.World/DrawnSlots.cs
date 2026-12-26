// SPDX-License-Identifier: MIT
// native/services/world/drawn_slots.h: where the slots of a body are drawn on this screen. Vfx.ScreenSlotOf hands it to mods,
// GrappleLines puts the end of a line there.
using System.Numerics;
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe class ScreenSlotsNative
{
    internal const string Service = "kiln.internal.drawn_slots";
    internal const int Drawn = 0;

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    internal struct Answer
    {
        [FieldOffset(0)] public uint Size;
        [FieldOffset(4)] public int State;
        [FieldOffset(8)] public double X;
        [FieldOffset(16)] public double Y;
        [FieldOffset(24)] public double Z;
        [FieldOffset(32)] public Quaternion Turn;
        [FieldOffset(48)] public Vector3 Velocity;
        [FieldOffset(60)] public float Age;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<uint, uint, float*, Answer*, int> Read;
    }

    private static Table* Native
    {
        get
        {
            var table = (Table*)Backend.Current.Service(Service, 1);
            return table == null || table->Read == null ? null : table;
        }
    }

    internal static bool Here => Native != null;

    /// <summary>Any thread. False: this game or build has no such answers.</summary>
    internal static bool Read(EntityId body, uint slot, Vector3 offset, out Answer answer)
    {
        answer = default;
        var table = Native;
        if (table == null) return false;
        Answer a = new() { Size = (uint)sizeof(Answer) };
        if (table->Read(body.Value, slot, (float*)&offset, &a) != 0) return false;
        answer = a;
        return true;
    }
}
