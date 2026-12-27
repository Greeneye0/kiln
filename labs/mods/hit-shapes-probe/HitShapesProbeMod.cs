// SPDX-License-Identifier: MIT
// Lab probe. "hs WHAT" does one thing with creatures that have hit shapes, beside the bot that asks for it, and writes down what the server says: one line
// "hit-shapes-probe: KIND {json}", then "DONE". It judges nothing. "FAILED" is only said when a case could not be set up. Places are metres of the world.
//   target             the creature `aim`: a head, a body and a tail that stand far apart
//   aim PART METRES    that creature is put so that this part is so far in front of the bot, with nothing else of it on the way
//   hits               what Kiln told of the hits since the last `aim`
//   part NAME on|off   switches a part, and reads it back in both ways
//   only NAME|all      this part is on and the others are off, or all are on: a swing and a fire bolt reach more than one, and then the strongest hit counts
//   blasts             see Blasts.cs
//   follow ground|air  a creature that bends to and fro, or one that flies a circle: the parts on two joints, and beside them two things
//                      that the game itself holds on these joints
//   leave kill|remove  four creatures with 30 parts each die or are taken away: what is left
//   put many|plain N   creatures with or without parts that move and stay. "away" takes all away
//   go HOW KIND        one creature that stands, walks or flies a circle, and all of it is sent to Kiln's fake player. many, plain: with hit shapes
//                      or none. sent, quiet: things without a picture hang on it, of the lab mod hung-things. The place of a `sent` one is sent
//   keep               two creatures that outlive this mod, `many` and `aim`, and one that does not
//   back MANY AIM GONE after the mod was loaded again: how they are. Then `aim` is the target for `aim PART METRES`
//   end                all are taken away: what is left
using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using Kiln;

namespace HitShapesProbe;

public sealed partial class HitShapesProbeMod : Mod
{
    private const string Id = "hit-shapes-probe";
    private const int Many = 30;  // parts of the creature `many`
    // A part's own place is its joint. The shapes of `aim` lie beside theirs, as blocks/creatures.json says
    private static readonly Dictionary<string, Vector3> Centers = new() { ["head"] = new(0, -0.75f, 2.6f), ["body"] = new(0, -0.35f, 0), ["tail"] = new(0, 0.05f, -2.6f) };
    private static readonly string[] Joints = ["at_head", "at_hand_r"];  // each both a part and an attachment point of `many`

    private readonly record struct Sample(WorldPosition Body, WorldPosition[] Parts, WorldPosition[] Things);

    private readonly List<EntityId> _made = [], _hung = [];
    private readonly List<IDisposable> _hears = [];
    private JsonArray _hurt = [], _damaged = [], _pushed = [];
    private EntityId _aim;
    private Dictionary<EntityId, string> _names = [];  // of the parts, as they were when the probe began to listen

    private EntityId _flyer;
    private ControlLeaseSnapshot? _grant;
    private WorldPosition _middle;
    private double _angle;
    private int _refused;
    private Action? _sample;
    private bool _busy, _walks, _fake;
    private long _creates;  // that fake players were sent before

    private void Say(string kind, JsonObject? data = null) => Log.Info($"{Id}: {kind} {data?.ToJsonString()}".TrimEnd());

    public override void OnLoad() => Commands.Register("hs", ctx =>
    {
        if (!ctx.Source.IsPlayer || ctx.Count == 0) { ctx.Reply("for a player"); return; }
        _ = Do(ctx.Source.Player, ctx.Args.ToArray());
        ctx.Reply("started");
    }, CommandPermission.Everyone, "target | aim PART METRES | hits | part NAME on|off | only NAME|all | every on|off | blasts | follow ground|air | leave kill|remove | put many|plain N | go stand|walk|fly many|plain|sent|quiet | away | keep | back MANY AIM GONE | end",
        "lab: creatures with hit shapes");

    public override void OnUnload()
    {
        Deaf();
        Fly(false);
        Watch(null);
    }

    private async Task Do(EntityId bot, string[] a)
    {
        try
        {
            if (_busy) throw new InvalidOperationException("the last one is not over");
            _busy = true;
            switch (a[0])
            {
                case "target": await Target(bot); break;
                case "aim": await Aim(bot, a[1], double.Parse(a[2], CultureInfo.InvariantCulture)); break;
                case "hits": Say("HITS", new() { ["hurt"] = _hurt.DeepClone(), ["damaged"] = _damaged.DeepClone() }); break;
                case "part": await Part(a[1], a[2] == "on"); break;
                case "only": await Alone(a[1]); break;
                case "every": await Every(a[1] == "on"); break;
                case "blasts": await Blasts(bot); break;
                case "follow": await Follow(bot, a[1] == "air"); break;
                case "leave": await Leave(bot, a[1] == "kill"); break;
                case "put": await Put(bot, a[1], int.Parse(a[2], CultureInfo.InvariantCulture)); break;
                case "go": await Go(bot, a[1], a[2]); break;
                case "away": await Away(); break;
                case "keep": await Keep(bot); break;
                case "back": await Back(bot, new(uint.Parse(a[1], CultureInfo.InvariantCulture)), new(uint.Parse(a[2], CultureInfo.InvariantCulture)), new(uint.Parse(a[3], CultureInfo.InvariantCulture))); break;
                case "end": await Away(); await Steps(90); Say("END", Count(bot)); break;
                default: throw new ArgumentException($"what is '{a[0]}'?");
            }
            Say("DONE");
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Say("FAILED", new() { ["asked"] = string.Join(' ', a), ["why"] = $"{e.GetType().Name}: {e.Message}" });
        }
        finally { _busy = false; }
    }

    // ---- hits ----

    /// <summary>Writes down what is told of hits on this creature. Without <paramref name="before"/> no mod listens to a hit before it lands.</summary>
    private void Hear(EntityId body, bool before)
    {
        Deaf();
        (_hurt, _damaged, _pushed) = ([], [], []);
        _names = CreatureHitShapes.Get(body).ToDictionary(p => p.PartEntity, p => p.Name ?? "");
        string Name(EntityId part) => part == body ? "(the creature)" : _names.GetValueOrDefault(part, "(unknown)");
        if (before)
        {
            _hears.Add(Events.On<EntityHurtEvent>(e =>
            {
                if (e.Target != body) return;
                _hurt.Add(new JsonObject
                {
                    ["name"] = e.HitShapeName, ["factor"] = Math.Round(e.HitShapeDamageFactor, 3), ["part"] = Name(e.Part), ["amount"] = e.OriginalAmount,
                    ["crit"] = (e.Flags & HitFlags.Crit) != 0, ["by"] = e.OwnerPlayer.Value, ["blow"] = e.ImpactId, ["at"] = At(e.Position),
                });
                if (_forced is { } n) e.Amount = n;
            }));
            _hears.Add(Events.On<EntityKnockbackEvent>(e =>
            {
                if (e.Target == body) _pushed.Add(new JsonObject { ["name"] = e.HitShapeName, ["factor"] = Math.Round(e.HitShapeDamageFactor, 3), ["part"] = Name(e.Part) });
            }));
        }
        _hears.Add(Events.On<EntityDamagedEvent>(e =>
        {
            if (e.RootTarget == body || e.Target == body)
                _damaged.Add(new JsonObject { ["name"] = e.HitShapeName, ["factor"] = Math.Round(e.HitShapeDamageFactor, 3), ["amount"] = e.Amount });
        }));
    }

    private void Deaf()
    {
        foreach (var h in _hears) h.Dispose();
        _hears.Clear();
    }

    private async Task Target(EntityId bot)
    {
        await Away();
        _aim = await Make("aim", Beside(Where(bot), 0, 9));
        Creatures.Of(_aim).AiEnabled = false;
        var parts = await Parts(_aim, 3);
        Hear(_aim, true);
        Say("TARGET", new() { ["creature"] = _aim.Value, ["parts"] = Told(parts), ["health"] = Combat.GetHealth(_aim)?.Max });
    }

    private async Task Aim(EntityId bot, string name, double metres)
    {
        if (_aim.IsNone || !World.Exists(_aim)) throw new InvalidOperationException("there is no target");
        if (Combat.GetHealth(_aim) is { } h) Combat.SetHealth(_aim, h.Max);
        var (feet, body) = (Where(bot), Where(_aim));
        var way = Flat(body, ShapeOf(_aim, name));
        // from outside: the rest of the creature lies behind the part, or, for the one in the middle, to its left and right
        var ahead = way.Length() > 1 ? -Vector3.Normalize(way) : Side(Vector3.Normalize(Flat(body, ShapeOf(_aim, "head"))));
        var to = Along(feet, ahead * (float)metres - way);
        var moved = await Teleport.To(_aim, to with { Y = feet.Y + 0.5 }, new TeleportOptions { FindGround = true });
        await Still(_aim);
        (_hurt, _damaged) = ([], []);
        var at = ShapeOf(_aim, name);
        Say("AIM", new()
        {
            ["part"] = name, ["at"] = At(at), ["feet"] = At(Where(bot)), ["metres"] = R(Flat(Where(bot), at).Length()), ["higher"] = R(at.Y - Where(bot).Y),
            ["others"] = new JsonObject(CreatureHitShapes.Get(_aim).Where(p => p.Name != name)
                .Select(p => KeyValuePair.Create<string, JsonNode?>(p.Name ?? "", R(Flat(Where(bot), ShapeOf(_aim, p.Name ?? "")).Length())))),
            ["moved"] = moved.Ok,
        });
    }

    private async Task Part(string name, bool on)
    {
        var matched = CreatureHitShapes.SetEnabled(_aim, name, on);
        await Steps(10);
        Say("PART", new() { ["name"] = name, ["matched"] = matched, ["is_enabled"] = CreatureHitShapes.IsEnabled(_aim, name), ["parts"] = Told(CreatureHitShapes.Get(_aim)) });
    }

    private async Task Alone(string name)
    {
        foreach (var part in CreatureHitShapes.Get(_aim).Select(p => p.Name!).Distinct().ToArray()) CreatureHitShapes.SetEnabled(_aim, part, name == "all" || part == name);
        await Steps(10);
        Say("ONLY", new() { ["parts"] = Told(CreatureHitShapes.Get(_aim)) });
    }

    /// <summary>All parts of all creatures that `put` made, on or off. A part that is off has no collider; its entity stays, and Kiln goes on moving it.</summary>
    private async Task Every(bool on)
    {
        foreach (var body in _made)
            foreach (var part in CreatureHitShapes.Get(body).Select(p => p.Name!).Distinct().ToArray()) CreatureHitShapes.SetEnabled(body, part, on);
        await Steps(10);
        Say("EVERY", new() { ["on"] = on, ["creatures"] = _made.Count(World.Exists), ["parts"] = _made.Sum(b => CreatureHitShapes.Get(b).Count), ["active"] = _made.Sum(b => CreatureHitShapes.Get(b).Count(p => p.Active)) });
    }

    private static JsonArray Told(IEnumerable<LiveHitShape> parts) => new([.. parts.Select(p => (JsonNode)new JsonObject
    {
        ["name"] = p.Name, ["joint"] = p.Joint, ["factor"] = Math.Round(p.DamageFactor, 3), ["enabled"] = p.Enabled, ["active"] = p.Active, ["entity"] = p.PartEntity.Value,
    })]);

    // ---- do the parts follow their joints? ----

    private async Task Follow(EntityId bot, bool air)
    {
        await Away();
        var feet = Where(bot);
        var body = air ? await Make("flyer", feet with { X = feet.X + Circle, Y = feet.Y + 14 }, false) : await Make("many", Beside(feet, 0, 6));
        await Parts(body, Many);
        if (air)
        {
            (_flyer, _middle, _angle) = (body, feet with { Y = feet.Y + 14 }, 0);
            await TakeOff(body);
        }
        else Bend(body);
        var things = await Hold(body);
        var parts = Joints.Select(j => PartOf(body, j)).ToArray();
        List<Sample> seen = [];
        if (air) Fly(true);
        await Steps(60);
        Watch(() =>
        {
            if (World.Position(body) is not { } b) return;
            WorldPosition?[] all = [.. parts.Concat(things).Select(World.Position)];
            if (all.Any(p => p is null)) return;
            var known = all.Select(p => p!.Value).ToArray();
            seen.Add(new(b, known[..parts.Length], known[parts.Length..]));
        });
        await Steps(300);
        Watch(null);
        Fly(false);
        var said = new JsonObject { ["how"] = air ? "air" : "ground", ["steps"] = seen.Count, ["refused"] = _refused, ["way"] = R(Path(seen, s => s.Body)), ["joints"] = new JsonArray([.. Joints.Select((j, i) => (JsonNode)Compare(seen, i, j))]) };
        if (_grant is { } grant) _ = CreatureControl.Release(grant.Lease);
        _grant = null;
        await Away();
        Say("FOLLOW", said);
    }

    private static JsonObject Compare(List<Sample> seen, int i, string joint)
    {
        // The two are written at different moments of a step, so one of them may show the pose of the step before: all three ways are told
        double Gap(int later) => Enumerable.Range(1, Math.Max(0, seen.Count - 2)).Select(n => seen[n + later].Parts[i].DistanceTo(seen[n].Things[i])).DefaultIfEmpty(double.NaN).Max();
        var from = seen.Select(s => Way(s.Body, s.Parts[i])).ToList();
        return new()
        {
            ["joint"] = joint, ["gap"] = R(Gap(0)), ["gap_part_earlier"] = R(Gap(-1)), ["gap_part_later"] = R(Gap(1)),
            ["in_a_step"] = R(seen.Zip(seen.Skip(1), (a, b) => a.Parts[i].DistanceTo(b.Parts[i])).DefaultIfEmpty(0).Max()),
            ["about_the_body"] = R(from.Count == 0 ? 0 : from.Max(v => (v - from[0]).Length())), ["from_the_body"] = R(from.Count == 0 ? 0 : from.Average(v => v.Length())),
        };
    }

    /// <summary>One small thing on each joint, held there by the game's own attachments.</summary>
    private async Task<EntityId[]> Hold(EntityId body)
    {
        var points = Handle("many").AttachmentPoints;
        var twig = Items.Lookup("Material_T1_Twigs") ?? throw new InvalidOperationException("no twigs in this game");
        var out_ = new List<EntityId>();
        foreach (var joint in Joints)
        {
            var thing = await Spawn.Item(twig.Id.Value, 1, Along(Where(body), Vector3.UnitY), options: new SpawnOptions { Flags = SpawnFlags.Transient, Tag = Id });
            _made.Add(thing);
            var held = await Attach(body, thing, points[joint].Slot);
            if (!await Until(() => held.Current.Status != AttachmentStatus.Pending, 5) || held.Current.Status != AttachmentStatus.Active)
                throw new InvalidOperationException($"nothing is held on {joint}: {held.Current.Status}, {held.Current.Reason}");
            out_.Add(thing);
        }
        return [.. out_];
    }

    private async Task<AttachmentHandle> Attach(EntityId body, EntityId thing, Slot slot)
    {
        if (Attachments.Capture(EntityRef.Of(body)) is not { } parent || Attachments.Capture(EntityRef.Of(thing)) is not { } child)
            throw new InvalidOperationException("the creature or the thing can't be captured");
        var relation = new AttachmentRelation(parent, child, AttachmentTarget.Point(ServerSlot(slot)), new AttachmentOffset(Vector3.Zero, Quaternion.Identity), InheritScale: false);
        AttachmentStart start;
        var tries = 0;
        while (!(start = Attachments.Attach(relation)).Ok && start.Snapshot.Reason == AttachmentReason.PointUnavailable && tries++ < 200) await Context.Scheduler.NextTick();
        return start.Handle ?? throw new InvalidOperationException($"nothing can be held on {slot}: {start.Reason}");
    }

    /// <summary>Hangs things on the creature as a mod hangs colliders of its own: each template of hung-things of this kind, and 30 things at least. How many
    /// of them have their place sent, by what their templates say now.</summary>
    private async Task<int> Hang(EntityId body, string kind)
    {
        var templates = Spawn.Templates.Where(t => t.Name.StartsWith($"hung-things.{kind}.", StringComparison.Ordinal)).ToArray();
        if (templates.Length == 0) throw new InvalidOperationException($"hung-things has no template of the kind {kind}");
        var id = body.Value;
        List<SpawnComponent> with = [SpawnComponent.Of("ImpactHierarchy", Words(id, id, 0, id)), SpawnComponent.Of("DespawnLink", Words(id, 1)), SpawnComponent.Of("OwnerRelationship", Words(id))];
        if (World.ReadBytes(body, "Faction") is { } faction) with.Add(SpawnComponent.Of("Faction", faction));
        var options = new SpawnOptions { Flags = SpawnFlags.Transient, Tag = Id, Components = with };
        var points = Handle("plain").AttachmentPoints;
        List<AttachmentHandle> held = [];
        var sending = 0;
        for (var i = 0; i < Math.Max(Many, templates.Length); i++)
        {
            var template = templates[i % templates.Length];
            var thing = await Spawn.Entity(template.Id, Where(body), options: options);
            _hung.Add(thing);
            held.Add(await Attach(body, thing, points[Joints[i % Joints.Length]].Slot));
            if (!(Content.Templates.Get(template.Id) ?? throw new InvalidOperationException($"no data of {template.Name}")).Get("omitTransformReplication").Bool) sending++;
        }
        if (!await Until(() => held.All(h => h.Current.Status != AttachmentStatus.Pending), 10) || held.Any(h => h.Current.Status != AttachmentStatus.Active))
            throw new InvalidOperationException($"{held.Count(h => h.Current.Status != AttachmentStatus.Active)} of {held.Count} things are not held");
        return sending;
    }

    private static byte[] Words(params uint[] words) => [.. words.SelectMany(BitConverter.GetBytes)];

    // Kiln's slots have fixed numbers, the running server has its own.
    private static byte ServerSlot(Slot slot) => (byte)(GameTypes.Find("keen::AttachmentSlot") ?? throw new InvalidOperationException("no type AttachmentSlot"))
        .EnumValues.Single(v => v.Name == slot.ToString()).Value;

    private static void Bend(EntityId body)
    {
        Creatures.Of(body).AiEnabled = false;
        var bend = Handle("many").States["bend"];
        var asked = ActorAnimations.OverrideLocomotionStates(body, bend, bend, priority: 10);
        if (!asked.Ok) throw new InvalidOperationException($"the creature does not bend: {asked.Reason}");
    }

    // ---- flight ----

    private const double Circle = 12, Speed = 8;

    private async Task<ControlLeaseSnapshot> Control(EntityId body)
    {
        var asked = CreatureControl.Acquire(EntityRef.Of(body), ControlRole.PetFollow, CreatureControl.NewRequestId());
        if (!asked.Ok) throw new InvalidOperationException($"no control of the creature: {asked.Reason}");
        var active = await CreatureControl.WaitActive(asked.Lease, 5);
        if (!active.Ok || CreatureControl.Inspect(asked.Lease) is not { } grant) throw new InvalidOperationException($"the control never became active: {active.Reason}");
        _grant = grant;
        return grant;
    }

    private async Task TakeOff(EntityId body)
    {
        if (!await Until(() => World.Has(body, "DynamicFlying"), 15)) throw new InvalidOperationException("the creature got no flight body");
        await Steps(60);
        var grant = await Control(body);
        var profile = new FlightProfile(20, 10, 30, float.PositiveInfinity);
        var start = CreatureControl.StartFlight(grant, profile);
        if (await Until(() => CreatureControl.InspectFlight(grant).Phase == FlightPhase.Airborne, 6)) return;
        var again = CreatureControl.TakeOff(grant, new FlightTakeOff { Mode = FlightMode.Hover, Profile = profile });
        if (!await Until(() => CreatureControl.InspectFlight(grant).Phase == FlightPhase.Airborne, 10))
            throw new InvalidOperationException($"the creature did not take off: {start.Result}, then {again.Result}, {CreatureControl.InspectFlight(grant).Phase}");
    }

    private void Fly(bool on)
    {
        Context.Tick.Pre -= Steer;
        if (!on) return;
        _refused = 0;
        Context.Tick.Pre += Steer;
    }

    private void Steer(in TickInfo tick)
    {
        if (_grant is not { } grant || World.Position(_flyer) is not { } at) return;
        _angle = Math.Atan2(at.Z - _middle.Z, at.X - _middle.X);
        var (sin, cos) = Math.SinCos(_angle);
        var out_ = new Vector3((float)cos, 0, (float)sin);
        var off = (float)(Math.Sqrt(Math.Pow(at.X - _middle.X, 2) + Math.Pow(at.Z - _middle.Z, 2)) - Circle);
        var ahead = Side(out_) * (float)Speed;
        if (_walks)
        {
            var to = Vector3.Normalize(ahead - out_ * off);
            if (CreatureControl.DriveGround(grant, new GroundDriveCommand(new(to.X, to.Z), new(to.X, to.Z), GroundGait.Walk)) != GroundDriveResult.Queued) _refused++;
            return;
        }
        if (CreatureControl.DriveFlightVelocity(grant, new FlightVelocity(ahead - out_ * off + Vector3.UnitY * (float)(_middle.Y - at.Y), Vector3.Normalize(ahead))) != FlightResult.Accepted) _refused++;
    }

    private void Watch(Action? sample)
    {
        Context.Tick.Post -= Look;
        _sample = sample;
        if (sample != null) Context.Tick.Post += Look;
    }

    private void Look(in TickInfo tick) => _sample?.Invoke();

    // ---- what is left ----

    private async Task Leave(EntityId bot, bool kill)
    {
        await Away();
        await Steps(60);
        var before = Count(bot);
        List<EntityId> bodies = [];
        for (var i = 0; i < 4; i++) bodies.Add(await Make("many", Ring(bot, i, 4)));
        List<EntityRef> parts = [];
        foreach (var b in bodies) parts.AddRange((await Parts(b, Many)).Select(p => EntityRef.Of(p.PartEntity)));
        var during = Count(bot);
        foreach (var b in bodies)
            if (kill) await Combat.Kill(b, bot);
            else Spawn.Destroy(b);
        await Until(() => !parts.Any(p => p.IsAlive), 3);
        var said = new JsonObject
        {
            ["how"] = kill ? "kill" : "remove", ["creatures"] = bodies.Count, ["parts"] = parts.Count, ["parts_left"] = parts.Count(p => p.IsAlive),
            ["told_left"] = bodies.Sum(b => CreatureHitShapes.Get(b).Count), ["before"] = before, ["during"] = during, ["after"] = Count(bot),
        };
        await Away();  // the dead bodies
        await Steps(90);
        said["at_the_end"] = Count(bot);
        Say("LEAVE", said);
    }

    /// <summary>All things of the server, and those within 60 m that can be struck: a part is one of them.</summary>
    private static JsonObject Count(EntityId bot)
    {
        var here = Where(bot);
        var near = World.Find("ImpactHierarchy").Where(e => World.Position(e) is { } p && p.DistanceTo(here) < 60).ToList();
        return new()
        {
            ["entities"] = World.EntityCount, ["strikable"] = near.Count,
            ["of"] = new JsonObject(near.GroupBy(e => Spawn.Inspect(e)?.TemplateName ?? "(no name)").OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => KeyValuePair.Create<string, JsonNode?>(g.Key, g.Count()))),
        };
    }

    private async Task Keep(EntityId bot)
    {
        await Away();
        await Steps(60);
        var before = Count(bot);
        var stays = new CreatureSpawnOptions { Flags = SpawnFlags.Transient, Tag = Id, DespawnOnUnload = false };
        var kept = await Handle("many").Spawn(Ground(Beside(Where(bot), 9, 9)), 0, stays);
        var aim = await Handle("aim").Spawn(Ground(Beside(Where(bot), 0, 9)), 0, stays);
        await Parts(kept, Many);
        await Parts(aim, 3);
        Creatures.Of(kept).AiEnabled = Creatures.Of(aim).AiEnabled = false;
        var withKept = Count(bot);
        var gone = await Make("many", Beside(Where(bot), 0, -9));
        await Parts(gone, Many);
        Say("KEEP", new() { ["kept"] = kept.Value, ["aim"] = aim.Value, ["gone"] = gone.Value, ["before"] = before, ["with_kept"] = withKept, ["with_all"] = Count(bot) });
    }

    private async Task Back(EntityId bot, EntityId kept, EntityId aim, EntityId gone)
    {
        var alive = World.Exists(kept) && World.Exists(aim);
        // one of the 30 begins switched off
        if (alive) await Until(() => CreatureHitShapes.Get(kept).Count(p => p.Active) >= Many - 1 && CreatureHitShapes.Get(aim).Count(p => p.Active) >= 3, 10);
        await Steps(30);
        var parts = CreatureHitShapes.Get(kept);
        var said = new JsonObject
        {
            ["kept"] = alive, ["parts"] = parts.Count, ["active"] = parts.Count(p => p.Active), ["there"] = parts.Count(p => World.Exists(p.PartEntity)),
            ["aim_parts"] = Told(CreatureHitShapes.Get(aim)), ["gone"] = !World.Exists(gone), ["with_kept"] = Count(bot),
        };
        foreach (var e in new[] { kept, aim }.Where(World.Exists))
        {
            _made.Add(e);
            Creatures.Of(e).AiEnabled = false;  // else it kills the bots before they struck each part
        }
        if (World.Exists(aim))
        {
            _aim = aim;
            Creatures.Of(aim).Level = 30;  // what a mod changed on a creature goes back when it unloads, and a creature of the first level dies of one blow
            Hear(aim, true);
        }
        Say("BACK", said);
    }

    // ---- creatures that stay ----

    private async Task Put(EntityId bot, string kind, int count)
    {
        await Away();
        for (var i = 0; i < count; i++)
        {
            var body = await Make(kind, Ring(bot, i, count));
            if (kind == "many") await Parts(body, Many);
            Bend(body);
        }
        await Steps(60);
        Say("PUT", new() { ["kind"] = kind, ["creatures"] = _made.Count(World.Exists), ["parts"] = _made.Sum(b => CreatureHitShapes.Get(b).Count(p => p.Active)) });
    }

    /// <summary>One creature that stands, walks or flies in a circle, with 30 parts, with things that hang on it, or with nothing.</summary>
    private async Task Go(EntityId bot, string how, string kind)
    {
        await Away();
        var feet = Where(bot);
        var middle = feet with { Y = feet.Y + (how == "fly" ? 14 : 0) };
        var name = (how, kind) switch { ("fly", "many") => "flyer", ("fly", _) => "flyer-plain", ("stand" or "walk", "many") => "many", _ => "plain" };
        var body = await Make(name, middle with { X = middle.X + Circle }, how != "fly");
        if (kind == "many") await Parts(body, Many);
        if (how == "stand") Creatures.Of(body).AiEnabled = false;
        else
        {
            (_flyer, _middle, _angle) = (body, middle, 0);
            if (how == "fly") await TakeOff(body);
            else await Control(body);
        }
        var sending = kind is "sent" or "quiet" ? await Hang(body, kind) : 0;
        if (how != "stand")
        {
            _walks = how == "walk";
            Fly(true);
        }
        await Send([body, .. CreatureHitShapes.Get(body).Select(p => p.PartEntity), .. _hung]);
        await Steps(60);
        var (from, way) = (Where(body), 0.0);
        for (var i = 0; i < 60; i++)
        {
            await Steps(1);
            var now = Where(body);
            way += now.DistanceTo(from);
            from = now;
        }
        Say("GO", new() { ["how"] = how, ["creatures"] = _made.Count(World.Exists), ["active"] = CreatureHitShapes.Get(body).Count(p => p.Active), ["way"] = R(way), ["refused"] = _refused, ["sent"] = Creates() - _creates, ["hung"] = _hung.Count(World.Exists), ["sending"] = sending });
    }

    private static long Creates() => Replication.Stats().Where(r => r.Fake && r.Channel == ReplChannel.Client).Sum(r => r.Creates);

    /// <summary>The game sends a bot nothing. So Kiln's fake player, which decodes and acknowledges as a real game does, is sent these things.</summary>
    private async Task Send(IReadOnlyList<EntityId> things)
    {
        Creates();  // the counters are on from the first call
        var fake = ReplicationLab.AddFakePeers(1)[0];
        _fake = true;
        await Steps(10);
        _creates = Creates();
        foreach (var e in things) ReplicationLab.ForceRelevant(fake.Machine, e);
    }

    private async Task Away()
    {
        Deaf();
        Fly(false);
        if (_grant is { } grant) _ = CreatureControl.Release(grant.Lease);
        (_grant, _walks) = (null, false);
        _aim = EntityId.None;
        _forced = null;
        if (_fake)
        {
            _fake = false;
            ReplicationLab.RemoveFakePeers();
            await Steps(30);
        }
        foreach (var e in _hung.Concat(_made))
            if (World.Exists(e)) Spawn.Destroy(e);
        if (_made.Count > 0) await Steps(20);
        _hung.Clear();
        _made.Clear();
    }

    private static CreatureHandle Handle(string name) => Blocks.Find(name, Id) as CreatureHandle ?? throw new InvalidOperationException($"the creature {name} was not built");

    private async Task<EntityId> Make(string name, WorldPosition at, bool onGround = true)
    {
        var e = await Handle(name).Spawn(onGround ? Ground(at) : at, 0, new CreatureSpawnOptions { Flags = SpawnFlags.Transient, Tag = Id });
        _made.Add(e);
        return e;
    }

    private async Task<IReadOnlyList<LiveHitShape>> Parts(EntityId body, int count)
    {
        // `many` has one part that begins switched off
        if (!await Until(() => CreatureHitShapes.Get(body) is var p && p.Count == count && p.Count(x => x.Active) >= count - (count == Many ? 1 : 0), 10))
            throw new InvalidOperationException($"the creature has {CreatureHitShapes.Get(body).Count(p => p.Active)} active parts of {CreatureHitShapes.Get(body).Count}, meant {count}");
        return CreatureHitShapes.Get(body);
    }

    private static WorldPosition ShapeOf(EntityId body, string name)
    {
        var joint = World.Transform(PartOf(body, name)) ?? throw new InvalidOperationException($"the part {name} has no place");
        return Along(joint.Position, Vector3.Transform(Centers[name] * joint.Scale, joint.Rotation));
    }

    private static EntityId PartOf(EntityId body, string name) => CreatureHitShapes.Get(body).FirstOrDefault(p => p.Name == name)?.PartEntity
        ?? throw new InvalidOperationException($"the creature has no part {name}");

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

    private async Task Still(EntityId e)
    {
        await Steps(10);
        var (last, still) = (Where(e), 0);
        await Until(() =>
        {
            var now = Where(e);
            still = now.DistanceTo(last) < 0.01 ? still + 1 : 0;
            last = now;
            return still >= 10;
        }, 5);
    }

    private static WorldPosition Ground(WorldPosition at) => Queries.GroundBelow(at with { Y = at.Y + 6 }, 20) is { Ok: true, Hit: { } hit } ? at with { Y = hit.Position.Y + 0.1 } : at with { Y = at.Y + 0.5 };
    private static WorldPosition Beside(WorldPosition p, double x, double z) => new(p.X + x, p.Y, p.Z + z);
    private static WorldPosition Ring(EntityId bot, int i, int count)
    {
        var (sin, cos) = Math.SinCos((i + 0.5) * 2 * Math.PI / count + (count == 1 ? -Math.PI / 2 : 0));
        return Beside(Where(bot), 8 * cos, 8 * sin);
    }

    private static WorldPosition Where(EntityId e) => World.Position(e) ?? throw new InvalidOperationException($"{e} has no place");
    private static WorldPosition Along(WorldPosition p, Vector3 way) => new(p.X + way.X, p.Y + way.Y, p.Z + way.Z);
    private static Vector3 Way(WorldPosition a, WorldPosition b) => new((float)(b.X - a.X), (float)(b.Y - a.Y), (float)(b.Z - a.Z));
    private static Vector3 Flat(WorldPosition a, WorldPosition b) => Way(a, b) with { Y = 0 };
    private static Vector3 Side(Vector3 v) => new(-v.Z, 0, v.X);
    private static double Path(List<Sample> seen, Func<Sample, WorldPosition> of) => seen.Zip(seen.Skip(1), (a, b) => of(a).DistanceTo(of(b))).Sum();
    private static double? R(double v) => double.IsNaN(v) ? null : Math.Round(v, 3);
    private static JsonArray At(WorldPosition p) => new(R(p.X), R(p.Y), R(p.Z));
}
