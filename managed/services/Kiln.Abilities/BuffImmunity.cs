// SPDX-License-Identifier: MIT
// Buff immunities (since 0.2.0-dev.32.37): "this entity never gets that buff". Two halves:
//  - the application: while any immunity holds, a Before attachment on the game's applyBuff native (kiln.abilities'
//    native_attach, every program and site; the path the shelter's buffs use) answers "not applied" for an immune target,
//    so an enemy's poison, the Poisoned debuff's follow-up Hemotoxication, a spell's debuff or Kiln's own ApplyBuff never
//    lands: no icon, no tick, no effect. The handler runs on the thread that runs the game's programs: it reads the two
//    arguments, hashes the 16 buff bytes and looks in a table that is replaced, never changed, on every grant and end;
//  - the rest: a buff that comes by another path (applyBuffCore's six other callers, docs/re/abilities.md section 13: a
//    food's or a potion's ApplyBuffEvent, a BuffType's onTimeout.followUp, ground materials, wet/soaked, temperature,
//    hunger and thirst) or that the entity had before the immunity is taken off by the game's own removeBuff as the
//    buff watch sees it (BuffWatch.Enforce), so the HUD, the effect and the timers stay the game's. Refusing those
//    earlier would need a native hook of applyBuffCore itself (or of actor_apply_buff's call): no such hook exists yet
//    (review 12-11, docs/kiln/services/abilities.md "The rest").
using System.Runtime.CompilerServices;
using System.Reflection;
using System.Collections.Frozen;

namespace Kiln;

/// <summary>Why an immunity ended (<see cref="BuffImmunity.EndedBy"/>). Since 0.2.0-dev.32.37.</summary>
public enum BuffImmunityEnd
{
    /// <summary><see cref="BuffImmunity.Dispose"/>.</summary>
    Disposed = 0,
    /// <summary>The mod that granted it unloaded.</summary>
    OwnerUnloaded = 1,
    /// <summary>Its target left the world (a player who disconnected, a creature that despawned).</summary>
    TargetGone = 2,
    /// <summary>The server world ended, or a new one started (immunities of one entity only; one for every entity
    /// stays).</summary>
    WorldEnded = 3,
}

/// <summary>An immunity to one buff or debuff (<see cref="Abilities.GrantImmunity"/>,
/// <see cref="Abilities.GrantImmunityForAll"/>): while it holds, the game's applyBuff does not apply the buff to the
/// target, and Kiln takes it off through the game's removeBuff when it arrives by another path or was there before.
/// Dispose to end it. Since 0.2.0-dev.32.37.</summary>
[ServerOnly]
public sealed class BuffImmunity : IDisposable
{
    private readonly BuffImmunities _set;

    internal BuffImmunity(BuffImmunities set, EntityId target, BuffId buff, ModContext? owner)
    {
        _set = set;
        Target = target;
        Buff = buff;
        OwnerContext = owner;
    }

    internal ModContext? OwnerContext { get; }

    /// <summary>Its handler of the owner's unload, taken off again when it ends sooner.</summary>
    internal Action? OnRetire { get; set; }

    /// <summary>The immune entity; <see cref="EntityId.None"/> for an immunity of every entity
    /// (<see cref="ForEveryEntity"/>).</summary>
    public EntityId Target { get; }

    /// <summary>True for <see cref="Abilities.GrantImmunityForAll"/>: no entity gets the buff.</summary>
    public bool ForEveryEntity => Target.IsNone;

    /// <summary>The buff the target is immune to.</summary>
    public BuffId Buff { get; }

    /// <summary>The id of the mod that granted it; null when Kiln did, outside any mod.</summary>
    public string? Owner => OwnerContext?.Info.Id;

    /// <summary>True while it holds.</summary>
    public bool Active { get; internal set; } = true;

    /// <summary>Why it ended; null while <see cref="Active"/>.</summary>
    public BuffImmunityEnd? EndedBy { get; internal set; }

    /// <summary>True while the game's applyBuff is refused for it (the attachment on the game's applyBuff native is on:
    /// capability <c>abilities.natives.attach</c>); false where that attachment is not available, and then the buff can
    /// land and is taken off a step or two later (the HUD may show it briefly, one tick of a damage-over-time may land).</summary>
    public bool BlocksApplication => Active && _set.Attached;

    /// <summary>Ends the immunity (any thread; the entity can get the buff again from the next application).</summary>
    public void Dispose() => _set.End(this, BuffImmunityEnd.Disposed);

    /// <summary>"immune to Hemotoxin (0x5ac4f364) on 12 (my-mod)".</summary>
    public override string ToString() =>
        $"immune to {Buff.DisplayName} ({Buff}) on {(ForEveryEntity ? "every entity" : Target.ToString())} ({Owner ?? "kiln"}){(Active ? "" : $", ended: {EndedBy}")}";
}

/// <summary>The immunities in force, as one table the applyBuff handler reads without a lock.</summary>
internal sealed class ImmunityTable
{
    internal static readonly ImmunityTable Empty = new(FrozenSet<ulong>.Empty, FrozenSet<uint>.Empty, new HashSet<uint>());

    internal ImmunityTable(FrozenSet<ulong> pairs, FrozenSet<uint> all, HashSet<uint> targets)
    {
        Pairs = pairs;
        All = all;
        Targets = targets;
    }

    /// <summary>(entity, buff) keys: <see cref="BuffWatch.Key"/>.</summary>
    internal FrozenSet<ulong> Pairs { get; }
    /// <summary>Buffs no entity gets.</summary>
    internal FrozenSet<uint> All { get; }
    /// <summary>The entities with an immunity of their own (the watch reads their slots). Never changed once made.</summary>
    internal HashSet<uint> Targets { get; }
    internal bool IsEmpty => Pairs.Count == 0 && All.Count == 0;

    internal bool IsImmune(uint target, uint buff) => All.Contains(buff) || (target != 0 && Pairs.Contains(BuffWatch.Key(target, buff)));
}

/// <summary>What immunities need of kiln.abilities' natives. <see cref="GameImmunityNatives"/> is the real one.</summary>
internal interface IImmunityNatives
{
    /// <summary>Attaches <paramref name="handler"/> Before the game's applyBuff native (every program and site); null
    /// with <paramref name="why"/> when it cannot.</summary>
    IDisposable? Attach(NativeWrapHandler handler, out string? why);
    void Log(string text);
}

/// <summary>The immunities: grants, ends, the table and the applyBuff attachment.</summary>
internal sealed class BuffImmunities
{
    /// <summary>The game's applyBuff native (FNV-1a of "ApplyBuff").</summary>
    internal const uint ApplyBuffHash = 0x91f30b26;
    /// <summary>Before the shelter's attachment (1000): either refuses; the first that does decides.</summary>
    internal const int Priority = 1100;

    private readonly IImmunityNatives _natives;
    private readonly object _lock = new();
    private readonly List<BuffImmunity> _list = new();
    private ImmunityTable _table = ImmunityTable.Empty;
    private ulong _version;
    private IDisposable? _attachment;
    private string? _why;
    private long _blocked, _takenOff;
    private ulong _tried = ulong.MaxValue;  // the table version the attachment was last tried for
    private readonly NativeWrapHandler _handler;

    internal BuffImmunities(IImmunityNatives natives)
    {
        _natives = natives;
        _handler = Before;
    }

    internal ImmunityTable Table => Volatile.Read(ref _table);
    internal ulong Version => Volatile.Read(ref _version);
    internal bool AnyForAll => Table.All.Count > 0;
    internal int TargetCount => Table.Targets.Count;
    internal bool Targets(uint entity) => Table.Targets.Contains(entity);
    internal HashSet<uint> TargetEntities() => Table.Targets;
    internal bool IsImmune(uint target, uint buff) => Table.IsImmune(target, buff);
    internal bool Attached => Volatile.Read(ref _attachment) is not null;
    /// <summary>Why the applyBuff attachment is off while immunities hold; null when it is on or none hold.</summary>
    internal string? WhyNotAttached => _why;
    /// <summary>Applications refused by the attachment, and buffs taken off afterwards (diagnostics, tests).</summary>
    internal long Blocked => Interlocked.Read(ref _blocked);
    internal long TakenOff => Interlocked.Read(ref _takenOff);
    internal void CountTakenOff() => Interlocked.Increment(ref _takenOff);

    internal IReadOnlyList<BuffImmunity> Active
    {
        get { lock (_lock) return _list.ToArray(); }
    }

    /// <summary>What a mod that has unloaded gets: an immunity that has ended and was never in the table.</summary>
    internal BuffImmunity Refused(EntityId target, BuffId buff, ModContext? owner) =>
        new(this, target, buff, owner) { Active = false, EndedBy = BuffImmunityEnd.OwnerUnloaded };

    /// <summary>A new immunity (tick thread): in the table at once, the attachment on if it was off. None for a mod that has
    /// unloaded (<see cref="Refused"/>).</summary>
    internal BuffImmunity Grant(EntityId target, BuffId buff, ModContext? owner)
    {
        var i = new BuffImmunity(this, target, buff, owner);
        if (owner is not null)
        {
            i.OnRetire = () => End(i, BuffImmunityEnd.OwnerUnloaded);
            // refused for a gone mod: the cleanup would never run, and the immunity would hold for good
            if (!owner.TryOnRetiring(i.OnRetire)) return Refused(target, buff, owner);
        }
        lock (_lock)
        {
            if (!i.Active) return i;  // it unloaded in between
            _list.Add(i);
            Rebuild();
        }
        Sync();
        return i;
    }

    /// <summary>Ends one immunity (any thread). The attachment goes at the next <see cref="Sync"/> when none is left.</summary>
    internal void End(BuffImmunity i, BuffImmunityEnd why)
    {
        lock (_lock)
        {
            if (!i.Active) return;
            i.Active = false;
            i.EndedBy = why;
            _list.Remove(i);
            Rebuild();
        }
        // a mod that grants and ends many (one per join) keeps no handlers of ended ones until its unload
        if (i.OwnerContext is { } owner && i.OnRetire is { } retire) owner.Retiring -= retire;
    }

    /// <summary>Ends the immunities of one entity (it left the world).</summary>
    internal void EndTarget(EntityId target, BuffImmunityEnd why)
    {
        if (target.IsNone || !Targets(target.Value)) return;
        foreach (var i in Active)
            if (i.Target == target) End(i, why);
    }

    /// <summary>Ends every immunity of one entity (the world ended); those of every entity stay.</summary>
    internal void EndTargeted(BuffImmunityEnd why)
    {
        foreach (var i in Active)
            if (!i.ForEveryEntity) End(i, why);
    }

    // under _lock
    private void Rebuild()
    {
        var pairs = new HashSet<ulong>();
        var all = new HashSet<uint>();
        var targets = new HashSet<uint>();
        foreach (var i in _list)
        {
            if (i.ForEveryEntity) all.Add(i.Buff.Value);
            else
            {
                pairs.Add(BuffWatch.Key(i.Target.Value, i.Buff.Value));
                targets.Add(i.Target.Value);
            }
        }
        Volatile.Write(ref _table, pairs.Count == 0 && all.Count == 0
            ? ImmunityTable.Empty
            : new ImmunityTable(pairs.ToFrozenSet(), all.ToFrozenSet(), targets));
        Interlocked.Increment(ref _version);
    }

    /// <summary>Tick thread: the applyBuff attachment on while any immunity holds, off when none does. A refused
    /// attachment is tried again only when the immunities change.</summary>
    internal void Sync()
    {
        var empty = Table.IsEmpty;
        if (!empty && _attachment is null)
        {
            var version = Version;
            if (version == _tried) return;
            _tried = version;
            var a = _natives.Attach(_handler, out var why);
            if (a is null)
            {
                if (_why != why) _natives.Log($"buff immunities: the game's applyBuff is not refused for immune entities ({why}); their buffs are taken off as they arrive");
                _why = why;
                return;
            }
            Volatile.Write(ref _attachment, a);
            _why = null;
            _natives.Log("buff immunities: attached Before the game's applyBuff (immune entities get no such buff)");
        }
        else if (empty && _attachment is { } a)
        {
            Volatile.Write(ref _attachment, null);
            _why = null;
            a.Dispose();
        }
    }

    /// <summary>The applyBuff handler (the game's program thread): "not applied" for an immune target.</summary>
    private void Before(ref NativeCall c)
    {
        if (c.Decided || c.ArgCount < 2) return;
        var t = Volatile.Read(ref _table);
        if (t.IsEmpty) return;
        if (Refuses(t, c.BytesCore(0), c.GetU32(1)))
        {
            c.Cancel();
            Interlocked.Increment(ref _blocked);
        }
    }

    /// <summary>Whether an applyBuff of the 16 buff bytes <paramref name="buff"/> on <paramref name="target"/> is refused
    /// (applyBuff's args[0], the BuffTypeReference the game hashes, and args[1], the target).</summary>
    internal static bool Refuses(ImmunityTable t, ReadOnlySpan<byte> buff, uint target) =>
        buff.Length == 16 && !t.IsEmpty && t.IsImmune(target, AbilitiesNative.Fnv(buff));
}

/// <summary>The real natives of <see cref="BuffImmunities"/>: kiln.abilities' native_attach, as Kiln's own (no mod).</summary>
internal sealed class GameImmunityNatives : IImmunityNatives
{
    public IDisposable? Attach(NativeWrapHandler handler, out string? why)
    {
        try
        {
            var r = AbilitiesDispatch.Attach(BuffImmunities.ApplyBuffHash, 0, 0, NativeStage.Before, BuffImmunities.Priority, handler, null);
            why = r.Ok ? null : r.Reason ?? "refused";
            return r.Ok ? r.Handle : null;
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            why = e.Message;
            return null;
        }
    }

    public void Log(string text) => ModLog.Info("abilities: " + text);
}

public static partial class Abilities
{
    /// <summary>Makes <paramref name="target"/> immune to <paramref name="buff"/>: the game's applyBuff does not apply it
    /// (an enemy's attack, a debuff's follow-up, a spell, Kiln's own <see cref="ApplyBuff"/>: no icon, no effect, no
    /// tick), and when it comes by another path (a food's or a potion's buff, a buff type's timed follow-up, ground,
    /// weather, hunger: the game applies those without that native) or the target already has it, Kiln takes it off
    /// through the game's own removeBuff as soon as it sees it (a step later; <see cref="BuffGainedEvent"/> and
    /// <see cref="BuffEndedEvent"/> see it come and go). <paramref name="buff"/> takes a <c>GameBuffs.Ids.X</c> id, a <see cref="BuffId"/> or a buff's GUID. The
    /// immunity holds until it is disposed, its mod unloads, the target leaves the world (a player: as the player leaves),
    /// or the world stops (<see cref="BuffImmunity.EndedBy"/>). Several immunities to the same buff are fine; the buff stays off while any
    /// holds. Tick thread, server. Since 0.2.0-dev.32.37. Since 1.0, a call from a mod that has unloaded grants nothing: the
    /// immunity it answers is not <see cref="BuffImmunity.Active"/>.</summary>
    /// <example><code>
    /// // a one-liner: this player never gets Hemotoxin (the poison's long debuff that stops health regeneration)
    /// Abilities.GrantImmunity(player.Entity, GameBuffs.Ids.Hemotoxin_5ac4f364);
    /// </code></example>
    /// <exception cref="ArgumentException"><paramref name="target"/> is none or not in the world, or
    /// <paramref name="buff"/> is <see cref="BuffId.None"/>.</exception>
    /// <exception cref="KilnUnavailableException"><c>abilities.buffs</c> or <c>abilities.buff_list</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(AbilitiesCaps.Buffs)]
    [RequiresCapability(AbilitiesCaps.BuffList)]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static BuffImmunity GrantImmunity(EntityId target, BuffId buff)
    {
        const string api = "Abilities.GrantImmunity";
        if (!ModContext.TryCallerOrRetired(api, Assembly.GetCallingAssembly(), out var mod)) return Immunities.Refused(target, buff, mod);
        Game.AssertTickThread();
        if (target.IsNone) throw new ArgumentException("no target (GrantImmunityForAll makes every entity immune)", nameof(target));
        if (buff.IsNone) throw new ArgumentException("buff id 0 names no buff", nameof(buff));
        AbilitiesCaps.Require(AbilitiesCaps.Buffs);
        AbilitiesCaps.Require(AbilitiesCaps.BuffList);
        if (World.Position(target) is null) throw new ArgumentException($"entity {target} is not in the world (no position)", nameof(target));
        if (ModContext.LateCall(api, mod)) return Immunities.Refused(target, buff, mod);
        BuffWatcher.Hook();
        BuffWatcher.HookStop();
        WarmRemoval(buff);
        return Immunities.Grant(target, buff, mod);
    }

    /// <summary>Makes every entity immune to <paramref name="buff"/>, as <see cref="GrantImmunity"/> does for one: the
    /// game's applyBuff applies it to no one, and a player who gets it by another path (a food, a potion) or has it (a
    /// saved buff at the join) has it taken off. Creatures and NPCs are refused it at application; one that gets it by a
    /// path past applyBuff, or had it, keeps it unless a mod watches it (<see cref="WatchBuffs"/>): no applyBuff call
    /// shows those paths, so Kiln cannot find such a creature by itself. Holds until disposed or its mod unloads;
    /// it outlives a world change. Tick thread, server. Since 0.2.0-dev.32.37. Since 1.0, a call from a mod that has
    /// unloaded grants nothing: the immunity it answers is not <see cref="BuffImmunity.Active"/>.</summary>
    /// <example><code>
    /// // nobody gets Shroud Fatigue (both of the game's buffs of that name) while this mod runs
    /// Abilities.GrantImmunityForAll(GameBuffs.Ids.Shroud_Fatigue_51098401);
    /// Abilities.GrantImmunityForAll(GameBuffs.Ids.Shroud_Fatigue_513d7d7d);
    /// </code></example>
    /// <exception cref="ArgumentException"><paramref name="buff"/> is <see cref="BuffId.None"/>.</exception>
    /// <exception cref="KilnUnavailableException"><c>abilities.buffs</c> or <c>abilities.buff_list</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(AbilitiesCaps.Buffs)]
    [RequiresCapability(AbilitiesCaps.BuffList)]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static BuffImmunity GrantImmunityForAll(BuffId buff)
    {
        const string api = "Abilities.GrantImmunityForAll";
        if (!ModContext.TryCallerOrRetired(api, Assembly.GetCallingAssembly(), out var mod)) return Immunities.Refused(EntityId.None, buff, mod);
        Game.AssertTickThread();
        if (buff.IsNone) throw new ArgumentException("buff id 0 names no buff", nameof(buff));
        AbilitiesCaps.Require(AbilitiesCaps.Buffs);
        AbilitiesCaps.Require(AbilitiesCaps.BuffList);
        if (ModContext.LateCall(api, mod)) return Immunities.Refused(EntityId.None, buff, mod);
        BuffWatcher.Hook();
        BuffWatcher.HookStop();
        WarmRemoval(buff);
        return Immunities.Grant(EntityId.None, buff, mod);
    }

    // The 16 bytes Kiln's removeBuff passes for the id (BuffRefOf: a search of some milliseconds, once per id), made on
    // the thread pool now, so the first take-off does not make them on the tick thread.
    private static void WarmRemoval(BuffId buff) => _ = Task.Run(() =>
    {
        try { _ = BuffRefOf(buff.Value); }
        catch (InvalidOperationException) { }
    });

    /// <summary>Whether an immunity (any mod's, of the entity or of every entity) keeps <paramref name="buff"/> off
    /// <paramref name="target"/> now. Any thread. Since 0.2.0-dev.32.37.</summary>
    [ServerOnly]
    public static bool IsImmune(EntityId target, BuffId buff) => !buff.IsNone && Immunities.IsImmune(target.Value, buff.Value);

    /// <summary>The immunities in force (every mod's). Any thread. Since 0.2.0-dev.32.37.</summary>
    [ServerOnly]
    public static IReadOnlyList<BuffImmunity> ImmunitiesInForce() => Immunities.Active;
}
