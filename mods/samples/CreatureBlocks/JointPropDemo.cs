// SPDX-License-Identifier: MIT
using System.Numerics;
using Kiln;

namespace CreatureBlocks;

public sealed partial class CreatureBlocksMod
{
    private sealed class BadgeRun
    {
        internal EntityRef Caller, Bearer, Prop;
        internal AttachmentHandle? Attachment;
    }

    private CreatureHandle? _stoneling;
    private BadgeRun? _badgeRun;

    [Command("jointprop", Description = "attaches a temporary prop to a stoneling's animated chest", Permission = CommandPermission.Admin)]
    private async Task JointProp(CommandContext c)
    {
        if (_badgeRun != null) throw new CommandException("the prop example is already running");
        if (!Capabilities.Is("attachments.slot"))
            throw new CommandException(Capabilities.Why("attachments.slot") ?? "animated attachment points are unavailable");
        if (!Capabilities.Is("spawn.world") || !Capabilities.Is("spawn.destroy") || !Capabilities.Is("identity.entities") ||
            !Items.Available)
            throw new CommandException("the fixture needs item lookup, spawning, destruction and entity identity");
        if (!Lifecycle.IsServerRunning || !World.Available || c.Source.Player.IsNone || World.Position(c.Source.Player) is not { } position)
            throw new CommandException("stand near a clear patch of ground in the world");
        if (_stoneling is not { } creature || !creature.AttachmentPoints.TryGetValue("badge", out var point))
            throw new CommandException("the cooked stoneling graph has no badge point");
        var serverSlot = ResolveServerSlot(point);
        var twig = Items.Lookup("Material_T1_Twigs") ?? throw new CommandException("the Twigs pickup is unavailable");
        var caller = EntityRef.Of(c.Source.Player);
        if (!caller.HasSerial) throw new CommandException("your player identity is unavailable");

        var run = new BadgeRun { Caller = caller };
        _badgeRun = run;
        try
        {
            // Spawning through this handle supplies the same cooked graph and skeleton that defined the point.
            // Disable raw-ID unload tracking because this sample owns serial-checked cleanup.
            var bearer = await creature.Spawn(position with { X = position.X + 8 }, 0,
                new CreatureSpawnOptions { Flags = SpawnFlags.Transient, Tag = "joint-prop-demo", DespawnOnUnload = false });
            var bearerRef = EntityRef.Of(bearer);
            if (_badgeRun != run)
            {
                DestroyTransient(bearerRef);
                throw new CommandException("the prop example was stopped during spawn");
            }
            run.Bearer = bearerRef;

            var prop = await Spawn.Item(twig.Id.Value, 1, position with { X = position.X + 8, Y = position.Y + 1 },
                options: new SpawnOptions { Flags = SpawnFlags.Transient, Tag = "joint-prop-demo" });
            var propRef = EntityRef.Of(prop);
            if (_badgeRun != run)
            {
                DestroyTransient(propRef);
                throw new CommandException("the prop example was stopped during spawn");
            }
            run.Prop = propRef;

            if (!run.Bearer.HasSerial || !run.Prop.HasSerial ||
                Attachments.Capture(run.Bearer) is not { } parent || Attachments.Capture(run.Prop) is not { } child)
                throw new CommandException("the bearer and prop need live identities in this world");

            var transform = World.Transform(bearer) ?? throw new CommandException("the bearer has no transform");
            var offset = point.OffsetMetres(transform.Scale.X); // the stoneling declares one uniform body scale
            var relation = new AttachmentRelation(parent, child, AttachmentTarget.Point(serverSlot),
                new AttachmentOffset(offset, Quaternion.Identity), InheritScale: false);

            // The slot initializes once animation starts. Try again only while the point is warming up.
            for (var step = 0; step < 60; step++)
            {
                if (_badgeRun != run || !run.Bearer.IsAlive || !run.Prop.IsAlive)
                    throw new CommandException("the prop example stopped before attaching");
                var start = Attachments.Attach(relation);
                run.Attachment = start.Handle;
                if (start.Ok) break;
                if (start.Snapshot.Reason != AttachmentReason.PointUnavailable)
                    throw new CommandException($"the prop attachment was refused ({start.Reason})");
                await Context.Scheduler.NextTick();
            }
            if (run.Attachment is not { } attachment) throw new CommandException("the badge slot did not initialize");
            for (var step = 0; step < 30 && _badgeRun == run && attachment.Current.Status == AttachmentStatus.Pending; step++)
                await Context.Scheduler.NextTick();
            if (_badgeRun != run) throw new CommandException("the prop example was stopped");
            var current = attachment.Current;
            if (current.Status != AttachmentStatus.Active)
                throw new CommandException($"the prop attachment did not become active ({current.Status}, {current.Reason})");

            if (CallerPresent(run)) c.Reply($"prop {prop} attached to {bearer}'s {point.Joint} joint");
            for (var step = 0; step < 100 && _badgeRun == run && attachment.Current.Status == AttachmentStatus.Active; step++)
                await Context.Scheduler.NextTick();
        }
        catch (CommandException) when (_badgeRun != run || !CallerPresent(run))
        {
            // Avoid sending a delayed error reply after stop/unload or caller disconnect.
        }
        finally { RemoveBadge(run); }
    }

    // Kiln keeps stable slot IDs. AttachmentTarget.Point uses the running server's numbering.
    private static byte ResolveServerSlot(BodyAttachmentPoint point)
    {
        if (GameTypes.Find("keen::AttachmentSlot") is not { Kind: GameTypeKind.Enum, Size: 1 } slots ||
            slots.EnumValues.Count != slots.FieldCount)
            throw new CommandException("the server attachment slot table is unavailable or incomplete");
        var slotName = point.Slot.ToString();
        byte? resolved = null;
        foreach (var (name, value) in slots.EnumValues)
        {
            if (name != slotName) continue;
            if (resolved.HasValue || value is < 0 or >= 36)
                throw new CommandException($"the server attachment slot {slotName} is ambiguous or out of range");
            resolved = (byte)value;
        }
        return resolved ?? throw new CommandException($"the server has no attachment slot named {slotName}");
    }

    public override void OnUnload() => StopBadge();

    private void StopBadge()
    {
        if (_badgeRun is { } run) RemoveBadge(run);
    }

    private static bool CallerPresent(BadgeRun run) =>
        Lifecycle.IsServerRunning && Capabilities.Is("identity.entities") && run.Caller.IsAlive;

    private void RemoveBadge(BadgeRun run)
    {
        if (_badgeRun != run) return;
        _badgeRun = null;
        if (run.Attachment is { } attachment)
        {
            run.Attachment = null;
            try
            {
                if (Game.IsTickThread)
                {
                    var end = attachment.End();
                    if (end.Status == AttachmentStatus.Refused) Log.Warn($"ending the prop attachment was refused ({end.Reason})");
                }
            }
            catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
            {
                Log.Warn($"ending the prop attachment failed: {e.Message}");
            }
        }
        // The sample owns both transient entities. Even a vetoed voluntary end cannot keep this prop alive.
        DestroyTransient(run.Prop);
        DestroyTransient(run.Bearer);
        run.Prop = run.Bearer = default;
    }

    private void DestroyTransient(EntityRef entity)
    {
        if (!entity.HasSerial) return;
        try
        {
            if (Game.IsTickThread && Capabilities.Is("spawn.destroy") && Capabilities.Is("identity.entities"))
                _ = Spawn.DestroyIfAlive(entity);
        }
        catch (Exception e) when (e is KilnUnavailableException or SpawnException or InvalidOperationException)
        {
            Log.Warn($"joint prop cleanup failed: {e.Message}");
        }
    }
}
