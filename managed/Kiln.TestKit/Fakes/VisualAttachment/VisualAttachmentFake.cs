// SPDX-License-Identifier: MIT
namespace Kiln.TestKit;

public sealed partial class KilnHarness
{
    /// <summary>Replaces one creature's independent rigid attachments. Pass no children to script a verified empty list.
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
                    Child = child.Id.Value, Incarnation = (uint)child.Serial, Session = session,
                    Parent = creature.Id.Value, Flags = VisualsNative.AttachRigid,
                };
                rows.Add(row.Child, new CreatureAttachment(creature, row, point, name ?? ""));
            }
            if (state.Session != session) state.Rows.Clear();
            state.Session = session;
            state.Rows[creature.Id] = (creature, rows.Values.ToArray());
            CreatureAttachments.OfflineList = state.List;
        });
    }
}

internal sealed class VisualAttachmentFake : IKitFake
{
    public string Service => CreatureAttachments.ListCapability;
    public void Register() => FakeTables.Features([Service]);
    public void Start(KilnHarness harness) { }
    public void BeforeStep(KilnHarness harness, ulong step) { }
    public void End(KilnHarness harness) => CreatureAttachments.OfflineList = null;
    public void AddCoverage(List<CoverageRow> rows) =>
        rows.Add(new("Creature attachments", CoverageKind.RecordingFake, [Service],
            "SetCreatureAttachments supplies per-session independent children with incarnation stamps. Unscripted creatures are unavailable."));

    internal sealed class Snapshot
    {
        internal ulong Session;
        internal readonly Dictionary<EntityId, (EntityRef Parent, CreatureAttachment[] Children)> Rows = [];
        internal IReadOnlyList<CreatureAttachment> List(EntityRef creature)
        {
            if (FakeTables.Off(VisualsNative.Service) || FakeTables.Off(CreatureAttachments.ListCapability) ||
                !Rows.TryGetValue(creature.Id, out var item) || (creature.HasSerial && item.Parent != creature))
                throw new KilnUnavailableException(CreatureAttachments.ListCapability, "no verified list for this creature");
            return item.Children.ToArray();
        }
    }
}
