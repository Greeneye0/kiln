// SPDX-License-Identifier: MIT
// EffectBlock -> Impact bytecode. One emitter for every trigger point: a program host (the place a projectile stopped, a weapon's
// hits, a status on its target) sets up who the caster is and who the target is, and the effects are the same statements in each.
// Who an effect reaches:
//  - Area: the query forEachEntityWithFactionInRange (as an area spell does): it runs with or without a player near, so what a
//    lab proves is what a game runs. The game's own AoE reads collision events instead, which need terrain streamed near a player.
//  - A hit from an effect is marked with the attack category Other (no vanilla item uses it), and a weapon's OnHit skips marked hits:
//    an effect that deals damage cannot trigger itself. Since 0.2.0-dev.32.37 (debuff-perkhits) the hits of a spell's or an item's own
//    delivery are not marked (Marked false: a projectile's, a zone's, a beam's, their onCast's): they are the caster's hits, as the
//    game's own spell hits are, so a perk's or a weapon's OnHit and Leech run on them. Every trigger (a weapon's, armour's, perk's or
//    talent's OnHit, OnKill, OnHitTaken; a status's programs and its OnHitDealt; a shield's OnAbsorb) and an ability's delivery (what
//    an effect's Casts starts) still mark theirs, so nothing an on-hit effect does, directly or through a status or a cast, runs it again.
namespace Kiln;

internal sealed partial class EffectEmitter
{
    private const uint CfgDamage = 0x72864524, CfgDamageScale = 0x5333fdf6;
    private static readonly Guid MagicScale = new("461946f8-b443-4dec-8dfd-3f2b63e38a60"), PhysicalScale = new("6e45319c-b82d-45b3-84d8-119e61f4c46b"),
        Health = new("61f22138-a061-4b3f-a15e-35953e731112"), Mana = new("9f15218b-a7d4-4589-8de1-d5ab745bf51a"), Stamina = new("0a0eabad-6094-4ba2-8dc5-614d500d0a34");
    private const byte Melee = 1 << 0, Magic = 1 << 2, Other = 1 << 4, AoE = 1 << 5;
    // every faction but Environment (0) and HitAll (1); isEnemy / isFriend decide who counts
    private const ushort AllFactions = 0xFFFC;

    private static readonly byte[] Up = [0, 0, 0, 0, 0, 0, 0x80, 0x3f, 0, 0, 0, 0];

    private readonly ProgramBuilder _b;
    private readonly BlockContext _ctx;
    private readonly List<(string Site, int Target, int Index, int Origin, int Radius)> _areas = new();
    private int _n, _originPosition;

    /// <summary>The variable that holds the caster.</summary>
    public int Caster { get; }

    /// <summary>Another run of effects in the same program: the caster's variable is shared, the rest is fresh.</summary>
    private EffectEmitter(ProgramBuilder b, BlockContext ctx, int caster, int firstId)
    {
        _b = b;
        _ctx = ctx;
        Caster = caster;
        _n = firstId;
    }

    /// <summary>This program's first damage is the spell's main hit: it takes the used item's damage, so the staff's power and the spell's
    /// count in a real cast, while its own value stands when nothing was used (a RunImpact). A <see cref="DamageBlock.Flat"/> one does not.</summary>
    public bool Primary { get; set; }

    /// <summary>Whether this program's hits other than its main one carry <c>AttackCategories.Other</c>, the mark every on-hit trigger
    /// skips (true, the default: a trigger's, a status's, an ability's). False for a spell's or an item's own delivery (since
    /// 0.2.0-dev.32.37): its hits are the caster's, so on-hit effects and leech run on them.</summary>
    public bool Marked { get; init; } = true;

    /// <summary>The main hit found, for the spell's item.</summary>
    public DamageBlock? PrimaryDamage { get; private set; }
    /// <summary>The first area's radius and the first status's seconds: the tooltip's numbers.</summary>
    public float? FirstRadius { get; private set; }
    public double? FirstStatusSeconds { get; private set; }

    public EffectEmitter(ProgramBuilder b, BlockContext ctx)
    {
        _b = b;
        _ctx = ctx;
        Caster = b.V("caster", ImpactType.Entity);
    }

    // ---- what every hit deals beyond its numbers (a wand attack's multishot share and overcharge): set around one delivery's lowering ----
    // Only a delivery's own programs take it (PointProgram, ProjectileProgram, DeliveryProgram): a status or another delivery lowered on the way has its own.
    [ThreadStatic] private static HitScale? _ambientHits;
    private HitScale _hits = HitScale.None;
    private static HitScale DeliveryHits => _ambientHits ?? HitScale.None;
    /// <summary>The scale of the delivery being lowered now (DeliveryPrograms' placed delivery takes it too).</summary>
    internal static HitScale DeliveryScale => DeliveryHits;
    /// <summary>What every hit of this program deals beyond its numbers.</summary>
    internal HitScale Scale { get => _hits; init { _hits = value; _delivery = true; _mainAt = _ambientMainAt; } }
    // this program is a delivery's own (it takes the delivery's scale)
    private bool _delivery;
    // where the main hit is, when it is known before (an eternal twin's own delivery: the spell's main hit, not an extra effect before it)
    private string? _mainAt;
    [ThreadStatic] private static string? _ambientMainAt;
    /// <summary>The delivery programs made until the scope ends take as their main hit only the damage at this path (null: the first damage),
    /// as <see cref="PrimaryPath"/> said it (Compiler.LowerDelivery, for an eternal twin whose extra effects run before the spell's main hit).</summary>
    internal static IDisposable MainAt(string? path)
    {
        var was = _ambientMainAt;
        _ambientMainAt = path;
        return new MainScope(was);
    }
    private sealed class MainScope(string? was) : IDisposable { public void Dispose() => _ambientMainAt = was; }
    /// <summary>Where the main hit (<see cref="PrimaryDamage"/>) is in the block: its effect's path.</summary>
    public string? PrimaryPath { get; private set; }
    /// <summary>How many damages of the delivery's own programs are not the main hit bound to the used item's power (a flat main hit, any other
    /// hit): what an eternal twin's damage factor reaches only through a delivery of its own.</summary>
    public int Unbound { get; private set; }
    private sealed class HitsScope(HitScale? was) : IDisposable { public void Dispose() => _ambientHits = was; }
    // Whether the delivery being lowered now is a spell's or an item's own (its hits unmarked: Marked false): set around one delivery's
    // lowering as the scale is, and read by the same delivery programs only
    [ThreadStatic] private static bool _ambientOwn;
    /// <summary>Whether the delivery programs made now mark their hits (false for a spell's or an item's own delivery).</summary>
    internal static bool DeliveryMarked => !_ambientOwn;
    private sealed class OwnScope(bool was) : IDisposable { public void Dispose() => _ambientOwn = was; }
    /// <summary>The delivery programs made until the scope ends are a spell's or an item's own (<paramref name="own"/>): their hits are
    /// not marked Other (Compiler.LowerDelivery).</summary>
    internal static IDisposable OwnHits(bool own)
    {
        var was = _ambientOwn;
        _ambientOwn = own;
        return new OwnScope(was);
    }
    /// <summary>The delivery programs made until the scope ends scale every hit so (Compiler.LowerDelivery).</summary>
    internal static IDisposable Hits(HitScale hits)
    {
        var was = _ambientHits;
        _ambientHits = hits;
        return new HitsScope(was);
    }
    /// <summary>The used item's overcharge (a share), read from its configs as the game's wand projectile programs read it.</summary>
    internal const uint CfgOvercharge = 0xbc34a504;
    private const byte OpAdd = 0;   // ValuesMathOperator Add (OpMul and OpSub: DeliveryPrograms.cs)

    // The hit's attack modifier with the share and the overcharge roll: share x (1 + random[0,1) x overcharge) x the Run native's, if any.
    private int HitAttackMod(int id, int one, bool primary)
    {
        var hitShare = primary && _hits.SparesMain ? 1f : _hits.Share;
        if (hitShare == 1f && !_hits.Overcharge) return one;
        var am = one;
        if (hitShare != 1f)
        {
            var share = _b.VFloat("hitShare", hitShare);
            if (_attackMods.ContainsKey(id))
            {
                var t = _b.V($"hitMod{id}", ImpactType.Float);
                _b.Call("mul", null, t, _b.VByte("opMul", ImpactType.MathOp, OpMul), am, share);
                _b.Pop();
                am = t;
            }
            else am = share;
        }
        if (_hits.Overcharge)
        {
            var overcharge = _b.VFloat("overcharge", 0, CfgOvercharge);
            var roll = _b.V($"overchargeRoll{id}", ImpactType.Float);
            var bonus = _b.V($"overchargeBonus{id}", ImpactType.Float);
            var factor = _b.V($"overchargeFactor{id}", ImpactType.Float);
            var hit = _b.V($"overchargeHit{id}", ImpactType.Float);
            _b.Call("randomValueNode", null, roll);
            _b.Pop();
            _b.Call("mul", null, bonus, _b.VByte("opMul", ImpactType.MathOp, OpMul), roll, overcharge);
            _b.Pop();
            _b.Call("add", null, factor, _b.VByte("opAdd", ImpactType.MathOp, OpAdd), bonus, _b.VFloat("constOne", 1));
            _b.Pop();
            _b.Call("mul", null, hit, _b.VByte("opMul", ImpactType.MathOp, OpMul), factor, am);
            _b.Pop();
            am = hit;
        }
        return am;
    }

    /// <summary>Runs effects at a place, with no target: an area, a spawn, a sound can happen there, and what is said to be for the caster.</summary>
    public void AtPoint(IReadOnlyList<EffectRef> effects, int origin, int position, string path)
    {
        _originPosition = position;
        for (var i = 0; i < effects.Count; i++) Counted(effects[i], null, origin, $"{path}[{i}]");
    }

    /// <summary>Runs effects on a target.</summary>
    public void OnTarget(IReadOnlyList<EffectRef> effects, int target, string path)
    {
        for (var i = 0; i < effects.Count; i++) Counted(effects[i], target, null, $"{path}[{i}]");
    }

    /// <summary>One effect, counted against the budget of a kind's plan when one is lowered (Kinds/KindBudget.cs): a named effect is
    /// emitted again wherever it is used, so its work is counted as it happens.</summary>
    private void Counted(EffectRef r, int? target, int? origin, string path, GroundAnchor? ground = null)
    {
        var e = _ctx.Effect(r, path);
        if (KindBudget.Current is not { } budget)
        {
            One(e, target, origin, path, ground);
            return;
        }
        var named = r.Name != null;
        budget.Enter(_ctx.Block, path, named, _b.Size);
        try { One(e, target, origin, path, ground); }
        finally { budget.Leave(named); }
    }

    /// <summary>Releases the queries (the host's shutdown code).</summary>
    public void EmitShutdown()
    {
        foreach (var (site, target, index, origin, radius) in _areas)
        {
            _b.Call("destroyFactionQuery", site, target, null, index, _b.V("factions", ImpactType.FactionMask), origin, radius);
            _b.Pop();
        }
    }

    /// <summary>The effects whose <see cref="EffectBlock.Vfx"/> something else plays: a buff's list, for what it does as it starts.</summary>
    private readonly HashSet<EffectBlock> _vfxElsewhere = new(ReferenceEqualityComparer.Instance);

    private void One(EffectBlock e, int? target, int? origin, string path, GroundAnchor? ground)
    {
        var id = ++_n;
        var end = _b.NewLabel();
        if (e.Chance is { } chance)
        {
            if (chance is < 0 or > 1) throw new BlockError(_ctx.Block, $"{path}.chance", $"{chance} is outside 0..1");
            _b.Call("randomBranchNode", null, _b.VFloat($"chance{id}", (float)chance));
            _b.IfFalse(end);
        }
        // where it happens, before "who it is for" (a teleport's and a dig's place)
        var hereTarget = target;
        var hereOrigin = origin;
        // who it is for: what the trigger gives it, or the caster
        if (e.On == EffectOn.Caster)
        {
            target = Caster;
            origin = null;
        }
        // a mod's [ImpactNative] first, with the trigger's variables; false skips the rest of this effect, Then included
        if (e.Run is { } run) RunNative(run, e, target, origin, id, end, path);
        // the place: as it was, or the caster's aim (since 0.2.0-dev.32.37)
        var placeTarget = target;
        var placeOrigin = origin;
        var outerPosition = _originPosition;
        if (e.At == PlaceAt.Aim)
        {
            var (aimAt, aimPos) = ground is { } floor && floor.Range == e.AimReach
                ? (floor.Transform, floor.Position)
                : AimPlace(e, hereTarget, hereOrigin, id, path, end, target);
            placeTarget = hereTarget = null;
            placeOrigin = hereOrigin = aimAt;
            _originPosition = aimPos;
        }
        else if (!Enum.IsDefined(e.At)) throw new BlockError(_ctx.Block, $"{path}.at", $"{(int)e.At} is not a place");
        if (e.Area is { } area)
        {
            if (area.Radius <= 0) throw new BlockError(_ctx.Block, $"{path}.area.radius", $"{area.Radius} must be more than 0");
            FirstRadius ??= area.Radius;
            if (area.Vfx is { } areaVfx) PlaceVfx(areaVfx, placeTarget, placeOrigin, $"Area{id}", $"{path}.area.vfx", area.Radius);
            Area(area, placeOrigin ?? PlaceOf(placeTarget!.Value, id), id, $"{path}.area");
        }
        if (e.Spawns is { } spawns) Spawn(spawns, placeOrigin ?? PlaceOf(placeTarget!.Value, id), id, $"{path}.spawns");
        if (e.Vfx is { } vfx && !_vfxElsewhere.Contains(e)) PlaceVfx(vfx, placeTarget, placeOrigin, id.ToString(), $"{path}.vfx");
        if (e.Sound is { } sound)
        {
            if (string.IsNullOrWhiteSpace(sound.Value)) throw new BlockError(_ctx.Block, $"{path}.sound", "a sound needs a name or a GUID");
            if (!Guid.TryParse(sound.Value, out _)) _ctx.Need(ClientsLevel.Mod, $"{path}.sound", $"the sound \"{sound.Value}\" is in the mod's files");
            var tag = BlockRuntime.SoundTag(_ctx.Mod.Id, sound.Value);
            var tagVar = _b.V($"sound{id}", ImpactType.Uint32, BitConverter.GetBytes(tag));
            int at;
            if (placeTarget is { } t0)
            {
                at = _b.V($"soundAt{id}", ImpactType.Float3);
                _b.Call("getTransform", null, null, at, t0);
                _b.Pop();
            }
            else at = _originPosition;
            _b.Call("kiln.Signal", null, at, tagVar);
            _b.Pop();
        }
        if (e.Dig is { } dig) Dig(e, dig, hereOrigin ?? TransformOf(hereTarget ?? Caster, $"digAt{id}"), id, path);
        if (e.Teleport is { } teleport)
        {
            if (!Enum.IsDefined(teleport.To)) throw new BlockError(_ctx.Block, $"{path}.teleport.to", $"{(int)teleport.To} is not a destination");
            if (teleport.To == TeleportTo.Point && teleport.Point is null)
                throw new BlockError(_ctx.Block, $"{path}.teleport.to", "a teleport to a point needs the point: Point = new WorldPosition(x, y, z) (JSON \"to\": {\"x\": .., \"y\": .., \"z\": ..})");
            if (teleport.Point is not null && teleport.To != TeleportTo.Point)
                throw new BlockError(_ctx.Block, $"{path}.teleport.point", $"a point is only for To = TeleportTo.Point (this teleport goes to {teleport.To.ToString().ToLowerInvariant()})");
            if (teleport.Point is { } p2 && !(double.IsFinite(p2.X) && double.IsFinite(p2.Y) && double.IsFinite(p2.Z)))
                throw new BlockError(_ctx.Block, $"{path}.teleport.to", $"{p2} is not a point: x, y and z are finite numbers of metres");
            Teleport(e, teleport, target, teleport.To == TeleportTo.Place ? hereOrigin ?? TransformOf(hereTarget ?? Caster, $"teleportAt{id}") : 0, id, path);
        }
        if (e.Leech is { } leech) Leech(leech, id, path);
        if (e.Gives is { } gives) Give(gives, target, id, path);
        _originPosition = outerPosition;
        if (e.Screen is { } screen) PlayScreen(screen, target, id, $"{path}.screen");
        var hits = e.Damage != null || e.Knockback != Knockback.None;
        if (hits || e.Heal != null || e.Restores != null || e.Removes is { Count: > 0 } || e.Cleanses is { Count: > 0 } || e.Applies != null || e.Casts != null || e.TakesCharges != null || e.Revives != null)
        {
            if (target is not { } t)
                throw new BlockError(_ctx.Block, path, "this place has no target of its own: put damage, heal, restores, removes, cleanses, applies, casts and revives inside an Area, say On = EffectOn.Caster, or use a trigger that has a target");
            // a revive: the server revives the target when it is a downed player (Players.Revive); not where the target is known
            // to be alive (an area's or a zone's living ones: its downed ones get it in their own branch, InRange)
            if (e.Revives is { } revives)
            {
                var tag = ReviveTagOf(revives, $"{path}.revives");
                if (!_livingTargets)
                {
                    Signal(AbilityRuntime.ReviverTag, Caster, "reviver");  // who revives, first in the same step (a signal carries no root)
                    Signal(tag, t, $"revive{tag:x8}");
                }
            }
            if (hits) Hit(e, t, id, path);
            if (e.Heal is { } heal) Change("Health", Health, heal, t, id);
            if (e.Restores is { } r)
            {
                if (r.Health != 0) Change("Health", Health, r.Health, t, id);
                if (r.Mana != 0) Change("Mana", Mana, r.Mana, t, id);
                if (r.Stamina != 0) Change("Stamina", Stamina, r.Stamina, t, id);
            }
            if (e.Removes is { Count: > 0 } removes)
                for (var i = 0; i < removes.Count; i++)
                {
                    var status = _ctx.StatusVar(_b, $"remove{id}.{i}", removes[i], $"{path}.removes[{i}]", out _);
                    _b.Call("removeBuff", null, null, status, t);
                    _b.Pop();
                }
            if (e.Cleanses is { Count: > 0 } cleanses)
                for (var i = 0; i < cleanses.Count; i++)
                {
                    if (cleanses[i].IsNone) throw new BlockError(_ctx.Block, $"{path}.cleanses[{i}]", "a buff tag: \"poison\", \"fire\", \"frost\", \"slow\", \"bleed\", \"shroud\", \"stun\", \"wet\" or a mod's own");
                    Signal(AbilityRuntime.CleanseTag(cleanses[i]), t, $"cleanse{id}.{i}");
                }
            if (e.Applies is { } a) Apply(a, t, id, path);
            if (e.Casts is { } casts) Signal(AbilityRuntime.CastTag(_ctx, casts, e.CastsFrom, $"{path}.casts"), t, $"casts{id}");
            if (e.TakesCharges is { } takes) Signal(AbilityRuntime.TakeTag(takes.Item, takes.Count), t, $"takes{id}");
        }
        if (e.Then is { Count: > 0 } then)
        {
            if (target is { } t2) OnTarget(then, t2, $"{path}.then");
            else AtPoint(then, origin!.Value, _originPosition, $"{path}.then");
        }
        _b.Mark(end);
    }

    private void Change(string name, Guid attribute, int amount, int target, int id)
    {
        _b.Call("changeAttributeValue", null, _b.VGuid($"attr{name}", ImpactType.Attribute, attribute), _b.VByte("opAdd", ImpactType.MathOp, 0),
            _b.V($"old{name}{id}", ImpactType.Sint32), target, null, _b.VInt($"amount{name}{id}", amount));
        _b.Pop();
    }

    private void Spawn(TemplateRef what, int place, int id, string path)
    {
        if (string.IsNullOrWhiteSpace(what.Value)) throw new BlockError(_ctx.Block, path, "spawns needs a template: a GameTemplates constant or a GUID");
        var template = Guid.TryParse(what.Value, out var guid)
            ? _b.VGuid($"spawn{id}", ImpactType.Template, guid)
            : _b.VLate($"spawn{id}", ImpactType.Template, "template", what.Value, _ctx.Block, path);
        var yes = _b.VBool("yes", true);
        var no = _b.VBool("no", false);
        _b.Call("spawnEntity", null, null, no, no, yes, yes, template, place, null, null, null, null, null, null);
        _b.Pop();
    }

    // Impact programs have no "play VFX": they spawn a template that carries one, as the game's own programs do. Spawned where the effect happens, or at the target's slot;
    // on a body without that slot, at the target. Parameters, a tint, a size and a zone's radius are the carrier's block (since 0.2.0-dev.32.37; before, a play the server relayed).
    internal void PlaceVfx(VfxRef r, int? target, int? origin, string tag, string path, float? radius = null)
    {
        var v = VfxData.Lower(_ctx, r, path, radius: radius);
        PlaceCarrier(v, target, origin, tag, path);
    }

    /// <summary>Spawns the carrier of a VFX already lowered (<see cref="PlaceVfx"/>); its entity is <c>carrierEntity{tag}</c> (or
    /// <paramref name="entityName"/>). <paramref name="carrier"/>: the carrier template, when the caller made it already.</summary>
    internal int PlaceCarrier(VfxTarget v, int? target, int? origin, string tag, string path, Guid? carrier = null, string? entityName = null)
    {
        var template = _b.VGuid($"carrier{tag}", ImpactType.Template, carrier ?? VfxData.Carrier(_ctx, v));
        var place = origin ?? 0;
        if (target is { } t)
        {
            place = _b.V($"carrierAt{tag}", ImpactType.Transform);
            _b.Call("getTransform", null, place, null, t);
            _b.Pop();
            if (v.Slot != Slot.Root)
            {
                _b.Call("GetSlotTransform", null, place, null, _b.VSlot($"carrierSlot{tag}", v.Slot, _ctx.Block, $"{path}.slot"), t, null);
                _b.Pop();
            }
        }
        var no = _b.VBool("no", false);
        var entity = _b.V(entityName ?? $"carrierEntity{tag}", ImpactType.Entity);
        _b.Call("spawnEntity", null, entity, no, no, no, no, template, place, null, null, null, null, null, null);
        _b.Pop();
        return entity;
    }

    private void Hit(EffectBlock e, int target, int id, string path)
    {
        var (damage, category, physical, primary) = DamagePart(e, id, path);
        damage = MaxHealthShare(e, damage, target, id, path);
        var pos = PositionOf(target, id);
        var one = HitAttackMod(id, _attackMods.TryGetValue(id, out var am) ? am : _b.VFloat("one", 1), primary);  // a Run native's attackMod, or 1; a share and overcharge
        var zero = _b.VFloat("zero", 0);
        var yes = _b.VBool("yes", true);
        var no = _b.VBool("no", false);
        _b.Call("applyDamage", null,
            _b.V($"blocked{id}", ImpactType.Bool), Caster, target, pos,
            _b.V("normal", ImpactType.Float3, Up),
            _b.VByte("direction", ImpactType.Direction, 1), one, zero, zero, null, _b.VInt("special", 0),
            _b.VGuid($"scale{id}", ImpactType.Attribute, physical ? PhysicalScale : MagicScale, primary ? CfgDamageScale : 0),
            _b.VByte($"push{id}", ImpactType.Push, (byte)e.Knockback), _b.VU16($"reaction{id}", ImpactType.Reaction, (ushort)e.Flinch),
            damage,
            _b.VByte($"category{id}", ImpactType.AttackMask, category), _b.V("weapon", ImpactType.WeaponCategory),
            _b.V("material", ImpactType.Material), null, no, yes, no, _b.VByte("visceral", ImpactType.Visceral, 0), no, no);
        _b.Pop();
    }

    /// <summary>The damage setup the hit deals: the effect's own, or with a share of maximum health (MaxHealthShares.cs) a copy that
    /// kiln.MaxHealthShare fills right before the hit: the effect's numbers plus the share of the target's Health_Max, which the game's
    /// own fetchOptionalAttribute reads here (0 first: in an area's loop the last target's maximum must not stay for one without health).</summary>
    private int MaxHealthShare(EffectBlock e, int damage, int target, int id, string path)
    {
        if (MaxHealthShares.SpecOf(_ctx, e.Damage, $"{path}.damage") is not { } spec) return damage;
        if (MaxHealthShares.NativesOff())
        {
            // no kiln.MaxHealthShare on this build: a call would stop the program, so the hit deals its own numbers
            MaxHealthShares.Without(_ctx.Block);
            return damage;
        }
        var specId = MaxHealthShares.Add(spec);
        var maxHealth = _b.V($"maxHealth{id}", ImpactType.Sint32);
        _b.Zero(maxHealth);
        _b.Call("fetchOptionalAttribute", null, maxHealth, _b.VGuid("attrHealthMax", ImpactType.Attribute, MaxHealthShares.HealthMax), target);
        _b.Pop();
        var hit = _b.V($"hitDamage{id}", ImpactType.Damage);
        _b.CallNative(MaxHealthShares.NativeName, MaxHealthShares.NativeHash, $"share{id}",
            [hit, damage, target, maxHealth, _b.V($"shareSpec{id}", ImpactType.Uint32, BitConverter.GetBytes(specId))]);
        _b.Pop();
        Shares.Add(spec);
        return hit;
    }

    /// <summary>The shares of maximum health this program's hits take, in the order their effects were compiled (tests read them).</summary>
    internal List<MaxHealthShares.Spec> Shares { get; } = new();

    // The attack kinds of the hits this program deals, in the order their effects were compiled (tests read them).
    private readonly List<byte> _categories = new();
    internal IReadOnlyList<byte> HitCategories => _categories;

    // The effect's damage setup variable and its hit's category, made once per effect (a Run native binds the same one).
    private readonly Dictionary<int, (int Damage, byte Category, bool Physical, bool Primary)> _damages = new();
    private readonly Dictionary<int, int> _attackMods = new();

    private (int Damage, byte Category, bool Physical, bool Primary) DamagePart(EffectBlock e, int id, string path)
    {
        if (_damages.TryGetValue(id, out var have)) return have;
        var d = e.Damage ?? new DamageBlock();
        var main = Primary && e.Damage != null && PrimaryDamage == null && (_mainAt == null || _mainAt == path);
        if (main) (PrimaryDamage, PrimaryPath) = (d, path);
        var primary = main && !d.Flat;
        var setup = new[] { d.Cut, d.Pierce, d.Blunt, d.Fire, d.Ice, d.Shroud, d.Lightning, 0f, d.Poison };
        var bytes = new byte[52];
        Buffer.BlockCopy(setup, 0, bytes, 0, 36);
        BitConverter.GetBytes(d.Wood).CopyTo(bytes, 36);
        BitConverter.GetBytes(d.Stone).CopyTo(bytes, 40);
        BitConverter.GetBytes(d.Metal).CopyTo(bytes, 44);
        BitConverter.GetBytes(d.Explosion).CopyTo(bytes, 48);
        // a share of maximum health counts with the numbers (an effect that only has a cutting share is a physical hit)
        static float Physical(DamageShares? s) => s is null ? 0 : s.Cut + s.Pierce + s.Blunt;
        var physical = d.Cut + d.Pierce + d.Blunt > 0 ||
            Physical(d.MaxHealthShare) + Physical(d.Elite?.MaxHealthShare) + Physical(d.Boss?.MaxHealthShare) > 0;
        // the main hit is the spell's blast (Magic, Area); any other is marked Other where the program's hits are marked (a trigger's, a
        // status's, an ability's), and is a plain hit of its kind in a spell's or an item's own delivery (debuff-perkhits, 32.37)
        var category = (byte)((physical ? Melee : Magic) | (main ? AoE : Marked ? Other : 0));
        _categories.Add(category);
        // In a program that runs with a used item the game writes the item's power into the first variable of this type, whatever its config
        // (0x192250, by way of the type scan at 0x98c9d0). So that variable is always this one: the main hit's, or else a spare nobody reads, and
        // the numbers an author wrote for every other hit stay as written.
        var damage = _b.V("itemDamage", ImpactType.Damage);
        if (primary) _b.SetVar(damage, bytes, CfgDamage);
        else damage = _b.V($"damage{id}", ImpactType.Damage, bytes);
        if (!primary && _delivery) Unbound++;
        return _damages[id] = (damage, category, physical, primary);
    }

    private void Apply(StatusApply a, int target, int id, string path)
    {
        var status = _ctx.StatusVar(_b, $"status{id}", a.Status, $"{path}.applies", out var own);
        var seconds = a.Seconds ?? own;
        if (seconds is { } known) FirstStatusSeconds ??= known;
        // unconnected: the status's own time (a game status: its time is the game's business)
        _b.Call("applyBuff", null, status, target, null, null, seconds is > 0 and { } s ? _b.VTime($"statusFor{id}", s) : null);
        _b.Pop();
    }

    private int TransformOf(int entity, string name)
    {
        var t = _b.V(name, ImpactType.Transform);
        _b.Call("getTransform", null, t, null, entity);
        _b.Pop();
        return t;
    }

    private int PlaceOf(int target, int id)
    {
        var place = _b.V($"place{id}", ImpactType.Transform);
        _b.Call("getTransform", null, place, null, target);
        _b.Pop();
        return place;
    }

    private void Area(AreaBlock area, int origin, int id, string path) =>
        InRange(origin, area.Radius, area.Affects, id, null, (who, _, _) => OnTarget(area.Effects, who, $"{path}.effects"),
            reviveFrom: area.Effects, revivePath: $"{path}.effects");

    // InRange's body runs on living ones only (health above 0): an effect's revive is left to the downed branch
    private bool _livingTargets;

    /// <summary>A revive's signal tag (<see cref="AbilityRuntime.ReviveTag"/>), its health share checked.</summary>
    private uint ReviveTagOf(PlayerReviveBlock r, string path)
    {
        if (!double.IsFinite(r.Health) || r.Health <= 0 || r.Health > 1)
            throw new BlockError(_ctx.Block, $"{path}.health", $"{r.Health} is not a share of the player's maximum health: more than 0 and at most 1 (0.5 = half)");
        return AbilityRuntime.ReviveTag(r.Health);
    }

    /// <summary>The revive tags of these effects (each effect's own revives; not its Then or nested areas), each once.</summary>
    private List<uint> RevivesIn(IReadOnlyList<EffectRef> effects, string path)
    {
        var tags = new List<uint>();
        for (var i = 0; i < effects.Count; i++)
            if (_ctx.Effect(effects[i], $"{path}[{i}]") is { Revives: { } r } && ReviveTagOf(r, $"{path}[{i}].revives") is var tag && !tags.Contains(tag))
                tags.Add(tag);
        return tags;
    }

    /// <summary>Everyone in range who counts. <paramref name="filter"/> jumps to its label to skip one; <paramref name="body"/> gets the one found, and the labels of the next and of the end.</summary>
    /// <param name="any">Enemies and friends alike: no side test.</param>
    /// <param name="notSelf">Never the caster.</param>
    /// <param name="reviveFrom">The effects the body runs: when one revives (<see cref="EffectBlock.Revives"/>), a downed one in range
    /// (the game's Dead state, no health) gets those revives, and nothing else (since 0.2.0-dev.33.23).</param>
    /// <param name="revivePath">Where <paramref name="reviveFrom"/> is, for errors.</param>
    private void InRange(int origin, float range, AreaAffects affects, int id, Action<int, ProgramBuilder.Label>? filter, Action<int, ProgramBuilder.Label, ProgramBuilder.Label> body,
        bool any = false, bool notSelf = false, IReadOnlyList<EffectRef>? reviveFrom = null, string? revivePath = null)
    {
        var revives = reviveFrom is { Count: > 0 } ? RevivesIn(reviveFrom, revivePath ?? "effects") : null;
        var site = $"area{id}";
        var who = _b.V($"who{id}", ImpactType.Entity);
        var index = _b.V($"index{id}", ImpactType.Uint32);
        var radius = _b.VFloat($"radius{id}", range);
        var factions = _b.VU16("factions", ImpactType.FactionMask, AllFactions);
        _areas.Add((site, who, index, origin, radius));
        _b.Zero(index);
        var next = _b.NewLabel();
        var done = _b.NewLabel();
        _b.Mark(next);
        _b.Call("forEachEntityWithFactionInRange", site, who, null, index, factions, origin, radius);
        _b.IfFalse(done);
        if (notSelf)
        {
            _b.Call("isSameEntity", null, Caster, who);
            _b.IfTrue(next);
        }
        if (!any)
        {
            _b.Call(affects == AreaAffects.Enemies ? "isEnemy" : "isFriend", null, Caster, who);
            _b.IfFalse(next);
        }
        // Only what has health: the query also finds a creature's child entities (weak spots, VFX links). The game keeps one hit per root
        // target and impact, and a hit kept on a VFX link is lost, so hitting those too lost the damage at random.
        var health = _b.V($"whoHealth{id}", ImpactType.Sint32);
        _b.Zero(health);
        _b.Call("fetchOptionalAttribute", null, health, _b.VGuid("attrHealth", ImpactType.Attribute, Health), who);
        if (revives is not { Count: > 0 })
        {
            _b.Pop();
            _b.Load(health);
            _b.IfFalse(next);
            filter?.Invoke(who, next);
            body(who, next, done);
            _b.Goto(next);
            _b.Mark(done);
            return;
        }
        // with a revive: one with a Health attribute and no health that the game marks Dead is a downed player; it gets the
        // revives only (the server checks again before it revives). The living ones get the effects, without the revives.
        _b.IfFalse(next);  // no Health attribute at all: a child entity
        var alive = _b.NewLabel();
        _b.Load(health);
        _b.IfTrue(alive);
        _b.Call("isInState", null, _b.VByte("stateDead", ImpactType.StateFlag, StateDead), who);
        _b.IfFalse(next);
        filter?.Invoke(who, next);
        Signal(AbilityRuntime.ReviverTag, Caster, "reviver");  // who revives, first in the same step (a signal carries no root)
        foreach (var tag in revives) Signal(tag, who, $"revive{tag:x8}");
        _b.Goto(next);
        _b.Mark(alive);
        filter?.Invoke(who, next);
        var outer = _livingTargets;
        _livingTargets = true;
        try { body(who, next, done); }
        finally { _livingTargets = outer; }
        _b.Goto(next);
        _b.Mark(done);
    }

    /// <summary>keen::actor::StateFlag.Dead: the game's dead mark (PlayerStateId.Dead's bit 7 of Actor.currentState).</summary>
    private const byte StateDead = 7;  // kiln-game-value: kept: keen::actor::StateFlag.Dead, the bit the game's death program sets (docs/re/combat.md "Death", sigdb combat/ActorStateTest's `mov dl,7` witness); the number GV-0440 lists as pending kiln.types; the downed branch's isInState, which the server checks again (api-player-revive 12-20)

    /// <summary>What a tooltip shows, from another program of the same block.</summary>
    public void Adopt(EffectEmitter other)
    {
        if (PrimaryDamage == null) (PrimaryDamage, PrimaryPath) = (other.PrimaryDamage, other.PrimaryPath);
        Unbound += other.Unbound;
        FirstRadius ??= other.FirstRadius;
        FirstStatusSeconds ??= other.FirstStatusSeconds;
    }

    // ---- hosts: a program that says who the caster is and who the target is, and runs the effects ----------------------------------------

    /// <summary>The program of a place: what a projectile leaves behind (a template with this as its program), or a RunImpact. It does what
    /// the block says and nothing more: a starter's own SpawnTemplate config (Ice Bolt's slowing ground zone) is not spawned.</summary>
    public static (Guid Guid, byte[] Blob, EffectEmitter E, string Listing) PointProgram(BlockContext ctx, string key, IReadOnlyList<EffectRef> effects, string path, bool primary)
    {
        var b = new ProgramBuilder(key);
        var e = new EffectEmitter(b, ctx) { Primary = primary, Scale = DeliveryHits, Marked = DeliveryMarked };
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
        e.AtPoint(effects, origin, pos, path);
        b.Halt();
        b.BeginShutdown();
        e.EmitShutdown();
        b.Halt();
        var (guid, blob) = ctx.Build(b);
        return (guid, blob, e, b.Listing.ToString());
    }

    /// <summary>Runs once on the root of whatever carries it: who used an item, who is casting (<c>ItemBlock.OnUse</c>, a template spawned by a
    /// sequence event). Caster and target are the same.</summary>
    public static (Guid Guid, byte[] Blob, EffectEmitter E, string Listing) SelfProgram(BlockContext ctx, string key, IReadOnlyList<EffectRef> effects, string path)
    {
        var b = new ProgramBuilder(key);
        var e = new EffectEmitter(b, ctx);
        b.BeginCode();
        b.Call("getRoot", null, e.Caster);
        b.Pop();
        e.OnTarget(effects, e.Caster, path);
        b.DestroySelf();     // as the game's potion program (d3c4dd63): nothing else ends the entity a use sequence's SpawnImpact spawns
        b.Halt();
        b.BeginShutdown();
        e.EmitShutdown();
        b.Halt();
        var (guid, blob) = ctx.Build(b);
        return (guid, blob, e, b.Listing.ToString());
    }

    /// <summary>The program that follows a wielder: every hit they land runs the effects on the target. Hits an effect dealt are skipped.</summary>
    public static (Guid Guid, byte[] Blob, EffectEmitter E, string Listing) OnHitProgram(BlockContext ctx, string key, IReadOnlyList<EffectRef> effects, string path) =>
        WielderProgram(ctx, key, effects, path, null, null, null, null);

    /// <summary>The program that follows whoever wields or wears something, reading the game's OnHit stream. <paramref name="onHit"/>: each hit they
    /// land, on what was hit. <paramref name="onKill"/>: each kill, on what was killed. <paramref name="onHitTaken"/>: each hit they take, on who dealt it.
    /// Hits an effect dealt are skipped, so an effect cannot trigger itself. Pass it to <see cref="BlockRuntime.AddWeapon"/>.</summary>
    public static (Guid Guid, byte[] Blob, EffectEmitter E, string Listing) WielderProgram(BlockContext ctx, string key,
        IReadOnlyList<EffectRef>? onHit, string? onHitPath, IReadOnlyList<EffectRef>? onKill, string? onKillPath, IReadOnlyList<EffectRef>? onHitTaken, string? onHitTakenPath,
        Action<ProgramBuilder, EffectEmitter>? before = null, Action<ProgramBuilder, EffectEmitter>? after = null, Action<ProgramBuilder, EffectEmitter>? every = null)
    {
        var b = new ProgramBuilder(key) { Streams = 1 << 1 };
        var e = new EffectEmitter(b, ctx);
        var stream = b.V("stream", ImpactType.EventStream);
        var hitStream = b.VByte("onHit", ImpactType.StreamType, 1);
        var i = b.V("i", ImpactType.Uint32);
        var by = b.V("by", ImpactType.Entity);
        var target = b.V("target", ImpactType.Entity);
        var killed = b.V("killed", ImpactType.Bool);
        var category = b.V("hitCategory", ImpactType.AttackMask);
        var marked = b.VByte("marked", ImpactType.AttackMask, Other);
        var step = b.NewLabel();
        var next = b.NewLabel();
        var hit = b.NewLabel();
        var dealt = b.NewLabel();
        b.BeginCode();
        before?.Invoke(b, e);
        b.Mark(step);
        every?.Invoke(b, e);
        b.Call("getRoot", null, e.Caster);
        b.Pop();
        b.Call("onEvent", null, stream, hitStream);
        b.Pop();
        b.Zero(i);
        b.Mark(next);
        // a leech reads the hit's healthChange (args[21]); bound only then, so the programs of blocks without one keep their bytes
        int? health = UsesLeech(ctx, onHit, onHitPath ?? "onHit") || UsesLeech(ctx, onKill, onKillPath ?? "onKill") ? b.V("hitHealthChange", ImpactType.Sint32) : null;
        b.Call("forEachHitEventInStream", null, null, null, null, null, null, null, onKill is { Count: > 0 } ? killed : null, null, null, null, null, category, null, null, by, null, target, null, null, null, null, health, null, i, stream);
        b.IfTrue(hit);
        b.Yield();
        b.Goto(step);
        b.Mark(hit);
        // every argument connected, as vanilla's 14 calls: this native reads matchAll without checking it (an unconnected one faults)
        b.Call("hasAttackCategory", null, marked, b.VBool("no", false), category);
        b.IfTrue(next);
        b.Call("isSameEntity", null, by, e.Caster);
        b.IfTrue(dealt);
        if (onHitTaken is { Count: > 0 })
        {
            b.Call("isSameEntity", null, target, e.Caster);
            b.IfFalse(next);
            b.Call("isValidEntity", null, by);
            b.IfFalse(next);
            e._hitHealth = null;  // the hit was taken, not dealt: nothing to leech
            e.OnTarget(onHitTaken, by, onHitTakenPath ?? "onHitTaken");
        }
        b.Goto(next);
        b.Mark(dealt);
        b.Call("isEnemy", null, e.Caster, target);
        b.IfFalse(next);
        e._hitHealth = health;
        if (onHit is { Count: > 0 }) e.OnTarget(onHit, target, onHitPath ?? "onHit");
        if (onKill is { Count: > 0 })
        {
            b.Load(killed);
            b.IfFalse(next);
            e.OnTarget(onKill, target, onKillPath ?? "onKill");
        }
        e._hitHealth = null;
        b.Goto(next);
        b.Halt();
        b.BeginShutdown();
        after?.Invoke(b, e);
        e.EmitShutdown();
        b.Halt();
        var (guid, blob) = ctx.Build(b);
        return (guid, blob, e, b.Listing.ToString());
    }

    /// <summary>Whether any of the effects, or what they run after or around them, leeches (<see cref="EffectBlock.Leech"/>).</summary>
    internal static bool UsesLeech(BlockContext ctx, IReadOnlyList<EffectRef>? effects, string path, int depth = 0)
    {
        if (effects is not { Count: > 0 } || depth > 16) return false;
        for (var i = 0; i < effects.Count; i++)
        {
            var e = ctx.Effect(effects[i], $"{path}[{i}]");
            if (e.Leech != null || UsesLeech(ctx, e.Then, $"{path}[{i}].then", depth + 1) || UsesLeech(ctx, e.Area?.Effects, $"{path}[{i}].area.effects", depth + 1))
                return true;
        }
        return false;
    }

    /// <summary>A projectile's flight, for one with effects of its own: <paramref name="onCast"/> when it leaves, <paramref name="onHit"/> on what it
    /// strikes, then as the game's own projectile program (its configs too: the look's template sets them): the material's reaction, the
    /// impact and second templates, the noise, gone. With <paramref name="creaturesFirst"/> the creatures of one step's collisions come first (struck,
    /// or flown through with <paramref name="pierce"/>); anything else stops it where it first touched, once the step's creatures are done (since
    /// 0.2.0-dev.32.37).</summary>
    /// <param name="creaturesFirst">The flight collides as the game's direct hits do (<see cref="Compiler.DirectHitFlags"/>: OnHit, no homing). False:
    /// the first touch that is not a creature stops it at once, as every flight did before 0.2.0-dev.32.37 (a homing one, whose template never checked
    /// a creature's outer shape, and one with only onCast, which bursts where the look's bolt does).</param>
    public static (Guid Guid, byte[] Blob, EffectEmitter E, string Listing) ProjectileProgram(BlockContext ctx, string key, IReadOnlyList<EffectRef>? onCast, string onCastPath,
        IReadOnlyList<EffectRef>? onHit, string onHitPath, bool primary, int pierce = 0, bool creaturesFirst = true)
    {
        const uint CfgAmmunition = 0x4baa194c, CfgUsedItem = 0x220e6b10, CfgMaterial = 0xbf09083f, CfgSpawn = 0xf6a785cd, CfgSpawn2 = 0x29aa2976, CfgNoise = 0xa19409b2;
        const uint MaterialWater = 0x69ff9049;
        var b = new ProgramBuilder(key) { Streams = 1 << 0 };
        var e = new EffectEmitter(b, ctx) { Primary = primary, Scale = DeliveryHits, Marked = DeliveryMarked };
        var all = b.V("collisions", ImpactType.EventStream);
        var notFriends = b.V("notFriends", ImpactType.EventStream);
        var notOurs = b.V("notOurs", ImpactType.EventStream);
        var streamType = b.VByte("onCollision", ImpactType.StreamType, 0);
        var yes = b.VBool("yes", true);
        var no = b.VBool("no", false);
        var i = b.V("i", ImpactType.Uint32);
        var struck = b.V("struck", ImpactType.Entity);
        var pos = b.V("position", ImpactType.Float3);
        var normal = b.V("normal", ImpactType.Float3);
        var materialId = b.V("materialId", ImpactType.Material);
        var combat = b.V("isCombatTarget", ImpactType.Bool);
        var ammunition = b.V("ammunition", ImpactType.ItemId, default, CfgAmmunition);
        var used = b.V("usedItem", ImpactType.ItemId, default, CfgUsedItem);
        var material = b.V("material", ImpactType.Material, default, CfgMaterial);
        var spawn = b.V("spawnTemplate", ImpactType.Template, default, CfgSpawn);
        var spawn2 = b.V("spawnTemplate2", ImpactType.Template, default, CfgSpawn2);
        var noise = b.V("noiseRange", ImpactType.Float, default, CfgNoise);
        var water = b.V("water", ImpactType.Material, BitConverter.GetBytes(MaterialWater));
        var inMaterial = b.V("inMaterial", ImpactType.Material);
        var equalOp = b.VByte("equalOp", ImpactType.CompareOp, 0);
        // where this collision is in the stream (Pierce, and the touch that stops it once the stream is read): the stream gives a collision again by its index
        var again = pierce > 0 || creaturesFirst;
        var at = again ? b.V("collisionAt", ImpactType.Uint32) : 0;
        var back = again ? b.V("collisionAgain", ImpactType.Uint32) : 0;
        var stops = creaturesFirst ? b.VBool("stops", false) : 0;
        var stopsAt = creaturesFirst ? b.V("stopsAt", ImpactType.Uint32) : 0;
        var step = b.NewLabel();
        var next = b.NewLabel();
        var collision = b.NewLabel();
        var idle = b.NewLabel();
        var creature = b.NewLabel();
        var burst = b.NewLabel();
        b.BeginCode();
        b.Call("getRoot", null, e.Caster);
        b.Pop();
        if (onCast is { Count: > 0 })
        {
            var cast = new EffectEmitter(b, ctx, e.Caster, 1000) { Marked = e.Marked };
            cast.OnTarget(onCast, e.Caster, onCastPath);
            e._areas.AddRange(cast._areas);
        }
        b.Mark(step);
        b.Call("onEvent", null, all, streamType);
        b.Pop();
        b.Call("filterFriends", null, notFriends, yes, all, null);
        b.Pop();
        b.Call("filterSameRoot", null, notOurs, yes, notFriends, null);
        b.Pop();
        b.Zero(i);
        // A step's collisions come in no set order, and a creature's outer body shape (Solid, on a look that checks it) can come before the shape it
        // is hit on (Combat). So what is not a creature stops it only once the whole stream is read: the first such touch is remembered, the
        // creatures of the step are struck first, as the game's own direct-hit program (c0a8231a) reads its whole stream (since 0.2.0-dev.32.37).
        // stops is only set within a step: a step that sets it ends in the burst.
        b.Mark(next);
        if (again) b.Set(at, i);
        b.Call("forEachCollisionInStream", null, null, struck, pos, normal, null, materialId, null, combat, null, i, notOurs);
        b.IfTrue(collision);
        if (creaturesFirst)
        {
            b.Load(stops);
            b.IfFalse(idle);
            // the remembered touch again, for where it bursts. isCombatTarget unasked: SpellEvents raises a touch of the world when a program reads it
            b.Set(back, stopsAt);
            b.Call("forEachCollisionInStream", null, null, null, pos, null, null, null, null, null, null, back, notOurs);
            b.Pop();
            b.Goto(burst);
        }
        b.Mark(idle);
        b.Yield();
        b.Goto(step);
        b.Mark(collision);
        b.Call("itemBasedMaterialReaction", null, inMaterial, pos, normal, materialId, combat, ammunition, used, material);
        b.Pop();
        b.Call("equal", null, equalOp, water, materialId);
        b.IfTrue(next);  // water: it flies on
        b.Load(combat);
        b.IfTrue(creature);
        if (creaturesFirst)
        {
            b.Load(stops);
            b.IfTrue(next);  // an earlier touch of this step stops it already
            b.Set(stopsAt, at);
            b.Set(stops, yes);
            b.Goto(next);
        }
        else b.Goto(burst);  // a homing flight: the first touch stops it, as before 0.2.0-dev.32.37
        b.Mark(creature);
        // Pierce: it goes through that many creatures, each once (a creature's collider meets it on several steps), and stops at the next, or at anything
        // that is not a creature
        var through = pierce > 0 ? b.VBool("through", false) : 0;
        var hitIt = b.NewLabel();
        if (pierce > 0)
        {
            for (var k = 0; k < pierce; k++)
            {
                var seen = b.V($"pierced{k}", ImpactType.Entity);
                var occupied = b.VBool($"pierced{k}Occupied", false);
                var free = b.NewLabel();
                var other = b.NewLabel();
                // A killed/despawned target still consumes one pierce; entity validity is not a free-slot marker.
                b.Load(occupied);
                b.IfFalse(free);
                b.Call("isSameEntity", null, struck, seen);
                b.IfTrue(next);
                b.Goto(other);
                b.Mark(free);
                // an entity can't be copied by a load and a store: the stream gives the same collision again, into this slot
                b.Set(back, at);
                b.Call("forEachCollisionInStream", null, null, seen, null, null, null, null, null, null, null, back, notOurs);
                b.Pop();
                b.Set(occupied, yes);
                b.Set(through, yes);
                b.Goto(hitIt);
                b.Mark(other);
            }
            // every slot holds another: this one stops it
            b.Set(through, no);
        }
        b.Mark(hitIt);
        if (onHit is { Count: > 0 }) e.OnTarget(onHit, struck, onHitPath);
        if (pierce > 0)
        {
            b.Load(through);
            b.IfTrue(next);
        }
        b.Mark(burst);
        foreach (var template in new[] { spawn, spawn2 })
        {
            b.Call("spawnEntity", null, null, no, no, yes, yes, template, null, pos, null, null, null, null, null);
            b.Pop();
        }
        b.Call("triggerNoise", null, pos, noise);
        b.Pop();
        // the entity goes at the end of the step, and the next could see the same collision again: nothing runs after the first
        b.DestroySelf();
        b.Halt();
        b.BeginShutdown();
        e.EmitShutdown();
        b.Halt();
        var (guid, blob) = ctx.Build(b);
        return (guid, blob, e, b.Listing.ToString());
    }

    /// <summary>A status's program: it runs on the status's own entity while the status lasts.</summary>
    /// <param name="ctx">The block being compiled.</param>
    /// <param name="key">The program's key.</param>
    /// <param name="s">The status.</param>
    /// <param name="signal">Since 0.2.0-dev.32.37: the tag it signals its holder with when it starts, and with <see cref="StatusControls.EndBit"/> when it ends
    /// (an absorb shield, a stun: <see cref="StatusControls"/>).</param>
    /// <returns>Its emitter too: a status's hits are always marked <c>AttackCategories.Other</c>, whatever delivery is being lowered when
    /// an inline status compiles (tests read <see cref="HitCategories"/>).</returns>
    public static (Guid Guid, byte[] Blob, EffectEmitter E, string Listing) StatusProgram(BlockContext ctx, string key, StatusBlock s, uint? signal = null)
    {
        var b = new ProgramBuilder(key);
        var e = new EffectEmitter(b, ctx);
        var target = b.V("target", ImpactType.Entity);
        var modifies = new List<(string Site, int Attr, int Op, int Storage, int Sign, int Value)>();
        b.BeginCode();
        b.Call("getBuffTarget", null, target);
        b.Pop();
        b.Call("getRoot", null, e.Caster);
        b.Pop();
        if (signal is { } started)
        {
            b.Call("kiln.Signal", null, target, b.V("statusStarted", ImpactType.Uint32, BitConverter.GetBytes(started)));
            b.Pop();
        }
        if (s.Screen is { } screenOn) e.ScreenWhile(screenOn, target, starts: true);
        foreach (var (stat, value) in s.Modifies)
        {
            var path = $"modifies[{stat.Key}]";
            if (stat.Whole && value != Math.Floor(value)) throw new BlockError(ctx.Block, path, $"{value}: {stat.Key} takes whole numbers");
            if (value == 0) throw new BlockError(ctx.Block, path, "0 changes nothing");
            var n = modifies.Count;
            var type = stat.Whole ? ImpactType.Sint32 : ImpactType.Float;
            var m = ($"modify{n}",
                b.VGuid($"modifyAttr{n}", ImpactType.Attribute, stat.Attribute),
                b.VByte($"modifyOp{n}", ImpactType.MathOp, (byte)(stat.Subtract ? 1 : 0)),
                b.V($"modifyStorage{n}", type),
                b.V($"modifySign{n}", ImpactType.Bool),
                stat.Whole ? b.VInt($"modifyValue{n}", (int)value) : b.VFloat($"modifyValue{n}", (float)value));
            modifies.Add(m);
            b.Call("applyAttributeValue", m.Item1, m.Item2, m.Item3, m.Item4, m.Item5, target, null, m.Item6);
            b.Pop();
        }
        if (s.OnApply is { Count: > 0 } onApply)
        {
            for (var i = 0; i < onApply.Count; i++)
                if (ctx.Effect(onApply[i], $"onApply[{i}]") is var first && Compiler.OnCreateVfx(first) != null) e._vfxElsewhere.Add(first);
            e.OnTarget(onApply, target, "onApply");
        }
        if (s.OnTick is { Count: > 0 } onTick)
        {
            if (s.TickEvery <= 0) throw new BlockError(ctx.Block, "tickEvery", $"{s.TickEvery} must be more than 0");
            var tick = b.NewLabel();
            var every = b.VTime("every", s.TickEvery);
            b.Mark(tick);
            b.Wait(every);
            e.OnTarget(onTick, target, "onTick");
            b.Goto(tick);
        }
        else if (s.OnExpire is { Count: > 0 } || modifies.Count > 0 || s.Screen != null || signal != null)
        {
            var idle = b.NewLabel();     // it stays alive so that its shutdown code runs when the status ends
            b.Mark(idle);
            b.Yield();
            b.Goto(idle);
        }
        b.Halt();
        b.BeginShutdown();
        if (s.OnExpire is { Count: > 0 } onExpire) e.OnTarget(onExpire, target, "onExpire");
        foreach (var m in modifies)
        {
            b.Call("revertApplyAttributeValue", m.Site, m.Attr, m.Op, m.Storage, m.Sign, target, null, m.Value);
            b.Pop();
        }
        if (s.Screen is { } screenOff) e.ScreenWhile(screenOff, target, starts: false);
        if (signal is { } ends)
        {
            b.Call("kiln.Signal", null, target, b.V("statusEnded", ImpactType.Uint32, BitConverter.GetBytes(ends | StatusControls.EndBit)));
            b.Pop();
        }
        e.EmitShutdown();
        b.Halt();
        var (guid, blob) = ctx.Build(b);
        return (guid, blob, e, b.Listing.ToString());
    }

    /// <summary>A program that runs effects on a target Kiln names when it starts it (<see cref="CfgTarget"/> in its configs), with its root as the caster:
    /// what an NPC's rule does to its target, what a shield does to whoever hit through it.</summary>
    public static (Guid Guid, byte[] Blob, string Listing) TargetProgram(BlockContext ctx, string key, IReadOnlyList<EffectRef> effects, string path)
    {
        var b = new ProgramBuilder(key);
        var em = new EffectEmitter(b, ctx);
        var target = b.V("target", ImpactType.Entity, default, CfgTarget);
        b.BeginCode();
        b.Call("getRoot", null, em.Caster);
        b.Pop();
        em.OnTarget(effects, target, path);
        b.DestroySelf();
        b.Halt();
        b.BeginShutdown();
        em.EmitShutdown();
        b.Halt();
        var (guid, blob) = ctx.Build(b);
        return (guid, blob, b.Listing.ToString());
    }
}
