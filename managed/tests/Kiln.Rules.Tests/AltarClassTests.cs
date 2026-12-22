// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Rules.Tests;

/// <summary>Altar classes (Kiln Shaper K9, K9b) without a game: the teleport gate (the host and exempt players pass, a dead
/// player's respawn stands), the class kept with the altar and dropped with it, the parts refused with their reasons where
/// their rows are off, Uncounted within the room under the game's base structures, Hidden seen only by exempt players, and
/// the rows' exact inputs.</summary>
public class AltarClassTests
{
    internal sealed class Game : IAltarClassGame
    {
        public readonly Dictionary<string, Capability> Rows = new(StringComparer.Ordinal);
        public readonly HashSet<string> Loaded = new(StringComparer.Ordinal) { "mod-a" };
        public readonly HashSet<EntityId> Altars = new();
        public bool BasesReadable = true, Keeps = true;
        public readonly Dictionary<EntityId, string> Kept = new();
        public Func<RulePlayer, RuleExemptions, bool> ExemptBy = (_, _) => false;

        public Capability Row(string name) =>
            Rows.TryGetValue(name, out var c) ? c : new Capability(name, CapabilityState.Available, CapabilityReason.None, "", "test");
        public bool ModLoaded(string owner) => Loaded.Contains(owner);
        public bool? IsAltar(EntityId entity) => BasesReadable ? Altars.Contains(entity) : null;

        public bool Keep(EntityId altar, string? json)
        {
            if (json is null) Kept.Remove(altar);
            else Kept[altar] = json;
            return Keeps;
        }

        public bool Exempt(RulePlayer player, RuleExemptions exempt) => ExemptBy(player, exempt);

        // kiln.rules.base_count: the altar limit 10 of the game's 16 base structures, so 6 altars may be left out
        public AltarBaseCount? Count = new(AltarBaseCount.Idle, 10, 16, 6, "");
        public AltarBaseCount? BaseCount() => Count;

        // kiln.saves' live altars with a kept class: what the fake keeps, unless a test says otherwise (null: it cannot tell)
        public bool SavesRunning = true;
        public HashSet<EntityId>? Live;
        public IReadOnlyCollection<EntityId>? KeptAltars() => !SavesRunning ? null : Live ?? Kept.Keys.ToHashSet();
    }

    private static readonly EntityId Altar = new(600), Other = new(601);
    private static readonly RulePlayer Host = new(new EntityId(1), 11, null, true), Ann = new(new EntityId(2), 22, null, false),
        Bo = new(new EntityId(3), 33, null, false);

    private static (AltarClassCore Core, Game Game) Make()
    {
        var g = new Game();
        g.Altars.Add(Altar);
        ReportParts(g);
        return (new AltarClassCore(g), g);
    }

    // what the runtime reports from the game's rows (every row on by default: the classes and both parts on)
    private static void ReportParts(Game g)
    {
        var classes = AltarClassRows.Base(RuleZoneSide.Server, g.Row);
        Report(g, AltarClasses.UncountedCapability, AltarClassRows.Uncounted(classes, g.Row, g.Count));
        Report(g, AltarClasses.HiddenCapability, AltarClassRows.Hidden(classes, g.Row));
    }

    private static void Report(Game g, string name, RuleZoneRow row) => g.Rows[name] = new Capability(name, row.State, row.Reason, row.Text, "test");

    [Fact]
    public void AGatedAltarRefusesTheTeleportOfPlayersWhoAreNotExempt()
    {
        var (c, g) = Make();
        g.ExemptBy = (p, x) => p.Entity == Bo.Entity && x.Groups.Contains("staff");
        var r = c.Set("mod-a", Altar, new AltarClass { Name = "Event hub", NoTeleport = true, Exempt = new RuleExemptions { Groups = ["staff"], SteamIds = [44] } });
        Assert.True(r.Ok);
        Assert.True(c.Gates);
        var refused = c.RefusesTeleport(Ann, Altar, dead: false);
        Assert.Equal("Event hub", refused!.DisplayName);
        Assert.Equal("mod-a", refused.Owner);
        Assert.Null(c.RefusesTeleport(Host, Altar, dead: false));                         // the host always passes
        Assert.Null(c.RefusesTeleport(Bo, Altar, dead: false));                           // a staff member
        Assert.Null(c.RefusesTeleport(new RulePlayer(new EntityId(4), 44, null, false), Altar, dead: false));  // a listed SteamID
        Assert.Null(c.RefusesTeleport(Ann, Altar, dead: true));                           // a respawn there stands
        Assert.Null(c.RefusesTeleport(Ann, Other, dead: false));                          // another altar
        g.Loaded.Remove("mod-a");
        Assert.Null(c.RefusesTeleport(Ann, Altar, dead: false));                          // its mod is not loaded
        Assert.False(c.Get(Altar)!.Active);
        // a class without the gate
        g.Loaded.Add("mod-a");
        c.Set("mod-a", Altar, new AltarClass { Name = "Plain" });
        Assert.Null(c.RefusesTeleport(Ann, Altar, dead: false));
        Assert.False(c.Gates);
    }

    [Fact]
    public void TheClassIsKeptWithTheAltarAndFoundAgain()
    {
        var (c, g) = Make();
        c.Set("mod-a", Altar, new AltarClass { Name = "Hub", NoTeleport = true, Exempt = new RuleExemptions { Groups = ["staff"], Permission = "hub.travel", Admins = true } });
        Assert.True(c.Get(Altar)!.Kept);
        var json = g.Kept[Altar];
        // a restart: kiln.saves matches the altar (another entity id now) and hands the value over
        var (c2, _) = Make();
        c2.Loaded(new EntityId(900), json);
        var back = c2.Get(new EntityId(900))!;
        Assert.Equal("mod-a", back.Owner);
        Assert.Equal("Hub", back.Class.Name);
        Assert.True(back.Class.NoTeleport);
        Assert.Equal(new[] { "staff" }, back.Class.Exempt.Groups.ToArray());
        Assert.Equal("hub.travel", back.Class.Exempt.Permission);
        Assert.True(back.Class.Exempt.Admins);
        Assert.True(back.Kept);
        c2.Loaded(new EntityId(901), "{ not json");  // a value that does not read is skipped
        Assert.Null(c2.Get(new EntityId(901)));
        // removed: from the altar's kept data too
        Assert.True(c.Remove(Altar).Ok);
        Assert.False(g.Kept.ContainsKey(Altar));
        Assert.Equal(AltarClassStatus.NotFound, c.Remove(Altar).Status);
        // an altar kiln.saves cannot keep (no saved identity): for this session only
        g.Keeps = false;
        c.Set("mod-a", Altar, new AltarClass());
        Assert.False(c.Get(Altar)!.Kept);
        Assert.Equal($"altar {Altar}", c.Get(Altar)!.DisplayName);
        c.Clear();  // the world's data let go
        Assert.Empty(c.All());
    }

    [Fact]
    public void PartsAreRefusedWithTheirReasonWhereTheirRowsAreOffAndNothingChanges()
    {
        var g = new Game();
        g.Altars.Add(Altar);
        g.Rows["rules.base_count"] = new Capability("rules.base_count", CapabilityState.Unavailable, CapabilityReason.SymbolMissing,
            "rules/BaseCount did not resolve", "sigdb");
        g.Rows["net.entity_hold"] = new Capability("net.entity_hold", CapabilityState.Unavailable, CapabilityReason.SymbolMissing,
            "the game's replication queue is not hooked on this build (feature net.withhold)", "test");
        ReportParts(g);
        var c = new AltarClassCore(g);
        var r = c.Set("mod-a", Altar, new AltarClass { Uncounted = true });
        Assert.Equal(AltarClassStatus.PartUnavailable, r.Status);
        Assert.Contains("rules.altar_classes.uncounted", r.Reason);
        Assert.Contains("needs rules.base_count (rules/BaseCount did not resolve)", r.Reason);
        r = c.Set("mod-a", Altar, new AltarClass { Hidden = true });
        Assert.Equal(AltarClassStatus.PartUnavailable, r.Status);
        Assert.Contains("rules.altar_classes.hidden", r.Reason);
        Assert.Contains("needs net.entity_hold", r.Reason);
        Assert.Empty(c.All());
        Assert.Empty(g.Kept);
        Assert.Equal(AltarClassStatus.NotAnAltar, c.Set("mod-a", Other, new AltarClass()).Status);
        g.BasesReadable = false;
        Assert.Equal(AltarClassStatus.NotAnAltar, c.Set("mod-a", Altar, new AltarClass()).Status);
        Assert.Throws<ArgumentException>(() => c.Set("mod-a", Altar, new AltarClass { Exempt = new RuleExemptions { Permission = " " } }));
    }

    [Fact]
    public void UncountedAltarsStayWithinTheRoomUnderTheGamesBaseStructures()
    {
        var (c, g) = Make();
        var altars = Enumerable.Range(0, 7).Select(i => new EntityId((uint)(610 + i))).ToArray();
        foreach (var a in altars) g.Altars.Add(a);
        // the altar limit 10 of 16: 6 may be left out
        for (var i = 0; i < 6; i++) Assert.True(c.Set("mod-a", altars[i], new AltarClass { Uncounted = true }).Ok);
        var r = c.Set("mod-a", altars[6], new AltarClass { Uncounted = true });
        Assert.Equal(AltarClassStatus.PartUnavailable, r.Status);
        Assert.Contains("Uncounted", r.Reason);
        Assert.Contains("6 altars are left out already", r.Reason);
        Assert.Contains("16 base structures", r.Reason);
        Assert.Null(c.Get(altars[6]));
        Assert.False(g.Kept.ContainsKey(altars[6]));
        Assert.True(c.Set("mod-a", altars[0], new AltarClass { Uncounted = true, Name = "again" }).Ok);  // its own place
        Assert.True(c.Set("mod-a", altars[6], new AltarClass { NoTeleport = true }).Ok);              // a class without the part
        Assert.Equal(altars[..6], c.UncountedAltars());
        g.Loaded.Remove("mod-a");
        Assert.Empty(c.UncountedAltars());                                    // its mod is not loaded: they count again
        g.Loaded.Add("mod-a");
        Assert.True(c.Remove(altars[1]).Ok);
        Assert.Equal(5, c.UncountedAltars().Count);
        // a higher Flame level: the limit 16 reaches the base structures, nothing more may be left out
        g.Count = new AltarBaseCount(AltarBaseCount.Active, 16, 16, 0, "");
        r = c.Set("mod-a", altars[6], new AltarClass { Uncounted = true });
        Assert.Equal(AltarClassStatus.PartUnavailable, r.Status);
        Assert.Contains("altar limit (16)", r.Reason);
        Assert.True(c.Get(altars[6])!.Class is { NoTeleport: true, Uncounted: false });  // unchanged
        g.Count = new AltarBaseCount(AltarBaseCount.Idle, -1, 16, 0, "");
        Assert.Contains("cannot be read", c.Set("mod-a", altars[6], new AltarClass { Uncounted = true }).Reason);
        g.Count = null;
        Assert.Contains("kiln.rules.base_count", c.Set("mod-a", altars[6], new AltarClass { Uncounted = true }).Reason);
        g.Count = new AltarBaseCount(AltarBaseCount.Idle, 10, 16, 6, "");
        Assert.True(c.Set("mod-a", altars[6], new AltarClass { Uncounted = true }).Ok);
    }

    [Fact]
    public void TheRoomSaysHowManyMoreAltarsMayBeLeftOutOfTheCount()
    {
        var (c, g) = Make();
        var altars = Enumerable.Range(0, 7).Select(i => new EntityId((uint)(620 + i))).ToArray();
        foreach (var a in altars) g.Altars.Add(a);
        // the altar limit 10 of 16: 6 may be left out, none is yet
        var room = c.Room();
        Assert.True(room.Available);
        Assert.Equal((6, 6, 0, 0, 10, 16), (room.Room, room.Total, room.Used, room.LeftOut, room.Limit, room.Hard));
        Assert.Null(room.Reason);
        // two marked; the stage took one off the game's count in its last step (the other is not counted by the game yet)
        Assert.True(c.Set("mod-a", altars[0], new AltarClass { Uncounted = true }).Ok);
        Assert.True(c.Set("mod-a", altars[1], new AltarClass { Uncounted = true, Name = "hub" }).Ok);
        Assert.True(c.Set("mod-a", altars[2], new AltarClass { NoTeleport = true }).Ok);  // a class without the part
        g.Count = new AltarBaseCount(AltarBaseCount.Active, 10, 16, 6, "", LeftOut: 1);
        room = c.Room();
        Assert.Equal((4, 6, 2, 1), (room.Room, room.Total, room.Used, room.LeftOut));
        Assert.Null(room.Reason);
        // its mod is not loaded: its altars count again and take no room
        g.Loaded.Remove("mod-a");
        Assert.Equal((6, 0), (c.Room().Room, c.Room().Used));
        g.Loaded.Add("mod-a");
        // the room is full: the same reason Set gives
        for (var i = 2; i < 6; i++) Assert.True(c.Set("mod-a", altars[i], new AltarClass { Uncounted = true }).Ok);
        room = c.Room();
        Assert.True(room.Available);
        Assert.Equal((0, 6, 6), (room.Room, room.Total, room.Used));
        var refused = c.Set("mod-a", altars[6], new AltarClass { Uncounted = true });
        Assert.Equal($"Uncounted: {room.Reason}", refused.Reason);
        Assert.Contains("6 altars are left out already", room.Reason);
        // a higher Flame level: the limit 13 leaves room for 3, the 6 marked stay marked (the stage counts 3 of them again)
        g.Count = new AltarBaseCount(AltarBaseCount.Active, 13, 16, 3, "", LeftOut: 3);
        room = c.Room();
        Assert.Equal((0, 3, 6, 3), (room.Room, room.Total, room.Used, room.LeftOut));
        // the limit reaches the base structures
        g.Count = new AltarBaseCount(AltarBaseCount.Active, 16, 16, 0, "");
        room = c.Room();
        Assert.True(room.Available);
        Assert.Equal((0, 0, 16, 16), (room.Room, room.Total, room.Limit, room.Hard));
        Assert.Contains("altar limit (16)", room.Reason);
        Assert.Contains("16 base structures", room.Reason);
    }

    [Fact]
    public void TheRoomIsUnavailableWithItsReasonAndNeverThrows()
    {
        var (c, g) = Make();
        // the limit cannot be read
        g.Count = new AltarBaseCount(AltarBaseCount.Idle, -1, 16, 0, "");
        var room = c.Room();
        Assert.False(room.Available);
        Assert.Equal((0, 0, -1, 16), (room.Room, room.Total, room.Limit, room.Hard));
        Assert.Equal("the game's altar limit cannot be read now", room.Reason);
        // kiln.rules.base_count is not here (an older Kiln)
        g.Count = null;
        room = c.Room();
        Assert.False(room.Available);
        Assert.Equal((0, -1, -1), (room.Room, room.Limit, room.Hard));
        Assert.Contains("kiln.rules.base_count", room.Reason);
        // the part's row is off: its reason
        g.Count = new AltarBaseCount(AltarBaseCount.Off, -1, -1, 0, "kiln.world has no program wraps here");
        ReportParts(g);
        room = c.Room();
        Assert.False(room.Available);
        Assert.Equal(0, room.Room);
        Assert.Equal("rules.altar_classes.uncounted is off: kiln.world has no program wraps here", room.Reason);
        // a joined game (the server keeps the classes): the classes' row is off, and so is the part
        var joined = AltarClassRows.Base(RuleZoneSide.Joined, g.Row);
        Report(g, AltarClasses.UncountedCapability, AltarClassRows.Uncounted(joined, g.Row, new AltarBaseCount(AltarBaseCount.Idle, 10, 16, 6, "")));
        Assert.Contains("kept by the server", c.Room().Reason);
        // the public call with no game behind it (the TestKit checks it off the tick thread): unavailable with its reason
        room = AltarClasses.Room();
        Assert.False(room.Available);
        Assert.Equal(0, room.Room);
        Assert.False(string.IsNullOrEmpty(room.Reason));
    }

    [Fact]
    public void AHiddenAltarIsSeenOnlyByExemptPlayers()
    {
        var (c, g) = Make();
        g.Altars.Add(Other);
        g.ExemptBy = (p, x) => p.Entity == Bo.Entity && x.Groups.Contains("staff");
        Assert.True(c.Set("mod-a", Altar, new AltarClass { Hidden = true, Exempt = new RuleExemptions { Groups = ["staff"], SteamIds = [44] } }).Ok);
        Assert.True(c.Set("mod-a", Other, new AltarClass { NoTeleport = true }).Ok);
        var dee = new RulePlayer(new EntityId(4), 44, null, false);
        var holds = c.HiddenAltars([Host, Ann, Bo, dee]);
        Assert.Equal(new[] { Altar }, holds.Keys.ToArray());
        Assert.Equal(new[] { Bo.Entity, dee.Entity }, holds[Altar]);         // the host's own game is never held from
        Assert.Empty(c.HiddenAltars([Ann])[Altar]);                          // nobody exempt online: held from every player
        Assert.True(c.Get(Altar)!.Class.Hidden);
        g.Loaded.Remove("mod-a");
        Assert.Empty(c.HiddenAltars([Ann, Bo]));                             // its mod is not loaded: sent as before
    }

    [Fact]
    public void AClassGoesWithItsAltarAndDoesNotPassToANewOneWithTheSameId()
    {
        var (c, g) = Make();
        g.Altars.Add(Other);
        Assert.True(c.Set("mod-a", Altar, new AltarClass { NoTeleport = true, Uncounted = true, Hidden = true }).Ok);
        g.Keeps = false;
        Assert.True(c.Set("mod-a", Other, new AltarClass { NoTeleport = true }).Ok);  // a class for this session only
        g.Keeps = true;
        Assert.Empty(c.Sweep());
        // kiln.saves cannot tell, the bases cannot be read: nothing is dropped
        g.SavesRunning = false;
        g.BasesReadable = false;
        Assert.Empty(c.Sweep());
        g.SavesRunning = true;
        g.BasesReadable = true;
        // the kept altar was destroyed (or its id names another spawn now): kiln.saves dropped its record
        g.Live = [];
        Assert.Equal(new[] { Altar }, c.Sweep());
        Assert.Null(c.Get(Altar));
        Assert.Null(c.RefusesTeleport(Ann, Altar, dead: false));             // a new altar with that id is not gated
        Assert.Empty(c.UncountedAltars());
        Assert.Empty(c.HiddenAltars([Ann]));
        Assert.True(g.Kept.ContainsKey(Altar));                              // kiln.saves' own data is left to kiln.saves
        // the session-only class: its id names no altar any more
        g.Altars.Remove(Other);
        Assert.Equal(new[] { Other }, c.Sweep());
        Assert.Empty(c.All());
        Assert.False(c.Gates);
    }

    [Fact]
    public void AKeptClassGoesOnceItsIdNamesNoAltarEvenBeforeKilnSavesNotices()
    {
        var (c, g) = Make();
        Assert.True(c.Set("mod-a", Altar, new AltarClass { Uncounted = true, Hidden = true }).Ok);
        Assert.Empty(c.Sweep());
        // the altar was destroyed and its id names another entity now; kiln.saves' own check has not run yet
        g.Altars.Remove(Altar);
        Assert.Equal(new[] { Altar }, c.Sweep());
        Assert.Empty(c.UncountedAltars());
        Assert.Empty(c.HiddenAltars([Ann]));
    }

    [Fact]
    public void TheRowsRestOnExactlyTheirInputs()
    {
        Assert.Equal(new[] { "kiln.gameplay", "kiln.build", "kiln.saves" }, AltarClassRows.Inputs);
        Assert.Equal(new[] { "rules.altar_classes", "rules.base_count" }, AltarClassRows.UncountedInputs);
        Assert.Equal(new[] { "rules.altar_classes", "net.entity_hold" }, AltarClassRows.HiddenInputs);
        var rows = new Dictionary<string, Capability>();
        Capability Row(string n) => rows.TryGetValue(n, out var c) ? c : new Capability(n, CapabilityState.Available, CapabilityReason.None, "", "test");
        Capability Off(string n, string text) => new(n, CapabilityState.Unavailable, CapabilityReason.SymbolMissing, text, "test");
        var idle = new AltarBaseCount(AltarBaseCount.Idle, 10, 16, 6, "");
        var on = AltarClassRows.Base(RuleZoneSide.Server, Row);
        Assert.Equal(CapabilityState.Available, on.State);
        Assert.Equal(CapabilityReason.WrongSide, AltarClassRows.Base(RuleZoneSide.Joined, Row).Reason);
        Assert.Equal(CapabilityState.Pending, AltarClassRows.Base(RuleZoneSide.NoWorld, Row).State);
        Assert.Equal(new RuleZoneRow(CapabilityState.Available, CapabilityReason.None, ""), AltarClassRows.Uncounted(on, Row, idle));
        Assert.Equal(new RuleZoneRow(CapabilityState.Available, CapabilityReason.None, ""), AltarClassRows.Hidden(on, Row));
        foreach (var input in AltarClassRows.Inputs)
        {
            rows.Clear();
            rows[input] = new Capability(input, CapabilityState.Unavailable, CapabilityReason.ServiceMissing, "gone", "test");
            var off = AltarClassRows.Base(RuleZoneSide.Server, Row);
            Assert.Equal($"needs {input} (gone)", off.Text);
            Assert.StartsWith("needs rules.altar_classes: needs " + input, AltarClassRows.Uncounted(off, Row, idle).Text);
            Assert.StartsWith("needs rules.altar_classes: needs " + input, AltarClassRows.Hidden(off, Row).Text);
        }
        // each part's own input turns that part off, nothing else
        rows.Clear();
        rows["rules.base_count"] = Off("rules.base_count", "rules/BaseCount did not resolve");
        Assert.Equal(new RuleZoneRow(CapabilityState.Unavailable, CapabilityReason.SymbolMissing, "needs rules.base_count (rules/BaseCount did not resolve)"),
            AltarClassRows.Uncounted(AltarClassRows.Base(RuleZoneSide.Server, Row), Row, idle));
        Assert.Equal(CapabilityState.Available, AltarClassRows.Hidden(AltarClassRows.Base(RuleZoneSide.Server, Row), Row).State);
        Assert.Equal(CapabilityState.Available, AltarClassRows.Base(RuleZoneSide.Server, Row).State);
        rows.Clear();
        rows["net.entity_hold"] = Off("net.entity_hold", "no queue hook");
        Assert.Equal(new RuleZoneRow(CapabilityState.Unavailable, CapabilityReason.SymbolMissing, "needs net.entity_hold (no queue hook)"),
            AltarClassRows.Hidden(AltarClassRows.Base(RuleZoneSide.Server, Row), Row));
        Assert.Equal(CapabilityState.Available, AltarClassRows.Uncounted(AltarClassRows.Base(RuleZoneSide.Server, Row), Row, idle).State);
        // kiln.rules.base_count itself: missing (an older Kiln), off on this build, stopped; pending and active work
        rows.Clear();
        Assert.Equal(CapabilityReason.ServiceOlder, AltarClassRows.Uncounted(on, Row, null).Reason);
        Assert.Equal(new RuleZoneRow(CapabilityState.Unavailable, CapabilityReason.SymbolMissing, "kiln.world has no program wraps here"),
            AltarClassRows.Uncounted(on, Row, new AltarBaseCount(AltarBaseCount.Off, -1, -1, 0, "kiln.world has no program wraps here")));
        Assert.Equal(CapabilityReason.Faulted,
            AltarClassRows.Uncounted(on, Row, new AltarBaseCount(AltarBaseCount.Stopped, 10, 16, 6, "kiln.world stopped the stage")).Reason);
        Assert.Equal(CapabilityState.Available, AltarClassRows.Uncounted(on, Row, idle with { State = AltarBaseCount.Pending }).State);
        Assert.Equal(CapabilityState.Available, AltarClassRows.Uncounted(on, Row, idle with { State = AltarBaseCount.Active }).State);
        // rows no part reads
        foreach (var other in new[] { "kiln.players", "gameplay.zone_overlap", "kiln.combat", "net.withhold", "kiln.net" })
            rows[other] = new Capability(other, CapabilityState.Unavailable, CapabilityReason.ServiceMissing, "gone", "test");
        Assert.Equal(CapabilityState.Available, AltarClassRows.Base(RuleZoneSide.Server, Row).State);
        Assert.Equal(CapabilityState.Available, AltarClassRows.Uncounted(on, Row, idle).State);
        Assert.Equal(CapabilityState.Available, AltarClassRows.Hidden(on, Row).State);
    }
}
