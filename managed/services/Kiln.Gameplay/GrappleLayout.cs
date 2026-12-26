// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Runtime.InteropServices;

namespace Kiln;

// Resolve each leaf by name and width. No mod or network data selects a slot.
// The same description is checked against both executable catalogs in the tests.
internal sealed class GrappleLayout
{
    internal readonly record struct Shape(int Size, Func<string, (int Offset, int Width)> Field, Func<string, long> Value)
    {
        internal int At(string name, int width)
        {
            var (at, actual) = Field(name);
            if (width <= 0 || at < 0 || actual != width || at > Size - width)
                throw new InvalidOperationException($"Unexpected grapple field {name}");
            return at;
        }

        internal static Shape Of(string name)
        {
            var t = GameTypes.Find("keen::" + name) ?? throw new InvalidOperationException($"Missing {name}");
            return new(t.Size, n => t.Field(n) is { } f ? (f.Offset, f.Type.Size) : (-1, 0),
                n => t.EnumValues.Single(x => x.Name == n).Value);
        }
    }

    internal readonly int ShotSize, OfferSize, SelectedSize, Bars, Clock, Travel;
    internal readonly int Trigger, State, Anchor, ShotType, Enemy, Position;
    internal readonly byte Enter, Update, Exit, Invalid, PullSelf;
    private readonly int _best, _size, _offerType, _offerId, _priority, _transform;
    private readonly int _point, _rotation, _scale, _target, _root, _id, _counter, _flags, _hook, _fallback, _held, _stride;
    private readonly byte _still;

    internal GrappleLayout(Func<string, Shape> find)
    {
        var shot = find("ecs::HookShot");
        ShotSize = shot.Size;
        Trigger = shot.At("triggerAnchorEntityId", sizeof(uint));
        Anchor = shot.At("anchorEntityId", sizeof(uint));
        State = shot.At("hookShotState", sizeof(byte));
        ShotType = shot.At("hookShotType", sizeof(byte));
        Enemy = shot.At("isEnemyHookAnchor", sizeof(byte));
        Position = shot.At("anchorPosition", Marshal.SizeOf<Fixed>());
        var state = find("ecs::HookShotState");
        Invalid = checked((byte)state.Value("Invalid"));
        Enter = checked((byte)state.Value("Enter"));
        Update = checked((byte)state.Value("Update"));
        Exit = checked((byte)state.Value("Exit"));
        PullSelf = checked((byte)find("ecs::HookShotType").Value("PullSelf"));
        Travel = find("ecs::TeleportCount").At("counter", sizeof(byte));
        Bars = find("ecs::SlotSelection").At("actionbarEntityIds", 2 * sizeof(uint));
        Clock = find("ecs::PlayerInput").At("serverTime", sizeof(long));

        var transform = find("WorldTransform");
        _point = transform.At("position", Marshal.SizeOf<Fixed>());
        _rotation = transform.At("orientation", Marshal.SizeOf<Quaternion>());
        _scale = transform.At("scale", Marshal.SizeOf<Vector3>());
        var aiming = find("ecs::HookShotTargeting");
        var offer = find("ecs::HookShotInteractionOffer");
        OfferSize = aiming.Size;
        _size = offer.Size;
        _best = aiming.At("bestInteractionOffer", _size);
        _offerType = offer.At("hookShotType", sizeof(byte));
        _offerId = offer.At("hookEntityId", sizeof(uint));
        _priority = offer.At("hasPriority", sizeof(byte));
        _transform = offer.At("targetTransform", transform.Size);

        var targets = find("ecs::SelectedTargets");
        var kinds = find("ecs::TargetType");
        var info = find("ecs::TargetInfo");
        SelectedSize = targets.Size;
        _stride = info.Size;
        _target = info.At("targetTransform", transform.Size);
        _root = info.At("targetRootEntityId", sizeof(uint));
        _id = info.At("targetEntityId", sizeof(uint));
        _counter = info.At("changeCounter", sizeof(ushort));
        _flags = info.At("flags", sizeof(byte));
        var flags = find("ecs::LockedTargetFlags");
        _still = checked((byte)(1 << (int)flags.Value("Static") | 1 << (int)flags.Value("Updated")));
        int Slot(string name)
        {
            var count = kinds.Value("Count");
            var index = kinds.Value(name);
            if (index < 0 || index >= count) throw new InvalidOperationException(name);
            var start = targets.At("targets", checked((int)count * _stride));
            return checked(start + (int)index * _stride);
        }
        _hook = Slot("Hook");
        _fallback = Slot("HookFallback");
        _held = Slot("HookAttached");
    }

    private const double Units = 4294967296d; // signed 32.32 metres, like WorldPosition
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Fixed(long X, long Y, long Z)
    {
        internal Fixed(WorldPosition p) : this((long)(p.X * Units), (long)(p.Y * Units), (long)(p.Z * Units)) { }
    }

    internal static uint Id(ReadOnlySpan<byte> bytes, int offset) => MemoryMarshal.Read<uint>(bytes[offset..]);

    private void Place(Span<byte> transform, WorldPosition point)
    {
        MemoryMarshal.Write(transform[_point..], new Fixed(point));
        MemoryMarshal.Write(transform[_rotation..], Quaternion.Identity);
        MemoryMarshal.Write(transform[_scale..], Vector3.One);
    }

    internal bool Offer(Span<byte> aiming, Span<byte> targets, uint page, WorldPosition point)
    {
        var best = aiming.Slice(_best, _size);
        var hook = targets.Slice(_hook, _stride);
        if (page == 0 || Id(best, _offerId) != 0 || Id(hook, _id) != 0 || Id(targets, _fallback + _id) != 0)
            return false; // a stock target always wins
        best.Clear();
        Place(best[_transform..], point);
        best[_offerType] = PullSelf;
        MemoryMarshal.Write(best[_offerId..], page);
        best[_priority] = 1;
        var next = unchecked((ushort)(MemoryMarshal.Read<ushort>(hook[_counter..]) + 1));
        hook.Clear();
        Place(hook[_target..], point);
        MemoryMarshal.Write(hook[_root..], page);
        MemoryMarshal.Write(hook[_id..], page);
        MemoryMarshal.Write(hook[_counter..], next);
        return true;
    }

    // The game names what a running line hangs on, for its rope, for the turn of the player and for other players. An inventory
    // page has no place in the world: without this the line would end nowhere. The game's program writes the page back whenever
    // it finds anything else there, so nothing of this outlives the line.
    internal void Show(Span<byte> targets, uint page, uint body, WorldPosition point)
    {
        var held = targets.Slice(_held, _stride);
        if (page == 0 || Id(held, _id) != page) return;
        Place(held[_target..], point);
        held[_flags] |= _still;  // both: the game leaves the place alone
        if (body != 0) MemoryMarshal.Write(held[_id..], body);
    }

    // Before the game's program compares it, or it would count a new target in every step.
    internal void Unshow(Span<byte> targets, uint page, uint body)
    {
        var held = targets.Slice(_held, _stride);
        if (page != 0 && body != 0 && Id(held, _id) == body) MemoryMarshal.Write(held[_id..], page);
    }

    // Only substitute the result of looking up a type on a real, matching game trigger.
    // Leave its item, time, action sequence, attack interruption and stamina checks alone.
    internal bool Take(Span<byte> shot, ReadOnlySpan<byte> aiming, uint page)
    {
        var best = aiming.Slice(_best, _size);
        if (page == 0 || shot[State] != Invalid || Id(shot, Trigger) != page ||
            Id(best, _offerId) != page || best[_offerType] != PullSelf) return false;
        MemoryMarshal.Write(shot[Anchor..], page);
        MemoryMarshal.Write(shot[Trigger..], 0u);
        shot[ShotType] = PullSelf;
        shot[Enemy] = 0;
        shot[State] = Enter;
        return true;
    }

    internal bool Matches(ReadOnlySpan<byte> shot, uint page) =>
        page != 0 && Id(shot, Anchor) == page && shot[ShotType] == PullSelf;

    internal bool Refresh(Span<byte> shot, uint page, WorldPosition? point)
    {
        if (shot[State] != Update || !Matches(shot, page)) return false;
        if (point is { } p) MemoryMarshal.Write(shot[Position..], new Fixed(p));
        else shot[State] = Exit; // the stock update runs Exit and releases the sequence
        return true;
    }
}
