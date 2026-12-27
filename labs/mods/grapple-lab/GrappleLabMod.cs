// SPDX-License-Identifier: MIT
// Lab probe. A bot stands on open ground with the grappling hook in its slot. "gl CASE" gives it a point to pull to (or none), looks at
// the point, presses the hook's button as a player does and writes down what the server says until it is over. It judges nothing: what a
// case saw is one line "grapple-lab: PULL|STOCK|GONE|RIDE|QUIET|AFTER {json}", then "DONE". "FAILED" is only said when the case could not be set up.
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
        public readonly JsonArray Hits = [];            // what struck the player since the hook took hold: seconds, damage
        public readonly System.Diagnostics.Stopwatch Pulled = new();
        public int Steps;                               // of the server while it pulled
        public GrappleAnchor? Anchor;
        public WorldPosition? Eyes;                     // looks there and not at the point
        public Action? Pressed;                         // in the step in which the button goes down
        public int? Stamina, Least;                     // before the throw, and the least after it
        public uint Hangs;                              // what the game's hook hung on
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
    private (GrappleAnchor Anchor, Func<double, WorldPosition> Path)? _ring;  // a free point on a creature's way, without the creature
    private Bot? _presser;
    private ulong _held;
    private string? _busy;

    private void Say(string kind, JsonObject? data = null) => Log.Info($"grapple-lab: {kind} {data?.ToJsonString()}".TrimEnd());

    public override void OnLoad()
    {
        Context.Tick.Pre += Pre;
        // A blow in the middle of a pull can end it, and then the end says nothing about the hook.
        Events.On<EntityDamagedEvent>(e =>
        {
            if (_shot is { HeldAt: { } held } s && (e.Target == s.Bot.Entity || e.RootTarget == s.Bot.Entity) && s.Hits.Count < 50)
                s.Hits.Add(new JsonArray(R(s.Clock - held), e.Amount));
        });
        Commands.Register("gl", ctx =>
        {
            if (!ctx.Source.IsPlayer || ctx.Count == 0) { ctx.Reply("for a player"); return; }
            _ = Do(ctx.Source.Player, ctx.Args.ToArray());
            ctx.Reply("started");
        }, CommandPermission.Everyone, "ready|none|free|moved|ring|straight|circle|coming|crossing|leaving|dispose|expire|kill|die|travel|again|drop|reload|stock|beside|gone|after|catch sit/off/die/gone [NAME]",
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
                    case "stock" or "beside": await Stock(bot, a[0]); break;
                    case "gone": await Gone(bot); break;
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
            (_shot, _away, _ring, _busy) = (null, null, null, null);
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
        if (_ring is { } ring && ring.Anchor.Active && _shot is { } turning) ring.Anchor.Move(ring.Path(turning.Clock));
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
        if (hook is not ("Invalid" or "") && Anchored(s.Bot.Entity) is var on and not 0) s.Hangs = on;
        if (s.Eyes is null && s.Anchor is null) return;  // "none" presses by itself
        // a player whose connection is lost has a place for a while longer and is still on the list of bots, but has no controls
        if (feet is not { } at || LabBots.Info(s.Bot.Id) is not { InGame: true }) { Press(null, 0); return; }
        if (s.Eyes is { } eyes) Look(s.Bot, at, eyes);
        else if (s.Anchor is { Active: true } point) Look(s.Bot, at, point.Position);
        var stamina = PlayerStates.Read(s.Bot.Entity)?.Stamina;
        if (s.Presses == 0) s.Stamina = s.Least = stamina;
        else if (stamina < s.Least) s.Least = stamina;
        if (s.HeldAt is { } held)
        {
            Press(null, 0);
            if (s.EndedAt is null)
            {
                s.Speeds.Add(s.Anchor!.Velocity.Length());
                s.Pulled.Start();
                s.Steps++;
                if (s.Way.Count < 200) s.Way.Add(new JsonArray(R(s.Clock - held), At(at), At(s.Anchor!.Position)));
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
        (s.Down, s.ThrownFrom) = (s.Clock, at.DistanceTo(s.Eyes ?? s.Anchor!.Position));
        s.Presses++;
        Press(s.Bot, Bit("ContextualAction"));
        s.Pressed?.Invoke();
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
        s.Pulled.Stop();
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
        Settings.Set("pacifyAllEnemies", true);  // those that come later than the ones killed below
        await Teleport.To(bot.Entity, at with { Y = await Floor(at) + 0.5 }, new TeleportOptions { FindGround = true });
        await Still(bot);
        bot.Home = Where(bot);
        // Kiln offers a point to a player whose look it knows. A bot has one from the first order on.
        LabBots.SetDriveInput(bot.Id, 0, 0);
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
            switch (how)
            {
                case "free" or "moved":
                {
                    var up = await Clear(bot, u => _ => By(bot.Home, u * 11.5f + 8 * Vector3.UnitY), 0, 0.1);
                    clear = up.Clear;
                    s.Anchor = GrappleAnchors.Add(up.Path(0), c => Changed(s, c));
                    if (how == "moved") (s.Now, seconds) = (_ => false, 13);
                    break;
                }
                case "ring":
                {
                    var ring = await Clear(bot, u => Course(bot, "circle", u, 1), 0, 7, u => Course(bot, "circle", u, -1));
                    clear = ring.Clear;
                    s.Anchor = GrappleAnchors.Add(ring.Path(0), c => Changed(s, c));
                    _ring = (s.Anchor, ring.Path);
                    s.Now = t => t >= 2;
                    seconds = 14;
                    break;
                }
                case "dispose" or "expire" or "die" or "travel" or "drop" or "reload" or "straight":
                {
                    // flies off as fast as a point may, so that the pull lasts about four seconds
                    var off = await Clear(bot, u => t => By(bot.Home, u * 19 + 12 * Vector3.UnitY + Off(u) * (float)Math.Max(0, t)), 0, how == "straight" ? 12 : 5);
                    if (how == "straight") seconds = 30;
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
                    var post = await Put(Plain(), spot.Path(0) with { Y = bot.Home.Y });
                    await Steps(30);
                    s.Anchor = GrappleAnchors.Attach(EntityRef.Of(post), c => Changed(s, c), new() { Offset = new(0, 14, 0) });
                    s.After = (0.3, () => Spawn.Destroy(post));
                    break;
                }
                default:
                {
                    var way = await Clear(bot, u => Course(bot, how, u, 1), how == "circle" ? 0 : -1.5, 7, u => Course(bot, how, u, -1));
                    clear = way.Clear;
                    var f = _flight = await Fly(way.Path, how == "circle" ? 0 : -1.5);
                    // From below the creature's own body is between the player and the seat on its back: there the point has to reach through it.
                    s.Anchor = GrappleAnchors.Attach(EntityRef.Of(f.Body), c => Changed(s, c), new() { Offset = SeatAt, ArrivalDistance = how == "circle" ? 4.5 : 1 });
                    (s.Now, s.Again) = (_ => f.T >= (how == "circle" ? 2 : 0), how == "circle");
                    if (how == "kill") s.After = (0.6, () => _ = Combat.Kill(f.Body));
                    else s.Seat = () => Seat(f.Body);
                    f.Go = true;
                    seconds = 14;
                    break;
                }
            }
            // a throw from here on
            if (how is "dispose" or "expire" or "die" or "travel" or "drop" or "reload" or "straight") _away = null;
            _shot = s;
            double? taken = null;
            if (how == "moved")
            {
                // The point stays offered: the player looks at it, is taken two metres aside, looks on, and throws only then.
                await Until(() => s.Clock >= 0.8, 10);
                Say("LOOKS");
                await Until(() => s.Clock >= 2, 10);
                var from = Where(bot);
                await Teleport.To(bot.Entity, By(bot.Home, 2 * Side(Flat(Way(bot.Home, s.Anchor!.Position)))), new TeleportOptions { FindGround = true });
                await Still(bot);
                taken = from.DistanceTo(Where(bot));
                var on = s.Clock + 0.6;
                s.Now = t => t >= on;
            }
            var watched = await Until(() =>
            {
                if (s.HeldAt != null && _away == null && s.EndedAt == null && how is "dispose" or "die" or "travel" or "drop" or "reload" or "expire" or "straight" && s.Anchor!.Active)
                    _away = (s.Anchor, Off(Flat(Way(bot.Home, s.Anchor.Position))));
                return s.EndedAt != null || !World.Exists(bot.Entity) || s.Clock > seconds;
            }, seconds + 20);
            if (s.HeldAt == null && round < (GrappleAnchors.CanUse(bot.Entity) ? 3 : 1) && World.Exists(bot.Entity))
            {
                Say("MISSED", new() { ["case"] = how, ["round"] = round, ["can_use"] = GrappleAnchors.CanUse(bot.Entity), ["presses"] = s.Presses, ["thrown_from"] = R(s.ThrownFrom),
                    ["flight"] = Told(_flight), ["offered"] = Offered(bot), ["stamina"] = new JsonArray(s.Stamina, s.Least), ["hook"] = s.Hook.DeepClone() });
                s.Anchor!.Dispose();
                (_shot, _ring) = (null, null);
                Land();
                await Home(bot);
                continue;
            }

            // what comes after the end: nothing, or the ride
            var ride = s.Ride is { } r ? await Watch(s, r) : null;
            var over = s.Clock;
            await Until(() => s.Clock > over + 1, 5);
            var still = s.Anchor!.Active;
            s.Anchor.Dispose();
            (_away, _ring) = (null, null);
            var gone = await Until(() => Installed() == false && HookState(bot.Entity) is "Invalid" or "", 3);
            var left = World.Exists(bot.Entity) ? Left(bot) : null;
            var result = new JsonObject
            {
                ["case"] = how, ["round"] = round, ["clear"] = clear, ["taken"] = R(taken), ["ended"] = watched && s.EndedAt != null, ["presses"] = s.Presses, ["thrown_from"] = R(s.ThrownFrom), ["stamina"] = new JsonArray(s.Stamina, s.Least),
                ["changes"] = s.Changes.DeepClone(), ["speed"] = R(s.Speeds.Order().ElementAtOrDefault(s.Speeds.Count / 2)), ["fastest"] = R(s.Speeds.DefaultIfEmpty().Max()), ["far"] = s.HeldAt != null && End(s) is { } e ? R(s.Stood.DistanceTo(e)) : null,
                ["hook"] = s.Hook.DeepClone(), ["point_left"] = still, ["let_go"] = gone, ["flight"] = Told(_flight), ["ride"] = ride,
                ["left"] = left, ["way"] = s.Way.DeepClone(), ["hits"] = s.Hits.DeepClone(),
                ["rate"] = s.Pulled.Elapsed.TotalSeconds > 0.2 ? R(s.Steps / s.Pulled.Elapsed.TotalSeconds) : null,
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

    /// <summary>One of the game's own hook points, and in "beside" a point of this mod next to it. The player looks at the game's.</summary>
    private async Task Stock(Bot bot, string how)
    {
        var at = By(bot.Home, new(9, 6, 0));
        var own = await Put("Hookshot_Target01_front", at);
        await Steps(60);
        var s = new Shot(bot, how) { Eyes = Where(own), Again = false, Now = t => t >= 1.5 };
        if (how == "beside") s.Anchor = GrappleAnchors.Add(By(at, 1.2f * Vector3.UnitZ), c => Changed(s, c));
        _shot = s;
        var offered = "";
        var nearest = double.PositiveInfinity;
        await Until(() =>
        {
            if (s.Clock < 1.4) offered = Offered(bot);
            nearest = Math.Min(nearest, Where(bot).DistanceTo(at));
            return s.Clock > 5;
        }, 20);
        s.Anchor?.Dispose();
        Say("STOCK", new() { ["case"] = how, ["stock"] = own.Value, ["offered"] = offered, ["hung_on"] = s.Hangs, ["nearest"] = R(nearest), ["thrown_from"] = R(s.ThrownFrom),
            ["told"] = s.Changes.DeepClone(), ["hook"] = s.Hook.DeepClone(), ["stamina"] = new JsonArray(s.Stamina, s.Least) });
        _shot = null;
        Land();
        await Home(bot);
    }

    /// <summary>The point goes away around the step in which the button goes down: one step before it, in it, one and two steps after it.</summary>
    private async Task Gone(Bot bot)
    {
        foreach (var steps in new[] { -1, 0, 1, 2 })
        {
            var up = await Clear(bot, u => _ => By(bot.Home, u * 11.5f + 8 * Vector3.UnitY), 0, 0.1);
            var s = new Shot(bot, $"gone {steps}") { Again = false };
            var point = s.Anchor = GrappleAnchors.Add(up.Path(0), c => Changed(s, c));
            var (left, before) = (-1, "");
            // looked at first: `before` is what was on offer while nothing was pressed
            s.Now = t => t >= 1.5 && (steps >= 0 || !point.Active);
            if (steps >= 0) s.Pressed = () => left = steps;
            _shot = s;
            await Until(() => s.Clock >= 1.4, 10);
            before = Offered(bot);
            // from here on step by step: this runs once in each, after the button's
            await Until(() =>
            {
                if (steps < 0 ? s.Clock >= 1.5 : left >= 0 && left-- == 0) point.Dispose();
                return s.Clock > 4;
            }, 20);
            point.Dispose();
            Say("GONE", new() { ["case"] = s.Label, ["steps"] = steps, ["clear"] = up.Clear, ["offered"] = before, ["after"] = Offered(bot), ["presses"] = s.Presses,
                ["told"] = s.Changes.DeepClone(), ["hook"] = s.Hook.DeepClone(), ["stamina"] = new JsonArray(s.Stamina, s.Least), ["left"] = Left(bot) });
            _shot = null;
            await Home(bot);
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
    /// the seat, and how it ends. In <paramref name="how"/>: what ends it, on the way into the seat, or ("sit") after two seconds. The rider
    /// lets go in the air: to get off is to land first, and that is not every creature's and not every place's.</summary>
    private async Task<JsonObject> Watch(Shot s, RideSnapshot ride, string how = "sit")
    {
        var start = s.RideAt ?? s.Clock;
        JsonArray states = [], arrivals = [];
        var (lastState, lastArrival, worst, seated) = ("", "", 0.0, 0);
        double? activeAt = null, endAsked = null, endedAt = null;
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
            if (endAsked == null && (how == "sit" ? t >= 2 : t >= 0.17 && now.Arrival.State == AttachmentArrivalState.Easing || t >= 0.3))
            {
                endAsked = t;
                switch (how)
                {
                    case "die": _ = Combat.Kill(s.Bot.Entity); break;
                    case "gone": Spawn.Destroy(body); break;
                    default: RideSeats.EndAs(ride.Id, RideExit.SafeFall); break;
                }
            }
            if (now.Status == RideStatus.Ended) endedAt ??= t;
            return endedAt is { } e && t > e + 0.5 || t > 8;
        }, 20);
        var last = RideSeats.Inspect(ride.Id);
        result["states"] = states;
        result["arrivals"] = arrivals;
        (result["active_at"], result["asked_at"], result["ended_at"]) = (R(activeAt), R(endAsked), R(endedAt));
        (result["off_seat"], result["seated_steps"]) = (R(worst), seated);
        (result["last"], result["last_reason"], result["last_arrival"]) = (last.Status.ToString(), last.Reason.ToString(), last.Arrival.State.ToString());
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

    private static int At(string type, string field) => (GameTypes.Find("keen::ecs::" + type)?.Field(field) ?? throw new InvalidOperationException($"no {type}.{field}")).Offset;
    private static uint Number(EntityId e, string component, int at) => World.ReadBytes(e, component) is { } b ? Unsafe.ReadUnaligned<uint>(ref b[at]) : 0;

    /// <summary>What the player could throw at: the number in the game's best offer, and in its slot for the hook.</summary>
    private static string Offered(Bot bot)
    {
        var slot = (int)GameTypes.Find("keen::ecs::TargetType")!.EnumValues.Single(v => v.Name == "Hook").Value * GameTypes.Find("keen::ecs::TargetInfo")!.Size;
        return $"{Number(bot.Entity, "HookShotTargeting", At("HookShotTargeting", "bestInteractionOffer") + At("HookShotInteractionOffer", "hookEntityId"))} / " +
            Number(bot.Entity, "SelectedTargets", At("SelectedTargets", "targets") + slot + At("TargetInfo", "targetEntityId"));
    }

    private static uint Anchored(EntityId bot) => Number(bot, "HookShot", At("HookShot", "anchorEntityId"));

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
        // A bot that comes from a pull may slide on for some metres where it is put down.
        for (var n = 0; n < 4 && (n == 0 || Where(bot).DistanceTo(bot.Home) > 1); n++)
        {
            if (Where(bot).DistanceTo(bot.Home) > 0.3) await Teleport.To(bot.Entity, bot.Home, new TeleportOptions { FindGround = true });
            await Still(bot);
        }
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
