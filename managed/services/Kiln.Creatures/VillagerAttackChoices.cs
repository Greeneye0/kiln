// SPDX-License-Identifier: MIT
// Villager attack choices at run time (since 0.2.0-dev.33.3, ask S2; public side VillagerAttackChoice.cs). While a chooser is
// registered, kiln.creatures' attack pick is on for the villager arsenals fighting villagers use now (their style's, its
// reach variant, or a villager's own on either: VillagerArsenals; only villagers use those) under the owner
// kiln:villager-attacks: the game's selection answers "none yet"
// and posts the villager once (rules.cpp on_select, W_PICK; RulePump.AddPick hands it here). The choosers answer; Kiln sets
// the villager's attack override under that owner: all attacks for the brain's own (for NaturalMs), none while a chosen
// sequence or ability runs (watched through kiln.abilities' sequence state, at most MaxHold) or for a Handled hold, none for
// SkipMs after a choice that could not start. Dropping the override when the hold ends re-arms the pick: the brain's next
// attack asks again. Where the pick is refused (a build without the attack hooks) those villagers keep the brain's own
// attacks (logged once). Server side only: the pick, the overrides and the brain run on the server world.
// Each ask belongs to his fight order's generation (VillagerFights' OrderGeneration, new on every Fight or Order, even with
// the same order object): Kiln reads it before the first chooser and again after each chooser and after a play or cast (their
// SequenceCostEvent and AbilityCastEvent handlers are mod code). A changed one ends the ask with no answer of its own: Kiln
// drops its override, which re-arms the pick, so the brain's next attack asks again under the order he has then. A sequence
// or ability that did start is held as any other. Kiln's own choosers (VillagerMinds) hear whether their choice started.
using System.Diagnostics;

namespace Kiln;

/// <summary>What <see cref="VillagerAttackChoices"/> needs from the game (a fake in tests).</summary>
internal interface IVillagerAttackGame
{
    long NowMs { get; }
    IEnumerable<EntityId> Fighters();
    VillagerCombatSnapshot? Fight(EntityId villager);
    Guid? ArsenalOf(EntityId villager);
    bool IsVillagerArsenal(Guid arsenal);
    int Pick(Guid arsenal, bool on);
    void Allow(EntityId villager, bool all);
    void Clear(EntityId villager);
    bool PlaySequence(EntityId villager, Guid sequence);
    string? CastAbility(EntityId villager, string id);
    (uint Sequence, long TriggerTime)? Running(EntityId villager);
    /// <summary>His fight order's generation while he fights (VillagerFights' OrderGeneration); null otherwise.</summary>
    object? Generation(EntityId villager);
}

/// <summary>What became of a choice of a Kiln chooser (<see cref="VillagerAttackChoices.Add"/>'s <c>result</c>): the villager,
/// the order generation it was asked under, the choice, and whether the sequence or ability started.</summary>
internal readonly record struct VillagerAttackResult(EntityId Villager, object? Generation, VillagerAttackChoice Choice, bool Started);

internal static class VillagerAttackChoices
{
    internal const string OwnerName = "kiln:villager-attacks";
    // kiln-game-value: not a game value: how long Kiln lets the brain start its own attack after a Default answer, waits after a
    // choice that could not start, waits before it looks for the end of a chosen sequence (it starts at the next step), and
    // how often it looks at which arsenals fighting villagers use.
    internal const long NaturalMs = 1000, SkipMs = 500, MinHoldMs = 300, SyncMs = 500;
    internal static readonly long MaxHoldMs = (long)VillagerAttackChoice.MaxHold.TotalMilliseconds;

    internal static IVillagerAttackGame Game = new GameVillagerAttacks();
    internal static Func<EntityId, string> NameOf = static e => Creatures.NameOf(Guid.Empty, null, e).Name;

    internal sealed class Reg : IDisposable
    {
        public required VillagerAttackChooser Fn;
        public ModContext? Mod;
        public Action<VillagerAttackResult>? Result;  // Kiln's own choosers: whether their Sequence or Ability started
        public bool Warned;
        public volatile bool Gone;  // disposed, or its mod unloaded: its Handled holds end (any thread sets it)
        public void Dispose() => Remove(this);
    }

    private sealed class Held
    {
        public long Since, Until;
        public bool Watch;
        public (uint, long)? Before;
        public Reg? By;  // a Handled hold's chooser: the hold ends when it goes
    }

    private static readonly object Gate = new();
    private static Reg[] _regs = [];
    private static readonly HashSet<ModContext> Watched = [];
    // tick thread
    private static readonly Dictionary<uint, Held> Holds = [];
    private static readonly HashSet<Guid> Enabled = [];
    private static readonly HashSet<Guid> Refused = [];
    private static long _nextSync;

    internal static int Count => Volatile.Read(ref _regs).Length;

    /// <summary>A villager waits for the end of a hold: the rule pump runs every step.</summary>
    internal static bool Busy => Holds.Count > 0;

    internal static Reg Add(VillagerAttackChooser chooser, ModContext? mod, Action<VillagerAttackResult>? result = null)
    {
        var r = new Reg { Fn = chooser, Mod = mod, Result = result };
        lock (Gate)
        {
            // a mod that unloaded (a late call): never listed, so the chooser never runs and nothing waits on the gone mod
            if (mod != null && !Watched.Contains(mod))
            {
                if (!mod.TryOnRetiring(() => Retire(mod)))
                {
                    r.Gone = true;
                    return r;
                }
                Watched.Add(mod);
            }
            _regs = [.. _regs, r];
        }
        return r;
    }

    internal static void Remove(Reg r)
    {
        r.Gone = true;
        lock (Gate) _regs = _regs.Where(x => x != r).ToArray();
    }

    private static void Retire(ModContext mod)
    {
        lock (Gate)
        {
            foreach (var r in _regs)
                if (r.Mod == mod)
                    r.Gone = true;
            _regs = _regs.Where(x => x.Mod != mod).ToArray();
            Watched.Remove(mod);
        }
    }

    /// <summary>The choosers in the order they are asked about a fight of <paramref name="owner"/>'s: its own first, then the
    /// rest as added.</summary>
    internal static IEnumerable<Reg> Ordered(Reg[] regs, ModInfo? owner)
    {
        if (owner is not null)
            foreach (var r in regs)
                if (r.Mod?.Info.Id == owner.Id)
                    yield return r;
        foreach (var r in regs)
            if (owner is null || r.Mod?.Info.Id != owner.Id)
                yield return r;
    }

    /// <summary>RulePump: a creature on a pick-enabled arsenal wants to start an attack. True when it is one of the villager
    /// arsenals this has the pick on for (the villager gets an answer); false leaves it to the arsenal's own PickAttack.</summary>
    internal static bool Asked(uint entity, Guid arsenal)
    {
        if (!Enabled.Contains(arsenal)) return false;
        var e = new EntityId(entity);
        if (!Asking.Add(entity)) return true;  // asked again from inside his own ask (a chooser's call): the outer ask answers
        try
        {
            Ask(e);
        }
        catch (Exception x)
        {
            // never leave the ask unanswered: the pick posts him once and waits for an override (rules.cpp pick_asked), so
            // with none he would start no attack for the rest of the fight; his own attack, and the next one asks again
            if (!_askWarned)
            {
                _askWarned = true;
                Backend.Current.Log(0, LogLevel.Warn, $"Kiln.Creatures: villager attack choices: asking about villager {e} failed, he uses his own attack: {x}");
            }
            Game.Allow(e, true);
            Hold(e, Game.NowMs, NaturalMs, false, null);
        }
        finally { Asking.Remove(entity); }
        return true;
    }

    private static bool _askWarned;
    private static readonly HashSet<uint> Asking = [];

    private static void Ask(EntityId e)
    {
        var regs = Volatile.Read(ref _regs);
        var fight = regs.Length == 0 ? null : Game.Fight(e);
        var generation = fight is { Mode: VillagerCombatMode.Fighting } ? Game.Generation(e) : null;
        var choice = VillagerAttackChoice.Default;
        Reg? by = null;
        if (fight != null && generation != null)
        {
            var ask = new VillagerAttackAsk(fight) { Generation = generation };
            foreach (var r in Ordered(regs, fight.Owner))
            {
                var c = Run(r, ask);
                if (!Same(e, generation))
                {
                    AskAgain(e);  // the chooser changed his order: none of this ask's answers is his now
                    return;
                }
                if (c.Kind == VillagerAttackChoiceKind.Default) continue;
                choice = c;
                by = r;
                break;
            }
        }
        Start(e, choice, by, generation);
    }

    // His order is still the one the ask was made under
    private static bool Same(EntityId e, object generation) => ReferenceEquals(Game.Generation(e), generation);

    // No answer under a stale order: Kiln's override goes, which re-arms the pick (rules.cpp: clearing resets pick_asked), so
    // the brain's next attack asks again under the order he has now (a civilian's brain is off and asks nothing)
    private static void AskAgain(EntityId e)
    {
        Holds.Remove(e.Value);
        Game.Clear(e);
    }

    private static VillagerAttackChoice Run(Reg r, VillagerAttackAsk ask)
    {
        if (r.Mod is not null && ModContext.LateCall("VillagerAttacks.Choose", r.Mod)) return VillagerAttackChoice.Default;  // a gone mod's code never runs again
        var outer = ModAttribution.Capture();
        using var admission = ModAttribution.Admit(r.Mod);
        if (admission.Refused) return VillagerAttackChoice.Default;
        outer.SwitchTo(r.Mod);
        try
        {
            return r.Fn(ask) ?? VillagerAttackChoice.Default;
        }
        catch (Exception x)
        {
            Warn(r, $"Kiln.Creatures: a villager attack chooser of {r.Mod?.Info.Id ?? "Kiln"} threw and counts as Default: {x.Message}");
            return VillagerAttackChoice.Default;
        }
        finally { outer.Restore(); }
    }

    private static void Start(EntityId e, VillagerAttackChoice c, Reg? by, object? generation)
    {
        var now = Game.NowMs;
        switch (c.Kind)
        {
            case VillagerAttackChoiceKind.Default:
                Game.Allow(e, true);
                Hold(e, now, NaturalMs, false, null);
                return;
            case VillagerAttackChoiceKind.Handled:
                Game.Allow(e, false);
                Hold(e, now, (long)Math.Min(c.Hold.TotalMilliseconds, long.MaxValue / 2), false, null, by);
                return;
        }
        var before = Game.Running(e);
        var started = false;
        var outer = ModAttribution.Capture();
        outer.SwitchTo(by?.Mod);
        try
        {
            started = c.Kind == VillagerAttackChoiceKind.Sequence
                ? Game.PlaySequence(e, c.SequenceId)
                : Game.CastAbility(e, c.AbilityId!) is null;
        }
        catch (Exception x)
        {
            if (by != null) Warn(by, $"Kiln.Creatures: {c.DisplayName} chosen for villager {e} could not start, the attack is skipped: {x.Message}");
        }
        finally { outer.Restore(); }
        if (!started && generation != null && !Same(e, generation))
        {
            // a cost or cast handler changed his order and nothing started: ask again under the new one
            AskAgain(e);
            Report(by, new VillagerAttackResult(e, generation, c, false));
            return;
        }
        Game.Allow(e, false);
        if (started) Hold(e, now, MaxHoldMs, true, before);
        else Hold(e, now, SkipMs, false, null);
        Report(by, new VillagerAttackResult(e, generation, c, started));
    }

    // Kiln's own choosers hear what became of their choice (last: Kiln's state for him is settled by then)
    private static void Report(Reg? by, VillagerAttackResult result)
    {
        if (by?.Result is not { } heard) return;
        try { heard(result); }
        catch (Exception x)
        {
            Warn(by, $"Kiln.Creatures: a villager attack chooser's result handler threw: {x.Message}");
        }
    }

    private static void Hold(EntityId e, long now, long ms, bool watch, (uint, long)? before, Reg? by = null) =>
        Holds[e.Value] = new Held { Since = now, Until = now + ms, Watch = watch, Before = before, By = by };

    private static void Warn(Reg r, string text)
    {
        if (r.Warned) return;
        r.Warned = true;
        Backend.Current.Log(0, LogLevel.Warn, text);
    }

    /// <summary>The rule pump (tick thread, between steps): the arsenals with the pick on follow what fighting villagers use,
    /// and holds that ended let go. True when <see cref="Busy"/> changed.</summary>
    internal static bool Pump()
    {
        var was = Busy;
        var now = Game.NowMs;
        if (now >= _nextSync)
        {
            _nextSync = now + SyncMs;
            Sync();
        }
        if (Holds.Count > 0) Release(now);
        return was != Busy;
    }

    private static void Sync()
    {
        if (Count == 0 && Enabled.Count == 0 && Holds.Count == 0) return;
        var want = new HashSet<Guid>();
        var fighting = new HashSet<uint>();
        if (Count > 0)
            foreach (var e in Game.Fighters())
            {
                fighting.Add(e.Value);
                if (Game.ArsenalOf(e) is { } a && Game.IsVillagerArsenal(a)) want.Add(a);
            }
        foreach (var a in Enabled.Where(a => !want.Contains(a)).ToList())
        {
            Game.Pick(a, false);
            Enabled.Remove(a);
        }
        foreach (var a in want.Where(a => !Enabled.Contains(a)).ToList())
        {
            var rc = Game.Pick(a, true);
            if (rc == CreaturesNative.Ok)
            {
                Enabled.Add(a);
                Refused.Remove(a);
            }
            else if (Refused.Add(a))
                Backend.Current.Log(0, LogLevel.Warn,
                    $"Kiln.Creatures: villager attack choices: the attack pick for arsenal {a} was refused ({CreaturesNative.Describe(rc)}); villagers with it use their own attacks");
        }
        // villagers no longer fighting (or no chooser left): the brain's own attacks again
        foreach (var e in Holds.Keys.Where(k => !fighting.Contains(k)).ToList())
        {
            Holds.Remove(e);
            Game.Clear(new EntityId(e));
        }
    }

    private static void Release(long now)
    {
        List<uint>? done = null;
        foreach (var (e, h) in Holds)
        {
            var over = now >= h.Until || h.By is { Gone: true };
            if (!over && h.Watch && now - h.Since >= MinHoldMs)
                over = Game.Running(new EntityId(e)) is not { Sequence: not 0 } r || r == h.Before;
            if (over) (done ??= []).Add(e);
        }
        if (done == null) return;
        foreach (var e in done)
        {
            Holds.Remove(e);
            Game.Clear(new EntityId(e));
        }
    }

    /// <summary>A sequence's readable name (its first sub-sequence's debug name), else the GUID; never empty.</summary>
    internal static string SequenceName(Guid sequence)
    {
        try
        {
            if (Content.GameDataAvailable && Content.Status() is { Ready: true })
            {
                var all = Content.Sequences;
                for (var i = 0; i < all.Count; i++)
                    if (all[i].Guid == sequence && DisplayNames.FromDebugName(all[i].Name) is { Length: > 0 } name)
                        return name;
            }
        }
        catch (KilnUnavailableException)
        {
        }
        catch (InvalidOperationException)
        {
        }
        return sequence.ToString();
    }

    /// <summary>Tests: forget every chooser, hold and arsenal.</summary>
    internal static void Reset()
    {
        lock (Gate)
        {
            _regs = [];
            Watched.Clear();
        }
        Holds.Clear();
        Asking.Clear();
        Enabled.Clear();
        Refused.Clear();
        _nextSync = 0;
        _askWarned = false;
    }
}

/// <summary>The game side: kiln.creatures' pick and overrides under kiln:villager-attacks, kiln.abilities through
/// <see cref="AttackChoicePlays"/>.</summary>
internal sealed unsafe class GameVillagerAttacks : IVillagerAttackGame
{
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static readonly Creatures.OwnerKey Owner = Creatures.OwnerKey.Named(VillagerAttackChoices.OwnerName);

    public long NowMs => Clock.ElapsedMilliseconds;

    public IEnumerable<EntityId> Fighters() =>
        VillagerCombat.Fights.All().Where(f => f.Mode == VillagerCombatMode.Fighting).Select(f => f.Villager.Entity);

    public VillagerCombatSnapshot? Fight(EntityId villager) => VillagerCombat.Fights.Get(villager);

    public Guid? ArsenalOf(EntityId villager)
    {
        var t = CreaturesNative.T;
        if (t == null) return null;
        CreaturesNative.GuidBytes g;
        uint known = 0;
        return t->ArsenalOf(villager.Value, &g, &known) == CreaturesNative.Ok ? g.ToGuid() : null;
    }

    public bool IsVillagerArsenal(Guid arsenal) =>
        VillagerMoves.Styles.Any(s => s.Arsenal == arsenal) || VillagerRanged.IsVariant(arsenal) || VillagerArsenals.IsOwn(arsenal);

    public int Pick(Guid arsenal, bool on)
    {
        var t = CreaturesNative.T;
        if (t == null) return CreaturesNative.Unavailable;
        var g = CreaturesNative.GuidBytes.From(arsenal);
        return t->AttackPickArsenal(Owner.Native, &g, on ? 1u : 0u);
    }

    public void Allow(EntityId villager, bool all)
    {
        var t = CreaturesNative.T;
        if (t == null) return;
        var o = new CreaturesNative.AttackOverride { Size = (uint)sizeof(CreaturesNative.AttackOverride), Forced = -1, Allow = all ? ~0u : 0u };
        t->SetAttackOverride(Owner.Native, villager.Value, &o);
    }

    public void Clear(EntityId villager)
    {
        var t = CreaturesNative.T;
        if (t != null) t->SetAttackOverride(Owner.Native, villager.Value, null);
    }

    public bool PlaySequence(EntityId villager, Guid sequence) =>
        AttackChoicePlays.Sequence is { } play
            ? play(villager, sequence)
            : throw new KilnUnavailableException("kiln.abilities", "sequences are played by Kiln.Abilities, which is not here");

    public string? CastAbility(EntityId villager, string id) =>
        AttackChoicePlays.Ability is { } cast ? cast(villager, id) : "Kiln.Abilities is not here";

    public (uint Sequence, long TriggerTime)? Running(EntityId villager) => AttackChoicePlays.Running?.Invoke(villager);

    public object? Generation(EntityId villager) =>
        VillagerCombat.Fights.WalkView(villager) is { Mode: VillagerCombatMode.Fighting } f ? f.Generation : null;
}
