// SPDX-License-Identifier: MIT
// Combat.Damage with a damage kind (since 0.2.0-dev.33.23): Kiln.Combat asks, this runs the hit. Kiln's program
// TypedHits/programs/typed_hit.kimp is put into the world's ImpactRegistry (as Harvest's) and run with Abilities.RunProgram at the
// target, Root = the attacker, its DamageSetup the amount in the kind's place: the game's applyDamage does the rest (resistances,
// armour, the damage number of the kind). Kiln.Combat TypedHits.cs completes the call's task from the hit's damaged event.
namespace Kiln;

internal static class TypedHits
{
    /// <summary>Kiln's typed hit program (TypedHits/programs/typed_hit.kimp; fixed forever).</summary>
    internal static readonly Guid Program = new("6b696c6e-7479-7064-8000-000000000001");

    /// <summary>The program's variables the configs set.</summary>
    internal const string TargetVariable = "Target::value", DamageVariable = "Hit::damageSetup",
        ReactionVariable = "HitReaction::value", PushBackVariable = "Pushback::value";

    private static byte[]? _blob;
    private static string? _refused;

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
    };

    /// <summary>Runs the program for <paramref name="r"/> at its target: the impact entity and the program's id. Tick thread.</summary>
    /// <exception cref="InvalidOperationException">No position for the target, the registry is still loading, or the program was refused.</exception>
    internal static (EntityId Impact, uint Program) Run(TypedHitRequest r)
    {
        if (World.Position(r.Target) is not { } at) throw new InvalidOperationException($"Combat.Damage: {r.Target} has no position");
        if (EnsureProgram() is { } why) throw new InvalidOperationException($"Combat.Damage with a kind: {why}");
        var task = Abilities.RunProgram(Program, at, new ImpactOptions
        {
            Root = r.Attacker,  // None: no attacker (no hierarchy, no faction); what getRoot answers then is the game's
            Configs = Configs(r),
            Tag = "typed hit",
        });
        if (task.IsFaulted) throw new InvalidOperationException($"Combat.Damage with a kind: the hit was not sent: {task.Exception?.GetBaseException().Message}");
        return (task.Result, Abilities.Programs.IdOf(Program));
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
                Abilities.Programs.RegisterCore(Blob, out var waiting);
                return waiting;
            }, "Combat.Damage");
        }
        catch (ArgumentException e)
        {
            _refused = e.Message;
            return $"Kiln's typed hit program was refused: {e.Message}";
        }
        catch (Exception e) when (e is NotSupportedException)
        {
            return e.Message;
        }
        var vars = Abilities.Programs.Variables(id);
        return Abilities.FindVar(vars, TargetVariable) is { Size: 4 } && Abilities.FindVar(vars, DamageVariable) is { Size: 52 }
            ? null
            : "Kiln's typed hit program in this world's registry is not the one Kiln ships (its variables differ)";
    }
}
