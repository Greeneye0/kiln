// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>Simulated water, not voxel materials. Water flows after every edit. Server tick only, between updates.
/// Since 0.2.0-dev.32.17.</summary>
[ServerOnly]
public static partial class Water
{
    /// <summary>Internal water units in one full voxel cell. API amounts use full cells.</summary>
    public const int UnitsPerCell = 256;
    internal static IWaterWrites Writes = new NativeWaterWrites();
    internal static IWaterWorld World = new BuildWaterWorld();
    internal static bool RawAvailable => Build.Available && Capabilities.Is("build.read") && Queries.WaterAvailable && Writes.Available;

    /// <summary>Whether the Build water API and its voxel/water readers and native writes are present.</summary>
    [AnyThread, CapabilityGuard("build.water")]
    public static bool Available { get { Build.Rows.Ensure(); return RawAvailable; } }

    private static void Ensure()
    {
        Services.RequireTickThread("Water");
        // A replaced seam is only used by host tests; production always checks every dependency.
        if (Writes is NativeWaterWrites && !Available)
            throw ServiceCaps.Unavailable("build.water", "water is off on this server");
    }
    internal static WorldPosition Corner(CellPos cell)
    {
        var g = World.Grid;
        return new(g.Origin.X + cell.X * g.CellSize, g.Origin.Y + cell.Y * g.CellSize, g.Origin.Z + cell.Z * g.CellSize);
    }
    internal static WorldPosition Center(CellPos cell)
    {
        var p = Corner(cell); var h = World.Grid.CellSize / 2;
        return new(p.X + h, p.Y + h, p.Z + h);
    }
    private static CellPos Cell(WorldPosition p)
    {
        var g = World.Grid;
        return new(checked((int)Math.Floor((p.X - g.Origin.X) / g.CellSize)),
            checked((int)Math.Floor((p.Y - g.Origin.Y) / g.CellSize)), checked((int)Math.Floor((p.Z - g.Origin.Z) / g.CellSize)));
    }
    // No water cap on the box (the old 128-cell column height is gone): Kiln.Build's own box rule, and cell coordinates
    // that must not overflow an int (CellBox's own fields).
    internal static void CheckBox(CellBox box)
    {
        Build.CheckBox(box);
        if ((long)box.X + box.SizeX > int.MaxValue || (long)box.Y + box.SizeY > int.MaxValue || (long)box.Z + box.SizeZ > int.MaxValue)
            throw new ArgumentException("water box coordinates overflow", nameof(box));
    }
    private static WaterOptions Options(WaterOptions? options)
    {
        var o = options ?? new();
        const BuildFlags allowed = BuildFlags.InBases | BuildFlags.RespectZones | BuildFlags.Transient | BuildFlags.GameSave | BuildFlags.DryRun;
        if ((o.Flags & ~allowed) != 0 || (o.Flags & (BuildFlags.Transient | BuildFlags.GameSave)) == (BuildFlags.Transient | BuildFlags.GameSave)
            || o.LoadTimeout < TimeSpan.Zero || o.ColumnsPerStep < 1)
            throw new ArgumentException("invalid water flags, timeout or columns per step (1 or more)", nameof(options));
        o.Transaction?.Validate(o.BuildOptions);
        return o;
    }

    /// <summary>Calls the game's Add with a full-cell volume and radius in metres. Water can leave the affected box.
    /// Radius is above 0, with no cap (a large one is the game's work); one under half a cell acts as half a cell (the
    /// target column), the smallest the game reaches. Amounts are rounded to 1/256 cell.
    /// Since 0.2.0-dev.32.17.</summary>
    [TickThreadOnly, RequiresCapability("build.water")]
    public static Task<WaterResult> Pour(WorldPosition at, double cells, double radius = .5, WaterOptions? options = null) => Point(at, cells, radius, options, false);
    /// <summary>Calls the game's Remove with a full-cell volume and radius in metres. Same rules as Pour.
    /// Since 0.2.0-dev.32.17.</summary>
    [TickThreadOnly, RequiresCapability("build.water")]
    public static Task<WaterResult> Draw(WorldPosition at, double cells, double radius = .5, WaterOptions? options = null) => Point(at, cells, radius, options, true);
    private static async Task<WaterResult> Point(WorldPosition at, double cells, double radius, WaterOptions? options, bool draw)
    {
        // Safety only, no caps: NaN and infinity are refused; the amount in units must fit the int the game's call takes
        // (and the i32 its Add reports); the radius must have a float value (the game takes an f32).
        if (!double.IsFinite(at.X) || !double.IsFinite(at.Y) || !double.IsFinite(at.Z)
            || !double.IsFinite(cells) || cells < 0 || cells * UnitsPerCell > int.MaxValue
            || !double.IsFinite(radius) || radius <= 0 || radius > float.MaxValue)
            throw new ArgumentException("water position, amount or radius is invalid");
        Ensure(); var o = Options(options);
        // The game's Add and Remove reach no column with a radius under half a cell: they change nothing and answer OK
        // (kw-lab, server 27054986: 0.249 m did nothing, 0.25 m reached the target column). Act as half a cell does.
        radius = Math.Max(radius, World.Grid.CellSize / 2);
        // Include the possible vertical volume and the native disk's extra half-cell fringe.
        var margin = radius + World.Grid.CellSize;
        var height = Math.Max(margin, cells * World.Grid.CellSize);
        CellPos lo, hi;
        try { lo = Cell(new(at.X - margin, at.Y - height, at.Z - margin)); hi = Cell(new(at.X + margin, at.Y + height, at.Z + margin)); }
        catch (OverflowException) { throw new ArgumentException("water position or volume is outside the grid"); }
        var box = CellBox.FromCorners(lo, hi); CheckBox(box);
        return await Run(box, o, draw ? Mode.Draw : Mode.Pour, at, (int)Math.Round(cells * UnitsPerCell), radius);
    }

    /// <summary>Pours the box's empty-cell volume minus existing sampled water, column by column at the lowest empty cell.
    /// Water then settles; this is not a fixed water shape. Since 0.2.0-dev.32.17.</summary>
    [TickThreadOnly, RequiresCapability("build.water")]
    public static async Task<WaterResult> Fill(CellBox box, WaterOptions? options = null)
    {
        Ensure(); CheckBox(box); return await Run(box, Options(options), Mode.Fill, default, 0, 0);
    }
    /// <summary>Clears water inside the box with the game's altar operation, sliced by column. Since 0.2.0-dev.32.17.</summary>
    /// <remarks>Water flows while a multi-tick clear sweeps across a large pool, so one pass can leave water that flowed
    /// into already-cleared columns (repeat until dry) and the game's simulation loses volume while water moves and
    /// spreads. Because the game's clear returns no removed volume, Kiln records each column from its pre-clear sample
    /// (quantized downward in ~1.6 cm / 8-of-256-cell steps); across a large multi-pass drain, simulation loss and
    /// sampling precision together can leave an undo restoring noticeably less water than the pool started with (up to
    /// about 11% on a 30 m pool drained over several passes).</remarks>
    [TickThreadOnly, RequiresCapability("build.water")]
    public static async Task<WaterResult> Clear(CellBox box, WaterOptions? options = null)
    {
        Ensure(); CheckBox(box); return await Run(box, Options(options), Mode.Clear, default, 0, 0);
    }
    /// <summary>Samples one XZ column over [yMin, yMax). No writes or waits.
    /// Since 0.2.0-dev.32.17.</summary>
    [TickThreadOnly, RequiresCapability("build.water")]
    public static WaterColumn Column(int x, int z, int yMin, int yMax)
    {
        Ensure();
        var size = (long)yMax - yMin;
        if (size <= 0 || size > int.MaxValue) throw new ArgumentException("invalid water column height");  // CellBox's int size
        var box = new CellBox(x, yMin, z, 1, (int)size, 1); CheckBox(box);
        var (units, why) = World.Sample(box);
        if (Retry(why)) why = why == "WorldNotReady" ? "the server's water is not ready yet" : "this mod's frame-read budget for the step is spent; ask next step";
        return new(units is not null, why, box, units is null ? Array.Empty<ushort>() : Array.AsReadOnly(units));
    }
    /// <summary>Reads the current WaterWorldResource and its reflected enum by name; Unknown if unavailable or unfamiliar.
    /// No material ids or game enum numbers are compiled in. Since 0.2.0-dev.32.17.</summary>
    [TickThreadOnly]
    public static WaterBehaviour BehaviourOf(byte material)
    {
        Services.RequireTickThread("Water.BehaviourOf");
        if (!ReflectedResources.Available) return WaterBehaviour.Unknown;
        try
        {
            var resources = ReflectedResources.All("WaterWorldResource").Take(2).ToArray();
            if (resources.Length != 1) return WaterBehaviour.Unknown;
            var resource = resources[0];
            var field = resource.Type.Fields.FirstOrDefault(x => x.Name == "waterBehaviourTypes");
            var type = field.Type?.Resolved.Inner?.Resolved;
            if (type is null || resource.Count("waterBehaviourTypes") <= material) return WaterBehaviour.Unknown;
            var value = resource.Get<long>($"waterBehaviourTypes[{material}]");
            var name = type.EnumValues.FirstOrDefault(x => x.Value == value).Name;
            return Enum.TryParse<WaterBehaviour>(name, out var result) ? result : WaterBehaviour.Unknown;
        }
        catch (Exception e) when (e is ArgumentException or InvalidDataException or KeyNotFoundException or InvalidOperationException or NotSupportedException)
        { return WaterBehaviour.Unknown; }
    }

    private enum Mode { Fill, Clear, Pour, Draw }
    private static IEnumerable<CellBox> Columns(CellBox box)
    {
        for (var z = 0; z < box.SizeZ; z++)
        for (var x = 0; x < box.SizeX; x++) yield return new(box.X + x, box.Y, box.Z + z, 1, box.SizeY, 1);
    }
    private static async Task<WaterResult> Run(CellBox box, WaterOptions o, Mode mode, WorldPosition at, int units, double radius)
    {
        var generation = Lifecycle.ServerSession;
        // History keeps the edit's rules for undo and redo, but never the mod's own predicate (it would pin the mod's
        // code after an unload): a reversal may touch only the bases this edit was allowed to touch.
        HashSet<EntityId>? approved = null;
        if (o.BasePermission is { } permission) o = o with { BasePermission = Approving(permission, approved = new()) };
        var rules = new WaterRules(o.Actor, o.Flags & (BuildFlags.InBases | BuildFlags.RespectZones), approved);
        if (!Build.Editing(BuildEditKind.Water, box, o.BuildOptions))
            return new(false, "the water edit was canceled", 0, 0, 0, box.SizeX * box.SizeZ, 0);
        var entry = o.Journal ? Journal.Begin(BuildEditKind.Water, o.BuildOptions) : null;
        using var pending = o.Transaction?.HoldWater();
        var mod = ModContext.CurrentMod;
        var active = true;
        Func<string?> unloading = () => active ? "a water edit is finishing its current slice" : null;
        var total = box.SizeX * box.SizeZ;
        int processed = 0, slice = 0;
        long added = 0, removed = 0;
        var why = "";
        var point = mode is Mode.Pour or Mode.Draw;
        var snapshots = new List<(CellBox Box, ushort[] Before)>();
        long id = 0;
        if (mod is not null) mod.UnloadStarting += unloading;
        try
        {
            foreach (var column in Columns(box))
            {
                if (slice++ == o.ColumnsPerStep) { slice = 1; await World.NextTick(); }
                if (SessionEnded(generation)) { why = "server stopped during the water edit"; break; }
                o.Transaction?.Validate(o.BuildOptions);
                // A point call's whole disk is checked again immediately before writing, after all loading waits.
                why = World.Check(point ? box : column, o);
                if (why.Length > 0) break;
                // A half-cell-radius Add can visit adjacent columns. Protect and save that conservative fringe,
                // not only the selected column; later simulation flow is not a protection boundary.
                var writeBox = mode == Mode.Fill ? column with { X = checked(column.X - 1), Z = checked(column.Z - 1), SizeX = 3, SizeZ = 3 } : column;
                if (mode == Mode.Fill && (why = World.Check(writeBox, o)).Length > 0) break;
                var start = DateTime.UtcNow;
                while (mode != Mode.Clear && !World.IsLoaded(column))
                {
                    if (DateTime.UtcNow - start >= o.LoadTimeout) { why = "the water area's voxel tiles aren't loaded yet (timed out)"; break; }
                    await World.NextTick();
                    if (SessionEnded(generation)) { why = "server stopped during the water edit"; break; }
                }
                if (why.Length > 0) break;
                var sample = await Sample(column, o.LoadTimeout, generation);
                if (sample.Units is null) { why = sample.Reason; break; }
                if (point) { snapshots.Add((column, sample.Units)); continue; }
                var before = sample.Units;
                var amount = 0; var bottom = -1;
                if (mode == Mode.Fill)
                {
                    var voxels = World.Read(column);
                    for (var y = 0; y < voxels.Length; y++)
                        if (voxels[y].IsAir && !voxels[y].IsBuilding)
                        { if (bottom < 0) bottom = y; amount += UnitsPerCell - before[y]; }
                }
                if ((o.Flags & BuildFlags.DryRun) != 0 || mode == Mode.Fill && amount == 0) { processed++; continue; }
                why = World.Check(writeBox, o); // callbacks/waits must not leave stale permission data
                if (why.Length > 0) break;
                o.Transaction?.Validate(o.BuildOptions);
                Keep(writeBox, o);
                var attempted = false;
                var result = await Write(() =>
                {
                    if (attempted)
                    {
                        // A water-chunk or refused-read wait crosses a simulation step. Re-plan from the new world, not the
                        // volume and voxel occupancy seen before the wait (which could otherwise overfill a column).
                        if (mode == Mode.Fill && !World.IsLoaded(column)) return (WaterStatus.NotReady, 0);
                        var current = World.Sample(column);
                        if (current.Units is null) return (Retry(current.Reason) ? WaterStatus.Budget : WaterStatus.Fault, 0);
                        before = current.Units;
                        if (mode == Mode.Fill)
                        {
                            amount = 0; bottom = -1;
                            var currentVoxels = World.Read(column);
                            for (var y = 0; y < currentVoxels.Length; y++)
                                if (currentVoxels[y].IsAir && !currentVoxels[y].IsBuilding)
                                { if (bottom < 0) bottom = y; amount += UnitsPerCell - before[y]; }
                        }
                    }
                    attempted = true;
                    return mode == Mode.Clear ? Writes.ClearBox(Corner(column.Min), Corner(column.End))
                        : amount == 0 ? (WaterStatus.Ok, 0)
                        : Writes.Add(Center(column.Min with { Y = column.Y + bottom }), amount, World.Grid.CellSize / 2, false);
                }, o, writeBox, generation);
                // Record the mutation before a potentially yielding readback. An unavailable after-sample is
                // explicit, never a silently lost edit or a guessed distribution that undo would write back.
                var pendingPatch = PendingPatch(entry, column, before, rules);
                var uncertainFault = result.Status == WaterStatus.Fault && result.Refusal.Length == 0;
                var expected = mode == Mode.Clear && result.Refusal.Length == 0 && result.Status is WaterStatus.Ok or WaterStatus.Fault
                    ? before.Sum(x => (int)x) : mode == Mode.Fill && uncertainFault ? amount : result.Units;
                if (entry is not null) entry.WaterUnknownUnits += expected;
                var after = await Sample(column, o.LoadTimeout, generation);
                if (after.Units is { } values)
                {
                    if (pendingPatch is not null) values.CopyTo(pendingPatch.After, 0);
                    var remaining = (long)expected;
                    var observed = pendingPatch is not null ? Credit(pendingPatch, mode != Mode.Clear, ref remaining)
                        : Math.Max(0, mode == Mode.Clear ? before.Sum(x => (long)x) - values.Sum(x => (long)x)
                            : values.Sum(x => (long)x) - before.Sum(x => (long)x));
                    if (mode == Mode.Clear) removed += observed;
                    if (entry is not null) entry.WaterUnknownUnits -= observed;
                }
                else { why = after.Reason; }
                if (mode == Mode.Fill) added += result.Units;
                processed++;
                if (result.Status != WaterStatus.Ok) why = result.Refusal.Length > 0 ? result.Refusal : Reason(result.Status);
                if (why.Length > 0) break;
            }
            if (point && why.Length == 0)
            {
                why = World.Check(box, o); o.Transaction?.Validate(o.BuildOptions);
                if (why.Length == 0 && (o.Flags & BuildFlags.DryRun) == 0 && units > 0)
                {
                    Keep(box, o);
                    // never the game's sphere pour: in a lab it added 2 or 3 of 10 cells and once left them unsimulated
                    var result = await Write(() => mode == Mode.Pour ? Writes.Add(at, units, radius, false) : Writes.Remove(at, units, radius), o, box, generation);
                    if (mode == Mode.Pour) added = result.Units; else removed = result.Units;
                    var patches = snapshots.Select(s => PendingPatch(entry, s.Box, s.Before, rules)).ToArray();
                    var expected = result.Status == WaterStatus.Fault && result.Refusal.Length == 0 ? units : result.Units;
                    if (entry is not null) entry.WaterUnknownUnits += expected;
                    slice = 0; long observed = 0, remaining = expected;
                    for (var i = 0; i < snapshots.Count; i++)
                    {
                        var s = snapshots[i];
                        if (slice++ == o.ColumnsPerStep) { slice = 1; await World.NextTick(); }
                        var after = await Sample(s.Box, o.LoadTimeout, generation);
                        if (after.Units is { } values)
                        {
                            if (patches[i] is { } patch)
                            {
                                values.CopyTo(patch.After, 0);
                                observed += Credit(patch, mode == Mode.Pour, ref remaining);
                            }
                        }
                        else why = after.Reason;
                    }
                    if (entry is not null) entry.WaterUnknownUnits -= observed;
                    if (result.Status != WaterStatus.Ok) why = result.Refusal.Length > 0 ? result.Refusal : Reason(result.Status);
                }
                processed = total;
            }
        }
        finally
        {
            // Retain completed slices even if a mod callback throws or a later slice refuses.
            active = false; // UnloadStarting keeps a snapshot: a removed delegate must still become quiescent.
            if (mod is not null) mod.UnloadStarting -= unloading;
            // A load retry can be refused before it writes. Do not turn its unchanged readback into an empty edit.
            entry?.Water.RemoveAll(p => p.Credits.All(c => c == 0));
            if (entry?.HasContent == true && generation == Lifecycle.ServerSession && Lifecycle.Phase is not (ServerPhase.Stopping or ServerPhase.Idle))
            {
                if (o.Transaction is { } tx) { tx.Append(entry); Journal.Edited(entry.Owner); }
                else id = Journal.Commit(entry, o.Label ?? "water");
            }
            else if (added > 0 || removed > 0) Journal.Edited(Journal.OwnerOf(o.BuildOptions));
        }
        if (Events.HasSubscribers<BuildEditEvent>())
            Events.Post(new BuildEditEvent(BuildEditKind.Water, box, o.Actor, Build.Caller, o.Label, null, [], [], id,
                historyChanged: added > 0 || removed > 0));
        return new(why.Length == 0, why, added / (double)UnitsPerCell, removed / (double)UnitsPerCell, processed,
            why.Length == 0 ? 0 : Math.Max(1, total - processed), id);
    }
    private static Func<PlayerBase, bool> Approving(Func<PlayerBase, bool> permission, HashSet<EntityId> approved) =>
        b => { if (!permission(b)) return false; approved.Add(b.Altar); return true; };
    private static WaterPatch? PendingPatch(JournalEntry? entry, CellBox box, ushort[] before, WaterRules rules)
    {
        if (entry is null) return null;
        var patch = new WaterPatch(box, (ushort[])before.Clone(), (ushort[])before.Clone()) { Rules = [rules] };
        entry.Water.Add(patch);
        return patch;
    }
    private static long Credit(WaterPatch patch, bool addition, ref long remaining)
    {
        long credited = 0;
        for (var i = 0; i < patch.Credits.Length && remaining > 0; i++)
        {
            var delta = addition ? patch.After[i] - patch.Before[i] : patch.Before[i] - patch.After[i];
            var n = (int)Math.Min(remaining, Math.Max(0, delta));
            patch.Credits[i] = addition ? n : -n;
            remaining -= n; credited += n;
        }
        return credited;
    }
    private static void Keep(CellBox box, WaterOptions o)
    {
        if ((o.Flags & (BuildFlags.Transient | BuildFlags.GameSave)) == 0) World.Keep(box);
    }
    private static async Task<(ushort[]? Units, string Reason)> Sample(CellBox box, TimeSpan timeout, long generation)
    {
        var start = DateTime.UtcNow;
        while (true)
        {
            if (SessionEnded(generation)) return (null, "server stopped during the water edit");
            var r = World.Sample(box);
            if (r.Units is not null || !Retry(r.Reason)) return r;
            if (DateTime.UtcNow - start >= timeout) return (null, "that water isn't loaded or its read budget is spent (timed out)");
            await World.NextTick();
        }
    }
    private static bool SessionEnded(long generation) => generation != Lifecycle.ServerSession
        || Lifecycle.Phase is ServerPhase.Stopping or ServerPhase.Idle || ModContext.CurrentMod?.Unloading == true;
    private static bool Retry(string why) => why is "FrameBudget" or "WorldNotReady";
    private static async Task<(WaterStatus Status, int Units, string Refusal)> Write(Func<(WaterStatus Status, int Units)> write, WaterOptions options, CellBox box, long generation)
    {
        var start = DateTime.UtcNow;
        while (true)
        {
            if (SessionEnded(generation)) return (WaterStatus.Off, 0, "server stopped or the mod unloaded during the water edit");
            options.Transaction?.Validate(options.BuildOptions);
            var refusal = World.Check(box, options);
            if (refusal.Length > 0) return (WaterStatus.Fault, 0, refusal);
            var r = write();
            if (r.Status is not (WaterStatus.ChunkNotLoaded or WaterStatus.NotReady or WaterStatus.Budget)
                || r.Units != 0 || DateTime.UtcNow - start >= options.LoadTimeout) return (r.Status, r.Units, "");
            await World.NextTick();
        }
    }
    internal static string Reason(WaterStatus status) => status switch
    {
        WaterStatus.Ok => "",
        WaterStatus.Off => "water is off on this server",
        WaterStatus.WrongThread => "not on the server's water thread",
        WaterStatus.OutsideArea => "outside the water area",
        WaterStatus.ChunkNotLoaded => "that water isn't loaded yet, or the game's water isn't running (timed out)",
        WaterStatus.OutOfMemory => "the game ran out of room for water",
        WaterStatus.NotReady => "the server's water is not ready yet (timed out)",
        WaterStatus.Budget => "the water could not be read again before the timeout",
        WaterStatus.BadArguments => "the game refused the water position, amount or radius",
        _ => "the game's water operation faulted",
    };
}
