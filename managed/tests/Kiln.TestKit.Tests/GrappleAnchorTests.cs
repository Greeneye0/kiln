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
        var stock = aiming.ToArray();
        Assert.False(layout.Offer(aiming, targets, page + 1, default));
        Assert.Equal(stock, aiming);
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
        Assert.True(layout.Refresh(shot, page, null));
        Assert.Equal(layout.Exit, shot[layout.State]);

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
        Program("hook_shot_update", ["HookShotTargeting"], ["HookShot"]);
        var who = kiln.Entities.Create();
        void Set(string name, byte[] data) => kiln.Entities.SetBytes(who, name, data);
        var bars = new byte[Find("ecs::SlotSelection").Size];
        MemoryMarshal.Write(bars.AsSpan(layout.Bars), page);
        Set("SlotSelection", bars);
        Set("PlayerInput", new byte[Find("ecs::PlayerInput").Size]);
        Set("HookShot", new byte[layout.ShotSize]);
        Set("HookShotTargeting", new byte[layout.OfferSize]);
        Set("SelectedTargets", new byte[layout.SelectedSize]);
        var stages = new GrappleStages(WorldKind.Server, layout);
        try
        {
            kiln.Run(() => { stages.Ready(); });
            kiln.Step(2);
            Assert.True(kiln.Run(stages.Ready));
            GrappleFrame frame = new(who, 1, 1, page, Point, default, 1);
            var line = stages.Lines[who] = new(frame, 1);
            var trigger = new byte[layout.ShotSize];
            MemoryMarshal.Write(trigger.AsSpan(layout.Trigger), page);
            Set("HookShot", trigger);
            kiln.Step();
            var entered = kiln.Entities.GetBytes(who, "HookShot")!;
            Assert.Equal(layout.Enter, entered[layout.State]);
            entered[layout.State] = layout.Update;
            Set("HookShot", entered);
            line.Current = frame with { Point = new(9, 0, 1) };
            kiln.Step();
            Assert.True(line.Held);
            Assert.Equal(9L << 32, BitConverter.ToInt64(kiln.Entities.GetBytes(who, "HookShot")!, layout.Position));
            line.Current = null;
            kiln.Step();
            Assert.Equal(layout.Exit, kiln.Entities.GetBytes(who, "HookShot")![layout.State]);
            Assert.Empty(kiln.Programs.Marks);
        }
        finally { kiln.Run(stages.Dispose); }
    }

    [Fact]
    public void TurningAtTwelveMetresPerSecondWithLossAnd150msEachWay()
    {
        // Deterministic 60 Hz clock, 12 m radius at 1 rad/s. Client keeps the
        // button down until authority receives it. Model the player as a 30 m/s
        // pursuer, not a reproduction of the game's ramp, collision or animation.
        const int delay = 9;
        static bool Lost(int step) => step % 17 is 0 or 1;
        static long TimeAt(int i) => 5_000_000_000L + i * 1_000_000_000L / 60;
        static WorldPosition PointAt(int i) => new(12 * Math.Sin(i / 60d), 0, 8 + 12 * Math.Cos(i / 60d));
        static Vector3 Follow(Vector3 player, Vector3 target) =>
            player + Vector3.Normalize(target - player) * Math.Min(.5f, Vector3.Distance(player, target));
        var client = Vector3.Zero;
        var server = Vector3.Zero;
        var high = 0d;
        var players = 0f;
        var start = -1;
        var local = -1;
        var remote = -1;
        var dropped = 0;
        for (var i = 0; i < 180; ++i)
        {
            var last = i - delay;
            while (Lost(last)) { --last; ++dropped; }
            var point = PointAt(last);
            var velocity = (point.ToVector3() - PointAt(last - 1).ToVector3()) * 60;
            GrappleFrame f = new(Host, 1, 1, 5000, point, velocity, TimeAt(last));
            var line = new GrappleStages.Line(f, 1) { Received = Environment.TickCount64, Latency = .15 };
            var predicted = line.Sample(TimeAt(i))!.Value;
            var actual = PointAt(i);
            high = Math.Max(high, actual.DistanceTo(predicted));
            if (start < 0 && i >= delay && !Lost(i - delay)) start = i;
            if (local < 0)
            {
                client = Follow(client, predicted.ToVector3());
                if (WorldPosition.From(client).DistanceTo(predicted) <= GrappleAnchors.Arrival) local = i;
            }
            if (start >= 0 && remote < 0)
            {
                server = Follow(server, actual.ToVector3());
                if (WorldPosition.From(server).DistanceTo(actual) <= GrappleAnchors.Arrival) remote = i;
            }
            players = Math.Max(players, Vector3.Distance(server, client));
            if (local >= 0 && remote >= 0) break;
        }
        output.WriteLine($"Turn: endpoint max {high:F4} m, player max {players:F4} m, server start {start}, client arrival {local}, server arrival {remote}, skipped samples {dropped}.");
        Assert.Equal(11, start);
        Assert.InRange(high, .1, .25);
        Assert.InRange(players, 5, 7);
        Assert.InRange(local, 1, 179);
        Assert.InRange(remote, start, 179);
    }
}
