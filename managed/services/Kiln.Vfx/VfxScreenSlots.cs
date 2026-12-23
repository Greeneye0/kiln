// SPDX-License-Identifier: MIT
// Where a slot of a body is drawn on this screen (docs/kiln/modding/vfx.md, "Where a joint is drawn"). kiln.world copies the
// slots of the bodies asked about at the start of each client step (native: drawn_slots.h); an ask reads the copies.
using System.Numerics;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>What <see cref="Vfx.ScreenSlotOf"/> found. Since 0.2.0-dev.33.28.</summary>
public enum ScreenSlotState
{
    /// <summary>The answer is there.</summary>
    Drawn = 0,
    /// <summary>Nobody asked about this body lately, so there is nothing to answer from yet: ask again on the next frame.</summary>
    Waiting = 1,
    /// <summary>This screen doesn't draw the body: it is out of range, gone, or has no animated skeleton.</summary>
    NotOnScreen = 2,
    /// <summary>The body is drawn, but its rig puts no joint in this slot (or this game has no such slot).</summary>
    NoSuchSlot = 3,
    /// <summary>Not a game client, or this game build or Kiln can't read where slots are (kiln.log says why). A late call of a
    /// mod that has unloaded gets it too.</summary>
    Unavailable = 4,
}

/// <summary>A slot of a body, or a point beside it, as this screen last drew it (<see cref="Vfx.ScreenSlotOf"/>).
/// Since 0.2.0-dev.33.28.</summary>
public readonly record struct ScreenSlot
{
    /// <summary>Where it is in the world.</summary>
    public WorldPosition Position { get; init; }

    /// <summary>The joint's turn in the world, without any scale: its right is +X, its up +Y, its forward +Z.</summary>
    public Quaternion Rotation { get; init; }

    /// <summary>Metres a second the point moved over the last tenth of a second or less, the body's own way and its animation
    /// together. Zero on the first frame it is seen, and right after it was put somewhere else (a teleport).</summary>
    public Vector3 Velocity { get; init; }

    /// <summary>How long ago the picture this comes from was taken: the last frame, so a few milliseconds.</summary>
    public TimeSpan Age { get; init; }

    /// <summary>The joint's right axis in the world (unit).</summary>
    public Vector3 Right => Vector3.Transform(Vector3.UnitX, Rotation);

    /// <summary>The joint's up axis in the world (unit).</summary>
    public Vector3 Up => Vector3.Transform(Vector3.UnitY, Rotation);

    /// <summary>The joint's forward axis in the world (unit).</summary>
    public Vector3 Forward => Vector3.Transform(Vector3.UnitZ, Rotation);
}

// native/services/world/drawn_slots.h
internal static unsafe class ScreenSlotsNative
{
    internal const string Service = "kiln.internal.drawn_slots";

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
}

public static unsafe partial class Vfx
{
    /// <summary>Where a slot of a body is drawn on this screen, and how fast it goes: for what a mod draws or plays there
    /// itself, such as hoof dust only where a hoof is low, or a trail at a wingtip with the wingtip's own speed. (To have an
    /// effect follow a slot, <see cref="PlayOn"/> does it.) Cheap enough for some twenty points in every frame. Kiln watches a
    /// body from the first call for it on: that call answers <see cref="ScreenSlotState.Waiting"/>, the next frame's has the
    /// answer. A body nobody asked about for 2 seconds is no longer watched; 64 bodies are watched at once, and one more takes
    /// the place of the one asked about longest ago. Since 0.2.0-dev.33.28.</summary>
    /// <param name="body">The creature or player, by the id this client knows it by.</param>
    /// <param name="slot">The slot.</param>
    /// <param name="state">Why there is an answer or none.</param>
    /// <param name="offset">A point beside the joint, in metres along its right, up and forward at body scale 1: a scaled body's
    /// point is scaled with it (<see cref="ScreenSlot"/> itself carries no scale).</param>
    /// <returns>Null unless <paramref name="state"/> is <see cref="ScreenSlotState.Drawn"/>.</returns>
    [ClientOnly]
    [AnyThread]
    public static ScreenSlot? ScreenSlotOf(EntityId body, Slot slot, out ScreenSlotState state, Vector3 offset = default)
    {
        state = ScreenSlotState.Unavailable;
        if (!VfxCore.ReadsFor("Vfx.ScreenSlotOf")) return null;  // a late call: a gone mod's ask would keep the body watched
        var table = (ScreenSlotsNative.Table*)Backend.Current.Service(ScreenSlotsNative.Service, 1);
        if (table == null || table->Read == null) return null;
        if (body.IsNone)
        {
            state = ScreenSlotState.NotOnScreen;
            return null;
        }
        if (!VfxSlots.TryNative(slot, out var number, out _))
        {
            state = ScreenSlotState.NoSuchSlot;
            return null;
        }
        if (!float.IsFinite(offset.X) || !float.IsFinite(offset.Y) || !float.IsFinite(offset.Z))
            throw new ArgumentException("an offset is three finite numbers", nameof(offset));
        ScreenSlotsNative.Answer a = new() { Size = (uint)sizeof(ScreenSlotsNative.Answer) };
        if (table->Read(body.Value, number, (float*)&offset, &a) != 0) return null;
        state = (ScreenSlotState)a.State;
        if (state != ScreenSlotState.Drawn) return null;
        return new ScreenSlot
        {
            Position = new WorldPosition(a.X, a.Y, a.Z),
            Rotation = a.Turn,
            Velocity = a.Velocity,
            Age = TimeSpan.FromSeconds(a.Age),
        };
    }
}
