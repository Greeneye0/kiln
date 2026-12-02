// SPDX-License-Identifier: MIT
using System.Numerics;
using Kiln;

namespace CreatureControlSample;

public sealed partial class CreatureControlSampleMod
{
    private const string StrollBody = "Enemy_Scavenger_ColdHeights_SnowSabertooth_Tamed";
    private EntityRef _strollBody;
    private bool _strolling;

    [Command("stroll", Description = "drives an unseated sabertooth east across a clear patch of ground", Permission = CommandPermission.Admin)]
    private async Task Stroll(CommandContext c)
    {
        if (_strolling) throw new CommandException("a stroll is already in progress");
        if (c.Source.Player.IsNone || World.Position(c.Source.Player) is not { } position)
            throw new CommandException("stand near a clear patch of ground in the world");
        if (!Capabilities.Is("kiln.creature_control") || !Capabilities.Is("creature_control") ||
            !Capabilities.Is("creature_control.ground"))
            throw new CommandException(Capabilities.Why("creature_control.ground") ?? "ground drive is unavailable");
        if (!Capabilities.Is("spawn.world") || !Capabilities.Is("spawn.destroy") || !Capabilities.Is("identity.entities"))
            throw new CommandException("the sample needs spawning, destruction and entity identity");

        _strolling = true;
        ControlLeaseId lease = default;
        try
        {
            var creature = await Spawn.Entity(StrollBody, position with { X = position.X + 4 }, 0,
                new SpawnOptions { Flags = SpawnFlags.Transient, Tag = "scripted-stroll" });
            _strollBody = EntityRef.Of(creature);
            if (!_strollBody.HasSerial) throw new CommandException("the spawned body has no live identity");

            var request = CreatureControl.Acquire(_strollBody, ControlRole.PetFollow, CreatureControl.NewRequestId());
            if (!request.Ok) throw new CommandException(request.Reason ?? "the lease was refused");
            lease = request.Lease;
            var active = await CreatureControl.WaitActive(lease, 5);
            if (!active.Ok) throw new CommandException(active.Reason ?? "the lease did not become active");
            if (World.Position(creature) is not { } start) throw new CommandException("the body has no position");

            var walkEast = new GroundDriveCommand(Vector2.UnitX, Vector2.UnitX, GroundGait.Walk);
            for (var step = 0; step < 45; step++)
            {
                if (CreatureControl.Inspect(lease) is not { CanDrive: true } authority)
                    throw new CommandException("the lease lost authority");
                var result = CreatureControl.DriveGround(authority, walkEast);
                if (result != GroundDriveResult.Queued) throw new CommandException($"ground input was refused ({result})");
                await Context.Scheduler.NextTick();
            }

            // Skip refresh while the lease still owns input. The ground service supplies a neutral update.
            for (var step = 0; step < 8; step++) await Context.Scheduler.NextTick();
            if (World.Position(creature) is not { } finish) throw new CommandException("the body left the world");
            var distance = double.Hypot(finish.X - start.X, finish.Z - start.Z);
            var released = await CreatureControl.Release(lease);
            lease = default;
            if (!released.Ok) throw new CommandException(released.Reason ?? "the body could not be restored");
            c.Reply($"stroll moved {distance:F2} m and released the ground lease");
        }
        finally
        {
            try
            {
                if (lease.Value != 0 && CreatureControl.Available)
                {
                    var released = await CreatureControl.Release(lease);
                    if (!released.Ok) Log.Warn(released.Reason ?? "stroll lease cleanup was refused");
                }
            }
            finally { RemoveStrollBody(); }
        }
    }

    public override void OnUnload() => RemoveStrollBody();

    private void RemoveStrollBody()
    {
        if (_strollBody.HasSerial && Capabilities.Is("spawn.destroy") && Capabilities.Is("identity.entities"))
            Spawn.DestroyIfAlive(_strollBody);
        _strollBody = default;
        _strolling = false;
    }
}
