// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using Kiln;

namespace LabBotTest;

public sealed partial class LabBotTestMod
{
    private EntityRef _seatBody;
    private readonly Queue<RideSnapshot> _seatAttempts = new();

    private JsonObject SeatFixture(JsonObject request)
    {
        var target = FixtureTarget(request);
        if (request["remove"]?.GetValue<bool>() == true)
        {
            if (_seatBody.IsNone || target != _seatBody.Id) return Error("the target is not the seat fixture");
            var removed = _seatBody.IsAlive && Offers.Remove(target);
            _seatBody = default;
            _seatAttempts.Clear();
            return new JsonObject { ["removed"] = removed };
        }
        if (_seatBody.IsAlive) return Error("a seat fixture already exists");
        var fixture = EntityRef.Of(target);
        if (!fixture.HasSerial || Attachments.Capture(fixture) is not { } body) return Error("the body capture is unavailable");

        var range = request["range"]?.GetValue<float>() ?? 10f;
        var hasOffset = request["x"] != null || request["y"] != null || request["z"] != null;
        RideSeat seat;
        // A point uses a local offset in metres. The provider admits the rider again on boarding (the exact lab bot on a
        // marked lab, else the exact in-game player), with its session and slot. Never convert a refused point to a root ride.
        if (request["point"] != null)
        {
            var slot = U32(request, "point");
            if (slot >= 36) return Error("point must be a slot from 0 through 35");
            var offset = new Vector3(request["x"]?.GetValue<float>() ?? 0,
                request["y"]?.GetValue<float>() ?? 0, request["z"]?.GetValue<float>() ?? 0);
            seat = new RideSeat(body, new AttachmentOffset(offset, Quaternion.Identity), range, false)
                { Target = AttachmentTarget.Point((byte)slot) };
        }
        else
        {
            var offset = hasOffset
                ? new Vector3(request["x"]?.GetValue<float>() ?? 0,
                    request["y"]?.GetValue<float>() ?? 0, request["z"]?.GetValue<float>() ?? 0)
                : new Vector3(0, 2, 0);
            seat = new RideSeat(body, new AttachmentOffset(offset, Quaternion.Identity), range, true);
        }

        if (request["flight"] != null)
        {
            var modeText = request["flight"]!.GetValue<string>();
            RideFlightMode mode;
            if (string.Equals(modeText, "hover", StringComparison.OrdinalIgnoreCase))
                mode = RideFlightMode.Hover;
            else if (string.Equals(modeText, "momentum", StringComparison.OrdinalIgnoreCase))
                mode = RideFlightMode.Momentum;
            else
                return Error("flight must be 'hover' or 'momentum'");

            if (mode == RideFlightMode.Hover && (request["deceleration"] != null || request["turnRate"] != null))
                return Error("deceleration and turnRate apply only to momentum flight");

            FlightProfile? profile = null;
            if (request["horizontal"] != null || request["climb"] != null ||
                request["acceleration"] != null || request["ceiling"] != null)
            {
                profile = new FlightProfile(
                    request["horizontal"]?.GetValue<float>() ?? 6f,
                    request["climb"]?.GetValue<float>() ?? 4f,
                    request["acceleration"]?.GetValue<float>() ?? 20f,
                    request["ceiling"]?.GetValue<float>() ?? 24f);
            }

            FlightMomentum? momentum = null;
            if (mode == RideFlightMode.Momentum &&
                (profile.HasValue || request["deceleration"] != null || request["turnRate"] != null))
            {
                profile ??= new FlightProfile(6f, 4f, 20f, 24f);
                momentum = new FlightMomentum(
                    request["deceleration"]?.GetValue<float>() ?? 2f,
                    request["turnRate"]?.GetValue<float>() ?? 90f);
            }

            seat = seat with { Flight = new RideFlight(mode, profile, momentum) };
        }

        var offerRange = (byte)Math.Clamp((int)MathF.Ceiling(float.IsFinite(range) ? range : 10f), 1, 32);
        var added = Offers.TryAdd(target, null, OfferVerbs.Sit, accept =>
        {
            var result = RideSeats.Board(seat, accept.Player);
            _seatAttempts.Enqueue(result);
            if (_seatAttempts.Count > 16) _ = _seatAttempts.Dequeue();
            Log.Info($"labbot-test: seat {result.Id} for {accept.Player} at step {_probeStep}: {result.Status} {result.Reason}");
        }, out var why, new OfferOptions { RangeMeters = offerRange });
        if (added)
        {
            _seatAttempts.Clear();
            _seatBody = fixture;
        }
        var reply = new JsonObject { ["added"] = added, ["reason"] = why };
        if (seat.Flight is { } configured) reply["flight"] = configured.Mode.ToString();
        return reply;
    }

    private JsonObject SeatEnd(JsonObject request)
    {
        RideSessionId id;
        if (request["session"]?.GetValue<string>() is { Length: > 0 } text)
        {
            if (!TryParseSession(text, out id)) return Error($"invalid seat session '{text}'");
        }
        else
        {
            var player = InGame(request).Entity;
            var latest = _seatAttempts.LastOrDefault(a => a.Rider == player && a.Id.Sequence != 0);
            if (latest.Id.Sequence == 0) return Error($"no seat session for rider {player.Value}");
            id = latest.Id;
        }

        var result = RideSeats.End(id);
        Log.Info($"labbot-test: seat end {id} at step {_probeStep}: {result.Status} {result.Reason}");
        return new JsonObject
        {
            ["id"] = id.ToString(),
            ["status"] = result.Status.ToString(),
            ["reason"] = result.Reason.ToString(),
        };
    }

    private JsonObject SeatState(JsonObject request)
    {
        var player = InGame(request).Entity;
        var hold = Players.Find(player)?.GetActionHoldAvailability(PlayerActions.Movement | PlayerActions.Glider);
        var result = new JsonObject
        {
            ["step"] = _probeStep,
            ["held"] = hold?.Held.ToString(),
            ["holdAvailability"] = hold?.Available.ToString(),
            ["holdReason"] = hold?.Reason,
            ["inputFields"] = PlayerStates.InputFields.ToString(),
            ["ground"] = Capabilities.Why("creature_control.ground"),
            ["flight"] = Capabilities.Why("creature_control.flight"),
            ["flightLanding"] = Capabilities.Why("creature_control.flight.landing"),
            ["flightProfiles"] = Capabilities.Why("creature_control.flight.profiles"),
            ["flightAvailable"] = Capabilities.Is("creature_control.flight"),
            ["flightLandingAvailable"] = Capabilities.Is("creature_control.flight.landing"),
            ["flightProfilesAvailable"] = Capabilities.Is("creature_control.flight.profiles"),
            ["playerCarry"] = Capabilities.Why("attachments.player"),
            ["playerCarryAvailable"] = Capabilities.Is("attachments.player"),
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
        if (_seatBody.IsAlive)
        {
            result["body"] = _seatBody.Id.Value;
            if (World.TryGetPosition(_seatBody, out var bodyPos)) result["bodyPosition"] = Pos(bodyPos);
            if (Reflected.Component(_seatBody, "Actor") is { } actor &&
                GameTypes.Find("keen::actor::StateFlag") is { } stateEnum)
            {
                var flags = actor.Get<ulong>("currentState");
                if (stateEnum.EnumValues.FirstOrDefault(v => v.Name == "Flying") is { Name: not null, Value: >= 0 and < 64 } flyingBit)
                    result["bodyFlying"] = (flags & (1UL << (int)flyingBit.Value)) != 0;
                if (stateEnum.EnumValues.FirstOrDefault(v => v.Name == "Grounded") is { Name: not null, Value: >= 0 and < 64 } groundedBit)
                    result["bodyGrounded"] = (flags & (1UL << (int)groundedBit.Value)) != 0;
            }
            if (Reflected.Component(_seatBody, "Velocity") is { } velocity)
            {
                var vx = velocity.Get<float>("velocity.x");
                var vy = velocity.Get<float>("velocity.y");
                var vz = velocity.Get<float>("velocity.z");
                if (float.IsFinite(vx) && float.IsFinite(vy) && float.IsFinite(vz))
                    result["bodyVelocity"] = new JsonArray(vx, vy, vz);
            }
        }
        return result;
    }

    private static bool TryParseSession(string value, out RideSessionId id)
    {
        id = default;
        var parts = value.Split('/');
        if (parts.Length != 4 ||
            !ulong.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var world) || world == 0 ||
            !uint.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var body) || body == 0 ||
            !uint.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var generation) ||
            !ulong.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var sequence) || sequence == 0)
            return false;
        id = new(world, new EntityId(body), generation, sequence);
        return true;
    }
}
