// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using TkCommands;
using Xunit;

namespace Kiln.TestKit.Tests;

public sealed class GrappleAnchorTests(ITestOutputHelper output)
{
    private static readonly EntityId Host = new(1), Guest = new(2);
    private static readonly WorldPosition Point = new(0, 0, 14);

    [Fact]
    public void NoAnchorDoesNoWorkAndTheLastOneTakesItsStagesWithIt()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<TkCommandsMod>();
        kiln.Step(3);
        Assert.False(GrappleAnchors.Running);
        Assert.False(GrappleStages.Installed);
        var hook = kiln.As(mod, () => GrappleAnchors.Add(Point, _ => { }));
        Assert.True(GrappleAnchors.Running);
        kiln.As(mod, hook.Dispose);
        kiln.Step(2);
        Assert.False(GrappleAnchors.Running);
        Assert.False(GrappleStages.Installed);
    }

    [Fact]
    public void ArrivalRunsInTheOwnersPostAndCanCallBoardAndRetireThePoint()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<TkCommandsMod>();
        kiln.Step();
        var events = new List<GrappleChange>();
        var step = 0UL;
        RideSnapshot? result = null, seat = null;
        var seats = new RideSeatCoordinator();
        var hook = kiln.As(mod, () => GrappleAnchors.Add(Point, change =>
        {
            events.Add(change);
            if (change.Kind != GrappleChangeKind.Arrived) return;
            step = kiln.CurrentStep;
            result = RideSeats.Board(default, change.Player);
            seat = seats.Board(new Reservation(change.Player));
            change.Anchor.Dispose();
        }));
        Assert.Same(hook, Assert.Single(kiln.As(mod, GrappleAnchors.Own)));
        Assert.True(kiln.Grapple.Hold(hook, Host, default));
        kiln.Step();
        Assert.Equal(Host, Assert.Single(kiln.As(mod, () => hook.Players)));
        var at = new WorldPosition(1, 2, 12);
        Assert.True(kiln.As(mod, () => hook.Move(at)));
        kiln.Grapple.Pull(Host, at);
        var expected = kiln.CurrentStep + 1;
        kiln.Step(2);
        Assert.Equal(expected, step);
        Assert.Equal(RideReason.InvalidSeat, result?.Reason); // the real board call saw the live owner, no body in this fake
        Assert.Equal([GrappleChangeKind.Held, GrappleChangeKind.Arrived], events.Select(e => e.Kind));
        Assert.Equal(at, events[1].Position);
        Assert.Equal(RideStatus.Boarding, seat?.Status);
        Assert.False(seats.Idle);
        Assert.False(hook.Active);
    }

    [Theory]
    [InlineData(GrappleChangeKind.Cancelled)]
    [InlineData(GrappleChangeKind.Died)]
    [InlineData(GrappleChangeKind.Travel)]
    [InlineData(GrappleChangeKind.Disconnected)]
    [InlineData(GrappleChangeKind.TargetGone)]
    public void LossEndsExactlyOnePull(GrappleChangeKind why)
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<TkCommandsMod>();
        kiln.Step();
        var events = new List<GrappleChangeKind>();
        var hook = kiln.As(mod, () => GrappleAnchors.Add(Point, e => events.Add(e.Kind)));
        Assert.True(kiln.Grapple.Hold(hook, Host, default));
        kiln.Step();
        kiln.Grapple.Pull(Host, Point, why);
        kiln.Step(2);
        Assert.Equal([GrappleChangeKind.Held, why], events);
        Assert.Empty(hook.Players);
    }

    [Fact]
    public void ATeleportEndsAPullOnlyFromTheThrowOn()
    {
        GrappleFrame f = new(Host, 1, 1, 5000, 0, Point, default, 1);
        var line = new GrappleStages.Line(f, 1) { Travel = 4 };
        line.Follow(f, 5);  // the point was only offered
        line.Taken = true;
        Assert.False(line.Travelled(5));
        line.Held = true;
        line.Follow(f, 6);
        Assert.True(line.Travelled(6));
    }

    [Fact]
    public void ThePullGoesStraightOnceThePointIsFastAndStaysSoToItsEnd()
    {
        GrappleFrame At(float speed) => new(Host, 1, 1, 5000, 0, Point, new(0, speed, 0), 1);
        // Offered, not thrown at yet: it goes by the point as it is now.
        var line = new GrappleStages.Line(At(24), 1);
        var again = line.Current;
        line.Current = again;            // the same frame twice is one frame
        Assert.False(line.Straight);
        line.Current = At(24);
        Assert.True(line.Straight);
        line.Current = At(3);
        Assert.False(line.Straight);
        // On the line. One uneven step of the server reads as a fast frame between slow ones.
        line.Held = true;
        foreach (var speed in new[] { 3f, 15, 1, 8, 8, 9 })
        {
            line.Current = At(speed);
            Assert.False(line.Straight);
        }
        line.Current = At(-9);
        Assert.True(line.Straight);
        line.Current = At(0);            // it landed: the game would find its curve far off the player now
        Assert.True(line.Straight);
    }

    [Fact]
    public void ALineWaitsUntilItsOfferIsGoneInBothWorldsOfAHost()
    {
        GrappleFrame f = new(Host, 1, 1, 5000, 0, Point, default, 1);
        GrappleStages.Line server = new(f, 1) { Shown = true }, prediction = new(f, 1) { Shown = true };
        Assert.False(server.Over(prediction));
        server.Shown = false;  // the server's program ran, the player's own not yet
        Assert.False(server.Over(prediction));
        prediction.Shown = false;
        Assert.True(server.Over(prediction));
        Assert.True(new GrappleStages.Line(f, 1).Over(null));
        // Never for long: a program that doesn't run any more must not keep the line.
        GrappleStages.Line stuck = new(f, 1) { Shown = true };
        Assert.Equal([false, false, true], new[] { stuck.Over(null), stuck.Over(null), stuck.Over(null) });
    }

    [Fact]
    public void ALossWithoutReadableFeetTellsTheLastKnownPlace()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<TkCommandsMod>();
        kiln.Step();
        var events = new List<GrappleChange>();
        var hook = kiln.As(mod, () => GrappleAnchors.Add(Point, events.Add));
        WorldPosition feet = new(3, 4, 5);
        Assert.True(kiln.Grapple.Hold(hook, Host, feet));
        kiln.Step();
        var pulls = KitFakes.State<GrappleFakeState>(kiln).Pulls;
        var (id, shot) = pulls[Host];
        pulls[Host] = (id, shot with { Feet = null, End = GrappleChangeKind.Travel });
        kiln.Step(2);
        Assert.Equal([GrappleChangeKind.Held, GrappleChangeKind.Travel], events.Select(e => e.Kind));
        Assert.Equal(feet, events[1].Position);
    }

    [Fact]
    public void AGuestWhoLeavesTakesNoRopeAwayAndALostServerTakesAll()
    {
        GrappleLines.Clear();
        GrappleLines.Heard(new(Host, true, default, false, BodySlots.None, default, Point, default));
        AnchorSync.Left(server: false);
        Assert.Single(GrappleLines.All);
        AnchorSync.Left(server: true);
        Assert.Empty(GrappleLines.All);
    }

    [Fact]
    public void RangeAudienceOldClientReusedSlotExpiryAndUnload()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<TkCommandsMod>();
        kiln.Step();
        kiln.Grapple.ConnectClient(Guest, false);
        Assert.False(kiln.As(mod, () => GrappleAnchors.CanUse(Guest)));
        kiln.Grapple.ConnectClient(Guest);
        var events = new List<GrappleChangeKind>();
        var hook = kiln.As(mod, () => GrappleAnchors.Add(Point, e => events.Add(e.Kind),
            new() { Players = [Guest], Range = 12, Lifetime = TimeSpan.FromMilliseconds(240) }));
        Assert.False(kiln.Grapple.Hold(hook, Host, new(0, 0, 6)));
        Assert.False(kiln.Grapple.Hold(hook, Guest, default));
        Assert.True(kiln.Grapple.Hold(hook, Guest, new(0, 0, 6)));
        kiln.Step();
        kiln.Grapple.DisconnectClient(Guest);
        kiln.Grapple.ConnectClient(Guest);
        kiln.Step();
        Assert.False(kiln.Grapple.Hold(hook, Guest, new(0, 0, 6)));
        Assert.Equal([GrappleChangeKind.Held, GrappleChangeKind.Disconnected], events);
        kiln.Step(8);
        Assert.False(hook.Active);
        var expiring = kiln.As(mod, () => GrappleAnchors.Add(Point, e => events.Add(e.Kind),
            new() { Lifetime = TimeSpan.FromMilliseconds(150) }));
        Assert.True(kiln.Grapple.Hold(expiring, Host, default));
        kiln.Step(7);
        Assert.Equal(GrappleChangeKind.Expired, events.Last());
        var last = kiln.As(mod, () => GrappleAnchors.Add(Point, e => events.Add(e.Kind)));
        Assert.True(kiln.Grapple.Hold(last, Host, default));
        kiln.Step();
        kiln.Unload(mod);
        Assert.False(last.Active);
        Assert.Empty(last.Players);
        kiln.Step();
        Assert.False(GrappleAnchors.Running);
    }

    private sealed class Reservation(EntityId player) : IRideBinding, IDisposable
    {
        public RideCandidate Candidate => new(1, new(8000), 1, player, 1, "rider");
        public bool OwnerAlive => true;
        public bool SameRider(IRideBinding other) => other.Candidate.Rider == player;
        public RideReason Validate(bool checkRange) => RideReason.None;
        public IDisposable Lease() => this;
        public ControlLeaseId ControlLease => new(1);
        public RideAuthority Authority => RideAuthority.Waiting;
        public IRideActionHold? HoldActions() => throw new InvalidOperationException();
        public IRideAttachment? Attach(out RideReason reason) => throw new InvalidOperationException();
        public RideReason Drive(double seconds) => throw new InvalidOperationException();
        public void Dispose() { }
    }

    [Fact]
    public void ABodyCanMoveButASpawnReusingItsIdCannotInheritTheLine()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<TkCommandsMod>();
        kiln.Step();
        EntityRef body = new(new(4200), 23);
        kiln.Grapple.Body(body, Point, "Belly");
        var events = new List<GrappleChangeKind>();
        var hook = kiln.As(mod, () => GrappleAnchors.Attach(body, e => events.Add(e.Kind),
            new() { From = OfferOrigin.Joint("Belly"), Offset = -Vector3.UnitY }));
        Assert.False(kiln.As(mod, () => hook.Move(Point)));
        Assert.True(kiln.Grapple.Hold(hook, Host, default));
        kiln.Grapple.Body(body, new(0, 8, 10), "Belly");
        kiln.Step();
        Assert.Equal(new WorldPosition(0, 7, 10), hook.Position);
        kiln.Grapple.Body(new(body.Id, 24), Point, "Belly");
        kiln.Step(2);
        Assert.Equal([GrappleChangeKind.Held, GrappleChangeKind.TargetGone], events);
        Assert.Empty(hook.Players);
        Assert.False(hook.Active);
    }

    [Fact]
    public void DisposalInsideHeldIsFinalEvenAtThePoint()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<TkCommandsMod>();
        kiln.Step();
        var events = new List<GrappleChangeKind>();
        var hook = kiln.As(mod, () => GrappleAnchors.Add(Point, e =>
        {
            events.Add(e.Kind);
            e.Anchor.Dispose();
        }));
        Assert.True(kiln.Grapple.Hold(hook, Host, Point));
        kiln.Step(2);
        Assert.Equal([GrappleChangeKind.Held, GrappleChangeKind.Removed], events);
        Assert.Empty(kiln.As(mod, GrappleAnchors.Own));
    }

    [Theory]
    [InlineData("client", "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478")]
    [InlineData("server", "8fbc801bcbe6645cf0a37f8f98a7d9352e475506bb7118640f55e9037814a427")]
    public void ReflectedSlotsAndTheRealStagesOnBothCatalogs(string side, string hash)
    {
        var repo = typeof(GrappleAnchorTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "KilnRepository").Value!;
        JsonDocument Catalog(string name) => JsonDocument.Parse(File.ReadAllBytes(Path.Combine(repo, "sigdb", name, side, hash + ".json")));
        using var types = Catalog("types");
        using var programs = Catalog("programs");
        var byName = types.RootElement.GetProperty("types").EnumerateArray()
            .GroupBy(t => t.GetProperty("qualifiedName").GetString()!).ToDictionary(g => g.Key, g => g.First());
        GrappleLayout.Shape Find(string name)
        {
            var t = byName["keen::" + name];
            JsonElement Field(string group, string key) => t.GetProperty(group).EnumerateArray()
                .Single(f => f.GetProperty("name").GetString() == key);
            return new(t.GetProperty("size").GetInt32(), key =>
            {
                var field = Field("fields", key);
                return (field.GetProperty("offset").GetInt32(), byName[field.GetProperty("type").GetString()!].GetProperty("size").GetInt32());
            }, key => Field("values", key).GetProperty("value").GetInt64());
        }
        var layout = new GrappleLayout(Find);
        Assert.Equal(3, layout.PullSelf);
        const uint page = 12345;
        var shot = new byte[layout.ShotSize];
        var aiming = new byte[layout.OfferSize];
        var targets = new byte[layout.SelectedSize];
        Assert.True(layout.Offer(aiming, targets, page, Point));
        // The game kept the offer of the step before: still ours, at its new place, and no new target.
        var (first, firstTargets) = (aiming.ToArray(), targets.ToArray());
        Assert.True(layout.Offer(aiming, targets, page, new(1, 0, 14)));
        Assert.NotEqual(first, aiming);
        Assert.NotEqual(firstTargets, targets);
        Assert.True(layout.Offer(aiming, targets, page, Point));
        Assert.Equal(first, aiming);
        Assert.Equal(firstTargets, targets);
        // To anybody else it is a stock target, and that one wins.
        var stock = aiming.ToArray();
        Assert.False(layout.Offer(aiming, targets, page + 1, default));
        layout.Withdraw(aiming, targets, page + 1);
        Assert.Equal(stock, aiming);
        Assert.Equal(firstTargets, targets);
        Assert.False(layout.Take(shot, aiming, page));
        MemoryMarshal.Write(shot.AsSpan(layout.Trigger), page);
        Assert.False(layout.Take(shot, aiming, page + 1));
        Assert.True(layout.Take(shot, aiming, page));
        Assert.Equal(layout.Enter, shot[layout.State]);
        Assert.Equal(0u, GrappleLayout.Id(shot, layout.Trigger));
        shot[layout.State] = layout.Update;
        Assert.False(layout.Refresh(shot, page + 1, null));
        Assert.True(layout.Refresh(shot, page, new WorldPosition(-1.25, 2, 4)));
        Assert.Equal(-5L << 30, BitConverter.ToInt64(shot, layout.Position));
        // The game's choice of its curve: ours only to take away, only for our own line, and never to give.
        var curve = Find("ecs::HookShot").Field("hookPullUseTrajectoryCurve").Offset;
        shot[curve] = 1;
        Assert.True(layout.Refresh(shot, page, Point));
        Assert.False(layout.Refresh(shot, page + 1, Point, straight: true));
        Assert.Equal(1, shot[curve]);
        Assert.True(layout.Refresh(shot, page, Point, straight: true));
        Assert.Equal(0, shot[curve]);
        Assert.True(layout.Refresh(shot, page, Point));
        Assert.Equal(0, shot[curve]);
        // A build without it, or with something else there: the pull is what it was.
        foreach (var width in new[] { 0, 4 })
        {
            var other = new GrappleLayout(name => name != "ecs::HookShot" ? Find(name) : Find(name) with
            {
                Field = key => key != "hookPullUseTrajectoryCurve" ? Find(name).Field(key) : width == 0 ? (-1, 0) : (curve, width),
            });
            shot[curve] = 1;
            var before = shot.ToArray();
            Assert.True(other.Refresh(shot, page, Point, straight: true));
            Assert.Equal(before, shot);
        }
        Assert.True(layout.Refresh(shot, page, null));
        Assert.Equal(layout.Exit, shot[layout.State]);

        // The game's own words for a running line, looked up here by name and not through the layout under test.
        var info = Find("ecs::TargetInfo");
        var (list, listSize) = Find("ecs::SelectedTargets").Field("targets");
        var held = list + (int)Find("ecs::TargetType").Value("HookAttached") * info.Size;
        Assert.InRange(held, 0, list + listSize - info.Size);
        var (heldId, heldFlags, heldAt) = (held + info.Field("targetEntityId").Offset, held + info.Field("flags").Offset,
            held + info.Field("targetTransform").Offset + Find("WorldTransform").Field("position").Offset);
        const uint creature = 777;
        var stockTargets = targets.ToArray();
        layout.Show(targets, page, creature, Point);   // the game's program hasn't written the page yet
        layout.Unshow(targets, page, creature);
        Assert.Equal(stockTargets, targets);
        MemoryMarshal.Write(targets.AsSpan(heldId), page);
        layout.Show(targets, page, 0, Point);          // a free point: a place, no body
        Assert.Equal(page, GrappleLayout.Id(targets, heldId));
        Assert.Equal(14L << 32, BitConverter.ToInt64(targets, heldAt + 2 * sizeof(long)));
        layout.Show(targets, page, creature, Point);
        Assert.Equal(creature, GrappleLayout.Id(targets, heldId));
        Assert.Equal(3, targets[heldFlags] & 3);       // Static and Updated: the game leaves the place alone
        layout.Unshow(targets, page, creature + 1);
        Assert.Equal(creature, GrappleLayout.Id(targets, heldId));
        layout.Unshow(targets, page, creature);
        Assert.Equal(page, GrappleLayout.Id(targets, heldId));

        using var kiln = new KilnHarness();
        kiln.Step();
        void Program(string name, string[] read, string[] write)
        {
            var program = programs.RootElement.GetProperty("programs").EnumerateArray().Single(p => p.GetProperty("name").GetString() == name);
            Assert.True(program.GetProperty("update").GetBoolean());
            var lists = program.GetProperty("lists");
            foreach (var key in read) Assert.Contains(key, lists.GetProperty("read").EnumerateArray().Select(j => j.GetString()));
            foreach (var key in write) Assert.Contains(key, lists.GetProperty("write").EnumerateArray().Select(j => j.GetString()));
            kiln.Programs.Add(name, new() { Read = read, Write = write });
        }
        Program("player_update_hookshot_targeting", ["PlayerInput", "HookShot", "SlotSelection"], ["HookShotTargeting", "SelectedTargets"]);
        Program("hook_shot_enter_exit", ["HookShotTargeting"], ["HookShot"]);
        Program("hook_shot_update", ["HookShotTargeting"], ["HookShot", "SelectedTargets", "CurrentTransform"]);
        var who = kiln.Entities.Create();
        void Set(string name, byte[] data) => kiln.Entities.SetBytes(who, name, data);
        var bars = new byte[Find("ecs::SlotSelection").Size];
        MemoryMarshal.Write(bars.AsSpan(layout.Bars), page);
        Set("SlotSelection", bars);
        Set("PlayerInput", new byte[Find("ecs::PlayerInput").Size]);
        Set("HookShot", new byte[layout.ShotSize]);
        Set("HookShotTargeting", new byte[layout.OfferSize]);
        Set("SelectedTargets", new byte[layout.SelectedSize]);
        void Stand(double x, double y, double z)
        {
            var place = new byte[Find("ecs::CurrentTransform").Size];
            var at = Find("ecs::CurrentTransform").Field("transform").Offset + Find("WorldTransform").Field("position").Offset;
            foreach (var part in new[] { x, y, z })
            {
                BitConverter.TryWriteBytes(place.AsSpan(at), (long)(part * (1L << 32)));
                at += sizeof(long);
            }
            Set("CurrentTransform", place);
        }
        Stand(9, 0, -4);
        var stages = new GrappleStages(WorldKind.Server, layout);
        try
        {
            kiln.Run(() => { stages.Ready(); });
            kiln.Step(2);
            Assert.True(kiln.Run(stages.Ready));
            GrappleFrame frame = new(who, 1, 1, page, creature, Point, default, 1);
            var line = stages.Lines[who] = new(frame, 1);
            // The game's rule: nothing pressed, it chooses anew in every step and finds nothing here. The button down, it keeps
            // its choice of the step before, and that is our offer.
            var (offerId, hookId) = (Find("ecs::HookShotTargeting").Field("bestInteractionOffer").Offset + Find("ecs::HookShotInteractionOffer").Field("hookEntityId").Offset,
                list + (int)Find("ecs::TargetType").Value("Hook") * info.Size + info.Field("targetEntityId").Offset);
            (uint Offer, uint Hook) Seen() => (GrappleLayout.Id(kiln.Entities.GetBytes(who, "HookShotTargeting")!, offerId),
                GrappleLayout.Id(kiln.Entities.GetBytes(who, "SelectedTargets")!, hookId));
            void NothingPressed()
            {
                Set("HookShotTargeting", new byte[layout.OfferSize]);
                Set("SelectedTargets", new byte[layout.SelectedSize]);
                kiln.Step();
            }
            void Pressed(uint target)
            {
                var pressed = new byte[layout.ShotSize];
                MemoryMarshal.Write(pressed.AsSpan(layout.Trigger), target);
                Set("HookShot", pressed);
                kiln.Step();
            }
            byte State() => kiln.Entities.GetBytes(who, "HookShot")![layout.State];
            NothingPressed();
            NothingPressed();
            Assert.Equal((page, page), Seen());
            Assert.Equal(layout.Invalid, State());
            // The point went away in the step before the press: nothing is left to throw at, and the line may go.
            line.Current = null;
            kiln.Step();
            Assert.Equal((0u, 0u), Seen());
            Assert.False(line.Shown);
            Pressed(page);
            Assert.Equal(layout.Invalid, State());
            // The game's own point, chosen and kept: neither the offer nor its end touches it.
            var game = new byte[layout.OfferSize];
            MemoryMarshal.Write(game.AsSpan(offerId), 4711u);
            Set("HookShotTargeting", game);
            line = stages.Lines[who] = new(frame, 1) { Shown = true };
            Pressed(4711);
            Assert.Equal(game, kiln.Entities.GetBytes(who, "HookShotTargeting"));
            Assert.Equal(layout.Invalid, State());
            line.Current = null;
            line.Shown = true;
            kiln.Step();
            Assert.Equal(game, kiln.Entities.GetBytes(who, "HookShotTargeting"));
            // Now a throw at ours.
            line = stages.Lines[who] = new(frame, 1);
            Set("HookShot", new byte[layout.ShotSize]);
            NothingPressed();
            var trigger = new byte[layout.ShotSize];
            MemoryMarshal.Write(trigger.AsSpan(layout.Trigger), page);
            Set("HookShot", trigger);
            kiln.Step();
            var entered = kiln.Entities.GetBytes(who, "HookShot")!;
            Assert.Equal(layout.Enter, entered[layout.State]);
            entered[layout.State] = layout.Update;
            Set("HookShot", entered);
            line.Current = frame with { Point = new(9, 0, 1) };
            byte Curve() => kiln.Entities.GetBytes(who, "HookShot")![curve];
            entered[curve] = 1;
            Set("HookShot", entered);
            var hanging = new byte[layout.SelectedSize];
            MemoryMarshal.Write(hanging.AsSpan(heldId), page);
            Set("SelectedTargets", hanging);
            kiln.Step();
            Assert.True(line.Held);
            hanging = kiln.Entities.GetBytes(who, "SelectedTargets")!;
            Assert.Equal(creature, GrappleLayout.Id(hanging, heldId));  // where the game's rope goes
            Assert.Equal(9L << 32, BitConverter.ToInt64(hanging, heldAt));
            Assert.Equal(9L << 32, BitConverter.ToInt64(kiln.Entities.GetBytes(who, "HookShot")!, layout.Position));
            // The body stands: the game's own curve. It takes off with the player on the line: straight, once two frames say so.
            Assert.Equal(1, Curve());
            // Then the pull goes at a place above it, down to the point itself at the end. The rope stays at the point.
            double PulledUp() => BitConverter.ToInt64(kiln.Entities.GetBytes(who, "HookShot")!, layout.Position + sizeof(long)) / (double)(1L << 32);
            line.Current = frame with { Point = new(9, 0, 1), Velocity = new(0, 0, 12) };
            kiln.Step();
            Assert.Equal(1, Curve());
            Assert.Equal(0, PulledUp());
            line.Current = frame with { Point = new(9, 0, 1), Velocity = new(0, 0, 12.1f) };
            kiln.Step();
            Assert.Equal(0, Curve());
            foreach (var (z, up) in new[] { (-4d, 3d), (-90, 4), (-1.5, 1.5), (-.9, 0), (1, 0) })
            {
                Stand(9, 0, z);
                kiln.Step();
                Assert.Equal(up, PulledUp(), 3);
                hanging = kiln.Entities.GetBytes(who, "SelectedTargets")!;
                Assert.Equal(creature, GrappleLayout.Id(hanging, heldId));
                Assert.Equal((9L << 32, 0L, 1L << 32), (BitConverter.ToInt64(hanging, heldAt), BitConverter.ToInt64(hanging, heldAt + 8), BitConverter.ToInt64(hanging, heldAt + 16)));
            }
            line.Current = null;
            kiln.Step();
            Assert.Equal(layout.Exit, kiln.Entities.GetBytes(who, "HookShot")![layout.State]);
            Assert.Empty(kiln.Programs.Marks);
        }
        finally { kiln.Run(stages.Dispose); }
    }

    [Fact]
    public void TheHandlerSeesWhereTheBodyIsNowAndWhereTheHookPulledTo()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<TkCommandsMod>();
        kiln.Step();
        EntityRef body = new(new(4200), 23);
        kiln.Grapple.Body(body, Point, "Generic00");
        var events = new List<GrappleChange>();
        GrappleAnchor Attach(double within) => kiln.As(mod, () => GrappleAnchors.Attach(body, events.Add,
            new() { Slot = new("Generic00"), ArrivalDistance = within }));
        var hook = Attach(.25);
        Assert.Equal(.25, hook.Options.ArrivalDistance);
        Assert.Null(hook.TimeLeft);
        Assert.True(kiln.Grapple.Hold(hook, Host, default));
        kiln.Step();
        // 24 m/s in a 50 ms step. The game lands the player where the point was at the start of it.
        WorldPosition next = new(1.2, 0, 14);
        kiln.Grapple.Body(body, next, "Generic00");
        kiln.Grapple.Pull(Host, new(-.3, 0, 14));
        kiln.Step();
        Assert.Equal(GrappleChangeKind.Held, Assert.Single(events).Kind);   // 30 cm short of the whole way
        WorldPosition last = new(2.4, 0, 14);
        kiln.Grapple.Body(body, last, "Generic00");
        kiln.Grapple.Pull(Host, new(1.8, .2, 14));                          // 60 cm from both ends, on the way between them
        kiln.Step();
        Assert.Equal(GrappleChangeKind.Arrived, events[^1].Kind);
        Assert.Equal((next, last), (events[^1].AimedAt, events[^1].Target));
        Assert.Equal(last, hook.Position);
        kiln.Step();
        Assert.True(hook.Velocity.X > 1);
        kiln.As(mod, hook.Dispose);
        Assert.Equal(TimeSpan.Zero, hook.TimeLeft);
        Assert.Throws<ArgumentOutOfRangeException>(() => Attach(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Attach(double.NaN));
    }

    [Theory]
    // The body flies from x 0 to 1.2 during the step. Where the feet are after it, how near counts, and whether they arrived.
    [InlineData(0, 0, 1, true)]        // where the game puts the player: the body has gone on more than a metre
    [InlineData(1.2, 0, 1, true)]
    [InlineData(-1.1, 0, 1, false)]
    [InlineData(2.3, 0, 1, false)]
    [InlineData(1.2, .6, .25, false)]
    [InlineData(-2, 0, 2.5, true)]
    public void ArrivedIsNearTheWayTheBodyWentInTheStep(double x, double y, double within, bool arrived)
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<TkCommandsMod>();
        kiln.Step();
        EntityRef body = new(new(4200), 23);
        kiln.Grapple.Body(body, new(0, 0, 14), "Belly");
        var events = new List<GrappleChangeKind>();
        var hook = kiln.As(mod, () => GrappleAnchors.Attach(body, e => events.Add(e.Kind),
            new() { From = OfferOrigin.Joint("Belly"), ArrivalDistance = within }));
        Assert.True(kiln.Grapple.Hold(hook, Host, default));
        kiln.Step();
        kiln.Grapple.Body(body, new(1.2, 0, 14), "Belly");
        kiln.Grapple.Pull(Host, new(x, y, 14));
        kiln.Step();
        Assert.Equal(arrived ? [GrappleChangeKind.Held, GrappleChangeKind.Arrived] : [GrappleChangeKind.Held], events);
    }

    [Fact]
    public void ASlotThatCannotBeReadSaysSoAndNeverAnswersWithTheRestPose()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<TkCommandsMod>();
        kiln.Step();
        EntityRef body = new(new(4200), 23);
        kiln.Grapple.Body(body, Point, "Generic00", live: false);
        var events = new List<GrappleChangeKind>();
        GrappleAnchor Attach(GrappleAnchorOptions o) => kiln.As(mod, () => GrappleAnchors.Attach(body, e => events.Add(e.Kind), o));
        var hook = Attach(new() { Slot = new("Generic00") });
        Assert.False(hook.Live);
        Assert.False(kiln.Grapple.Hold(hook, Host, default));
        kiln.Step(40);
        Assert.True(hook.Active);     // the body is there: its slot may still come
        kiln.Grapple.Body(body, Point, "Generic00");
        kiln.Step(2);
        Assert.True(hook.Live);
        Assert.True(kiln.Grapple.Hold(hook, Host, default));
        kiln.Step();
        kiln.Grapple.Body(body, Point, "Generic00", live: false);
        kiln.Step(2);
        Assert.Equal([GrappleChangeKind.Held], events);   // a missing step or two is no loss
        kiln.Step(40);
        Assert.Equal([GrappleChangeKind.Held, GrappleChangeKind.TargetGone], events);
        Assert.True(hook.Active);
        Assert.Throws<ArgumentException>(() => Attach(new() { Slot = new("Tail99") }));
        Assert.Throws<ArgumentException>(() => Attach(new() { Slot = new("Generic00"), From = OfferOrigin.Joint("Generic00") }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Attach(new() { Slot = new("Generic00") { Rest = default(AttachmentOffset) } }));
        Assert.Throws<ArgumentException>(() => kiln.As(mod, () => GrappleAnchors.Add(Point, _ => { }, new() { Slot = new("Generic00") })));
    }

    [Fact]
    public void APointOnASlotIsWhereTheRiderOfThatSeatIs()
    {
        // A neck joint that lies on its side at rest and rolls 45 degrees, on a body that has turned.
        AttachmentOffset rest = new(new(0, 1.6f, 1), Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI / 2));
        AttachmentOffset roll = new(Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 4));
        var now = RidePlaces.Compose(roll, rest);
        AttachmentOffset seat = new(new(0, 2.6f, 1), Quaternion.Identity);
        var turn = Quaternion.CreateFromYawPitchRoll(1, .3f, 0);
        WorldPosition root = new(5000.25, 400, -3000);
        WorldPosition At(AttachmentOffset place)
        {
            var way = Vector3.Transform(place.Position, turn);
            return new(root.X + way.X, root.Y + way.Y, root.Z + way.Z);
        }

        var follow = new SlotFollow(_ => now);
        follow.Set(new("Generic00") { Rest = rest }, 16, 0);
        AnchorSpot spot = new(default, new("Generic00") { Rest = rest }, seat.Position);
        Assert.InRange(spot.At(root, turn, now).DistanceTo(At(follow.Put(seat))), 0, .001);
        // Turned with the body only, the same metre is three quarters of a metre off.
        Assert.InRange(spot.At(root, turn, now).DistanceTo(At(RidePlaces.Compose(new(now.Position, Quaternion.Identity), new(Vector3.UnitY, Quaternion.Identity)))), .7, .85);
        // Without a place at rest the offset goes along the joint's own axes.
        AnchorSpot own = new(default, new("Generic00"), new(0, 0, 1));
        Assert.InRange(own.At(root, turn, now).DistanceTo(At(RidePlaces.Compose(now, new(Vector3.UnitZ, Quaternion.Identity)))), 0, .001);

        using var kiln = new KilnHarness();
        kiln.Step();
        var body = kiln.Entities.Create(new(10, 0, 0));
        AttachmentOffset? there = rest with { Orientation = Quaternion.Identity }, last = null;
        try
        {
            BodySlots.ForTests = new(0, 32, 48, 36, 0, 12, 24, 36, new Dictionary<string, byte> { ["Generic00"] = 16 });
            BodySlots.PlaceForTests = (id, slot) => id == body && slot == 16 ? there : null;
            AnchorPlace? Read() => kiln.Run(() => LiveAnchorWorld.Place(body, own, ref last));
            Assert.Equal(new AnchorPlace(new(10, 1.6f, 2), true), Read());
            there = null;
            kiln.Entities.SetPosition(body, new(20, 0, 0));
            Assert.Equal(new AnchorPlace(new(20, 1.6f, 2), false), Read());  // the last place it was read at, on the body
            last = null;
            Assert.Equal(new AnchorPlace(new(20, 0, 0), false), Read());
            Assert.False(new LiveAnchorWorld().Knows(new("Tail99")));
        }
        finally { (BodySlots.ForTests, BodySlots.PlaceForTests) = (null, null); }
    }

    [Fact]
    public void ALookAlongTheLineHoldsForAnEighthOfASecond()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<TkCommandsMod>();
        kiln.Step();
        var asked = new List<WorldPosition>();
        HashSet<WorldPosition> walls = [];
        var sight = new AnchorSight((_, to) => { asked.Add(to); return !walls.Contains(to); });
        GrappleAnchor At(WorldPosition p, double range = 30) => kiln.As(mod, () => GrappleAnchors.Add(p, _ => { }, new() { Range = range }));
        WorldPosition feet = default, ahead = new(0, 1.5, 14), aside = new(2, 1.5, 14), behind = new(0, 1.5, -14);
        GrappleAnchor best = At(ahead), next = At(aside), back = At(behind), far = At(new(0, 1.5, 20), 15);
        GrappleAnchor[] all = [next, back, far, best];
        GrappleAnchor? Get(long now, EntityId? who = null, ulong session = 7, WorldPosition? from = null, params GrappleAnchor[] of) =>
            sight.Choose(of.Length > 0 ? of : all, who ?? Host, session, from ?? feet, Vector3.UnitZ, now);
        int Asked() { var n = asked.Count; asked.Clear(); return n; }

        // The best aimed one, and nobody asks about the one beside it, one out of range or one behind the player.
        Assert.Same(best, Get(1000));
        Assert.Equal([ahead], asked);
        Asked();

        // Two seconds of steps, 60 a second: eight looks a second, not 60.
        for (var i = 1; i <= 120; i++) Assert.Same(best, Get(1000 + i * 1000 / 60));
        Assert.InRange(Asked(), 12, 17);

        // A wall in front of the best one: the next one. Both answers hold.
        walls.Add(ahead);
        Assert.Same(next, Get(5000));
        Assert.Same(next, Get(5010));
        Assert.Equal([ahead, aside], asked);
        Asked();
        walls.Clear();
        Assert.Same(best, Get(5000 + AnchorSight.Holds));
        Asked();

        // Asked at once: a new point, one set again in the same place, another player, the same player's next session.
        Get(6000);
        Asked();
        var again = At(ahead);
        Assert.Same(again, Get(6001, of: again));
        Get(6002, Guest);
        Get(6003, session: 8);
        Assert.Equal(3, Asked());
        // Also after a teleport of the player or of the point.
        Get(6004, from: new(0, 0, 2.5));
        Assert.Equal(1, Asked());
        Assert.True(kiln.As(mod, () => best.Move(new(0, 1.5, 11))));
        Get(6005, from: new(0, 0, 2.5));
        Assert.Equal(1, Asked());

        // What nobody asks for any more goes.
        sight.Forget(6006);
        Assert.NotEqual(0, sight.Count);
        sight.Forget(6005 + 2 * AnchorSight.Holds);
        Assert.Equal(0, sight.Count);
    }

    [Fact]
    public void OfTwoPointsInOnePlaceTheOlderOneIsTakenAlsoBehindABlockedOne()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<TkCommandsMod>();
        kiln.Step();
        WorldPosition saddle = new(2, 1.5, 14), wall = new(0, 1.5, 14);
        var sight = new AnchorSight((_, to) => to != wall);
        GrappleAnchor At(WorldPosition p) => kiln.As(mod, () => GrappleAnchors.Add(p, _ => { }));
        GrappleAnchor older = At(saddle), newer = At(saddle), blocked = At(wall);
        Assert.Same(older, sight.Choose([older, newer], Host, 7, default, Vector3.UnitZ, 1000));
        Assert.Same(older, sight.Choose([older, newer, blocked], Host, 7, default, Vector3.UnitZ, 1000));
    }

    [Fact]
    public void AFastPointIsLookedAtAgainAfterTwoMetresAndANewOneAtOnce()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<TkCommandsMod>();
        kiln.Step();
        List<WorldPosition> asked = [];
        var clear = true;
        var sight = new AnchorSight((_, to) => { asked.Add(to); return clear; });
        GrappleAnchor Add(WorldPosition p) => kiln.As(mod, () => GrappleAnchors.Add(p, _ => { }));
        // 20 m/s across the view, 60 steps a second, behind a wall from the start of the second half on.
        var flying = Add(new(-3, 1.5, 20));
        var late = 0;
        for (var i = 0; i < 18; i++)
        {
            clear = i < 9;
            WorldPosition at = new(-3 + i / 3d, 1.5, 20);
            Assert.True(kiln.As(mod, () => flying.Move(at)));
            var got = sight.Choose([flying], Host, 7, default, Vector3.UnitZ, 1000 + i * 1000 / 60);
            if (clear) Assert.Same(flying, got);
            else if (got != null) late++;
        }
        Assert.InRange(late, 0, 7);  // an eighth of a second at most
        for (var i = 1; i < asked.Count; i++) Assert.InRange(asked[i].DistanceTo(asked[i - 1]), 0, 2.34);
        // The player turns to another point in the same moment: it doesn't wait for the first one's turn.
        clear = true;
        var other = Add(new(14, 1.5, 0));
        Assert.Same(other, sight.Choose([flying, other], Host, 7, default, Vector3.UnitX, 1290));
        Assert.Equal(other.Position, asked[^1]);
    }

    [Fact]
    public void PlayersWhoSeeANewPointTogetherDoNotGoOnAskingTogether()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<TkCommandsMod>();
        kiln.Step();
        var asked = 0;
        var sight = new AnchorSight((_, _) => { asked++; return true; });
        GrappleAnchor[] all = [kiln.As(mod, () => GrappleAnchors.Add(new(0, 1.5, 14), _ => { }))];
        var most = 0;
        for (var step = 0; step < 60; step++)
        {
            asked = 0;
            for (uint p = 1; p <= 10; p++) Assert.NotNull(sight.Choose(all, new(p), p, default, Vector3.UnitZ, 1000 + step * 1000 / 60));
            if (step == 0) Assert.Equal(10, asked);  // nobody waits for a prompt
            else most = Math.Max(most, asked);
        }
        Assert.InRange(most, 1, 4);
    }

    [Fact]
    public void EveryoneNearSeesWhoHangsOnALineUntilItEnds()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<TkCommandsMod>();
        kiln.Step();
        Assert.Empty(GrappleLines.All);
        EntityRef body = new(new(4200), 23);
        kiln.Grapple.Body(body, Point);
        var hook = kiln.As(mod, () => GrappleAnchors.Attach(body, _ => { }, new() { Offset = Vector3.UnitY }));
        Assert.True(kiln.Grapple.Hold(hook, Host, default));
        kiln.Step();
        var line = Assert.Single(GrappleLines.All);
        Assert.Equal((Host, body.Id, false, true), (line.Player, line.Body, line.Drawn, line.GameRope));
        Assert.Equal(new WorldPosition(0, 1, 14), line.Point);
        Assert.Equal(Host, GrappleLines.Of(Host)?.Player);
        Assert.Null(GrappleLines.Of(Guest));
        kiln.As(mod, hook.Dispose);
        Assert.Empty(GrappleLines.All);

        var news = GrappleNews.Of(hook, Guest) with { Slot = 16, InSlot = new(1, 2, 3), Velocity = new(0, 6, 23) };
        var w = new NetWriter();
        news.Encode(w);
        var r = new NetReader(w.WrittenSpan);
        Assert.Equal(news, GrappleNews.Decode(ref r));
        Assert.Equal(0, r.Remaining);
        GrappleLines.Heard(news with { Velocity = new(float.NaN) });
        Assert.Empty(GrappleLines.All);
        GrappleLines.Heard(news);
        Assert.Equal(Guest, Assert.Single(GrappleLines.All).Player);
        GrappleLines.Clear();
    }

    [Fact]
    public void AGuessReachesAWholeRoundTripAndAStepOnEitherSide()
    {
        GrappleFrame f = new(Guest, 1, 1, 5000, 0, Point, new(24, 0, 0), 5_000_000_000);
        var line = new GrappleStages.Line(f, 1) { Received = Environment.TickCount64, Latency = .3 };
        Assert.Equal(24 * .4, line.Sample(5_400_000_000)!.Value.X, 2);
        Assert.Equal(24 * .5, line.Sample(5_900_000_000)!.Value.X, 2);  // no further than that
        Assert.InRange(line.Sample(0)!.Value.X, 24 * .3, 24 * .35);      // no clock: the round trip
    }

    [Fact]
    public void OneSlowStepDoesNotMakeAPointFast()
    {
        // Steps of a dedicated server under load: the clock in 1/60 s, the body's way in 1/120 s. The clock counts the long step at
        // once, the body makes up for it two steps later.
        (int Clock, int Body)[] slow = [(2, 2), (1, 2), (1, 6), (1, 0)];
        var speed = new GrappleSpeed(default);
        var x = 0d;
        double Step(int clock, int body) => speed.Step(new(x += 24 * body / 120d, 0, 0), clock / 60d).X;
        for (var k = 0; k < 20; ++k) Assert.Equal(24, Step(1, 2), 3);
        var read = slow.Select(s => Step(s.Clock, s.Body)).ToList();
        for (var k = 0; k < 5; ++k) read.Add(Step(1, 2));
        Assert.All(read, v => Assert.InRange(v, 24 * .8, 24 * 1.2));    // the steps alone say 12, 24, 72 and 0
        for (var k = 0; k < 10; ++k) Assert.Equal(24, Step(1, 2), 3);
    }

    [Theory]
    [InlineData(1, 1, 1)]          // 60 steps a second: the last step
    [InlineData(3, 3, 1)]          // 20
    [InlineData(2, 3, 2)]          // 24, where the steps take turns
    [InlineData(1, 2, 3)]
    public void APointThatTakesOffIsNotReadLate(int odd, int even, int most)
    {
        // From a standstill to 24 m/s in 0.4 s.
        var speed = new GrappleSpeed(default);
        double x = 0, v = 0, late = 0;
        for (var k = 0; k < 60; ++k)
        {
            var ticks = k % 2 == 0 ? even : odd;
            for (var t = 0; t < ticks; ++t) x += (v = Math.Min(24, k < 12 ? 0 : v + 1)) / 60;
            late = Math.Max(late, v - speed.Step(new(x, 0, 0), ticks / 60d).X);
        }
        // One metre a second is a 60th of a second here.
        Assert.InRange(late, -.01, most * (odd + even) / 2d + .01);
        Assert.Equal(24, v);
    }

    // What the game's program does to a player it pulls to itself, read out of the program (client 27410447) and not measured in
    // a game: 0.3 s of wind-up, then along the line from the start to where the point is now, eased out, no faster than 1.15 times
    // the curve and half a second up to 30 m/s. Straight: at the place Kiln gives it, half a second up to 30 m/s, and it lets go when
    // the last step went less than 3 m/s along the way. Its arc, collision and animation are left out.
    private sealed class Pulled(Vector3 at)
    {
        internal Vector3 At = at;
        internal bool LetGo;
        private Vector3 _start = at, _speed;

        internal void Step(Vector3 point, double t, double dt, bool straight)
        {
            if (t < .3)
            {
                _start = At;
                return;
            }
            if (straight)
            {
                var aim = GrappleStages.Over(WorldPosition.From(point), WorldPosition.From(At)).ToVector3();
                var (left, up) = (aim - At, 30 * Math.Min(1, (t - .3) / .5));
                var along = left.Length() > 0 ? Vector3.Normalize(left) : default;
                LetGo |= up > 15 && left.Length() > 0 && Math.Abs(Vector3.Dot(_speed, along)) < 3;
                _speed = along * (float)Math.Min(up, left.Length() / dt);
                At += _speed * (float)dt;
                return;
            }
            var way = point - _start;
            double far = way.Length(), time = Math.Max(far / 30 + .25, dt);
            var part = Math.Clamp(Vector3.Dot(At - _start, way) / (far * far), 0, 1);
            var next = _start + way * (float)(1 - Math.Pow(1 - Math.Min(1, part + dt / time), 3));
            var most = 1.15 * Math.Max(far, 3 * far * (1 - part) * (1 - part)) / time;
            if (t - .3 < .5) most = Math.Min(most, 30 * (t - .3) / .5);
            var step = next - At;
            At += step * (float)Math.Min(1, most * dt / Math.Max(step.Length(), 1e-6));
        }
    }

    [Theory]
    // speed, turn in degrees a second, climb, where the point is when the hook is thrown from 0,0,0, steps a second
    [InlineData(6, 57.3, 0, 0, 0, 14, 60)]     // slow enough for the game's curve
    [InlineData(6, 57.3, 0, 0, 0, 14, 20)]
    [InlineData(12, 57.3, 0, 0, 0, 14, 60)]
    [InlineData(12, 57.3, 0, 0, 0, 14, 20)]
    [InlineData(24, 22, 6, -20, 15, 10, 60)]   // it comes towards the player
    [InlineData(24, 22, 6, 0, 20, 20, 60)]     // it crosses
    [InlineData(24, 22, 6, 18, 15, 10, 60)]    // it flies away
    [InlineData(24, 22, 6, -20, 15, 10, 20)]
    [InlineData(24, 22, 6, 0, 20, 20, 20)]
    [InlineData(24, 22, 6, 18, 15, 10, 20)]
    public void ARisingTurnWithLossAnd150msEachWayIsReachedOnBothSides(double speed, double degrees, double climb,
        double x, double y, double z, int rate)
    {
        // By the player's own steps: the server runs step k 150 ms after the client did, with the point of that moment, and the
        // newest sample the client had for it was read a whole round trip of steps before.
        double dt = 1d / rate, turn = degrees * Math.PI / 180, radius = Math.Sqrt(speed * speed - climb * climb) / turn;
        WorldPosition PointAt(int k) => new(x + radius * Math.Sin(turn * k * dt), y + climb * k * dt, z + radius * (Math.Cos(turn * k * dt) - 1));
        long TimeAt(int k) => 5_000_000_000L + (long)(k * 1e9 * dt);
        static bool Lost(int k) => ((k % 17) + 17) % 17 is 0 or 1;
        var trip = (int)Math.Round(.3 / dt);
        Pulled client = new(Vector3.Zero), server = new(Vector3.Zero);
        double guess = 0, apart = 0;
        double above = double.MaxValue;
        int arrived = -1, close = -1;
        for (var k = 0; k < 8 * rate && close < 0; ++k)
        {
            var last = k - trip;
            while (Lost(last)) --last;
            GrappleFrame f = new(Host, 1, 1, 5000, 0, PointAt(last), GrappleAnchors.Way(PointAt(last - 1), PointAt(last)) * rate, TimeAt(last));
            var line = new GrappleStages.Line(f, 1) { Received = Environment.TickCount64, Latency = .3 };
            var guessed = line.Sample(TimeAt(k))!.Value;
            guess = Math.Max(guess, guessed.DistanceTo(PointAt(k)));
            client.Step(guessed.ToVector3(), k * dt, dt, f.Fast);
            server.Step(PointAt(k).ToVector3(), k * dt, dt, f.Fast);
            apart = Math.Max(apart, Vector3.Distance(client.At, server.At));
            if (PointAt(k).DistanceTo(WorldPosition.From(server.At)) is > 2 and < 3)
                above = Math.Min(above, server.At.Y - PointAt(k).Y);
            bool Reached(double within) => GrappleAnchor.Reached(WorldPosition.From(server.At), PointAt(k), PointAt(k + 1), within);
            if (arrived < 0 && Reached(1)) arrived = k;
            if (Reached(.25)) close = k;
        }
        output.WriteLine($"{speed} m/s, {rate} Hz: the guess is off by {guess:F2} m at most, the player's own screen by {apart:F2} m, " +
            $"arrival after {arrived * dt:F2} s, {server.At.Length():F0} m away.");
        Assert.InRange(guess, .1, rate == 60 ? .75 : 1.1);
        Assert.InRange(apart, 0, speed > 8 ? 1.75 : .8);  // most in the last tenth of a second, when one side turns down first
        if (speed > 8) Assert.InRange(above, 1, 3);       // from above, not through the body
        Assert.False(client.LetGo || server.LetGo);
        Assert.InRange(arrived * dt, .5, 5.6);     // over a second longer than along the curve, which it may fall off
        Assert.InRange(close * dt, arrived * dt, 5.7);
    }
}
