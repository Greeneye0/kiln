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

        // For what a build may lack: -1 then, and also when it is something else there.
        internal int Maybe(string name, int width)
        {
            var (at, actual) = Field(name);
            return at >= 0 && actual == width && at <= Size - width ? at : -1;
        }

        internal static Shape Of(string name)
        {
            var t = GameTypes.Find("keen::" + name) ?? throw new InvalidOperationException($"Missing {name}");
            return new(t.Size, n => t.Field(n) is { } f ? (f.Offset, f.Type.Size) : (-1, 0),
                n => t.EnumValues.Single(x => x.Name == n).Value);
        }
    }

    internal readonly int ShotSize, OfferSize, SelectedSize, Bars, Clock, Travel;
    internal readonly int Trigger, State, Anchor, ShotType, Enemy, Position, Curve, Feet;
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
        Curve = shot.Maybe("hookPullUseTrajectoryCurve", sizeof(bool));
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
        Feet = find("ecs::CurrentTransform").Maybe("transform", transform.Size);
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

    // How much of the player's CurrentTransform is read for their place.
    internal int FeetSize => Feet + _point + Marshal.SizeOf<Fixed>();
    internal WorldPosition FeetOf(ReadOnlySpan<byte> transform)
    {
        var p = MemoryMarshal.Read<Fixed>(transform[(Feet + _point)..]);
        return new(p.X / Units, p.Y / Units, p.Z / Units);
    }

    private void Place(Span<byte> transform, WorldPosition point)
    {
        MemoryMarshal.Write(transform[_point..], new Fixed(point));
        MemoryMarshal.Write(transform[_rotation..], Quaternion.Identity);
        MemoryMarshal.Write(transform[_scale..], Vector3.One);
    }

    // While the button is down the game doesn't choose anew: it goes on with its choice of the step before, and in the step of a
    // throw that is the offer made here. So an offer with this player's own page is ours, and only its place is new.
    internal bool Offer(Span<byte> aiming, Span<byte> targets, uint page, WorldPosition point)
    {
        var best = aiming.Slice(_best, _size);
        var hook = targets.Slice(_hook, _stride);
        bool Theirs(uint id) => id != 0 && id != page;
        if (page == 0 || Theirs(Id(best, _offerId)) || Theirs(Id(hook, _id)) || Theirs(Id(targets, _fallback + _id)))
            return false; // a stock target always wins
        best.Clear();
        Place(best[_transform..], point);
        best[_offerType] = PullSelf;
        MemoryMarshal.Write(best[_offerId..], page);
        best[_priority] = 1;
        if (Id(hook, _id) != page) Aim(hook, page);
        Place(hook[_target..], point);
        return true;
    }

    // The point is gone, but the button is down and the game goes on with our offer: it must not stay as something to throw at.
    // Leaves what the game leaves when it finds nothing.
    internal void Withdraw(Span<byte> aiming, Span<byte> targets, uint page)
    {
        if (page == 0) return;
        var best = aiming.Slice(_best, _size);
        if (Id(best, _offerId) == page)
        {
            best.Clear();
            Place(best[_transform..], default);
        }
        foreach (var slot in (ReadOnlySpan<int>)[_hook, _fallback])
        {
            var target = targets.Slice(slot, _stride);
            if (Id(target, _id) != page) continue;
            Aim(target, 0);
            Place(target[_target..], default);
        }
    }

    // Another target than before: the game counts those.
    private void Aim(Span<byte> target, uint id)
    {
        var next = unchecked((ushort)(MemoryMarshal.Read<ushort>(target[_counter..]) + 1));
        target.Clear();
        MemoryMarshal.Write(target[_root..], id);
        MemoryMarshal.Write(target[_id..], id);
        MemoryMarshal.Write(target[_counter..], next);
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

    // The game's curve hangs between the place of the throw and the point. When a fast point swings that line round, the way along
    // it turns over within a step, and the game lets go because the player no longer goes along it. Straight at the point there is
    // nothing to turn over. The game chooses between the two during the first 0.3 s of a pull and only reads its choice after
    // that, in every step: so this also works for a body that takes off with somebody on the line.
    internal bool Refresh(Span<byte> shot, uint page, WorldPosition? point, bool straight = false)
    {
        if (shot[State] != Update || !Matches(shot, page)) return false;
        if (point is { } p)
        {
            MemoryMarshal.Write(shot[Position..], new Fixed(p));
            if (straight && Curve >= 0) shot[Curve] = 0;
        }
        else shot[State] = Exit; // the stock update runs Exit and releases the sequence
        return true;
    }
}
