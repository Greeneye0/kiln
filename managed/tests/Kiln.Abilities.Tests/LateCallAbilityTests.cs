// SPDX-License-Identifier: MIT
// Kiln 1.0, late calls: code of a mod that already unloaded (its thread, a timer, an await) registers nothing with
// Kiln.Abilities, and what a live mod adds with no mod on its thread is the mod's: it goes when the mod unloads.
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.AbilitiesTests;

/// <summary>A backend on which every thread is the server world's: a late call with no mod on it (an await that resumes
/// inside a tick) reaches a tick-only member too, and the three late shapes of <see cref="LateCalls"/> all run.</summary>
internal sealed class LateTickBackend : IKilnBackend, IDisposable
{
    private readonly IKilnBackend _previous = Backend.Current;
    public readonly List<string> Lines = [];

    public LateTickBackend() => Backend.Current = this;
    public string Version => _previous.Version;
    public bool IsTickThread => true;
    public bool HasFeature(string name) => _previous.HasFeature(name);
    public void Log(ulong owner, LogLevel level, string text) { lock (Lines) Lines.Add(text); }
    public nint Service(string name, uint minVersion) => _previous.Service(name, minVersion);
    public void Dispose() => Backend.Current = _previous;

    /// <summary>The retired instance's own call (Kiln running its code as it unloads) says it did nothing, once per member.
    /// The state alone would not show a member that forgot to: its tracker refuses a gone mod too.</summary>
    public void AssertRetiredSaid(ModContext mod, params string[] apis)
    {
        string[] said;
        lock (Lines) said = [.. Lines];
        foreach (var api in apis)
            Assert.Contains(said, l => l.Contains($"{mod.Info.Id}: {api} was called after the mod unloaded", StringComparison.Ordinal) &&
                                       l.Contains("as it unloaded", StringComparison.Ordinal));
    }
}

internal static class LateMods
{
    private static int _next;

    public static ModContext New(string id)
    {
        var n = Interlocked.Increment(ref _next);
        return HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", ""), 0x8a0000UL + (ulong)n, "");
    }

    /// <summary>Runs <paramref name="action"/> as the mod's code on the tick thread.</summary>
    public static T As<T>(ModContext? mod, Func<T> action)
    {
        var previous = ModContext.CurrentMod;
        var flow = ModAttribution.Enter(mod);
        ModContext.CurrentMod = mod;
        try { return action(); }
        finally
        {
            ModContext.CurrentMod = previous;
            ModAttribution.Restore(flow);
        }
    }

    public static void As(ModContext? mod, Action action) => As(mod, () => { action(); return true; });

    /// <summary>Runs the static method <paramref name="method"/> of <paramref name="code"/> as a live mod's own code with no
    /// mod on the thread (the rest of an await, its own thread or timer): from a copy of the test assembly in a collectible
    /// load context that is the mod's, so the calling assembly names the mod as a real one does. The context is left loaded.</summary>
    public static object? OwnCode(ModContext mod, Type code, string method, params object?[] args)
    {
        var context = new System.Runtime.Loader.AssemblyLoadContext("own code of " + mod.Info.Id, isCollectible: true);
        var copy = context.LoadFromAssemblyPath(code.Assembly.Location);
        ModContext.Remember(copy, mod);
        var call = copy.GetType(code.FullName!, throwOnError: true)!.GetMethod(method)!;
        var previous = ModContext.CurrentMod;
        var flow = ModAttribution.Enter(mod);
        ModContext.CurrentMod = null;
        try { return call.Invoke(null, System.Reflection.BindingFlags.DoNotWrapExceptions, null, args, null); }
        finally
        {
            ModContext.CurrentMod = previous;
            ModAttribution.Restore(flow);
        }
    }
}

public sealed class LateCallAbilityTests
{
    private static AbilityDefinition Def(string id) => new() { Id = id, OnCast = static _ => Task.CompletedTask };

    private static string Registered(string prefix) =>
        string.Join(",", Abilities.Registered.Select(a => a.Id).Where(i => i.StartsWith(prefix, StringComparison.Ordinal)).Order());

    [Fact]
    public void A_late_Register_of_an_unloaded_mod_registers_nothing_and_its_handle_removes_nothing()
    {
        using var backend = new LateTickBackend();
        var old = LateMods.New("late-ab");
        AbilityHandle? late = null;
        LateCalls.LateCall(old, () => late = Abilities.Register(Def("late-ab:nova")), () => Registered("late-ab:"));
        Assert.NotNull(late);
        backend.AssertRetiredSaid(old, "Abilities.Register");

        // the next load registers the same id; the late handle does not take it away
        var next = LateMods.New("late-ab");
        using var mine = LateMods.As(next, () => Abilities.Register(Def("late-ab:nova")));
        late.Dispose();
        Assert.Equal("late-ab:nova", Registered("late-ab:"));
        next.Retire();
        Assert.Equal("", Registered("late-ab:"));
    }

    [Fact]
    public void The_retired_instances_Register_keeps_the_taken_id_throw()
    {
        var next = LateMods.New("late-dup");
        using var held = LateMods.As(next, () => Abilities.Register(Def("late-dup:nova")));
        var old = LateMods.New("late-dup");
        old.Retire();
        var thrown = Assert.Throws<InvalidOperationException>(() => LateMods.As(old, () => Abilities.Register(Def("late-dup:nova"))));
        Assert.Contains("is already registered", thrown.Message);
        next.Retire();
    }

    [Fact]
    public void A_handle_disposed_after_its_mod_unloaded_leaves_the_next_loads_ability()
    {
        var old = LateMods.New("late-handle");
        var held = LateMods.As(old, () => Abilities.Register(Def("late-handle:nova")));
        old.Retire();
        var next = LateMods.New("late-handle");
        using var mine = LateMods.As(next, () => Abilities.Register(Def("late-handle:nova")));
        held.Dispose();
        Assert.Equal("late-handle:nova", Registered("late-handle:"));
        next.Retire();
    }

    [Fact]
    public void A_live_mods_own_thread_registration_goes_when_it_unloads()
    {
        var mod = LateMods.New("late-own");
        var handle = LateMods.OwnCode(mod, typeof(OwnAbility), nameof(OwnAbility.Register), "late-own:nova");
        Assert.Equal("late-own:nova", Registered("late-own:"));
        mod.Retire();
        Assert.Equal("", Registered("late-own:"));
        GC.KeepAlive(handle);
    }

    [Fact]
    public void A_late_Register_keeps_nothing_of_the_unloaded_mod()
    {
        using var backend = new LateTickBackend();
        var left = LateCalls.FromModCode(() => LateMods.New("late-ab-gc"), typeof(LateRegister), nameof(LateRegister.Run));
        Assert.True(LateCalls.Collected(left));
    }
}

public static class OwnAbility
{
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    public static AbilityHandle Register(string id) => Abilities.Register(new AbilityDefinition { Id = id, OnCast = static _ => Task.CompletedTask });
}

public static class LateRegister
{
    public static void Run() => Abilities.Register(new AbilityDefinition { Id = "late-ab-gc:nova", OnCast = static _ => Task.CompletedTask }).Dispose();
}
