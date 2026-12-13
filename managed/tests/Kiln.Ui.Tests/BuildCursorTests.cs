// SPDX-License-Identifier: MIT
// Kiln.BuildCursor (since 0.2.0-dev.32.16): the binding (kiln_client_build_cursor.h byte for byte), the end rules (world,
// game screens, death), the target's checks, and a session's life against a fake host: what it sends (the mod's owner, the
// session, the normalised target), one session at a time, its ends (closed, a game screen, death, the world, the mod's
// unload, the native service's own ends: the world, a fault) with OnEnd as the mod, and the refusals with their reasons.
// No game: the write into the game's cursor result is native/core/tests/client_build_cursor_test.cpp's.
using System.Numerics;
using Kiln.FakeUi;
using Xunit;

namespace Kiln.BuildCursorTests;

[Collection(UiSerial.Name)]
public sealed unsafe class BuildCursorTests : IDisposable
{
    private static readonly EntityId Player = new(17);
    private readonly FakeHost _host = new();
    private readonly ModContext _mod = HostAccess.CreateContext(new ModInfo("shaper", "Shaper", "1.0.0", "."), 93, ".");

    public BuildCursorTests() => BuildCursor.ResetForTests(_host);

    public void Dispose() => BuildCursor.ResetForTests(new BuildCursorGameHost());

    private BuildCursorSession Begin(BuildCursorOptions? o = null)
    {
        var previous = HostAccess.Current;
        HostAccess.Current = _mod;
        try
        {
            return BuildCursor.Begin(o);
        }
        finally
        {
            HostAccess.Current = previous;
        }
    }

    private static int Offset<T>(T* start, void* field) where T : unmanaged => (int)((byte*)field - (byte*)start);

    [Fact]
    public void The_binding_is_kiln_client_build_cursor_h_byte_for_byte()
    {
        Assert.Equal(48, sizeof(BuildCursorNative.Target));
        Assert.Equal(32, sizeof(BuildCursorNative.Status));
        Assert.Equal(40, sizeof(BuildCursorNative.Table));
        var g = default(BuildCursorNative.Target);
        Assert.Equal(4, Offset(&g, &g.Flags));
        Assert.Equal(8, Offset(&g, g.Position));
        Assert.Equal(32, Offset(&g, g.Normal));
        Assert.Equal(44, Offset(&g, &g.Reserved));
        var s = default(BuildCursorNative.Status);
        Assert.Equal(4, Offset(&s, &s.State));
        Assert.Equal(8, Offset(&s, &s.EndReason));
        Assert.Equal(12, Offset(&s, &s.ClientSession));
        Assert.Equal(16, Offset(&s, &s.HasTarget));
        Assert.Equal(24, Offset(&s, &s.Applied));
        var t = default(BuildCursorNative.Table);
        Assert.Equal(8, Offset(&t, &t.Begin));
        Assert.Equal(16, Offset(&t, &t.Set));
        Assert.Equal(24, Offset(&t, &t.End));
        Assert.Equal(32, Offset(&t, &t.GetStatus));
        // the header's codes and the end reasons (KILN_BUILD_CURSOR_END_*)
        Assert.Equal((200, 201, 1u, 0u, 1u, 2u), (BuildCursorNative.Busy, BuildCursorNative.Stale, BuildCursorNative.TargetSet,
            BuildCursorNative.StateUnknown, BuildCursorNative.StateActive, BuildCursorNative.StateEnded));
        Assert.Equal(new uint[] { 0, 1, 2, 3, 4, 5, 6 }, Enum.GetValues<BuildCursorEnd>().Select(v => (uint)v));
    }

    [Fact]
    public void A_snapped_target_can_supply_its_actual_material()
    {
        using var session = Begin();
        var at = new WorldPosition(10, 3, 12);
        Assert.True(session.SetTargetWithMaterial(at, Vector3.UnitY * 4, material: 63));
        Assert.Equal((93ul, 7ul, at, Vector3.UnitY, (byte?)63), Assert.Single(_host.Sets));
        Assert.True(session.SetTargetWithMaterial(at, Vector3.UnitY, 0));
        Assert.True(session.SetTargetWithMaterial(at, Vector3.UnitY, null));
        Assert.True(session.SetTargetWithMaterial(at, Vector3.UnitY, 255));
        // Existing mods can still infer the delegate type of the original method group.
        var setTarget = session.SetTarget;
        Assert.True(setTarget(at, Vector3.UnitY));
        Assert.Equal(new byte?[] { 63, 0, null, 255, null }, _host.Sets.Select(s => s.Material));
    }

    [Fact]
    public void SetTarget_leaves_material_automatic_while_SetTargetWithMaterial_carries_the_explicit_byte()
    {
        using var session = Begin();
        var moved = new WorldPosition(11.25, 100.5, 12.25);
        // SetTarget (and SetTargetWithMaterial with null) leaves the explicit material flag unset so the native
        // client cursor reads the real terrain material from the live client voxel world.
        Assert.True(session.SetTarget(moved, new Vector3(0, 3, 0)));
        Assert.True(session.SetTargetWithMaterial(moved, Vector3.UnitY, null));
        // Explicit material (including 0) sets KILN_BUILD_CURSOR_TARGET_MATERIAL and overrides automatic sampling.
        Assert.True(session.SetTargetWithMaterial(moved, Vector3.UnitY, 63));
        Assert.True(session.SetTargetWithMaterial(moved, Vector3.UnitY, 0));

        Assert.Equal(4, _host.Sets.Count);
        Assert.Equal((93ul, 7ul, moved, Vector3.UnitY, (byte?)null), _host.Sets[0]);
        Assert.Equal((93ul, 7ul, moved, Vector3.UnitY, (byte?)null), _host.Sets[1]);
        Assert.Equal((93ul, 7ul, moved, Vector3.UnitY, (byte?)63), _host.Sets[2]);
        Assert.Equal((93ul, 7ul, moved, Vector3.UnitY, (byte?)0), _host.Sets[3]);

        var autoPacked = BuildCursorGameHost.PackTarget(moved, Vector3.UnitY, null);
        var explicitPacked = BuildCursorGameHost.PackTarget(moved, Vector3.UnitY, 63);
        var zeroPacked = BuildCursorGameHost.PackTarget(moved, Vector3.UnitY, 0);
        Assert.Equal((BuildCursorNative.TargetSet, 0u), (autoPacked.Flags, autoPacked.Reserved));
        Assert.Equal((BuildCursorNative.TargetSet | BuildCursorNative.TargetMaterial, 63u), (explicitPacked.Flags, explicitPacked.Reserved));
        Assert.Equal((BuildCursorNative.TargetSet | BuildCursorNative.TargetMaterial, 0u), (zeroPacked.Flags, zeroPacked.Reserved));
    }

    [Fact]
    public void Ground_hit_uses_the_voxel_byte_with_a_finite_surface_normal()
    {
        using var session = Begin();
        // A ray carries a 32-bit material ID as well as the packed voxel. Only the cell supplies the cursor byte.
        var surface = new VoxelRayHit(new WorldPosition(11, 3, 12), 0.25, Material: 0x2f2607aa, Voxel: 0xff3f);
        byte soil = (byte)(surface.Voxel & 0xff);
        Assert.True(session.SetTargetWithMaterial(surface.Position, Vector3.UnitY * float.MaxValue, material: soil));
        Assert.Equal((93ul, 7ul, surface.Position, Vector3.UnitY, (byte?)63), Assert.Single(_host.Sets));
    }

    [Fact]
    public void Material_uses_the_low_byte_and_the_presence_flag_even_for_zero()
    {
        var at = new WorldPosition(10, 3, 12);
        foreach (byte? material in new byte?[] { null, 0, 63, 255 })
        {
            var packed = BuildCursorGameHost.PackTarget(at, Vector3.UnitY, material);
            Assert.Equal(48u, packed.Size);
            Assert.Equal(material.HasValue ? 3u : 1u, packed.Flags);
            Assert.Equal((uint)material.GetValueOrDefault(), packed.Reserved);
            Assert.Equal((at.X, at.Y, at.Z), (packed.Position[0], packed.Position[1], packed.Position[2]));
            Assert.Equal((0f, 1f, 0f), (packed.Normal[0], packed.Normal[1], packed.Normal[2]));
        }
    }

    [Fact]
    public void A_refused_material_change_preserves_the_previous_target_until_cleared()
    {
        using var session = Begin();
        var at = new WorldPosition(10, 3, 12);
        Assert.True(session.SetTarget(at, Vector3.UnitY));
        Assert.Throws<ArgumentOutOfRangeException>(() => session.SetTargetWithMaterial(at, Vector3.Zero, 63));
        Assert.Throws<ArgumentOutOfRangeException>(() => session.SetTargetWithMaterial(new WorldPosition(double.NaN, 3, 12), Vector3.UnitY, 63));
        _host.SetRc = BuildCursorNative.InvalidArgument; // an older v1 host refuses the new flag
        Assert.False(session.SetTargetWithMaterial(new WorldPosition(11, 3, 12), Vector3.UnitX, 63));
        Assert.True(session.Active);
        Assert.Equal(at, session.Target);
        Assert.Equal(Vector3.UnitY, session.TargetNormal);
        session.ClearTarget();
        Assert.Null(session.Target);
        _host.SetRc = BuildCursorNative.Stale;
        _host.State = (BuildCursorNative.StateEnded, (uint)BuildCursorEnd.World);
        Assert.False(session.SetTargetWithMaterial(at, Vector3.UnitY, 63));
        Assert.Equal(BuildCursorEnd.World, session.Ended);
        _host.SetRc = BuildCursorNative.Ok;
        Assert.False(session.SetTargetWithMaterial(at, Vector3.UnitY, 63));
        Assert.Single(_host.Sets);
    }

    [Fact]
    public void The_end_rules_world_first_then_a_screen_then_death()
    {
        BuildCursorFacts F(bool inGame = true, uint world = 3, uint player = 17, ScreenKind? screen = ScreenKind.InGame, bool? dead = false) =>
            new(inGame, world, new EntityId(player), screen, dead);
        Assert.Null(BuildCursor.EndFor(F(), 3, Player));
        Assert.Null(BuildCursor.EndFor(F(screen: null, dead: null), 3, Player));  // unknown: nothing ends
        Assert.Equal(BuildCursorEnd.World, BuildCursor.EndFor(F(inGame: false), 3, Player));
        Assert.Equal(BuildCursorEnd.World, BuildCursor.EndFor(F(world: 0), 3, Player));
        Assert.Equal(BuildCursorEnd.World, BuildCursor.EndFor(F(world: 4), 3, Player));
        Assert.Equal(BuildCursorEnd.World, BuildCursor.EndFor(F(player: 18), 3, Player));
        Assert.Equal(BuildCursorEnd.World, BuildCursor.EndFor(F(player: 0), 3, Player));
        foreach (var k in new[] { ScreenKind.MainMenu, ScreenKind.Loading, ScreenKind.Title, ScreenKind.None })
            Assert.Equal(BuildCursorEnd.World, BuildCursor.EndFor(F(screen: k), 3, Player));
        foreach (var k in new[] { ScreenKind.PauseMenu, ScreenKind.Inventory, ScreenKind.Map, ScreenKind.Storage, ScreenKind.Chat,
                     ScreenKind.Dialog, ScreenKind.Crafting, ScreenKind.Other })
            Assert.Equal(BuildCursorEnd.GameMenu, BuildCursor.EndFor(F(screen: k), 3, Player));
        Assert.Equal(BuildCursorEnd.Death, BuildCursor.EndFor(F(dead: true), 3, Player));
        Assert.Equal(BuildCursorEnd.World, BuildCursor.EndFor(F(world: 4, screen: ScreenKind.Map, dead: true), 3, Player));
    }

    [Fact]
    public void A_target_must_be_finite_inside_the_worlds_range_with_a_normal_and_is_sent_normalised()
    {
        var s = Begin();
        Assert.True(s.Ok && s.Active, s.Reason);
        Assert.Null(s.Target);
        foreach (var bad in new[] { double.NaN, double.PositiveInfinity, 2147483648.0, -2147483648.0 })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => s.SetTarget(new WorldPosition(bad, 0, 0), Vector3.UnitY));
            Assert.Throws<ArgumentOutOfRangeException>(() => s.SetTarget(new WorldPosition(0, 0, bad), Vector3.UnitY));
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => s.SetTarget(new WorldPosition(1, 2, 3), Vector3.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => s.SetTarget(new WorldPosition(1, 2, 3), new Vector3(float.NaN, 1, 0)));
        Assert.Empty(_host.Sets);

        var at = new WorldPosition(10.5, -2, 2147483647.0);
        Assert.True(s.SetTarget(at, new Vector3(0, 0, -4)));
        Assert.Equal([(93ul, 7ul, at, -Vector3.UnitZ, (byte?)null)], _host.Sets);
        Assert.Equal(at, s.Target);
        Assert.Equal(-Vector3.UnitZ, s.TargetNormal);
        _host.Applied = 12;
        Assert.Equal(12ul, s.Applied);

        s.ClearTarget();
        Assert.Equal(["begin 93", "ticks", "clear 93 7"], _host.Calls);
        Assert.Null(s.Target);
        Assert.Null(s.TargetNormal);
        Assert.True(s.Active, "clearing keeps the session");
    }

    [Fact]
    public void A_session_ends_when_closed_once_with_OnEnd_as_the_mod_and_the_next_may_begin()
    {
        var ends = new List<(BuildCursorEnd Why, ModContext? As)>();
        var s = Begin(new BuildCursorOptions { DisplayName = "Wand", OnEnd = e => ends.Add((e, HostAccess.Current)) });
        Assert.Equal("Wand", s.DisplayName);
        Assert.True(s.SetTarget(new WorldPosition(1, 2, 3), Vector3.UnitY));
        s.Dispose();
        s.Dispose();
        Assert.False(s.Active);
        Assert.Equal(BuildCursorEnd.Closed, s.Ended);
        Assert.Null(s.Target);
        Assert.Single(ends);
        Assert.Equal(BuildCursorEnd.Closed, ends[0].Why);
        Assert.Same(_mod, ends[0].As);
        Assert.Equal(["begin 93", "ticks", "end 93 7 Closed"], _host.Calls);
        Assert.False(s.SetTarget(new WorldPosition(1, 2, 3), Vector3.UnitY), "an ended session sets nothing");
        Assert.Single(_host.Sets);
        Assert.Equal("shaper", Begin().DisplayName);  // the next may begin; no DisplayName: the mod's id
    }

    [Fact]
    public void One_session_at_a_time()
    {
        var first = Begin(new BuildCursorOptions { DisplayName = "Wand" });
        var second = Begin();
        Assert.True(first.Active);
        Assert.False(second.Ok || second.Active);
        Assert.Equal(BuildCursorEnd.None, second.Ended);
        Assert.Equal("the building cursor session 'Wand' of mod 'shaper' is active", second.Reason);
        Assert.False(second.SetTarget(new WorldPosition(1, 2, 3), Vector3.UnitY));
        Assert.Equal(0ul, second.Applied);
        second.Dispose();  // a refused session: nothing to end
        Assert.True(first.Active);
        Assert.Equal(["begin 93", "ticks"], _host.Calls);

        _host.BeginRc = BuildCursorNative.Busy;  // another session there (a mod's native call): the native refusal
        first.Dispose();
        Assert.Equal("another building cursor session is active", Begin().Reason);
    }

    [Fact]
    public void A_game_screen_death_the_world_the_native_ends_and_the_unload_end_it()
    {
        var ends = new List<BuildCursorEnd>();
        var o = new BuildCursorOptions { OnEnd = ends.Add };
        var s = Begin(o);
        BuildCursor.Check();
        Assert.True(s.Active);
        _host.Now = _host.Now with { Screen = ScreenKind.Inventory };
        BuildCursor.Check();
        Assert.Equal(BuildCursorEnd.GameMenu, s.Ended);

        _host.Now = _host.Now with { Screen = ScreenKind.InGame };
        s = Begin(o);
        _host.Now = _host.Now with { Dead = true };
        BuildCursor.Check();
        Assert.Equal(BuildCursorEnd.Death, s.Ended);

        _host.Now = _host.Now with { Dead = false };
        s = Begin(o);
        _host.Now = _host.Now with { World = 4 };
        BuildCursor.Check();
        Assert.Equal(BuildCursorEnd.World, s.Ended);
        _host.Now = _host.Now with { World = 3 };

        // the native service ended it (its world stopped, or the write faulted): its reason, no second native end
        s = Begin(o);
        _host.State = (BuildCursorNative.StateEnded, (uint)BuildCursorEnd.Fault);
        BuildCursor.Check();
        Assert.Equal(BuildCursorEnd.Fault, s.Ended);
        _host.State = (BuildCursorNative.StateActive, 0);
        s = Begin(o);
        _host.SetRc = BuildCursorNative.Stale;
        _host.State = (BuildCursorNative.StateEnded, (uint)BuildCursorEnd.World);
        Assert.False(s.SetTarget(new WorldPosition(1, 2, 3), Vector3.UnitY));
        Assert.Equal(BuildCursorEnd.World, s.Ended);
        _host.State = (BuildCursorNative.StateUnknown, 0);  // a session the service no longer knows: the world
        _host.SetRc = BuildCursorNative.Ok;
        s = Begin(o);
        BuildCursor.Check();
        Assert.Equal(BuildCursorEnd.World, s.Ended);
        _host.State = (BuildCursorNative.StateActive, 0);
        Assert.Equal(3, _host.Calls.Count(c => c.StartsWith("end ", StringComparison.Ordinal)));  // menu, death, world: not the native ends

        s = Begin(o);
        _mod.Retire();
        Assert.Equal(BuildCursorEnd.Unloaded, s.Ended);
        Assert.Equal("end 93 7 Unloaded", _host.Calls[^1]);
        Assert.Equal([BuildCursorEnd.GameMenu, BuildCursorEnd.Death, BuildCursorEnd.World, BuildCursorEnd.Fault, BuildCursorEnd.World,
            BuildCursorEnd.World], ends);  // no OnEnd at an unload
        Assert.Throws<InvalidOperationException>(() => Begin());  // an unloading mod
    }

    [Fact]
    public void It_does_not_begin_where_a_piece_is_off_or_outside_mod_code_and_says_why()
    {
        Assert.Throws<InvalidOperationException>(() => BuildCursor.Begin());  // not mod code
        _host.Row = (false, CapabilityReason.SymbolMissing, "sigdb client.build_cursor_query is not resolved on this game build");
        var s = Begin();
        Assert.False(s.Ok);
        Assert.Equal("the building cursor is unavailable here (client.build_cursor: sigdb client.build_cursor_query is not resolved on this game build)", s.Reason);
        Assert.False(BuildCursor.Available);
        _host.Row = (true, CapabilityReason.None, "");
        Assert.True(BuildCursor.Available);

        _host.Now = _host.Now with { Screen = ScreenKind.Map };
        Assert.Equal("a game screen is open (Map)", Begin().Reason);
        _host.Now = _host.Now with { Screen = ScreenKind.InGame, Dead = true };
        Assert.Equal("the local player is dead", Begin().Reason);
        _host.Now = _host.Now with { Dead = false, InGame = false };
        Assert.Equal("not in a world with a local player", Begin().Reason);
        _host.Now = _host.Now with { InGame = true };
        Assert.Empty(_host.Calls);

        (int Rc, string Reason)[] native =
        [
            (BuildCursorNative.Stale, "not in a client world"),
            (BuildCursorNative.Revoked, "the mod is unloading"),
            (BuildCursorNative.Unavailable, "hooking the game's building cursor was refused for now (kiln.log says why); try again later"),
            (9, "kiln.client.build_cursor's begin answered 9"),
        ];
        foreach (var (rc, reason) in native)
        {
            _host.BeginRc = rc;
            Assert.Equal(reason, Begin().Reason);
        }
        _host.BeginRc = BuildCursorNative.Ok;
        Assert.True(Begin().Ok, "nothing stayed active");
    }

    private sealed class FakeHost : IBuildCursorHost
    {
        public readonly List<string> Calls = [];
        public readonly List<(ulong Owner, ulong Session, WorldPosition Position, Vector3 Normal, byte? Material)> Sets = [];
        public (bool, CapabilityReason, string) Row = (true, CapabilityReason.None, "");
        public BuildCursorFacts Now = new(true, 3, Player, ScreenKind.InGame, false);
        public int BeginRc, SetRc;
        public (uint State, uint End) State = (BuildCursorNative.StateActive, 0);
        public ulong Applied;

        (bool Ok, CapabilityReason Reason, string Why) IBuildCursorHost.State() => Row;
        public BuildCursorFacts Facts() => Now;

        public int Begin(ulong owner, out ulong session)
        {
            session = BeginRc == 0 ? 7ul : 0ul;
            if (BeginRc == 0) Calls.Add($"begin {owner}");
            return BeginRc;
        }

        public int Set(ulong owner, ulong session, WorldPosition position, Vector3 normal, byte? material)
        {
            if (SetRc == 0) Sets.Add((owner, session, position, normal, material));
            return SetRc;
        }

        public int Clear(ulong owner, ulong session)
        {
            Calls.Add($"clear {owner} {session}");
            return 0;
        }

        public int End(ulong owner, ulong session, BuildCursorEnd why)
        {
            Calls.Add($"end {owner} {session} {why}");
            return 0;
        }

        public BuildCursorStatus Status(ulong owner, ulong session) => new(State.State, State.End, false, Applied);

        public void WatchTicks()
        {
            if (!Calls.Contains("ticks")) Calls.Add("ticks");
        }
    }
}
