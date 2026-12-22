// SPDX-License-Identifier: MIT
// What one undo or redo may write (BuildHistoryOptions, Kiln 1.0): protection zones, player bases and its own
// cancellation. All parts are asked before the first write and each again right before its own; Build.CheckUndo asks the
// same questions through the same code, without a write. One gate per run or check, never kept with the entry:
// BasePermission is the calling mod's code, and it is dropped when that mod unloads. It carries the call's own pace too.
namespace Kiln;

internal readonly record struct HistoryRefusal(BuildRefusal Refusal, uint Zone, CellBox? At)
{
    internal static readonly HistoryRefusal Canceled = new(BuildRefusal.Canceled, 0, null);

    internal static string? Words(BuildRefusal refusal, uint zone) => refusal switch
    {
        BuildRefusal.None or BuildRefusal.DryRun => null,
        BuildRefusal.Zone when zone == uint.MaxValue => "the protection zones there could not be checked",
        BuildRefusal.Zone => $"a protection zone denies it (zone {zone})",
        BuildRefusal.Base when zone == uint.MaxValue => "the player bases could not be checked",
        BuildRefusal.Base => $"a player base refuses it (altar {zone})",
        BuildRefusal.Canceled => "it was canceled",
        _ => refusal.ToString(),
    };
}

// A box to ask about: the cells it is named by (HistoryRefusal.At) and the world box asked.
internal readonly record struct HistoryBox(CellBox At, WorldPosition Low, WorldPosition High)
{
    internal static HistoryBox Of(CellBox cells) => new(cells, Build.CornerOf(cells.Min), Build.CornerOf(cells.End));
}

// One thing a reversal writes. Cover: the cells it reaches at most, to join parts. Exact: what is asked about it, worked
// out only when a joined box is refused. Actions: what the forward edit asks for it.
internal readonly record struct HistoryPart(CellBox Cover, GameplayActions Actions, Func<IEnumerable<HistoryBox>> Exact)
{
    // Cells and water, as kiln.build's writes and Water's edits ask.
    internal const GameplayActions Ground = GameplayActions.Build | GameplayActions.Terraform;

    // A prop: half a metre round its position, as kiln.build asks when it places one (props.cpp).
    internal static HistoryPart Prop(WorldPosition p, GameplayActions actions)
    {
        WorldPosition low = new(p.X - .5, p.Y - .5, p.Z - .5), high = new(p.X + .5, p.Y + .5, p.Z + .5);
        var cell = Build.CellOf(p);
        HistoryBox[] exact = [new(new(cell.X, cell.Y, cell.Z, 1, 1, 1), low, high)];
        return new(CellBox.FromCorners(Build.CellOf(low), Build.CellOf(high)), actions, () => exact);
    }

    // Water cells and one column more on each side: the half-cell-radius write reaches it (JournalReversal.Refusal).
    internal static CellBox Footprint(CellBox cells) => cells with { X = cells.X - 1, Z = cells.Z - 1, SizeX = 3, SizeZ = 3 };

    // The box round the cells of `within` (a box inside `box`) where `changed` holds; null when none.
    internal static CellBox? Round(CellBox box, CellBox within, Func<int, bool> changed)
    {
        int x0 = int.MaxValue, y0 = int.MaxValue, z0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue, z1 = int.MinValue;
        for (var z = within.Z - box.Z; z < within.Z - box.Z + within.SizeZ; z++)
        for (var y = within.Y - box.Y; y < within.Y - box.Y + within.SizeY; y++)
        {
            var i = box.Index(within.X - box.X, y, z);
            for (var x = within.X - box.X; x < within.X - box.X + within.SizeX; x++, i++)
            {
                if (!changed(i)) continue;
                x0 = Math.Min(x0, x); x1 = Math.Max(x1, x);
                y0 = Math.Min(y0, y); y1 = Math.Max(y1, y);
                z0 = Math.Min(z0, z); z1 = Math.Max(z1, z);
            }
        }
        return x1 == int.MinValue ? null : new(box.X + x0, box.Y + y0, box.Z + z0, x1 - x0 + 1, y1 - y0 + 1, z1 - z0 + 1);
    }
}

internal sealed class HistoryGate
{
    private readonly EntityId _actor;
    private readonly bool _zones, _bases, _missing;
    private readonly int? _cells;
    private readonly double? _milliseconds;
    // The call's own pace, which replaces the entry's; null: none set.
    internal readonly EditPace? Pace;
    private Func<PlayerBase, bool>? _permission;  // null with _bases: its mod unloaded
    private CancellationToken _token;
    private bool _canceled;
    // The mod whose code BasePermission is, to run it as that mod.
    internal ModContext? Mod;
    // How often that code has run. It may edit the world: what was read before a question is read again after it.
    internal int Calls { get; private set; }

    // A copy of what the options ask: the options themselves are not kept (they hold the mod's delegate).
    internal HistoryGate(BuildHistoryOptions? options)
    {
        _missing = options is null;
        if (options is null) return;
        _actor = options.Actor;
        _zones = options.RespectZones;
        _permission = options.BasePermission;
        _bases = _permission is not null;
        _token = options.CancellationToken;
        _cells = options.CellsPerTick; _milliseconds = options.MillisecondsPerTick;
        Pace = EditPace.Of(_cells, _milliseconds);
    }

    internal void CheckArguments()
    {
        ArgumentNullException.ThrowIfNull(_missing ? null : this, "options");
        EditPace.Check(_cells, _milliseconds, "");
    }

    internal bool Canceled => _canceled || _token.IsCancellationRequested;

    // The mod that gave the options unloaded: nothing of its is kept or run again.
    internal void Unloaded()
    {
        _canceled = Canceled;
        _token = default; _permission = null; Mod = null;
    }

    // Everything the reversal has still to write, before it writes: zones on joined boxes (the parts themselves only where
    // a joined box is refused, so ground between them never refuses), bases on the parts. Null: nothing refuses.
    internal HistoryRefusal? Refuses(JournalReversal reversal)
    {
        if (!_zones && !_bases) return null;
        return Refuses(reversal.Parts());
    }

    internal HistoryRefusal? Refuses(IReadOnlyList<HistoryPart> parts)
    {
        if (parts.Count == 0) return null;
        if (_zones)
            foreach (var group in parts.GroupBy(p => p.Actions))
            {
                var joined = new BoxSet();
                foreach (var p in group) joined.Add(p.Cover);
                foreach (var box in joined.Boxes)
                {
                    if (Zone(HistoryBox.Of(box), group.Key) == 0) continue;
                    foreach (var p in group)
                        if (BoxSet.Intersects(p.Cover, box))
                            foreach (var exact in p.Exact())
                                if (Zone(exact, group.Key) is var zone and not 0) return new(BuildRefusal.Zone, zone, exact.At);
                }
            }
        if (!_bases) return null;
        var bases = BuildWaterWorld.ReadBases();
        if (bases is null) return new(BuildRefusal.Base, uint.MaxValue, null);
        foreach (var b in bases)
        {
            foreach (var p in parts)
            {
                if (!Touches(HistoryBox.Of(p.Cover), b)) continue;
                CellBox? at = null;
                foreach (var exact in p.Exact())
                    if (Touches(exact, b)) { at = exact.At; break; }
                if (at is null) continue;
                if (!Permits(b)) return new(BuildRefusal.Base, b.Altar.Value, at);
                break;  // that base is allowed
            }
        }
        return null;
    }

    // One box, right before its write: a zone or a base may have appeared since the first question.
    internal HistoryRefusal? RefusesNow(HistoryBox box, GameplayActions actions)
    {
        IReadOnlyList<PlayerBase>? bases = null;
        return Refuses(box, actions, ref bases, null);
    }

    // The props, each by itself, right before they are written (all in one step): the bases are read once, and each asked once.
    internal HistoryRefusal? RefusesNow(IReadOnlyList<HistoryPart> parts)
    {
        IReadOnlyList<PlayerBase>? bases = null;
        var allowed = new HashSet<EntityId>();
        foreach (var p in parts)
            foreach (var exact in p.Exact())
                if (Refuses(exact, p.Actions, ref bases, allowed) is { } no) return no;
        return null;
    }

    private HistoryRefusal? Refuses(HistoryBox box, GameplayActions actions, ref IReadOnlyList<PlayerBase>? bases, HashSet<EntityId>? allowed)
    {
        if (_zones && Zone(box, actions) is var zone and not 0) return new(BuildRefusal.Zone, zone, box.At);
        if (!_bases) return null;
        bases ??= BuildWaterWorld.ReadBases();
        if (bases is null) return new(BuildRefusal.Base, uint.MaxValue, box.At);
        foreach (var b in bases)
        {
            if (!Touches(box, b) || allowed?.Contains(b.Altar) == true) continue;
            if (!Permits(b)) return new(BuildRefusal.Base, b.Altar.Value, box.At);
            allowed?.Add(b.Altar);
        }
        return null;
    }

    private uint Zone(HistoryBox box, GameplayActions actions) => Build.ZoneRefusing(_actor, box.Low, box.High, actions);

    // Touching counts, as for kiln.build's and Water's own base checks.
    private static bool Touches(HistoryBox box, PlayerBase b) =>
        box.High.X >= b.Center.X - b.Half.X && box.Low.X <= b.Center.X + b.Half.X
        && box.High.Y >= b.Center.Y - b.Half.Y && box.Low.Y <= b.Center.Y + b.Half.Y
        && box.High.Z >= b.Center.Z - b.Half.Z && box.Low.Z <= b.Center.Z + b.Half.Z;

    private bool Permits(PlayerBase b)
    {
        if (_permission is not { } mayEdit) return false;
        Calls++;
        if (Mod is null) return mayEdit(b);
        var previous = ModAttribution.Capture();
        previous.SwitchTo(Mod);
        // (a permission that ended its own mod: its answer no longer counts)
        try { return mayEdit(b) && _permission is not null; }
        finally { previous.Restore(); }
    }
}

internal sealed partial class JournalReversal
{
    // What is still to be written, as the gate asks about it: cells by patch, water by column, the props. Read only.
    internal List<HistoryPart> Parts()
    {
        var parts = new List<HistoryPart>();
        for (var i = _patch; i >= 0; i--)
        {
            var (box, before, after) = entry.Cells[i];
            foreach (var rest in i == _patch && _cells is { } slabs ? slabs.Remaining() : [box])
                parts.Add(new(rest, HistoryPart.Ground,
                    () => HistoryPart.Round(box, rest, k => before[k] != after[k]) is { } changed ? [HistoryBox.Of(changed)] : []));
        }
        if (!_drawDone)
        {
            if (_waterPatch >= 0)
            {
                for (var i = _waterPatch; i >= 0; i--) WaterParts(i, pour: false, parts);
                SweepParts(DrawPlan, parts);
            }
            else if (_sweep is { Left.Units: > 0 } s) SweepParts(s.Columns.Take(s.Count), parts);
        }
        if (!_pourDone)
        {
            if (!_drawDone)
            {
                for (var i = entry.Water.Count - 1; i >= 0; i--) WaterParts(i, pour: true, parts);
                SweepParts(PourPlan, parts);
            }
            else if (_waterPatch >= 0)
            {
                for (var i = _waterPatch; i >= 0; i--) WaterParts(i, pour: true, parts);
                SweepParts(PourPlan, parts);
            }
            else if (_sweep is { Left.Units: > 0 } s) SweepParts(s.Columns.Take(s.Count), parts);
        }
        if (_props) return parts;
        foreach (var p in Removals(null)) parts.Add(HistoryPart.Prop(p.Position, GameplayActions.Break));
        foreach (var p in PutBacks(null)) parts.Add(HistoryPart.Prop(p.Position, GameplayActions.Build));
        return parts;
    }

    // One part per run of cells with water still to reverse in this direction.
    private void WaterParts(int index, bool pour, List<HistoryPart> parts)
    {
        var patch = entry.Water[index];
        var len = patch.Credits.Length;
        var current = index == _waterPatch && pour == Pouring;
        var start = -1;
        for (var y = 0; y <= len; y++)
        {
            var wet = y < len && Matches(patch.Credits[y], pour)
                && !(current && (pour ? y < _waterStep : len - 1 - y < _waterStep));
            if (wet) { if (start < 0) start = y; continue; }
            if (start < 0) continue;
            var asked = HistoryPart.Footprint(patch.Box with { Y = patch.Box.Y + start, SizeY = y - start });
            parts.Add(new(asked, HistoryPart.Ground, () => [HistoryBox.Of(asked)]));
            start = -1;
        }
    }
}
