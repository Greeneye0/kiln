// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Text.Json.Nodes;
using Kiln;

namespace LabBotTest;

public sealed partial class LabBotTestMod
{
    private EntityId _seatBody;
    private readonly Queue<RideSnapshot> _seatAttempts = new();

    private JsonObject SeatFixture(JsonObject request)
    {
        var target = new EntityId(U32(request, "target"));
        if (request["remove"]?.GetValue<bool>() == true)
        {
            if (target != _seatBody) return Error("the target is not the seat fixture");
            _seatBody = default;
            _seatAttempts.Clear();
            return new JsonObject { ["removed"] = Offers.Remove(target) };
        }
        if (!_seatBody.IsNone) return Error("a seat fixture already exists");
        if (Attachments.Capture(EntityRef.Of(target)) is not { } body) return Error("the body capture is unavailable");
        var seat = new RideSeat(body, new AttachmentOffset(new Vector3(0, 2, 0), Quaternion.Identity), 10, true);
        // A point uses a local offset in metres. The provider verifies the lab marker,
        // session and slot again on boarding. Never convert a refused point to a root ride.
        if (request["point"] != null)
        {
            var slot = U32(request, "point");
            if (slot >= 36) return Error("point must be a slot from 0 through 35");
            var offset = new Vector3(request["x"]?.GetValue<float>() ?? 0,
                request["y"]?.GetValue<float>() ?? 0, request["z"]?.GetValue<float>() ?? 0);
            seat = new RideSeat(body, new AttachmentOffset(offset, Quaternion.Identity), 10, false)
                { Target = AttachmentTarget.Point((byte)slot) };
        }
        var added = Offers.TryAdd(target, null, OfferVerbs.Sit, accept =>
        {
            var result = RideSeats.Board(seat, accept.Player);
            _seatAttempts.Enqueue(result);
            if (_seatAttempts.Count > 16) _ = _seatAttempts.Dequeue();
            Log.Info($"labbot-test: seat {result.Id} for {accept.Player} at step {_probeStep}: {result.Status} {result.Reason}");
        }, out var why, new OfferOptions { RangeMeters = 10 });
        if (added) _seatBody = target;
        return new JsonObject { ["added"] = added, ["reason"] = why };
    }

    private JsonObject SeatState(JsonObject request)
    {
        var player = InGame(request).Entity;
        var hold = Players.Find(player)?.GetActionHoldAvailability(PlayerActions.Movement | PlayerActions.Glider);
        return new JsonObject
        {
            ["step"] = _probeStep,
            ["held"] = hold?.Held.ToString(),
            ["holdAvailability"] = hold?.Available.ToString(),
            ["holdReason"] = hold?.Reason,
            ["inputFields"] = PlayerStates.InputFields.ToString(),
            ["ground"] = Capabilities.Why("creature_control.ground"),
            ["attachmentInstalled"] = World.Has(player, "EntityAttachment"),
            ["slotInstalled"] = World.Has(player, "ServerSlotAttachment"),
            ["attempts"] = new JsonArray(_seatAttempts.Select(attempt =>
            {
                var current = attempt.Id.Sequence == 0 ? attempt : RideSeats.Inspect(attempt.Id);
                return (JsonNode)new JsonObject { ["id"] = attempt.Id.ToString(), ["rider"] = attempt.Rider.Value,
                    ["initial"] = attempt.Status.ToString(), ["status"] = current.Status.ToString(),
                    ["reason"] = current.Reason.ToString() };
            }).ToArray()),
        };
    }
}
