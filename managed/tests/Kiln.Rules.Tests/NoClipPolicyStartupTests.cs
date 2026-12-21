// SPDX-License-Identifier: MIT
extern alias rulesapi;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Rules.Tests;

/// <summary>
/// Regression for issue #37: a world with /noclip but no mod that ever called Rules.Apply. NoClip's own entry points
/// must load the server's rules.json before they read allowNoClip, and follow the file's changes after that.
/// </summary>
public sealed class NoClipPolicyStartupTests
{
    // Rules starts once, and the harness changes more than Backend.Current (service tables, config, ticks).
    // Give each entry point fresh Kiln assemblies, leaving the other unit tests' state alone in every xunit order.
    private sealed class StartupContext() : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName name) => name.Name!.StartsWith("Kiln.", StringComparison.Ordinal)
            ? LoadFromAssemblyPath(Path.Combine(Path.GetDirectoryName(typeof(NoClipPolicyStartupTests).Assembly.Location)!, name.Name + ".dll"))
            : null;
    }

    private static void Isolated(string scenario, params object[] args)
    {
        var context = new StartupContext();
        try
        {
            var assembly = context.LoadFromAssemblyPath(typeof(NoClipPolicyStartupTests).Assembly.Location);
            assembly.GetType(typeof(NoClipPolicyStartupScenario).FullName!)!.GetMethod(scenario)!.Invoke(null, args);
        }
        catch (TargetInvocationException e)
        {
            Assert.Fail(e.InnerException!.ToString());
        }
        finally { context.Unload(); }
    }

    [Theory]
    [InlineData(false)] // existing notifying API
    [InlineData(true)] // SetQuietly
    public void ToggleNotificationsPreserveResultsAndSafetyNotices(bool quiet) =>
        Isolated(nameof(NoClipPolicyStartupScenario.Notifications), quiet);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NoClipReadsTheServersRulesJsonBeforeAnyRuleSetAndFollowsItsChanges(bool statusFirst) =>
        Isolated(nameof(NoClipPolicyStartupScenario.ReadsPolicy), statusFirst);

    // 33.24 (labs-3323-end card B): a mod read Rules.Policy at its first steps and got "allowCharacterFlight False, allowNoClip
    // False" for two minutes while rules.json allowed both; after one empty Rules.Apply it read True.
    [Theory]
    [InlineData(false)]  // first read on the tick thread
    [InlineData(true)]   // first read off it (a mod's task)
    public void PolicyReadsTheServersRulesJsonBeforeAnyRuleSet(bool offTickFirst) =>
        Isolated(nameof(NoClipPolicyStartupScenario.PolicyBeforeAnyRuleSet), offTickFirst);

    // 33.24 review: before rules.json is registered, a read off the tick reads the file; a draw callback asking every frame read it
    // every frame. It reads it at most once a second, which keeps "edits apply within a second".
    [Fact]
    public void PolicyOffTheTickReadsTheFileAtMostOnceASecond() =>
        Isolated(nameof(NoClipPolicyStartupScenario.PolicyOffTickReadsOnceASecond));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingOrMalformedPolicyDeniesNoClipAndCanBeRepaired(bool malformed) =>
        Isolated(nameof(NoClipPolicyStartupScenario.MissingOrMalformed), malformed);

    [Fact]
    public void PolicyAndCallbackBelongToKilnAndSurviveFullStartupAndWorldClosing() =>
        Isolated(nameof(NoClipPolicyStartupScenario.ModAndWorldLifetime));

    // dev.29: the game's build hooks install on first use. A rule set asks for building events only when it keeps builds
    // outside bases, and where they are not produced that one rule is not kept while every other rule still applies.
    [Fact]
    public void OnlyKeepBuildsOutsideBasesAsksForBuildingEventsAndTheirAbsenceBreaksNothing() =>
        Isolated(nameof(NoClipPolicyStartupScenario.BuildEventsOnDemand));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void JoinedClientStatusDoesNotReportItsLocalFileAsTheServerPolicy(bool localAllows) =>
        Isolated(nameof(NoClipPolicyStartupScenario.JoinedClient), localAllows);
}

// This type runs only in StartupContext; do not touch the harness in the default load context.
public static class NoClipPolicyStartupScenario
{

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int NoClipStatus(RulesNative.Status* status)
    {
        status->Hooks = RulesNative.HookNoClip | RulesNative.HookFlight;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int SetRules(uint player, RulesNative.Player* rules) => 0;

    public static unsafe void Notifications(bool quiet)
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        File.WriteAllText(Path.Combine(kiln.ConfigDirectory, "rules.json"), """{ "allowNoClip": true }""");
        kiln.Capabilities.Override(NoClip.Capability, true);
        var ada = kiln.Players.Join("Ada");
        kiln.Step(); // finish joining so Players.Find and Chat.Tell can reach Ada
        NoClipResult Toggle(EntityId player, bool on) => quiet
            ? NoClip.SetQuietly(player, on) : NoClip.Set(player, on);
        Assert.Throws<InvalidOperationException>(() => Toggle(ada.Entity, true));
        kiln.Run(() => Assert.Throws<ArgumentException>(() => Toggle(EntityId.None, true)));
        var refused = kiln.Run(() => Toggle(ada.Entity, true));
        Assert.Equal("client", refused.Reason);
        Assert.False(refused.Ok);
        Assert.Empty(ada.Chat);

        // Supply just the native rules hooks; the harness records real Chat.Tell delivery.
        var field = typeof(RulesNative).GetField("_t", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previous = field.GetValue(null);
        var table = new RulesNative.Table { GetStatus = &NoClipStatus, Set = &SetRules };
        try
        {
            field.SetValue(null, Pointer.Box(&table, field.FieldType));
            kiln.Run(() =>
            {
                RulesRuntime.TrackCharacter(ada.Entity, true);
                var on = Toggle(ada.Entity, true);
                Assert.Equal(new NoClipResult(true, true, null, "NoClip on for Ada."), on);
                Assert.True(rulesapi::Kiln.Rules.Of(ada.Entity).NoClip);
                Assert.Equal(quiet ? 0 : 1, ada.Chat.Count);
                if (!quiet) Assert.Contains("NoClip is on:", ada.Chat[0].Text);
                var off = Toggle(ada.Entity, false);
                Assert.Equal(new NoClipResult(true, false, null, "NoClip off for Ada."), off);
                Assert.False(rulesapi::Kiln.Rules.Of(ada.Entity).NoClip);
                Assert.Empty(rulesapi::Kiln.Rules.Active);
                Assert.Equal(quiet ? 0 : 2, ada.Chat.Count);
                if (!quiet) Assert.Contains("collision is back", ada.Chat[1].Text);

                // A silent activation must never silence any of Ended's safety paths.
                Assert.True(Toggle(ada.Entity, true).Ok);
                var before = ada.Chat.Count;
                NoClip.Ended(ada.Entity, NoClipEnd.Death, null);
                NoClip.Ended(ada.Entity, NoClipEnd.Teleport, null);
                NoClip.Ended(ada.Entity, NoClipEnd.Left, new WorldPosition(1, 2, 3));
                NoClip.Ended(ada.Entity, NoClipEnd.RuleEnded, new WorldPosition(1, 2, 3));
                Assert.Equal(before + 4, ada.Chat.Count);
                Assert.True(Toggle(ada.Entity, false).Ok);

                using var other = rulesapi::Kiln.Rules.Apply(ada.Entity, new PlayerRules { NoClip = true });
                Assert.True(Toggle(ada.Entity, true).Ok);
                var held = Toggle(ada.Entity, false);
                Assert.True(held.Ok);
                Assert.True(held.On);
                Assert.Equal("NoClip switch off for Ada, but another rule set keeps it on.", held.Message);
                Assert.True(other.Active);
            });

            // /noclip always uses the original notifying method, even after a silent API toggle.
            Assert.False(kiln.RunCommand(ada, "noclip on").Ok); // ordinary players still need permission
            var beforeCommand = ada.Chat.Count;
            Assert.True(kiln.RunCommand("noclip on Ada").Ok);
            Assert.Contains(ada.Chat.Skip(beforeCommand), line => line.Text.Contains("NoClip is on:"));
            beforeCommand = ada.Chat.Count;
            Assert.True(kiln.RunCommand("noclip off Ada").Ok);
            Assert.Contains(ada.Chat.Skip(beforeCommand), line => line.Text.Contains("collision is back"));
        }
        finally { field.SetValue(null, previous); }
    }

    private static string Said(CommandResult r) => string.Join("\n", r.Output.Append(r.Error ?? ""));

    public static void ReadsPolicy(bool statusFirst)
    {
        using var kiln = new KilnHarness();
        var path = Path.Combine(kiln.ConfigDirectory, "rules.json");
        File.WriteAllText(path, """{ "allowNoClip": true }""");
        // the harness has no collision hook: switched on, NoClip.Set goes on to the server's policy, and after that to
        // the player's game (Ada's has no Kiln: refused with reason "client", which is past the policy)
        kiln.Capabilities.Override(NoClip.Capability, true);
        var ada = kiln.Players.Join("Ada");

        Assert.Empty(rulesapi::Kiln.Rules.Active);
        Assert.Throws<InvalidOperationException>(() => NoClip.Set(ada.Entity, true));  // off the harness's tick thread
        Assert.Null(Config.Find("rules"));
        // No Rules.Apply anywhere: each entry point must load the policy on its own.
        if (statusFirst) Assert.Contains("rules.json allows it", Said(kiln.RunCommand("noclip status")));
        var on = kiln.Run(() => NoClip.Set(ada.Entity, true));
        Assert.True(on.Reason == "client", on.Message);
        Assert.Contains("rules.json allows it", Said(kiln.RunCommand("noclip status")));
        Assert.True(rulesapi::Kiln.Rules.Policy.AllowNoClip);
        Assert.Empty(rulesapi::Kiln.Rules.Active);
        var file = Assert.IsType<ModConfig<RulesPolicy>>(Config.Find("rules"));
        Assert.Equal(path, file.FilePath);
        Assert.Null(file.LastError);

        // The registration also installed the policy's Changed callback: the limits follow the file.
        File.WriteAllText(path, """{ "allowNoClip": false }""");
        kiln.Run(file.Reload);
        Assert.Equal("policy", kiln.Run(() => NoClip.Set(ada.Entity, true)).Reason);
        Assert.Contains("rules.json does not allow it", Said(kiln.RunCommand("noclip status")));

        File.WriteAllText(path, """{ "allowNoClip": true }""");
        kiln.Run(file.Reload);
        Assert.Equal("client", kiln.Run(() => NoClip.Set(ada.Entity, true)).Reason);
        Assert.Contains("rules.json allows it", Said(kiln.RunCommand("noclip status")));

        // Reading the policy starts no more of the rules runtime: no listener for building events, which can make
        // kiln.gameplay hook five of the game's building functions.
        Assert.False(Events.HasSubscribers<BuildEvent>());
    }

    public static void PolicyBeforeAnyRuleSet(bool offTickFirst)
    {
        using var kiln = new KilnHarness();
        var path = Path.Combine(kiln.ConfigDirectory, "rules.json");
        File.WriteAllText(path, """{ "allowCharacterFlight": true, "allowNoClip": true }""");
        Assert.Empty(rulesapi::Kiln.Rules.Active);
        if (offTickFirst)
        {
            // off the harness's tick thread: the file as it is now, nothing registered or written
            var now = rulesapi::Kiln.Rules.Policy;
            Assert.True(now.AllowCharacterFlight, "off the tick, before any rule set: allowCharacterFlight");
            Assert.True(now.AllowNoClip);
            Assert.Null(Config.Find("rules"));
        }
        // the first read on the tick registers rules.json, which is followed from then on
        var policy = kiln.Run(() => rulesapi::Kiln.Rules.Policy);
        Assert.True(policy.AllowCharacterFlight, "on the tick, before any rule set: allowCharacterFlight");
        Assert.True(policy.AllowNoClip);
        var file = Assert.IsType<ModConfig<RulesPolicy>>(Config.Find("rules"));
        Assert.Equal(path, file.FilePath);
        File.WriteAllText(path, """{ "allowCharacterFlight": false, "allowNoClip": true }""");
        kiln.Run(file.Reload);
        Assert.False(kiln.Run(() => rulesapi::Kiln.Rules.Policy.AllowCharacterFlight));
        Assert.False(rulesapi::Kiln.Rules.Policy.AllowCharacterFlight);  // off the tick too: the registered file's values
        // reading the policy starts no more of the rules runtime: no rule set, no listener for building events
        Assert.Empty(rulesapi::Kiln.Rules.Active);
        Assert.False(Events.HasSubscribers<BuildEvent>());
    }

    public static void PolicyOffTickReadsOnceASecond()
    {
        using var kiln = new KilnHarness();
        long now = 5000;
        RulesRuntime.PolicyClock = () => Interlocked.Read(ref now);
        var path = Path.Combine(kiln.ConfigDirectory, "rules.json");
        File.WriteAllText(path, """{ "allowCharacterFlight": true, "allowNoClip": true }""");
        Assert.True(rulesapi::Kiln.Rules.Policy.AllowCharacterFlight);
        // an edit within the second: the reads in it answer what the first read found, without reading the file again
        File.WriteAllText(path, """{ "allowCharacterFlight": false, "allowNoClip": true }""");
        Interlocked.Add(ref now, RulesRuntime.PolicyReadEvery - 1);
        for (var i = 0; i < 100; i++) Assert.True(rulesapi::Kiln.Rules.Policy.AllowCharacterFlight, "read again within the second");
        // a second after the read: the edit applies
        Interlocked.Add(ref now, 1);
        Assert.False(rulesapi::Kiln.Rules.Policy.AllowCharacterFlight, "the edit applies a second after the last read");
        Assert.Null(Config.Find("rules"));  // still nothing registered off the tick
        // the first read on the tick registers the file and answers its values from then on, everywhere
        File.WriteAllText(path, """{ "allowCharacterFlight": true, "allowNoClip": true }""");
        Assert.True(kiln.Run(() => rulesapi::Kiln.Rules.Policy.AllowCharacterFlight));
        Assert.True(rulesapi::Kiln.Rules.Policy.AllowCharacterFlight, "off the tick, the registered file's values (no older read)");
    }

    public static void MissingOrMalformed(bool malformed)
    {
        using var kiln = new KilnHarness();
        var path = Path.Combine(kiln.ConfigDirectory, "rules.json");
        if (malformed) File.WriteAllText(path, "{ invalid JSON");
        kiln.Capabilities.Override(NoClip.Capability, true);
        var ada = kiln.Players.Join("Ada");
        Assert.Equal("policy", kiln.Run(() => NoClip.Set(ada.Entity, true)).Reason);
        var file = Assert.IsType<ModConfig<RulesPolicy>>(Config.Find("rules"));
        Assert.Equal(malformed, file.LastError is not null);
        Assert.True(File.Exists(path));
        if (malformed) Assert.Equal("{ invalid JSON", File.ReadAllText(path));
        File.WriteAllText(path, """{ "allowNoClip": true }""");
        kiln.Run(file.Reload);
        Assert.Null(file.LastError);
        Assert.Equal("client", kiln.Run(() => NoClip.Set(ada.Entity, true)).Reason);
        Assert.False(Events.HasSubscribers<BuildEvent>());
    }

    public static void ModAndWorldLifetime()
    {
        using var kiln = new KilnHarness();
        var path = Path.Combine(kiln.ConfigDirectory, "rules.json");
        File.WriteAllText(path, """{ "allowNoClip": true }""");
        kiln.Capabilities.Override(NoClip.Capability, true);
        var ada = kiln.Players.Join("Ada");
        // Use the host's real mod context and retirement, without loading a test mod (which would start the world).
        var host = typeof(Game).Assembly.GetType("Kiln.HostAccess", throwOnError: true)!;
        var current = host.GetProperty("Current")!;
        var mod = host.GetMethod("CreateContext")!.Invoke(null,
            [new ModInfo("policy-caller", "Policy caller", "1.0.0", kiln.ModsDirectory), 0UL, kiln.DataDirectory]);
        kiln.Run(() =>
        {
            var outer = current.GetValue(null);
            current.SetValue(null, mod);
            try
            {
                Assert.Equal("client", NoClip.Set(ada.Entity, true).Reason);
                Assert.Same(mod, current.GetValue(null));
                Assert.False(Events.HasSubscribers<BuildEvent>());
                var file = Assert.IsType<ModConfig<RulesPolicy>>(Config.Find("rules"));
                Assert.Equal("kiln", file.ModId);
                using var set = rulesapi::Kiln.Rules.Apply(RuleScope.Everyone, new PlayerRules());
                Assert.Same(mod, current.GetValue(null));
                Assert.Equal("policy-caller", set.Owner);
                Assert.Same(file, Config.Find("rules"));
                Assert.Single(Config.All, f => f.Id == "rules");
                var handlers = (System.Collections.ICollection)typeof(ConfigFile)
                    .GetField("_handlers", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(file)!;
                Assert.Single(handlers.Cast<object>());
            }
            finally { current.SetValue(null, outer); }
            typeof(ModContext).GetMethod("Retire", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(mod, null);
            var policy = Assert.IsType<ModConfig<RulesPolicy>>(Config.Find("rules"));
            File.WriteAllText(path, """{ "allowNoClip": false }""");
            policy.Reload();
            Assert.False(RulesRuntime.Limits.AllowNoClip);
            using var personal = rulesapi::Kiln.Rules.Apply(ada.Entity, new PlayerRules());
            var stopping = (ServerStoppingEvent)Activator.CreateInstance(typeof(ServerStoppingEvent),
                BindingFlags.NonPublic | BindingFlags.Instance, null, [1UL, "world changed"], null)!;
            Events.Post(stopping);
            Assert.False(personal.Active);
            // The config is profile-wide, not per world: a second hosted world uses the same file and callback.
            Assert.Same(policy, Config.Find("rules"));
            File.WriteAllText(path, """{ "allowNoClip": true }""");
            policy.Reload();
            Assert.True(RulesRuntime.Limits.AllowNoClip);
            Assert.Equal("client", NoClip.Set(ada.Entity, true).Reason);
        });
    }

    public static void BuildEventsOnDemand()
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        var ada = kiln.Players.Join("Ada");
        kiln.Run(() =>
        {
            using var plain = rulesapi::Kiln.Rules.Apply(RuleScope.Everyone, new PlayerRules { FlyAnywhere = true });
            Assert.True(plain.Active);
        });
        kiln.Step(3);
        kiln.Run(() => Assert.False(Events.HasSubscribers<BuildEvent>()));
        kiln.Run(() =>
        {
            // The test kit produces no BuildEvent (gameplay.build unavailable): asking for it must not throw.
            using var keep = rulesapi::Kiln.Rules.Apply(ada.Entity, new PlayerRules { BuildOutsideBases = true, KeepBuildsOutsideBases = true });
            Assert.True(keep.Active);
        });
        kiln.Step(3);
        kiln.Run(() => Assert.False(Events.HasSubscribers<BuildEvent>()));
    }

    public static void JoinedClient(bool localAllows)
    {
        using var kiln = new KilnHarness();
        kiln.Capabilities.Override(NoClip.Capability, true);
        var path = Path.Combine(kiln.ConfigDirectory, "rules.json");
        var text = localAllows ? """{ "allowNoClip": true }""" : """{ "allowNoClip": false }""";
        File.WriteAllText(path, text);
        WithRemoteClient(() =>
        {
            var reply = Said(kiln.RunCommand("noclip status"));
            Assert.True(reply.Contains("server", StringComparison.Ordinal), reply);
            Assert.Contains("chat", reply);
            Assert.DoesNotContain("rules.json allows it", reply);
            Assert.DoesNotContain("rules.json does not allow it", reply);
            Assert.Null(Config.Find("rules"));
            Assert.Equal(text, File.ReadAllText(path));
        });
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ClientStateData
    {
        public uint Size, Side, Session, Generation, LocalPlayer, Flags, ClientSession, ServerSession;
        public ulong ClientSteps, ServerSteps;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct ClientTable
    {
        public uint Size, Version;
        public delegate* unmanaged[Cdecl]<ClientStateData*, int> State;
        public nint SubscribeTick, Unsubscribe, Post, OnClientThread, ClientWorld;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int RemoteState(ClientStateData* state)
    {
        state->Side = 1;
        state->Session = (uint)ClientState.Remote;
        return 0;
    }

    private static unsafe void WithRemoteClient(Action check)
    {
        var field = typeof(Client).GetField("_table", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previous = field.GetValue(null);
        var table = new ClientTable { Size = (uint)sizeof(ClientTable), Version = 1, State = &RemoteState };
        try
        {
            field.SetValue(null, Pointer.Box(&table, field.FieldType));
            Assert.True(Client.IsRemote);
            check();
        }
        finally { field.SetValue(null, previous); }
    }
}
