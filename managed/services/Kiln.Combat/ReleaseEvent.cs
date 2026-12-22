// SPDX-License-Identifier: MIT
// Combat.OnRelease (0.2.0-dev.32.37): the projectile count and spread of a shot, at the point the game's actor sequence
// spawner has rolled a SpawnEntityEvent's count. The native side is kiln.combat.release
// (native/core/abi/services/kiln_combat_release.h, native/services/combat/release.cpp): two mid links inside
// items/ActorSpawnUpdate; the handlers below decide the count, the spread and whether the extra projectiles spend ammo.
using System.Runtime.CompilerServices;
using System.Reflection;
namespace Kiln;

/// <summary>A handler of <see cref="Combat.OnRelease"/>: reads one shot's spawn event and may change its
/// <see cref="ReleaseEvent.Count"/>, <see cref="ReleaseEvent.Spread"/>, <see cref="ReleaseEvent.Consume"/>,
/// <see cref="ReleaseEvent.Direction"/>, <see cref="ReleaseEvent.SpeedScale"/> and <see cref="ReleaseEvent.Refund"/>. Since
/// 0.2.0-dev.32.37.</summary>
public delegate void ReleaseHandler(ref ReleaseEvent release);

/// <summary>One spawn event of a shot (<see cref="Combat.OnRelease"/>): who fires, with which weapon and ammunition, from
/// which sequence and event, how many projectiles the game rolled, and what a handler may change: <see cref="Count"/>,
/// <see cref="Spread"/>, <see cref="Consume"/>, where and how fast they launch (<see cref="Direction"/>,
/// <see cref="SpeedScale"/>) and whether a refused shot's costs are given back (<see cref="Refund"/>). Valid only inside
/// the handler. Since 0.2.0-dev.32.37.</summary>
/// <remarks>
/// <para>A shot is a spawn event (the game's SpawnEntityEvent) of the shooter's action sequence. A bow's arrow is one at
/// 0.4 s of the arrow's shot sequence; the Multi Shot skills add up to three more events a moment later, each with its own
/// skill and chance. A wand's bolt, a staff's spell and a thrown item are one event each (a wand's spread attack two). The
/// game checks each event (skill, chance), rolls its count (1 for every vanilla projectile) and spawns that many. The
/// handler runs after that roll, once per event that fires.</para>
/// <para>The game's own projectiles (<see cref="GameCount"/> of them) keep their aim. Each extra one
/// (<see cref="Count"/> above GameCount) turns about its own up axis by +1, -1, +2, -2, ... times <see cref="Spread"/>
/// degrees, so the volley fans out evenly around the aim, with the game's own per-event jitter on top, and is free
/// unless <see cref="Consume"/> is set. <see cref="Count"/> below GameCount fires fewer (0: none).</para>
/// <para>A <see cref="Direction"/> points every projectile of the event (the game's and the extras) along it, the extras
/// fanning out from it by <see cref="Spread"/>; <see cref="SpeedScale"/> multiplies their launch velocity. Both are
/// written into the game's own spawn, so the projectile is the game's entity with that aim and speed (gravity, lifetime and
/// collisions stay its template's).</para>
/// </remarks>
public readonly unsafe ref struct ReleaseEvent
{
    /// <summary>The most projectiles one event can fire: 255. A safety limit, not a rule: it is the range of the game's own
    /// 8-bit count fields, so the most the game's data can ever ask of the spawn loop (every projectile is a new
    /// replicated entity, and the world's entity update queue holds 4096 creates per step).</summary>
    public const int MaxCount = ReleaseNative.MaxCount;

    /// <summary>The <see cref="Spread"/> a release starts with: 5 degrees between extra projectiles.</summary>
    public const float DefaultSpread = ReleaseNative.DefaultSpread;

    private readonly ReleaseNative.Event* _e;

    internal ReleaseEvent(ReleaseNative.Event* e) => _e = e;

    /// <summary>The actor whose sequence fires: the player (or a creature, whose ranged attacks are spawn events too).</summary>
    public EntityId Shooter => new(_e->Shooter);

    /// <summary>The weapon the shot is made with: the held bow, wand or staff, or the thrown item (the game's used item).
    /// <see cref="ItemId.None"/> when the sequence has none.</summary>
    public ItemId Weapon => new(_e->Weapon);

    /// <summary>The ammunition: the arrow, or the staff's spell. <see cref="ItemId.None"/> for a wand, a thrown item, or a
    /// sequence without ammunition.</summary>
    public ItemId Ammo => new(_e->Ammo);

    /// <summary>The item whose projectile the shot fires when <see cref="IsOwnProjectile"/>: <see cref="Ammo"/> when
    /// there is one, else <see cref="Weapon"/> (the wand itself, the thrown item).</summary>
    public ItemId ShotItem => _e->Ammo != 0 ? new ItemId(_e->Ammo) : new ItemId(_e->Weapon);

    /// <summary>The playing action sequence: FNV-1a-32 of its ActorSequenceResource GUID (the id
    /// <c>Abilities.PlaySequence</c>'s sequences have in the game). Compare with <see cref="IsSequence"/>.</summary>
    public uint SequenceId => _e->Sequence;

    /// <summary>This event among the playing sequence part's spawn events, in their order (0-based): the <c>k</c> of the
    /// registry's <c>events[SpawnEntityEvent#k]</c>; -1 when Kiln could not find it. In the bow shot
    /// (<c>Attack_Player_Ranged_Bow_Shoot</c>) each kind of arrow has events of its own: the shot's arrow is 0 for
    /// regular arrows, 1 for special and 2 for eternal ones, the Multi Shot events 3 to 11.</summary>
    public int EventIndex => _e->EventIndex;

    /// <summary>The skill node the event needs (the game's node id: FNV-1a-32 of the node's GUID), 0 for none. In the bow
    /// shot: Multi Shot 0xbd804792, Multi Shot Spread 0xb66eb956, Multi Shot Trigger 0xb5331fa3.</summary>
    public uint RequiredSkill => _e->RequiredSkill;

    /// <summary>The event needs a skill: an extra a skill adds (the Multi Shot events), not the shot's own projectile.</summary>
    public bool IsSkillGated => _e->RequiredSkill != 0;

    /// <summary>The event's chance (1: it always fires; the Multi Shot events' 0.2 and 0.25). It already passed when the
    /// handler sees it.</summary>
    public float Chance => _e->Chance;

    /// <summary>The event spawns the used item's own projectile (its template is empty): an arrow, a spell, a wand's bolt,
    /// a thrown item. False for an event that spawns a fixed template (a skill's effect).</summary>
    public bool IsOwnProjectile => (_e->Flags & ReleaseNative.FlagOwnProjectile) != 0;

    /// <summary>The event is a projectile (the game wears the weapon once after it fires).</summary>
    public bool IsProjectile => (_e->Flags & ReleaseNative.FlagProjectile) != 0;

    /// <summary>The game's own projectiles of this event spend the used item (one arrow each): regular and special arrows.
    /// False for eternal arrows and Multi Shot Spread's free arrow.</summary>
    public bool EventConsumes => (_e->Flags & ReleaseNative.FlagEventConsumes) != 0;

    /// <summary>The count the game rolled for this event (1 for every vanilla projectile).</summary>
    public int GameCount => _e->GameCount;

    /// <summary>How many projectiles the event fires. Starts at <see cref="GameCount"/>; a handler before this one may
    /// have changed it. Set it to fire more (the extras fan out by <see cref="Spread"/>) or fewer (0: none). Kept in
    /// 0..<see cref="MaxCount"/> (the safety limit: what the game's spawn event can hold).</summary>
    public int Count
    {
        get => _e->Count;
        set => _e->Count = Math.Clamp(value, 0, MaxCount);
    }

    /// <summary>Degrees of yaw between the extra projectiles: the first extra turns by +Spread, the second by -Spread, the
    /// third by +2 x Spread, and so on, about the shot's own up axis. Starts at <see cref="DefaultSpread"/>; 0 sends every
    /// extra along the aim (the game's per-event jitter still applies). A value that is not a finite number counts as 0,
    /// and each extra's turn is taken modulo 360 degrees (370 turns like 10).</summary>
    public float Spread
    {
        get => _e->Spread;
        set => _e->Spread = float.IsFinite(value) ? value : 0f;
    }

    /// <summary>Whether the extra projectiles spend the used item as the game's own do. Starts false: extra arrows are free.
    /// True spends one per extra projectile, through the game's own removal, only where the event itself consumes
    /// (<see cref="EventConsumes"/>); when none is left the game refuses that projectile, so no extra fires past the last
    /// arrow.</summary>
    public bool Consume
    {
        get => _e->Consume != 0;
        set => _e->Consume = value ? (byte)1 : (byte)0;
    }

    /// <summary>The world direction every projectile of the event launches along (the game's and the extras, which fan out
    /// from it by <see cref="Spread"/>), any length; null (the start) is the game's aim. The projectile's forward points
    /// along it with no roll (its up as near the world's up as the direction allows), and its launch velocity turns with
    /// it. Setting a vector that is not finite, or shorter than 1e-6, sets null. An entity launched with no velocity (a
    /// zone, an explosion, a summon) only turns; a beam aims its own ray every step, so turning its spawn changes
    /// nothing.</summary>
    public System.Numerics.Vector3? Direction
    {
        get => _e->DirectionX == 0 && _e->DirectionY == 0 && _e->DirectionZ == 0
            ? null
            : new System.Numerics.Vector3(_e->DirectionX, _e->DirectionY, _e->DirectionZ);
        set
        {
            var v = value ?? default;
            if (!float.IsFinite(v.X) || !float.IsFinite(v.Y) || !float.IsFinite(v.Z) || v.LengthSquared() < 1e-12f) v = default;
            (_e->DirectionX, _e->DirectionY, _e->DirectionZ) = (v.X, v.Y, v.Z);
        }
    }

    /// <summary>The factor of every projectile's launch velocity: 1 (the start) is the game's speed, 2 flies twice as fast,
    /// 0 drops it where it spawns (gravity then pulls it), below 0 launches it backwards. A value that is not a finite number
    /// counts as 1. Gravity and lifetime stay the projectile's own, so a faster bolt also flies further before its lifetime
    /// ends.</summary>
    public float SpeedScale
    {
        get => _e->SpeedScale;
        set => _e->SpeedScale = float.IsFinite(value) ? value : 1f;
    }

    /// <summary>When the shot ends up firing nothing (<see cref="Count"/> 0 from a <see cref="GameCount"/> above 0):
    /// true skips the shooter's costs the sequence pays in this same step (mana, stamina, fuel and a consumed charge: its
    /// cost events at the moment of the release), as if the shot had never come. Starts false here: the game's rule, a
    /// shot stopped after its cost stays paid. Costs at another moment of the sequence (a channel's later ticks) are paid
    /// either way. Capability <c>combat.cast_refund</c>: off, a refused shot is paid.</summary>
    public bool Refund
    {
        get => _e->Refund != 0;
        set => _e->Refund = value ? (byte)1 : (byte)0;
    }

    /// <summary>True when the playing sequence is the one with this ActorSequenceResource GUID.</summary>
    public bool IsSequence(Guid sequence) => SequenceIdOf(sequence) == _e->Sequence;

    /// <summary>The game's id of an action sequence: FNV-1a-32 of its GUID's 16 bytes (the GUID's own byte order).</summary>
    public static uint SequenceIdOf(Guid sequence)
    {
        Span<byte> b = stackalloc byte[16];
        sequence.TryWriteBytes(b);
        uint h = 0x811c9dc5;
        foreach (var x in b) h = (h ^ x) * 0x01000193;
        return h;
    }

    /// <summary>The release in one line: shooter, items, sequence and event, the game's count and what the handlers set.</summary>
    public override string ToString() =>
        $"{Shooter} weapon {Weapon} ammo {Ammo} seq 0x{SequenceId:x8}#{EventIndex}{(IsOwnProjectile ? "" : " template")}{(IsSkillGated ? $" skill 0x{RequiredSkill:x8}" : "")}: game {GameCount}, count {Count}, spread {Spread:0.##}{(Consume ? " consume" : "")}{(Direction is { } d ? $" direction {d}" : "")}{(SpeedScale != 1f ? $" speed x{SpeedScale:0.##}" : "")}{(Refund ? " refund" : "")}";
}

public static unsafe partial class Combat
{
    /// <summary>Runs <paramref name="handler"/> once for every spawn event of a shot that fires (a bow's arrow, a wand's
    /// bolt, a staff's spell, a thrown item, a creature's projectile), with the count the game rolled: the handler may set
    /// how many projectiles it fires (<see cref="ReleaseEvent.Count"/>), the yaw between the extra ones
    /// (<see cref="ReleaseEvent.Spread"/>), whether they spend ammo (<see cref="ReleaseEvent.Consume"/>), where and how fast
    /// they launch (<see cref="ReleaseEvent.Direction"/>, <see cref="ReleaseEvent.SpeedScale"/>) and whether a refused shot's
    /// costs are given back (<see cref="ReleaseEvent.Refund"/>). Dispose the handle to stop, or it ends when the mod unloads.
    /// Since 0.2.0-dev.32.37.</summary>
    /// <remarks>
    /// <para>Kiln provides the event and fires what the handler decided; the rule is the mod's. With no handler, or
    /// handlers that change nothing, every shot is the game's own. "This bow fires 2 more arrows" is
    /// <c>if (e.Weapon == myBow &amp;&amp; e.IsOwnProjectile &amp;&amp; !e.IsSkillGated) e.Count += 2;</c> (the shot's own
    /// arrow, whatever its kind; the Multi Shot events keep theirs); a mod attribute "extra arrows" reads the shooter's
    /// value the same way.</para>
    /// <para>Several handlers chain by <paramref name="priority"/> (highest first, then in the order they were added).
    /// Each sees the <see cref="ReleaseEvent.Count"/>, <see cref="ReleaseEvent.Spread"/> and
    /// <see cref="ReleaseEvent.Consume"/> the previous one left; <see cref="ReleaseEvent.GameCount"/> stays the game's. A
    /// handler that throws is skipped for that event (logged three times); the next one runs.</para>
    /// <para>Every spawn event of the shot is its own call: with the Multi Shot skills a bow shot can call the handler up
    /// to four times (the arrow, then each Multi Shot event that rolled), each with its own
    /// <see cref="ReleaseEvent.EventIndex"/> and <see cref="ReleaseEvent.RequiredSkill"/>. Events whose skill or chance check failed are not seen. Not seen either: melee and area hits
    /// (SpawnImpact events), what a projectile's own program spawns (an explosion, a gem's shards).</para>
    /// <para>Threads: the handler runs synchronously on the worker thread that runs the server world's action sequences,
    /// inside the simulation step. Keep it short; it must not block or call tick-thread API (queue that work with
    /// <c>Context.Scheduler.Post</c>). Reading <c>Attributes</c> and the handler's own data is fine. A call over 0.2 ms is
    /// logged.</para>
    /// <para>Server worlds only: a dedicated server, or the host of a local game. The extra projectiles are entities the
    /// server spawns, so every client sees them, vanilla clients included. A client's own prediction is the game's: a
    /// joined client keeps the handler but never calls it, and a host's client world keeps the game's count.
    /// Capability <c>combat.release</c>: off when the game build's spawn sites do not match (sigdb), with the reason.</para>
    /// </remarks>
    /// <param name="handler">The handler.</param>
    /// <param name="priority">Higher runs first.</param>
    /// <returns>Dispose to remove the handler. Since 1.0, a call from a mod that has unloaded adds nothing, and the handle
    /// does nothing.</returns>
    /// <exception cref="KilnUnavailableException"><c>combat.release</c> is off here.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    /// <example><code>
    /// // this bow fires two more arrows with every shot (the shot's own arrow, not the Multi Shot ones), 8 degrees apart
    /// var myBow = new ItemId(0x6a4f1c2bu);  // the bow's item id
    /// Combat.OnRelease((ref ReleaseEvent e) =>
    /// {
    ///     if (e.Weapon != myBow || !e.IsOwnProjectile || e.IsSkillGated) return;
    ///     e.Count += 2;
    ///     e.Spread = 8f;
    /// });
    /// </code></example>
    [TickThreadOnly]
    [ServerOnly]
    [RequiresCapability("combat.release")]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IDisposable OnRelease(ReleaseHandler handler, int priority = 0)
    {
        var calling = Assembly.GetCallingAssembly();
        ArgumentNullException.ThrowIfNull(handler);
        if (!ModContext.TryCallerOrRetired("Combat.OnRelease", calling, out var mod, handler)) return InertHandle.Instance;
        Used();
        Services.RequireTickThread("Combat.OnRelease");
        return ReleaseDispatch.Add(handler, priority, mod);
    }

    /// <summary>Kiln's own handler after every <see cref="OnRelease"/> handler, whatever their priority (SpellEvents: a
    /// spell handler has the last word on a spell's release). Tick thread; no mod owns it.</summary>
    internal static IDisposable OnReleaseLast(ReleaseHandler handler)
    {
        Used();
        ArgumentNullException.ThrowIfNull(handler);
        Services.RequireTickThread("Combat.OnRelease");
        return ReleaseDispatch.Add(handler, int.MinValue, null, last: true);
    }
}
