// SPDX-License-Identifier: MIT
// ExplosionSpec.Blockable (33.x): whether a blast's path can pass an explicit choice to the game's guard input, and the
// two capability rows that say so (abilities.explosion_guard.exact, abilities.explosion_guard.carrier). The input is
// applyDamage's args[19] (canBeBlocked): a guarding target may block a hit when it is unconnected or not false (servers
// 27235125 0x180c08, clients 27234833 0x3e1c48; docs/kiln/services/blast-and-grapple.md "Guard input evidence"). The exact path passes it
// through the explicit program (CanBeBlocked), the carrier path through the CanBeBlocked variable of the game's
// explosion program 80a2448f (the 137 vanilla calls that connect it read a config of that name). Unset, nothing here runs.
namespace Kiln;

/// <summary>The guard input checks of Explode and their capability rows. The checks are pure; the real reads are in
/// <see cref="ExplosionWorld.GuardInput"/> and <see cref="Refresh"/>.</summary>
internal static class ExplosionGuard
{
    internal const string JoinedText = "explosions belong to the server: a game joined to a server makes none of its own";

    /// <summary>The game's applyDamage takes the canBeBlocked argument: null, else why not. <paramref name="argc"/>: the
    /// registered native's argument count (null: no applyDamage in the registry).</summary>
    internal static string? Native(int? argc) => argc switch
    {
        null => "the game's native registry has no applyDamage",
        ExplosionCore.ApplyDamageArgc => null,
        _ => $"the game's applyDamage takes {argc} arguments, not {ExplosionCore.ApplyDamageArgc} (its canBeBlocked input is args[{ExplosionCore.CanBeBlockedArg}] on the builds Kiln checked)",
    };

    private static readonly Lazy<ImpactProgramModel> Shipped = new(() => ImpactProgramModel.Decode(ExplosionProgram.Guarded.Blob));

    /// <summary>The exact program in this world's registry has the guard variable (one byte): null, else why
    /// not. An empty list: the program is not registered (Explode registers it first).</summary>
    internal static string? ExactProgram(IReadOnlyList<ImpactVariable> vars)
    {
        if (vars.Count == 0) return "Kiln's explosion program is not in this world's registry";
        const string key = ExplosionCore.CanBeBlockedKey;
        if (Abilities.FindVar(vars, key) is not { Size: 1, ValueType: ImpactValueType.Bool } input)
            return $"Kiln's explosion program in this world's registry has no one-byte {key}";
        // The override writer must resolve the very slot read by the shipped call.
        var expected = Shipped.Value.Vars;
        if (vars.Count != expected.Length) return "Kiln's explosion program has a different variable count";
        for (var i = 0; i < expected.Length; ++i)
        {
            var v = vars[i];
            if (v.Index != i || expected[i] != new ImpactVar(v.NameHash, v.ConfigId, v.Type, v.Size, v.Offset))
                return $"Kiln's explosion program has a different layout at variable {i}";
        }
        if (input.NameHash != AbilitiesNative.Fnv(key + "::value"))
            return $"Kiln's explosion program resolves a different variable for {key}";
        return null;
    }

    /// <summary>The carrier program in this world's registry has the game's CanBeBlocked variable (one byte, config
    /// <see cref="ExplosionCore.CanBeBlockedConfig"/>): null, else why not. Empty: the game has no such program.</summary>
    internal static string? CarrierProgram(IReadOnlyList<ImpactVariable> vars)
    {
        if (vars.Count == 0) return $"the game has no explosion program {ExplosionCore.CarrierProgram} here";
        // Resolve exactly the slot SetOverrides will write, including the game's "CanBeBlocked::value" alias.
        if (Abilities.FindVar(vars, ExplosionCore.CanBeBlockedKey) is
            { Size: 1, ValueType: ImpactValueType.Bool, ConfigId: ExplosionCore.CanBeBlockedConfig } v &&
            string.Equals(v.Alias, ExplosionCore.CanBeBlockedKey, StringComparison.OrdinalIgnoreCase))
            return null;
        return $"the game's explosion program {ExplosionCore.CarrierProgram} has no one-byte CanBeBlocked variable on this build";
    }

    internal static string? ExactInput(bool verifyBytes = false)
    {
        var id = Abilities.Programs.IdOf(ExplosionCore.GuardProgram);
        // Until first use the shipped blob (checked by the assembly and embedded-resource tests) will be registered.
        if (Abilities.Programs.Info(id) is not { } info) return null;
        if (info.Guid != ExplosionCore.GuardProgram || !info.FromKiln) return "the exact explosion program id is already in use";
        var layout = ExactProgram(Abilities.Programs.Variables(id));
        return layout ?? (verifyBytes ? ExplosionProgram.Guarded.VerifyBytes() : null);
    }

    internal static string? CarrierInput(Guid? template = null, bool visual = false, bool crater = false)
    {
        // RunImpact resolves the override against the *spawned* entity's Impact program via kiln.world.
        if (!World.Available || !ReflectedResources.Available) return "the carrier's Impact program cannot be read";
        var data = LivePreviewData.Now();
        if (template is { } t && data.Template(t)?.Program != ExplosionCore.CarrierProgram)
            return "the selected carrier does not have the verified explosion program";
        var id = Abilities.Programs.IdOf(ExplosionCore.CarrierProgram);
        if (Abilities.Programs.Info(id)?.Guid != ExplosionCore.CarrierProgram) return "the carrier program is not registered";
        var vars = Abilities.Programs.Variables(id);
        var program = data.Program(ExplosionCore.CarrierProgram);
        if (CarrierOverrides(vars, program, visual, crater) is { } why) return why;
        return visual ? null : CarrierBinding(vars, program);
    }

    internal static string? CarrierOverrides(IReadOnlyList<ImpactVariable> vars, ImpactProgramModel? program, bool visual, bool crater)
    {
        bool Fits(string key, uint config, object value)
        {
            var v = Abilities.FindVar(vars, key);
            return v is not null && v.ConfigId == config &&
                (value is Guid ? v.ValueType == ImpactValueType.Guid :
                    v is { ValueType: ImpactValueType.Time, Size: 8 } or { ValueType: ImpactValueType.Float, Size: 4 }) &&
                ImpactConfigs.Encode(value, v) is not null &&
                program is { } model && model.Guid == ExplosionCore.CarrierProgram && (uint)v.Index < model.Vars.Length &&
                model.Vars[v.Index] == new ImpactVar(v.NameHash, v.ConfigId, v.Type, v.Size, v.Offset) && !model.Written(v.Index);
        }

        if (visual && !Fits("WaitTime", ImpactConfigIds.WaitTime, ExplosionCore.LookOnlyWait))
            return "cannot verify the visual carrier's WaitTime override";
        if (crater && !Fits("SpawnTemplate_Pre", ImpactConfigIds.SpawnTemplate, Guid.Empty))
            return "cannot disable the carrier's own crater";
        return null;
    }

    internal static string? CarrierBinding(IReadOnlyList<ImpactVariable> vars, ImpactProgramModel? program)
    {
        if (CarrierProgram(vars) is { } why) return why;
        var input = Abilities.FindVar(vars, ExplosionCore.CanBeBlockedKey)!;
        if (program is null || program.Guid != ExplosionCore.CarrierProgram || (uint)input.Index >= program.Vars.Length ||
            program.Vars[input.Index] != new ImpactVar(input.NameHash, input.ConfigId, input.Type, input.Size, input.Offset) ||
            program.Written(input.Index))
            return "the carrier's guard input does not match the registered layout or is overwritten";
        var hits = program.Calls.Where(c => c.Native == ExplosionCore.ApplyDamageHash).ToArray();
        return hits.Length != 0 && hits.All(c => c.Args.Length == ExplosionCore.ApplyDamageArgc &&
            c.Args[ExplosionCore.CanBeBlockedArg] == input.Index)
            ? null : "the carrier's CanBeBlocked variable does not feed every hit";
    }

    /// <summary>A guard row: the blast's own path must be usable (<paramref name="basis"/>: what an impact Kiln spawns
    /// needs, <c>abilities.buffs</c>'s decision), on a server world (not <paramref name="joined"/>); then
    /// <paramref name="input"/> decides (null: available; text: unavailable, the input is missing). <paramref name="read"/>
    /// false: the registries were not read yet (no server world): pending. Pure.</summary>
    internal static (CapabilityState State, CapabilityReason Reason, string Text) Decide(bool joined,
        (CapabilityState State, CapabilityReason Reason, string Text) basis, bool read, string? input)
    {
        if (joined) return (CapabilityState.Unavailable, CapabilityReason.WrongSide, JoinedText);
        if (basis.State == CapabilityState.Unavailable)
            return (CapabilityState.Unavailable, basis.Reason, basis.Text.Length > 0 ? basis.Text : "needs abilities.buffs");
        if (basis.State == CapabilityState.Pending || !read) return (CapabilityState.Pending, CapabilityReason.Session, AbilitiesCaps.WaitingText);
        if (input is not null) return (CapabilityState.Unavailable, CapabilityReason.SymbolMissing, input);
        return (CapabilityState.Available, CapabilityReason.None, "");
    }

    /// <summary>Decides both rows again and reports them (ServiceCaps writes a row only when it changed). Tick thread
    /// (AbilitiesCaps' report). Never throws.</summary>
    internal static void Refresh()
    {
        try
        {
            if (Explosions.WorldOverride is { } scripted)
            {
                void Report(string row, ExplosionPath path)
                {
                    var missing = scripted.GuardInput(path, null);
                    ServiceCaps.Static(row, missing is null, CapabilityReason.SymbolMissing, missing ?? "");
                }
                Report(Explosions.GuardExactCapability, ExplosionPath.Exact);
                Report(Explosions.GuardCarrierCapability, ExplosionPath.Carrier);
                return;
            }
            var joined = HarvestCaps.IsJoinedClient();
            var basis = AbilitiesCaps.BuffsNow();
            var read = !joined && basis.State == CapabilityState.Available && ExplosionWorld.NativeHere;
            string? native = null, exact = null, carrier = null;
            if (read)
            {
                native = Native(ExplosionWorld.ApplyDamageArgc());
                exact = native ?? ExactInput();
                carrier = native ?? CarrierInput();
            }
            var e = Decide(joined, basis, read, exact);
            ServiceCaps.Report(Explosions.GuardExactCapability, e.State, e.Reason, e.Text);
            var c = Decide(joined, basis, read, carrier);
            ServiceCaps.Report(Explosions.GuardCarrierCapability, c.State, c.Reason, c.Text);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or NotSupportedException
                                      or TypeInitializationException or FileNotFoundException or FileLoadException)
        {
            ModLog.Warn($"kiln.abilities: {Explosions.GuardExactCapability} / {Explosions.GuardCarrierCapability} were not reported: {e.Message}");
        }
    }
}
