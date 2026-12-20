// SPDX-License-Identifier: MIT
// Whose config a registration is (Config.Registrant): the mod whose code calls Register, not just the mod Kiln runs on the thread.
// A callback the framework runs (a CancellationToken's) does not switch ModContext.CurrentMod: one mod's callback, run inside
// another mod's OnBoot, OnLoad or registry frame, still finds that other mod named there. Its Register is its own mod's: in a
// boot author's OnBoot a read that is kept nowhere, on the tick a registration of its own, in a registry frame its own read-only
// input. The running mod's own registration of the same name stands. Every fixture frame is kept (NoOptimization), so Register's
// caller is the fixture's code, loaded once per mod as Kiln.Host loads and binds a mod's.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.Loader;
using Xunit;

#pragma warning disable KILNX031  // RegistryContext: a registry frame

namespace Kiln.Api.Tests;

public sealed class ConfigOwnerSettings
{
    public int Count { get; set; } = 1;
}

/// <summary>A mod's code: loaded again into a test load context of each mod.</summary>
public static class ConfigOwnerWork
{
    /// <summary>The earlier mod leaves a callback on a token another mod cancels later.</summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    public static void LeaveCallback(CancellationToken token, string name, StrongBox<ConfigFile?> got)
    {
        token.Register(() => got.Value = Config.Register<ConfigOwnerSettings>(name: name));
    }

    /// <summary>As <see cref="LeaveCallback"/>, for a per-world config.</summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    public static void LeaveWorldCallback(CancellationToken token, string name, StrongBox<ConfigFile?> got)
    {
        token.Register(() => got.Value = Config.RegisterWorld<ConfigOwnerSettings>(name));
    }

    /// <summary>The later mod: cancels the token (the earlier mod's callback runs here, inside this call), then registers its own
    /// config of the same name.</summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    public static ConfigFile CancelThenRegister(CancellationTokenSource source, string name)
    {
        source.Cancel();
        var own = Config.Register<ConfigOwnerSettings>(name: name);
        return own;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    public static ConfigFile Register(string name)
    {
        var own = Config.Register<ConfigOwnerSettings>(name: name);
        return own;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    public static ConfigFile CancelThenRegisterWorld(CancellationTokenSource source, string name)
    {
        source.Cancel();
        var own = Config.RegisterWorld<ConfigOwnerSettings>(name);
        return own;
    }
}

/// <summary>A mod that asks for its per-world config (Mod.WorldConfig).</summary>
public sealed class ConfigOwnerMod : Mod
{
    public ConfigFile World() => WorldConfig<ConfigOwnerSettings>("own");
}

public sealed class ConfigOwnerTests : KilnTest
{
    private readonly List<AssemblyLoadContext> _loads = [];
    private readonly CancellationTokenSource _source = new();
    private readonly StrongBox<ConfigFile?> _got = new();

    public override void Dispose()
    {
        base.Dispose();  // retires the mods and forgets every config (they hold the fixture's types) first
        _source.Dispose();
        foreach (var load in _loads) load.Unload();
    }

    private string FilePath(string id) => Path.Combine(Root, "config", id + ".json");

    /// <summary>The fixture's code in a load context of <paramref name="mod"/>'s, bound as Kiln.Host binds a mod's code.</summary>
    private Type CodeOf(ModContext mod)
    {
        var load = new AssemblyLoadContext("config-owner-" + mod.Info.Id, isCollectible: true);
        _loads.Add(load);
        var code = load.LoadFromAssemblyPath(typeof(ConfigOwnerWork).Assembly.Location);
        ModContext.Remember(code, mod);
        return code.GetType(typeof(ConfigOwnerWork).FullName!)!;
    }

    private static object? Call(Type code, string method, params object?[] args)
    {
        try
        {
            return code.GetMethod(method)!.Invoke(null, args);
        }
        catch (TargetInvocationException e) when (e.InnerException is { } inner)
        {
            ExceptionDispatchInfo.Capture(inner).Throw();
            throw;
        }
    }

    // As Kiln.Host's RunBootAuthor: the author's context is current, its frame open, the thread is not the tick thread.
    private T InBoot<T>(ModContext author, Func<T> body)
    {
        var frame = new BootContext(author.Info.Id, 1, BootRoles.DedicatedServer, new UnavailableGameData());
        BootFrame.Current = frame;
        Backend.TickThread = false;
        try
        {
            return As(author, body);
        }
        finally
        {
            frame.Open = false;
            BootFrame.Current = null;
            Backend.TickThread = true;
            author.EndBoot();
        }
    }

    [Fact]
    public void An_earlier_boot_authors_callback_in_a_later_authors_OnBoot_reads_its_own_config_and_keeps_nothing()
    {
        var earlier = NewMod("earlier");
        var later = NewMod("later");
        var earlierCode = CodeOf(earlier);
        var laterCode = CodeOf(later);
        File.WriteAllText(FilePath("earlier-review"), "{ \"count\": 4 }\n");
        File.WriteAllText(FilePath("later-review"), "{ \"count\": 7 }\n");
        InBoot(earlier, () => Call(earlierCode, nameof(ConfigOwnerWork.LeaveCallback), _source.Token, "review", _got));
        Assert.Empty(Config.TakeBootValues("earlier"));  // Kiln.Host takes them as the earlier OnBoot returns: it read none

        var own = (ConfigFile)InBoot(later, () => Call(laterCode, nameof(ConfigOwnerWork.CancelThenRegister), _source, "review"))!;

        // the later author's registration is its own, and so is what Kiln.Host freezes with its files
        Assert.Equal("later-review", own.Id);
        Assert.Same(later, own.Owner);
        Assert.Equal(7, own.Get("count"));
        Assert.Equal("later-review", Assert.Single(Config.TakeBootValues("later")).Id);
        // the earlier mod's callback read the earlier mod's config, and nothing of that read is kept: its OnBoot had returned
        var read = Assert.IsAssignableFrom<ConfigFile>(_got.Value);
        Assert.Equal("earlier-review", read.Id);
        Assert.Same(earlier, read.Owner);
        Assert.Equal(4, read.Get("count"));
        Assert.Empty(Config.TakeBootValues("earlier"));
        Assert.True(Backend.Logged("boot: earlier: config earlier-review: Config.Register ran in later's OnBoot"), string.Join("\n", Backend.Lines));
        Assert.Equal("{ \"count\": 4 }\n", File.ReadAllText(FilePath("earlier-review")));  // nothing written in boot

        // the files change before the runtimes register: the later one takes over its OnBoot read (and says the file changed
        // since), the earlier one has no read to take over and reads its file as a mod with no OnBoot read does
        File.WriteAllText(FilePath("earlier-review"), "{ \"count\": 15 }\n");
        File.WriteAllText(FilePath("later-review"), "{ \"count\": 18 }\n");
        var earlierRuntime = NewMod("earlier");
        var laterRuntime = NewMod("later");
        var earlierRuntimeCode = CodeOf(earlierRuntime);
        var laterRuntimeCode = CodeOf(laterRuntime);
        Assert.Equal(15, ((ConfigFile)As(earlierRuntime, () => Call(earlierRuntimeCode, nameof(ConfigOwnerWork.Register), "review"))!).Get("count"));
        Assert.Equal(18, ((ConfigFile)As(laterRuntime, () => Call(laterRuntimeCode, nameof(ConfigOwnerWork.Register), "review"))!).Get("count"));
        Assert.True(Backend.Logged($"config later-review: {FilePath("later-review")} changed after the mod's OnBoot read it"),
            string.Join("\n", Backend.Lines));
        Assert.False(Backend.Logged("config earlier-review: " + FilePath("earlier-review") + " changed after"), string.Join("\n", Backend.Lines));
    }

    [Fact]
    public void An_earlier_mods_callback_in_a_later_mods_OnLoad_registers_the_earlier_mods_config()
    {
        var earlier = NewMod("earlier");
        var later = NewMod("later");
        var earlierCode = CodeOf(earlier);
        var laterCode = CodeOf(later);
        As(earlier, () => Call(earlierCode, nameof(ConfigOwnerWork.LeaveCallback), _source.Token, "review", _got));

        var own = (ConfigFile)As(later, () => Call(laterCode, nameof(ConfigOwnerWork.CancelThenRegister), _source, "review"))!;

        Assert.Equal("later-review", own.Id);
        Assert.Same(later, own.Owner);
        var theirs = Assert.IsAssignableFrom<ConfigFile>(_got.Value);
        Assert.Equal("earlier-review", theirs.Id);
        Assert.Same(earlier, theirs.Owner);
        Assert.Same(theirs, Config.Find("earlier-review"));
        Assert.Same(own, Config.Find("later-review"));
        Assert.True(File.Exists(FilePath("earlier-review")));
        // each goes away with its own mod
        later.Retire();
        Assert.Null(Config.Find("later-review"));
        Assert.Same(theirs, Config.Find("earlier-review"));
    }

    [Fact]
    public void A_retired_mods_callback_is_refused_as_any_call_of_an_unloading_mod()
    {
        var earlier = NewMod("earlier");
        var later = NewMod("later");
        var earlierCode = CodeOf(earlier);
        var laterCode = CodeOf(later);
        As(earlier, () => Call(earlierCode, nameof(ConfigOwnerWork.LeaveCallback), _source.Token, "review", _got));
        earlier.Retire();

        var e = Assert.Throws<AggregateException>(() => As(later, () => _source.Cancel()));
        Assert.Equal("the mod is unloading", Assert.Single(e.InnerExceptions).Message);
        Assert.Null(_got.Value);
        Assert.Empty(Config.All);

        var own = (ConfigFile)As(later, () => Call(laterCode, nameof(ConfigOwnerWork.Register), "review"))!;
        Assert.Equal("later-review", own.Id);
        Assert.Same(later, own.Owner);
    }

    [Fact]
    public void An_earlier_mods_callback_in_a_later_mods_registry_frame_gets_the_earlier_mods_own_input()
    {
        var earlier = NewMod("earlier");
        var later = NewMod("later");
        var earlierCode = CodeOf(earlier);
        var laterCode = CodeOf(later);
        File.WriteAllText(FilePath("earlier-review"), "{ \"count\": 4 }\n");
        As(earlier, () => Call(earlierCode, nameof(ConfigOwnerWork.LeaveCallback), _source.Token, "review", _got));

        var frame = new RegistryContext(later, RegistryEntryPoint.GameStart, RegistryPhase.Alter, null, "test-code",
            (_, _, _) => "null", (_, _) => []);
        ConfigFile own;
        using (frame.Enter())
            own = (ConfigFile)Call(laterCode, nameof(ConfigOwnerWork.CancelThenRegister), _source, "review")!;
        frame.Close();

        Assert.Equal("later-review", own.Id);
        Assert.Same(later, own.Owner);
        var theirs = Assert.IsAssignableFrom<ConfigFile>(_got.Value);
        Assert.Equal("earlier-review", theirs.Id);
        Assert.Same(earlier, theirs.Owner);
        Assert.Equal(4, theirs.Get("count"));
        Assert.True(theirs.RegistryInputOnly);
        Assert.Empty(Config.All);  // registry inputs never join the live registry
    }

    [Fact]
    public void RegisterWorld_is_the_calling_mods_too()
    {
        var earlier = NewMod("earlier");
        var later = NewMod("later");
        var earlierCode = CodeOf(earlier);
        var laterCode = CodeOf(later);
        As(earlier, () => Call(earlierCode, nameof(ConfigOwnerWork.LeaveWorldCallback), _source.Token, "review", _got));

        var own = (ConfigFile)As(later, () => Call(laterCode, nameof(ConfigOwnerWork.CancelThenRegisterWorld), _source, "review"))!;

        Assert.Equal("later-review-world", own.Id);
        Assert.Same(later, own.Owner);
        var theirs = Assert.IsAssignableFrom<ConfigFile>(_got.Value);
        Assert.Equal("earlier-review-world", theirs.Id);
        Assert.Same(earlier, theirs.Owner);
    }

    [Fact]
    public void A_later_mods_registry_frame_reads_the_earlier_mods_own_per_world_input()
    {
        var earlier = NewMod("earlier");
        var later = NewMod("later");
        var earlierCode = CodeOf(earlier);
        var laterCode = CodeOf(later);
        var world = Path.Combine(Root, "data", "worlds", "w1");
        Directory.CreateDirectory(Path.Combine(world, "config"));
        File.WriteAllText(Path.Combine(world, "config", "earlier-review-world.json"), "{ \"count\": 4 }\n");
        File.WriteAllText(Path.Combine(world, "config", "later-review-world.json"), "{ \"count\": 7 }\n");
        var previous = WorldConfigs.DirectoryProvider;
        WorldConfigs.DirectoryProvider = () => world;
        try
        {
            As(earlier, () => Call(earlierCode, nameof(ConfigOwnerWork.LeaveWorldCallback), _source.Token, "review", _got));
            var instance = new ConfigOwnerMod();
            HostAccess.Bind(instance, earlier);

            var frame = new RegistryContext(later, RegistryEntryPoint.WorldLoad, RegistryPhase.Alter,
                new RegistryWorld(1, WorldKind.Server, "w1"), "test-code", (_, _, _) => "null", (_, _) => []);
            ConfigFile own, viaMod;
            using (frame.Enter())
            {
                own = (ConfigFile)Call(laterCode, nameof(ConfigOwnerWork.CancelThenRegisterWorld), _source, "review")!;
                viaMod = instance.World();  // the earlier mod's own instance, asked inside the later mod's frame
            }
            frame.Close();

            Assert.Equal("later-review-world", own.Id);
            Assert.Same(later, own.Owner);
            Assert.Equal(7, own.Get("count"));
            var theirs = Assert.IsAssignableFrom<ConfigFile>(_got.Value);
            Assert.Equal("earlier-review-world", theirs.Id);
            Assert.Same(earlier, theirs.Owner);
            Assert.Equal(4, theirs.Get("count"));
            Assert.Equal("earlier-own-world", viaMod.Id);
            Assert.Same(earlier, viaMod.Owner);
        }
        finally
        {
            WorldConfigs.DirectoryProvider = previous;
        }
    }

    [Fact]
    public void Code_of_an_assembly_its_mod_exports_registers_for_the_mod_that_calls_it_as_before()
    {
        // kiln.mod.json "exports": dependents call the provider's API directly, with no Kiln entry of the provider's
        var provider = HostAccess.CreateContext(new ModInfo("provider", "provider", "1.0.0", Path.Combine(Root, "mods", "provider"))
        {
            Exports = [Path.GetFileName(typeof(ConfigOwnerWork).Assembly.Location)],
        }, 1UL << 40, Path.Combine(Root, "data", "provider"));
        try
        {
            var dependent = NewMod("dependent");
            var api = CodeOf(provider);
            var cfg = (ConfigFile)As(dependent, () => Call(api, nameof(ConfigOwnerWork.Register), "shared"))!;
            Assert.Equal("dependent-shared", cfg.Id);
            Assert.Same(dependent, cfg.Owner);
        }
        finally
        {
            provider.Retire();
        }
    }

    [Fact]
    public void Kiln_code_registers_for_the_mod_it_runs_as_before()
    {
        // the test's own code is Kiln's load context, as Kiln's services are: the mod named on the thread, or none
        var mod = NewMod("running");
        Assert.Same(mod, As(mod, () => Config.Register<ConfigOwnerSettings>(name: "kiln")).Owner);
        var none = As(null, () => Config.Register<ConfigOwnerSettings>(name: "nobody"));
        Assert.Null(none.Owner);
        Assert.Equal("nobody", none.Id);
    }
}
