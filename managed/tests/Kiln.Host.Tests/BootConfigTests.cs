// SPDX-License-Identifier: MIT
// A boot mod's setting in OnBoot, through Kiln.Host's own boot author (RunBootAuthor): the mod reads its config in OnBoot and stages a
// definition with the value, and its runtime registration of the same config sees the same value. The mod is this test assembly,
// loaded by the author into its own collectible context, so the author's AltarBootSettings is another type than the one the test's
// "runtime" registers, as on a server (the author's assembly is unloaded after OnBoot).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Kiln.Host;
using Xunit;

namespace Kiln.Host.Tests;

public sealed class AltarBootSettings
{
    [Comment("Flame altars per flame level.")]
    [Range(1, 100)]
    public int Altars { get; set; } = 3;
}

/// <summary>The boot mod: "the number is a setting".</summary>
public sealed class AltarBootMod : Kiln.Mod
{
    public override void OnBoot(BootContext boot)
    {
        var altars = Config.Register<AltarBootSettings>().Value.Altars;
        var staged = BootDefinitions.For(boot).Define("altars", new StatusBlock { Name = "Altars", Seconds = altars });
        if (!staged.Ok) throw new InvalidOperationException(staged.Reason);
    }
}

/// <summary>What the two boot mods below share across their load contexts (process-wide data of framework types only).</summary>
public static class LeftCallback
{
    public const string Source = "kiln.tests.boot-config.source", Got = "kiln.tests.boot-config.got";

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    public static void Leave(bool world)
    {
        var source = (CancellationTokenSource)AppDomain.CurrentDomain.GetData(Source)!;
        source.Token.Register(() =>
        {
            ConfigFile got = world ? Config.RegisterWorld<AltarBootSettings>() : Config.Register<AltarBootSettings>();
            AppDomain.CurrentDomain.SetData(Got, got);
        });
    }
}

/// <summary>A boot mod whose OnBoot leaves a callback with the framework; it registers the mod's config when another mod's code
/// cancels the token.</summary>
public sealed class LeavingBootMod : Kiln.Mod
{
    public override void OnBoot(BootContext boot) => LeftCallback.Leave(world: false);
}

/// <summary>As <see cref="LeavingBootMod"/>, for a per-world config.</summary>
public sealed class LeavingWorldBootMod : Kiln.Mod
{
    public override void OnBoot(BootContext boot) => LeftCallback.Leave(world: true);
}

/// <summary>A boot mod whose OnBoot cancels that token, then registers its own config.</summary>
public sealed class CancellingBootMod : Kiln.Mod
{
    public override void OnBoot(BootContext boot)
    {
        ((CancellationTokenSource)AppDomain.CurrentDomain.GetData(LeftCallback.Source)!).Cancel();
        var altars = Config.Register<AltarBootSettings>().Value.Altars;
        if (altars != 7) throw new InvalidOperationException($"the later mod read {altars}");
    }
}

[Collection("boot generation")]
public sealed class BootConfigTests : ModsFixture
{
    private const string Manifest = """
        { "id": "more-altars", "name": "More Altars", "version": "1.0.0", "apiVersion": "0.2", "side": "server", "boot": true,
          "entryAssembly": "Kiln.Host.Tests.dll", "entryType": "Kiln.Host.Tests.AltarBootMod" }
        """;

    [Fact]
    public void A_boot_mod_reads_its_setting_in_OnBoot_stages_with_it_and_its_runtime_sees_the_same_value()
    {
        var root = KilnPaths.Root;
        KilnPaths.Root = Root;
        KilnPaths.Config = null!;
        try
        {
            Config.Reset();
            var dir = WriteManifest("more-altars", Manifest);
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Kiln.Host.Tests.dll"), Path.Combine(dir, "Kiln.Host.Tests.dll"));
            var file = Path.Combine(Root, "config", "more-altars.json");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "{ \"altars\": 7 }\n");

            var host = new FakeHost();
            using var mods = NewManager(host);
            var boot = new BootContext("more-altars", 1, BootRoles.DedicatedServer, new UnavailableGameData());
            Assert.True(mods.RunBootAuthor(Kiln.Host.Manifest.Read(dir), dir, 77, boot, out var why), why);
            var staged = Assert.Single(boot.Staged);
            Assert.Equal("altars", staged.Key);
            Assert.Equal(7, (int?)JsonNode.Parse(staged.Json)?["seconds"]);  // staged with the file's value, not the default 3
            Assert.Equal("{ \"altars\": 7 }\n", File.ReadAllText(file));      // OnBoot wrote nothing

            // the runtime instance (its OnLoad, on the tick thread) registers the same config with its own type
            var runtime = HostAccess.CreateContext(new ModInfo("more-altars", "More Altars", "1.0.0", dir), 78, Path.Combine(DataDir, "more-altars"));
            HostAccess.Current = runtime;
            ModConfig<AltarBootSettings> cfg;
            try
            {
                cfg = Config.Register<AltarBootSettings>();
            }
            finally
            {
                HostAccess.Current = null;
            }
            Assert.Equal(7, cfg.Value.Altars);
            Assert.Contains("\"altars\": 7", File.ReadAllText(file));  // written now, in its canonical form
            runtime.Retire();
        }
        finally
        {
            Config.Reset();
            KilnPaths.Root = root;
            KilnPaths.Config = null!;
        }
    }

    // ---- a callback an OnBoot left behind ----

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int Collecting(KilnBootCommitResultV1* result)
    { result->Status = BootPhase.StatusCollecting; result->Generation = 1; return KilnAbi.Ok; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int Begin(ulong owner, KilnStr id, uint roles, ulong* generation) { *generation = 1; return KilnAbi.Ok; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Finish(ulong owner, ulong generation, uint accept) => KilnAbi.Ok;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int Accept(ulong owner, ulong gen, KilnStr kind, KilnStr key, KilnStr json, KilnBootStageResultV1* result)
    { result->Ok = 1; return KilnAbi.Ok; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int Publish(ulong owner, ulong gen, KilnBootCommitResultV1* result)
    { result->Status = BootPhase.StatusPublished; result->Generation = 1; return KilnAbi.Ok; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OwnerState(KilnStr id, KilnBootOwnerStateV1* result) { result->State = (uint)BootModState.Committed; return KilnAbi.Ok; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int NoIssues(ulong gen, KilnBootIssueV1* issues, uint capacity, uint stride, uint* required) { *required = 0; return KilnAbi.Ok; }

    private static string CodeManifest(string id, Type mod) => $$"""
        { "id": "{{id}}", "name": "{{id}}", "version": "1.0.0", "apiVersion": "0.2", "side": "server", "boot": true,
          "entryAssembly": "Kiln.Host.Tests.dll", "entryType": "{{mod.FullName}}" }
        """;

    private string WriteCodeMod(string id, Type mod)
    {
        var dir = WriteManifest(id, CodeManifest(id, mod));
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Kiln.Host.Tests.dll"), Path.Combine(dir, "Kiln.Host.Tests.dll"));
        return dir;
    }

    // kiln.boot's table; never freed, as the core's: BootState reads it after the phase
    private static readonly unsafe KilnBootApi* Table = NewTable();

    private static unsafe KilnBootApi* NewTable()
    {
        var table = (KilnBootApi*)NativeMemory.AllocZeroed((nuint)sizeof(KilnBootApi));
        *table = new KilnBootApi { Size = (uint)sizeof(KilnBootApi), Version = 1, Status = &Collecting, BeginOwner = &Begin, FinishOwner = &Finish,
            Stage = &Accept, Commit = &Publish, OwnerState = &OwnerState, Issues = &NoIssues };
        return table;
    }

    /// <summary>Runs the boot phase over the mods installed so far, as a start does.</summary>
    private static unsafe void RunBootPhase(FakeHost host, ModManager mods) => BootPhase.Run((_, _) => (nint)Table, 1, mods, host.Log);

    private void WithLeftCallback(Action<CancellationTokenSource> body)
    {
        var root = KilnPaths.Root;
        KilnPaths.Root = Root;
        KilnPaths.Config = null!;
        Config.Reset();
        Directory.CreateDirectory(Path.Combine(Root, "config"));
        using var source = new CancellationTokenSource();
        AppDomain.CurrentDomain.SetData(LeftCallback.Source, source);
        Capabilities.Report("mods.boot", CapabilityState.Available, CapabilityReason.None);
        try
        {
            body(source);
        }
        finally
        {
            AppDomain.CurrentDomain.SetData(LeftCallback.Source, null);
            AppDomain.CurrentDomain.SetData(LeftCallback.Got, null);
            Capabilities.Reset();
            BootGeneration.Record(0, [], new Dictionary<string, IReadOnlyList<BootStaged>>());
            Config.Reset();
            KilnPaths.Root = root;
            KilnPaths.Config = null!;
        }
    }

    [Fact]
    public void A_callback_an_earlier_OnBoot_left_logs_under_its_mods_name_when_it_registers_in_a_later_OnBoot() => WithLeftCallback(source =>
    {
        WriteCodeMod("a-earlier", typeof(LeavingBootMod));
        WriteCodeMod("b-later", typeof(CancellingBootMod));
        File.WriteAllText(Path.Combine(Root, "config", "a-earlier.json"), "{ \"altars\": 400 }\n");  // out of range: the read warns too
        File.WriteAllText(Path.Combine(Root, "config", "b-later.json"), "{ \"altars\": 7 }\n");
        var host = new FakeHost();
        using var mods = NewManager(host);

        RunBootPhase(host, mods);

        Assert.True(source.IsCancellationRequested, host.Dump());
        Assert.Equal(BootModState.Committed, Mods.BootState("b-later").State);
        var got = Assert.IsAssignableFrom<ConfigFile>(AppDomain.CurrentDomain.GetData(LeftCallback.Got));
        Assert.Equal("a-earlier", got.Id);
        Assert.Equal(100, got.Get("altars"));
        // its boot owner is revoked by now, and the core tags a revoked owner's line "(revoked)": the lines are Kiln's, with the mod's id
        var tagged = string.Join("\n", host.Tagged);
        Assert.DoesNotContain("[(revoked)]", tagged);
        Assert.Contains("[kiln] boot: a-earlier: config a-earlier: Config.Register ran in b-later's OnBoot", tagged);
        Assert.Contains(host.Tagged, l => l.StartsWith("[kiln] boot: a-earlier: config a-earlier: \"altars\" = 400", StringComparison.Ordinal));
    });

    [Fact]
    public void A_callback_an_OnBoot_left_takes_no_config_from_the_mods_runtime_when_it_runs_on_the_tick() => WithLeftCallback(source =>
    {
        var dir = WriteCodeMod("a-earlier", typeof(LeavingBootMod));
        File.WriteAllText(Path.Combine(Root, "config", "a-earlier.json"), "{ \"altars\": 5 }\n");
        var host = new FakeHost();
        using var mods = NewManager(host);
        RunBootPhase(host, mods);

        // another mod's OnLoad runs the callback; then the mod's own runtime loads
        var other = HostAccess.CreateContext(new ModInfo("other", "Other", "1.0.0", dir), host.OwnerCreate("other"), Path.Combine(DataDir, "other"));
        var runtime = HostAccess.CreateContext(new ModInfo("a-earlier", "Earlier", "1.0.0", dir), host.OwnerCreate("a-earlier"), Path.Combine(DataDir, "a-earlier"));
        try
        {
            HostAccess.Current = other;
            source.Cancel();
            Assert.Equal(5, Assert.IsAssignableFrom<ConfigFile>(AppDomain.CurrentDomain.GetData(LeftCallback.Got)).Get("altars"));
            Assert.Empty(Config.All);  // the boot instance is gone: nothing would ever unregister its config
            Assert.Contains(host.Tagged, l => l.StartsWith("[kiln] boot: a-earlier: config a-earlier: Config.Register ran on the tick thread", StringComparison.Ordinal));
            HostAccess.Current = runtime;
            var cfg = Config.Register<AltarBootSettings>();
            Assert.Same(runtime, cfg.Owner);
            Assert.Equal(5, cfg.Value.Altars);
        }
        finally
        {
            HostAccess.Current = null;
            runtime.Retire();
            other.Retire();
        }
    });

    [Fact]
    public void A_callback_an_OnBoot_left_cannot_register_a_per_world_config_on_the_tick() => WithLeftCallback(source =>
    {
        WriteCodeMod("a-earlier", typeof(LeavingWorldBootMod));
        var host = new FakeHost();
        using var mods = NewManager(host);
        RunBootPhase(host, mods);

        var e = Assert.Throws<AggregateException>(source.Cancel);
        Assert.Equal(Game.NotInBoot("Config.RegisterWorld"), Assert.Single(e.InnerExceptions).Message);
        Assert.Empty(Config.All);
    });
}
