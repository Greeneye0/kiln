// SPDX-License-Identifier: MIT
// "The next N hits dealt by whoever has buff X" (since 0.2.0-dev.32.37): the generic trigger under a status block's onHitDealt.
// kiln.combat's EntityDamagedEvent (the hit's attacker, target, amount and attack kinds), the attacker's buff slots
// (kiln.players), and the game's own removeBuff for the consume. Server, tick thread.
namespace Kiln;

/// <summary>What <see cref="Abilities.OnHitDealtWhile"/> counts and does. Since 0.2.0-dev.32.37.</summary>
public sealed record HitDealtOptions
{
    /// <summary>How many hits each application of the buff gives: the next N hits its holder deals, then none until it is
    /// applied again (a new application, or a refresh that gives it more time, starts over). Null: every hit while it lasts
    /// (with <see cref="Consume"/>, the first one). At least 1.</summary>
    public int? Hits { get; init; }

    /// <summary>Only hits of these kinds count (<c>AttackCategories.Melee</c>, <c>Melee | Ranged</c>); none: every kind.</summary>
    public AttackCategories Attacks { get; init; }

    /// <summary>True: the buff is taken off its holder (the game's own removeBuff) when its last hit is used: after
    /// <see cref="Hits"/> hits, or after the first when <see cref="Hits"/> is null. The game's buffs have no stacks
    /// (applying one again refreshes or replaces it), so the buff goes whole.</summary>
    public bool Consume { get; init; }

    /// <summary>True: Kiln's own hits count too: <c>Combat.Damage</c> hits with the holder as attacker, and the hits of the
    /// building blocks' triggered effects, statuses and abilities (which carry <see cref="AttackCategories.Other"/>; so do the
    /// game's few hits of that kind, which count only with this). False (the default): only the game's hits count, and a Kiln
    /// spell's or Kiln weapon's own delivery hits, which are not marked (since 0.2.0-dev.32.37), so a handler's or an effect's
    /// own damage never triggers it again. With it on, a handler that deals damage as the holder counts its own hit: bound it
    /// with <see cref="Hits"/> or <see cref="Consume"/>, or it runs again on each of them.</summary>
    public bool CountKilnHits { get; init; }
}

/// <summary>A hit dealt by the holder of a buff, for <see cref="Abilities.OnHitDealtWhile"/>. Since 0.2.0-dev.32.37.</summary>
public sealed class BuffHitDealt
{
    internal BuffHitDealt(EntityId holder, BuffId buff, EntityDamagedEvent hit, int count, bool last)
    {
        Holder = holder;
        Buff = buff;
        Hit = hit;
        Count = count;
        Last = last;
    }

    /// <summary>Who has the buff and dealt the hit (the hit's root attacker: the player, the creature).</summary>
    public EntityId Holder { get; }
    /// <summary>The buff.</summary>
    public BuffId Buff { get; }
    /// <summary>What was hit: the creature (for a hit on its weak spot, the creature: <see cref="EntityDamagedEvent.RootTarget"/>).</summary>
    public EntityId Target => Hit.RootTarget;
    /// <summary>The hit itself: its amount, its kinds (<see cref="EntityDamagedEvent.Attacks"/>), where it landed.</summary>
    public EntityDamagedEvent Hit { get; }
    /// <summary>Which hit of this application of the buff it is: 1 for the first.</summary>
    public int Count { get; }
    /// <summary>The application's last hit: <see cref="HitDealtOptions.Hits"/> are used (with
    /// <see cref="HitDealtOptions.Consume"/> the buff is taken off after the handler).</summary>
    public bool Last { get; }
}

public static partial class Abilities
{
    /// <summary>Runs <paramref name="handler"/> for the hits dealt by whoever has <paramref name="buff"/>: a player, a creature
    /// or an NPC, on its tick-thread <see cref="EntityDamagedEvent"/> (the target already lost the health). With
    /// <see cref="HitDealtOptions.Hits"/> only the next N hits of each application count; <see cref="HitDealtOptions.Attacks"/>
    /// filters by kind (melee, ranged, magic); <see cref="HitDealtOptions.Consume"/> takes the buff off with the last one. What
    /// counts: a game hit (not a <c>Combat.Damage</c> call, not a hit of Kiln's building blocks' triggered effects, which carry
    /// <see cref="AttackCategories.Other"/>, so a handler's or an effect's own damage never counts; <see cref="HitDealtOptions.CountKilnHits"/>
    /// counts those too) that took health from another entity. One hit counts once: a hit on a weak spot with health of its
    /// own reports the weak spot and the creature (two <see cref="EntityDamagedEvent"/>s), and counts as one hit on the
    /// creature; an area hit counts once per creature it hit. Each registration counts on its own. It holds until disposed
    /// or its mod unloads. Tick thread, server. Since 0.2.0-dev.32.37.</summary>
    /// <example><code>
    /// // "Empower" (a StatusBlock's handle: its Guid is the buff): the next 3 melee hits of whoever has it set the target on
    /// // fire; the status goes with the third
    /// Abilities.OnHitDealtWhile(empower.Guid, h => Abilities.ApplyBuffById(h.Target, GameBuffs.Ids.Burning_25e2886a),
    ///     new HitDealtOptions { Hits = 3, Attacks = AttackCategories.Melee, Consume = true });
    /// </code></example>
    /// <exception cref="ArgumentException"><paramref name="buff"/> is <see cref="BuffId.None"/>, or
    /// <see cref="HitDealtOptions.Hits"/> is below 1.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [ServerOnly]
    [TickThreadOnly]
    public static IDisposable OnHitDealtWhile(BuffId buff, Action<BuffHitDealt> handler, HitDealtOptions? options = null)
    {
        Game.AssertTickThread();
        ArgumentNullException.ThrowIfNull(handler);
        if (buff.IsNone) throw new ArgumentException("buff id 0 names no buff", nameof(buff));
        options ??= new HitDealtOptions();
        if (options.Hits is < 1) throw new ArgumentException($"Hits {options.Hits} is less than 1", nameof(options));
        // a late call (code of a mod that unloaded): a handle that was never listed, so the handler never runs
        if (!ModContext.TryCaller("Abilities.OnHitDealtWhile", out var mod)) return new BuffHitTriggers.Trigger(HitTriggers, buff, handler, options, null);
        return HitTriggers.Add(buff, handler, options, mod);
    }

    internal static readonly BuffHitTriggers HitTriggers = new(new GameHitTriggerNatives());
}

/// <summary>What the hit-dealt trigger reads and does in the game (a seam for tests).</summary>
internal interface IHitTriggerNatives
{
    /// <summary>The holder's buffs: id and time left.</summary>
    IReadOnlyList<(uint Id, TimeSpan? Remaining)> Buffs(EntityId holder);
    /// <summary>The buff entity of one of them (its application); 0 when unknown.</summary>
    uint EntityOf(EntityId holder, uint buff);
    void Remove(EntityId holder, uint buff);
    void Log(string text);
}

internal sealed class GameHitTriggerNatives : IHitTriggerNatives
{
    public IReadOnlyList<(uint Id, TimeSpan? Remaining)> Buffs(EntityId holder)
    {
        var list = PlayerStates.BuffsOf(holder);
        if (list.Count == 0) return [];
        var r = new (uint, TimeSpan?)[list.Count];
        for (var i = 0; i < r.Length; i++) r[i] = (list[i].Id, list[i].Remaining);
        return r;
    }

    public uint EntityOf(EntityId holder, uint buff)
    {
        try { return PlayerStates.BuffEntityOf(holder, buff).Value; }
        catch (KilnUnavailableException) { return 0; }
    }

    public void Remove(EntityId holder, uint buff) => _ = Abilities.RemoveBuff(holder, buff);
    public void Log(string text) => ModLog.Warn("abilities: " + text);
}

/// <summary>The registrations and the count of each application.</summary>
internal sealed class BuffHitTriggers(IHitTriggerNatives natives)
{
    internal sealed class Trigger(BuffHitTriggers set, BuffId buff, Action<BuffHitDealt> handler, HitDealtOptions options, ModContext? owner) : IDisposable
    {
        public readonly BuffId Buff = buff;
        public readonly Action<BuffHitDealt> Handler = handler;
        public readonly HitDealtOptions Options = options;
        public readonly ModContext? Owner = owner;
        public Action? OnRetire;
        /// <summary>Per holder: the application it counts (the buff entity), the hits used, the time left last seen.</summary>
        public readonly Dictionary<uint, (uint Entity, int Used, TimeSpan? Remaining)> Counts = new();
        public void Dispose() => set.Remove(this);
    }

    private readonly object _gate = new();
    private readonly List<Trigger> _list = new();
    private IDisposable? _sub;
    // One hit counts once (tick thread only): the hits already seen this step, by (impact, root target, attacker). A hit on a
    // weak spot with health of its own reports each level that changed (the weak spot, then the creature).
    private readonly HashSet<(uint Impact, uint Root, uint Attacker)> _seen = new();
    private ulong _seenStep = ulong.MaxValue;

    /// <summary>Tests: no subscription (they call <see cref="OnDamaged"/> themselves).</summary>
    internal bool Subscribes = true;

    internal int Count
    {
        get { lock (_gate) return _list.Count; }
    }

    internal Trigger Add(BuffId buff, Action<BuffHitDealt> handler, HitDealtOptions options, ModContext? owner)
    {
        var t = new Trigger(this, buff, handler, options, owner);
        if (owner is null) lock (_gate) _list.Add(t);
        else
        {
            t.OnRetire = () => Remove(t);
            // a mod gone meanwhile: the trigger is not listed (or taken out again), and its Dispose does nothing
            if (!owner.TryRegister(() => { lock (_gate) _list.Add(t); }, () => Remove(t), t.OnRetire)) return t;
        }
        Sync();
        return t;
    }

    internal void Remove(Trigger t)
    {
        lock (_gate)
            if (!_list.Remove(t)) return;
        if (t.Owner is { } owner && t.OnRetire is { } retire) owner.Retiring -= retire;
        Sync();
    }

    /// <summary>A hit's damage: the triggers of the buffs its attacker has.</summary>
    internal void OnDamaged(EntityDamagedEvent e)
    {
        if (e.Amount <= 0 || (e.Flags & HitFlags.Healing) != 0) return;
        // Kiln's own hits (Combat.Damage, and the effects' hits the blocks mark Other): only for CountKilnHits
        var kiln = e.Origin != CombatOrigin.Game || (e.Attacks & AttackCategories.Other) != 0;
        var holder = e.Attacker;
        if (holder.IsNone || holder == e.Target || holder == e.RootTarget) return;
        Trigger[] list;
        lock (_gate)
        {
            if (_list.Count == 0) return;
            list = _list.ToArray();
        }
        if (e.ImpactId != 0)
        {
            if (e.Step != _seenStep)
            {
                _seen.Clear();
                _seenStep = e.Step;
            }
            if (!_seen.Add((e.ImpactId, e.RootTarget.Value, holder.Value))) return;  // another level of a hit already counted
        }
        IReadOnlyList<(uint Id, TimeSpan? Remaining)>? buffs = null;
        foreach (var t in list)
        {
            if (ModContext.Skips("Abilities.OnHitDealtWhile", t.Owner)) continue;  // a gone mod runs none of its code
            if (kiln && !t.Options.CountKilnHits) continue;
            if (t.Options.Attacks != AttackCategories.None && (e.Attacks & t.Options.Attacks) == 0) continue;
            buffs ??= natives.Buffs(holder);
            var at = -1;
            for (var i = 0; i < buffs.Count; i++)
                if (buffs[i].Id == t.Buff.Value) { at = i; break; }
            if (at < 0)
            {
                t.Counts.Remove(holder.Value);
                continue;
            }
            var b = buffs[at];
            var entity = natives.EntityOf(holder, b.Id);
            var used = 0;
            if (t.Counts.TryGetValue(holder.Value, out var seen) && seen.Entity == entity && !Refreshed(seen.Remaining, b.Remaining)) used = seen.Used;
            var max = t.Options.Hits ?? (t.Options.Consume ? 1 : int.MaxValue);
            if (used >= max)
            {
                t.Counts[holder.Value] = (entity, used, b.Remaining);
                continue;
            }
            used++;
            if (t.Counts.Count > 4096) t.Counts.Clear();
            t.Counts[holder.Value] = (entity, used, b.Remaining);
            var last = used >= max;
            try { t.Handler(new BuffHitDealt(holder, t.Buff, e, used, last)); }
            catch (Exception x)
            {
                natives.Log($"a hit-dealt handler of {t.Buff.DisplayName} ({t.Buff}) threw: {x.GetBaseException().Message}");
            }
            if (last && t.Options.Consume)
            {
                try { natives.Remove(holder, t.Buff.Value); }
                catch (Exception x) when (x is ArgumentException or InvalidOperationException or KilnUnavailableException)
                {
                    natives.Log($"{t.Buff.DisplayName} ({t.Buff}) was not taken off {holder} after its last hit: {x.Message}");
                }
            }
        }
    }

    /// <summary>The buff got more time than it had at the last hit (applied again while it ran): a new application.</summary>
    internal static bool Refreshed(TimeSpan? before, TimeSpan? now) =>
        before is { } b && now is { } n && n - b > TimeSpan.FromMilliseconds(250);

    // Kiln's subscription, not the calling mod's: it would end with that mod.
    private void Sync()
    {
        if (!Subscribes) return;
        bool want;
        lock (_gate) want = _list.Count > 0;
        if (want && _sub is null)
        {
            var was = ModContext.CurrentMod;
            using var noModFlow = ModAttribution.WithoutModFlow();
            ModContext.CurrentMod = null;
            try { _sub = Events.On<EntityDamagedEvent>(OnDamaged); }
            finally { ModContext.CurrentMod = was; }
        }
        else if (!want && _sub is { } sub)
        {
            _sub = null;
            sub.Dispose();
        }
    }
}
