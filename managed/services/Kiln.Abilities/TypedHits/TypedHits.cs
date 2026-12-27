// SPDX-License-Identifier: MIT
// Combat.DamageOfKind (since 0.2.0-dev.33.23): Kiln.Combat asks, this runs the hit. Kiln's program
// TypedHits/programs/typed_hit.kimp is put into the world's ImpactRegistry (as Harvest's) and run with Abilities.RunProgram at the
// target, Root = the attacker, its DamageSetup the amount in the kind's place: the game's applyDamage does the rest (resistances,
// armour, guard, the damage number of the kind). A blockable hit (DamageOptions.Blockable, 33.31) runs where the blow comes from
// instead, and the program's own entity strikes. Kiln.Combat TypedHits.cs completes the call's task from the hit's damaged event,
// known by its impact id, or from the program's wasBlocked (Read here).
namespace Kiln;

internal static class TypedHits
{
    /// <summary>Kiln's typed hit program (TypedHits/programs/typed_hit.kimp; fixed forever).</summary>
    internal static readonly Guid Program = new("6b696c6e-7479-7064-8000-000000000001");

    /// <summary>The program's variables the configs set.</summary>
    internal const string TargetVariable = "Target::value", DamageVariable = "Hit::damageSetup",
        ReactionVariable = "HitReaction::value", PushBackVariable = "Pushback::value";

    /// <summary>The guard's: the three the configs set, and the one Kiln reads.</summary>
    internal const string CategoryVariable = "AttackCategory::value", CanBeBlockedVariable = "CanBeBlocked::value",
        StandInVariable = "StandIn::value", BlockedVariable = "Hit::wasBlocked";

    private static byte[]? _blob;
    private static string? _refused;
    private static int _warnedGone;

    /// <summary>Kiln.Combat's seam: set at Kiln.Abilities' startup.</summary>
    internal static void Install() => Combat.TypedHitRunner = Run;

    /// <summary>The setup of one hit: <paramref name="amount"/> in <paramref name="type"/>'s place, every other kind 0.</summary>
    internal static DamageSetup Setup(DamageType type, int amount)
    {
        var s = new DamageSetup();
        return type switch
        {
            DamageType.Cut => s with { Cut = amount },
            DamageType.Pierce => s with { Pierce = amount },
            DamageType.Blunt => s with { Blunt = amount },
            DamageType.Fire => s with { Fire = amount },
            DamageType.Ice => s with { Ice = amount },
            DamageType.Fog => s with { Fog = amount },
            DamageType.Lightning => s with { Lightning = amount },
            DamageType.Healing => s with { Healing = amount },
            DamageType.Poison => s with { Poison = amount },
            DamageType.Wood => s with { Wood = amount },
            DamageType.Stone => s with { Stone = amount },
            DamageType.Metal => s with { Metal = amount },
            DamageType.Explosion => s with { Explosion = amount },
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, "not one of the game's damage kinds"),
        };
    }

    /// <summary>The configs of one hit.</summary>
    internal static ImpactConfigs Configs(TypedHitRequest r) => new()
    {
        [TargetVariable] = r.Target,
        [DamageVariable] = Setup(r.Type, r.Amount),
        [ReactionVariable] = (int)r.Reaction,
        [PushBackVariable] = (int)r.PushBack,
        [CategoryVariable] = (int)(r.Blockable == true ? AttackCategories.Melee : AttackCategories.Other),
        [CanBeBlockedVariable] = r.Blockable != false,
        [StandInVariable] = r.Blockable == true,
    };

    /// <summary>Runs the program for <paramref name="r"/>: the impact entity, the program's id, and the read of its instance. It runs
    /// at the target; a blockable hit where the blow comes from (the entity is the striker then). Tick thread.</summary>
    /// <exception cref="InvalidOperationException">No position for the target, the registry is still loading, or the program was
    /// refused.</exception>
    internal static (EntityId Impact, uint Program, Func<TypedHitRead>? Read) Run(TypedHitRequest r)
    {
        if (World.Position(r.Target) is not { } target) throw new InvalidOperationException($"Combat.DamageOfKind: {r.Target} has no position");
        var asked = r.Blockable;
        (r, var at) = Place(r, target, World.Position);
        if (asked != r.Blockable && Interlocked.Exchange(ref _warnedGone, 1) == 0)
            Backend.Current.Log(0, LogLevel.Warn, $"Combat.DamageOfKind: the attacker {r.Attacker} of a blockable hit on {r.Target} has no position " +
                "(it is gone), so no guard counts against the hit: name the place the blow comes from in BlockFrom. Said once.");
        if (EnsureProgram() is { } why) throw new InvalidOperationException($"Combat.DamageOfKind: {why}");
        var task = Abilities.RunProgram(Program, at, new ImpactOptions
        {
            Root = r.Attacker,  // None: no attacker (no hierarchy, no faction); what getRoot answers then is the game's
            Configs = Configs(r),
            Tag = "typed hit",
        });
        if (task.IsFaulted) throw new InvalidOperationException($"Combat.DamageOfKind: the hit was not sent: {task.Exception?.GetBaseException().Message}");
        var (impact, id) = (task.Result, Abilities.Programs.IdOf(Program));
        return (impact, id, () => Read(impact, id));
    }

    /// <summary>The hit as it runs, and where its entity is spawned: at the target; for a blockable hit where the blow comes from,
    /// since the game reads the guard's angle from the striker's place (BlockFrom, else the attacker's). An attacker that is gone
    /// has no direction: no guard counts then, as the game does it for a striker without a place.</summary>
    internal static (TypedHitRequest Hit, WorldPosition At) Place(TypedHitRequest r, WorldPosition target, Func<EntityId, WorldPosition?> positionOf) =>
        r.Blockable != true ? (r, target)
        : (r.From ?? positionOf(r.Attacker)) is { } from ? (r, from)
        : (r with { Blockable = false }, target);

    /// <summary>The program instance of <paramref name="impact"/>: its impact id and the game's wasBlocked; nothing until it runs,
    /// and once the entity is gone.</summary>
    private static unsafe TypedHitRead Read(EntityId impact, uint program)
    {
        if (Abilities.ImpactOf(impact) is not { } i || i.Program != Program || i.ImpactId == 0) return default;
        var t = AbilitiesNative.T;
        if (t == null || Abilities.FindVar(Abilities.Programs.Variables(program), BlockedVariable) is not { } v) return new(i.ImpactId, false);
        byte blocked = 0;
        uint len;
        return new(i.ImpactId, t->InstanceRead(i.ImpactId, (uint)v.Index, &blocked, 1, &len) == AbilitiesNative.Ok && blocked != 0);
    }

    /// <summary>Kiln's typed hit program, from TypedHits/programs/typed_hit.kimp (assembled with tools/impact).</summary>
    internal static byte[] Blob
    {
        get
        {
            if (_blob is { } b) return b;
            using var s = typeof(TypedHits).Assembly.GetManifestResourceStream("Kiln.TypedHits.typed_hit.bin")
                          ?? throw new InvalidOperationException("Kiln.Abilities has no typed_hit.bin");
            using var m = new MemoryStream();
            s.CopyTo(m);
            return _blob = m.ToArray();
        }
    }

    /// <summary>The program is in this world's ImpactRegistry with the variables the configs set: null, else why not.</summary>
    internal static string? EnsureProgram()
    {
        if (_refused is { } refused) return $"Kiln's typed hit program was refused: {refused}";
        var id = Abilities.Programs.IdOf(Program);
        try
        {
            Abilities.EnsureProgram(() => Abilities.Programs.Info(id) is not null, static () =>
            {
                Abilities.Programs.RegisterCore(Blob, out var waiting, retryRegistryFailure: true);
                return waiting;
            }, "Combat.DamageOfKind");
        }
        catch (ArgumentException e)
        {
            _refused = e.Message;
            return $"Kiln's typed hit program was refused: {e.Message}";
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException)
        {
            return e.Message;
        }
        var vars = Abilities.Programs.Variables(id);
        return Abilities.FindVar(vars, TargetVariable) is { Size: 4 } && Abilities.FindVar(vars, DamageVariable) is { Size: 52 }
               && Abilities.FindVar(vars, StandInVariable) is { Size: 1 } && Abilities.FindVar(vars, BlockedVariable) is { Size: 1 }
            ? null
            : "Kiln's typed hit program in this world's registry is not the one Kiln ships (its variables differ)";
    }
}
