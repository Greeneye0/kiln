// SPDX-License-Identifier: MIT
// Late calls into rule zones and altar classes (Kiln 1.0, the late-call plan): code of a mod that already unloaded (its
// thread, a timer, an await) that still calls RuleZones.Set or Remove, or AltarClasses.Set or Remove, is answered Revoked at
// once and changes nothing: no zone or class is set or removed for the gone mod, none as Kiln's own, and the service does
// not start for it.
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
    public void A_late_rule_zone_set_or_remove_is_answered_revoked_and_changes_nothing()
    {
        var results = new List<RuleZoneStatus>();
        var set = NewMod("zones-late-set");
        LateCalls.LateCall(set, () => results.Add(RuleZones.Set("arena", Zone).Status), Started, refused: _ => false);
        var remove = NewMod("zones-late-remove");
        LateCalls.LateCall(remove, () => results.Add(RuleZones.Remove("arena").Status), Started, refused: _ => false);
        Assert.Equal(Enumerable.Repeat(RuleZoneStatus.Revoked, 6), results);
    }

    [Fact]
    public void A_late_altar_class_set_or_remove_is_answered_revoked_and_changes_nothing()
    {
        var results = new List<AltarClassStatus>();
        var set = NewMod("altars-late-set");
        LateCalls.LateCall(set, () => results.Add(AltarClasses.Set(new EntityId(42), new AltarClass { NoTeleport = true }).Status),
            Started, refused: _ => false);
        var remove = NewMod("altars-late-remove");
        LateCalls.LateCall(remove, () => results.Add(AltarClasses.Remove(new EntityId(42)).Status), Started, refused: _ => false);
        Assert.Equal(Enumerable.Repeat(AltarClassStatus.Revoked, 6), results);
    }

    [Fact]
    public void A_live_mod_and_Kilns_own_call_keep_their_owner()
    {
        var mod = NewMod("zones-live");
        var outer = ModContext.CurrentMod;
        try
        {
            ModContext.CurrentMod = mod;
            Assert.True(RuleZoneRuntime.TryCallerId("RuleZones.Set", out var id));
            Assert.Equal("zones-live", id);
            ModContext.CurrentMod = null;
            Assert.True(RuleZoneRuntime.TryCallerId("RuleZones.Set", out id));
            Assert.Equal(RuleZoneCore.KilnOwner, id);
        }
        finally
        {
            ModContext.CurrentMod = outer;
            mod.Retire();
        }
    }

    [Fact]
    public void The_revoked_answers_say_why()
    {
        var zone = RuleZoneRuntime.Revoked("arena");
        Assert.False(zone.Ok);
        Assert.Equal(("arena", RuleZoneStatus.Revoked, "the calling mod has unloaded"), (zone.Key, zone.Status, zone.Reason));
        var altar = AltarClassRuntime.Revoked(new EntityId(42));
        Assert.False(altar.Ok);
        Assert.Equal(AltarClassStatus.Revoked, altar.Status);
        Assert.Equal("the calling mod has unloaded", altar.Reason);
    }
}
