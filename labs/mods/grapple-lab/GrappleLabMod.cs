// SPDX-License-Identifier: MIT
// Lab probe. A bot stands on open ground with the grappling hook in its slot. "gl CASE" gives it a point to pull to (or none), looks at
// the point, presses the hook's button as a player does and writes down what the server says until it is over. It judges nothing: what a
// case saw is one line "grapple-lab: PULL|RIDE|QUIET|AFTER {json}", then "DONE". "FAILED" is only said when the case could not be set up.
// Seconds are the server's game clock, places are metres.
using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Kiln;

namespace GrappleLab;

public sealed class GrappleLabMod : Mod
{
    private const string Flyer = "Enemy_Vulture_Hover_Roaming_Coldheights";
    private static readonly WorldPosition Open = new(3845.25, 810, 1480.25);  // open ground of the game's world
    private static readonly Vector3 SeatAt = new(0, 2, 0);

    private sealed class Bot(LabBotInfo info)
    {
        public readonly int Id = info.Id;
        public readonly EntityId Entity = info.Entity;
        public WorldPosition Home;
    }

    /// <summary>One throw of the hook, from the first look at the point to the end of everything it left behind.</summary>
    private sealed class Shot(Bot bot, string label)
    {
        public readonly Bot Bot = bot;
        public readonly string Label = label;
        public readonly JsonArray Changes = [], Hook = [], Way = [];
        public GrappleAnchor? Anchor;
        public Func<double, bool> Now = t => t >= 0.6;  // when the button may go down
        public (double Seconds, Action Do)? After;      // done so long after the hook took hold
        public Func<RideSeat>? Seat;                    // boarded in the step of the arrival
        public bool Again = true;                       // press again when nothing came of it
        public double Clock, Down = -10;
        public double? HeldAt, EndedAt;
        public WorldPosition Stood;
        public double ThrownFrom;
        public readonly List<double> Speeds = [];       // of the point, step by step
        public int Presses;
        public string LastHook = "";
        public RideSnapshot? Ride;
        public double? RideAt;
        public string? RideBody;
    }

    private sealed class Flight(EntityId body, ControlLeaseId lease, ControlLeaseSnapshot grant, Func<double, WorldPosition> path, double t)
    {
        public readonly EntityId Body = body;
        public readonly ControlLeaseId Lease = lease;
        public readonly ControlLeaseSnapshot Grant = grant;
        public readonly Func<double, WorldPosition> Path = path;
        public double T = t;
        public bool Go, Ours = true;
        public int Refused;
        public string Why = "";
    }

    private readonly Dictionary<EntityId, Bot> _bots = [];
    private Shot? _shot;
    private Flight? _flight;
    private (GrappleAnchor Anchor, Vector3 Velocity)? _away;  // a free point that flies off
    private Bot? _presser;
    private ulong _held;
    private string? _busy;

    private void Say(string kind, JsonObject? data = null) => Log.Info($"grapple-lab: {kind} {data?.ToJsonString()}".TrimEnd());

    public override void OnLoad()
    {
        Context.Tick.Pre += Pre;
        Commands.Register("gl", ctx =>
        {
            if (!ctx.Source.IsPlayer || ctx.Count == 0) { ctx.Reply("for a player"); return; }
            _ = Do(ctx.Source.Player, ctx.Args.ToArray());
            ctx.Reply("started");
        }, CommandPermission.Everyone, "ready|none|free|circle|coming|crossing|leaving|dispose|expire|kill|die|travel|again|drop|reload|after|catch sit/off/die/gone [NAME]",
            "lab: points for a bot's grappling hook, and a seat that catches it");
    }

    // The points are left to Kiln on purpose: a mod that is unloaded in the middle of a pull is one of the cases.
    public override void OnUnload()
    {
        _gone = true;
        Context.Tick.Pre -= Pre;
    }

    private bool _gone;

    private async Task Do(EntityId player, string[] a)
    {
        var asked = string.Join(' ', a);
        if (_busy is { } busy) { Say("FAILED", new() { ["why"] = $"'{asked}' came while '{busy}' was not over" }); return; }
        _busy = asked;
        try
        {
            var info = LabBots.All().Single(b => b.InGame && b.Entity == player);
            if (!_bots.TryGetValue(player, out var bot) || bot.Id != info.Id) _bots[player] = bot = new(info);
            if (a[0] == "ready") await Ready(bot);
            else
            {
                if (bot.Home == default) throw new InvalidOperationException("'gl ready' comes first");
                await Home(bot);
                switch (a[0])
                {
                    case "none": await Quiet(bot); break;
                    case "after": Say("AFTER", Left(bot)); break;
                    case "catch": await Catch(bot, a[1], string.Join(' ', a[1..])); break;
                    default: await Pull(bot, a[0]); break;
                }
            }
            Say("DONE");
        }
        catch (Exception) when (_gone) { }  // unloaded meanwhile: the case "reload"
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Say("FAILED", new() { ["asked"] = asked, ["why"] = $"{e.GetType().Name}: {e.Message}" });
        }
        finally
        {
            if (!_gone) Over();
        }

        void Over()
        {
            (_shot, _away, _busy) = (null, null, null);
            Press(null, 0);
            Land();
        }
    }

    // ---- every step ----

    private void Pre(in TickInfo tick)
    {
        var dt = tick.ClockDelta / 60.0;
        foreach (var b in _bots.Values)
            if (World.Exists(b.Entity) && !Dead(b) && Combat.TryGetHealth(b.Entity, out var h) && h.Current > 0 && h.Current < h.Max)
                _ = Combat.Heal(b.Entity, 100000);  // falls and wild animals are not what is asked here
        if (_away is { } away && away.Anchor.Active) away.Anchor.Move(By(away.Anchor.Position, away.Velocity * (float)dt));
        if (_flight is { Ours: true } f && World.Exists(f.Body))
        {
            var way = Way(f.Path(f.T), f.Path(f.T + 0.05));
            // the place where the body should be once this order's step is over
            var r = CreatureControl.DriveFlightVelocity(f.Grant, new FlightVelocity(Vector3.Zero, way with { Y = 0 })
            { Place = f.Path(f.Go ? f.T + 2 * dt : f.T), MaxMetresPerSecond = 60 });
            if (r != FlightResult.Accepted && f.Refused++ == 0) f.Why = r.ToString();
            if (f.Go) f.T += dt;
        }
        if (_shot is { } s) Step(s, dt);
        Buttons();
    }

    private void Step(Shot s, double dt)
    {
        s.Clock += dt;
        var feet = World.Position(s.Bot.Entity);
        var hook = HookState(s.Bot.Entity);
        if (hook != s.LastHook)
        {
            s.Hook.Add(new JsonArray(R(s.Clock), hook));
            s.LastHook = hook;
        }
        if (s.Anchor is not { } point) return;  // "none" presses by itself
        if (feet is not { } at) { Press(null, 0); return; }
        if (point.Active) Look(s.Bot, at, point.Position);
        if (s.HeldAt is { } held)
        {
            Press(null, 0);
            if (s.EndedAt is null)
            {
                s.Speeds.Add(point.Velocity.Length());
                if (s.Way.Count < 200) s.Way.Add(new JsonArray(R(s.Clock - held), At(at), At(point.Position)));
                if (s.After is { } then && s.Clock - held >= then.Seconds)
                {
                    s.After = null;
                    then.Do();
                }
            }
            return;
        }
        // down for a tenth of a second; once more when nothing came of it, after the game's second of rest
        if (s.Clock - s.Down < 0.12) return;
        Press(null, 0);
        if (!s.Now(s.Clock) || s.Clock - s.Down < 1.6 || s.Presses > 0 && !s.Again || s.Presses >= 4) return;
        (s.Down, s.ThrownFrom) = (s.Clock, at.DistanceTo(point.Position));
        s.Presses++;
        Press(s.Bot, Bit("ContextualAction"));
    }

    private void Changed(Shot s, GrappleChange c)
    {
        s.Changes.Add(new JsonObject
        {
            ["kind"] = c.Kind.ToString(), ["since_press"] = R(s.Clock - s.Down), ["since_held"] = s.HeldAt is { } h ? R(s.Clock - h) : 0,
            ["feet"] = At(c.Position), ["aimed"] = At(c.AimedAt), ["target"] = At(c.Target), ["gap"] = R(c.Position.DistanceTo(c.AimedAt)),
        });
        Say("CHANGE", new() { ["case"] = s.Label, ["kind"] = c.Kind.ToString() });
        if (c.Kind == GrappleChangeKind.Held)
        {
            s.HeldAt ??= s.Clock;
            s.Stood = c.Position;
            return;
        }
        s.EndedAt ??= s.Clock;
        if (c.Kind != GrappleChangeKind.Arrived || s.Seat is not { } seat || s.Ride != null) return;
        if (_flight is { } f) f.Ours = false;  // the seat steers from here on
        s.Ride = RideSeats.Board(seat(), c.Player);
        s.RideAt = s.Clock;
    }

    // ---- the cases ----

    private async Task Ready(Bot bot)
    {
        var side = _bots.Values.Count(b => b != bot && b.Home != default);
        var at = Open with { X = Open.X + 3 * side };
        await Build.Load(Build.BoxAround(at, 20, 30, 20));
        await Teleport.To(bot.Entity, at with { Y = await Floor(at) + 0.5 }, new TeleportOptions { FindGround = true });
        await Still(bot);
        bot.Home = Where(bot);
        var wild = World.Find("Actor").Where(e => !Players.IsPlayer(e) && World.Position(e) is { } p && p.DistanceTo(bot.Home) < 80 &&
            Combat.TryGetHealth(e, out var h) && h.Current > 0).ToList();
        foreach (var e in wild) await Combat.Kill(e);
        Say("READY", new() { ["at"] = At(bot.Home), ["wild"] = wild.Count, ["can_use"] = GrappleAnchors.CanUse(bot.Entity), ["bag"] = Bag(bot).Count });
    }

    /// <summary>No mod has a point: the button is pressed all the same.</summary>
    private async Task Quiet(Bot bot)
    {
        var (steps, installed, unknown, pressed) = (0, 0, 0, 0);
        var s = _shot = new(bot, "none");
        for (; s.Clock < 3; steps++)
        {
            Press(s.Clock % 1.5 < 0.12 ? bot : null, Bit("ContextualAction"));
            if (Installed() is not { } on) unknown++;
            else if (on) installed++;
            if (_held != 0) pressed++;
            await Context.Scheduler.NextTick();
        }
        Say("QUIET", new() { ["steps"] = steps, ["installed"] = installed, ["unknown"] = unknown, ["pressed"] = pressed, ["own"] = GrappleAnchors.Own().Count, ["hook"] = s.Hook.DeepClone() });
    }

    private async Task Pull(Bot bot, string how)
    {
        var bag = Bag(bot);
        for (var round = 1; ; round++)
        {
            var s = new Shot(bot, how);
            var seconds = 9.0;
            var clear = true;
            EntityId? body = null;
            switch (how)
            {
                case "free":
                {
                    var up = await Clear(bot, u => _ => By(bot.Home, u * 11.5f + 8 * Vector3.UnitY), 0, 0.1);
                    clear = up.Clear;
                    s.Anchor = GrappleAnchors.Add(up.Path(0), c => Changed(s, c));
                    break;
                }
                case "dispose" or "expire" or "die" or "travel" or "drop" or "reload":
                {
                    // flies off as fast as a point may, so that the pull lasts about four seconds
                    var off = await Clear(bot, u => t => By(bot.Home, u * 19 + 12 * Vector3.UnitY + Off(u) * (float)Math.Max(0, t)), 0, 5);
                    clear = off.Clear;
                    s.Anchor = GrappleAnchors.Add(off.Path(0), c => Changed(s, c),
                        new() { Lifetime = how == "expire" ? TimeSpan.FromSeconds(2.3) : null });
                    if (how == "expire") (s.Now, s.Again) = (t => t >= 1.4, false);
                    s.After = how switch
                    {
                        "dispose" => (0.5, () => s.Anchor.Dispose()),
                        "die" => (0.5, () => _ = Combat.Kill(bot.Entity)),
                        "travel" => (0.5, () => _ = Teleport.To(bot.Entity, bot.Home, new TeleportOptions { FindGround = true })),
                        _ => null,  // the time, the script or the player's line ends it
                    };
                    break;
                }
                case "again":
                {
                    var spot = await Clear(bot, u => _ => By(bot.Home, u * 20 + 14 * Vector3.UnitY), 0, 0.1);
                    clear = spot.Clear;
                    body = await Put(Plain(), spot.Path(0) with { Y = bot.Home.Y });
                    await Steps(30);
                    s.Anchor = GrappleAnchors.Attach(EntityRef.Of(body.Value), c => Changed(s, c), new() { Offset = new(0, 14, 0) });
                    s.After = (0.3, () => Spawn.Destroy(body.Value));
                    break;
                }
                default:
                {
                    var way = await Clear(bot, u => Course(bot, how, u, 1), how == "circle" ? 0 : -1.5, 7, u => Course(bot, how, u, -1));
                    clear = way.Clear;
                    var f = _flight = await Fly(way.Path, how == "circle" ? 0 : -1.5);
                    body = f.Body;
                    s.Anchor = GrappleAnchors.Attach(EntityRef.Of(f.Body), c => Changed(s, c), new() { Offset = SeatAt });
                    (s.Now, s.Again) = (_ => f.T >= (how == "circle" ? 2 : 0), how == "circle");
                    if (how == "kill") s.After = (0.6, () => _ = Combat.Kill(f.Body));
                    else s.Seat = () => Seat(f.Body);
                    f.Go = true;
                    seconds = 14;
                    break;
                }
            }
            // a throw from here on
            if (how is "dispose" or "expire" or "die" or "travel" or "drop" or "reload") _away = null;
            _shot = s;
            var watched = await Until(() =>
            {
                if (s.HeldAt != null && _away == null && s.EndedAt == null && how is "dispose" or "die" or "travel" or "drop" or "reload" or "expire" && s.Anchor!.Active)
                    _away = (s.Anchor, Off(Flat(Way(bot.Home, s.Anchor.Position))));
                return s.EndedAt != null || !World.Exists(bot.Entity) || s.Clock > seconds;
            }, seconds + 20);
            if (s.HeldAt == null && round < 3 && World.Exists(bot.Entity))
            {
                Say("MISSED", new() { ["case"] = how, ["round"] = round, ["can_use"] = GrappleAnchors.CanUse(bot.Entity), ["presses"] = s.Presses, ["thrown_from"] = R(s.ThrownFrom),
                    ["flight"] = Told(_flight), ["targeting"] = Hex(bot, "HookShotTargeting"), ["selected"] = Hex(bot, "SelectedTargets"), ["hook"] = s.Hook.DeepClone() });
                s.Anchor!.Dispose();
                _shot = null;
                Land();
                await Home(bot);
                continue;
            }

            // what comes after the end: nothing, or the ride
            var ride = s.Ride is { } r ? await Watch(s, r) : null;
            var over = s.Clock;
            await Until(() => s.Clock > over + 1, 5);
            var still = s.Anchor!.Active;
            JsonObject? reuse = how == "again" && body is { } old ? await Reuse(s, old) : null;
            s.Anchor.Dispose();
            _away = null;
            var gone = await Until(() => Installed() == false && HookState(bot.Entity) is "Invalid" or "", 3);
            var left = World.Exists(bot.Entity) ? Left(bot) : null;
            var result = new JsonObject
            {
                ["case"] = how, ["round"] = round, ["clear"] = clear, ["ended"] = watched && s.EndedAt != null, ["presses"] = s.Presses, ["thrown_from"] = R(s.ThrownFrom),
                ["changes"] = s.Changes.DeepClone(), ["speed"] = R(s.Speeds.Order().ElementAtOrDefault(s.Speeds.Count / 2)), ["fastest"] = R(s.Speeds.DefaultIfEmpty().Max()), ["far"] = s.HeldAt != null && End(s) is { } e ? R(s.Stood.DistanceTo(e)) : null,
                ["hook"] = s.Hook.DeepClone(), ["point_left"] = still, ["let_go"] = gone, ["flight"] = Told(_flight), ["ride"] = ride, ["reuse"] = reuse,
                ["left"] = left, ["way"] = s.Way.DeepClone(),
            };
            _shot = null;
            Land();
            if (World.Exists(bot.Entity))
            {
                await Home(bot);
                result["walked"] = R(await Walk(bot));
                result["bag_same"] = bag.SequenceEqual(Bag(bot));
            }
            Say("PULL", result);
            return;
        }
    }

    /// <summary>The way the creature flies; at second 0 it is where the hook is thrown, before that it comes straight on.</summary>
    private static Func<double, WorldPosition> Course(Bot bot, string how, Vector3 u, int turn)
    {
        if (how == "circle")
            return t =>
            {
                var angle = (float)(turn * t);  // 12 m/s on 12 m
                return By(bot.Home, u * 11 + 14 * Vector3.UnitY + 12 * (MathF.Cos(angle) * u + MathF.Sin(angle) * Side(u)));
            };
        var ahead = how switch { "coming" => -u, "leaving" => u, _ => Side(u) };
        var from = By(bot.Home, u * (how == "coming" ? 23 : 21) + 14 * Vector3.UnitY);
        const double level = 23.24, climb = 6, rate = 22 * Math.PI / 180;  // together 24 m/s
        return t =>
        {
            if (t <= 0) return By(from, ahead * (float)(24 * t));
            var (sin, cos) = Math.SinCos(rate * t);
            return By(from, ahead * (float)(level / rate * sin) + turn * Side(ahead) * (float)(level / rate * (1 - cos)) + (float)(climb * t) * Vector3.UnitY);
        };
    }

    // 24 m/s, up and away
    private static Vector3 Off(Vector3 u) => 24 * Vector3.Normalize(u + 0.45f * Vector3.UnitY);

    private static RideSeat Seat(EntityId body) => new(
        Attachments.Capture(EntityRef.Of(body)) ?? throw new InvalidOperationException("the creature can't be captured"),
        new AttachmentOffset(SeatAt, Quaternion.Identity), 5, true)
    {
        Flight = new RideFlight(RideFlightMode.Hover, new FlightProfile(24, 8, 30, float.PositiveInfinity)),
        EaseIn = new AttachmentEase(TimeSpan.FromSeconds(0.35)),
    };

    /// <summary>A creature that stands in the air, the bot beside it in the air, and the seat at once.</summary>
    private async Task Catch(Bot bot, string how, string label)
    {
        var spot = await Clear(bot, u => _ => By(bot.Home, u * 8 + 14 * Vector3.UnitY), 0, 0.1);
        var f = _flight = await Fly(spot.Path, 0);
        var s = _shot = new(bot, "catch " + label);
        var beside = By(Where(f.Body), new(2, 3.5f, 0));
        var moved = await Teleport.To(bot.Entity, beside, new TeleportOptions { FindGround = false });
        var near = await Until(() => Where(bot).DistanceTo(Where(f.Body)) < 4.6, 3);
        var gap = Where(bot).DistanceTo(Place(f.Body));
        f.Ours = false;
        var ride = RideSeats.Board(Seat(f.Body), bot.Entity);
        s.RideAt = s.Clock;
        Say("RIDE", new() { ["case"] = label, ["clear"] = spot.Clear, ["moved"] = moved.Ok, ["near"] = near, ["gap"] = R(gap), ["ride"] = await Watch(s, ride, how) });
        _shot = null;
        Land();
        await Home(bot);
        Say("AFTER", new() { ["case"] = label, ["walked"] = R(await Walk(bot)), ["alive"] = !Dead(bot) });
    }

    /// <summary>The ride from the call on: its states, what it says of the way into the seat, how far the server has the rider from
    /// the seat, and how it ends. In <paramref name="how"/>: what ends it. "sit": the rider gets off after two seconds, so the creature
    /// lands first; "let go": they fall off then; "off", "die" and "gone": on the way into the seat.</summary>
    private async Task<JsonObject> Watch(Shot s, RideSnapshot ride, string how = "let go")
    {
        var start = s.RideAt ?? s.Clock;
        JsonArray states = [], arrivals = [];
        var (lastState, lastArrival, worst, seated) = ("", "", 0.0, 0);
        double? activeAt = null, endAsked = null, endedAt = null, high = null, low = null;
        var body = _flight!.Body;
        var result = new JsonObject { ["first"] = ride.Status.ToString(), ["first_reason"] = ride.Reason.ToString() };
        if (ride.Status == RideStatus.Refused) return result;
        await Until(() =>
        {
            var now = RideSeats.Inspect(ride.Id);
            var t = s.Clock - start;
            if ($"{now.Status} {now.Reason}" is var state && state != lastState) states.Add(new JsonArray(R(t), lastState = state));
            if ($"{now.Arrival.State}" is var arrival && arrival != lastArrival) arrivals.Add(new JsonArray(R(t), lastArrival = arrival, R(now.Arrival.Progress)));
            if (now.Status == RideStatus.Active)
            {
                activeAt ??= t;
                if (t - activeAt > 0.2 && endAsked == null && World.Exists(body) && World.Position(s.Bot.Entity) is { } feet)
                    (worst, seated) = (Math.Max(worst, feet.DistanceTo(Place(body))), seated + 1);
            }
            if (endAsked != null && now.Status != RideStatus.Ended && World.Position(body) is { } at) low = at.Y;
            if (endAsked == null && (how is "sit" or "let go" ? t >= 2 : t >= 0.17 && now.Arrival.State == AttachmentArrivalState.Easing || t >= 0.3))
            {
                (endAsked, high) = (t, World.Position(body)?.Y);
                switch (how)
                {
                    case "die": _ = Combat.Kill(s.Bot.Entity); break;
                    case "gone": Spawn.Destroy(body); break;
                    case "sit": RideSeats.End(ride.Id); break;
                    default: RideSeats.EndAs(ride.Id, RideExit.SafeFall); break;
                }
            }
            if (now.Status == RideStatus.Ended) endedAt ??= t;
            return endedAt is { } e && t > e + 0.5 || t > (how == "sit" ? 30 : 8);
        }, 45);
        var last = RideSeats.Inspect(ride.Id);
        result["states"] = states;
        result["arrivals"] = arrivals;
        (result["active_at"], result["asked_at"], result["ended_at"]) = (R(activeAt), R(endAsked), R(endedAt));
        (result["off_seat"], result["seated_steps"], result["sank"]) = (R(worst), seated, R(high - low));
        (result["last"], result["last_reason"], result["last_arrival"]) = (last.Status.ToString(), last.Reason.ToString(), last.Arrival.State.ToString());
        return result;
    }

    /// <summary>The number of the body that went away is given to another thing: the old point must stay over.</summary>
    private async Task<JsonObject> Reuse(Shot s, EntityId old)
    {
        var (tries, same) = (0, false);
        List<EntityId> made = [];
        var said = s.Changes.Count;
        for (; tries < 64 && !same; tries++)
        {
            var e = await Spawn.Entity(Plain(), By(s.Bot.Home, new(6, 0, 6)), 0, new SpawnOptions { Tag = "grapple-lab", Flags = SpawnFlags.Transient });
            made.Add(e);
            same = e.Value == old.Value;
        }
        await Steps(60);
        var result = new JsonObject { ["same_number"] = same, ["tries"] = tries, ["point_active"] = s.Anchor!.Active, ["more_changes"] = s.Changes.Count - said, ["hook"] = HookState(s.Bot.Entity) };
        foreach (var e in made) Spawn.Destroy(e);
        return result;
    }

    // ---- what is left ----

    private JsonObject Left(Bot bot) => new()
    {
        ["hook"] = HookState(bot.Entity), ["own"] = GrappleAnchors.Own().Count, ["installed"] = Installed(), ["alive"] = !Dead(bot), ["at"] = At(Where(bot)),
    };

    /// <summary>Whether Kiln's program hooks for points are in. Null when this Kiln has no such thing under that name.</summary>
    private static bool? Installed() => typeof(GrappleAnchors).Assembly.GetType("Kiln.GrappleStages")
        ?.GetProperty("Installed", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)?.GetValue(null) as bool?;

    private static string HookState(EntityId bot)
    {
        if (World.ReadBytes(bot, "HookShot") is not { } bytes) return "";
        var type = GameTypes.Find("keen::ecs::HookShot") ?? throw new InvalidOperationException("no type HookShot");
        var value = bytes[(type.Field("hookShotState") ?? throw new InvalidOperationException("no HookShot.hookShotState")).Offset];
        return GameTypes.Find("keen::ecs::HookShotState")!.EnumValues.FirstOrDefault(v => v.Value == value).Name ?? value.ToString(CultureInfo.InvariantCulture);
    }

    private static List<string> Bag(Bot bot) => Items.Read(bot.Entity) is { } bag
        ? [.. bag.Slots.Where(x => !x.IsEmpty).Select(x => $"{x.Slot} {x.Item} {x.Count}")] : [];

    private static string? Hex(Bot bot, string component) => World.ReadBytes(bot.Entity, component) is { } b ? Convert.ToHexString(b.AsSpan(0, Math.Min(b.Length, 160))) : null;

    private static JsonObject? Told(Flight? f) => f is null ? null : new() { ["t"] = R(f.T), ["refused"] = f.Refused, ["why"] = f.Why };

    private static WorldPosition? End(Shot s) => s.Changes[^1] is JsonObject c && c["feet"] is JsonArray p
        ? new(p[0]!.GetValue<double>(), p[1]!.GetValue<double>(), p[2]!.GetValue<double>()) : null;

    // ---- the bot ----

    private async Task Home(Bot bot)
    {
        if (Dead(bot))
        {
            await Players.Revive(bot.Entity, 1);
            await Until(() => !Dead(bot), 10);
        }
        if (Where(bot).DistanceTo(bot.Home) > 0.3) await Teleport.To(bot.Entity, bot.Home, new TeleportOptions { FindGround = true });
        await Still(bot);
        await Steps(60);  // the game's second between two throws, and stamina
        if (Dead(bot)) throw new InvalidOperationException("the bot is dead and does not get up");
        if (Where(bot).DistanceTo(bot.Home) > 3) throw new InvalidOperationException($"the bot does not stand where it should: {Where(bot)}, meant {bot.Home}");
    }

    private async Task Still(Bot bot)
    {
        var (last, still) = (Where(bot), 0);
        if (!await Until(() =>
        {
            var p = Where(bot);
            still = p.DistanceTo(last) < 0.01 ? still + 1 : 0;
            last = p;
            return still >= 30;
        }, 20)) throw new InvalidOperationException($"the bot does not come to rest: {last}");
    }

    /// <summary>Metres walked with the forward key held for a moment, as a player whose controls are free.</summary>
    private async Task<double> Walk(Bot bot)
    {
        var from = Where(bot);
        LabBots.SetDriveInput(bot.Id, 0, 1);
        await Steps(45);
        LabBots.SetDriveInput(bot.Id, 0, 0);
        return Where(bot).DistanceTo(from);
    }

    // The game sends the hook along the camera, and Kiln offers a point the player looks at.
    private static void Look(Bot bot, WorldPosition feet, WorldPosition at)
    {
        var eye = feet with { Y = feet.Y + 1.7 };
        double dx = at.X - eye.X, dy = at.Y - eye.Y, dz = at.Z - eye.Z;
        LabBots.SetCamera(bot.Id, eye, Quaternion.CreateFromYawPitchRoll((float)Math.Atan2(dx, dz), (float)Math.Atan2(-dy, double.Hypot(dx, dz)), 0));
    }

    private void Press(Bot? bot, ulong bits)
    {
        if (bot != null) _presser = bot;
        _want = bot == null ? 0 : bits;
    }

    private ulong _want;

    // The server's programs read a player's buttons from here, and from nothing else. Only our own bits are touched.
    private void Buttons()
    {
        if (_presser is not { } b || _want == 0 && _held == 0) return;
        var type = GameTypes.Find("PlayerInput")!;
        var client = type.Field("fromClient") ?? throw new InvalidOperationException("no PlayerInput.fromClient");
        var at = client.Offset + (client.Type.Resolved.Field("digitalInput") ?? throw new InvalidOperationException("no digitalInput")).Offset;
        if (World.ReadBytes(b.Entity, "PlayerInput") is not { } bytes) return;
        var now = Unsafe.ReadUnaligned<ulong>(ref bytes[at]);
        World.WriteRaw(b.Entity, "PlayerInput", at, now & ~_held | _want);
        _held = _want;
    }

    private static ulong Bit(string name) => 1UL << (int)GameTypes.Find("PlayerInputType")!.EnumValues.Single(v => v.Name == name).Value;

    private static bool Dead(Bot bot) => PlayerStates.Is(bot.Entity, PlayerStateId.Dead);

    // ---- the creature ----

    private async Task<Flight> Fly(Func<double, WorldPosition> path, double from)
    {
        var flyer = await Put(Flyer, path(from));
        if (!await Until(() => World.Has(flyer, "DynamicFlying"), 15)) throw new InvalidOperationException("the creature got no flight body");
        await Steps(100);
        var asked = CreatureControl.Acquire(EntityRef.Of(flyer), ControlRole.PetFollow, CreatureControl.NewRequestId());
        if (!asked.Ok) throw new InvalidOperationException($"no control of the creature: {asked.Reason}");
        var active = await CreatureControl.WaitActive(asked.Lease, 5);
        if (!active.Ok || CreatureControl.Inspect(asked.Lease) is not { } grant) throw new InvalidOperationException($"the control never became active: {active.Reason}");
        var start = CreatureControl.StartFlight(grant, new FlightProfile(24, 8, 30, float.PositiveInfinity));
        if (!await Until(() => CreatureControl.InspectFlight(grant).Phase == FlightPhase.Airborne, 15))
            throw new InvalidOperationException($"the creature did not take off: {start.Result}, {CreatureControl.InspectFlight(grant).Phase}");
        var f = _flight = new Flight(flyer, asked.Lease, grant, path, from);
        if (!await Until(() => Where(flyer).DistanceTo(path(from)) < 0.5, 10))
            throw new InvalidOperationException($"the creature did not get to its start: {Where(flyer)}, meant {path(from)}, {f.Refused} orders refused ({f.Why})");
        return f;
    }

    private readonly List<EntityId> _made = [];

    private async Task<EntityId> Put(string template, WorldPosition at)
    {
        var e = await Spawn.Entity(template, at, 0, new SpawnOptions { Tag = "grapple-lab", Flags = SpawnFlags.Transient });
        _made.Add(e);
        return e;
    }

    private void Land()
    {
        if (_flight is { } f) _ = CreatureControl.Release(f.Lease);
        _flight = null;
        foreach (var e in _made)
            if (World.Exists(e)) Spawn.Destroy(e);
        _made.Clear();
    }

    private static string? _plain;

    // a prop the game itself gives no prompt
    private static string Plain() => _plain ??= Content.Templates.Where(t => t.Name.StartsWith("Prop_Deco", StringComparison.Ordinal))
        .Select(t => t.Name).Order(StringComparer.Ordinal).First();

    // ---- the ground ----

    /// <summary>The first direction in which nothing of the terrain is within 3 m of the way, or the first one with Clear = false.</summary>
    private async Task<(Func<double, WorldPosition> Path, bool Clear)> Clear(Bot bot, Func<Vector3, Func<double, WorldPosition>> way, double from, double to,
        Func<Vector3, Func<double, WorldPosition>>? other = null)
    {
        for (var i = 0; i < 8; i++)
        {
            var (sin, cos) = MathF.SinCos(i * MathF.PI / 4);
            foreach (var path in other is null ? new[] { way(new(cos, 0, sin)) } : [way(new(cos, 0, sin)), other(new(cos, 0, sin))])
            {
                var ok = true;
                for (var t = from; ok && t <= to; t += 0.4) ok = await Air(path(t));
                // and the player's line to the throw
                for (var k = 0.2; ok && k < 1; k += 0.2)
                    ok = await Air(By(bot.Home, Way(bot.Home, path(Math.Max(0, from))) * (float)k + 1.5f * Vector3.UnitY), 0.6);
                if (ok) return (path, true);
            }
        }
        return (way(Vector3.UnitX), false);
    }

    private static async Task<bool> Air(WorldPosition p, double height = 3)
    {
        var box = Build.BoxAround(p, 0.6, height, 0.6);
        if (!Build.TryRead(box, out var cells) || cells is not { Length: > 0 })
        {
            await Build.Load(box);
            if (!Build.TryRead(box, out cells) || cells is not { Length: > 0 }) return false;
        }
        return cells.All(c => c.IsAir);
    }

    private static async Task<double> Floor(WorldPosition near)
    {
        var box = Build.BoxAround(near, 0.1, 48, 0.1);
        if (!Build.TryRead(box, out var cells) || cells is not { Length: > 0 })
        {
            await Build.Load(box);
            if (!Build.TryRead(box, out cells) || cells is not { Length: > 0 }) throw new InvalidOperationException($"no terrain read at {near}");
        }
        var top = Array.FindLastIndex(cells, c => !c.IsAir);
        if (top < 0) throw new InvalidOperationException($"no ground within 48 m above and below {near}");
        var layer = top / (box.SizeX * box.SizeZ);
        if (layer >= box.SizeY - 2) throw new InvalidOperationException($"no open ground at {near}: rock 48 m up");
        return Build.CornerOf(new CellPos(box.X, box.Y + layer, box.Z)).Y + Build.Grid!.CellSize;
    }

    // ---- small things ----

    private async Task Steps(int n)
    {
        for (var i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    /// <summary>Waits for something, at most so many seconds of the machine's clock.</summary>
    private async Task<bool> Until(Func<bool> met, double seconds)
    {
        var end = Environment.TickCount64 + (long)(seconds * 1000);
        while (!met())
        {
            if (Environment.TickCount64 > end) return met();
            await Context.Scheduler.NextTick();
        }
        return true;
    }

    private static WorldPosition Where(Bot bot) => Where(bot.Entity);
    private static WorldPosition Where(EntityId e) => World.Position(e) ?? throw new InvalidOperationException($"{e} has no place");
    private static WorldPosition Place(EntityId body) => World.Transform(body) is { } t ? By(t.Position, Vector3.Transform(SeatAt, t.Rotation)) : throw new InvalidOperationException($"{body} has no place");
    private static WorldPosition By(WorldPosition p, Vector3 way) => new(p.X + way.X, p.Y + way.Y, p.Z + way.Z);
    private static Vector3 Way(WorldPosition a, WorldPosition b) => new((float)(b.X - a.X), (float)(b.Y - a.Y), (float)(b.Z - a.Z));
    private static Vector3 Flat(Vector3 v) => Vector3.Normalize(v with { Y = 0 });
    private static Vector3 Side(Vector3 u) => new(-u.Z, 0, u.X);
    private static double R(double v) => Math.Round(v, 3);
    private static double? R(double? v) => v is { } x ? R(x) : null;
    private static JsonArray At(WorldPosition p) => new(R(p.X), R(p.Y), R(p.Z));
}
