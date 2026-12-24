// SPDX-License-Identifier: MIT
// Villager combat bodies (VillagerCombat.cs, docs/kiln/services/villager-bodies.md): VillagerCombatBlock staged in OnBoot and as JSON,
// refused at staging when its shape is wrong, lowered to the patches collector as "villagerCombat@<name>" (kiln.content expands it:
// native/services/content/tests/villagercombat_test.cpp); the companion tuning premade; the downed policies' driver over a fake guard.
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Blocks.Tests;

[Collection("boot generation")]  // BootGeneration is process-wide
public sealed class VillagerCombatTests
{
    private const string Gunther = "game:townsfolk_male_villager_01_gunthergaleforth", Hannah = "game:townsfolk_female_villager_01_hannahreed";

    private static BootContext Boot() => new("living-legends", 1, BootRoles.DedicatedServer, new UnavailableGameData());

    private static string Request(IEnumerable<BootStaged> staged) => new JsonObject
    {
        ["id"] = "living-legends", ["clients"] = "mod",
        ["staged"] = new JsonArray(staged.Select(s => (JsonNode)new JsonObject { ["kind"] = s.Kind, ["key"] = s.Key, ["json"] = s.Json }).ToArray()),
    }.ToJsonString();

    [Fact]
    public void A_villager_combat_block_is_staged_as_its_document_and_goes_to_the_patches_collector_as_villagerCombat_at_its_name()
    {
        var f = Boot();
        var staged = BootDefinitions.For(f).Define("sidekicks", new VillagerCombatBlock
        {
            Villagers = [Gunther, Hannah], Styles = [VillagerFightStyle.SwordAndShield, VillagerFightStyle.DualDaggers],
        });
        Assert.True(staged.Ok, staged.Reason);
        Assert.Equal(new BootBlockId<VillagerCombatBlock>("living-legends", "villagerCombat", "sidekicks"), staged.Reference);
        var one = Assert.Single(f.Staged);
        Assert.Equal("villagerCombat", one.Kind);
        // the document kiln.content reads (villagercombat.hpp parse), keys sorted, styles by their camelCase names
        Assert.Equal($$"""{"brain":"companion","styles":["swordAndShield","dualDaggers"],"villagers":["{{Gunther}}","{{Hannah}}"]}""", one.Json);
        // the defaults: sword and shield, the companion's brain
        var g = Boot();
        Assert.True(BootDefinitions.For(g).Define("plain", new VillagerCombatBlock { Villagers = [Gunther] }).Ok);
        Assert.Equal($$"""{"brain":"companion","styles":["swordAndShield"],"villagers":["{{Gunther}}"]}""", Assert.Single(g.Staged).Json);
        // the same from JSON (a blocks file's "villagerCombat" value)
        var h = Boot();
        Assert.True(BootDefinitions.For(h).DefineJson("villagerCombat", "sidekicks", $$"""
            { "villagers": ["{{Gunther}}", "{{Hannah}}"], "styles": ["swordAndShield", "dualDaggers"], }
            """).Ok);
        Assert.Equal(one.Json, Assert.Single(h.Staged).Json);
        // lowered: one document for the patches collector, keyed so kiln.content tells it from a resource patch; nothing compiled
        var r = JsonNode.Parse(BootLowering.LowerOwner(Request(f.Staged)))!.AsObject();
        Assert.True(r["ok"]!.GetValue<bool>(), (string?)r["reason"]);
        Assert.Equal(["villagerCombat/sidekicks"], r["definitions"]!.AsArray().Select(x => (string)x!));
        var doc = Assert.Single(r["docs"]!["patches"]!.AsArray())!;
        Assert.Equal("villagerCombat@sidekicks", (string?)doc["key"]);
        Assert.Equal(Gunther, (string?)doc["document"]!["villagers"]![0]);
        Assert.Empty(r["docs"]!["content"]!.AsArray());
    }

    [Fact]
    public void A_block_of_the_wrong_shape_throws_at_staging_and_names_the_member()
    {
        var d = BootDefinitions.For(Boot());
        void Bad(VillagerCombatBlock b, string part) => Assert.Contains(part, Assert.Throws<ArgumentException>(() => d.Define("bad", b)).Message);
        Bad(new VillagerCombatBlock(), "Villagers names at least one");
        Bad(new VillagerCombatBlock { Villagers = [""] }, "Villagers[0] is empty");
        Bad(new VillagerCombatBlock { Villagers = [Gunther, Gunther.ToUpperInvariant()] }, "named twice");
        Bad(new VillagerCombatBlock { Villagers = ["village:Tobin", "village:Tobin"] }, "named twice");
        Assert.True(d.Define("case-clones", new VillagerCombatBlock { Villagers = ["village:Tobin", "village:tobin"] }).Ok);
        Bad(new VillagerCombatBlock { Villagers = [Gunther], Styles = [] }, "Styles names at least one");
        Bad(new VillagerCombatBlock { Villagers = [Gunther], Styles = [VillagerFightStyle.Hammer, VillagerFightStyle.Hammer] }, "named twice");
        Bad(new VillagerCombatBlock { Villagers = [Gunther], Styles = [(VillagerFightStyle)9] }, "not a fight style");
        Bad(new VillagerCombatBlock { Villagers = [Gunther], Brain = "still" }, "Brain \"still\"");
        Assert.Throws<ArgumentException>(() => d.DefineJson("villagerCombat", "unknown", $$"""{ "villager": ["{{Gunther}}"] }"""));
        Assert.Throws<ArgumentException>(() => d.DefineJson("villagerCombat", "bow", $$"""{ "villagers": ["{{Gunther}}"], "styles": ["bow"] }"""));
        // every brain of the premades a villager fights with
        foreach (var brain in new[] { "companion", "vukah", "scavenger", "heavy" })
            Assert.True(d.Define("brain-" + brain, new VillagerCombatBlock { Villagers = [Gunther], Brain = brain }).Ok);
    }

    private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string self = "")
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Path.GetDirectoryName(self) ?? "" })
            for (var d = string.IsNullOrEmpty(start) ? null : new DirectoryInfo(start); d != null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "native/services/content/villagercombat.hpp"))) return d.FullName;
        throw new DirectoryNotFoundException("native/services/content/villagercombat.hpp not found");
    }

    [Fact]
    public void Supported_player_skeleton_villagers_match_native_villagercombat_header()
    {
        var header = File.ReadAllText(Path.Combine(RepoRoot(), "native/services/content/villagercombat.hpp"));
        var block = System.Text.RegularExpressions.Regex.Match(header, @"kVillagers\[\]\s*=\s*\{(?<body>.*?)\};",
            System.Text.RegularExpressions.RegexOptions.Singleline);
        Assert.True(block.Success);
        var entries = System.Text.RegularExpressions.Regex.Matches(block.Groups["body"].Value, @"\{""game:([^""]+)"",\s*""([0-9a-f-]+)"",\s*""([^""]+)""\}");
        Assert.Equal(39, entries.Count);
        foreach (System.Text.RegularExpressions.Match m in entries)
        {
            Assert.True(VillagerCombatBlock.SupportsTemplate(m.Groups[3].Value), m.Groups[3].Value);
            Assert.True(VillagerCombatBlock.SupportsTemplate(m.Groups[2].Value), m.Groups[2].Value);
        }
        Assert.False(VillagerCombatBlock.SupportsTemplate("NPC_Workshop_Blacksmith01"));
        Assert.False(VillagerCombatBlock.SupportsTemplate("Enemy_Vukah_Melee"));
    }

    [Fact]
    public void The_companion_premade_fights_without_roaming_fleeing_calling_or_taunting_and_keeps_investigate()
    {
        var c = AIs.Companion;
        Assert.Equal("companion", c.Key);
        Assert.Equal("Player_Companion_Skeleton_Melee_GemOfNecromancy", c.Template);
        Assert.Contains(c, AIBlock.All);
        var off = AiLowering.Disabled(c);
        foreach (var f in new[] { EnemyFeatures.Roaming, EnemyFeatures.FleeHome, EnemyFeatures.CallForHelp,
                     EnemyFeatures.TriggerAlarm, EnemyFeatures.Interact, EnemyFeatures.UseTaunt, EnemyFeatures.Prowl, EnemyFeatures.IdleTurn })
            Assert.True((off & f) == f, $"{f} is off");
        Assert.True((off & EnemyFeatures.Investigate) == EnemyFeatures.None, "Investigate stays on so hits from behind turn the companion");
        Assert.True((AiLowering.Enabled(c) & EnemyFeatures.Run) == EnemyFeatures.Run, "it runs to keep up");
        Assert.Equal(EnemyFeatures.None, AiLowering.Enabled(c) & off);
    }

    [Fact]
    public void A_mod_listing_its_own_disabled_features_on_companion_keeps_its_exact_list()
    {
        // C# record override replaces Disable completely (including explicitly disabling Investigate or clearing all disables).
        var explicitOff = AIs.Companion with { Disable = EnemyFeatures.Investigate | EnemyFeatures.Roaming };
        Assert.Equal(EnemyFeatures.Investigate | EnemyFeatures.Roaming | EnemyFeatures.CallForHelp, AiLowering.Disabled(explicitOff));
        var noneOff = AIs.Companion with { Disable = EnemyFeatures.None, CallsForHelp = null };
        Assert.Equal(EnemyFeatures.None, AiLowering.Disabled(noneOff));
    }

    // ---- downed villagers (VillagerDowned.cs) over a fake guard ----

    [Fact]
    public void The_guard_says_why_no_villager_fights_and_names_a_missing_death_backstop()
    {
        var armed = new VillagerGuard.Status { On = 1, Armed = 1, Backstop = 1 };
        Assert.Equal("", VillagerGuard.Why(true, armed, bodies: true));
        // bodies made in this start, the server world's first Pre not yet run: no reason (the guard arms there)
        Assert.Equal("", VillagerGuard.Why(true, armed with { Armed = 0, Backstop = 0 }, bodies: true));
        Assert.Contains("no villager combat bodies", VillagerGuard.Why(true, armed with { Armed = 0 }, bodies: false));
        // kiln.decisions refused Kiln's death guard, or it was lowered: no villager fights
        Assert.Contains("death backstop", VillagerGuard.Why(true, armed with { Backstop = 0 }, bodies: true));
        Assert.Contains("is off", VillagerGuard.Why(true, armed with { On = 0 }, bodies: true));
        Assert.Contains("not loaded", VillagerGuard.Why(false, null, bodies: true));
    }

    // ---- kiln.log's "villagers.combat:" lines (since 0.2.0-dev.32.3, LL #52) ----

    [Fact]
    public void Villager_combat_logs_why_it_is_off_once_when_the_reason_changes_and_never_for_a_repeated_state()
    {
        var lines = new List<(LogLevel Level, string Text)>();
        var log = new VillagerCombatLog((level, text) => lines.Add((level, text)));
        var active = (VillagerBrainsNative.Active, "the Before stage on enemy01 gates every villager's enemy brain");
        List<(LogLevel Level, string Text)> Tell(VillagerCombatCaps.Check[] checks, string side = "dedicated server")
        {
            lines.Clear();
            var (state, reason, text) = VillagerCombatCaps.Decide(checks);
            log.Tell(checks, state, reason, text, side);
            return [.. lines];
        }

        // the four checks, in the row's order
        var on = VillagerCombatCaps.Checks("", true, VillagerHolds.SkipWorker, active, 1);
        Assert.Equal([VillagerCombatCaps.GuardCheck, VillagerCombatCaps.WorkerCheck, VillagerCombatCaps.GateCheck, VillagerCombatCaps.GateStateCheck],
            on.Select(c => c.Name));
        // on: one line, then nothing while it stays on
        var l = Tell(on);
        var one = Assert.Single(l);
        Assert.StartsWith("villagers.combat: on (dedicated server)", one.Text);
        Assert.Empty(Tell(on));
        Assert.Empty(Tell(on));
        // the worker skip refuses: its reason and the row's, once each; a warning (the start has bodies)
        var noSkip = VillagerCombatCaps.Checks("", true, 0, active, 1);
        l = Tell(noSkip);
        Assert.Equal(2, l.Count);
        Assert.Equal("villagers.combat: worker skip (kiln.routines): refuses: kiln.routines cannot skip a villager's worker " +
                     "(0.2.0-dev.31.33 or later, with routines.decisions on)", l[0].Text);
        Assert.StartsWith("villagers.combat: off (dedicated server; ServiceOlder at the worker skip (kiln.routines)): kiln.routines cannot skip", l[1].Text);
        Assert.All(l, x => Assert.Equal(LogLevel.Warn, x.Level));
        Assert.Empty(Tell(noSkip));
        // the reason changes: the worker skip is back, the brain gate is off on a self-hosted world
        var gateOff = VillagerCombatCaps.Checks("", true, VillagerHolds.SkipWorker, (VillagerBrainsNative.Off, "no villager combat bodies in this start"), 3);
        l = Tell(gateOff, "self-hosted world");
        Assert.Equal(3, l.Count);
        Assert.Equal("villagers.combat: worker skip (kiln.routines): ok", l[0].Text);
        Assert.Equal("villagers.combat: brain gate state (kiln.creatures): refuses: the villager brain gate is off: no villager combat bodies in this start",
            l[1].Text);
        Assert.StartsWith("villagers.combat: off (self-hosted world; Faulted at the brain gate state (kiln.creatures)): ", l[2].Text);
        Assert.Empty(Tell(gateOff, "self-hosted world"));
        // no server world: the gate's state is no reason (the row as before)
        Assert.Equal(CapabilityState.Available, VillagerCombatCaps.Decide(VillagerCombatCaps.Checks("", true, VillagerHolds.SkipWorker,
            (VillagerBrainsNative.Off, "x"), 0)).State);
        // an older kiln.creatures: no gate at all
        var noGate = VillagerCombatCaps.Checks("", true, VillagerHolds.SkipWorker, null, 1);
        var g = VillagerCombatCaps.Decide(noGate);
        Assert.Equal((CapabilityState.Unavailable, CapabilityReason.ServiceOlder), (g.State, g.Reason));

        // a start without bodies: the death guard says so, at Info (no mod made bodies: nothing is wrong), and the brain gate's
        // own "off" is no warning either
        var fresh = new VillagerCombatLog((level, text) => lines.Add((level, text)));
        var noBodies = VillagerCombatCaps.Checks("no villager combat bodies in this start", true, VillagerHolds.SkipWorker,
            (VillagerBrainsNative.Off, "no villager combat bodies in this start"), 1);
        lines.Clear();
        var d = VillagerCombatCaps.Decide(noBodies);
        Assert.Equal((CapabilityState.Unavailable, CapabilityReason.Policy), (d.State, d.Reason));
        fresh.Tell(noBodies, d.State, d.Reason, d.Text, "dedicated server");
        Assert.Equal(3, lines.Count);
        Assert.Equal("villagers.combat: death guard (kiln.combat): refuses: no villager combat bodies in this start", lines[0].Text);
        Assert.All(lines, x => Assert.Equal(LogLevel.Info, x.Level));
        lines.Clear();
        fresh.Tell(noBodies, d.State, d.Reason, d.Text, "dedicated server");
        Assert.Empty(lines);
        // kiln.combat.villagers missing: the guard's reason is ServiceMissing
        Assert.Equal(CapabilityReason.ServiceMissing,
            VillagerCombatCaps.Decide(VillagerCombatCaps.Checks("kiln.combat.villagers is not loaded", false, VillagerHolds.SkipWorker, active, 1)).Reason);
    }

    [Fact]
    public void Concurrent_combat_reports_write_changes_in_the_order_they_are_remembered()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var newerStarted = new ManualResetEventSlim();
        var cancellation = TestContext.Current.CancellationToken;
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var log = new VillagerCombatLog((_, text) =>
        {
            if (text.StartsWith("villagers.combat: on ", StringComparison.Ordinal))
            {
                entered.Set();
                release.Wait(5000, cancellation);
            }
            lines.Enqueue(text);
        });
        var active = (VillagerBrainsNative.Active, "active");
        var on = VillagerCombatCaps.Checks("", true, VillagerHolds.SkipWorker, active, 1);
        var off = VillagerCombatCaps.Checks("", true, 0, active, 1);
        int Tell(VillagerCombatCaps.Check[] checks)
        {
            var (state, reason, text) = VillagerCombatCaps.Decide(checks);
            return log.Tell(checks, state, reason, text, "dedicated server");
        }
        var older = new Thread(() => Tell(on));
        var newer = new Thread(() =>
        {
            newerStarted.Set();
            Tell(off);
        });
        older.Start();
        try
        {
            Assert.True(entered.Wait(5000, cancellation));
            newer.Start();
            Assert.True(newerStarted.Wait(5000, cancellation));
            // A blocked backend write must not let a later report overtake it. With the race, the newer report finishes
            // here, then the older "on" is written last, and another identical "off" poll cannot correct kiln.log.
            newer.Join(250);
        }
        finally
        {
            release.Set();
            older.Join(5000);
            if (newer.ThreadState != ThreadState.Unstarted) newer.Join(5000);
        }
        Assert.False(older.IsAlive);
        Assert.False(newer.IsAlive);
        Assert.Equal(0, Tell(off));  // the repeated state stays silent
        Parallel.For(0, 256, _ => Tell(off));  // so do concurrent polls of the same state
        var written = lines.ToArray();
        Assert.Equal(3, written.Length);
        Assert.StartsWith("villagers.combat: on ", written[0]);
        Assert.StartsWith("villagers.combat: off ", written[^1]);
    }

    // The periodic refresh and Available/orders can report concurrently. Since 0.2.0-dev.32.3 an older status read must
    // not publish after a newer one: that would make the always-present row revert to a stale refusal (review-vcf).
    [Fact]
    public unsafe void Concurrent_combat_row_reports_do_not_publish_an_older_status_last()
    {
        var previousBackend = Backend.Current;
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
        var guardField = typeof(VillagerGuard).GetField("_t", flags)!;
        var previousGuard = guardField.GetValue(null);
        var holds = typeof(Villagers).Assembly.GetType("Kiln.HoldsNative")!;
        var tableType = holds.GetNestedType("Table", System.Reflection.BindingFlags.NonPublic)!;
        var flagsType = holds.GetNestedType("Table34", System.Reflection.BindingFlags.NonPublic)!;
        var routinesSize = System.Runtime.InteropServices.Marshal.SizeOf(flagsType);
        var routines = System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)routinesSize);
        ((ServiceHeader*)routines)->Size = (uint)routinesSize;
        ((ServiceHeader*)routines)->Version = 1;
        // Only HoldFlags is called; T requires non-null Hold and Release too.
        *(nint*)((byte*)routines + (int)System.Runtime.InteropServices.Marshal.OffsetOf(tableType, "Hold")) = 1;
        *(nint*)((byte*)routines + (int)System.Runtime.InteropServices.Marshal.OffsetOf(tableType, "Release")) = 1;
        *(nint*)((byte*)routines + (int)System.Runtime.InteropServices.Marshal.OffsetOf(flagsType, "HoldFlags")) =
            (nint)(delegate* unmanaged[Cdecl]<uint>)&CombatRowHoldFlags;
        var guard = (VillagerGuard.Table*)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)sizeof(VillagerGuard.Table));
        guard->Header = new ServiceHeader { Size = (uint)sizeof(VillagerGuard.Table), Version = 1 };
        guard->GetStatus = &CombatRowGuardStatus;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var newerStarted = new ManualResetEventSlim();
        _combatRowEntered = entered;
        _combatRowRelease = release;
        _combatRowReads = 0;
        _combatRowWhy = "older guard refusal";
        var older = new Thread(() => VillagerCombatCaps.Report());
        var newer = new Thread(() =>
        {
            newerStarted.Set();
            VillagerCombatCaps.Report();
        });
        try
        {
            Backend.Current = new CombatRowBackend((nint)routines);
            guardField.SetValue(null, System.Reflection.Pointer.Box(guard, guardField.FieldType));
            older.Start();
            try
            {
                Assert.True(entered.Wait(5000, TestContext.Current.CancellationToken));
                // Older already read its guard refusal and is paused in the next check. A concurrent refresh sees the
                // newer reason; without serialization it publishes first, then the older report overwrites its row.
                Volatile.Write(ref _combatRowWhy, "newer guard refusal");
                newer.Start();
                Assert.True(newerStarted.Wait(5000, TestContext.Current.CancellationToken));
                newer.Join(250);
            }
            finally
            {
                release.Set();
                older.Join(5000);
                if (newer.ThreadState != ThreadState.Unstarted) newer.Join(5000);
            }
            Assert.False(older.IsAlive);
            Assert.False(newer.IsAlive);
            var row = Capabilities.Get("villagers.combat");
            Assert.Equal(CapabilityState.Unavailable, row.State);
            Assert.Equal("the villager death guard is off: newer guard refusal", row.ReasonText);
            VillagerCombatCaps.Report();
            Assert.Equal(row.ReasonText, Capabilities.Get("villagers.combat").ReasonText);
        }
        finally
        {
            guardField.SetValue(null, previousGuard);
            Backend.Current = previousBackend;
            _combatRowEntered = _combatRowRelease = null;
            System.Runtime.InteropServices.NativeMemory.Free(guard);
            System.Runtime.InteropServices.NativeMemory.Free(routines);
        }
    }

    private static ManualResetEventSlim? _combatRowEntered, _combatRowRelease;
    private static int _combatRowReads;
    private static string _combatRowWhy = "";

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static uint CombatRowHoldFlags()
    {
        if (Interlocked.Increment(ref _combatRowReads) == 1)
        {
            _combatRowEntered!.Set();
            _combatRowRelease!.Wait(5000);
        }
        return VillagerHolds.SkipWorker;
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static unsafe int CombatRowGuardStatus(VillagerGuard.Status* status)
    {
        *status = new VillagerGuard.Status { Size = (uint)sizeof(VillagerGuard.Status) }; // On = 0: its detail is the refusal
        var bytes = System.Text.Encoding.UTF8.GetBytes(Volatile.Read(ref _combatRowWhy));
        for (var i = 0; i < bytes.Length; i++) status->Detail[i] = bytes[i];
        return VillagerGuard.Ok;
    }

    private sealed class CombatRowBackend(nint routines) : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => name == "kiln.routines" ? routines : 0;
    }

    [Fact]
    public unsafe void Combat_log_side_follows_the_current_world_not_the_session_counter()
    {
        var previousBackend = Backend.Current;
        var previousMods = ModsBackend.Current;
        using var lifecycle = new ServerPhaseScope();
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
        var side = typeof(VillagerCombatCaps).GetMethod("Side", flags)!;
        string Label() => (string)side.Invoke(null, null)!;
        // Kiln.World's native table is not visible to this test assembly; use its real layout, not a copied ABI.
        var native = typeof(World).Assembly.GetType("Kiln.WorldNative")!;
        var tableType = native.GetNestedType("Table")!;
        var tableSize = System.Runtime.InteropServices.Marshal.SizeOf(tableType);
        var table = System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)tableSize);
        ((ServiceHeader*)table)->Size = (uint)tableSize;
        ((ServiceHeader*)table)->Version = 1;
        var worldOffset = (int)System.Runtime.InteropServices.Marshal.OffsetOf(tableType, "ServerWorld");
        *(nint*)((byte*)table + worldOffset) = (nint)(delegate* unmanaged[Cdecl]<nuint>)&CombatLogServerWorld;
        var reset = native.GetMethod("Reset", flags)!;
        void ResetWorld() => reset.Invoke(null, null);
        var fake = new LogSideBackend((nint)table);
        try
        {
            Backend.Current = fake;
            ModsBackend.Current = fake;
            ResetWorld();
            // LoadMods raises the session counter even on a client in the menu; it is not a live-world flag.
            Lifecycle.Phase = ServerPhase.Booting;
            Lifecycle.Phase = ServerPhase.Idle;
            Assert.NotEqual(0, Lifecycle.ServerSession);
            _combatLogWorld = 0;
            Assert.Equal("client without a server world", Label());
            _combatLogWorld = 1;
            Lifecycle.Phase = ServerPhase.Running;
            Assert.Equal("self-hosted world", Label());
            _combatLogWorld = 0;
            Lifecycle.Phase = ServerPhase.Idle;
            Assert.Equal("client without a server world", Label());  // left hosting, now in the menu or joining a server
            fake.Side = ModSide.Server;
            _combatLogWorld = 1;
            Assert.Equal("dedicated server", Label());
            _combatLogWorld = 0;
            Assert.Equal("dedicated server, no world yet", Label());
        }
        finally
        {
            _combatLogWorld = 0;
            Backend.Current = previousBackend;
            ModsBackend.Current = previousMods;
            ResetWorld();
            System.Runtime.InteropServices.NativeMemory.Free(table);
        }
    }

    private static nuint _combatLogWorld;

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static nuint CombatLogServerWorld() => _combatLogWorld;

    private sealed class LogSideBackend(nint world) : IKilnBackend, IModsBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => name == "kiln.world" ? world : 0;
        public IReadOnlyList<ModEntry> All => [];
        public ModSide Side { get; set; } = ModSide.Client;
        public ModEntry? Get(string id) => null;
        public ModStats Stats(string id) => default;
        public bool Send(ModContext? sender, string targetId, string method, object? payload) => false;
        public Task<ModOperationResult> Request(ModOperation op, string arg) => throw new NotSupportedException();
        public void Request(ModOperation op, string arg, Action<ModOperationResult> done, ModContext? caller) => throw new NotSupportedException();
    }

    private sealed class FakePort : VillagerDowning.IPort
    {
        public bool Armed { get; set; } = true;
        public long NowMs { get; set; }
        public long Session { get; set; } = 1;
        public readonly List<VillagerGuard.Downing> Pending = [];
        public readonly Dictionary<EntityId, (uint Mode, bool Targetable)> Modes = [];
        public readonly Dictionary<EntityId, (int Current, int Max)> Healths = [];
        public IReadOnlyList<VillagerGuard.Downing> ReadDowned()
        {
            var l = Pending.ToList();
            Pending.Clear();
            return l;
        }
        public (uint Mode, bool Targetable) ModeOf(EntityId v) => Modes.GetValueOrDefault(v);
        public int SetMode(EntityId v, uint mode, bool targetable)
        {
            Modes[v] = (mode, targetable);
            return VillagerGuard.Ok;
        }
        public (int Current, int Max)? Health(EntityId v) => Healths.TryGetValue(v, out var h) ? h : null;
        public void SetHealth(EntityId v, int value) => Healths[v] = (value, Healths[v].Max);
        public void Down(EntityId v, EntityId by)
        {
            Pending.Add(new VillagerGuard.Downing { Entity = (uint)v.Value, Attacker = (uint)by.Value, HealthBefore = 30, Damage = 29, HealthAfter = 1, Step = 9 });
            Modes[v] = (VillagerGuard.Downed, Modes.GetValueOrDefault(v).Targetable);
            Healths[v] = (1, Healths.TryGetValue(v, out var h) ? h.Max : 3903);
        }
    }

    private static (FakePort Port, List<string> Log) Driver()
    {
        VillagerDowning.Reset();
        var p = new FakePort();
        VillagerDowning.Port = p;
        var log = new List<string>();
        return (p, log);
    }

    [Fact]
    public void A_downed_villager_is_down_for_his_policys_time_then_up_at_its_share_of_his_health_with_its_outcome()
    {
        var (p, log) = Driver();
        void OnStart(VillagerDowning.Down d) => log.Add($"start {d.Villager.Value} by {d.Attacker.Value}");
        void OnEnd(VillagerDowning.Down d, VillagerDownedOutcome o) => log.Add($"end {d.Villager.Value} {o}");
        VillagerDowning.Started += OnStart;
        VillagerDowning.Ended += OnEnd;
        try
        {
            EntityId gunther = new(2022), vukah = new(2023), hannah = new(2024), oscar = new(2025);
            p.Healths[gunther] = (30, 3903);
            VillagerDowning.Fighting(gunther, targetable: true);
            p.Down(gunther, vukah);
            VillagerDowning.Pump();
            Assert.Equal(["start 2022 by 2023"], log);
            Assert.NotNull(VillagerDowning.Of(gunther));
            // the default: 20 s down at 1 health
            p.NowMs = 19_999;
            VillagerDowning.Pump();
            Assert.Equal((1, 3903), p.Healths[gunther]);
            Assert.Equal(VillagerGuard.Downed, p.Modes[gunther].Mode);
            p.NowMs = 20_000;
            VillagerDowning.Pump();
            Assert.Equal((976, 3903), p.Healths[gunther]);  // a quarter of 3903, rounded
            Assert.Equal((VillagerGuard.Civilian, false), p.Modes[gunther]);  // home: a civilian again
            Assert.Equal("end 2022 GoHome", log[^1]);
            Assert.Null(VillagerDowning.Of(gunther));
            // Recover: up at half, fighting again, targetable as he was
            VillagerDowning.SetPolicy(hannah, new VillagerDownedPolicy { Duration = TimeSpan.FromSeconds(5), RecoverHealth = 0.5, Then = VillagerDownedOutcome.Recover });
            VillagerDowning.Fighting(hannah, targetable: false);
            p.Healths[hannah] = (10, 100);
            p.Down(hannah, vukah);
            VillagerDowning.Pump();
            p.NowMs += 5_000;
            VillagerDowning.Pump();
            Assert.Equal((50, 100), p.Healths[hannah]);
            Assert.Equal((VillagerGuard.Fighting, false), p.Modes[hannah]);
            Assert.Equal("end 2024 Recover", log[^1]);
            // StayDown: down until released
            VillagerDowning.SetPolicy(oscar, new VillagerDownedPolicy { Then = VillagerDownedOutcome.StayDown });
            p.Healths[oscar] = (5, 100);
            p.Down(oscar, vukah);
            VillagerDowning.Pump();
            p.NowMs += 3_600_000;
            VillagerDowning.Pump();
            Assert.Equal((1, 100), p.Healths[oscar]);
            Assert.NotNull(VillagerDowning.Of(oscar));
            Assert.True(VillagerDowning.Release(oscar));
            Assert.Equal("end 2025 StayDown", log[^1]);
            Assert.False(VillagerDowning.Release(oscar));
            // a villager gone while down: forgotten, no end
            var count = log.Count;
            p.Down(gunther, vukah);
            VillagerDowning.Pump();
            p.Healths.Remove(gunther);
            p.NowMs += 20_000;
            VillagerDowning.Pump();
            Assert.Equal(count + 1, log.Count);
            Assert.Null(VillagerDowning.Of(gunther));
        }
        finally
        {
            VillagerDowning.Started -= OnStart;
            VillagerDowning.Ended -= OnEnd;
        }
    }

    [Fact]
    public void Downings_belong_to_their_server_world_and_nothing_runs_without_villager_combat_bodies()
    {
        var (p, _) = Driver();
        EntityId gunther = new(2022);
        p.Healths[gunther] = (30, 3903);
        p.Down(gunther, new EntityId(2023));
        VillagerDowning.Pump();
        Assert.NotNull(VillagerDowning.Of(gunther));
        p.Session = 2;  // a client hosts another world: entity 2022 is someone else there
        VillagerDowning.Pump();
        Assert.Null(VillagerDowning.Of(gunther));
        // a start without bodies: the guard's downings are never read
        (p, _) = Driver();
        p.Armed = false;
        p.Down(gunther, new EntityId(2023));
        VillagerDowning.Pump();
        Assert.Null(VillagerDowning.Of(gunther));
        Assert.Single(p.Pending);
        // policies that cannot be carried out are refused
        Assert.Throws<ArgumentException>(() => VillagerDowning.SetPolicy(gunther, new VillagerDownedPolicy { Duration = TimeSpan.Zero }));
        Assert.Throws<ArgumentException>(() => VillagerDowning.SetPolicy(gunther, new VillagerDownedPolicy { RecoverHealth = 0 }));
        Assert.Throws<ArgumentException>(() => VillagerDowning.SetPolicy(gunther, new VillagerDownedPolicy { RecoverHealth = double.NaN }));
        Assert.Throws<ArgumentException>(() => VillagerDowning.SetPolicy(gunther, new VillagerDownedPolicy { Then = (VillagerDownedOutcome)7 }));
        // Values beyond the tested 1 s..1 h and (0, 1] are accepted with a warning, and RecoverHealth > 1 caps cleanly at max health (W27).
        var widePolicy = new VillagerDownedPolicy { Duration = TimeSpan.FromMilliseconds(500), RecoverHealth = 1e12 };
        VillagerDowning.SetPolicy(gunther, widePolicy);
        Assert.Equal(widePolicy, VillagerDowning.PolicyOf(gunther));
        VillagerDowning.SetPolicy(gunther, null);
        Assert.Same(VillagerDownedPolicy.Default, VillagerDowning.PolicyOf(gunther));
        Assert.Equal(TimeSpan.FromSeconds(20), VillagerDownedPolicy.Default.Duration);
        Assert.Equal(0.25, VillagerDownedPolicy.Default.RecoverHealth);
        Assert.Equal(VillagerDownedOutcome.GoHome, VillagerDownedPolicy.Default.Then);
        VillagerDowning.Port = new FakePort { Armed = false };
        VillagerDowning.Reset();
    }
}
