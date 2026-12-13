// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;

namespace AttachmentReplicationTest;

public sealed class AttachmentReplicationTestMod : Mod
{
    private const string Test = "attachment-replication-test";
    private const string Saber = "Enemy_Scavenger_ColdHeights_SnowSabertooth_Tamed";
    private const string Root = "EntityAttachment";
    private const string ServerSlot = "ServerSlotAttachment";
    private const string Slot = "SlotAttachment";
    private const string GraphSlots = "ServerAnimationGraphSlotComponent";
    private const string Transform = "CurrentTransform";
    private static readonly SpawnOptions Transient = new() { Flags = SpawnFlags.Transient, Tag = Test };
    private EntityRef _parent, _child;
    private int _bot;
    private bool _fakes;

    public override void OnLoad() => _ = Run();

    public override void OnUnload() => CleanUp();

    private async Task Run()
    {
        var failed = 0;
        try
        {
            var sentinel = Path.Combine(Context.DataDirectory, "run");
            await Until(() => File.Exists(sentinel), 6000, "fixture was not started");
            File.Delete(sentinel);
            await Until(() => Capabilities.Is("spawn.world"), 1000, "save never finished loading");
            Require(Attachments.RootAvailable, Capabilities.Why("attachments.root"));

            var center = new WorldPosition(3845.25, 835, 1480.25);
            await Build.Load(Build.BoxAround(center, 20, 100, 20));
            var column = Build.BoxAround(center with { Y = center.Y - 28 }, 0.1, 128, 0.1);
            Require(Build.TryRead(column, out var cells) && cells is { Length: > 0 }, "fixture terrain unavailable");
            var grid = Build.Grid ?? throw new InvalidOperationException("terrain grid unavailable");
            var i = Array.FindLastIndex(cells!, cell => !cell.IsAir);
            Require(i >= 0, "fixture floor unavailable");
            var floor = Build.CornerOf(new CellPos(column.X, column.Y + i / (column.SizeX * column.SizeZ), column.Z)).Y;
            center = center with { Y = floor + grid.CellSize + 1 };

            _parent = EntityRef.Of(await Spawn.Entity(Saber, center, 0, Transient));
            Require(_parent.HasSerial, "stock parent did not spawn with a serial");
            _child = EntityRef.Of(await Spawn.Entity(Saber, center with { X = center.X + 4 }, 0, Transient));
            Require(_child.HasSerial, "stock child did not spawn with a serial");
            var offset = new AttachmentOffset(new(0.7f, 1.6f, 0), Quaternion.Identity);
            var start = Attachments.Attach(new(Capture(_parent), Capture(_child), AttachmentTarget.Root, offset, true));
            var handle = start.Handle ?? throw new InvalidOperationException($"root attach refused: {start.Reason}");
            await Until(() => handle.Current.Status == AttachmentStatus.Active, 120, "root attachment did not activate");
            await RequireServer(Root, true);

            var peers = ReplicationLab.AddFakePeers(2);
            _fakes = true;
            var first = peers[0].Machine;
            var late = peers[1].Machine;
            Relevant(first);
            var firstCreate = await Observe("root create", first);
            RequireRootOffset(first, offset.Position);
            var firstY = DecodeY(ReplicationLab.Decoded(first, _child, Transform)!);

            offset = offset with { Position = offset.Position + new Vector3(0, 5, 0) };
            Require(handle.Update(offset).Status == AttachmentStatus.Pending, "root update was refused");
            await Until(() => handle.Current.Relation.Offset == offset, 120, "root update did not activate");
            await Observe("root update", first, firstCreate, afterY: firstY + 2);
            RequireRootOffset(first, offset.Position);
            Relevant(late);
            var lateCreate = await Observe("root late relevance create", late, afterY: firstY + 2);
            RequireRootOffset(late, offset.Position);

            Require(handle.End().Status == AttachmentStatus.Ending, "root end was refused");
            await Until(() => handle.Current.Status == AttachmentStatus.Ended, 120, "root removal not confirmed");
            await RequireServer(Root, false);
            var moved = await Teleport.To(Live(_child), center with { X = center.X - 6 });
            Require(moved.Ok, $"post-detach movement refused: {moved.Reason}");
            await Observe("root end", late, lateCreate);
            Require(ReplicationLab.Decoded(late, _child, Root) is null, "loopback retained root after the new transform");
            var detachedY = DecodeY(ReplicationLab.Decoded(late, _child, Transform)!);
            ReplicationLab.RemoveFakePeers();
            _fakes = false;

            // Allocate fresh decoder peers after the actual bot acquires its real player and machine slots.
            _bot = LabBots.Join("S1 Point Animation Observer");
            await Until(() => LabBots.Info(_bot) is { InGame: true, Ended: false }, 400, "point observer failed to join");
            var watcher = LabBots.Info(_bot)?.Entity ?? throw new InvalidOperationException("point observer disappeared");
            LabBots.SetReady(_bot);
            var staged = await Teleport.To(watcher, center with { X = center.X + 5 }, new TeleportOptions { FindGround = true });
            Require(staged.Ok, $"could not stage the point observer: {staged.Reason}");

            Require(Capabilities.Is("attachments.slot"), Capabilities.Why("attachments.slot"));
            var parentBody = Creatures.Of(Live(_parent));
            parentBody.Scale = 0.75f;
            await Until(() => World.Transform(_parent) is { } body && Math.Abs(body.Scale.X - 0.75f) < 0.001f,
                120, "point parent did not acquire its test scale");
            var chest = EnumValue("keen::AttachmentSlot", "Chest");
            Require(chest < 64, "chest slot is outside the reflected initialized-slots mask");
            var initialized = FieldOffset<ulong>(GraphSlots, "slotsInitialized");
            await Until(() => World.ReadBytes(_parent, GraphSlots) is { } slots &&
                (BinaryPrimitives.ReadUInt64LittleEndian(slots.AsSpan(initialized)) & (1UL << chest)) != 0,
                180, "the scaled parent's Chest slot did not initialize next to the observer");
            var pointStart = Attachments.Attach(new(Capture(_parent), Capture(_child), AttachmentTarget.Point(chest), offset, false));
            var point = pointStart.Handle ?? throw new InvalidOperationException($"point refused: {pointStart.Reason}");
            await Until(() => point.Current.Status == AttachmentStatus.Active, 120, "point did not activate");
            await RequireServer(ServerSlot, true);
            var pointInitial = World.Transform(_child) ?? throw new InvalidOperationException("point child's transform is unavailable");
            var parentInitial = World.Transform(_parent) ?? throw new InvalidOperationException("point parent's transform is unavailable");
            var turned = await Teleport.To(Live(_parent), parentInitial.Position with { X = parentInitial.Position.X + 4 },
                new TeleportOptions { YawDegrees = 65 });
            Require(turned.Ok, $"could not move the scaled parent: {turned.Reason}");
            for (var step = 0; step < 12; step++) await Context.Scheduler.NextTick();
            var pointFinal = World.Transform(_child) ?? throw new InvalidOperationException("point child's transform disappeared");
            var pointTravel = pointFinal.Position.DistanceTo(pointInitial.Position);
            Log.Info($"{Test}: scaled point server sample initial={pointInitial.Position} final={pointFinal.Position} " +
                $"travel={pointTravel:F3}m scale={pointFinal.Scale} detachedY={detachedY:F3}");
            Require(pointTravel > 1 && Vector3.Distance(pointFinal.Scale, Vector3.One) < 0.001f,
                "point child did not follow the scaled parent's motion at unit scale");

            var pointPeer = ReplicationLab.AddFakePeers(1).Single().Machine;
            _fakes = true;
            Relevant(pointPeer);
            var pointCreate = await Observe("scaled point fresh create", pointPeer, nearLive: true, awayFrom: pointInitial.Position);
            var parentMoved = World.Transform(_parent) ?? throw new InvalidOperationException("scaled parent disappeared");
            var beforeResnapshot = World.Transform(_child)?.Position ?? throw new InvalidOperationException("point child disappeared");
            var movedAgain = await Teleport.To(Live(_parent), parentMoved.Position with { X = parentMoved.Position.X + 3 });
            Require(movedAgain.Ok, $"could not test point resnapshot: {movedAgain.Reason}");
            await Until(() => World.Transform(_child) is { } body && body.Position.DistanceTo(beforeResnapshot) > 1,
                120, "point child did not follow the resnapshot movement");
            var movedPointTick = await Observe("scaled point update", pointPeer, pointCreate, nearLive: true, awayFrom: beforeResnapshot);

            var beforeOffset = World.Transform(_child)?.Position ?? throw new InvalidOperationException("point child disappeared");
            offset = offset with { Position = offset.Position + new Vector3(0, 3, 0) };
            Require(point.Update(offset).Status == AttachmentStatus.Pending, "point offset update refused");
            await Until(() => point.Current.Relation.Offset == offset, 120, "point offset update did not confirm");
            var rawPoint = World.ReadBytes(_child, ServerSlot);
            Require(rawPoint is not null && MemoryMarshal.Read<Vector3>(rawPoint.AsSpan(
                FieldOffset<Vector3>(ServerSlot, "offset.localOffset"))) == offset.Position,
                "point's engine recipe did not preserve the requested metre offset");
            // Animated joint axes can tilt during a turn. Do not assume a
            // local Y offset moves the child along world Y.
            await Until(() => World.Transform(_child) is { } body && body.Position.DistanceTo(beforeOffset) > 1,
                180, "point offset did not move the child");
            await Observe("scaled point offset delta", pointPeer, movedPointTick, nearLive: true, awayFrom: beforeOffset);
            Require(point.End().Status == AttachmentStatus.Ending, "point end was refused");
            await Until(() => point.Current.Status == AttachmentStatus.Ended, 120, "point removal did not confirm");
            await RequireServer(ServerSlot, false);

            var stats = ReplicationLab.LoopbackStats();
            Require(stats.Messages > 0 && stats.Acked > 0 && stats.DecodeFaults == 0,
                $"loopback did not decode and acknowledge cleanly: {stats}");
            Log.Info($"{Test}: PASS server encoder and loopback decoder, {stats.Messages} messages, {stats.Acked} acknowledged");
        }
        catch (Exception e)
        {
            failed++;
            Log.Error($"{Test}: FAIL {e}");
        }
        finally
        {
            failed += CleanUp();
            Log.Info($"{Test} done: {failed} FAIL");
        }
    }

    private int CleanUp()
    {
        var failures = 0;
        if (_fakes) Attempt(() =>
        {
            ReplicationLab.RemoveFakePeers();
            _fakes = false;
        });
        if (_bot != 0) Attempt(() =>
        {
            if (LabBots.Info(_bot) is { Ended: false }) LabBots.Leave(_bot);
            _bot = 0;
        });
        if (_child.HasSerial) Attempt(() => { _ = Spawn.DestroyIfAlive(_child); _child = default; });
        if (_parent.HasSerial) Attempt(() => { _ = Spawn.DestroyIfAlive(_parent); _parent = default; });
        return failures;

        void Attempt(Action release)
        {
            try { release(); }
            catch (Exception e) { failures++; Log.Error($"{Test}: cleanup failed: {e}"); }
        }
    }

    private void RequireRootOffset(int machine, Vector3 expected)
    {
        var root = ReplicationLab.Decoded(machine, _child, Root) ??
            throw new InvalidOperationException($"machine {machine} has no decoded root relation");
        var offset = MemoryMarshal.Read<Vector3>(root.Bytes.Span[FieldOffset<Vector3>(Root, "offset.localOffset")..]);
        Require(Vector3.Distance(expected, offset) < 0.0001f, $"machine {machine} decoded outdated root offset {offset}");
        Log.Info($"{Test}: machine={machine} root offset {offset} verified at native send step {root.Tick}");
    }

    private void Relevant(int machine)
    {
        ReplicationLab.ForceRelevant(machine, Live(_parent));
        ReplicationLab.ForceRelevant(machine, Live(_child));
    }

    private async Task<uint> Observe(string phase, int machine, uint after = 0, double? afterY = null,
        bool nearLive = false, WorldPosition? awayFrom = null)
    {
        ReplLabDecoded? control = null;
        await Until(() =>
        {
            control = ReplicationLab.Decoded(machine, _child, Transform);
            if (control is not { } value || value.Tick <= after) return false;
            if (afterY is not null && DecodeY(value) <= afterY.Value) return false;
            var decoded = DecodePosition(value);
            if (nearLive)
            {
                if (World.Transform(_child) is not { } live) return false;
                if (decoded.DistanceTo(live.Position) >= 0.5) return false;
            }
            if (awayFrom is not null && decoded.DistanceTo(awayFrom.Value) <= 1.0) return false;
            return true;
        }, 180, $"{phase}: encoded child transform did not advance beyond {after} with the expected position");
        var sample = control ?? throw new InvalidOperationException("missing decoded transform");
        var parentTransform = Decoded(machine, _parent, Transform);
        var components = string.Join(", ", new[] { Root, ServerSlot, Slot }.Select(name =>
            $"{name}=server:{(World.Has(_child, name) ? "present" : "absent")}/decoder:{Decoded(machine, _child, name)}"));
        Log.Info($"{Test}: {phase} parent={_parent} child={_child} machine={machine} transform={sample.Tick}/{DecodeY(sample):F3}m Y " +
            $"parentControl={parentTransform} {components}");
        return sample.Tick;
    }

    private static string Decoded(int machine, EntityId entity, string name) =>
        ReplicationLab.Decoded(machine, entity, name) is { } value ? $"present@{value.Tick}/{value.Bytes.Length}B" : "absent";

    private Task RequireServer(string component, bool present) =>
        Until(() => World.Has(_child, component) == present, 120, $"{component} presence did not become {present}");

    private async Task Until(Func<bool> ready, int steps, string reason)
    {
        for (var i = 0; i < steps; i++)
        {
            if (!_parent.IsNone) _ = Live(_parent);
            if (!_child.IsNone) _ = Live(_child);
            if (ready()) return;
            await Context.Scheduler.NextTick();
        }
        throw new InvalidOperationException(reason);
    }

    private static EntityId Live(EntityRef entity) =>
        entity.IsAlive ? entity.Id : throw new InvalidOperationException($"lost fixture spawn {entity}");

    private static AttachmentEntity Capture(EntityRef entity) =>
        Attachments.Capture(entity) ?? throw new InvalidOperationException($"could not capture {entity}");

    private static GameType Type(string name) =>
        GameTypes.Find(name) ?? throw new InvalidOperationException($"missing reflected type {name}");

    private static byte EnumValue(string type, string name) =>
        checked((byte)Type(type).EnumValues.Single(value => value.Name == name).Value);

    private static int FieldOffset<T>(string component, string path) where T : unmanaged
    {
        var type = Type(component);
        var offset = 0;
        foreach (var name in path.Split('.'))
        {
            var field = type.Field(name) ?? throw new InvalidOperationException($"missing field {component}.{path}");
            offset += field.Offset;
            type = field.Type.Resolved;
        }
        Require(type.Size == Unsafe.SizeOf<T>(), $"reflected field size changed: {component}.{path}");
        return offset;
    }

    private static double DecodeY(ReplLabDecoded value) => DecodeAxis(value, "transform.position.y");

    private static WorldPosition DecodePosition(ReplLabDecoded value) =>
        new(DecodeAxis(value, "transform.position.x"), DecodeY(value), DecodeAxis(value, "transform.position.z"));

    private static double DecodeAxis(ReplLabDecoded value, string axis) =>
        BinaryPrimitives.ReadInt64LittleEndian(value.Bytes.Span[FieldOffset<long>(Transform, axis)..]) / 4294967296.0;

    private static void Require(bool result, string reason)
    {
        if (!result) throw new InvalidOperationException(reason);
    }
}
