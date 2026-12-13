// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;

namespace CurrentBuildRidingTest;

public sealed partial class CurrentBuildRidingTestMod : Mod
{
    private const string Test = "current-build-riding-test";
    private const string Sabertooth = "Enemy_Scavenger_ColdHeights_SnowSabertooth_Tamed";
    private const string Root = "EntityAttachment";
    private const string Slot = "ServerSlotAttachment";
    private static readonly Vector3 Offset = new(0.75f, 1.4f, 0);
    private readonly ConcurrentQueue<Action<EcsProgramContext>> _pending = new();
    private IDisposable? _program;
    private EntityRef _mount, _child;
    private ControlLeaseId _lease;
    private int _driver, _control, _failed;

    public override void OnLoad() => _ = Run();

    public override void OnUnload() => Cleanup();

    private void Cleanup()
    {
        _pending.Clear();
        Attempt(() => { if (_lease != default) _ = CreatureControl.Release(_lease); _lease = default; });
        Attempt(() => { if (_child.HasSerial) _ = Spawn.DestroyIfAlive(_child); _child = default; });
        Attempt(() => { if (_mount.HasSerial) _ = Spawn.DestroyIfAlive(_mount); _mount = default; });
        Attempt(() => Leave(ref _driver));
        Attempt(() => Leave(ref _control));
        Attempt(() => { _program?.Dispose(); _program = null; });

        void Attempt(Action release)
        {
            try { release(); }
            catch (Exception e) { _failed++; Log.Error($"{Test}: cleanup failed: {e}"); }
        }
    }

    private static void Retire(ControlLeaseId lease, EntityRef body)
    {
        try { if (lease != default) _ = CreatureControl.Release(lease); }
        finally { _ = Spawn.DestroyIfAlive(body); }
    }

    private static void Leave(ref int bot)
    {
        var id = bot;
        if (id != 0 && LabBots.Info(id) is { Ended: false }) LabBots.Leave(id);
        bot = 0;
    }

    private async Task Run()
    {
        try
        {
            var status = LabBots.Status();
            if (!status.Available) { Log.Info($"{Test}: fixture unavailable ({status.Why})"); return; }
            _program = EcsPrograms.Bind("qual_riding_ops", ctx =>
            {
                while (_pending.TryDequeue(out var operation)) operation(ctx);
            });
            var startFile = Path.Combine(Context.DataDirectory, "run");
            await Until(() => File.Exists(startFile), 12000, "fixture was not started after the dedicated world reached Run");
            File.Delete(startFile);
            _driver = LabBots.Join("Qualification Driver", LabBotGroup.Least);
            var player = await Ready(_driver);
            if (File.Exists(Path.Combine(Context.DataDirectory, "production-flight-only")))
            {
                if (File.Exists(Path.Combine(Context.DataDirectory, "production-known-landing")))
                {
                    await Check("production hover touchdown", () => ScriptedLanding(player, false));
                    await Check("production momentum touchdown", () => ScriptedLanding(player, true));
                    return;
                }
                if (File.Exists(Path.Combine(Context.DataDirectory, "production-ridden-flight")))
                {
                    await Check("production ridden flight session", () => RiddenFlightSession(player));
                    return;
                }
                var floor = await Ground(player);
                if (File.Exists(Path.Combine(Context.DataDirectory, "production-ridden-flight-closed")))
                {
                    await Check("production ridden flight S4 closed", () => RiddenFlightClosed(floor));
                    return;
                }
                if (File.Exists(Path.Combine(Context.DataDirectory, "production-lifetime-hold")))
                {
                    await Check("production lifetime hold", () => ControlLifetimeHold(floor));
                    return;
                }
                var momentumProfile = Path.Combine(Context.DataDirectory, "production-momentum-profile");
                if (File.Exists(momentumProfile))
                {
                    var values = File.ReadAllText(momentumProfile).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                        .Select(text => float.Parse(text, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                    Require(values.Length == 3, "expected acceleration multiplier, deceleration and turn rate");
                    await Check("production momentum profile", () => ProductionProfiles(floor, values[0], new(values[1], values[2])));
                    return;
                }
                var profileFile = Path.Combine(Context.DataDirectory, "production-profile");
                if (File.Exists(profileFile))
                {
                    var expected = double.Parse(File.ReadAllText(profileFile),
                        System.Globalization.CultureInfo.InvariantCulture);
                    await Check("production movement profiles", () => ProductionProfiles(floor, expected));
                    return;
                }
                await Check("production flight", () => ProductionFlight(floor));
                if (File.Exists(Path.Combine(Context.DataDirectory, "production-momentum")))
                    await Check("production momentum", () => ProductionMomentum(floor));
                if (File.Exists(Path.Combine(Context.DataDirectory, "production-dragon")))
                    await Check("production dragon takeoff", () => ProductionDragonTakeoff(floor));
                return;
            }
            EntityRef sample = default;
            await Check("synthetic input", async () =>
            {
                _control = LabBots.Join("Qualification Control", LabBotGroup.Least);
                sample = await Ready(_control);
                return await Input(player, sample);
            });
            var start = await Ground(player);
            await Check("broker control and stock movement", () => GroundMotion(start));
            await Check("root attachment", () => Attachment(Root));
            await Check("server slot attachment", () => Attachment(Slot));
            await Check("carried mortal fall-state maintenance", () => CarriedFall(player, start));
            await Check("stock flying active and neutral stores", () => Flight(start));
            await Check("mortal fall event", async () =>
            {
                Require(sample.HasSerial && sample.IsAlive, "no independent fall sample bot");
                await Ground(sample);
                return await FallEvent(sample);
            });
        }
        catch (Exception e) { _failed++; Log.Error($"{Test}: setup failed: {e}"); }
        finally
        {
            Cleanup();
            Log.Info($"{Test} done: {_failed} FAIL");
        }
    }

    private async Task Check(string operation, Func<Task<string>> test)
    {
        try { Log.Info($"{Test}: PASS {operation}: {await test()}"); }
        catch (Exception e) { _failed++; Log.Error($"{Test}: FAIL {operation}: {e}"); }
    }

    private async Task<EntityRef> Ready(int bot)
    {
        EntityId ReadyEntity()
        {
            var info = LabBots.Info(bot);
            if (info is { Ended: true }) throw new InvalidOperationException(info.Reason);
            return info is { InGame: true } ? info.Entity : default;
        }
        await Until(() => !ReadyEntity().IsNone, 1000, "bot never joined");
        var entity = ReadyEntity();
        LabBots.SetReady(bot);
        await Until(() => Players.All.Any(p => p.Entity == entity && p.InGame) && Combat.GetHealth(entity) is { HasActor: true, Dead: false, Invulnerable: false, Current: > 0 }, 1000,
            "bot has no mortal player body");
        Require(ReadyEntity() == entity, "bot left while its body was becoming ready");
        var session = EntityRef.Of(entity);
        Require(session.HasSerial, "bot has no session stamp");
        return session;
    }

    private async Task<string> Input(EntityRef player, EntityRef control)
    {
        const string playerInput = "PlayerInput", actorInput = "ActorInput";
        var stick = Field<Vector2>(playerInput, "fromClient.movementStick");
        var held = Field<ulong>(playerInput, "fromClient.digitalInput");
        var look = Field<Quaternion>(playerInput, "fromClient.camera.orientation");
        var local = Field<Vector3>(actorInput, "desiredLocalMoveInput");
        var buttons = 1UL << Enum("PlayerInputType", "Sprint") | 1UL << Enum("PlayerInputType", "Sneak");
        var camera = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.5f);
        var active = new Vector2(0.125f, 0.25f);
        var originalCamera = Read<Quaternion>(player, playerInput, look);
        Require(Read<Vector2>(control, playerInput, stick) == Vector2.Zero, "control bot starts with non-neutral axes");
        try
        {
            Write(player, playerInput, look, camera);
            Write(player, playerInput, held, buttons);
            Write(player, playerInput, stick, active);
            await Until(() => Vector3.Distance(Read<Vector3>(player, actorInput, local), new(active.X, 0, active.Y)) < 0.01f,
                90, "native player_control did not read the synthetic stick");
            Require(Read<Quaternion>(player, playerInput, look) == camera && (Read<ulong>(player, playerInput, held) & buttons) == buttons,
                "camera or held-input sample did not survive to the consumer window");
            Require(Read<Vector2>(control, playerInput, stick) == Vector2.Zero && (Read<ulong>(control, playerInput, held) & buttons) == 0,
                "synthetic sample leaked to the control bot");
        }
        finally
        {
            Write(player, playerInput, stick, Vector2.Zero);
            Write(player, playerInput, held, 0UL);
            Write(player, playerInput, look, originalCamera);
        }
        await Until(() => Read<Vector3>(player, actorInput, local).Length() < 0.01f,
            90, "native player_control did not read released axes");
        return $"active {active} then zero in ActorInput; camera and held bits read back, bits 0x{buttons:x}; injected directly";
    }

    private async Task<WorldPosition> Ground(EntityRef bot)
    {
        var center = new WorldPosition(3845.25, 835, 1480.25);
        await Build.Load(Build.BoxAround(center, 20, 60, 20));
        var box = Build.BoxAround(center with { Y = center.Y - 28 }, 0.1, 128, 0.1);
        Require(Build.TryRead(box, out var cells) && cells is { Length: > 0 }, "terrain cells unavailable");
        var grid = Build.Grid ?? throw new InvalidOperationException("terrain grid unavailable");
        var layer = box.SizeX * box.SizeZ;
        var i = Array.FindLastIndex(cells!, c => !c.IsAir);
        Require(i >= 0, "fixture floor unavailable");
        var y = Build.CornerOf(new CellPos(box.X, box.Y + i / layer, box.Z)).Y + grid.CellSize;
        var start = center with { Y = y + 1 };
        var moved = await Teleport.To(Live(bot), start, new TeleportOptions { FindGround = true });
        Require(moved.Ok, $"cannot stage bot: {moved.Reason}");
        return moved.Position;
    }

    private async Task<string> GroundMotion(WorldPosition start)
    {
        _mount = EntityRef.Of(await Spawn.Entity(Sabertooth, start with { X = start.X + 4 }, 0,
            new SpawnOptions { Tag = Test, Flags = SpawnFlags.Transient }));
        Require(_mount.HasSerial, "stock saber did not spawn");
        await Until(() => World.Transform(Live(_mount)) is not null && World.Has(Live(_mount), "SteeringAgent"), 100, "stock saber has no movement body");
        var actorState = Field<ulong>("Actor", "currentState");
        var grounded = 1UL << Enum("keen::actor::StateFlag", "Grounded");
        await Until(() => (Read<ulong>(_mount, "Actor", actorState) & grounded) != 0, 200, "stock saber never grounded");
        var req = CreatureControl.Acquire(_mount, ControlRole.PetFollow, CreatureControl.NewRequestId());
        Require(req.Ok, $"broker refused: {req.Reason}");
        _lease = req.Lease;
        var active = await CreatureControl.WaitActive(_lease, 5);
        Require(active.Ok && CreatureControl.Inspect(_lease) is { CanDrive: true } && !World.Has(Live(_mount), "SteeringAgent"),
            $"broker never granted verified authority: {active.Reason}");
        var initial = Transform(_mount).Position;
        await Drive(Vector3.UnitX, 35);
        var moved = Flat(initial, Transform(_mount).Position);
        Require(moved > 0.5, $"ActorInput moved stock body only {moved:F4} m");
        await Drive(Vector3.Zero, 20);
        return $"{moved:F4} m under active lease in 35 steps, no teleport";
    }

    private async Task Drive(Vector3 move, int steps, Action? sample = null)
    {
        var world = Field<Vector3>("ActorInput", "desiredWorldMoveInput");
        var look = Field<Vector3>("ActorInput", "desiredWorldLookDirection");
        var gait = Field<byte>("ActorInput", "locomotionSpeed");
        var speed = (byte)Enum("LocomotionSpeedSelector", move == Vector3.Zero ? "Zero" : "Run");
        for (var i = 0; i < steps; i++)
        {
            Require(CreatureControl.CanDriveNow(_lease), "lost stock lease during drive");
            Write(_mount, "ActorInput", world, move);
            if (move != Vector3.Zero) Write(_mount, "ActorInput", look, move);
            Write(_mount, "ActorInput", gait, speed);
            await Context.Scheduler.NextTick();
            sample?.Invoke();
        }
    }

    private async Task<string> Attachment(string kind)
    {
        Require(_mount.IsAlive && _lease != default, "no stock parent with an active lease");
        var position = Transform(_mount).Position;
        _child = EntityRef.Of(await Spawn.Entity(Sabertooth, position with { X = position.X + 3, Y = position.Y + 1 }, 0,
            new SpawnOptions { Tag = Test, Flags = SpawnFlags.Transient }));
        Require(_child.HasSerial, "attachment child did not spawn");
        try
        {
            Require(!World.Has(Live(_child), kind), $"fresh child already has {kind}");
            var data = new byte[Type(kind).Size];
            Set(data, kind, "attachedToEntityId", Live(_mount).Value);
            Set(data, kind, "offset.localOffset", Offset);
            Set(data, kind, "offset.orientationOffset", Quaternion.Identity);
            if (kind == Slot)
            {
                const string slots = "ServerAnimationGraphSlotComponent";
                var chest = Enum("keen::AttachmentSlot", "Chest");
                Require(chest is >= 0 and < 64, "Chest is outside the initialized-slots bitset");
                var initialized = Field<ulong>(slots, "slotsInitialized");
                await Until(() => World.Has(Live(_mount), slots) && (Read<ulong>(_mount, slots, initialized) & (1UL << chest)) != 0,
                    90, "stock parent's Chest slot never initialized");
                Set(data, kind, "attachmentTarget", (byte)Enum("AttachmentTarget", "FirstValid"));
                Set(data, kind, "attachmentSlot", (byte)chest);
            }
            var child = _child;
            _ = Live(_mount);
            _ = Live(child);
            _pending.Enqueue(ctx => ctx.QueueAdd(child, kind, data));
            await Until(() => World.Has(Live(child), kind), 30, $"{kind} add did not materialize");
            double error = 0;
            var first = Transform(_mount);
            var firstChild = Transform(child).Position;
            await Drive(Vector3.UnitZ, 30, () =>
            {
                var parent = Transform(_mount);
                var actual = Transform(child).Position;
                var rel = Vector3.Transform(Offset, parent.Rotation);
                var expected = kind == Root ? parent.Position with
                {
                    X = parent.Position.X + rel.X, Y = parent.Position.Y + rel.Y, Z = parent.Position.Z + rel.Z
                } : ReadSlotPosition(child);
                error = Math.Max(error, Distance(actual, expected));
            });
            var travel = Flat(first.Position, Transform(_mount).Position);
            var childTravel = Flat(firstChild, Transform(child).Position);
            Require(error < 0.01 && travel > 0.25 && childTravel > 0.25,
                $"error {error:F6} m with parent travel {travel:F4} m and child travel {childTravel:F4} m");
            _ = Live(child);
            _pending.Enqueue(ctx => ctx.QueueRemove(child, kind));
            await Until(() => !World.Has(Live(child), kind), 30, $"{kind} removal did not materialize");
            await Drive(Vector3.Zero, 10);
            return $"30 sampled steps, parent moved {travel:F4} m, child moved {childTravel:F4} m, max same-step error {error:F6} m, removed";
        }
        finally
        {
            _pending.Clear();
            _ = Spawn.DestroyIfAlive(_child);
            _child = default;
        }
    }

    private static WorldPosition ReadSlotPosition(EntityRef child)
    {
        var raw = World.ReadBytes(Live(child), Slot) ?? throw new InvalidOperationException("slot component disappeared");
        var x = Field<long>(Slot, "attachmentTransform.position.x");
        var y = Field<long>(Slot, "attachmentTransform.position.y");
        var z = Field<long>(Slot, "attachmentTransform.position.z");
        return new WorldPosition(Meters(x), Meters(y), Meters(z));
        double Meters(int offset) => MemoryMarshal.Read<long>(raw.AsSpan(offset)) / 4294967296.0;
    }

    private async Task<string> FallEvent(EntityRef player)
    {
        Require(Capabilities.Is("combat.falls"), Capabilities.Why("combat.falls"));
        var initial = Combat.GetHealth(Live(player)) ?? throw new InvalidOperationException("mortal sample has no HP");
        var floor = Transform(player).Position;
        EntityFallEvent? observed = null;
        var cancel = true;
        using var sub = Events.On<EntityFallEvent>(e =>
        {
            if (e.Entity != player.Id || !player.IsAlive) return;
            observed = e;
            if (cancel) e.Cancel();
        });
        async Task Drop()
        {
            var moved = await Teleport.To(Live(player), floor with { Y = floor.Y + 25.5 }, new TeleportOptions { FindGround = false });
            Require(moved.Ok, $"25.5 m fall setup refused: {moved.Reason}");
            await Until(() => observed is not null, 240, "fall damage event did not arrive");
            await Context.Scheduler.NextTick();
        }
        await Drop();
        var guarded = observed!;
        Require(guarded.Distance > 20 && Combat.GetHealth(Live(player))?.Current == initial.Current, "guarded fall did not preserve HP");
        cancel = false;
        observed = null;
        await Drop();
        var after = Combat.GetHealth(Live(player));
        Require(after is { } hp && hp.Current < initial.Current, "ordinary fall after release did not hurt");
        return $"{guarded.Distance:F2} m canceled ({initial.Current} HP), {observed!.Distance:F2} m after release ({after?.Current} HP)";
    }

    private async Task Until(Func<bool> condition, int steps, string error)
    {
        while (!condition() && steps-- > 0) await Context.Scheduler.NextTick();
        Require(condition(), error);
    }

    private static GameType Type(string name) => GameTypes.Find(name) ?? throw new InvalidOperationException($"missing reflected type: {name}");
    private static int Enum(string type, string name) => checked((int)Type(type).EnumValues.Single(e => e.Name == name).Value);

    private static int Field<T>(string component, string path) where T : unmanaged
    {
        var type = Type(component);
        var offset = 0;
        foreach (var part in path.Split('.'))
        {
            var field = type.Field(part) ?? throw new InvalidOperationException($"missing reflected field: {component}.{path}");
            offset += field.Offset;
            type = field.Type.Resolved;
        }
        Require(type.Size == Unsafe.SizeOf<T>(), $"field size changed: {component}.{path}");
        return offset;
    }

    private static void Set<T>(byte[] b, string component, string path, T value) where T : unmanaged =>
        MemoryMarshal.Write(b.AsSpan(Field<T>(component, path)), in value);
    private static EntityId Live(EntityRef body) =>
        body.HasSerial && body.IsAlive ? body.Id : throw new InvalidOperationException($"lost fixture spawn {body}");

    private static T Read<T>(EntityRef body, string component, int offset) where T : unmanaged =>
        Read<T>(Live(body), component, offset);
    private static void Write<T>(EntityRef body, string component, int offset, T data) where T : unmanaged =>
        Write(Live(body), component, offset, data);
    private static EntityTransform Transform(EntityRef body) => Transform(Live(body));

    private static T Read<T>(EntityId e, string component, int offset) where T : unmanaged =>
        MemoryMarshal.Read<T>((World.ReadBytes(e, component) ?? throw new InvalidOperationException($"{e} has no {component}")).AsSpan(offset));
    private static void Write<T>(EntityId e, string component, int offset, T data) where T : unmanaged =>
        Require(World.WriteRaw(e, component, offset, data), $"write refused: {e} {component}+{offset}");
    private static EntityTransform Transform(EntityId e) => World.Transform(e) ?? throw new InvalidOperationException($"{e} has no transform");
    private static double Flat(WorldPosition a, WorldPosition b) => double.Hypot(a.X - b.X, a.Z - b.Z);
    private static double Distance(WorldPosition a, WorldPosition b) => double.Hypot(Flat(a, b), a.Y - b.Y);
    private static void Require(bool condition, string error)
    {
        if (!condition) throw new InvalidOperationException(error);
    }
}
