// SPDX-License-Identifier: MIT
// The programs of deliveries that are not a flight, and of what follows a character: a perk, a talent. Who a delivery reaches is found by a query and a line of arithmetic rather than a
// collider, as an area is (docs/kiln/modding/blocks.md): it runs with or without a player near, so what a lab proves is what a game runs.
//
// The game has no angle native and no dot product; two lengths do it. Where a target stands at distance L from the origin, the point at distance L along the aim is 2 L sin(a / 2) from it, a
// being the angle between them. That is a cone's test as it stands, and within a beam's width it is the distance from the line.
namespace Kiln;

internal sealed partial class EffectEmitter
{
    /// <summary>The float config the game scales by a node's level, as its own levelled nodes do (the scaled config of the program 9781b46d).</summary>
    internal const uint CfgLevel = 0x0a0c87e7;
    /// <summary>Who a launcher aims at: set by the cast.</summary>
    internal static readonly uint CfgTarget = BlockIds.Fnv("kiln.blocks.Target");

    private const byte OpMul = 2, OpSub = 1, CmpLess = 1;
    private static readonly byte[] UnitZ = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x80, 0x3f];
    private static readonly byte[] UnitX = [0, 0, 0x80, 0x3f, 0, 0, 0, 0, 0, 0, 0, 0];

    private void Signal(uint tag, int value, string name)
    {
        _b.Call("kiln.Signal", null, value, _b.V(name, ImpactType.Uint32, BitConverter.GetBytes(tag)));
        _b.Pop();
    }

    private int Sub(int to, int a, int b)
    {
        _b.Call("sub", null, to, _b.VByte("opSub", ImpactType.MathOp, OpSub), a, b);
        _b.Pop();
        return to;
    }

    // Unit vector along a transform's own forward: a point one metre ahead in its axes, and the direction to that point.
    private int ForwardOf(int transform, string tag)
    {
        var ahead = _b.V($"ahead{tag}", ImpactType.Transform);
        _b.Call("applyOffset", null, ahead, transform, _b.V("unitZ", ImpactType.Float3, UnitZ), null, null);
        _b.Pop();
        var forward = _b.V($"forward{tag}", ImpactType.Float3);
        _b.Call("fromTransform", null, null, null, null, forward, transform, ahead);
        _b.Pop();
        return forward;
    }

    // Unit vector along a transform's own +X (across where it faces): as ForwardOf, one metre to its side. Since 0.2.0-dev.33.23.
    private int RightOf(int transform, string tag)
    {
        var beside = _b.V($"beside{tag}", ImpactType.Transform);
        _b.Call("applyOffset", null, beside, transform, _b.V("unitX", ImpactType.Float3, UnitX), null, null);
        _b.Pop();
        var right = _b.V($"right{tag}", ImpactType.Float3);
        _b.Call("fromTransform", null, null, null, null, right, transform, beside);
        _b.Pop();
        return right;
    }

    // Where a body's chest is: on one with no such slot, where it stands.
    private int ChestOf(int entity, string name)
    {
        var at = _b.V(name, ImpactType.Float3);
        _b.Call("getTransform", null, null, at, entity);
        _b.Pop();
        _b.Call("GetSlotTransform", null, null, at, _b.VSlot("slotChest", Slot.Chest, _ctx.Block, "delivery.slot"), entity, null);
        _b.Pop();
        return at;
    }

    /// <summary>Jumps to <paramref name="skip"/> unless who stands within reach of the aim: a share of the distance (a cone), or a width (a beam).</summary>
    private void WithinAim(int who, int origin, int forward, float? share, float? width, int id, ProgramBuilder.Label skip)
    {
        var at = ChestOf(who, $"whoAt{id}");
        var rel = Sub(_b.V($"rel{id}", ImpactType.Float3), at, origin);
        var length = _b.V($"length{id}", ImpactType.Float);
        _b.Call("GetLength", null, length, rel);
        _b.Pop();
        var along = _b.V($"along{id}", ImpactType.Float3);
        _b.Call("SetLength", null, along, forward, length);
        _b.Pop();
        var off = Sub(_b.V($"off{id}", ImpactType.Float3), rel, along);
        var away = _b.V($"away{id}", ImpactType.Float);
        _b.Call("GetLength", null, away, off);
        _b.Pop();
        int limit;
        if (share is { } s)
        {
            limit = _b.V($"limit{id}", ImpactType.Float);
            _b.Call("mul", null, limit, _b.VByte("opMul", ImpactType.MathOp, OpMul), length, _b.VFloat($"share{id}", s));
            _b.Pop();
        }
        else limit = _b.VFloat($"width{id}", width!.Value / 2);
        _b.Call("less", null, _b.VByte("cmpLess", ImpactType.CompareOp, CmpLess), away, limit);
        _b.IfFalse(skip);
    }

    /// <summary>How far from the aim, as a share of the distance, the edge of a cone this wide is.</summary>
    private static float ConeShare(float degrees) => 2 * MathF.Sin(degrees * MathF.PI / 180 / 4);

    /// <summary>The program of a delivery that is placed: it sets out from where it was put, in the direction it was put, does what it says, and goes.</summary>
    public static (Guid Guid, byte[] Blob, EffectEmitter E, string Listing) DeliveryProgram(BlockContext ctx, string key, PlacedDelivery d, string path, IReadOnlyList<EffectRef>? onCast, string onCastPath, bool primary)
    {
        var b = new ProgramBuilder(key);
        var e = new EffectEmitter(b, ctx) { Primary = primary, Scale = EffectEmitter.DeliveryScale, Marked = EffectEmitter.DeliveryMarked };
        var self = b.V("self", ImpactType.Entity);
        var origin = b.V("origin", ImpactType.Transform);
        var pos = b.V("position", ImpactType.Float3);
        b.BeginCode();
        b.Call("getSelf", null, self);
        b.Pop();
        b.Call("getRoot", null, e.Caster);
        b.Pop();
        b.Call("getTransform", null, origin, pos, self);
        b.Pop();
        e._originPosition = pos;
        // Resolve once, before an onCast dig (or any other cast effect) can run. The zone and its
        // direct same-range placement effects then use these exact variables for the whole delivery.
        GroundAnchor? ground = d is ZoneBlock { GroundAim: true } zone ? e.GroundPlacement(zone, path) : null;
        if (onCast is { Count: > 0 })
        {
            var cast = new EffectEmitter(b, ctx, e.Caster, 1000) { Marked = e.Marked };
            for (var i = 0; i < onCast.Count; i++)
                cast.Counted(onCast[i], e.Caster, null, $"{onCastPath}[{i}]", ground);
            e._areas.AddRange(cast._areas);
            e.Adopt(cast);
        }
        var id = ++e._n;
        switch (d)
        {
            case SelfBlock s:
                if (s.Vfx is { } selfVfx) e.PlaceVfx(selfVfx, e.Caster, null, "Delivery", $"{path}.vfx");
                e.OnTarget(s.Effects, e.Caster, $"{path}.effects");
                break;
            case AroundBlock a:
                e.FirstRadius ??= a.Radius;
                var around = e.PlaceOf(e.Caster, id);
                if (a.Vfx is { } aroundVfx) e.PlaceVfx(aroundVfx, null, around, "Delivery", $"{path}.vfx", a.Radius);
                e.Area(new AreaBlock { Radius = a.Radius, Affects = a.Affects, HitProps = a.HitProps, Effects = a.Effects }, around, id, path);
                break;
            case ConeBlock c:
            {
                e.CheckPropTargets(c.HitProps, path);
                if (c.Vfx is { } coneVfx) e.ConeVfx(c, coneVfx, origin, path);
                Action<int, ProgramBuilder.Label>? aim = null;
                // The aperture is the whole angle. The chord test works up to 360, but its strict comparison would miss
                // a target exactly behind at 360 (and accumulate rounding near it): a full circle has no aim filter.
                if (c.Angle < 360)
                {
                    var chest = e.ChestOf(e.Caster, "casterChest");
                    var forward = e.ForwardOf(origin, "");
                    var share = ConeShare(c.Angle);
                    aim = (who, next) => e.WithinAim(who, chest, forward, share, null, id, next);
                }
                var prevHits = e._collectPropHits;
                var prevChance = e._propChance;
                var propHits = e.BeginPropCollection(c.HitProps);
                try
                {
                    e.InRange(origin, c.Range + 1, c.Affects, id, aim,
                        (who, _, _) => e.OnTarget(c.Effects, who, $"{path}.effects"), reviveFrom: c.Effects, revivePath: $"{path}.effects");
                }
                finally { e.EndPropCollection(prevHits, prevChance); }
                e.EmitAreaProps(c.HitProps, PropAreaKind.Cone, c.Range, 0, c.Angle, 0, 0, false, false, 0, origin, id, propHits);
                break;
            }
            case BeamBlock beam:
                e.Beam(beam, origin, id, path);
                break;
            case ZoneBlock z:
                e.Zone(z, origin, id, path, ground);
                break;
            case ChainBlock chain:
                e.Chain(chain, origin, id, path);
                break;
            case SummonBlock summon:
                e.Summon(summon, origin, id, path);
                break;
            default:
                throw new BlockError(ctx.Block, path, $"{d.GetType().Name} is not a delivery Kiln can compile yet");
        }
        b.DestroySelf();
        b.Halt();
        b.BeginShutdown();
        e.EmitShutdown();
        b.Halt();
        var (guid, blob) = ctx.Build(b);
        return (guid, blob, e, b.Listing.ToString());
    }

    /// <summary>The most different ones a held beam hits in one of its hits: each is an entity the program remembers for that hit.</summary>
    internal const int ChannelBeamTargets = 8;

    /// <summary>The program of a held cast's beam, on the game's own follow-beam template (<see cref="Compiler.ChannelBeamBase"/>). The game moves its
    /// collider along the ray and ends the entity when the cast is let go; every <see cref="BeamBlock.TickEvery"/> this reads what the collider touches
    /// in that step and runs the effects on each one, once per hit however many of its colliders the beam touches.</summary>
    public static (Guid Guid, byte[] Blob, EffectEmitter E, string Listing) ChannelBeamProgram(BlockContext ctx, string key, BeamBlock beam, string path,
        IReadOnlyList<EffectRef>? onCast, string onCastPath, bool primary)
    {
        var b = new ProgramBuilder(key) { Streams = 1 << 0 };
        var e = new EffectEmitter(b, ctx) { Primary = primary, Marked = EffectEmitter.DeliveryMarked };
        var all = b.V("collisions", ImpactType.EventStream);
        var notOurs = b.V("notOurs", ImpactType.EventStream);
        var streamType = b.VByte("onCollision", ImpactType.StreamType, 0);
        var yes = b.VBool("yes", true);
        var no = b.VBool("no", false);
        var i = b.V("i", ImpactType.Uint32);
        var at = b.V("collisionAt", ImpactType.Uint32);
        var back = b.V("collisionAgain", ImpactType.Uint32);
        var struck = b.V("struck", ImpactType.Entity);
        var combat = b.V("isCombatTarget", ImpactType.Bool);
        var health = b.V("struckHealth", ImpactType.Sint32);
        var every = b.VTime("every", beam.TickEvery);
        var beamSelf = beam.HitProps != PropTargets.None ? b.V("beamSelf", ImpactType.Entity) : 0;
        var beamOrigin = beam.HitProps != PropTargets.None ? b.V("beamOrigin", ImpactType.Transform) : 0;
        var tick = b.NewLabel();
        var next = b.NewLabel();
        var found = b.NewLabel();
        var wait = b.NewLabel();
        b.BeginCode();
        if (beam.HitProps != PropTargets.None)
        {
            e.CheckPropTargets(beam.HitProps, path);
            b.Call("getSelf", null, beamSelf);
            b.Pop();
        }
        b.Call("getRoot", null, e.Caster);
        b.Pop();
        if (onCast is { Count: > 0 })
        {
            var cast = new EffectEmitter(b, ctx, e.Caster, 1000) { Marked = e.Marked };
            cast.OnTarget(onCast, e.Caster, onCastPath);
            e._areas.AddRange(cast._areas);
            e.Adopt(cast);
        }
        b.Mark(tick);
        // who this hit has reached already: a creature's colliders meet the beam apart, and it is one target
        var seen = new (int Entity, int Taken)[ChannelBeamTargets];
        for (var k = 0; k < seen.Length; k++)
        {
            seen[k] = (b.V($"hit{k}", ImpactType.Entity), b.VBool($"hit{k}Taken", false));
            b.Set(seen[k].Taken, no);
        }
        b.Call("onEvent", null, all, streamType);
        b.Pop();
        b.Call("filterSameRoot", null, notOurs, yes, all, null);
        b.Pop();
        b.Zero(i);
        b.Mark(next);
        b.Set(at, i);
        // the root of what was touched: the creature, not one of its weak spots
        b.Call("forEachCollisionInStream", null, null, struck, null, null, null, null, null, combat, null, i, notOurs);
        b.IfFalse(wait);
        b.Load(combat);
        b.IfFalse(next);
        b.Call("isValidEntity", null, struck);
        b.IfFalse(next);
        b.Call(beam.Affects == AreaAffects.Enemies ? "isEnemy" : "isFriend", null, e.Caster, struck);
        b.IfFalse(next);
        b.Zero(health);
        b.Call("fetchOptionalAttribute", null, health, b.VGuid("attrHealth", ImpactType.Attribute, Health), struck);
        b.Pop();
        b.Load(health);
        b.IfFalse(next);
        for (var k = 0; k < seen.Length; k++)
        {
            var free = b.NewLabel();
            var other = b.NewLabel();
            b.Load(seen[k].Taken);
            b.IfFalse(free);
            b.Call("isSameEntity", null, struck, seen[k].Entity);
            b.IfTrue(next);
            b.Goto(other);
            b.Mark(free);
            // an entity can't be copied by a load and a store: the stream gives the same collision again, into this slot
            b.Set(back, at);
            b.Call("forEachCollisionInStream", null, null, seen[k].Entity, null, null, null, null, null, null, null, back, notOurs);
            b.Pop();
            b.Set(seen[k].Taken, yes);
            b.Goto(found);
            b.Mark(other);
        }
        // more than it remembers in one hit: the rest wait for the next
        b.Goto(wait);
        b.Mark(found);
        var prevHits = e._collectPropHits;
        var prevChance = e._propChance;
        var propHits = e.BeginPropCollection(beam.HitProps);
        try { e.OnTarget(beam.Effects, struck, $"{path}.effects"); }
        finally { e.EndPropCollection(prevHits, prevChance); }
        b.Goto(next);
        b.Mark(wait);
        if (beam.HitProps != PropTargets.None && propHits is { Count: > 0 })
        {
            b.Call("getTransform", null, beamOrigin, null, beamSelf);
            b.Pop();
            e.EmitAreaProps(beam.HitProps, PropAreaKind.Beam, beam.Range, 0, 0, 0, beam.Width, false, false, 0, beamOrigin, ++e._n, propHits);
        }
        b.Wait(every);
        b.Goto(tick);
        b.Halt();
        b.BeginShutdown();
        e.EmitShutdown();
        b.Halt();
        var (guid, blob) = ctx.Build(b);
        return (guid, blob, e, b.Listing.ToString());
    }

    private void Beam(BeamBlock beam, int origin, int id, string path)
    {
        CheckPropTargets(beam.HitProps, path);
        if (beam.Vfx is { } vfx) PlaceVfx(beam.Seconds > 0 && vfx.Seconds == null ? vfx with { Seconds = beam.Seconds } : vfx, null, origin, "Delivery", $"{path}.vfx");
        var chest = ChestOf(Caster, "casterChest");
        if (beam.Seconds <= 0)
        {
            var forward = ForwardOf(origin, "");
            var prevHits = _collectPropHits;
            var prevChance = _propChance;
            var propHits = BeginPropCollection(beam.HitProps);
            try
            {
                InRange(origin, beam.Range + 1, beam.Affects, id, (who, next) => WithinAim(who, chest, forward, null, beam.Width, id, next),
                    (who, _, _) => OnTarget(beam.Effects, who, $"{path}.effects"));
            }
            finally { EndPropCollection(prevHits, prevChance); }
            EmitAreaProps(beam.HitProps, PropAreaKind.Beam, beam.Range, 0, 0, 0, beam.Width, false, false, 0, origin, id, propHits);
            return;
        }
        var end = _b.V("end", ImpactType.Time);
        _b.Deadline(end, _b.VTime("seconds", beam.Seconds));
        var every = _b.VTime("every", beam.TickEvery);
        var tick = _b.NewLabel();
        var done = _b.NewLabel();
        _b.Mark(tick);
        // while it lasts it goes where the caster faces
        _b.Call("getTransform", null, origin, null, Caster);
        _b.Pop();
        var turned = ForwardOf(origin, "");
        _b.Call("GetSlotTransform", null, null, chest, _b.VSlot("slotChest", Slot.Chest, _ctx.Block, "delivery.slot"), Caster, null);
        _b.Pop();
        var prevTickHits = _collectPropHits;
        var prevTickChance = _propChance;
        var tickPropHits = BeginPropCollection(beam.HitProps);
        try
        {
            InRange(origin, beam.Range + 1, beam.Affects, id, (who, next) => WithinAim(who, chest, turned, null, beam.Width, id, next),
                (who, _, _) => OnTarget(beam.Effects, who, $"{path}.effects"));
        }
        finally { EndPropCollection(prevTickHits, prevTickChance); }
        EmitAreaProps(beam.HitProps, PropAreaKind.Beam, beam.Range, 0, 0, 0, beam.Width, false, false, 0, origin, id, tickPropHits);
        _b.Wait(every);
        _b.IfPassed(end, done);
        _b.Goto(tick);
        _b.Mark(done);
    }

    private readonly record struct GroundAnchor(float Range, int Transform, int Position);

    private GroundAnchor GroundPlacement(ZoneBlock z, string path)
    {
        if (!(z.AimRange > 0 && z.AimRange <= Players.MaxAimRange))
            throw new BlockError(_ctx.Block, $"{path}.aimRange", $"{z.AimRange} must be more than 0 and at most {Players.MaxAimRange}");
        var place = _b.V("zonePlace", ImpactType.Transform);
        var at = _b.V("zoneAt", ImpactType.Float3);
        var ready = _b.NewLabel();
        _ctx.WantAim(z.AimRange, ground: true);
        _b.CallNative(ZoneGround.NativeName, RunNatives.Fnv(ZoneGround.NativeName), "zoneGround",
            [Caster, _b.VFloat("aimRange", z.AimRange), place, at]);
        _b.IfTrue(ready);
        if (z.OnFail is not null) NoAim(z.OnFail, z.AimRange, Caster, "zoneGround", path);
        _b.DestroySelf();
        _b.Halt();
        _b.Mark(ready);
        return new GroundAnchor(z.AimRange, place, at);
    }

    private void Zone(ZoneBlock z, int origin, int id, string path, GroundAnchor? ground)
    {
        if (z.Shape != AreaShape.Line) FirstRadius ??= z.Radius;
        var moving = z.FollowsCaster || z.Moves != null;
        // since 0.2.0-dev.33.23 (kiln.ZoneLine): its heading alone, and a line on the ground under each stretch
        var level = z.Facing == ZoneFacing.Level || z.FollowsGround;
        var follows = z.FollowsGround && z.Shape == AreaShape.Line && !moving;
        if (level) ZoneLineRuntime.Want();
        var self = _b.V("self", ImpactType.Entity);
        // The place as a transform (what the queries take) and as a position (what a shape's test measures from), kept side by side: a move changes both.
        var place = origin;
        var at = _originPosition;
        var ahead = _b.V("zoneOffset", ImpactType.Float3, Float3(0, 0, z.Ahead));
        if (ground is { } floor)
        {
            place = floor.Transform;
            at = floor.Position;
        }
        else if (moving || z.Ahead != 0 || z.At == PlaceAt.Aim || level)
        {
            place = _b.V("zonePlace", ImpactType.Transform);
            at = _b.V("zoneAt", ImpactType.Float3);
        }
        if (!z.FollowsCaster && place != origin)
        {
            if (ground is null)
            {
                // a level zone is put ahead along the ground, from where the caster faces with nothing up or down (the aim's answer is level already)
                var basis = origin;
                if (level)
                {
                    basis = _b.V("zoneLevelOrigin", ImpactType.Transform);
                    _b.Call("applyOffset", null, basis, origin, _b.V("zero3", ImpactType.Float3), null, null);
                    _b.Pop();
                    LevelInPlace(basis, "zoneLevel");
                }
                _b.Call("applyOffset", null, place, basis, ahead, null, null);
                _b.Pop();
                Add(at, _originPosition, AheadOf(basis, z.Ahead, "Zone"));
                // Ordinary aim keeps the place in front of the caster when there is no aim and no onFail.
                if (z.At == PlaceAt.Aim) AimInto(place, z.AimRange, $"{path}.aimRange", at, onFail: z.OnFail, failPath: path);
            }
            _b.Call("SetTransform", null, place);
            _b.Pop();
        }
        var grounded = follows ? AskGround(z, place) : (int?)null;
        // its VFX: one in the middle, or copies along a line or around a ring (since 0.2.0-dev.32.37), each on a carrier that lives as long as the zone,
        // or one play long when it loops (spawned again at the first hit after each play's time)
        var shows = z.Vfx is { } vfx ? ZoneVfx(z, vfx, moving, path) with { Ground = follows } : null;
        if (shows != null && !moving) shows.Place(this, place);
        var end = _b.V("end", ImpactType.Time);
        _b.Deadline(end, _b.VTime("seconds", z.Seconds));
        var every = _b.VTime("every", z.TickEvery);
        var tick = _b.NewLabel();
        var done = _b.NewLabel();
        _b.Mark(tick);
        if (z.FollowsCaster)
        {
            // where the caster is now, facing their way
            _b.Call("getTransform", null, place, at, Caster);
            _b.Pop();
            if (level) LevelInPlace(place, "zoneLevelFollow");
            if (z.Ahead != 0)
            {
                var step = AheadOf(place, z.Ahead, "Follow");
                _b.Call("applyOffset", null, place, place, ahead, null, null);
                _b.Pop();
                Add(at, at, step);
            }
            _b.Call("SetTransform", null, place);
            _b.Pop();
        }
        // a zone that moves shows its VFX again where it is at each hit; one that stays and loops, again where a play has ended
        if (shows != null && moving) shows.Place(this, place);
        else if (shows is { Loop: true }) shows.Again(this);
        void Hits(IReadOnlyList<EffectRef> effects, int site, string at2)
        {
            CheckPropTargets(z.HitProps, path);
            var prevHits = _collectPropHits;
            var prevChance = _propChance;
            var propHits = BeginPropCollection(z.HitProps);
            try
            {
                switch (z.Shape)
                {
                    case AreaShape.Line when !z.Across && grounded is null:
                    {
                        var forward = ForwardOf(place, "Line");
                        InRange(place, z.Length, z.Affects, site, (who, next) => WithinLine(who, at, forward, z.Width / 2, site, next),
                            (who, _, _) => OnTarget(effects, who, at2), reviveFrom: effects, revivePath: at2);
                        break;
                    }
                    case AreaShape.Line:
                    {
                        // since 0.2.0-dev.33.23: across, centred on its place (from its middle less half its length, to its side); the query reaches
                        // as far past each end as the test from the start reaches behind it (a quarter of its width), so both ends are alike
                        var half = z.Width / 2;
                        int start = at, way;
                        if (z.Across)
                        {
                            way = RightOf(place, "Line");
                            var back = _b.V("lineHalf", ImpactType.Float3);
                            _b.Call("SetLength", null, back, way, _b.VFloat("lineHalfLength", z.Length / 2));
                            _b.Pop();
                            start = Sub(_b.V("lineStart", ImpactType.Float3), at, back);
                        }
                        else way = ForwardOf(place, "Line");
                        var reach = z.Across ? z.Length / 2 + half / 2 : z.Length;
                        if (grounded is not null) reach = (z.Across ? z.Length / 2 : z.Length) + half + Math.Min(z.MaxGroundOffset ?? ZoneBlock.DefaultGroundOffset, ZoneLineTable.LongestReach);
                        InRange(place, reach, z.Affects, site, (who, next) =>
                            {
                                if (grounded is not { } on)
                                {
                                    WithinLine(who, start, way, half, site, next);
                                    return;
                                }
                                // on the ground under each stretch (kiln.ZoneLine), or level where the ground was refused
                                var flat = _b.NewLabel();
                                var hit = _b.NewLabel();
                                _b.Load(on);
                                _b.IfFalse(flat);
                                var whoAt = _b.V($"whoAt{site}", ImpactType.Float3);
                                _b.Call("getTransform", null, null, whoAt, who);
                                _b.Pop();
                                ZoneLineCall(ZoneLineRuntime.OpHit, null, null, whoAt, null, $"zoneLineHit{site}");
                                _b.IfFalse(next);
                                _b.Goto(hit);
                                _b.Mark(flat);
                                WithinLine(who, start, way, half, site, next);
                                _b.Mark(hit);
                            },
                            (who, _, _) => OnTarget(effects, who, at2));
                        break;
                    }
                    case AreaShape.Ring:
                        InRange(place, z.Radius, z.Affects, site, (who, next) => Outside(who, at, z.Inner, site, next),
                            (who, _, _) => OnTarget(effects, who, at2), reviveFrom: effects, revivePath: at2);
                        break;
                    default:
                        InRange(place, z.Radius, z.Affects, site, null, (who, _, _) => OnTarget(effects, who, at2), reviveFrom: effects, revivePath: at2);
                        break;
                }
            }
            finally { EndPropCollection(prevHits, prevChance); }
            var propKind = z.Shape switch
            {
                AreaShape.Line => PropAreaKind.Line,
                AreaShape.Ring => PropAreaKind.Ring,
                _ => PropAreaKind.Circle,
            };
            EmitAreaProps(z.HitProps, propKind, z.Radius, z.Inner, 0, z.Length, z.Width, z.Across, grounded is not null,
                z.MaxGroundOffset ?? ZoneBlock.DefaultGroundOffset, place, site, propHits);
        }
        if (z.OnStart is { Count: > 0 } onStart)
        {
            // the first hit's burst: once, before the first of the lasting hits
            var started = _b.V("zoneStarted", ImpactType.Bool);
            var later = _b.NewLabel();
            _b.Load(started);
            _b.IfTrue(later);
            _b.Set(started, _b.VBool("yes", true));
            Hits(onStart, id + 70, $"{path}.onStart");
            _b.Mark(later);
        }
        Hits(z.Effects, id, $"{path}.effects");
        _b.Wait(every);
        _b.IfPassed(end, done);
        if (z.Moves is { } m) Move(m, place, at, (float)(m.Speed * z.TickEvery), id + 50, $"{path}.moves");
        _b.Goto(tick);
        _b.Mark(done);
        if (grounded is not null)
        {
            ZoneLineCall(ZoneLineRuntime.OpEnd, null, null, null, null, "zoneLineEnd");
            _b.Pop();
        }
    }

    /// <summary>kiln.ZoneLine's hash (FNV-1a-32 of the name). Since 0.2.0-dev.33.23.</summary>
    internal static readonly uint ZoneLineNative = RunNatives.Fnv(ZoneLineRuntime.NativeName);

    // kiln.ZoneLine(op, n, place, v, seconds): pushes its answer
    private void ZoneLineCall(uint op, int? n, int? place, int? v, int? seconds, string site) =>
        _b.CallNative(ZoneLineRuntime.NativeName, ZoneLineNative, site,
            [_b.V($"zoneLineOp{op}", ImpactType.Uint32, BitConverter.GetBytes(op)), n, place, v, seconds]);

    // A transform turned to its heading alone (kiln.ZoneLine op level), where it is.
    private void LevelInPlace(int transform, string site)
    {
        ZoneLineCall(ZoneLineRuntime.OpLevel, null, transform, null, null, site);
        _b.Pop();
    }

    /// <summary>How many stretches a line has: one per <see cref="ZoneBlock.VfxSpacing"/> metres (its width by default, at least 1 m), at most
    /// <see cref="MaxZoneVfx"/>; a copy of its VFX at the middle of each. Since 0.2.0-dev.33.23 (as the copies before).</summary>
    internal static int LineStretches(ZoneBlock z) =>
        (int)Math.Clamp(Math.Ceiling(z.Length / (double)(z.VfxSpacing ?? Math.Max(z.Width, 1)) - 1e-6), 1, Math.Min(MaxZoneVfx, ZoneLineTable.MaxStretches));

    // A line that follows the ground asks for it where it is put (kiln.ZoneLine op ground), and waits a step or two for the rays, at most
    // GroundWait. Returns the variable that says the native took it: false (refused), the line stays level and is hit as a level line.
    private int AskGround(ZoneBlock z, int place)
    {
        var grounded = _b.V("zoneGrounded", ImpactType.Bool);
        var refused = _b.NewLabel();
        var poll = _b.NewLabel();
        var ready = _b.NewLabel();
        var n = (uint)LineStretches(z) | (z.Across ? ZoneLineRuntime.AcrossBit : 0);
        var shape = _b.V("zoneLineShape", ImpactType.Float3, Float3(z.Length, z.Width / 2, z.MaxGroundOffset ?? ZoneBlock.DefaultGroundOffset));
        ZoneLineCall(ZoneLineRuntime.OpGround, _b.V("zoneLineStretches", ImpactType.Uint32, BitConverter.GetBytes(n)), place, shape,
            _b.VFloat("zoneLineSeconds", (float)z.Seconds), "zoneLineGround");
        _b.IfFalse(refused);
        _b.Set(grounded, _b.VBool("yes", true));
        var until = _b.V("zoneGroundUntil", ImpactType.Time);
        _b.Deadline(until, _b.VTime("zoneGroundWait", GroundWait));
        _b.Mark(poll);
        ZoneLineCall(ZoneLineRuntime.OpReady, null, null, null, null, "zoneLineReady");
        _b.IfTrue(ready);
        _b.IfPassed(until, ready);
        _b.Wait(_b.VTime("zoneGroundPoll", 0.001));
        _b.Goto(poll);
        _b.Mark(ready);
        _b.Mark(refused);
        return grounded;
    }

    /// <summary>The longest a line waits for its ground before it starts, in seconds: past the native's own <see cref="ZoneLineTable.GiveUpMs"/>.</summary>
    internal const double GroundWait = 1.25;

    /// <summary>Where a cone's VFX shows, in metres along its aim from the hand: <see cref="ConeBlock.VfxAhead"/>, else the middle of
    /// the cone for a VFX that draws at a radius of its own (an area VFX), else the hand (a breath or a spray, made to start there).
    /// A cone all around (360) has its middle at the caster.</summary>
    internal static float ConeVfxAhead(ConeBlock c, bool fills) => c.VfxAhead ?? (fills && c.Angle < 360 ? c.Range / 2 : 0);

    /// <summary>The radius an area VFX draws at on a cone: the cone's half-width where it shows (its range all around), at least
    /// 0.5 m and at most half its range (a cone shorter than 1 m gets half its range: Math.Clamp would throw on min above max).</summary>
    internal static float ConeVfxRadius(ConeBlock c, float ahead) => c.Angle >= 360 ? c.Range
        : MathF.Min(MathF.Max(ahead * MathF.Tan(MathF.Min(c.Angle, 170) * MathF.PI / 360), 0.5f), c.Range / 2);

    // A cone's VFX, placed along its aim (the delivery's own transform, which faces where the caster aims) and turned with it.
    private void ConeVfx(ConeBlock c, VfxRef vfx, int origin, string path)
    {
        if (c.VfxAhead is { } a && !(float.IsFinite(a) && a >= 0 && a <= c.Range))
            throw new BlockError(_ctx.Block, $"{path}.vfxAhead", $"{a} must be from 0 to the cone's range ({c.Range}): metres along its aim");
        var fills = VfxData.DrawsAtRadius(VfxData.Lower(_ctx, vfx, $"{path}.vfx"));
        var ahead = ConeVfxAhead(c, fills);
        var at = origin;
        if (ahead > 0)
        {
            at = _b.V("coneVfxAt", ImpactType.Transform);
            _b.Call("applyOffset", null, at, origin, _b.V("coneVfxOffset", ImpactType.Float3, Float3(0, 0, ahead)), null, null);
            _b.Pop();
        }
        PlaceVfx(vfx, null, at, "Delivery", $"{path}.vfx", fills ? ConeVfxRadius(c, ahead) : null);
    }

    /// <summary>The most copies of a zone's VFX along a line or around a ring: what one zone spawns at a time.</summary>
    internal const int MaxZoneVfx = 16;

    /// <summary>Where a zone's VFX shows, from its place, in its own axes (+Z where it faces): the middle; along a line, a copy every
    /// <see cref="ZoneBlock.VfxSpacing"/> metres (the line's width by default, at least 1 m) at the middle of each stretch; around a ring
    /// (its middle circle) or a circle with a spacing (its edge), copies that far apart. At most <see cref="MaxZoneVfx"/>, spread evenly.</summary>
    /// <param name="z">The zone.</param>
    /// <param name="fills">The VFX draws at a radius of its own (a game VFX with a <c>radius</c> parameter): a ring shows it once, drawn at its radius,
    /// unless a spacing is given.</param>
    internal static IReadOnlyList<System.Numerics.Vector3> ZoneVfxOffsets(ZoneBlock z, bool fills)
    {
        static int Count(double span, double spacing, int least) => (int)Math.Clamp(Math.Ceiling(span / spacing - 1e-6), least, MaxZoneVfx);
        switch (z.Shape)
        {
            case AreaShape.Line:
            {
                var n = LineStretches(z);
                // across its facing (since 0.2.0-dev.33.23): centred on its place, along its +X
                return z.Across
                    ? Enumerable.Range(0, n).Select(i => new System.Numerics.Vector3((i + 0.5f) * z.Length / n - z.Length / 2, 0, 0)).ToArray()
                    : Enumerable.Range(0, n).Select(i => new System.Numerics.Vector3(0, 0, (i + 0.5f) * z.Length / n)).ToArray();
            }
            case AreaShape.Ring when z.VfxSpacing != null || !fills:
            case AreaShape.Circle when z.VfxSpacing != null:
            {
                var r = z.Shape == AreaShape.Ring ? (z.Radius + z.Inner) / 2 : z.Radius;
                var n = Count(2 * Math.PI * r, z.VfxSpacing ?? Math.Max(z.Radius - z.Inner, 1), 3);
                return Enumerable.Range(0, n).Select(i => 2 * MathF.PI * i / n).Select(a => new System.Numerics.Vector3(r * MathF.Sin(a), 0, r * MathF.Cos(a))).ToArray();
            }
            default:
                return [System.Numerics.Vector3.Zero];
        }
    }

    private ZoneShows ZoneVfx(ZoneBlock z, VfxRef vfx, bool moving, string path)
    {
        if (z.VfxSpacing is { } spacing && !(float.IsFinite(spacing) && spacing > 0))
            throw new BlockError(_ctx.Block, $"{path}.vfxSpacing", $"{spacing} must be more than 0: metres between copies of the VFX");
        var loop = vfx.Loop && !moving;
        // how long each carrier lives: the zone's (a moving zone's: till its next hit), or one play of a loop
        var r = loop ? vfx with { Seconds = LoopSeconds(vfx, path) } : vfx.Seconds == null ? vfx with { Seconds = moving ? z.TickEvery : z.Seconds } : vfx;
        var probe = VfxData.Lower(_ctx, r, $"{path}.vfx", loops: true);
        var offsets = ZoneVfxOffsets(z, VfxData.DrawsAtRadius(probe));
        // one VFX in the middle of a circle or a ring draws at its radius (lane D); copies, and a line's, at their own size
        var v = offsets.Count == 1 && z.Shape != AreaShape.Line ? VfxData.Lower(_ctx, r, $"{path}.vfx", radius: z.Radius, loops: true) : probe;
        return new ZoneShows(v, VfxData.Carrier(_ctx, v), offsets, loop, r.Seconds ?? 0, $"{path}.vfx");
    }

    // One play of a looping zone VFX: its Seconds, else a Kiln VFX's own length. A game VFX's own length is only known in the players' games (its
    // instance ends when its emitters do), so a loop of one says how long a play is.
    private double LoopSeconds(VfxRef vfx, string path)
    {
        if (vfx.Seconds is { } said) return Math.Max(said, VfxData.ShortestCarrier);
        if (!vfx.Name.StartsWith("game:", StringComparison.Ordinal) && !Guid.TryParse(vfx.Name, out _) && _ctx.Find(vfx.Name, $"{path}.vfx") is BlockHandle<VfxBlock> own)
        {
            var speed = VfxData.BlockValues(vfx).GetValueOrDefault("speed").Value is float s && float.IsFinite(s) ? s : 1;
            var (stop, loops) = VfxTiming.Of(own.Block, speed);
            if (!loops) return Math.Max(stop, VfxData.ShortestCarrier);
        }
        throw new BlockError(_ctx.Block, $"{path}.vfx.seconds", "a looping VFX needs seconds: how long one play lasts (a game VFX's own length is only known in the players' games)");
    }

    /// <summary>A zone's VFX: its copies' places from the zone's, and their carriers.</summary>
    private sealed record ZoneShows(VfxTarget Vfx, Guid Carrier, IReadOnlyList<System.Numerics.Vector3> Offsets, bool Loop, double Every, string Path)
    {
        private readonly List<(int At, int Entity)> _copies = [];

        /// <summary>A line that follows the ground: each copy goes up or down to the ground under its stretch (kiln.ZoneLine op copy; nothing
        /// found, or the ground refused: none). Since 0.2.0-dev.33.23.</summary>
        public bool Ground { get; init; }

        /// <summary>Spawns every copy where the zone is now.</summary>
        public void Place(EffectEmitter e, int place)
        {
            for (var i = 0; i < Offsets.Count; i++)
            {
                var at = place;
                if (Offsets[i] != System.Numerics.Vector3.Zero || Ground)
                {
                    at = e._b.V($"zoneVfxAt{i}", ImpactType.Transform);
                    int? up = null;
                    if (Ground)
                    {
                        up = e._b.V($"zoneVfxGround{i}", ImpactType.Float3);
                        e.ZoneLineCall(ZoneLineRuntime.OpCopy, e._b.V($"zoneVfxStretch{i}", ImpactType.Uint32, BitConverter.GetBytes((uint)i)), null, up, null, $"zoneLineCopy{i}");
                        e._b.Pop();
                    }
                    e._b.Call("applyOffset", null, at, place, e._b.V($"zoneVfxOffset{i}", ImpactType.Float3, Float3(Offsets[i].X, Offsets[i].Y, Offsets[i].Z)), up, null);
                    e._b.Pop();
                }
                var entity = e.PlaceCarrier(Vfx, null, at, "Delivery", Path, Carrier, i == 0 ? null : $"carrierEntityDelivery{i}");
                if (_copies.Count < Offsets.Count) _copies.Add((at, entity));
            }
            if (Loop) e._b.Deadline(Next(e), e._b.VTime("zoneVfxEvery", Every));
        }

        private static int Next(EffectEmitter e) => e._b.V("zoneVfxNext", ImpactType.Time);

        /// <summary>Once a play's time has passed (at the first hit after it), every copy plays again where it was. Timed by the program, not by
        /// asking whether a carrier is still there: the game's answer for an entity id is no proof it is the same one.</summary>
        public void Again(EffectEmitter e)
        {
            var next = Next(e);
            var replay = e._b.NewLabel();
            var later = e._b.NewLabel();
            e._b.IfPassed(next, replay);
            e._b.Goto(later);
            e._b.Mark(replay);
            for (var i = 0; i < _copies.Count; i++)
                e.PlaceCarrier(Vfx, null, _copies[i].At, "Delivery", Path, Carrier, i == 0 ? null : $"carrierEntityDelivery{i}");
            e._b.Deadline(next, e._b.VTime("zoneVfxEvery", Every));
            e._b.Mark(later);
        }
    }

    // A zone's step: on along where it faces, or after the caster's nearest enemy, as far as the step goes (and no further than them).
    private void Move(ZoneMotion m, int place, int at, float stepLength, int id, string path)
    {
        int step;
        var moved = _b.NewLabel();
        if (m.Toward == ZoneToward.Aim)
        {
            // toward the caster's aim point now (kiln.AimPoint); none: it stays
            var aimAt = _b.V("moveAimAt", ImpactType.Float3);
            var aimPlace = _b.V("moveAimPlace", ImpactType.Transform);
            // where it is, so that "no aim" leaves no step
            Sub(aimAt, at, _b.V("zero3", ImpactType.Float3));
            AimInto(aimPlace, m.AimRange, $"{path}.aimRange", aimAt, "aimMove");
            step = Sub(_b.V("toAim", ImpactType.Float3), aimAt, at);
            var length = _b.V("toAimLength", ImpactType.Float);
            _b.Call("GetLength", null, length, step);
            _b.Pop();
            var whole = _b.NewLabel();
            _b.Call("less", null, _b.VByte("cmpLess", ImpactType.CompareOp, CmpLess), length, _b.VFloat("stepLength", stepLength));
            _b.IfTrue(whole);
            _b.Call("SetLength", null, step, step, _b.VFloat("stepLength", stepLength));
            _b.Pop();
            _b.Mark(whole);
        }
        else if (m.Toward == ZoneToward.NearestEnemy)
        {
            var best = _b.V("nearestDistance", ImpactType.Float);
            var bestAt = _b.V("nearestAt", ImpactType.Float3);
            var found = _b.V("nearestFound", ImpactType.Bool);
            var no = _b.VBool("no", false);
            var yes = _b.VBool("yes", true);
            _b.Set(best, _b.VFloat("seekRange", m.SeekRange));
            _b.Set(found, no);
            InRange(place, m.SeekRange, AreaAffects.Enemies, id, null, (who, next, _) =>
            {
                var whoAt = _b.V($"whoAt{id}", ImpactType.Float3);
                _b.Call("getTransform", null, null, whoAt, who);
                _b.Pop();
                var rel = Sub(_b.V($"rel{id}", ImpactType.Float3), whoAt, at);
                var distance = _b.V($"distance{id}", ImpactType.Float);
                _b.Call("GetLength", null, distance, rel);
                _b.Pop();
                _b.Call("less", null, _b.VByte("cmpLess", ImpactType.CompareOp, CmpLess), distance, best);
                _b.IfFalse(next);
                _b.Set(best, distance);
                // a float3 has no load and store: the difference from nothing copies it
                Sub(bestAt, whoAt, _b.V("zero3", ImpactType.Float3));
                _b.Set(found, yes);
            });
            _b.Load(found);
            _b.IfFalse(moved);
            step = Sub(_b.V("toNearest", ImpactType.Float3), bestAt, at);
            var length = _b.V("toNearestLength", ImpactType.Float);
            _b.Call("GetLength", null, length, step);
            _b.Pop();
            var whole = _b.NewLabel();
            _b.Call("less", null, _b.VByte("cmpLess", ImpactType.CompareOp, CmpLess), length, _b.VFloat("stepLength", stepLength));
            _b.IfTrue(whole);
            _b.Call("SetLength", null, step, step, _b.VFloat("stepLength", stepLength));
            _b.Pop();
            _b.Mark(whole);
        }
        else step = AheadOf(place, stepLength, "Move");
        _b.Call("applyOffset", null, place, place, null, step, null);
        _b.Pop();
        Add(at, at, step);
        _b.Call("SetTransform", null, place);
        _b.Pop();
        _b.Mark(moved);
    }

    // The world offset of a distance along where a transform faces.
    private int AheadOf(int transform, float distance, string tag)
    {
        var forward = ForwardOf(transform, tag);
        var step = _b.V($"step{tag}", ImpactType.Float3);
        _b.Call("SetLength", null, step, forward, _b.VFloat($"distance{tag}", distance));
        _b.Pop();
        return step;
    }

    private int Add(int to, int a, int b)
    {
        _b.Call("add", null, to, _b.VByte("opAdd", ImpactType.MathOp, 0), a, b);
        _b.Pop();
        return to;
    }

    /// <summary>Jumps to <paramref name="skip"/> unless who stands (where they stand, as a zone's query counts them) within half a width of the line from
    /// <paramref name="at"/> along <paramref name="forward"/>: the beam's measure (see the file's head).</summary>
    private void WithinLine(int who, int at, int forward, float halfWidth, int id, ProgramBuilder.Label skip)
    {
        var whoAt = _b.V($"whoAt{id}", ImpactType.Float3);
        _b.Call("getTransform", null, null, whoAt, who);
        _b.Pop();
        var rel = Sub(_b.V($"rel{id}", ImpactType.Float3), whoAt, at);
        var length = _b.V($"length{id}", ImpactType.Float);
        _b.Call("GetLength", null, length, rel);
        _b.Pop();
        var along = _b.V($"along{id}", ImpactType.Float3);
        _b.Call("SetLength", null, along, forward, length);
        _b.Pop();
        var off = Sub(_b.V($"off{id}", ImpactType.Float3), rel, along);
        var away = _b.V($"away{id}", ImpactType.Float);
        _b.Call("GetLength", null, away, off);
        _b.Pop();
        _b.Call("less", null, _b.VByte("cmpLess", ImpactType.CompareOp, CmpLess), away, _b.VFloat($"halfWidth{id}", halfWidth));
        _b.IfFalse(skip);
    }

    /// <summary>Jumps to <paramref name="skip"/> when who stands closer than <paramref name="inner"/> to <paramref name="at"/>: a ring's inside.</summary>
    private void Outside(int who, int at, float inner, int id, ProgramBuilder.Label skip)
    {
        var whoAt = _b.V($"whoAt{id}", ImpactType.Float3);
        _b.Call("getTransform", null, null, whoAt, who);
        _b.Pop();
        var rel = Sub(_b.V($"rel{id}", ImpactType.Float3), whoAt, at);
        var length = _b.V($"length{id}", ImpactType.Float);
        _b.Call("GetLength", null, length, rel);
        _b.Pop();
        _b.Call("less", null, _b.VByte("cmpLess", ImpactType.CompareOp, CmpLess), length, _b.VFloat($"inner{id}", inner));
        _b.IfTrue(skip);
    }

    private void Chain(ChainBlock c, int origin, int id, string path)
    {
        var targets = c.Targets ?? (c.Affects == AreaAffects.Enemies ? DeliveryTargets.Enemy : DeliveryTargets.Ally);
        var chest = ChestOf(Caster, "casterChest");
        var forward = ForwardOf(origin, "");
        var share = ConeShare(c.Angle);
        var end = _b.NewLabel();
        var hit = new List<int>();
        var from = origin;
        var first = 0;
        int? fellBack = targets == DeliveryTargets.AllyOrSelf && c.Jumps > 0 ? _b.VBool("fellBackOnCaster", false) : null;
        if (targets == DeliveryTargets.Self)
        {
            // the caster is the first; the jumps go on from them, to allies
            hit.Add(Caster);
            if (c.Vfx is { } vfx) PlaceVfx(vfx, Caster, null, "Hop0", $"{path}.vfx");
            OnTarget(c.Effects, Caster, $"{path}.effects");
            from = _b.V("hopAt0", ImpactType.Transform);
            _b.Call("getTransform", null, from, null, Caster);
            _b.Pop();
            first = 1;
        }
        for (var k = first; k <= c.Jumps; k++)
        {
            var hop = id + 100 * (k + 1);
            var before = hit.ToArray();
            var found = _b.NewLabel();
            var here = _b.V($"hopAt{k}", ImpactType.Transform);
            var enemies = targets == DeliveryTargets.Enemy;
            InRange(from, k == 0 ? c.Range + 1 : c.JumpRange, enemies ? AreaAffects.Enemies : AreaAffects.Friends, hop,
                (who, next) =>
                {
                    if (k == 0) WithinAim(who, chest, forward, share, null, hop, next);
                    for (var w = 0; w < before.Length; w++)
                    {
                        // the first hop's entity holds whoever its query looked at last when it fell back on the caster: not someone it reached
                        var check = _b.NewLabel();
                        if (w == 0 && fellBack is { } fb)
                        {
                            _b.Load(fb);
                            _b.IfTrue(check);
                        }
                        _b.Call("isSameEntity", null, who, before[w]);
                        _b.IfTrue(next);
                        _b.Mark(check);
                    }
                },
                (who, _, _) =>
                {
                    hit.Add(who);
                    if (c.Vfx is { } vfx) PlaceVfx(vfx, who, null, $"Hop{k}", $"{path}.vfx");
                    OnTarget(c.Effects, who, $"{path}.effects");
                    _b.Call("getTransform", null, here, null, who);
                    _b.Pop();
                    _b.Goto(found);
                },
                any: targets == DeliveryTargets.Any, notSelf: !enemies);
            // the query ran out: nobody left to reach. With AllyOrSelf and no ally in front, the caster is the first
            if (k == 0 && targets == DeliveryTargets.AllyOrSelf)
            {
                if (c.Vfx is { } vfx) PlaceVfx(vfx, Caster, null, "HopSelf", $"{path}.vfx");
                OnTarget(c.Effects, Caster, $"{path}.effects");
                if (c.Jumps == 0) _b.Goto(end);
                else
                {
                    // and the jumps go on from the caster
                    _b.Set(fellBack!.Value, _b.VBool("yes", true));
                    _b.Call("getTransform", null, here, null, Caster);
                    _b.Pop();
                    _b.Goto(found);
                }
            }
            else _b.Goto(end);
            _b.Mark(found);
            from = here;
        }
        _b.Mark(end);
    }

    private void Summon(SummonBlock s, int origin, int id, string path)
    {
        var template = Guid.TryParse(s.Template.Value, out var guid)
            ? _b.VGuid("summon", ImpactType.Template, guid)
            : _b.VLate("summon", ImpactType.Template, "template", s.Template.Value, _ctx.Block, $"{path}.template");
        var yes = _b.VBool("yes", true);
        var no = _b.VBool("no", false);
        var spawned = new List<int>();
        var from = origin;
        var ahead = s.Ahead;
        // Kiln's link to the caster and the cap (since 0.2.0-dev.32.37; Kiln.Abilities Summons): the game's DespawnLink cannot name the
        // caster from a delivery (docs/re/abilities.md, "A summon's link to its caster"). kiln.Summon asks a refusing cap first and is handed each summon.
        var rule = SummonRuleOf(s, path);
        int? ruleVar = rule != null ? _b.V($"summonRule{id}", ImpactType.Uint32, BitConverter.GetBytes(rule.Key)) : null;
        if (s.At == PlaceAt.Aim)
        {
            // from the caster's aim, side by side across it; in front of the caster when there is none (since 0.2.0-dev.32.37)
            from = _b.V("summonFrom", ImpactType.Transform);
            _b.Call("applyOffset", null, from, origin, _b.V("summonAhead", ImpactType.Float3, Float3(0, 0, s.Ahead)), null, null);
            _b.Pop();
            AimInto(from, s.AimRange, $"{path}.aimRange", onFail: s.OnFail, failPath: path);
            ahead = 0;
        }
        // a refusing cap is asked last before the spawns (after the aim, whose onFail ends the program: a room it reserved would stay
        // held for SummonTable.ReservationMs); replacing the oldest always summons: Kiln makes the room after
        ProgramBuilder.Label? refused = null;
        if (rule is { Max: not null, OnMax: SummonOverflow.Refuse })
        {
            refused = _b.NewLabel();
            SummonCall(SummonRuntime.OpRoom, null, ruleVar!.Value, $"summonRoom{id}");
            _b.IfFalse(refused);
        }
        for (var i = 0; i < s.Count; i++)
        {
            var place = _b.V($"summonAt{i}", ImpactType.Transform);
            _b.Call("applyOffset", null, place, from, _b.V($"summonOffset{i}", ImpactType.Float3, Float3((i - (s.Count - 1) / 2f) * 1.5f, 0, ahead)), null, null);
            _b.Pop();
            if (i == 0 && s.Vfx is { } vfx) PlaceVfx(vfx, null, place, "Delivery", $"{path}.vfx");
            var entity = _b.V($"summoned{i}", ImpactType.Entity);
            spawned.Add(entity);
            // a side of its own: not the caster's faction, the one given (the game's own programs pass an OverrideFaction here)
            if (s.Side is { } side)
                _b.Call("spawnEntity", null, entity, no, no, yes, no, template, place, null, null, null, null, null, _b.VByte($"summonSide", ImpactType.FactionType, (byte)side));
            else _b.Call("spawnEntity", null, entity, no, no, yes, yes, template, place, null, null, null, null, null, null);
            _b.Pop();
            if (ruleVar is { } rv)
            {
                SummonCall(SummonRuntime.OpTrack, entity, rv, $"summonTrack{id}_{i}");
                _b.Pop();
            }
        }
        // a tracked summon's lifetime is Kiln's (the delivery ends now); an untracked one's is the delivery's wait, as before
        if (rule == null && s.Seconds is { } seconds)
        {
            _b.Wait(_b.VTime("seconds", seconds));
            foreach (var entity in spawned)
            {
                _b.Call("destroyEntity", null, entity);
                _b.Pop();
            }
        }
        if (refused is { } r) _b.Mark(r);
    }

    /// <summary>kiln.Summon's hash (FNV-1a-32 of the name).</summary>
    internal static readonly uint SummonNative = RunNatives.Fnv(SummonRuntime.NativeName);

    /// <summary>The block's summon rule, registered with Kiln.Abilities, or null when its summons are neither linked to the caster,
    /// capped nor kept from loot (despawnWith: never, no max, noLoot false): then the program is what it was before 0.2.0-dev.32.37.</summary>
    private SummonRule? SummonRuleOf(SummonBlock s, string path)
    {
        var noLoot = s.NoLoot ?? s.Side == Faction.PlayerAlly;
        if (s.DespawnWith == SummonDespawn.Never && s.Max == null && !noLoot) return null;
        var name = _ctx.Block[(_ctx.Block.LastIndexOf(' ') + 1)..];
        var group = path == "delivery" ? $"{_ctx.Mod.Id}:{name}" : $"{_ctx.Mod.Id}:{name}/{path}";
        var rule = new SummonRule(group, s.Count, s.Max, s.OnMax, s.DespawnWith, s.Seconds, _ctx.Mod.Id, noLoot);
        SummonRuntime.Rule(rule);
        if (noLoot)
        {
            SummonRuntime.Table.OnTracked = SummonLoot.Apply;
            SummonRuntime.Table.OnNoLootDied = SummonLoot.Died;
        }
        return rule;
    }

    // kiln.Summon(op, caster, summon, rule)
    private void SummonCall(uint op, int? summon, int rule, string site) =>
        _b.CallNative(SummonRuntime.NativeName, SummonNative, site,
            [_b.V(op == SummonRuntime.OpRoom ? "summonOpRoom" : "summonOpTrack", ImpactType.Uint32, BitConverter.GetBytes(op)), Caster, summon, rule]);

    // kiln.AimPoint(caster, range, place): the caster's aim point into `place`, which keeps its value when there is none; with an
    // onFail (since the teleport-blink lane of 0.2.0-dev.32.37), no aim ends the delivery and runs onFail on the caster (server)
    private void AimInto(int place, float range, string path, int? position = null, string site = "aimPlace", IReadOnlyList<EffectRef>? onFail = null, string? failPath = null)
    {
        if (!(range > 0 && range <= Players.MaxAimRange))
            throw new BlockError(_ctx.Block, path, $"{range} must be more than 0 and at most {Players.MaxAimRange}");
        _ctx.WantAim(range);
        AimCall(_b, Caster, _b.VFloat(site == "aimPlace" ? "aimRange" : $"aimRange{site}", range), place, position, site);
        if (onFail is null)
        {
            _b.Pop();
            return;
        }
        var aimed = _b.NewLabel();
        _b.IfTrue(aimed);
        NoAim(onFail, range, Caster, site, failPath ?? path);
        _b.DestroySelf();
        _b.Halt();
        _b.Mark(aimed);
    }

    private static byte[] Float3(float x, float y, float z)
    {
        var bytes = new byte[12];
        Buffer.BlockCopy(new[] { x, y, z }, 0, bytes, 0, 12);
        return bytes;
    }

    /// <summary>A flight's start for an ability with no motion: what a staff's event does at the hand. It sends the template along the aim it was put at, and to who the cast gave it, if anyone.
    /// <paramref name="atHand"/>: it is already where the flight leaves from (a channel's spawn event puts it at the staff, facing the aim), so the flight starts there, not at the chest.</summary>
    public static (Guid Guid, byte[] Blob, string Listing) LauncherProgram(BlockContext ctx, string key, Guid template, float speed, bool atHand = false)
    {
        var b = new ProgramBuilder(key);
        var e = new EffectEmitter(b, ctx);
        var self = b.V("self", ImpactType.Entity);
        var origin = b.V("origin", ImpactType.Transform);
        var target = b.V("target", ImpactType.Entity, default, CfgTarget);
        var start = b.V("start", ImpactType.Transform);
        var velocity = b.V("velocity", ImpactType.Float3);
        var flight = b.VGuid("flight", ImpactType.Template, template);
        var yes = b.VBool("yes", true);
        var no = b.VBool("no", false);
        var free = b.NewLabel();
        var done = b.NewLabel();
        b.BeginCode();
        b.Call("getSelf", null, self);
        b.Pop();
        b.Call("getRoot", null, e.Caster);
        b.Pop();
        b.Call("getTransform", null, origin, null, self);
        b.Pop();
        var forward = e.ForwardOf(origin, "");
        b.Call("SetLength", null, velocity, forward, b.VFloat("speed", speed));
        b.Pop();
        // It leaves from the chest, in the aim's orientation: a homing flight's RandomOrientation sets its velocity from its orientation, whatever the spawn gave it.
        if (atHand) start = origin;
        else
        {
            b.Call("applyOffset", null, start, origin, b.V("startOffset", ImpactType.Float3, Float3(0, 1.3f, 0.5f)), null, null);
            b.Pop();
        }
        b.Call("isValidEntity", null, target);
        b.IfFalse(free);
        b.Call("spawnEntity", null, null, no, no, yes, yes, flight, start, null, velocity, null, target, null, null);
        b.Pop();
        b.Goto(done);
        b.Mark(free);
        b.Call("spawnEntity", null, null, no, no, yes, yes, flight, start, null, velocity, null, null, null, null);
        b.Pop();
        b.Mark(done);
        b.DestroySelf();
        b.Halt();
        b.BeginShutdown();
        b.Halt();
        var (guid, blob) = ctx.Build(b);
        return (guid, blob, b.Listing.ToString());
    }

    /// <summary>The program that goes with a character for as long as a perk or a talent lasts: stats changed, a status kept, what it does to what they hit. A stat's value is per level; the level is the
    /// float config <see cref="CfgLevel"/>, which the game scales for its own nodes. The game writes a new level into the running instance, as for its own levelled nodes, so the stats follow it
    /// each step.</summary>
    public static (Guid Guid, byte[] Blob, EffectEmitter E, string Listing) FollowerProgram(BlockContext ctx, string key, IDictionary<Stat, double> modifies, int maxLevel, StatusRef? keeps, string keepsPath,
        IReadOnlyList<EffectRef>? onStart, string onStartPath, IReadOnlyList<EffectRef> onHit, IReadOnlyList<EffectRef> onKill, IReadOnlyList<EffectRef> onHitTaken, bool stable = false,
        TriggerTargets onHitTargets = TriggerTargets.All, TriggerTargets onKillTargets = TriggerTargets.All, TriggerTargets onHitTakenTargets = TriggerTargets.All)
    {
        List<StatVar>? stats = null;
        int? status = null, level = null, applied = null;
        return WielderProgram(ctx, key, onHit, "onHit", onKill, "onKill", onHitTaken, "onHitTaken",
            (b, e) =>
            {
                b.Stable = stable;
                b.Call("getRoot", null, e.Caster);
                b.Pop();
                stats = PrepareStats(ctx, b, modifies);
                if (maxLevel > 1 && stats.Count > 0)
                {
                    level = b.VFloat("level", 1, CfgLevel);
                    applied = b.VFloat("appliedLevel", 0);
                    b.Set(applied.Value, level.Value);
                }
                ComputeStats(b, stats, level, maxLevel);
                ApplyStats(b, e, stats, revert: false);
                if (keeps != null)
                {
                    status = ctx.StatusVar(b, "keeps", keeps, keepsPath, out _);
                    // as long as the character has it: taken off at the end, and a day is longer than any session a status has to outlive
                    b.Call("applyBuff", null, status, e.Caster, null, null, b.VTime("keepsFor", 86400));
                    b.Pop();
                }
                if (onStart is { Count: > 0 }) e.OnTarget(onStart, e.Caster, onStartPath);
            },
            (b, e) =>
            {
                if (status is { } s)
                {
                    b.Call("removeBuff", null, null, s, e.Caster);
                    b.Pop();
                }
                ApplyStats(b, e, stats!, revert: true);
            },
            (b, e) =>
            {
                if (level is not { } l || applied is not { } a) return;
                var same = b.NewLabel();
                b.Call("equal", null, b.VByte("cmpEqual", ImpactType.CompareOp, 0), l, a);
                b.IfTrue(same);
                // As the game's own levelled node does in the same instance: a share is applied again with its new value, which replaces what this site gave (its
                // stored value follows). A whole number is taken back and given again.
                var whole = stats!.Where(x => x.Stat.Whole).ToList();
                ApplyStats(b, e, whole, revert: true);
                ComputeStats(b, stats!, l, maxLevel);
                ApplyStats(b, e, stats!, revert: false);
                b.Set(a, l);
                b.Mark(same);
            },
            onHitTargets: onHitTargets, onKillTargets: onKillTargets, onHitTakenTargets: onHitTakenTargets);
    }

    private sealed record StatVar(Stat Stat, double Value, string Site, int Attr, int Op, int Storage, int Sign, int Amount);

    private static List<StatVar> PrepareStats(BlockContext ctx, ProgramBuilder b, IDictionary<Stat, double> modifies)
    {
        var list = new List<StatVar>();
        foreach (var (stat, value) in modifies)
        {
            var n = list.Count;
            var at = $"modifies[{stat.Key}]";
            if (stat.Whole && value != Math.Floor(value)) throw new BlockError(ctx.Block, at, $"{value}: {stat.Key} takes whole numbers");
            if (value == 0) throw new BlockError(ctx.Block, at, "0 changes nothing");
            list.Add(new StatVar(stat, value, $"modify{n}",
                b.VGuid($"modifyAttr{n}", ImpactType.Attribute, stat.Attribute),
                b.VByte($"modifyOp{n}", ImpactType.MathOp, (byte)(stat.Subtract ? 1 : 0)),
                b.V($"modifyStorage{n}", stat.Whole ? ImpactType.Sint32 : ImpactType.Float),
                b.V($"modifySign{n}", ImpactType.Bool),
                b.V($"modifyValue{n}", stat.Whole ? ImpactType.Sint32 : ImpactType.Float)));
        }
        return list;
    }

    // Each stat's amount at the level: per level times the level. A whole number has no way from the float: one branch per level.
    private static void ComputeStats(ProgramBuilder b, List<StatVar> stats, int? level, int maxLevel)
    {
        for (var n = 0; n < stats.Count; n++)
        {
            var s = stats[n];
            if (level is not { } l)
            {
                b.Set(s.Amount, s.Stat.Whole ? b.VInt($"modifyAt1_{n}", (int)s.Value) : b.VFloat($"modifyAt1_{n}", (float)s.Value));
                continue;
            }
            if (!s.Stat.Whole)
            {
                b.Call("mul", null, s.Amount, b.VByte("opMul", ImpactType.MathOp, OpMul), l, b.VFloat($"modifyPerLevel{n}", (float)s.Value));
                b.Pop();
                continue;
            }
            var done = b.NewLabel();
            for (var k = 1; k <= maxLevel; k++)
            {
                var next = b.NewLabel();
                if (k < maxLevel)
                {
                    b.Call("less", null, b.VByte("cmpLess", ImpactType.CompareOp, CmpLess), l, b.VFloat($"belowLevel{k}", k + 0.5f));
                    b.IfFalse(next);
                }
                b.Set(s.Amount, b.VInt($"modifyValue{n}at{k}", (int)s.Value * k));
                b.Goto(done);
                b.Mark(next);
            }
            b.Mark(done);
        }
    }

    private static void ApplyStats(ProgramBuilder b, EffectEmitter e, List<StatVar> stats, bool revert)
    {
        foreach (var s in stats)
        {
            b.Call(revert ? "revertApplyAttributeValue" : "applyAttributeValue", s.Site, s.Attr, s.Op, s.Storage, s.Sign, e.Caster, null, s.Amount);
            b.Pop();
        }
    }
}
