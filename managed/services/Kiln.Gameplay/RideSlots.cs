// SPDX-License-Identifier: MIT
// A rider who goes with a slot of the mount's body (since 0.2.0-dev.33.28). The rider stays attached to the mount's root: that
// relation reaches every client, and protection, recovery and flight know it. What the slot does to the rider since the mount
// was at rest goes on top of their place, here on the server in steps, and on each screen in every frame
// (native/services/world/rider_seat.h has the same sum).
using System.Numerics;

namespace Kiln;

/// <summary>A slot of the mount's body that carries the rider along: its back when it leans, its body between the wings. For
/// <see cref="RideSeat.Slot"/> and <see cref="RideSeats.SetSlot"/>. Since 0.2.0-dev.33.28.</summary>
/// <param name="Name">The game's name of the slot, as in the body's <c>slots</c>: <c>Generic00</c>, <c>Chest</c>. The body's
/// animation graph says which joint that is.</param>
public readonly record struct RideSlot(string Name)
{
    /// <summary>Where the slot is on the mount's root while the mount stands at rest (<see cref="RideSeats.SlotPlace"/> reads
    /// it). The rider's offset is then their place on a mount at rest, as on a seat without a slot, and only what moves the slot
    /// away from here moves them. Null: the offset is one in the slot's own frame, along the joint's axes.</summary>
    public AttachmentOffset? Rest { get; init; }
}

/// <summary>Sums of places: a position in metres and a unit quaternion.</summary>
internal static class RidePlaces
{
    internal static readonly AttachmentOffset Root = new(Vector3.Zero, Quaternion.Identity);

    /// <summary><paramref name="b"/> in the frame of <paramref name="a"/>, seen from outside.</summary>
    internal static AttachmentOffset Compose(AttachmentOffset a, AttachmentOffset b) =>
        new(a.Position + Vector3.Transform(b.Position, a.Orientation), Quaternion.Normalize(a.Orientation * b.Orientation));

    internal static AttachmentOffset Inverse(AttachmentOffset p)
    {
        var back = Quaternion.Conjugate(p.Orientation);
        return new(Vector3.Transform(-p.Position, back), back);
    }

    internal static AttachmentOffset Between(AttachmentOffset a, AttachmentOffset b, float part) =>
        new(Vector3.Lerp(a.Position, b.Position, part), Quaternion.Normalize(Quaternion.Slerp(a.Orientation, b.Orientation, part)));

    /// <summary>Half a centimetre and half a degree: no update of the attachment is worth less.</summary>
    internal static bool Near(AttachmentOffset a, AttachmentOffset b) =>
        Vector3.Distance(a.Position, b.Position) <= 0.005f &&
        Math.Abs(Quaternion.Dot(a.Orientation, b.Orientation)) >= 0.99999f;  // cos of a quarter of a degree

    /// <summary>A joint's place from the four columns of the game's matrix, which are in the world's axes, on a body that is
    /// turned by <paramref name="body"/>. Null: no turn (flat or mirrored axes), or no number.</summary>
    internal static AttachmentOffset? OfColumns(ReadOnlySpan<Vector3> columns, Quaternion body)
    {
        var back = Quaternion.Conjugate(Quaternion.Normalize(body));
        var (x, y, z) = (Vector3.Transform(columns[0], back), Vector3.Transform(columns[1], back), Vector3.Transform(columns[2], back));
        x = Vector3.Normalize(x);  // the joint's own scale and the body's don't belong in a turn
        y = Vector3.Normalize(y - Vector3.Dot(x, y) * x);
        var third = Vector3.Cross(x, y);
        if (!(Vector3.Dot(third, z) > 0)) return null;
        var turn = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(new Matrix4x4(
            x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, third.X, third.Y, third.Z, 0, 0, 0, 0, 1)));
        var place = new AttachmentOffset(Vector3.Transform(columns[3], back), turn);
        return RideSeats.ValidateOffset(place) ? place : null;
    }
}

/// <summary>The slots of a body in the server world (keen::ecs::ServerAnimationGraphSlotComponent).</summary>
internal static class BodySlots
{
    internal const byte None = 255, Over = 254;  // kiln-game-value: not a game value: the message's own "no slot" and "the ride is over" (rider_seat.h)
    private const string Component = "ServerAnimationGraphSlotComponent";

    /// <summary>Where the component keeps what is read here, by the running build's own reflection.</summary>
    internal sealed record Layout(int Mask, int Slots, int Stride, int Count, int X, int Y, int Z, int W, IReadOnlyDictionary<string, byte> Numbers)
    {
        internal static Layout? Read(Func<string, GameType?> find)
        {
            if (find("keen::ecs::" + Component) is not { Kind: GameTypeKind.Struct } component ||
                component.Field("slotsInitialized") is not { Type.Size: 8 } mask ||
                component.Field("localSlots") is not { } slots || slots.Type.Resolved is not { Kind: GameTypeKind.StaticArray, ArrayLength: > 0 and <= 64 } array ||
                array.Inner?.Resolved is not { } matrix || Column(matrix, "x") is not { } x || Column(matrix, "y") is not { } y ||
                Column(matrix, "z") is not { } z || Column(matrix, "w") is not { } w || find("keen::AttachmentSlot") is not { Kind: GameTypeKind.Enum } names) return null;
            Dictionary<string, byte> numbers = new(StringComparer.Ordinal);
            foreach (var (name, value) in names.EnumValues)
                if (value >= 0 && value < array.ArrayLength && !numbers.TryAdd(name, (byte)value)) return null;
            return numbers.Count == 0 ? null
                : new(mask.Offset, slots.Offset, matrix.Size, array.ArrayLength, x, y, z, w, numbers);

            static int? Column(GameType matrix, string name) => matrix.Field(name) is { Type.Size: 12 } column ? column.Offset : null;
        }
    }

    private static Layout? _layout;
    internal static Layout? ForTests;
    internal static Func<EntityId, byte, AttachmentOffset?>? PlaceForTests;

    private static Layout? Known => ForTests ?? (_layout ??= GameTypes.Available ? Layout.Read(GameTypes.Find) : null);

    /// <summary>The running build's slots are understood.</summary>
    internal static bool Readable => Known is not null;

    /// <summary>The running server's number of a slot, or null when the game has none of that name.</summary>
    internal static byte? Number(string? name) => name is not null && Known is { } known && known.Numbers.TryGetValue(name, out var number) ? number : null;

    /// <summary>Where a slot is on its body's root now, in metres (the body's scale is in them). Null: the body has no such
    /// slot, or its graph hasn't placed it yet.</summary>
    internal static AttachmentOffset? Place(EntityId body, byte slot)
    {
        if (PlaceForTests is { } test) return test(body, slot);
        if (Known is not { } at || slot >= at.Count || !World.Available) return null;
        Span<byte> mask = stackalloc byte[8], columns = stackalloc byte[48];
        if (!World.TryReadAt(body, Component, at.Mask, mask) || (BitConverter.ToUInt64(mask) >> slot & 1) == 0) return null;
        var matrix = at.Slots + slot * at.Stride;
        for (var i = 0; i < 4; i++)
            if (!World.TryReadAt(body, Component, matrix + i switch { 0 => at.X, 1 => at.Y, 2 => at.Z, _ => at.W }, columns.Slice(i * 12, 12)))
                return null;
        // The game works the slots out from the body's transform at the end of the same step, so the two belong together.
        return World.Transform(body) is { } transform
            ? RidePlaces.OfColumns(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Vector3>(columns), transform.Rotation) : null;
    }
}

/// <summary>What a slot does to one rider: the way from their place on a mount at rest to the one the server gives them.</summary>
internal sealed class SlotFollow(Func<byte, AttachmentOffset?> place)
{
    private AttachmentOffset _rest = RidePlaces.Root;
    // What the slot did to the rider: before the last change, and last. A slot that can't be read keeps the last.
    private AttachmentOffset _was = RidePlaces.Root, _is = RidePlaces.Root;
    private AttachmentOffset _slotIs = RidePlaces.Root;
    private double _passed, _over;

    internal RideSlot? Slot { get; private set; }
    internal byte Number { get; private set; } = BodySlots.None;
    internal AttachmentOffset Rest => _rest;
    /// <summary>Seconds left of the change to this slot.</summary>
    internal double Left => Math.Max(0, _over - _passed);
    /// <summary>No slot, and nothing left of the last one.</summary>
    internal bool Rests => Slot is null && Left <= 0;
    /// <summary>The slot can be read now, or there is none.</summary>
    internal bool Ready => Slot is null || place(Number) is not null;

    internal void Set(RideSlot? slot, byte number, double over)
    {
        _was = _is;
        Slot = slot;
        Number = slot is null ? BodySlots.None : number;
        _rest = slot?.Rest ?? RidePlaces.Root;
        _slotIs = slot is null ? RidePlaces.Root : _is;
        (_passed, _over) = (0, over);
    }

    internal void Pass(double seconds) => _passed = Math.Min(_over, _passed + Math.Max(0, seconds));

    /// <summary>Where the server puts a rider whose place on a mount at rest is <paramref name="at"/>, now.</summary>
    internal AttachmentOffset Put(AttachmentOffset at)
    {
        if (Rests)
        {
            _is = RidePlaces.Root;
            return at;
        }
        if (Slot is not null && place(Number) is { } now) _slotIs = RidePlaces.Compose(now, RidePlaces.Inverse(_rest));
        _is = _slotIs;
        var put = RidePlaces.Compose(_slotIs, at);
        if (Left > 0)
        {
            put = RidePlaces.Between(RidePlaces.Compose(_was, at), put, (float)(_passed / _over));
            _is = RidePlaces.Compose(put, RidePlaces.Inverse(at));
        }
        return put;
    }

    /// <summary>The other way round: the place on a mount at rest of a rider who is at <paramref name="put"/>.</summary>
    internal AttachmentOffset Back(AttachmentOffset put) => Rests ? put : RidePlaces.Compose(RidePlaces.Inverse(_is), put);
}

/// <summary>A ride's attachment as <see cref="RideSeatCoordinator"/> sees it: in places on a mount at rest. Without a slot it is
/// the attachment itself.</summary>
internal sealed class SlotSeat : IRideAttachment
{
    private const int GivenUp = 30;  // steps, as the coordinator's own moves
    private readonly IRideAttachment _seat;
    private readonly SlotFollow _follow;
    private readonly AttachmentOffset _start;
    // The confirmed place and what the server made of it; null while no slot has a hand in it. And the same on its way.
    private (AttachmentOffset Place, AttachmentOffset Put)? _there, _sent;
    private int _steps;

    internal SlotSeat(IRideAttachment seat, SlotFollow follow, AttachmentOffset place, AttachmentOffset put)
    {
        (_seat, _follow, _start) = (seat, follow, put);
        if (!follow.Rests) _there = (place, put);
    }

    /// <summary>Where the server has the rider on the mount's root, or null when that is the place itself.</summary>
    internal AttachmentOffset? Put => _there?.Put;

    public AttachmentSnapshot Current
    {
        get
        {
            var now = _seat.Current;
            if (_there is not { } there || now.Status != AttachmentStatus.Active) return now;
            var put = now.Relation.Offset;
            if (_sent is { } sent && put == sent.Put) (_there, _sent) = (sent, null);
            else if (put != there.Put) _there = (_follow.Back(put), put);  // the mod moved them through its own attachment handle
            return Told(now);
        }
    }

    private AttachmentSnapshot Told(AttachmentSnapshot now) =>
        now with { Relation = now.Relation with { Offset = _there!.Value.Place } };

    public AttachmentArrival Arrival => _seat.Arrival;
    public AttachmentReason End(bool forced) => _seat.End(forced);
    public AttachmentReason EndAs(RideExit how) => _seat.EndAs(how);

    public AttachmentSnapshot Update(AttachmentOffset offset) => _there is null ? _seat.Update(offset) : Send(offset, _follow.Put(offset));

    private AttachmentSnapshot Send(AttachmentOffset place, AttachmentOffset put)
    {
        var answer = _seat.Update(put);
        if (answer.Status == AttachmentStatus.Pending) (_sent, _steps) = ((place, put), 0);
        else if (answer.Status == AttachmentStatus.Active && answer.Relation.Offset == put)
        {
            (_there, _sent) = ((place, put), null);
            return Told(answer);
        }
        return answer;
    }

    /// <summary>A slot is about to have a hand in it. <paramref name="onItsWay"/> is the coordinator's move that isn't confirmed
    /// yet: it was sent without one.</summary>
    internal void Begin(AttachmentOffset? onItsWay)
    {
        if (_there is not null) return;
        var now = _seat.Current;
        var at = now.Status == AttachmentStatus.Active ? now.Relation.Offset : _start;
        _there = (at, at);
        _sent = null;
        if (onItsWay is { } way) _sent = (way, way);
        _steps = 0;
    }

    /// <summary>Each step of an active ride, after the coordinator's own moves: the rider goes with the slot. Not
    /// <paramref name="free"/>: a move or an end is waiting, nothing of this may come in its way.</summary>
    internal void Step(bool free)
    {
        if (_there is not { } there) return;
        if (_sent is not null)
        {
            if (++_steps >= GivenUp) _sent = null;
            return;
        }
        if (!free) return;
        var put = _follow.Put(there.Place);
        if (_follow.Rests)
        {
            if (put == there.Put) _there = null;  // the attachment itself again
            else Send(there.Place, put);
        }
        else if (!RidePlaces.Near(put, there.Put)) Send(there.Place, put);
    }
}
