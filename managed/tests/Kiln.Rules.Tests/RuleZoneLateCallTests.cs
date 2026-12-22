// SPDX-License-Identifier: MIT
// Late calls into rule zones and altar classes (Kiln 1.0, the late-call plan): code of a mod that already unloaded (its
// thread, a timer, an await) that still calls RuleZones.Set or Remove, or AltarClasses.Set or Remove, is answered ModUnloaded at
// once and changes nothing: no zone or class is set or removed for the gone mod, none as Kiln's own, and the service does
// not start for it. What Kiln still runs of a mod as it takes it down (the retired instance on the thread) acts as in 33.23:
// a zone is kept with the world, and a mod's own clean-up is the only thing that takes it away.
extern alias rulesapi;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Rules.Tests;

public sealed class RuleZoneLateCallTests
{
    private static ModContext NewMod(string id) =>
        HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", Path.GetTempPath()), 0x7201, Path.GetTempPath());

    // What a late call could change here: whether either service started (and so took up zones or classes) for it.
    private static (bool Zones, bool Classes) Started() => (RuleZoneRuntime.Core is not null, AltarClassRuntime.Core is not null);

    private static readonly RuleZone Zone = new()
    {
        Rules = ZoneRules.NoBuilding, Min = new WorldPosition(0, 0, 0), Max = new WorldPosition(10, 10, 10),
    };

    [Fact]
    public void A_late_rule_zone_set_or_remove_is_answered_ModUnloaded_and_changes_nothing()
    {
        var results = new List<RuleZoneStatus>();
        var set = NewMod("zones-late-set");
        LateCalls.LateCall(set, () => results.Add(RuleZones.Set("arena", Zone).Status), Started, LateCallShapes.NullUnderFlow, _ => false);
        var remove = NewMod("zones-late-remove");
        LateCalls.LateCall(remove, () => results.Add(RuleZones.Remove("arena").Status), Started, LateCallShapes.NullUnderFlow, _ => false);
        Assert.Equal(Enumerable.Repeat(RuleZoneStatus.ModUnloaded, 2), results);
    }

    [Fact]
    public void What_a_mods_own_clean_up_does_to_its_zones_and_classes_as_it_unloads_still_acts() =>
        RulesApplyLateCallTests.Isolated(nameof(RuleZoneLateCallScenario.CleanUp), typeof(RuleZoneLateCallScenario));

    [Fact]
    public void Once_a_reload_runs_the_old_instance_changes_no_zone_or_class() =>
        RulesApplyLateCallTests.Isolated(nameof(RuleZoneLateCallScenario.Reloaded), typeof(RuleZoneLateCallScenario));

    // R3a: RuleZones.Get read the caller raw: a gone mod's thread with no mod on it read Kiln's own zone, and the read started
    // the service for it. Now a late Get reads nothing and starts nothing.
    [Fact]
    public void A_late_rule_zone_get_reads_nothing_and_starts_nothing()
    {
        var results = new List<RuleZoneInfo?>();
        var get = NewMod("zones-late-get");
        LateCalls.LateCall(get, () => results.Add(RuleZones.Get("arena")), Started, LateCallShapes.NullUnderFlow, _ => false);
        Assert.Null(Assert.Single(results));
    }

    [Fact]
    public void A_late_altar_class_set_or_remove_is_answered_ModUnloaded_and_changes_nothing()
    {
        var results = new List<AltarClassStatus>();
        var set = NewMod("altars-late-set");
        LateCalls.LateCall(set, () => results.Add(AltarClasses.Set(new EntityId(42), new AltarClass { NoTeleport = true }).Status),
            Started, LateCallShapes.NullUnderFlow, _ => false);
        var remove = NewMod("altars-late-remove");
        LateCalls.LateCall(remove, () => results.Add(AltarClasses.Remove(new EntityId(42)).Status), Started, LateCallShapes.NullUnderFlow, _ => false);
        Assert.Equal(Enumerable.Repeat(AltarClassStatus.ModUnloaded, 2), results);
    }

    // R3a: Rules.DefinePreset read the caller raw. The dead instance on the tick thread defined the preset and subscribed its
    // removal on the retired mod (never run: the preset stayed for the process); with no mod on the thread it was Kiln's.
    [Fact]
    public void A_late_DefinePreset_defines_nothing_and_its_handle_holds_nothing()
    {
        var folder = Directory.CreateTempSubdirectory("kiln-presets-late").FullName;
        var outer = RulesPresets.FolderOverride;
        RulesPresets.FolderOverride = folder;
        try
        {
            var mod = NewMod("presets-late");
            var handles = new List<IDisposable>();
            LateCalls.LateCall(mod, () =>
            {
                var h = rulesapi::Kiln.Rules.DefinePreset("late-preset", new PlayerRules());
                lock (handles) handles.Add(h);
            }, () => RulesPresets.Names().Contains("late-preset", StringComparer.OrdinalIgnoreCase));
            Assert.Equal(3, handles.Count);
            Assert.All(handles, h => h.Dispose());
            // the retired instance gets 33.23's checks first; a gone mod's own thread is thrown nothing
            var thrown = new List<string>();
            foreach (var (name, rules) in new (string, PlayerRules)[] { ("bad name", new PlayerRules()), ("late-preset", new PlayerRules { DigDamage = -1 }), ("late-preset", null!) })
                LateCalls.LateCall(mod, () =>
                {
                    try { rulesapi::Kiln.Rules.DefinePreset(name, rules); }
                    catch (ArgumentException e) when (ModContext.CurrentMod is not null) { lock (thrown) thrown.Add(e.ParamName!); }
                });
            Assert.Equal(["name", "name", "rules", "rules", "rules", "rules"], thrown);
            // a live mod still defines one, and its unload removes it
            var live = NewMod("presets-live");
            var previous = ModContext.CurrentMod;
            ModContext.CurrentMod = live;
            try { rulesapi::Kiln.Rules.DefinePreset("late-preset", new PlayerRules()); }
            finally { ModContext.CurrentMod = previous; }
            Assert.Contains("late-preset", RulesPresets.Names(), StringComparer.OrdinalIgnoreCase);
            live.Retire();
            Assert.DoesNotContain("late-preset", RulesPresets.Names(), StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            RulesPresets.FolderOverride = outer;
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void A_live_mod_and_Kilns_own_call_keep_their_owner()
    {
        var mod = NewMod("zones-live");
        var outer = ModContext.CurrentMod;
        try
        {
            ModContext.CurrentMod = mod;
            Assert.True(RuleZoneRuntime.TryCaller("RuleZones.Set", out var caller));
            Assert.Equal("zones-live", RuleZoneRuntime.IdOf(caller));
            Assert.True(RuleZoneRuntime.MayChange("RuleZones.Set", caller));
            ModContext.CurrentMod = null;
            Assert.True(RuleZoneRuntime.TryCaller("RuleZones.Set", out caller));
            Assert.Equal(RuleZoneCore.KilnOwner, RuleZoneRuntime.IdOf(caller));
            Assert.True(RuleZoneRuntime.MayChange("RuleZones.Set", caller));
        }
        finally
        {
            ModContext.CurrentMod = outer;
            mod.Retire();
        }
    }

    [Fact]
    public void The_ModUnloaded_answers_say_why()
    {
        var zone = RuleZoneRuntime.ModUnloaded("arena");
        Assert.False(zone.Ok);
        Assert.Equal(("arena", RuleZoneStatus.ModUnloaded, "the calling mod has unloaded"), (zone.Key, zone.Status, zone.Reason));
        var altar = AltarClassRuntime.ModUnloaded(new EntityId(42));
        Assert.False(altar.Ok);
        Assert.Equal(AltarClassStatus.ModUnloaded, altar.Status);
        Assert.Equal("the calling mod has unloaded", altar.Reason);
    }
}

// The scenarios, run in fresh Kiln assemblies (RulesApplyLateCallTests.Isolated): the rules on fake games, no server world.
public static class RuleZoneLateCallScenario
{
    private static readonly EntityId Altar = new(600);
    private static readonly RuleZone Zone = new()
    {
        Rules = ZoneRules.NoBuilding, Min = new WorldPosition(0, 0, 0), Max = new WorldPosition(10, 10, 10),
    };

    private static ModContext Load() =>
        HostAccess.CreateContext(new ModInfo("mod-a", "mod-a", "1.0.0", Path.GetTempPath()), 0x7206, Path.GetTempPath());

    private static (RuleZoneTests.Game Zones, AltarClassTests.Game Altars) Games()
    {
        var zones = new RuleZoneTests.Game();
        var altars = new AltarClassTests.Game();
        altars.Altars.Add(Altar);
        RuleZoneRuntime.CoreOverride = new RuleZoneCore(zones);
        AltarClassRuntime.CoreOverride = new AltarClassCore(altars);
        return (zones, altars);
    }

    private static void As(ModContext mod, Action act)
    {
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = mod;
        try { act(); }
        finally { ModContext.CurrentMod = outer; }
    }

    public static void CleanUp()
    {
        using var k = new KilnHarness();
        var (zones, altars) = Games();
        var mod = Load();
        k.Run(() =>
        {
            As(mod, () =>
            {
                Assert.True(RuleZones.Set("arena", Zone).Ok);
                Assert.True(RuleZones.Set("gate", Zone with { Name = "open" }).Ok);
                Assert.True(AltarClasses.Set(Altar, new AltarClass { NoTeleport = true }).Ok);
            });
            Assert.Equal(2, zones.World!.Zones.Count);
            mod.Retire();
            As(mod, () =>
            {
                Assert.Equal(RuleZoneStatus.Ok, RuleZones.Remove("arena").Status);
                Assert.Equal(RuleZoneStatus.NotFound, RuleZones.Remove("arena").Status);
                Assert.Equal("open", RuleZones.Get("gate")!.Zone.Name);
                Assert.Equal(RuleZoneStatus.Ok, RuleZones.Set("gate", Zone with { Name = "closed" }).Status);
                Assert.Throws<ArgumentException>(() => RuleZones.Set("", Zone));
                Assert.Equal(AltarClassStatus.Ok, AltarClasses.Remove(Altar).Status);
            });
            Assert.Equal(["closed"], zones.World!.Zones.Select(z => z.Name));  // what the world keeps
            Assert.Empty(altars.Kept);
            As(mod, () => Assert.Equal(AltarClassStatus.Ok, AltarClasses.Set(Altar, new AltarClass { Name = "late" }).Status));
            Assert.Single(altars.Kept);

            // the instance on a worker: 33.23's tick refusal; its own thread, no mod on it: ModUnloaded, and nothing changes
            var answers = new System.Collections.Concurrent.ConcurrentQueue<string>();
            void Answer(Func<object> call)
            {
                try { answers.Enqueue(call().ToString()!); }
                catch (InvalidOperationException e) when (e.Message.Contains("must be called on the tick thread", StringComparison.Ordinal)) { answers.Enqueue("tick"); }
            }
            LateCalls.LateCall(mod, () =>
            {
                Answer(() => RuleZones.Set("arena", Zone).Status);
                Answer(() => RuleZones.Remove("gate").Status);
                Answer(() => AltarClasses.Set(Altar, new AltarClass()).Status);
                Answer(() => AltarClasses.Remove(Altar).Status);
            }, () => (zones.World!.Zones.Count, altars.Kept[Altar]), LateCallShapes.DeadOnWorker | LateCallShapes.NullUnderFlow);
            Assert.Equal(["tick", "tick", "tick", "tick", "ModUnloaded", "ModUnloaded", "ModUnloaded", "ModUnloaded"], answers);
        });
    }

    public static void Reloaded()
    {
        using var k = new KilnHarness();
        var (zones, altars) = Games();
        var old = Load();
        old.Retire();
        var next = Load();
        k.Run(() =>
        {
            As(next, () =>
            {
                Assert.True(RuleZones.Set("arena", Zone with { Name = "new" }).Ok);
                Assert.True(AltarClasses.Set(Altar, new AltarClass { Name = "new" }).Ok);
            });
            var kept = altars.Kept[Altar];
            void Old() => As(old, () =>
            {
                Assert.Equal(RuleZoneStatus.ModUnloaded, RuleZones.Set("arena", Zone with { Name = "old" }).Status);
                Assert.Equal(RuleZoneStatus.ModUnloaded, RuleZones.Remove("arena").Status);
                Assert.Equal(AltarClassStatus.ModUnloaded, AltarClasses.Set(Altar, new AltarClass { Name = "old" }).Status);
                Assert.Equal(AltarClassStatus.ModUnloaded, AltarClasses.Remove(Altar).Status);
                Assert.Throws<ArgumentException>(() => RuleZones.Set("", Zone));  // 33.23's checks come first
                Assert.Throws<ArgumentException>(() => RuleZones.Remove(""));
                Assert.Throws<ArgumentException>(() => AltarClasses.Set(Altar, new AltarClass { Name = null! }));
            });
            Old();
            next.Retire();
            Old();  // also after the later load unloaded
            Assert.Equal(["new"], zones.World!.Zones.Select(z => z.Name));
            Assert.Equal(kept, altars.Kept[Altar]);
        });
    }
}
