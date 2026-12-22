// SPDX-License-Identifier: MIT
// Whose a config handler and an override are (1.0, DECISIONS "Late calls from unloaded mods", decision 3, and "Late calls R6"
// rule (b)): ConfigFile.Changed, Overrides.Claim / Release / RestoreAll and ReflectedResource's writes. Code of a mod that
// unloaded changes nothing and holds nothing (33.23 kept its handler, and on the tick its claim, as Kiln's own for good); the
// retired instance on the thread keeps 33.23's answers; a loaded mod's own thread adds its config handler as that mod. The
// documented refusal of a claim from a thread where no mod runs stays for a loaded mod.
#pragma warning disable KILNX031 // the experimental registry context: its refusal comes before the late answer
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Api.Tests;

public sealed class LateConfigSettings
{
    public int Count { get; set; } = 1;
}

/// <summary>Mod code, also run from a second copy of this assembly in a mod's own load context (Kiln's and the runtime's types
/// only).</summary>
public static class LateConfigCode
{
    private static readonly List<string> Ran = [];

    public static string Seen() => string.Join(",", Ran);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Watch(ConfigFile file) => file.Changed += _ => Ran.Add(HostAccess.Current?.Info.Id ?? "kiln");

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static OverrideResult Claim(string target)
    {
        var held = new object();
        var result = Overrides.Claim(target, () => GC.KeepAlive(held), () => GC.KeepAlive(held));
        GC.KeepAlive(result);
        return result;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static ConfigFile Settings() => Config.Register<LateConfigSettings>();

    public static void Late(ConfigFile file)
    {
        Watch(file);
        Claim("late:claim");
    }
}

public sealed class ConfigOverridesLateCallTests : KilnTest
{
    private readonly List<AssemblyLoadContext> _loads = [];

    public ConfigOverridesLateCallTests()
    {
        ModAttribution.ForgetLogged();
        Overrides.ResetForTests();
    }

    public override void Dispose()
    {
        ModAttribution.ForgetLogged();
        base.Dispose();
        Overrides.ResetForTests();
        foreach (var load in _loads) load.Unload();
    }

    private Type CodeOf(ModContext mod)
    {
        var load = new AssemblyLoadContext("lateconfig-" + mod.Info.Id, isCollectible: true);
        _loads.Add(load);
        var code = load.LoadFromAssemblyPath(typeof(LateConfigCode).Assembly.Location);
        ModContext.Remember(code, mod);
        return code.GetType(typeof(LateConfigCode).FullName!)!;
    }

    private static object? Call(Type code, string method, params object?[] args) =>
        code.GetMethod(method)!.Invoke(null, BindingFlags.DoNotWrapExceptions, null, args, null);

    private static void OnWorker(Action body)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { body(); }
            catch (Exception e) { error = e; }
        }) { IsBackground = true };
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        if (error is not null) throw new AggregateException(error);
    }

    private static void UnderFlowOf(ModContext mod, Action body)
    {
        var flow = ModAttribution.Enter(mod);
        try { OnWorker(body); }
        finally { ModAttribution.Restore(flow); }
    }

    private static string Claims() => string.Join(",", Overrides.Active.Select(c => $"{c.Mod}:{c.Target}"));

    // ---- ConfigFile.Changed ----

    [Fact]
    public void A_config_handler_added_after_the_unload_is_not_kept()
    {
        var owner = NewMod("cfgowner");
        var file = As(owner, () => Config.Register<LateConfigSettings>());
        var mod = NewMod("cfggone");
        var ran = 0;
        LateCalls.LateCall(mod, () => file.Changed += _ => ran++, () => file.ChangedHandlers);
        Assert.Equal(0, file.ChangedHandlers);
        As(owner, () => file.Set("count", 5));
        Assert.Equal(0, ran);
        Assert.Single(Backend.Lines, l => l.Contains("cfggone: ConfigFile.Changed was called after the mod unloaded, so it did nothing"));
        // the retired instance still gets 33.23's checks first
        file.RegistryInputOnly = true;
        try { Assert.Throws<RegistryContextException>(() => As(mod, () => file.Changed += _ => { })); }
        finally { file.RegistryInputOnly = false; }
        // a handler of a loaded mod goes at its unload, one of Kiln's stays
        var live = NewMod("cfglive");
        As(live, () => file.Changed += _ => ran += 10);
        file.Changed += _ => ran += 100;
        live.Retire();
        Assert.Equal(1, file.ChangedHandlers);
        As(owner, () => file.Set("count", 6));
        Assert.Equal(100, ran);
    }

    [Fact]
    public void A_config_handler_from_a_loaded_mods_own_thread_is_the_mods()
    {
        var owner = NewMod("cfgown");
        var file = As(owner, () => Config.Register<LateConfigSettings>());
        var other = NewMod("cfgother");
        var code = CodeOf(other);
        Backend.TickThread = false;
        string? ranAs = null;
        UnderFlowOf(other, () => file.Changed += _ => ranAs = HostAccess.Current?.Info.Id);
        OnWorker(() => Call(code, nameof(LateConfigCode.Watch), file));  // a thread that carries nothing: its code says it
        Backend.TickThread = true;
        As(owner, () => file.Set("count", 5));
        Assert.Equal("cfgother", ranAs);
        Assert.Equal("cfgother", (string)Call(code, nameof(LateConfigCode.Seen))!);
        other.Retire();
        Assert.Equal(0, file.ChangedHandlers);
    }

    // Another mod's handler (a library's, say) on a mod's config: the library stays loaded, the config's mod can still go. In
    // 0.2.0-dev.33.23 a handler from the library's own thread kept nothing; one added in its callback kept the config's mod.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Another_mods_handler_does_not_keep_the_mod_whose_config_it_watches(bool inItsCallback)
    {
        var library = NewMod("cfglibrary");
        var left = ConfigOfAModThatGoes(library, inItsCallback);
        Assert.True(LateCalls.Collected(left));
        library.Retire();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference[] ConfigOfAModThatGoes(ModContext library, bool inItsCallback)
    {
        var mod = HostAccess.CreateContext(new ModInfo("cfgwatched", "cfgwatched", "1", Root), 902, Root);
        var load = new AssemblyLoadContext("lateconfig-watched", isCollectible: true);
        var code = load.LoadFromAssemblyPath(typeof(LateConfigCode).Assembly.Location);
        ModContext.Remember(code, mod);
        var file = (ConfigFile)As(mod, () => Call(code.GetType(typeof(LateConfigCode).FullName!)!, nameof(LateConfigCode.Settings)))!;
        void Watch() => file.Changed += static _ => { };
        if (inItsCallback) As(library, Watch);
        else
        {
            Backend.TickThread = false;
            UnderFlowOf(library, Watch);
            Backend.TickThread = true;
        }
        Assert.Equal(1, file.ChangedHandlers);
        mod.Retire();
        load.Unload();
        return [new WeakReference(load), new WeakReference(mod)];
    }

    // ---- Overrides ----

    [Fact]
    public void A_claim_after_the_unload_holds_nothing_and_does_not_throw()
    {
        var mod = NewMod("claimgone");
        var applied = 0;
        var answers = new List<OverrideResult>();
        // on the tick and on a worker, no mod on the thread
        foreach (var tick in new[] { true, false })
        {
            Backend.TickThread = tick;
            LateCalls.LateCall(mod, () =>
            {
                var r = Overrides.Claim("gone:thing", () => applied++, () => applied--);
                lock (answers) answers.Add(r);
                Assert.False(Overrides.Release("gone:thing"));
                Assert.Equal(0, Overrides.RestoreAll());
            }, Claims, LateCallShapes.NullUnderFlow);
        }
        Assert.Equal(2, answers.Count);
        Assert.All(answers, r => Assert.Equal(OverrideStatus.Unavailable, r.Status));
        Assert.All(answers, r => Assert.Contains("has unloaded", r.Message));
        Assert.Equal(0, applied);
        Assert.Single(Backend.Lines, l => l.Contains("claimgone: Overrides.Claim was called after the mod unloaded, so it did nothing"));
        // the retired instance on the thread: 33.23's throw
        LateCalls.LateCall(mod, () => Overrides.Claim("gone:thing", () => applied++, () => applied--), Claims,
            LateCallShapes.OnTick | LateCallShapes.DeadOnWorker, LateCalls.IsUnloadingRefusal);
        Backend.TickThread = true;
        Assert.True(As(NewMod("claimnext"), () => Overrides.Claim("gone:thing", () => { }, () => { })).Ok);  // free for the next
    }

    [Fact]
    public void A_late_release_does_not_take_Kilns_own_claim()
    {
        var mod = NewMod("releasegone");
        mod.Retire();
        var restored = 0;
        Assert.True(Overrides.Claim("kiln:thing", () => { }, () => restored++).Ok);  // on the tick with no mod: Kiln's
        UnderFlowOf(mod, () =>
        {
            Assert.False(Overrides.Release("kiln:thing"));
            Assert.Equal(0, Overrides.RestoreAll());
        });
        Assert.Equal(0, restored);
        Assert.Equal("kiln", Overrides.HolderOf("kiln:thing"));
    }

    [Fact]
    public void A_loaded_mods_claim_belongs_to_it_on_the_tick_and_is_refused_on_a_thread_where_no_mod_runs()
    {
        var mod = NewMod("claimlive");
        var code = CodeOf(mod);
        // the tick, with no mod named there: the code says whose it is, so the unload gives it back
        Assert.True(((OverrideResult)Call(code, nameof(LateConfigCode.Claim), "live:tick")!).Ok);
        Assert.Equal("claimlive", Overrides.HolderOf("live:tick"));
        // its own thread: 33.23's documented refusal
        Backend.TickThread = false;
        UnderFlowOf(mod, () => Assert.Contains("background thread",
            Assert.Throws<InvalidOperationException>(() => Overrides.Claim("live:thread", () => { }, () => { })).Message));
        OnWorker(() => Assert.Throws<InvalidOperationException>(() => Call(code, nameof(LateConfigCode.Claim), "live:thread")));
        Backend.TickThread = true;
        mod.Retire();
        Assert.Equal("", Claims());
    }

    [Fact]
    public void Late_calls_to_both_leave_nothing_of_the_mod_behind()
    {
        var owner = NewMod("cfgkeeps");
        var file = As(owner, () => Config.Register<LateConfigSettings>());
        var left = LateCalls.FromModCode(() => HostAccess.CreateContext(new ModInfo("cfgcollect", "cfgcollect", "1", Root), 901, Root),
            typeof(LateConfigCode), nameof(LateConfigCode.Late), LateCallShapes.NullUnderFlow, file);
        Assert.True(LateCalls.Collected(left));
    }
}
