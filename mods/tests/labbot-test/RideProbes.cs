// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Text.Json.Nodes;
using Kiln;

namespace LabBotTest;

public sealed partial class LabBotTestMod
{
    private ulong _probeStep;
    private readonly Dictionary<int, (ulong Step, float X, float Y)> _movement = [];
    private readonly Queue<(EntityId Host, EntityId Guest, uint Offer, ulong Step, bool Accepted, string Source)> _interactionResults = new();
    private readonly Queue<(EntityId Bot, ulong Step, string Kind, int Before, int After, EntityId Attacker, float Metres)> _botHits = new();

    private JsonObject Drive(JsonObject rq)
    {
        var bot = InGame(rq);
        var command = LabBots.SetDriveInput(bot.Id, rq["x"]?.GetValue<float>() ?? 0, rq["y"]?.GetValue<float>() ?? 0,
            rq["jump"]?.GetValue<bool>() ?? false, rq["sprint"]?.GetValue<bool>() ?? false, rq["sneak"]?.GetValue<bool>() ?? false,
            rq["glider"]?.GetValue<bool>() ?? false);
        _movement.TryAdd(bot.Id, default);
        return new JsonObject { ["id"] = bot.Id, ["command"] = command, ["source"] = "synthetic" };
    }

    private JsonObject Motion(JsonObject rq)
    {
        var bot = InGame(rq);
        var result = Describe(bot);
        result["observationStep"] = _probeStep;
        if (PlayerStates.Read(bot.Entity) is { } player)
        {
            result["ready"] = player.Check(PlayerStateId.IsReadyForGameplay);
            result["spawning"] = player.Check(PlayerStateId.Spawning);
            result["grounded"] = player.Check(PlayerStateId.Grounded);
            result["jumpHeld"] = player.Check(PlayerStateId.InputJump);
            result["sprintHeld"] = player.Check(PlayerStateId.InputSprint);
            result["sneakHeld"] = player.Check(PlayerStateId.InputSneak);
            result["gliderHeld"] = player.Check(PlayerStateId.InputGlider);
        }
        if (Combat.GetHealth(bot.Entity) is { } health)
        {
            result["hp"] = health.Current;
            result["maxHp"] = health.Max;
        }
        if (_movement.TryGetValue(bot.Id, out var input) && input.Step != 0)
        {
            result["consumerStep"] = input.Step;
            result["consumedX"] = input.X;
            result["consumedY"] = input.Y;
        }
        if (LabBots.DriveSample(bot.Id) is { } sample)
        {
            result["source"] = "synthetic";
            result["command"] = sample.Command;
            result["producerStep"] = sample.ProducerStep;
            result["commandStep"] = sample.CommandStep;
        }
        return result;
    }

    private JsonObject Pick(JsonObject rq)
    {
        var bot = InGame(rq);
        if (Picked(bot.Entity) is not { } target) throw new NotSupportedException("this Kiln is older than 1.0.0: it cannot say what the game picked");
        return new JsonObject { ["guest"] = bot.Entity.Value, ["target"] = target.Value, ["step"] = _probeStep };
    }

    // What the game would press for this player now. Null: this Kiln cannot say, because the labs compile this mod for the last release too.
#if KILN_BEFORE_1_0
    private static EntityId? Picked(EntityId player) => null;
#else
    private static EntityId? Picked(EntityId player) => Offers.PickOf(player);
#endif

    private JsonObject Accept(JsonObject rq)
    {
        var bot = InGame(rq);
        var target = FixtureTarget(rq);
        var bypass = rq["bypassPick"]?.GetValue<bool>() ?? false;
        if (!bypass && Picked(bot.Entity) is { } picked && picked != target)
        {
            var distance = World.Position(bot.Entity) is { } feet && World.Position(target) is { } body
                ? FormattableString.Invariant($"{feet.DistanceTo(body):F2} m to its position") : "distance unavailable";
            throw new InvalidOperationException($"out of reach ({distance}): the game did not pick this target");
        }
        // An explicit ID lets the fixture exercise a stale request. Otherwise take the ID the game is offering now.
        var id = rq["offer"]?.GetValue<uint>() ??
            (Reflected.Component(target, "InteractionOfferRuntime") is { } offer && offer.Get<bool>("isOffered")
                ? offer.Get<uint>("offerId") : throw new InvalidOperationException("the target has no current offer"));
        Gameplay.Inject.Interact(bot.Entity, target, id);
        return new JsonObject { ["guest"] = bot.Entity.Value, ["target"] = target.Value, ["offer"] = id,
            ["source"] = "synthetic", ["bypassPick"] = bypass, ["queuedStep"] = _probeStep };
    }

    private void ObserveOfferResult(EntityId host, EntityId guest, uint offer, ulong step, bool accepted, string source)
    {
        IReadOnlyList<LabBotInfo> bots;
        try { bots = LabBots.All(); }
        catch (KilnUnavailableException) { return; }
        if (!bots.Any(b => b.InGame && b.Entity == guest)) return;
        _interactionResults.Enqueue((host, guest, offer, step, accepted, source));
        if (!accepted && host == _seatBody.Id)
        {
            // A released mount can wander a long way before the driver's timeout.
            var rider = World.Position(guest);
            var mount = World.Position(host);
            var distance = rider is { } a && mount is { } b ? a.DistanceTo(b).ToString("F2") : "unknown";
            Log.Info($"labbot-test: Sit declined at step {step} ({source}), guest {guest} at {rider}, " +
                     $"mount {host} at {mount}, distance {distance} m, offer {offer} {Offers.Status(host)}, " +
                     $"client offer {World.Has(host, "ClientInteractionOffer")}, range check {World.Has(host, "CheckPlayerInRange")}");
        }
        if (_interactionResults.Count > 32) _interactionResults.Dequeue();
    }

    private static bool IsInGameBot(EntityId entity)
    {
        try { return LabBots.All().Any(b => b.InGame && b.Entity == entity); }
        catch (KilnUnavailableException) { return false; }
    }

    // Observe only: what took a lab bot's health (a creature's hit names its attacker; a fall says how far), so a ride
    // lab can tell recovery's drop from the fixture's bite.
    private void ObserveBotHit(EntityDamagedEvent e)
    {
        if (!e.IsPlayer || e.IsWeakSpot || !IsInGameBot(e.Target)) return;
        KeepHit((e.Target, _probeStep, "hit", e.HealthBefore, e.HealthAfter, e.Attacker, 0f));
        Log.Info($"labbot-test: bot {e.Target} hit {e.HealthBefore} -> {e.HealthAfter} by attacker {e.Attacker} " +
                 $"source {e.Source} ({e.Origin}) at step {_probeStep}");
    }

    private void ObserveBotFall(EntityFallEvent e)
    {
        if (!e.IsPlayer || !IsInGameBot(e.Entity)) return;
        KeepHit((e.Entity, _probeStep, "fall", e.HealthBefore, Math.Max(0, e.HealthBefore - e.Damage), EntityId.None, e.Distance));
        Log.Info($"labbot-test: bot {e.Entity} fell {e.Distance:F1} m: {e.Damage} of {e.HealthBefore} health at step {_probeStep}");
    }

    private void KeepHit((EntityId Bot, ulong Step, string Kind, int Before, int After, EntityId Attacker, float Metres) hit)
    {
        _botHits.Enqueue(hit);
        if (_botHits.Count > 64) _botHits.Dequeue();
    }

    /// <summary>The hits and falls a lab bot took (newest 64 of all bots), oldest first.</summary>
    private JsonObject BotHits(JsonObject rq)
    {
        var bot = InGame(rq);
        return new JsonObject
        {
            ["step"] = _probeStep,
            ["hits"] = new JsonArray(_botHits.Where(h => h.Bot == bot.Entity).Select(h => (JsonNode)new JsonObject
            {
                ["step"] = h.Step, ["kind"] = h.Kind, ["before"] = h.Before, ["after"] = h.After,
                ["attacker"] = h.Attacker.Value, ["metres"] = h.Metres,
            }).ToArray()),
        };
    }

    private JsonObject OfferState(JsonObject rq)
    {
        var target = FixtureTarget(rq);
        var result = new JsonObject { ["target"] = target.Value, ["step"] = _probeStep, ["status"] = Offers.Status(target).ToString() };
        if (World.Position(target) is { } p) result["position"] = Pos(p);
        if (Reflected.Component(target, "InteractionOfferRuntime") is { } offer)
        {
            result["offered"] = offer.Get<bool>("isOffered");
            result["offer"] = offer.Get<uint>("offerId");
            result["verb"] = offer.Get<uint>("defaultVerbId.value");
        }
        var entry = Offers.List().FirstOrDefault(o => o.Entity == target);
        if (!entry.Entity.IsNone)
        {
            result["owner"] = entry.Owner;
            result["accepts"] = entry.Accepts;
        }
        result["results"] = new JsonArray(_interactionResults.Where(x => x.Host == target).Select(x => (JsonNode)new JsonObject
        {
            ["guest"] = x.Guest.Value, ["accepted"] = x.Accepted, ["offer"] = x.Offer, ["step"] = x.Step, ["source"] = x.Source,
        }).ToArray());
        return result;
    }

    private JsonObject OfferFixture(JsonObject rq)
    {
        var target = FixtureTarget(rq);
        if (rq["remove"]?.GetValue<bool>() == true) return new JsonObject { ["removed"] = Offers.Remove(target) };
        var range = rq["range"]?.GetValue<byte>() ?? 6;
        var text = rq["text"]?.GetValue<string>();
        var added = Offers.TryAdd(target, text, OfferVerbs.Inspect, a =>
            Log.Info($"labbot-test: stock offer handler guest {a.Player} target {a.Entity} at step {_probeStep}"),
            out var why, new OfferOptions { RangeMeters = range });
        return new JsonObject { ["added"] = added, ["reason"] = why };
    }

    private static JsonObject NativeOfferFixture()
    {
        var native = World.Find("InteractionOfferRuntime").FirstOrDefault(e => !e.IsPlayer && !Offers.IsActive(e));
        if (native.IsNone) return Error("the test world has no loaded native interactable");
        var added = Offers.TryAdd(native, null, OfferVerbs.Inspect, _ => { }, out var reason);
        if (added) Offers.Remove(native);
        return new JsonObject { ["target"] = native.Value, ["added"] = added, ["reason"] = reason };
    }

    private void ObserveMotion(ulong step)
    {
        foreach (var id in _movement.Keys.ToArray())
        {
            if (LabBots.Info(id) is not { InGame: true } bot)
            {
                _movement.Remove(id);
                continue;
            }
            if (Reflected.Component(bot.Entity, "ActorInput") is { } actor)
                _movement[id] = (step, actor.Get<float>("desiredLocalMoveInput.x"), actor.Get<float>("desiredLocalMoveInput.z"));
        }
    }

    private JsonObject MoveFixture(JsonObject rq, NetPeer sender, long seq)
    {
        var target = FixtureTarget(rq);
        var steps = rq["steps"]?.GetValue<int>() ?? 20;
        if (steps is < 1 or > 180) return Error("steps must be 1 to 180");
        var start = World.Position(target) ?? throw new ArgumentException("target has no position");
        var x = rq["x"]?.GetValue<float>() ?? 1;
        var z = rq["z"]?.GetValue<float>() ?? 0;
        var direction = new Vector3(x, 0, z);
        if (!float.IsFinite(direction.LengthSquared()) || direction.LengthSquared() > 1.01f)
            return Error("move direction must have finite length at most one");
        var actor = GameTypes.Find("ActorInput");
        var move = actor?.Field("desiredWorldMoveInput")?.Offset ?? throw new InvalidOperationException("no world movement field");
        var speed = actor?.Field("locomotionSpeed")?.Offset ?? throw new InvalidOperationException("no locomotion speed field");
        var runSpeed = checked((byte)(GameTypes.Find("LocomotionSpeedSelector") is { } speedEnum &&
            speedEnum.EnumValues.FirstOrDefault(v => v.Name == "Run") is { Name: not null } runValue
            ? runValue.Value : throw new InvalidOperationException("no LocomotionSpeedSelector.Run enum value")));
        var body = EntityRef.Of(target);
        if (!body.HasSerial) return Error("the movement fixture has no spawn serial");
        var request = CreatureControl.Acquire(body, ControlRole.PetFollow, CreatureControl.NewRequestId());
        if (!request.Ok) return Error(request.Reason ?? "no creature control");
        Later(sender, seq, async () =>
        {
            JsonObject result;
            ControlLeaseResult released;
            try
            {
                var active = await CreatureControl.WaitActive(request.Lease, 5);
                if (!active.Ok) throw new InvalidOperationException(active.Reason ?? "creature control not active");
                var startStep = _probeStep;
                for (var i = 0; i < steps; ++i)
                {
                    if (!body.IsAlive || CreatureControl.Inspect(request.Lease) is not { CanDrive: true } ||
                        !World.WriteRaw(target, "ActorInput", move, direction) ||
                        !World.WriteRaw(target, "ActorInput", speed, runSpeed))
                        throw new InvalidOperationException("creature drive lost authority or inputs");
                    await Context.Scheduler.NextTick();
                }
                if (!body.IsAlive) throw new InvalidOperationException("movement fixture disappeared");
                var end = World.Position(body) ?? throw new InvalidOperationException("target disappeared");
                result = new JsonObject { ["start"] = Pos(start), ["end"] = Pos(end), ["meters"] = end.DistanceTo(start),
                    ["startStep"] = startStep, ["endStep"] = _probeStep };
            }
            finally { released = await CreatureControl.Release(request.Lease); }
            return released.Ok ? result : Error(released.Reason ?? "could not release creature control");
        });
        return new JsonObject { ["pending"] = true };
    }
}
