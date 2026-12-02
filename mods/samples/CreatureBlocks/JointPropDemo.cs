// SPDX-License-Identifier: MIT
using System.Numerics;
using Kiln;

namespace CreatureBlocks;

public sealed partial class CreatureBlocksMod
{
    private CreatureHandle? _stoneling;
    private EntityRef _badge, _badgeBearer;
    private AttachmentHandle? _badgeAttachment;
    private bool _showingBadge;

    [Command("jointprop", Description = "attaches a temporary prop to a stoneling's animated chest", Permission = CommandPermission.Admin)]
    private async Task JointProp(CommandContext c)
    {
        if (_showingBadge) throw new CommandException("the prop example is already running");
        if (!Capabilities.Is("attachments.slot"))
            throw new CommandException(Capabilities.Why("attachments.slot") ?? "animated attachment points are unavailable");
        if (!Capabilities.Is("spawn.world") || !Capabilities.Is("spawn.destroy") || !Capabilities.Is("identity.entities") ||
            !Items.Available)
            throw new CommandException("the fixture needs item lookup, spawning, destruction and entity identity");
        if (c.Source.Player.IsNone || World.Position(c.Source.Player) is not { } position)
            throw new CommandException("stand near a clear patch of ground in the world");
        if (_stoneling is not { } creature || !creature.AttachmentPoints.TryGetValue("badge", out var point))
            throw new CommandException("the cooked stoneling graph has no badge point");
        var twig = Items.Lookup("Material_T1_Twigs") ?? throw new CommandException("the Twigs pickup is unavailable");

        _showingBadge = true;
        try
        {
            // Spawning through this handle supplies the same cooked graph and skeleton that defined the point.
            var bearer = await creature.Spawn(position with { X = position.X + 8 }, 0,
                new CreatureSpawnOptions { Flags = SpawnFlags.Transient, Tag = "joint-prop-demo" });
            _badgeBearer = EntityRef.Of(bearer);
            var prop = await Spawn.Item(twig.Id.Value, 1, position with { X = position.X + 8, Y = position.Y + 1 },
                options: new SpawnOptions { Flags = SpawnFlags.Transient, Tag = "joint-prop-demo" });
            _badge = EntityRef.Of(prop);
            if (!_badgeBearer.HasSerial || !_badge.HasSerial ||
                Attachments.Capture(_badgeBearer) is not { } parent || Attachments.Capture(_badge) is not { } child)
                throw new CommandException("the bearer and prop need live identities in this world");

            var transform = World.Transform(bearer) ?? throw new CommandException("the bearer has no transform");
            var offset = point.OffsetMetres(transform.Scale.X); // the stoneling declares one uniform body scale
            var relation = new AttachmentRelation(parent, child, AttachmentTarget.Point((byte)point.Slot),
                new AttachmentOffset(offset, Quaternion.Identity), InheritScale: false);

            // The slot initializes once animation starts. Try again only while the point is warming up.
            for (var step = 0; step < 60; step++)
            {
                var start = Attachments.Attach(relation);
                _badgeAttachment = start.Handle;
                if (start.Ok) break;
                if (start.Snapshot.Reason != AttachmentReason.PointUnavailable)
                    throw new CommandException($"the prop attachment was refused ({start.Reason})");
                await Context.Scheduler.NextTick();
            }
            if (_badgeAttachment is not { } attachment) throw new CommandException("the badge slot did not initialize");
            for (var step = 0; step < 30 && attachment.Current.Status == AttachmentStatus.Pending; step++)
                await Context.Scheduler.NextTick();
            var current = attachment.Current;
            if (current.Status != AttachmentStatus.Active)
                throw new CommandException($"the prop attachment did not become active ({current.Status}, {current.Reason})");

            c.Reply($"prop {prop} attached to {bearer}'s {point.Joint} joint");
            for (var step = 0; step < 100 && attachment.Current.Status == AttachmentStatus.Active; step++)
                await Context.Scheduler.NextTick();
        }
        finally { RemoveBadge(); }
    }

    public override void OnUnload() => RemoveBadge();

    private void RemoveBadge()
    {
        if (_badgeAttachment is { } attachment)
        {
            var end = attachment.End();
            if (end.Status == AttachmentStatus.Refused) Log.Warn($"ending the prop attachment was refused ({end.Reason})");
            _badgeAttachment = null;
        }
        // The sample owns both transient entities. Even a vetoed voluntary end cannot keep this prop alive.
        if (Capabilities.Is("spawn.destroy") && Capabilities.Is("identity.entities"))
        {
            if (_badge.HasSerial) Spawn.DestroyIfAlive(_badge);
            if (_badgeBearer.HasSerial) Spawn.DestroyIfAlive(_badgeBearer);
        }
        _badge = _badgeBearer = default;
        _showingBadge = false;
    }
}
