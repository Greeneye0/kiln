// SPDX-License-Identifier: MIT
// Base members and the building right (since 0.2.0-dev.32.16, Kiln Shaper K12), offline on a fake kiln.stations: records by a
// Flame Altar's own id, kept in kiln/data/kiln-bases/members.json (or only for the session), the defined refusals, a broken file
// failing closed, the two rows, and Bases.MayBuild's answers from the membership and the user group's EditBase right.
using System.Text.Json.Nodes;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.StationsTests;

public sealed unsafe class BaseMembersTests : IDisposable
{
    private const ulong Ann = 76561198000000001, Bo = 76561198000000002, Cy = 76561198000000003;
    private static readonly Guid A1 = StationsTests.AltarGuid, A2 = Guid.Parse("ffffffff-0102-0304-0506-0708090a0b0c");
    private static readonly BaseId Altar1 = new(A1), Altar2 = new(A2);
    private readonly StationsTests.Fake _fake = new();
    private DateTimeOffset _now = new(2026, 12, 3, 20, 0, 0, TimeSpan.Zero);

    public BaseMembersTests()
    {
        StationsCore.UseBackend(_fake);
        BaseMembersCore.Clock = () => _now;
        // one base made of two altar zones (A1, A2), over x and z -10..10
        var b = new StationsNative.Base
        {
            Size = (uint)sizeof(StationsNative.Base), Index = 0, AltarCount = 2, ZoneCount = 2,
            Min = new StationsNative.Vec3 { X = -10, Y = -5, Z = -10 }, Max = new StationsNative.Vec3 { X = 10, Y = 30, Z = 10 },
        };
        b.Id = StationsNative.IdOf(A1);
        b.Altars[0] = 900;
        b.Altars[1] = 901;
        var a1 = A1.ToByteArray();
        var a2 = A2.ToByteArray();
        for (var i = 0; i < 16; i++)
        {
            b.AltarIds[i] = a1[i];
            b.AltarIds[16 + i] = a2[i];
        }
        _fake.BaseRows.Add(b);
    }

    public void Dispose()
    {
        StationsCore.UseBackend(null);
        BaseMembersCore.ResetForTests();
    }

    private static KilnHarness Kiln(bool stations = true, bool records = true)
    {
        var k = new KilnHarness();
        k.Capabilities.Override(Stations.ReadCapability, stations);
        k.Capabilities.Override("players.records", records);
        return k;
    }

    private static string FileOf(KilnHarness k) => Path.Combine(k.KilnDirectory, "data", "kiln-bases", "members.json");

    private static Player P(ulong steamId, PlayerPermissions rights = PlayerPermissions.EditBase, bool known = true) => new()
    {
        Entity = new EntityId(1), Name = "Ann", SteamId = steamId, State = PlayerState.InGame, Permissions = rights, PermissionsKnown = known,
    };

    private static readonly WorldPosition InBase = new(1, 0, 1), Outside = new(100, 0, 1);

    [Fact]
    public void A_big_base_s_members_are_found_by_any_of_its_altars()
    {
        // 0.2.0-dev.33.18: a base of 40 altars lists them all, so a membership kept by its 30th altar is the base's
        var (record, rows) = StationsTests.BigBase(1, 40);
        _fake.BaseRows.Add(record);
        _fake.AltarRows[1] = rows;
        _fake.AltarsOn = true;
        using var kiln = Kiln();
        var thirtieth = new BaseId(StationsNative.GuidOf(rows[29].Id));
        Assert.True(kiln.Run(() => BaseMembers.Set(thirtieth, Ann, [Bo])).Ok);
        var big = kiln.Run(() => Bases.At(new WorldPosition(210, 0, 0)))!;
        Assert.Equal(40, big.Altars.Count);
        Assert.Equal(thirtieth, BaseMembers.Of(big)?.Altar);
        Assert.Equal(BaseBuildAnswer.Member, kiln.Run(() => Bases.MayBuild(P(Bo), new WorldPosition(210, 0, 0))).Answer);
    }

    [Fact]
    public void A_base_s_members_are_kept_by_its_altar_and_read_back_from_the_file()
    {
        using var kiln = Kiln();
        Assert.True(BaseMembers.Available);
        var r = kiln.Run(() => BaseMembers.Set(Altar2, Ann, [Bo, Ann, Bo, Cy]));
        Assert.True(r.Ok, r.Reason);
        Assert.Equal(BaseMembershipRefusal.None, r.Refusal);
        var m = r.Membership!;
        Assert.Equal((Altar2, Ann, true, _now), (m.Altar, m.Owner, m.Kept, m.Changed));
        Assert.Equal([Bo, Cy], m.Members);  // the owner is not repeated, each member once, in the order given
        Assert.True(m.Has(Ann) && m.Has(Bo) && m.Has(Cy));
        Assert.False(m.Has(0) || m.Has(76561198000000009));
        Assert.False(string.IsNullOrEmpty(m.DisplayName));
        Assert.Same(m, BaseMembers.Get(Altar2));
        Assert.Null(BaseMembers.Get(Altar1));
        // a base's record is the first of its altars that has one (the base's id changes when an altar comes or goes)
        var info = kiln.Run(() => Bases.At(InBase))!;
        Assert.Equal(Altar1, info.Id);
        Assert.Same(m, BaseMembers.Of(info));
        Assert.Equal([m], BaseMembers.All);
        // kept in the file, by altar; read back by a new store
        var row = Assert.Single(JsonNode.Parse(File.ReadAllText(FileOf(kiln)))!["bases"]!.AsArray())!;
        Assert.Equal(A2.ToString(), row["altar"]!.GetValue<string>());
        Assert.Equal(Ann.ToString(), row["owner"]!.GetValue<string>());
        BaseMembersCore.ResetForTests();
        var back = BaseMembers.Get(Altar2)!;
        Assert.Equal((Ann, true), (back.Owner, back.Kept));
        Assert.Equal([Bo, Cy], back.Members);
        Assert.Equal(m.By, back.By);
        // removed: gone from the file too
        var gone = kiln.Run(() => BaseMembers.Remove(Altar2));
        Assert.True(gone.Ok);
        Assert.Equal(Ann, gone.Membership!.Owner);
        Assert.Null(BaseMembers.Get(Altar2));
        Assert.Empty(JsonNode.Parse(File.ReadAllText(FileOf(kiln)))!["bases"]!.AsArray());
        var again = kiln.Run(() => BaseMembers.Remove(Altar2));
        Assert.Equal((false, BaseMembershipRefusal.NotFound), (again.Ok, again.Refusal));
        Assert.False(string.IsNullOrEmpty(again.Reason));
    }

    [Fact]
    public void A_record_the_writer_keeps_itself_stays_out_of_Kiln_s_file()
    {
        using var kiln = Kiln();
        kiln.Run(() => BaseMembers.Set(Altar1, Ann, []));
        Assert.Contains(A1.ToString(), File.ReadAllText(FileOf(kiln)));
        // a session record over a kept one: the kept one leaves the file (the writer keeps the newer one itself)
        var r = kiln.Run(() => BaseMembers.Set(Altar1, 0, [Bo], keep: false));
        Assert.True(r.Ok, r.Reason);
        Assert.False(r.Membership!.Kept);
        Assert.Equal(0UL, r.Membership.Owner);
        Assert.DoesNotContain(A1.ToString(), File.ReadAllText(FileOf(kiln)));
        Assert.Equal([Bo], BaseMembers.Get(Altar1)!.Members);
        // and after a restart it is gone
        BaseMembersCore.ResetForTests();
        Assert.Null(BaseMembers.Get(Altar1));
    }

    [Fact]
    public void Writes_check_their_arguments_and_the_tick_thread_and_refuse_with_a_reason()
    {
        using var kiln = Kiln();
        Assert.Throws<ArgumentException>(() => kiln.Run(() => BaseMembers.Set(BaseId.None, Ann, [])));
        Assert.Throws<ArgumentException>(() => kiln.Run(() => BaseMembers.Set(Altar1, Ann, [0])));
        Assert.Throws<ArgumentException>(() => kiln.Run(() => BaseMembers.Set(Altar1, 0, [])));  // nobody: Remove takes a record away
        Assert.Throws<ArgumentException>(() => kiln.Run(() => BaseMembers.Set(Altar1, 0,
            Enumerable.Range(1, BaseMembers.MaxMembers + 1).Select(i => (ulong)i).ToArray())));
        Assert.Throws<ArgumentNullException>(() => kiln.Run(() => BaseMembers.Set(Altar1, Ann, null!)));
        Assert.Throws<InvalidOperationException>(() => BaseMembers.Set(Altar1, Ann, []));  // not the tick thread
        Assert.Throws<InvalidOperationException>(() => BaseMembers.Remove(Altar1));
        Assert.Empty(BaseMembers.All);
        // full: a new base is refused, a kept one can still change
        BaseMembersCore.MaxRecords = 1;
        Assert.True(kiln.Run(() => BaseMembers.Set(Altar1, Ann, [])).Ok);
        var full = kiln.Run(() => BaseMembers.Set(Altar2, Bo, []));
        Assert.Equal((false, BaseMembershipRefusal.Full), (full.Ok, full.Refusal));
        Assert.Contains("1", full.Reason);
        Assert.True(kiln.Run(() => BaseMembers.Set(Altar1, Bo, [])).Ok);
        // the file cannot be written: refused, and nothing changed (in memory or on disk)
        BaseMembersCore.MaxRecords = 4096;
        var before = File.ReadAllText(FileOf(kiln));
        Directory.CreateDirectory(FileOf(kiln) + ".tmp");  // the temporary file cannot be made
        var notSaved = kiln.Run(() => BaseMembers.Set(Altar2, Cy, []));
        Assert.Equal((false, BaseMembershipRefusal.NotSaved), (notSaved.Ok, notSaved.Refusal));
        Assert.Null(BaseMembers.Get(Altar2));
        Assert.Equal(before, File.ReadAllText(FileOf(kiln)));
        var notRemoved = kiln.Run(() => BaseMembers.Remove(Altar1));
        Assert.Equal((false, BaseMembershipRefusal.NotSaved), (notRemoved.Ok, notRemoved.Refusal));
        Assert.Equal(Bo, BaseMembers.Get(Altar1)!.Owner);
        // a session record needs no file
        Assert.True(kiln.Run(() => BaseMembers.Set(Altar2, Cy, [], keep: false)).Ok);
    }

    [Fact]
    public void A_broken_file_is_left_as_it_is_and_turns_both_rows_off()
    {
        using var kiln = Kiln();
        Directory.CreateDirectory(Path.GetDirectoryName(FileOf(kiln))!);
        File.WriteAllText(FileOf(kiln), "{ not json");
        BaseMembersCore.ResetForTests();
        Assert.False(BaseMembers.Available);
        var row = Capabilities.Get(BaseMembers.Capability);
        Assert.Equal((CapabilityState.Unavailable, CapabilityReason.Faulted), (row.State, row.Reason));
        Assert.Contains("members.json", row.ReasonText);
        Assert.False(Bases.MayBuildAvailable);
        Assert.Equal(BaseMembers.Capability, kiln.Run(() => Assert.Throws<KilnUnavailableException>(() => BaseMembers.Get(Altar1))).Capability);
        Assert.Equal(BaseMembers.Capability, kiln.Run(() => Assert.Throws<KilnUnavailableException>(() => BaseMembers.Set(Altar1, Ann, []))).Capability);
        // fail closed: no "unowned" answer while the records cannot be read
        Assert.Equal(Bases.MayBuildCapability, kiln.Run(() => Assert.Throws<KilnUnavailableException>(() => Bases.MayBuild(P(Ann), InBase))).Capability);
        Assert.Equal("{ not json", File.ReadAllText(FileOf(kiln)));
    }

    [Fact]
    public void A_file_with_one_bad_row_is_read_for_none_of_its_rows()
    {
        using var kiln = Kiln();
        Directory.CreateDirectory(Path.GetDirectoryName(FileOf(kiln))!);
        // the first row is good; the second names a member null: nothing of the file is answered, not even the first row
        File.WriteAllText(FileOf(kiln), $$$"""{"format":1,"bases":[{"altar":"{{{A1}}}","owner":"{{{Ann}}}","members":[]},{"altar":"{{{A2}}}","owner":"{{{Bo}}}","members":[null]}]}""");
        BaseMembersCore.ResetForTests();
        Assert.False(BaseMembers.Available);
        Assert.Equal(CapabilityReason.Faulted, Capabilities.Get(BaseMembers.Capability).Reason);
        Assert.Null(BaseMembersCore.Store.Get(Altar1));
    }

    // work-49 decision (k12 review): the caps hold on read too; a file over them is broken, like a corrupt one
    [Fact]
    public void A_file_over_the_caps_is_broken_and_names_the_cap()
    {
        using var kiln = Kiln();
        Directory.CreateDirectory(Path.GetDirectoryName(FileOf(kiln))!);
        var many = string.Join(",", Enumerable.Range(1, BaseMembers.MaxMembers + 1).Select(i => $"\"{76561198000001000UL + (ulong)i}\""));
        File.WriteAllText(FileOf(kiln), $$$"""{"format":1,"bases":[{"altar":"{{{A1}}}","owner":"{{{Ann}}}","members":[{{{many}}}]}]}""");
        BaseMembersCore.ResetForTests();
        Assert.False(BaseMembers.Available);
        var row = Capabilities.Get(BaseMembers.Capability);
        Assert.Equal(CapabilityReason.Faulted, row.Reason);
        Assert.Contains($"{BaseMembers.MaxMembers} members", row.ReasonText);
        Assert.Equal(Bases.MayBuildCapability, kiln.Run(() => Assert.Throws<KilnUnavailableException>(() => Bases.MayBuild(P(Ann), InBase))).Capability);

        var rows = string.Join(",", Enumerable.Range(1, BaseMembers.MaxRecords + 1)
            .Select(i => $$$"""{"altar":"{{{new Guid(i, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1)}}}","owner":"{{{Ann}}}"}"""));
        File.WriteAllText(FileOf(kiln), $$$"""{"format":1,"bases":[{{{rows}}}]}""");
        BaseMembersCore.ResetForTests();
        Assert.False(BaseMembers.Available);
        row = Capabilities.Get(BaseMembers.Capability);
        Assert.Equal(CapabilityReason.Faulted, row.Reason);
        Assert.Contains($"{BaseMembers.MaxRecords}", row.ReasonText);
        Assert.Null(BaseMembersCore.Store.Get(new BaseId(new Guid(1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1))));
        // at the caps: read
        var at = string.Join(",", Enumerable.Range(1, BaseMembers.MaxMembers).Select(i => $"\"{76561198000001000UL + (ulong)i}\""));
        File.WriteAllText(FileOf(kiln), $$$"""{"format":1,"bases":[{"altar":"{{{A1}}}","owner":"{{{Ann}}}","members":[{{{at}}}]}]}""");
        BaseMembersCore.ResetForTests();
        Assert.True(BaseMembers.Available);
        Assert.Equal(BaseMembers.MaxMembers, BaseMembers.Get(Altar1)!.Members.Count);
    }

    [Fact]
    public void Both_rows_need_the_bases_read()
    {
        using var kiln = Kiln(stations: false);
        Assert.False(BaseMembers.Available);
        Assert.Contains("stations.read", Capabilities.Why(BaseMembers.Capability));
        Assert.False(Bases.MayBuildAvailable);
        Assert.Contains("stations.read", Capabilities.Why(Bases.MayBuildCapability));
        Assert.Equal(BaseMembers.Capability, kiln.Run(() => Assert.Throws<KilnUnavailableException>(() => BaseMembers.Set(Altar1, Ann, []))).Capability);
    }

    [Fact]
    public void MayBuild_s_row_also_needs_the_players_user_group_rights()
    {
        using var kiln = Kiln(records: false);
        Assert.True(BaseMembers.Available);  // the store does not need the players' records
        Assert.False(Bases.MayBuildAvailable);
        Assert.Contains("players.records", Capabilities.Why(Bases.MayBuildCapability));
        Assert.Equal(Bases.MayBuildCapability, kiln.Run(() => Assert.Throws<KilnUnavailableException>(() => Bases.MayBuild(P(Ann), InBase))).Capability);
    }

    [Fact]
    public void A_joined_client_has_no_members_to_read_or_write()
    {
        using var kiln = Kiln();
        Assert.True(BaseMembers.Available);
        Assert.True(Bases.MayBuildAvailable);
        var info = kiln.Run(() => Bases.At(InBase))!;  // a base found while the server world was here
        _fake.State = null;  // no server world here (a joined client): the bases cannot be read
        Assert.False(Bases.MayBuildAvailable);
        Assert.False(BaseMembers.Available);  // nor the members: "none" would be wrong, the server keeps them
        Assert.Equal(BaseMembers.Capability, kiln.Run(() => Assert.Throws<KilnUnavailableException>(() => BaseMembers.Get(Altar1))).Capability);
        Assert.Equal(BaseMembers.Capability, kiln.Run(() => Assert.Throws<KilnUnavailableException>(() => BaseMembers.Set(Altar1, Ann, []))).Capability);
        // review: MayBuild refuses there too, also for a base already found (never "unowned, allowed" from an empty store)
        Assert.Equal(Bases.MayBuildCapability, kiln.Run(() => Assert.Throws<KilnUnavailableException>(() => Bases.MayBuild(P(Ann), info))).Capability);
        kiln.Run(() => Assert.Throws<KilnUnavailableException>(() => Bases.MayBuild(P(Ann), InBase)));
    }

    [Fact]
    public void A_broken_file_fixed_or_removed_is_read_again_without_a_restart()
    {
        using var kiln = Kiln();
        Directory.CreateDirectory(Path.GetDirectoryName(FileOf(kiln))!);
        File.WriteAllText(FileOf(kiln), "{ not json");
        BaseMembersCore.ResetForTests();
        Assert.False(BaseMembers.Available);
        // the operator fixes it: the rows' next refresh reads it again
        File.WriteAllText(FileOf(kiln), $$$"""{"format":1,"bases":[{"altar":"{{{A1}}}","owner":"{{{Ann}}}","members":["{{{Bo}}}"]}]}""");
        BaseMembersCore.RefreshRows();
        Assert.True(BaseMembers.Available);
        Assert.True(Bases.MayBuildAvailable);
        Assert.Equal(Ann, BaseMembers.Get(Altar1)!.Owner);
        Assert.Equal(BaseBuildAnswer.NotMember, kiln.Run(() => Bases.MayBuild(P(Cy), InBase)).Answer);
        // broken at a start again (a store that read its file keeps what it read), then removed
        File.WriteAllText(FileOf(kiln), "{ not json either");
        BaseMembersCore.ResetForTests();
        Assert.False(BaseMembers.Available);
        // removed: no members, both rows on
        File.Delete(FileOf(kiln));
        BaseMembersCore.RefreshRows();
        Assert.True(BaseMembers.Available);
        Assert.Empty(BaseMembers.All);
        Assert.True(kiln.Run(() => BaseMembers.Set(Altar1, Bo, [])).Ok);
    }

    [Fact]
    public void MayBuild_combines_the_base_s_members_with_the_user_group_s_base_right()
    {
        using var kiln = Kiln();
        BaseBuildCheck Ask(Player p, WorldPosition at) => kiln.Run(() => Bases.MayBuild(p, at));

        // no base there: the base right does not apply
        var outside = Ask(P(Cy, PlayerPermissions.None), Outside);
        Assert.Equal((true, BaseBuildAnswer.NotInBase), (outside.Allowed, outside.Answer));
        Assert.Null(outside.Base);
        Assert.False(string.IsNullOrEmpty(outside.DisplayName));
        // nobody keeps members for the base: the game's own rule, the user group's right
        var unowned = Ask(P(Cy), InBase);
        Assert.Equal((true, BaseBuildAnswer.Unowned), (unowned.Allowed, unowned.Answer));
        Assert.Equal(Altar1, unowned.Base!.Id);
        Assert.Null(unowned.Membership);
        Assert.False(string.IsNullOrEmpty(unowned.Reason));
        Assert.False(string.IsNullOrEmpty(unowned.DisplayName));
        var noRight = Ask(P(Cy, PlayerPermissions.EditWorld), InBase);
        Assert.Equal((false, BaseBuildAnswer.NoGroupRight), (noRight.Allowed, noRight.Answer));
        var unknown = Ask(P(Cy, PlayerPermissions.None, known: false), InBase);
        Assert.Equal((false, BaseBuildAnswer.GroupRightUnknown), (unknown.Allowed, unknown.Answer));  // fail closed

        // members kept on the base's second altar
        kiln.Run(() => BaseMembers.Set(Altar2, Ann, [Bo]));
        var owner = Ask(P(Ann), InBase);
        Assert.Equal((true, BaseBuildAnswer.Owner), (owner.Allowed, owner.Answer));
        Assert.Equal(Altar2, owner.Membership!.Altar);
        Assert.Equal((true, BaseBuildAnswer.Member), (Ask(P(Bo), InBase).Allowed, Ask(P(Bo), InBase).Answer));
        var stranger = Ask(P(Cy), InBase);
        Assert.Equal((false, BaseBuildAnswer.NotMember), (stranger.Allowed, stranger.Answer));
        var noSteam = Ask(P(0), InBase);
        Assert.Equal((false, BaseBuildAnswer.NotMember), (noSteam.Allowed, noSteam.Answer));
        Assert.Contains("Steam id", noSteam.Reason);
        // a member whose user group may not edit bases still may not
        Assert.Equal(BaseBuildAnswer.NoGroupRight, Ask(P(Bo, PlayerPermissions.EditWorld), InBase).Answer);
        // the base itself instead of a position
        var info = kiln.Run(() => Bases.At(InBase))!;
        Assert.Equal(BaseBuildAnswer.Member, kiln.Run(() => Bases.MayBuild(P(Bo), info)).Answer);
        Assert.Equal(BaseBuildAnswer.NotMember, kiln.Run(() => Bases.MayBuild(P(Cy), info)).Answer);
        // the calls' own checks
        Assert.Throws<ArgumentNullException>(() => kiln.Run(() => Bases.MayBuild(null!, InBase)));
        Assert.Throws<ArgumentNullException>(() => kiln.Run(() => Bases.MayBuild(P(Ann), (BaseInfo)null!)));
        Assert.Throws<InvalidOperationException>(() => Bases.MayBuild(P(Ann), InBase));  // not the tick thread
    }
}
