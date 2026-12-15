// SPDX-License-Identifier: MIT
namespace Kiln.TestKit;

public sealed partial class KilnHarness
{
    /// <summary>Replaces one creature's independent, hideable rigid attachments. Pass no children to script a verified empty list.
    /// Children need nonzero incarnation stamps. A changed session discards all earlier lists. Since 0.2.0-dev.33.3.</summary>
    public void SetCreatureAttachments(EntityRef creature, ulong session,
        params (EntityRef Child, string Point, string TemplateName)[] attachments)
    {
        ArgumentNullException.ThrowIfNull(attachments);
        if (creature.IsNone || creature.Id.IsPlayer) throw new ArgumentException("expected a nonplayer creature", nameof(creature));
        if (session == 0) throw new ArgumentOutOfRangeException(nameof(session));
        Run(() =>
        {
            var state = KitFakes.State<VisualAttachmentFake.Snapshot>(this);
            var rows = new SortedDictionary<uint, CreatureAttachment>();
            foreach (var (child, point, name) in attachments)
            {
                if (child.IsNone || child.Id.IsPlayer || child.Id == creature.Id || child.Serial is 0 or > uint.MaxValue || string.IsNullOrWhiteSpace(point))
                    throw new ArgumentException("expected a different child with a stamped id and slot", nameof(attachments));
                var row = new VisualsNative.AttachmentData
                {
                    Size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<VisualsNative.AttachmentData>(),
                    Child = child.Id.Value, Incarnation = (uint)child.Serial, Session = session,
                    Parent = creature.Id.Value, ParentIncarnation = creature.HasSerial ? (uint)creature.Serial : 1u,
                    Flags = VisualsNative.AttachRigid,
                };
                rows.Add(row.Child, new CreatureAttachment(creature, row, point, name ?? ""));
            }
            if (state.Session != session) state.Rows.Clear();
            state.Session = session;
            state.Rows[creature.Id] = (creature, rows.Values.ToArray());
            CreatureAttachments.OfflineList = state.List;
            VisualsRuntime.OfflineAttachmentCurrent = state.Current;
            VisualsRuntime.AttachmentClock = () => Volatile.Read(ref _virtualMs);
        });
    }

    /// <summary>Whether any mod still requests this scripted attachment hidden at the harness's virtual time.
    /// The harness does not render meshes or emulate a network peer.</summary>
    public bool IsAttachmentHidden(CreatureAttachment attachment)
    {
        ArgumentNullException.ThrowIfNull(attachment);
        return Run(() => VisualsRuntime.IsAttachmentHiddenOffline(attachment));
    }
}

internal sealed class VisualAttachmentFake : IKitFake
{
    public string Service => CreatureAttachments.ListCapability;
    public void Register() => FakeTables.Features([Service, CreatureAttachments.VisibilityCapability]);
    public void Start(KilnHarness harness) { }
    public void BeforeStep(KilnHarness harness, ulong step) { }
    public void End(KilnHarness harness)
    {
        CreatureAttachments.OfflineList = null;
        VisualsRuntime.OfflineAttachmentCurrent = null;
        VisualsRuntime.AttachmentClock = null;
    }
    public void AddCoverage(List<CoverageRow> rows) =>
        rows.Add(new("Creature attachments", CoverageKind.RecordingFake, [Service, CreatureAttachments.VisibilityCapability],
            "SetCreatureAttachments supplies independent children. IsAttachmentHidden follows owners, disposal and virtual time. No rendering or network."));

    internal sealed class Snapshot
    {
        internal ulong Session;
        internal readonly Dictionary<EntityId, (EntityRef Parent, CreatureAttachment[] Children)> Rows = [];
        internal int Current(CreatureAttachment attachment)
        {
            if (FakeTables.Off(VisualsNative.Service) || FakeTables.Off(CreatureAttachments.VisibilityCapability))
                return VisualsNative.ErrUnavailable;
            if (!Rows.TryGetValue(attachment.Parent.Id, out var item) || item.Parent != attachment.Parent)
                return VisualsNative.ErrNotFound;
            return item.Children.Any(c => VisualsRuntime.SameOfflineAttachment(c, attachment))
                ? VisualsNative.Ok : VisualsNative.ErrNotFound;
        }

        internal IReadOnlyList<CreatureAttachment> List(EntityRef creature, bool drawables)
        {
            var capability = drawables ? CreatureAttachments.VisibilityCapability : CreatureAttachments.ListCapability;
            if (FakeTables.Off(VisualsNative.Service) || FakeTables.Off(capability) ||
                !Rows.TryGetValue(creature.Id, out var item) || (creature.HasSerial && item.Parent != creature))
                throw new KilnUnavailableException(capability, "no verified list for this creature");
            return item.Children.ToArray();
        }
    }
}
