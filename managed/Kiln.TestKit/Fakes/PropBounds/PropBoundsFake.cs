// SPDX-License-Identifier: MIT
namespace Kiln.TestKit;

public sealed partial class KilnHarness
{
    /// <summary>Replaces the loaded top-level prop snapshots for this harness. An empty list scripts a known empty region.
    /// Set <paramref name="resident"/> to false to keep known matches but withhold completeness. Since 0.2.0-dev.33.3.</summary>
    public void SetPropBounds(IReadOnlyList<PropGeometry> props, bool resident = true)
    {
        ArgumentNullException.ThrowIfNull(props);
        Run(() =>
        {
            var state = KitFakes.State<PropBoundsFake.Snapshot>(this);
            state.Rows = props.ToDictionary(r => r.Prop.Entity, PropBoundsFake.Snapshot.Qualify);
            state.Resident = resident;
            Build.OfflineBounds = state.Bounds;
            Build.OfflineOverlap = state.Overlap;
        });
    }
}

internal sealed class PropBoundsFake : IKitFake
{
    public string Service => Build.GeometryCaps.ModelBounds;
    public void Register() => FakeTables.Features(Build.GeometryCaps.All);
    public void Start(KilnHarness harness) { }
    public void BeforeStep(KilnHarness harness, ulong step) { }
    public void End(KilnHarness harness)
    {
        Build.OfflineBounds = null;
        Build.OfflineOverlap = null;
    }

    public void AddCoverage(List<CoverageRow> rows) =>
        rows.Add(new("Prop bounds", CoverageKind.RecordingFake, Build.GeometryCaps.All,
            "SetPropBounds supplies world boxes, visibility and residency. The harness filters, sorts and intersects them. It does not load assets."));

    internal sealed class Snapshot
    {
        internal Dictionary<EntityId, PropGeometry> Rows = [];
        internal bool Resident;
        private static bool Disabled => FakeTables.Off(Build.Caps.Service) || FakeTables.Off(Build.GeometryCaps.ModelBounds);

        internal static PropGeometry Qualify(PropGeometry row)
        {
            if (row.ModelKnown && (row.Model?.Valid ?? row.HasVisibleModel != true)) return row;
            return row with
            {
                ModelKnown = false, Model = null, HasVisibleModel = null, MatchedBy = null,
                Reason = string.IsNullOrWhiteSpace(row.Reason) ? "model bounds are unavailable" : row.Reason,
            };
        }

        internal PropGeometry? Bounds(EntityId entity)
        {
            if (entity.IsNone || entity.IsPlayer || !Rows.TryGetValue(entity, out var row) ||
                row.Prop.Kind is TemplateKind.Creature or TemplateKind.Npc) return null;
            return Disabled ? new(row.Prop, null, null, "model data is unavailable") : row with { MatchedBy = null };
        }

        internal PropOverlap Overlap(WorldAabb box, PropFilter filter)
        {
            var matches = new List<PropGeometry>();
            var scanned = 0;
            var unknown = 0;
            foreach (var row in Rows.Values.OrderBy(r => r.Prop.Entity.Value))
            {
                var p = row.Prop;
                if (p.Entity.IsNone || p.Entity.IsPlayer || p.Kind is TemplateKind.Creature or TemplateKind.Npc ||
                    (p.Kind == TemplateKind.Pickup && !filter.HasFlag(PropFilter.All)) ||
                    (filter.HasFlag(PropFilter.Placed) && !p.Flags.HasFlag(PropFlags.Placed)) ||
                    (filter.HasFlag(PropFilter.Saved) && !p.Flags.HasFlag(PropFlags.Saved))) continue;
                scanned++;
                if (!row.ModelKnown || Disabled) unknown++;
                else if (row.Model?.Intersects(box) == true) matches.Add(row with { MatchedBy = PropExtent.Model });
            }
            var complete = !Disabled && !FakeTables.Off(Build.GeometryCaps.Overlap) && Resident && unknown == 0;
            return new(matches, complete, complete ? "" : "model data or cell coverage is unavailable")
            {
                Scanned = scanned, Undecided = unknown,
            };
        }
    }
}
