// SPDX-License-Identifier: MIT
using System.Numerics;
using Kiln;

namespace CreatureControlSample;

public sealed partial class CreatureControlSampleMod
{
    private const string StrollBody = "Enemy_Scavenger_ColdHeights_SnowSabertooth_Tamed";

    private sealed class StrollRun
    {
        internal EntityRef Caller, Body;
        internal ControlLeaseId Lease;

        internal ControlLeaseId TakeLease()
        {
            var lease = Lease;
            Lease = default;
            return lease;
        }
    }

    private StrollRun? _stroll;

    [Command("stroll", Description = "drives an unseated sabertooth east across a clear patch of ground", Permission = CommandPermission.Admin)]
    private async Task Stroll(CommandContext c)
    {
        if (_stroll != null) throw new CommandException("a stroll is already in progress");
        if (!Lifecycle.IsServerRunning || !World.Available || c.Source.Player.IsNone || World.Position(c.Source.Player) is not { } position)
            throw new CommandException("stand near a clear patch of ground in the world");
        if (!Capabilities.Is("kiln.creature_control") || !Capabilities.Is("creature_control") ||
            !Capabilities.Is("creature_control.ground"))
            throw new CommandException(Capabilities.Why("creature_control.ground") ?? "ground drive is unavailable");
        if (!Capabilities.Is("spawn.world") || !Capabilities.Is("spawn.destroy") || !Capabilities.Is("identity.entities"))
            throw new CommandException("the sample needs spawning, destruction and entity identity");
        var caller = EntityRef.Of(c.Source.Player);
        if (!caller.HasSerial) throw new CommandException("your player identity is unavailable");

        var run = new StrollRun { Caller = caller };
        _stroll = run;
        try
        {
            var creature = await Spawn.Entity(StrollBody, position with { X = position.X + 4 }, 0,
                new SpawnOptions { Flags = SpawnFlags.Transient, Tag = "scripted-stroll" });
            var body = EntityRef.Of(creature);
            if (_stroll != run)
            {
                DestroyStrollBody(body);
                throw new CommandException("the stroll was stopped during spawn");
            }
            run.Body = body;
            if (!run.Body.HasSerial) throw new CommandException("the spawned body has no live identity");

            var request = CreatureControl.Acquire(run.Body, ControlRole.PetFollow, CreatureControl.NewRequestId());
            if (!request.Ok) throw new CommandException(request.Reason ?? "the lease was refused");
            run.Lease = request.Lease;
            var active = await CreatureControl.WaitActive(run.Lease, 5);
            if (_stroll != run || !run.Body.IsAlive) throw new CommandException("the stroll stopped before control activated");
            if (!active.Ok) throw new CommandException(active.Reason ?? "the lease did not become active");
            if (World.Position(creature) is not { } start) throw new CommandException("the body has no position");

            var walkEast = new GroundDriveCommand(Vector2.UnitX, Vector2.UnitX, GroundGait.Walk);
            for (var step = 0; step < 45; step++)
            {
                if (_stroll != run || !run.Body.IsAlive) throw new CommandException("the stroll was interrupted");
                if (CreatureControl.Inspect(run.Lease) is not { CanDrive: true } authority)
                    throw new CommandException("the lease lost authority");
                var result = CreatureControl.DriveGround(authority, walkEast);
                if (result != GroundDriveResult.Queued) throw new CommandException($"ground input was refused ({result})");
                await Context.Scheduler.NextTick();
            }

            // Skip refresh while the lease still owns input. The ground service supplies a neutral update.
            for (var step = 0; step < 8 && _stroll == run; step++) await Context.Scheduler.NextTick();
            if (_stroll != run || !run.Body.IsAlive) throw new CommandException("the stroll was interrupted");
            if (World.Position(creature) is not { } finish) throw new CommandException("the body left the world");
            var distance = double.Hypot(finish.X - start.X, finish.Z - start.Z);
            var released = await CreatureControl.Release(run.TakeLease());
            if (!released.Ok) throw new CommandException(released.Reason ?? "the body could not be restored");
            if (CallerPresent(run)) c.Reply($"stroll moved {distance:F2} m and released the ground lease");
        }
        catch (CommandException) when (_stroll != run || !CallerPresent(run))
        {
            // Avoid sending a delayed error reply after stop/unload or caller disconnect.
        }
        finally
        {
            try
            {
                if (_stroll == run && run.Lease != default && CreatureControl.Available)
                {
                    var released = await CreatureControl.Release(run.TakeLease());
                    if (!released.Ok) Log.Warn(released.Reason ?? "stroll lease cleanup was refused");
                }
            }
            finally { RemoveStrollBody(run); }
        }
    }

    public override void OnUnload() => StopStroll();

    private void StopStroll()
    {
        if (_stroll is not { } run) return;
        try
        {
            if (Game.IsTickThread && run.Lease != default && CreatureControl.Available)
                _ = CreatureControl.Release(run.TakeLease());
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            Log.Warn($"stroll shutdown lease release failed: {e.Message}");
        }
        finally { RemoveStrollBody(run); }
    }

    private static bool CallerPresent(StrollRun run) =>
        Lifecycle.IsServerRunning && Capabilities.Is("identity.entities") && run.Caller.IsAlive;

    private void RemoveStrollBody(StrollRun run)
    {
        if (_stroll != run) return;
        _stroll = null;
        DestroyStrollBody(run.Body);
        run.Body = default;
    }

    private void DestroyStrollBody(EntityRef body)
    {
        if (!body.HasSerial) return;
        try
        {
            if (Game.IsTickThread && Capabilities.Is("spawn.destroy") && Capabilities.Is("identity.entities"))
                _ = Spawn.DestroyIfAlive(body);
        }
        catch (Exception e) when (e is KilnUnavailableException or SpawnException or InvalidOperationException)
        {
            Log.Warn($"stroll body cleanup failed: {e.Message}");
        }
    }
}
