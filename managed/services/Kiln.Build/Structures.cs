// SPDX-License-Identifier: MIT
// Data-pack structures (K13, since 0.2.0-dev.32.16): a mod's content/*.json may hold a "structures" section that names
// schematics in the mod's structures/ folder and says when each is placed: once per world at a point (as soon as the
// world runs), when an admin or a mod asks (Build.PlaceStructure, /structure place), or when a structure event is raised
// (Build.RaiseStructureEvent, /structure event). The section is kiln.content's (Content.RegisterSection: the pack's
// reload, unload and file edits follow its mod); Kiln.Content starts this assembly for a data-only mod that uses it.
// Placing runs as the pack's mod: Build.PlaceOnce under "structure:<name>" (so the record is the mod's, in WorldData),
// or a paste when the rule repeats. The rules and decisions are StructureCore.cs. Usage: docs/kiln/services/build.md.
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>When a data-pack structure is placed (its rule's <c>"place"</c>). Since 0.2.0-dev.32.16.</summary>
public enum StructurePlacement
{
    /// <summary><c>"once"</c>: once per world at its point, as soon as the world runs.</summary>
    Once = 0,
    /// <summary><c>"command"</c>: when an admin or a mod asks (<see cref="Build.PlaceStructure"/>, <c>/structure place</c>).</summary>
    Command = 1,
    /// <summary><c>"event"</c>: when its event is raised (<see cref="Build.RaiseStructureEvent"/>, <c>/structure event</c>).</summary>
    Event = 2,
}

/// <summary>Why a data-pack structure was not placed (<see cref="StructureResult.Refusal"/>). Since 0.2.0-dev.32.16.</summary>
public enum StructureRefusal
{
    /// <summary>Not refused: placed now, or already in this world.</summary>
    None = 0,
    /// <summary>No loaded mod's data pack has a structure of that id.</summary>
    UnknownStructure = 1,
    /// <summary>The structure has no point of its own (<c>"at"</c>) and none was given.</summary>
    NoPosition = 2,
    /// <summary>No server world runs in this process yet, or its saved mod data is not read yet.</summary>
    WorldNotRunning = 3,
    /// <summary>The structure is being placed now (an earlier request has not finished).</summary>
    Busy = 4,
    /// <summary>The structure's mod is not loaded (or it was unloaded while the structure was placed).</summary>
    ModNotLoaded = 5,
    /// <summary>The paste was refused or failed (a base, a zone, tiles that did not load, a <see cref="BuildEditingEvent"/>
    /// handler, props that could not be placed): <see cref="StructureResult.Reason"/> says which.</summary>
    PasteFailed = 6,
    /// <summary>The calling mod has unloaded or is unloading; nothing changed. Since 1.0.</summary>
    ModUnloaded = 7,
}

/// <summary>Where and how to place a data-pack structure (<see cref="Build.PlaceStructure"/>,
/// <see cref="Build.RaiseStructureEvent"/>). Since 0.2.0-dev.32.16.</summary>
public sealed class PlaceStructureOptions
{
    /// <summary>The point to place at, in world metres (the schematic's anchor cell lands on its cell).
    /// <see cref="Build.PlaceStructure"/>: this point instead of the rule's <c>"at"</c>; null = the rule's point.
    /// <see cref="Build.RaiseStructureEvent"/>: the point of the structures whose rule has no <c>"at"</c>; a rule's own point
    /// wins.</summary>
    public WorldPosition? At { get; init; }

    /// <summary>Quarter turns about +Y (as <see cref="PasteOptions.Rotation"/>) instead of the rule's <c>"rotation"</c>;
    /// null = the rule's.</summary>
    public int? Rotation { get; init; }

    /// <summary>The player the placement is for: its journal entry is that player's (<see cref="Build.JournalOwner"/>) and
    /// a rule with <c>"respectZones"</c> checks that player's zone rights. None = the structure's mod.</summary>
    public EntityId Actor { get; init; }
}

/// <summary>One structure of a loaded mod's data pack: its rule, its record in this world and its last failure
/// (<see cref="Build.Structures"/>). A snapshot. Since 0.2.0-dev.32.16.</summary>
public sealed class PackStructure
{
    internal PackStructure(StructureRule rule, PlaceOnceRecord? placed, string? lastFailure)
    {
        Id = rule.Id;
        Mod = rule.Mod;
        Name = rule.Name;
        DisplayName = rule.DisplayName;
        File = rule.File;
        Source = rule.Source;
        Placement = rule.Placement;
        Event = rule.Event;
        At = rule.At;
        Rotation = rule.Rotation;
        Mode = rule.Mode;
        ClearProps = rule.ClearProps;
        Flags = rule.Flags;
        Repeat = rule.Repeat;
        Schematic = rule.Schematic;
        Placed = placed;
        LastFailure = lastFailure;
    }

    /// <summary><c>&lt;mod&gt;:&lt;name&gt;</c>: what <see cref="Build.PlaceStructure"/> and <c>/structure</c> take.</summary>
    public string Id { get; }

    /// <summary>The mod whose data pack declares it.</summary>
    public string Mod { get; }

    /// <summary>Its name in the pack's <c>"structures"</c> section.</summary>
    public string Name { get; }

    /// <summary>The name players read: the rule's <c>"displayName"</c>, else the schematic's name, else <see cref="Name"/>.
    /// Never null or empty.</summary>
    public string DisplayName { get; }

    /// <summary>The schematic, relative to the mod's folder: <c>structures/&lt;file&gt;.kschem</c>.</summary>
    public string File { get; }

    /// <summary>The pack file that declares it (<c>&lt;mod&gt;/content/&lt;file&gt;.json</c>), or the source of a
    /// <c>Content.Apply</c> call.</summary>
    public string Source { get; }

    /// <summary>When it is placed.</summary>
    public StructurePlacement Placement { get; }

    /// <summary>The event it waits for (<see cref="StructurePlacement.Event"/>); null otherwise.</summary>
    public string? Event { get; }

    /// <summary>Its point in world metres (<c>"at"</c>); null when the rule has none (then a request gives one).</summary>
    public WorldPosition? At { get; }

    /// <summary>Quarter turns about +Y (the rule's <c>"rotation"</c> in degrees / 90).</summary>
    public int Rotation { get; }

    /// <summary><see cref="PasteMode.Replace"/> (every cell, air too) or <see cref="PasteMode.Merge"/> (solid cells only).</summary>
    public PasteMode Mode { get; }

    /// <summary>Building props in its box are removed first.</summary>
    public bool ClearProps { get; }

    /// <summary>The build flags its paste uses (<c>"flags"</c>).</summary>
    public BuildFlags Flags { get; }

    /// <summary>Placed again at every request or event (no once-per-world record).</summary>
    public bool Repeat { get; }

    /// <summary>The schematic, as read from <see cref="File"/>.</summary>
    public Schematic Schematic { get; }

    /// <summary>Its once-per-world record in this world (a copy); null when it is not placed here, it repeats, or no world
    /// runs.</summary>
    public PlaceOnceRecord? Placed { get; }

    /// <summary>Why its last placement in this world failed; null when the last one worked or none was tried.</summary>
    public string? LastFailure { get; }
}

/// <summary>What placing a data-pack structure did (<see cref="Build.PlaceStructure"/>,
/// <see cref="Build.RaiseStructureEvent"/>). Since 0.2.0-dev.32.16.</summary>
public sealed class StructureResult : IKilnResult
{
    private StructureResult(string id, string displayName, StructureRefusal refusal, bool placed, bool alreadyPlaced,
        PlaceOnceRecord? record, PasteResult? paste, string? reason)
    {
        Id = id;
        DisplayName = displayName;
        Refusal = refusal;
        Placed = placed;
        AlreadyPlaced = alreadyPlaced;
        Record = record;
        Paste = paste;
        Reason = placed || alreadyPlaced ? null : reason ?? refusal.ToString();
    }

    internal static StructureResult Done(StructureRule rule, bool placed, bool alreadyPlaced, PlaceOnceRecord? record, PasteResult? paste,
        string? reason = null) =>
        new(rule.Id, rule.DisplayName, placed || alreadyPlaced ? StructureRefusal.None : StructureRefusal.PasteFailed, placed, alreadyPlaced,
            record, paste, reason);

    internal static StructureResult Failed(StructureRule rule, StructureRefusal refusal, string reason) =>
        new(rule.Id, rule.DisplayName, refusal, false, false, null, null, reason);

    internal static StructureResult Unknown(string id, string reason) =>
        new(id, string.IsNullOrWhiteSpace(id) ? "(no id)" : id, StructureRefusal.UnknownStructure, false, false, null, null, reason);

    internal static StructureResult Unloaded(string? id) => new(id ?? "", string.IsNullOrWhiteSpace(id) ? "(no id)" : id,
        StructureRefusal.ModUnloaded, false, false, null, null, "the calling mod has unloaded");

    /// <summary>The structure's id (<c>&lt;mod&gt;:&lt;name&gt;</c>), as asked for.</summary>
    public string Id { get; }

    /// <summary>The structure's name for players (<see cref="PackStructure.DisplayName"/>); the id for an unknown one. Never
    /// null or empty.</summary>
    public string DisplayName { get; }

    /// <summary>Why it was not placed; <see cref="StructureRefusal.None"/> when <see cref="Ok"/>.</summary>
    public StructureRefusal Refusal { get; }

    /// <summary>Placed now.</summary>
    public bool Placed { get; }

    /// <summary>Its mod had placed it in this world already (once per world), so nothing was placed now.</summary>
    public bool AlreadyPlaced { get; }

    /// <summary>The once-per-world record: the new one when <see cref="Placed"/>, the earlier one when
    /// <see cref="AlreadyPlaced"/>; null for a structure that repeats, and when it failed.</summary>
    public PlaceOnceRecord? Record { get; }

    /// <summary>The paste's result; null when nothing was pasted.</summary>
    public PasteResult? Paste { get; }

    /// <summary>The structure is in the world: placed now, or before.</summary>
    public bool Ok => Placed || AlreadyPlaced;

    /// <summary>Why it is not, in words; null when <see cref="Ok"/>.</summary>
    public string? Reason { get; }
}

public static partial class Build
{
    /// <summary>Data-pack structures can be placed here (capability <c>build.structures</c>: kiln.build with its writes and
    /// save regions, kiln.saves and kiln.gamedata's pack sections). Since 0.2.0-dev.32.16.</summary>
    [AnyThread, CapabilityGuard("build.structures")]
    public static bool StructuresAvailable
    {
        get
        {
            BuildStructures.Rows.Ensure();
            return Capabilities.Is("build.structures");
        }
    }

    /// <summary>Every structure of the loaded mods' data packs (the <c>"structures"</c> sections of their content/*.json), in
    /// pack order, with its record in this world. Since 0.2.0-dev.32.16.</summary>
    /// <exception cref="KilnUnavailableException"><c>build.structures</c> is off.</exception>
    [TickThreadOnly]
    [RequiresCapability("build.structures")]
    public static IReadOnlyList<PackStructure> Structures
    {
        get
        {
            BuildStructures.Require("Build.Structures");
            return BuildStructures.Runner.List();
        }
    }

    /// <summary>Places the data-pack structure <paramref name="id"/> (<c>&lt;mod&gt;:&lt;name&gt;</c>, any placement kind) as
    /// its mod: once per world (its mod's PlaceOnce record <c>structure:&lt;name&gt;</c>) unless its rule repeats. Does not
    /// wait for the world: before it runs the result is <see cref="StructureRefusal.WorldNotRunning"/>. Since
    /// 0.2.0-dev.32.16.</summary>
    /// <remarks>A late call (the calling mod has unloaded) places nothing: <see cref="StructureRefusal.ModUnloaded"/>. Since
    /// 1.0.</remarks>
    /// <exception cref="KilnUnavailableException"><c>build.structures</c> is off.</exception>
    [TickThreadOnly, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    [RequiresCapability("build.structures")]
    public static Task<StructureResult> PlaceStructure(string id, PlaceStructureOptions? options = null)
    {
        if (!ModContext.TryCallerOrRetired("Build.PlaceStructure", Assembly.GetCallingAssembly(), out var caller))
            return Task.FromResult(StructureResult.Unloaded(id));
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        BuildStructures.Require("Build.PlaceStructure");
        if (ModContext.LateCall("Build.PlaceStructure", caller)) return Task.FromResult(StructureResult.Unloaded(id));
        return BuildStructures.Runner.Place(id.Trim(), options);
    }

    /// <summary>Raises the structure event <paramref name="name"/> (ignoring case): places every data-pack structure whose
    /// rule says <c>"place": "event"</c> with that <c>"event"</c>, in pack order, as <see cref="PlaceStructure"/> would.
    /// An event no structure waits for places nothing (an empty list). Since 0.2.0-dev.32.16.</summary>
    /// <remarks>A late call (the calling mod has unloaded) places nothing: an empty list. Since 1.0.</remarks>
    /// <exception cref="KilnUnavailableException"><c>build.structures</c> is off.</exception>
    [TickThreadOnly, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    [RequiresCapability("build.structures")]
    public static Task<IReadOnlyList<StructureResult>> RaiseStructureEvent(string name, PlaceStructureOptions? options = null)
    {
        static Task<IReadOnlyList<StructureResult>> Nothing() => Task.FromResult<IReadOnlyList<StructureResult>>([]);
        if (!ModContext.TryCallerOrRetired("Build.RaiseStructureEvent", Assembly.GetCallingAssembly(), out var caller)) return Nothing();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        BuildStructures.Require("Build.RaiseStructureEvent");
        if (ModContext.LateCall("Build.RaiseStructureEvent", caller)) return Nothing();
        return BuildStructures.Runner.Raise(name, options);
    }

    /// <summary>Forgets the once-per-world record of the data-pack structure <paramref name="id"/> in this world (its mod's
    /// <see cref="ForgetPlaced"/>): it is placed again when next asked for, and a <c>"once"</c> structure at the next start.
    /// Does not undo the edit. False for an unknown id, no record, or no running world. Since 0.2.0-dev.32.16.</summary>
    /// <remarks>A late call (the calling mod has unloaded) forgets nothing: false. Since 1.0.</remarks>
    /// <exception cref="KilnUnavailableException"><c>build.structures</c> is off.</exception>
    [TickThreadOnly, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    [RequiresCapability("build.structures")]
    public static bool ForgetStructure(string id)
    {
        if (!ModContext.TryCallerOrRetired("Build.ForgetStructure", Assembly.GetCallingAssembly(), out var caller)) return false;
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        BuildStructures.Require("Build.ForgetStructure");
        // It drops the pack mod's record, not the caller's: a dead caller would have the live pack place it twice.
        if (ModContext.LateCall("Build.ForgetStructure", caller)) return false;
        return BuildStructures.Runner.Forget(id.Trim());
    }

    // The calling mod's PlaceOnce record of key in this world, as a copy (tick thread; the caller runs as that mod).
    internal static PlaceOnceRecord? PlaceOnceRecordOf(string key) =>
        WorldData.TryGet<PlaceOnceBook>(PlaceOnceKey, out var b) && b.Records.TryGetValue(key, out var r) ? CopyOf(r) : null;

    internal static PlaceOnceRecord? CopyOf(PlaceOnceRecord? r) => r is null ? null : new PlaceOnceRecord
    {
        Key = r.Key, PlacedAt = r.PlacedAt, At = [.. r.At], Rotation = r.Rotation, Schematic = r.Schematic, Hash = r.Hash,
        Box = [.. r.Box], Cells = r.Cells, Props = r.Props, KilnVersion = r.KilnVersion,
    };
}

/// <summary>The game side of data-pack structures: kiln.content's "structures" section, the service tick, placing as the
/// pack's mod, the row and Kiln's shared /structure command.</summary>
internal static class BuildStructures
{
    /// <summary>The row (docs/kiln/services/caps.md).</summary>
    public const string Row = "build.structures";

    private static readonly string[] Needs = ["kiln.build", "build.write", "build.persist", "kiln.saves", "kiln.gamedata"];

    public static readonly StructureBook Book = new();
    public static readonly StructureRunner Runner = new(Book, new GameWorld());

    // Kiln.Build's rows are reported at its first use (Build.Rows); this one with them, apart, so that it needs no line there.
    // The first service tick can come before an input is decided: then the row is pending and decided again every 25 steps
    // (Tick) until every input is, never kept off for an input that was only not there yet.
    internal static readonly ServiceCapRows Rows = new("kiln.build structures", ReportRow);

    private static int _rowDecided;  // 1 once the row is on or off for good

    private static void ReportRow()
    {
        var state = StructureRow.Decide(Needs, Capabilities.Get);
        if (state == StructureRowState.Waiting)
        {
            var waiting = Needs.Where(n => !Capabilities.Is(n));
            ServiceCaps.Report(Row, CapabilityState.Pending, CapabilityReason.Session,
                $"waiting for {string.Join(", ", waiting)} to be decided");
            Volatile.Write(ref _rowDecided, 0);
            return;
        }
        ServiceCaps.Static(Row, state == StructureRowState.On, CapabilityReason.ServiceMissing,
            "data-pack structures need kiln.build's writes and save regions, kiln.saves and kiln.gamedata's pack sections", Needs);
        Volatile.Write(ref _rowDecided, 1);
    }

    public static void Require(string api)
    {
        Services.RequireTickThread(api);
        if (!Build.StructuresAvailable) throw ServiceCaps.Unavailable(Row);
    }

    // ---- start: the section, the tick ----

    private static bool _registered, _triedOnce;
    private static IDisposable? _tick;

#pragma warning disable CA2255  // a service's module initializer: Kiln.Content starts this module for a data-only mod's section
    [ModuleInitializer]
    internal static void Start() => _tick ??= ServiceTick.Add("kiln.build structures", static (in TickInfo t) => Tick(t.Step));
#pragma warning restore CA2255

    private static void Tick(ulong step)
    {
        if (_triedOnce && step % 25 == 5 && Volatile.Read(ref _rowDecided) == 0) Rows.Refresh();
        if (!_registered && (step % 50 == 0 || !_triedOnce))
        {
            if (!_triedOnce) Rows.Ensure();  // in kiln/state/capabilities.json from the start, not only after a first use
            _triedOnce = true;
            Register();
        }
        if (step % 10 != 3 || !_registered) return;
        var have = Book.Version > 0 || Holds.Count > 0;
        if (!have) return;
        Runner.Tick();
        HoldCommand();
    }

    // The "structures" section of kiln.content's packs, once kiln.gamedata is here (its section dispatch). As Kiln, not
    // as the mod whose code happened to load this assembly first.
    private static void Register()
    {
        if (!Capabilities.Is("kiln.gamedata")) return;
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        using var noModFlow = ModAttribution.WithoutModFlow();
        try
        {
            if (!Content.GameDataAvailable) return;
            Content.RegisterSection(StructureRules.Section, Apply, Book.Revert);
            _registered = true;
            Backend.Current.Log(0, LogLevel.Info, "Kiln.Build: \"structures\" data-pack section registered with kiln.content");
        }
        catch (Exception e)
        {
            _registered = true;  // not again at every tick
            Backend.Current.Log(0, LogLevel.Warn, $"Kiln.Build: the \"structures\" data-pack section could not be registered: {e.Message}");
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    private static ContentSectionResult Apply(ContentSectionCall call)
    {
        var p = StructureRules.Parse(call.Json, call.Owner, call.Source, ModDirectory, LoadSchematic);
        if (StructureRules.ModOf(call.Owner) is null) return new ContentSectionResult(0, p.Errors, p.Warnings);
        var warnings = new List<string>(p.Warnings);
        warnings.AddRange(Book.Apply(call.Owner, call.Source, p.Rules));
        return new ContentSectionResult(p.Rules.Count, p.Errors, warnings);
    }

    private static string? ModDirectory(string mod) => Kiln.Mods.Get(mod) is { Directory.Length: > 0 } m ? ModFiles.ContentDirectory(m.Directory) : null;

    // A pack's re-application (any pack file edited) reads every section again: the schematics are read again only when
    // their file changed.
    private static readonly Dictionary<string, (long Length, DateTime Written, Schematic Schematic)> Read = new(StringComparer.Ordinal);

    /// <summary>Tests: whether the schematic of <paramref name="path"/> is held.</summary>
    internal static bool HoldsSchematic(string path) { lock (Read) return Read.ContainsKey(path); }

    internal static Schematic LoadSchematic(string path)
    {
        var info = new FileInfo(path);
        lock (Read)
            if (Read.TryGetValue(path, out var was) && was.Length == info.Length && was.Written == info.LastWriteTimeUtc)
                return was.Schematic;
        var s = Schematic.Load(path);
        lock (Read)
        {
            // a file renamed or removed while its pack was edited is never asked for again (castle_v1 .. castle_v20, a few MB
            // each, stayed held for the rest of the game): looked at when another file is read, which is rare
            foreach (var gone in Read.Keys.Where(p => !File.Exists(p)).ToList()) Read.Remove(gone);
            Read[path] = (info.Length, info.LastWriteTimeUtc, s);
        }
        return s;
    }

    // ---- as the pack's mod ----

    internal static ModContext? ContextOf(string mod) =>
        Kiln.Mods.Get(mod) is { IsLoaded: true, Info: { } info } ? ModContext.FindLive(info) : null;

    private static T AsMod<T>(string mod, Func<T> f)
    {
        var context = ContextOf(mod) ?? throw new InvalidOperationException($"{mod} is not loaded");
        var outer = ModAttribution.Capture();
        outer.SwitchToScheduled(context);
        try
        {
            return f();
        }
        finally
        {
            outer.Restore();
        }
    }

    private sealed class GameWorld : IStructureWorld
    {
        public bool Ready =>
            Build.Available && (Spawn.Available ? Spawn.WorldRunning : Build.Grid is not null) && Saves.WorldDataReady;

        public bool On => Build.StructuresAvailable;

        public string? WorldId => Saves.WorldId;
        public long Session => Lifecycle.ServerSession;

        public bool ModLoaded(string mod) => ContextOf(mod) is not null;

        // The paste and its waits run as the mod (its scheduler), and so does PlaceOnce's record in its WorldData.
        public Task<StructureResult> Place(StructureRule rule, WorldPosition at, int rotation, EntityId actor) =>
            AsMod(rule.Mod, () => PlaceAsMod(rule, at, rotation, actor));

        private static async Task<StructureResult> PlaceAsMod(StructureRule rule, WorldPosition at, int rotation, EntityId actor)
        {
            var options = new PasteOptions
            {
                Rotation = rotation, Mode = rule.Mode, ClearProps = rule.ClearProps, Flags = rule.Flags, Actor = actor,
                Label = $"structure {rule.Id}",
            };
            if (rule.Repeat)
            {
                var p = await rule.Schematic.Paste(at, options);
                return StructureResult.Done(rule, p.Ok, false, null, p, p.Reason);
            }
            var once = await Build.PlaceOnce(rule.Key, rule.Schematic, at, options);
            return StructureResult.Done(rule, once.Placed, once.AlreadyPlaced, Build.CopyOf(once.Record), once.Paste, once.Reason);
        }

        public PlaceOnceRecord? Record(StructureRule rule) => AsMod(rule.Mod, () => Build.PlaceOnceRecordOf(rule.Key));

        public bool Forget(StructureRule rule) => AsMod(rule.Mod, () => Build.ForgetPlaced(rule.Key));

        public void Log(LogLevel level, string text) => Backend.Current.Log(0, level, "Kiln.Build: " + text);
    }

    // ---- /structure: Kiln's, held by each mod that has structures ----

    private static readonly Dictionary<string, CommandRegistration> Holds = new(StringComparer.Ordinal);
    private static readonly HashSet<string> HoldFailed = new(StringComparer.Ordinal);

    private static void HoldCommand()
    {
        var want = Book.Mods.Where(m => ContextOf(m) is not null).ToHashSet(StringComparer.Ordinal);
        foreach (var mod in Holds.Keys.Where(m => !want.Contains(m)).ToList())
        {
            Holds[mod].Dispose();  // a mod that unloaded let go of it already: a second release does nothing
            Holds.Remove(mod);
        }
        foreach (var mod in want)
        {
            if (Holds.ContainsKey(mod)) continue;
            try
            {
                Holds[mod] = AsMod(mod, () => Commands.RegisterShared("structure", Tree, CommandPermission.Admin,
                    "data-pack structures: list, place, raise an event, forget (kiln.build)"));
            }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException)
            {
                if (HoldFailed.Add(mod)) Backend.Current.Log(0, LogLevel.Warn, $"Kiln.Build: /structure for {mod}: {e.Message}");
            }
        }
    }

    private static LiteralNode Tree() =>
        Commands.Literal("structure").Describe("the structures of the loaded mods' data packs")
            .Executes(List)
            .Then(Commands.Literal("list").Describe("every data-pack structure: how it is placed, and whether it is in this world").Executes(List))
            .Then(Commands.Literal("place").Describe("places a structure (<mod>:<name>) at its point, at you, or at x y z")
                .Then(Commands.Argument("id", Arg.Word()).Executes(Place)
                    .Then(Commands.Argument("rotation", Arg.Choice("0", "90", "180", "270")).Executes(Place)
                        .Then(Commands.Argument("at", Arg.Position()).Executes(Place)))))
            .Then(Commands.Literal("event").Describe("raises a structure event: places every structure that waits for it")
                .Then(Commands.Argument("name", Arg.Word()).Executes(Raise)
                    .Then(Commands.Argument("at", Arg.Position()).Executes(Raise))))
            .Then(Commands.Literal("forget").Describe("forgets that a structure was placed in this world (it stays; it can be placed again)")
                .Then(Commands.Argument("id", Arg.Word()).Executes(Forget)));

    private static WorldPosition? Mine(CommandContext c) =>
        c.Source.IsPlayer && World.TryGetPosition(c.Source.Player, out var p) ? p : null;

    private static PlaceStructureOptions Options(CommandContext c, WorldPosition? at, int? rotation) => new()
    {
        At = at, Rotation = rotation, Actor = c.Source.IsPlayer ? c.Source.Player : EntityId.None,
    };

    private static void List(CommandContext c)
    {
        if (!Build.StructuresAvailable)
        {
            c.Reply($"data-pack structures are not available here: {Capabilities.Why(Row)}");
            return;
        }
        var all = Runner.List();
        if (all.Count == 0)
        {
            c.Reply("no loaded mod's data pack has structures");
            return;
        }
        foreach (var s in all.Take(30))
        {
            var how = StructureRules.Word(s.Placement) + (s.Event is { } e ? $" '{e}'" : "") + (s.Repeat ? ", repeats" : "");
            var where = s.At is { } a ? $" at {StructureText.Position(a)}" : "";
            var state = s.Repeat ? "" : s.Placed is { } r
                ? $"; in this world since {r.PlacedAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC"
                : "; not in this world";
            c.Reply($"{s.Id} ({s.DisplayName}): {how}{where}{state}{(s.LastFailure is { } f ? $" (last try: {f})" : "")}");
        }
        if (all.Count > 30) c.Reply($"... and {all.Count - 30} more");
    }

    private static void Place(CommandContext c) => _ = PlaceAsync(c);

    private static async Task PlaceAsync(CommandContext c)
    {
        try
        {
            if (!Build.StructuresAvailable) throw new CommandException($"data-pack structures are not available here: {Capabilities.Why(Row)}");
            var id = c.Get<string>("id");
            var at = c.TryGet<WorldPosition>("at", out var given) ? given : Book.Find(id)?.At is null ? Mine(c) : null;
            int? rotation = c.TryGet<string>("rotation", out var deg) ? int.Parse(deg, CultureInfo.InvariantCulture) / 90 : null;
            Say(c, await Runner.Place(id, Options(c, at, rotation)));
        }
        catch (Exception e)
        {
            c.Reply($"structure place failed: {e.Message}");
        }
    }

    private static void Raise(CommandContext c) => _ = RaiseAsync(c);

    private static async Task RaiseAsync(CommandContext c)
    {
        try
        {
            if (!Build.StructuresAvailable) throw new CommandException($"data-pack structures are not available here: {Capabilities.Why(Row)}");
            var name = c.Get<string>("name");
            var at = c.TryGet<WorldPosition>("at", out var given) ? given : Mine(c);
            var results = await Runner.Raise(name, Options(c, at, null));
            if (results.Count == 0) c.Reply($"no structure waits for the event '{name}'");
            foreach (var r in results) Say(c, r);
        }
        catch (Exception e)
        {
            c.Reply($"structure event failed: {e.Message}");
        }
    }

    private static void Forget(CommandContext c)
    {
        if (!Build.StructuresAvailable)
        {
            c.Reply($"data-pack structures are not available here: {Capabilities.Why(Row)}");
            return;
        }
        var id = c.Get<string>("id");
        c.Reply(Runner.Forget(id)
            ? $"{id}: forgotten in this world (what it built stays; it is placed again when next asked for)"
            : $"{id}: no record of it in this world");
    }

    private static void Say(CommandContext c, StructureResult r) => c.Reply(
        r.Placed ? $"{r.Id} ({r.DisplayName}): placed{(r.Paste is { } p ? $" at {p.Box}: {p.Cells.CellsChanged} cells, {p.PropsPlaced} props" : "")}"
        : r.AlreadyPlaced ? $"{r.Id} ({r.DisplayName}): already in this world (/structure forget {r.Id} to place it again)"
        : $"{r.Id} ({r.DisplayName}): not placed: {r.Reason}");
}
