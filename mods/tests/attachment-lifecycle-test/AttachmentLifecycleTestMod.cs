// SPDX-License-Identifier: MIT
using System.Numerics;
using Kiln;

namespace AttachmentLifecycleTest;

public sealed class AttachmentLifecycleTestMod : Mod
{
    private const string Test = "attachment-lifecycle-test";
    private const string Saber = "Enemy_Scavenger_ColdHeights_SnowSabertooth_Tamed";
    private const string Prop = "Prop_Furniture_Comfort5_Desert_Chair_01";
    private readonly List<EntityRef> _bodies = [];
    private readonly SpawnOptions _spawn = new() { Tag = Test, Flags = SpawnFlags.Transient };
    private readonly List<AttachmentNotice> _notices = [];
    private AttachmentPhase _veto;

    public override void OnLoad() => _ = Run();

    private async Task Run()
    {
        var failed = 0;
        try
        {
            var sentinel = Path.Combine(Context.DataDirectory, "run");
            await Until(() => File.Exists(sentinel), 6000, "fixture was not started");
            File.Delete(sentinel);
            Require(Attachments.RootAvailable, Capabilities.Why("attachments.root"));
            await Until(() => Capabilities.Is("spawn.world"), 1000, "server save never finished loading");
            var center = await Ground();
            using var observer = Attachments.Watch(notice =>
            {
                _notices.Add(notice);
                return _veto != notice.Phase;
            });

            var parent = await Body(Saber, center);
            var child = await Body(Prop, center with { X = center.X + 5 });
            var other = await Body(Saber, center with { X = center.X - 5 });

            await Case("prop root and teardown", () => PropCarry(parent, child, other));
            await Case("creature child death", () => CreatureDeath(other));
            await Case("unguarded mortal player refuses and rejoin carries no relation", () => PlayerRefusal(other));
        }
        catch (Exception ex)
        {
            failed++;
            Log.Error($"{Test}: setup failed: {ex}");
        }
        finally
        {
            foreach (var entity in _bodies)
            {
                try { _ = Spawn.DestroyIfAlive(entity); }
                catch (Exception e) { failed++; Log.Error($"{Test}: cleanup failed for {entity}: {e}"); }
            }
            Log.Info($"{Test} done: {failed} FAIL");
        }

        async Task Case(string name, Func<Task<string>> test)
        {
            try { Log.Info($"{Test}: PASS {name}: {await test()}"); }
            catch (Exception e) { failed++; Log.Error($"{Test}: FAIL {name}: {e}"); }
        }
    }

    private static async Task<WorldPosition> Ground()
    {
        var center = new WorldPosition(3845.25, 835, 1480.25);
        await Build.Load(Build.BoxAround(center, 20, 100, 20));
        var column = Build.BoxAround(center with { Y = center.Y - 28 }, 0.1, 128, 0.1);
        Require(Build.TryRead(column, out var cells) && cells is { Length: > 0 }, "fixture terrain is unavailable");
        var grid = Build.Grid ?? throw new InvalidOperationException("terrain grid unavailable");
        var i = Array.FindLastIndex(cells!, cell => !cell.IsAir);
        Require(i >= 0, "fixture floor is unavailable");
        var floor = Build.CornerOf(new CellPos(column.X, column.Y + i / (column.SizeX * column.SizeZ), column.Z)).Y;
        return center with { Y = floor + grid.CellSize + 1 };
    }

    private async Task<string> PropCarry(EntityRef parent, EntityRef child, EntityRef other)
    {
        var offset = new AttachmentOffset(new(1.2f, 2.4f, 0.8f), Quaternion.Identity);
        var relation = Relation(parent, child, offset);
        Require(Attachments.Attach(relation with { InheritScale = false }).Snapshot.Reason == AttachmentReason.Invalid,
            "root accepted without scale consent");
        Require(Attachments.Attach(relation with { Target = AttachmentTarget.Point(1) }).Snapshot.Reason == AttachmentReason.Invalid,
            "animated point accepted root scale inheritance");
        var handle = await Attach(relation);
        Require(Attachments.Attach(Relation(child, parent, offset)).Snapshot.Reason == AttachmentReason.Cycle, "cycle was accepted");

        var initial = Transform(parent);
        var maxError = 0.0;
        var priorStepError = 0.0;
        var turn = 0.0f;
        var previous = initial;
        Task<TeleportResult>? move = null;
        for (var i = 0; i < 30; i++)
        {
            if (i % 6 == 0 && move is null)
                move = Teleport.To(Live(parent), initial.Position with { X = initial.Position.X + i / 3.0 },
                    new TeleportOptions { YawDegrees = i * 10 });
            await Context.Scheduler.NextTick();
            if (move is { IsCompleted: true })
            {
                var moved = await move;
                Require(moved.Ok, $"parent teleport failed: {moved.Reason}");
                move = null;
            }
            var current = Transform(parent);
            var carried = Transform(child);
            maxError = Math.Max(maxError, Error(current, carried, offset));
            priorStepError = Math.Max(priorStepError, Error(previous, carried, offset));
            turn = Math.Max(turn, 1 - Math.Abs(Quaternion.Dot(initial.Rotation, current.Rotation)));
            previous = current;
        }
        if (move is not null) Require((await move).Ok, "last parent teleport failed");
        Require(maxError < 0.001 && priorStepError > 0.5 && turn > 0.02,
            $"same-step error {maxError:F6} m, previous sample error {priorStepError:F6} m, turn {turn:F3}");

        var attempt = await Teleport.To(child, Transform(child).Position with { X = Transform(child).Position.X + 20 });
        await Context.Scheduler.NextTick();
        Require(Error(Transform(parent), Transform(child), offset) < 0.001, "child teleport displaced the managed attachment");

        offset = offset with { Position = new(-1, 3, 1.5f) };
        Require(handle.Update(offset).Status == AttachmentStatus.Pending, "offset update not staged");
        await Until(() => handle.Current.Relation.Offset == offset, 100, "updated offset not observed");
        await Context.Scheduler.NextTick();
        Require(Error(Transform(parent), Transform(child), offset) < 0.001, "engine did not apply the new offset");

        var creature = Creatures.Of(Live(parent));
        creature.Scale = 0.75f;
        await Until(() => Vector3.Distance(Transform(child).Scale, new(0.75f)) < 0.001f, 100,
            "attached child did not inherit changed parent scale");
        Require(Error(Transform(parent), Transform(child), offset) < 0.001,
            "changing scale altered the distinct root offset in metres");

        var proposed = Relation(other, child, offset);
        try
        {
            _veto = AttachmentPhase.BeforeAttach;
            Require(Attachments.Attach(proposed).Snapshot.Reason == AttachmentReason.Vetoed, "replacement did not honor veto");
            Require(handle.Current.Status == AttachmentStatus.Active, "rejected replacement dropped the original");

            _veto = AttachmentPhase.BeforeEnd;
            Require(handle.End().Reason == AttachmentReason.Vetoed, "end did not honor veto");
        }
        finally { _veto = default; }
        var replacement = await Attach(proposed);
        Require(handle.End().Reason == AttachmentReason.Stale && replacement.Current.Status == AttachmentStatus.Active,
            "old handle modified its replacement");
        var ended = _notices.FindIndex(n => n.Phase == AttachmentPhase.FinalEnd && n.Snapshot.Id == handle.Id);
        var attached = _notices.FindIndex(n => n.Phase == AttachmentPhase.Attached && n.Snapshot.Id == replacement.Id);
        Require(ended >= 0 && attached > ended, "reparent notifications were out of order");

        await KillBody(parent);
        Require(replacement.Current.Status == AttachmentStatus.Active, "old parent's destruction affected replacement");
        var removal = await Body(Saber, Transform(other).Position with { X = Transform(other).Position.X + 4 });
        var third = await Attach(Relation(removal, child, offset));
        await KillBody(removal);
        await Until(() => third.Current.Status == AttachmentStatus.Ended, 100, "lost parent retained a relation");
        Require(third.Current.Reason == AttachmentReason.ParentGone && !World.Has(child, "EntityAttachment"),
            "parent disappearance left the component installed");
        Require(_notices.Count(n => n.Phase == AttachmentPhase.FinalEnd && n.Snapshot.Id == third.Id) == 1,
            "forced end was not delivered exactly once");
        return $"same-sample maximum {maxError:F6} m, previous-sample maximum {priorStepError:F6} m, child teleport {attempt.Status}/{attempt.Flags}";
    }

    private async Task<string> CreatureDeath(EntityRef parent)
    {
        var child = await Body(Saber, Transform(parent).Position with { X = Transform(parent).Position.X + 4 });
        var handle = await Attach(Relation(parent, child, new(new(0, 2, 0), Quaternion.Identity)));
        var hit = await Combat.Kill(Live(child));
        Require(hit.Ok, $"fixture kill refused: {hit.Reason}");
        await Until(() => handle.Current.Status == AttachmentStatus.Ended, 100, "dead child remained attached");
        Require(handle.Current.Reason is AttachmentReason.ChildDied or AttachmentReason.ChildGone,
            $"unexpected terminal reason {handle.Current.Reason}");
        Require(!child.IsAlive || !World.Has(child, "EntityAttachment"), "dead child retained a relation component");
        return handle.Current.Reason.ToString();
    }

    private async Task<string> PlayerRefusal(EntityRef parent)
    {
        var bot = 0;
        try
        {
            bot = LabBots.Join("L02 Attachment Guard");
            var child = await ReadyBot(bot);
            var original = Relation(parent, EntityRef.Of(child), new(new(0, 2, 0), Quaternion.Identity));
            Require(Attachments.Attach(original).Snapshot.Reason == AttachmentReason.GuardUnavailable,
                "unqualified player attached through public API");
            Require(!World.Has(child, "EntityAttachment"), "player acquired a relation component after refusal");
            LabBots.Leave(bot);
            await Until(() => LabBots.Info(bot) is { Ended: true }, 300, "bot did not leave");
            bot = LabBots.Join("L02 Attachment Guard");
            var rejoined = await ReadyBot(bot);
            Require(!World.Has(rejoined, "EntityAttachment"), "rejoined player has a stale relation");
            Require(!Attachments.Attach(original).Ok, "stale player incarnation was accepted");
            return $"old {child}, new {rejoined}, both uncarried";
        }
        finally
        {
            if (bot != 0 && LabBots.Info(bot) is { Ended: false }) LabBots.Leave(bot);
        }
    }

    private async Task<EntityId> ReadyBot(int bot)
    {
        await Until(() => LabBots.Info(bot) is { InGame: true, Ended: false }, 750, "bot failed to join");
        var state = LabBots.Info(bot) ?? throw new InvalidOperationException("bot disappeared");
        LabBots.SetReady(bot);
        await Until(() => Players.All.Any(p => p.Entity == state.Entity && p.InGame) && Combat.GetHealth(state.Entity) is { Dead: false },
            750, "joined bot had no mortal body");
        return state.Entity;
    }

    private AttachmentRelation Relation(EntityRef parent, EntityRef child, AttachmentOffset offset) =>
        new(Capture(parent), Capture(child), AttachmentTarget.Root, offset, true);

    private static AttachmentEntity Capture(EntityRef entity) =>
        Attachments.Capture(entity) ?? throw new InvalidOperationException($"could not capture {entity}");

    private async Task<AttachmentHandle> Attach(AttachmentRelation relation)
    {
        var result = Attachments.Attach(relation);
        var handle = result.Handle ?? throw new InvalidOperationException($"attach refused: {result.Reason}");
        await Until(() => handle.Current.Status is AttachmentStatus.Active or AttachmentStatus.Ended, 100, "no attachment confirmation");
        Require(handle.Current.Status == AttachmentStatus.Active, $"attachment ended: {handle.Current.Reason}");
        return handle;
    }

    private async Task<EntityRef> Body(string template, WorldPosition position)
    {
        var entity = EntityRef.Of(await Spawn.Entity(template, position, 0, _spawn));
        Require(entity.HasSerial, $"{template} did not spawn with a serial");
        _bodies.Add(entity);
        return entity;
    }

    private async Task KillBody(EntityRef entity)
    {
        Require(Spawn.DestroyIfAlive(entity), "could not remove stock parent");
        _bodies.Remove(entity);
        await Until(() => !entity.IsAlive, 100, "parent did not despawn");
    }

    private async Task Until(Func<bool> ready, int steps, string reason)
    {
        for (var i = 0; i < steps; i++)
        {
            if (ready()) return;
            await Context.Scheduler.NextTick();
        }
        throw new InvalidOperationException(reason);
    }

    private static EntityId Live(EntityRef entity) => entity.IsAlive ? entity.Id : throw new InvalidOperationException($"lost {entity}");

    private static EntityTransform Transform(EntityRef id) => World.Transform(Live(id)) ?? throw new InvalidOperationException($"no transform for {id}");
    private static double Error(EntityTransform parent, EntityTransform child, AttachmentOffset offset)
    {
        var local = Vector3.Transform(offset.Position, parent.Rotation);
        var dx = child.Position.X - parent.Position.X - local.X;
        var dy = child.Position.Y - parent.Position.Y - local.Y;
        var dz = child.Position.Z - parent.Position.Z - local.Z;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    private static void Require(bool result, string reason)
    {
        if (!result) throw new InvalidOperationException(reason);
    }
}
