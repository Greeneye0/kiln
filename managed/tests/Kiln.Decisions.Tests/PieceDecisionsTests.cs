// SPDX-License-Identifier: MIT
// Kiln.Gameplay's producer of cancelable piece placements (PieceDecisions, PiecePlacingEvent; decision kind 32,
// events.build.pieces) on the test kit's kiln.decisions. The game's half (the hold at the placement loop head, the
// hand-back, the revalidation, the fail-open paths) is native and has its host tests
// (native/services/decisions/tests/build_test.cpp); here a capture stands in for the hook: the event and its fields,
// the verdict of one or several handlers, the outcome's subject and actor, the interest a filter pushes and removes, and
// the refusal by name while events.build.pieces is off.
using System.Numerics;
using Kiln;
using Kiln.TestKit;
using Xunit;
using N = Kiln.DecisionsNative;

namespace Kiln.DecisionsTests;

public sealed class PieceDecisionsTests : IDisposable
{
    private const ulong PieceKind = 1ul << (int)N.KindBuildPiece;
    private readonly List<IDisposable> _subs = [];
    private readonly List<DecisionResult> _completed = [];

    public PieceDecisionsTests()
    {
        FakeTables.Features([PieceDecisions.Row]);
        PieceDecisions.Ensure();
    }

    public void Dispose()
    {
        foreach (var s in _subs) s.Dispose();
        PieceDecisions.ResetForTests();
        FakeTables.Features([PieceDecisions.Row]);
    }

    private KilnHarness Started(out EntityId player)
    {
        var kiln = new KilnHarness();
        kiln.Step(2);
        kiln.Decisions.Model.SupportedHookKinds = PieceKind;
        player = kiln.Entities.Create(new WorldPosition(1, 2, 3));
        _subs.Add(Events.On<DecisionCompletedEvent>(e => _completed.Add(e.Result)));
        return kiln;
    }

    // KilnBuildRequestV1 as build_core.h fills it: kind, item, material, flag 0, position, rotation, an empty payload.
    private static DecisionId Capture(KilnHarness kiln, EntityId player, uint kind = 1, uint item = 0x51c0ffee, uint material = 0x4d4a7e01)
    {
        var payload = new byte[328];
        BitConverter.TryWriteBytes(payload.AsSpan(0, 4), kind);
        BitConverter.TryWriteBytes(payload.AsSpan(4, 4), item);
        BitConverter.TryWriteBytes(payload.AsSpan(8, 4), material);
        BitConverter.TryWriteBytes(payload.AsSpan(16, 8), 10.5);
        BitConverter.TryWriteBytes(payload.AsSpan(24, 8), 20.25);
        BitConverter.TryWriteBytes(payload.AsSpan(32, 8), -3.0);
        BitConverter.TryWriteBytes(payload.AsSpan(40, 4), 0f);
        BitConverter.TryWriteBytes(payload.AsSpan(44, 4), 0.70710677f);
        BitConverter.TryWriteBytes(payload.AsSpan(48, 4), 0f);
        BitConverter.TryWriteBytes(payload.AsSpan(52, 4), 0.70710677f);
        Assert.Equal(FakeTables.Ok, kiln.Decisions.Model.Capture(N.KindBuildPiece, player.Value, player.Value, payload, N.FlagHasPosition, 0, out var id));
        return id;
    }

    private DecisionResult Single(DecisionId id) => Assert.Single(_completed, r => r.Id == id);

    [Fact]
    public void The_request_layout_is_the_native_one()
    {
        Assert.Equal(328, N.PayloadSize(N.KindBuildPiece));
        Assert.Equal(72, System.Runtime.CompilerServices.Unsafe.SizeOf<PieceDecisions.PieceRequest>());  // then the 256-byte payload
    }

    [Fact]
    public void A_canceled_piece_names_the_player_the_piece_and_the_spot()
    {
        using var kiln = Started(out var p);
        var seen = new List<PiecePlacingEvent>();
        _subs.Add(Events.On<PiecePlacingEvent>(e =>
        {
            seen.Add(e);
            e.Cancel();
        }, EventFilter.ForEntity(p)));
        kiln.Step();
        Assert.False(kiln.Decisions.Model.InterestOf(N.KindBuildPiece).All);
        Assert.Equal(new[] { p.Value }, kiln.Decisions.Model.InterestOf(N.KindBuildPiece).Ids);
        var id = Capture(kiln, p);
        kiln.Step();
        var e = Assert.Single(seen);
        Assert.Equal((id, p, p.Value, BuildKind.PlaceBlock), (e.Id, e.Player, e.PlayerKey.Entity, e.Kind));
        Assert.Equal((0x51c0ffeeu, 0x4d4a7e01u), (e.Item.Value, e.Material.Value));
        Assert.Equal(new WorldPosition(10.5, 20.25, -3.0), e.Position);
        Assert.Equal(new Quaternion(0f, 0.70710677f, 0f, 0.70710677f), e.Rotation);
        Assert.False(string.IsNullOrEmpty(e.DisplayName));
        Assert.True(e.Involves(p) && !e.Involves(EntityId.None) && !e.Involves(new EntityId(p.Value + 1)));
        var done = Single(id);
        Assert.Equal((DecisionTerminal.Prevented, true, p, p), (done.Status, done.Ok, done.Subject, done.Actor));
    }

    [Fact]
    public void An_unfiltered_handler_holds_every_player_and_an_allowed_prop_goes_back_to_the_game()
    {
        using var kiln = Started(out var p);
        PiecePlacingEvent? seen = null;
        _subs.Add(Events.On<PiecePlacingEvent>(e => seen = e));
        kiln.Step();
        Assert.True(kiln.Decisions.Model.InterestOf(N.KindBuildPiece).All);
        var id = Capture(kiln, p, kind: 2, item: 0x7a0b0b01, material: 0);
        kiln.Step();
        Assert.NotNull(seen);
        Assert.Equal((BuildKind.PlaceProp, ItemId.None), (seen!.Kind, seen.Material));
        Assert.Equal((DecisionTerminal.Allowed, true), (Single(id).Status, Single(id).Ok));
    }

    [Fact]
    public void Any_cancel_among_several_mods_wins_and_unsubscribing_removes_the_interest()
    {
        using var kiln = Started(out var p);
        var calls = 0;
        var a = Events.On<PiecePlacingEvent>(_ => calls++);
        var b = Events.On<PiecePlacingEvent>(e =>
        {
            calls++;
            e.Cancel();
        }, EventFilter.ForEntity(p));
        kiln.Step();
        Assert.True(kiln.Decisions.Model.InterestOf(N.KindBuildPiece).All);
        var id = Capture(kiln, p);
        kiln.Step();
        Assert.Equal(2, calls);
        Assert.Equal(DecisionTerminal.Prevented, Single(id).Status);
        a.Dispose();
        kiln.Step();
        Assert.Equal(new[] { p.Value }, kiln.Decisions.Model.InterestOf(N.KindBuildPiece).Ids);
        b.Dispose();
        kiln.Step();
        var none = kiln.Decisions.Model.InterestOf(N.KindBuildPiece);
        Assert.False(none.All);
        Assert.Empty(none.Ids);
    }

    [Fact]
    public void While_events_build_pieces_is_off_the_event_is_refused_by_name()
    {
        using var kiln = new KilnHarness();
        kiln.Step(2);
        kiln.Decisions.Model.SupportedHookKinds = PieceKind;
        KitBackend.Instance.Capabilities.Report(KitBackend.CapabilityOwner, PieceDecisions.Row, CapState.Unavailable, CapReason.ServiceMissing,
            "player build pieces are not cancelable in this build", KitBackend.CapabilityOwner);
        var off = Assert.Throws<KilnUnavailableException>(() => Events.On<PiecePlacingEvent>(_ => { }));
        Assert.Equal("events.build.pieces", off.Capability);
        FakeTables.Features([PieceDecisions.Row]);
        // on, but the service has no piece producer in this build
        kiln.Decisions.Model.SupportedHookKinds = 0;
        off = Assert.Throws<KilnUnavailableException>(() => Events.On<PiecePlacingEvent>(_ => { }));
        Assert.Equal("events.build.pieces", off.Capability);
    }
}
