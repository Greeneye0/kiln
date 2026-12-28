// SPDX-License-Identifier: MIT
// Since 0.2.0-dev.32.37 (kiln#116): the server world's impact instances for mods. The owner's decision (12-11): "let mods
// manage these objects on their own ... track that specific object and clean it up on a case by case basis". Kiln gives
// the mechanism (read every instance, track a program or a template, hear when one is orphaned, end one through the
// game's own end path, a per-track clean-up rule owned by the mod); what to end and when is the mod's. Native side:
// native/services/abilities/impact_watch.cpp (kiln_abilities.h impact_*). Docs: docs/kiln/services/abilities.md
// "Impact instances".
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>What the game can still do with an impact instance (<see cref="ImpactInstanceInfo.Fate"/>). Since
/// 0.2.0-dev.32.37.</summary>
public enum ImpactFate
{
    /// <summary>Its impact entity runs it (the entity's Impact component names it): the game ends it when that entity
    /// goes, or when its program ends itself.</summary>
    Owned = 0,
    /// <summary>On the game's end list: it goes in the game's next impact step (its shutdown code runs, its memory and
    /// slot are freed).</summary>
    Ending = 1,
    /// <summary>Nothing in the world names it any more: the game never ends it, and it holds impact memory until the
    /// world ends (<see cref="ImpactInstanceInfo.Reason"/> says why).</summary>
    Orphaned = 2,
}

/// <summary>Why an instance is orphaned (<see cref="ImpactInstanceInfo.Reason"/>). Since 0.2.0-dev.32.37.</summary>
public enum ImpactOrphanReason
{
    /// <summary>Not orphaned.</summary>
    None = 0,
    /// <summary>No entity of its impact entity's id is left (the leaked melee hits of kiln#116).</summary>
    EntityGone = 1,
    /// <summary>An entity of that id lives but has no Impact component: the component was removed, or the world gave the
    /// id to another entity (also an instance that never had an impact entity, <see cref="ImpactInstanceInfo.Self"/>
    /// none).</summary>
    ImpactGone = 2,
    /// <summary>Its impact entity lives, and its Impact component runs another instance now.</summary>
    Replaced = 3,
}

/// <summary>What <see cref="Abilities.Impacts.Release(uint)"/> did. Since 0.2.0-dev.32.37.</summary>
public enum ImpactReleaseResult
{
    /// <summary>Accepted: Kiln puts it on the game's end list before the game's next step (in its next Pre, or in this
    /// one when called from an impact event), with impact/ScheduleEnd, the call the game makes when an impact entity
    /// goes. The game then runs the instance's shutdown code and frees its memory and slot. <see cref="ImpactReleasedEvent"/>
    /// follows. Instances are server-only: players see nothing change.</summary>
    Released = 0,
    /// <summary>Already on the game's end list.</summary>
    AlreadyEnding = 1,
    /// <summary>Its impact entity still runs it: the game ends it when that entity goes (destroy the entity to end it
    /// now, when it is yours). Ending it under a live entity would leave the entity inert, naming a freed slot.</summary>
    Owned = 2,
    /// <summary>Orphaned, but an entity of its entity's id lives (<see cref="ImpactOrphanReason.Replaced"/>,
    /// <see cref="ImpactOrphanReason.ImpactGone"/>): its shutdown code would revert what it changed under a live owner
    /// (equipment would lose its stats), so Kiln does not end it. End that entity instead, when it is yours.</summary>
    EntityAlive = 3,
    /// <summary>The game never finished setting it up (not Initialized); the game's own end callback skips such an
    /// instance too.</summary>
    NotSetUp = 4,
    /// <summary>No such live instance (it ended, or its slot holds a newer instance).</summary>
    NotFound = 5,
}

/// <summary>One reading of the server world's impact pool (<see cref="Abilities.Impacts.Pool"/>). Every impact's stack,
/// data and hit memory comes from one allocator per world (16 MiB on every build seen); when it is full, new hits and
/// attacks fail. Since 0.2.0-dev.32.37.</summary>
/// <param name="Live">Live impact instances.</param>
/// <param name="LivePeak">Their peak this world session.</param>
/// <param name="UsedBytes">Bytes of the impact allocator in use.</param>
/// <param name="PeakBytes">Their peak.</param>
/// <param name="CapacityBytes">The allocator's size in bytes (16 MiB per server world on every build seen; a client world
/// has no pool). Memory is the effective limit: a melee hit takes about 10 KiB, so about 1,200 to 1,600 leaked ones fill
/// it, long before the game's 262,144 slots.</param>
/// <param name="Tracks">Tracks live now (every mod's).</param>
public sealed record ImpactPool(long Live, long LivePeak, long UsedBytes, long PeakBytes, long CapacityBytes, int Tracks)
{
    /// <summary>Bytes in use as a percentage of the capacity (0 to 100).</summary>
    public double UsedPercent => CapacityBytes > 0 ? UsedBytes * 100.0 / CapacityBytes : 0;

    /// <summary>The peak as a percentage of the capacity.</summary>
    public double PeakPercent => CapacityBytes > 0 ? PeakBytes * 100.0 / CapacityBytes : 0;

    /// <summary>"5.2% of 16 MiB, 812 live instances", for logs.</summary>
    public override string ToString() => $"{UsedPercent:0.0}% of {CapacityBytes / (1024.0 * 1024.0):0} MiB, {Live} live instances";
}

/// <summary>A snapshot of one live impact instance of the server world (<see cref="Abilities.Impacts.Live()"/>,
/// <see cref="Abilities.Impacts.Get"/>, the impact events). Since 0.2.0-dev.32.37.</summary>
public sealed class ImpactInstanceInfo
{
    private (string Name, DisplayNameSource Source)? _name;

    internal ImpactInstanceInfo(in AbilitiesNative.ImpactInstanceRaw r)
    {
        ImpactId = r.ImpactId;
        ProgramId = r.ProgramId;
        Program = r.HasProgram != 0 ? r.Program : Guid.Empty;
        Template = r.HasTemplate != 0 ? r.Template : Guid.Empty;
        Flags = r.Flags;
        Self = new EntityId(r.Self);
        Root = new EntityId(r.Root);
        Parent = new EntityId(r.Parent);
        Target = new EntityId(r.Target);
        Fate = r.Fate <= 2 ? (ImpactFate)r.Fate : ImpactFate.Owned;
        Reason = r.Reason <= 3 ? (ImpactOrphanReason)r.Reason : ImpactOrphanReason.None;
        Age = r.AgeMs == AbilitiesNative.UnknownMs ? null : TimeSpan.FromMilliseconds(r.AgeMs);
        OrphanedFor = r.OrphanedMs == AbilitiesNative.UnknownMs ? null : TimeSpan.FromMilliseconds(r.OrphanedMs);
        Tracked = r.Tracked != 0;
    }

    /// <summary>The game's id of the instance (its generation in the top byte: a reused slot gets a new id).</summary>
    public uint ImpactId { get; }

    /// <summary>Its program's id (FNV-1a of the program GUID's bytes).</summary>
    public uint ProgramId { get; }

    /// <summary>Its program's GUID (<see cref="Guid.Empty"/> when this world's registry no longer has the program).</summary>
    public Guid Program { get; }

    /// <summary>Its impact entity's template (the hit, projectile, zone or buff template), read while that entity lived;
    /// <see cref="Guid.Empty"/> when Kiln did not see it (the entity was gone before Kiln looked and no track recorded
    /// it).</summary>
    public Guid Template { get; }

    /// <summary>True when <see cref="Template"/> is known.</summary>
    public bool HasTemplate => Template != Guid.Empty;

    /// <summary>The instance's flags: Initialized 1, Executed 2, Halt 8, Error 0x10, Destroy 0x40, ShutdownScheduled 0x80.</summary>
    public uint Flags { get; }

    /// <summary>Its impact entity (the entity it runs on). It may be gone (<see cref="ImpactOrphanReason.EntityGone"/>).</summary>
    public EntityId Self { get; }

    /// <summary>Its impact entity's ImpactHierarchy root: the attacker, caster or owner (the source); none when it has
    /// none or Kiln did not see it.</summary>
    public EntityId Root { get; }

    /// <summary>Its ImpactHierarchy parent; none when it has none or Kiln did not see it.</summary>
    public EntityId Parent { get; }

    /// <summary>Its impact entity's target (keen::ecs::TargetEntity); none when it has none or Kiln did not see it.</summary>
    public EntityId Target { get; }

    /// <summary>What the game can still do with it.</summary>
    public ImpactFate Fate { get; }

    /// <summary>Why it is orphaned (<see cref="ImpactOrphanReason.None"/> unless <see cref="Fate"/> is
    /// <see cref="ImpactFate.Orphaned"/>).</summary>
    public ImpactOrphanReason Reason { get; }

    /// <summary>True when the game will never end it by itself.</summary>
    public bool IsOrphaned => Fate == ImpactFate.Orphaned;

    /// <summary>How long it has existed; null when Kiln did not note its creation (made before Kiln watched the pool).</summary>
    public TimeSpan? Age { get; }

    /// <summary>How long it has been orphaned, as far as a track saw it; null when no track noted it.</summary>
    public TimeSpan? OrphanedFor { get; }

    /// <summary>True when a track (any mod's) covers it.</summary>
    public bool Tracked { get; }

    /// <summary>The name players would see for what made it, never null or empty: its template's name
    /// (<see cref="TemplateInfo.DisplayName"/>), else a name Kiln ships for a few game programs ("Melee Hit" for
    /// 0c3a7176), else one made from the program's GUID ("Impact 0c3a7176").</summary>
    public string DisplayName => (_name ??= Name()).Name;

    /// <summary>Where <see cref="DisplayName"/> comes from.</summary>
    public DisplayNameSource DisplayNameSource => (_name ??= Name()).Source;

    /// <summary>The template's engine name ("Base_Melee_Hit"), or "" when the template is not known.</summary>
    public string TemplateName => HasTemplate && SafeTemplate(Template) is { } t ? t.Name : "";

    /// <summary>The live handle of this instance (variables, <see cref="ImpactInstance.Release"/>).</summary>
    public ImpactInstance Instance => new(ImpactId);

    /// <summary>Ends it through the game's end path when it is an orphan whose entity is gone
    /// (<see cref="Abilities.Impacts.Release(uint)"/>).</summary>
    [ServerOnly, TickThreadOnly, RequiresCapability("impact.end")]
    public ImpactReleaseResult Release() => Abilities.Impacts.Release(ImpactId);

    /// <summary>"impact 16777218 Melee Hit (orphaned: EntityGone)", for logs.</summary>
    public override string ToString() =>
        $"impact {ImpactId} {DisplayName} ({(IsOrphaned ? $"orphaned: {Reason}" : Fate.ToString().ToLowerInvariant())})";

    internal bool Covers(Guid key, uint keyProgram) =>
        key != Guid.Empty && (ProgramId == keyProgram || Program == key || Template == key);

    private (string, DisplayNameSource) Name()
    {
        if (HasTemplate && SafeTemplate(Template) is { } t) return (t.DisplayName, t.DisplayNameSource);
        if (Program != Guid.Empty && ImpactNames.Known.TryGetValue(Program, out var known)) return (known, DisplayNameSource.Catalog);
        var id = HasTemplate ? Template : Program;
        return (id != Guid.Empty ? $"Impact {id.ToString("N")[..8]}" : $"Impact 0x{ProgramId:x8}", DisplayNameSource.Derived);
    }

    private static TemplateInfo? SafeTemplate(Guid id)
    {
        try
        {
            return Spawn.Template(id);
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            return null;
        }
    }
}

/// <summary>Names Kiln ships for game impact programs that have no template to name them by.</summary>
internal static class ImpactNames
{
    public static readonly IReadOnlyDictionary<Guid, string> Known = new Dictionary<Guid, string>
    {
        [new Guid("0c3a7176-9336-47a3-ae98-d9433ac5ffbb")] = "Melee Hit",       // weapons, tools, most enemies
        [new Guid("1704a6f1-a0a9-4c84-b31c-a95365b4d742")] = "Stamina Hit",     // Chain Lightning, Lightning Channel
    };
}

/// <summary>A tracked instance was seen orphaned for the first time (<see cref="Abilities.Impacts.Track(Guid, ImpactTrackOptions?)"/>):
/// nothing names it any more and the game will never end it. Posted in the Pre after Kiln saw it (it looks at tracked
/// instances every 250 ms), once per instance. Observe; end it with <see cref="ImpactInstanceInfo.Release"/> if the mod
/// wants to. Since 0.2.0-dev.32.37.</summary>
public sealed class ImpactOrphanedEvent : KilnEvent
{
    static ImpactOrphanedEvent() => ImpactTracking.Ensure();
    internal ImpactOrphanedEvent(ImpactInstanceInfo instance, ulong step)
    {
        Instance = instance;
        Step = step;
    }

    /// <summary>The instance when Kiln saw it orphaned.</summary>
    public ImpactInstanceInfo Instance { get; }

    /// <summary>Why it is orphaned.</summary>
    public ImpactOrphanReason Reason => Instance.Reason;

    /// <summary>Its template (<see cref="Guid.Empty"/> when not known).</summary>
    public Guid Template => Instance.Template;

    /// <summary>The step Kiln saw it in.</summary>
    public ulong Step { get; }
}

/// <summary>Kiln put an instance on the game's end list for a mod: a track's clean-up (<see cref="Track"/> is that
/// tracker) or a mod's <see cref="Abilities.Impacts.Release(uint)"/> (<see cref="Track"/> null). The game frees it in
/// its next impact step. Since 0.2.0-dev.32.37.</summary>
public sealed class ImpactReleasedEvent : KilnEvent
{
    static ImpactReleasedEvent() => ImpactTracking.Ensure();
    internal ImpactReleasedEvent(ImpactInstanceInfo instance, ImpactTracker? track, ulong step)
    {
        Instance = instance;
        Track = track;
        Step = step;
    }

    /// <summary>The instance when Kiln ended it.</summary>
    public ImpactInstanceInfo Instance { get; }

    /// <summary>The tracker whose clean-up ended it; null for a <see cref="Abilities.Impacts.Release(uint)"/>.</summary>
    public ImpactTracker? Track { get; }

    /// <summary>The step it was ended in.</summary>
    public ulong Step { get; }
}

/// <summary>The server world's impact memory reached a mod's threshold (<see cref="Abilities.Impacts.WatchPressure"/>).
/// Posted once per crossing, in the Pre Kiln read it (every 12 steps, 0.2 s with players and 0.5 s on an empty server,
/// while a watch exists); the watch fires again after the
/// usage fell below its re-arm level. Since 0.2.0-dev.32.37.</summary>
public sealed class ImpactPoolPressureEvent : KilnEvent
{
    static ImpactPoolPressureEvent() => ImpactTracking.Ensure();
    internal ImpactPoolPressureEvent(ImpactPool pool, double threshold)
    {
        Pool = pool;
        Threshold = threshold;
    }

    /// <summary>The pool then.</summary>
    public ImpactPool Pool { get; }

    /// <summary>The threshold it reached, in percent.</summary>
    public double Threshold { get; }
}

/// <summary>Options of a track (<see cref="Abilities.Impacts.Track(Guid, ImpactTrackOptions?)"/>). Since 0.2.0-dev.32.37.</summary>
public sealed class ImpactTrackOptions
{
    /// <summary>True: Kiln ends this track's orphans whose impact entity is gone by itself, through the game's end path
    /// (the track's own clean-up, undone with the track). False (the default): Kiln only tells, the mod decides.</summary>
    public bool AutoRelease { get; init; }

    /// <summary>How long an instance must have been orphaned before <see cref="AutoRelease"/> ends it (0: as soon as
    /// Kiln sees it, within 250 ms). At most 24 hours.</summary>
    public TimeSpan AutoReleaseAfter { get; init; }
}

/// <summary>A mod's track of an impact program's or template's instances (<see cref="Abilities.Impacts.Track(Guid, ImpactTrackOptions?)"/>).
/// It belongs to the mod that made it and goes when that mod unloads, or on <see cref="Dispose"/>. Tick thread.
/// Since 0.2.0-dev.32.37.</summary>
public sealed class ImpactTracker : IDisposable
{
    internal ulong Handle;
    internal readonly ModContext? Mod;
    internal readonly uint KeyProgram;

    internal ImpactTracker(Guid key, ImpactTrackOptions options, ulong handle, ModContext? mod)
    {
        Key = key;
        KeyProgram = AbilitiesNative.Fnv(key.ToByteArray());
        AutoRelease = options.AutoRelease;
        AutoReleaseAfter = options.AutoReleaseAfter;
        Handle = handle;
        Mod = mod;
    }

    /// <summary>The program's or template's GUID the track covers.</summary>
    public Guid Key { get; }

    /// <summary>Kiln ends this track's orphans whose impact entity is gone by itself.</summary>
    public bool AutoRelease { get; }

    /// <summary>After how long.</summary>
    public TimeSpan AutoReleaseAfter { get; }

    /// <summary>False once disposed (or once its mod unloaded).</summary>
    public bool Active => Handle != 0;

    /// <summary>The name of what it tracks, never null or empty: the template's name, a name Kiln ships for the program,
    /// else one made from the GUID ("Impact 0c3a7176").</summary>
    public string DisplayName =>
        Spawn.Available && Spawn.Template(Key) is { } t ? t.DisplayName
        : ImpactNames.Known.TryGetValue(Key, out var n) ? n
        : $"Impact {Key.ToString("N")[..8]}";

    /// <summary>One of its instances was seen orphaned (<see cref="ImpactOrphanedEvent"/>), in this mod's context.</summary>
    public event Action<ImpactOrphanedEvent>? Orphaned;

    /// <summary>Its clean-up ended one of its instances (<see cref="ImpactReleasedEvent"/>), in this mod's context.</summary>
    public event Action<ImpactReleasedEvent>? Released;

    /// <summary>Its live instances now (<see cref="Abilities.Impacts.Live(Guid)"/> of <see cref="Key"/>).</summary>
    [ServerOnly, TickThreadOnly, RequiresCapability("impact.pool")]
    public IReadOnlyList<ImpactInstanceInfo> Live() => Abilities.Impacts.Live(Key);

    /// <summary>Stops the track and its clean-up. Instances it ended stay ended.</summary>
    public void Dispose() => ImpactTracking.Remove(this);

    internal void RaiseOrphaned(ImpactOrphanedEvent e) => ImpactTracking.InMod(Mod, () => Orphaned?.Invoke(e), "Orphaned");
    internal void RaiseReleased(ImpactReleasedEvent e) => ImpactTracking.InMod(Mod, () => Released?.Invoke(e), "Released");

    /// <summary>"track Melee Hit (0c3a7176-...)", for logs.</summary>
    public override string ToString() => $"track {DisplayName} ({Key})";
}

/// <summary>A mod's watch of the impact pool's usage (<see cref="Abilities.Impacts.WatchPressure"/>). Goes with its
/// mod, or on <see cref="Dispose"/>. Since 0.2.0-dev.32.37.</summary>
public sealed class ImpactPressureWatch : IDisposable
{
    internal bool Armed = true;
    internal readonly ModContext? Mod;

    internal ImpactPressureWatch(double percent, double rearmBelow, ModContext? mod)
    {
        Percent = percent;
        RearmBelow = rearmBelow;
        Mod = mod;
    }

    /// <summary>The threshold, in percent of the pool's capacity.</summary>
    public double Percent { get; }

    /// <summary>The usage it must fall below before the watch fires again (0: it fires once).</summary>
    public double RearmBelow { get; }

    /// <summary>The pool reached <see cref="Percent"/> (also posted as <see cref="ImpactPoolPressureEvent"/>), in this
    /// mod's context.</summary>
    public event Action<ImpactPoolPressureEvent>? Crossed;

    internal void Raise(ImpactPoolPressureEvent e) => ImpactTracking.InMod(Mod, () => Crossed?.Invoke(e), "Crossed");

    /// <summary>Stops the watch.</summary>
    public void Dispose() => ImpactTracking.Remove(this);
}

public static unsafe partial class Abilities
{
    /// <summary>
    /// The server world's impact instances (since 0.2.0-dev.32.37, kiln#116): read them and the pool, track the
    /// instances of a program or a template, hear when one is orphaned (the game will never end it), and end one through
    /// the game's own end path. Server world only (a dedicated server or the host); tick thread.
    /// </summary>
    /// <remarks>Kiln ends nothing by itself here unless a mod asks: a mod's track can carry a clean-up rule
    /// (<see cref="AutoRelease"/>) that is the mod's and goes with it. Only orphans whose entity is gone are ever ended. kiln.json's <c>impacts.orphanCleanup</c> (off by
    /// default) is the server admin's switch for every orphan whose entity is gone, unchanged. Docs:
    /// docs/kiln/services/abilities.md "Impact instances".</remarks>
    public static class Impacts
    {
        /// <summary>The instance members work now: kiln.abilities has them, the build has the pool's and the end path's
        /// signatures, and a server world is running (Kiln has read its pool once). Callable from any thread, but it
        /// answers false everywhere except on the tick thread.</summary>
        [AnyThread]
        public static bool Available
        {
            get
            {
                var t = AbilitiesNative.V3(nameof(AbilitiesNative.TableV3.ImpactPool));
                if (t == null || !Game.IsTickThread) return false;
                var p = new AbilitiesNative.ImpactPoolRaw { Size = (uint)sizeof(AbilitiesNative.ImpactPoolRaw) };
                return t->ImpactPool(&p) == AbilitiesNative.Ok;
            }
        }

        /// <summary>The pool now; null when <see cref="Available"/> is false.</summary>
        [ServerOnly, TickThreadOnly]
        public static ImpactPool? Pool
        {
            get
            {
                Game.AssertTickThread();
                return ReadPool(out var p) ? ToPool(p) : null;
            }
        }

        internal static bool ReadPool(out AbilitiesNative.ImpactPoolRaw p)
        {
            p = new AbilitiesNative.ImpactPoolRaw { Size = (uint)sizeof(AbilitiesNative.ImpactPoolRaw) };
            var t = AbilitiesNative.V3(nameof(AbilitiesNative.TableV3.ImpactPool));
            if (t == null) return false;
            fixed (AbilitiesNative.ImpactPoolRaw* pp = &p) return t->ImpactPool(pp) == AbilitiesNative.Ok;
        }

        internal static ImpactPool ToPool(in AbilitiesNative.ImpactPoolRaw p) =>
            new((long)p.Live, (long)p.LivePeak, (long)p.UsedBytes, (long)p.PeakBytes, (long)p.CapacityBytes, (int)p.Tracks);

        /// <summary>Every live instance of the server world, in the pool's order. Each costs a few component reads and a
        /// template lookup: call it when needed, not every step.</summary>
        [ServerOnly, TickThreadOnly, RequiresCapability("impact.pool")]
        public static IReadOnlyList<ImpactInstanceInfo> Live() => List(0, Guid.Empty);

        /// <summary>The live instances of one program or template (its GUID).</summary>
        [ServerOnly, TickThreadOnly, RequiresCapability("impact.pool")]
        public static IReadOnlyList<ImpactInstanceInfo> Live(Guid programOrTemplate)
        {
            if (programOrTemplate == Guid.Empty) throw new ArgumentException("an empty GUID", nameof(programOrTemplate));
            var id = AbilitiesNative.Fnv(programOrTemplate.ToByteArray());
            var byProgram = List(id, Guid.Empty);
            if (byProgram.Count > 0) return byProgram;
            return List(0, programOrTemplate);  // a template: every instance, kept by its template
        }

        /// <summary>The orphaned instances now (<see cref="ImpactInstanceInfo.IsOrphaned"/>).</summary>
        [ServerOnly, TickThreadOnly, RequiresCapability("impact.pool")]
        public static IReadOnlyList<ImpactInstanceInfo> Orphaned() => Live().Where(i => i.IsOrphaned).ToList();

        private static List<ImpactInstanceInfo> List(uint program, Guid template)
        {
            Game.AssertTickThread();
            var t = Require(nameof(AbilitiesNative.TableV3.ImpactList), "impact.pool");
            var cap = ReadPool(out var p) ? (uint)Math.Min(p.Live + 64, 1u << 18) : 256u;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var buf = new AbilitiesNative.ImpactInstanceRaw[cap];
                for (var i = 0; i < buf.Length; i++) buf[i].Size = (uint)sizeof(AbilitiesNative.ImpactInstanceRaw);
                uint count;
                int rc;
                fixed (AbilitiesNative.ImpactInstanceRaw* b = buf) rc = t->ImpactList(program, b, cap, &count);
                Check(rc, "impact.pool", "Abilities.Impacts.Live");
                if (count > cap)
                {
                    cap = count + 64;
                    continue;
                }
                var list = new List<ImpactInstanceInfo>((int)count);
                for (var i = 0; i < count; i++)
                {
                    var info = new ImpactInstanceInfo(buf[i]);
                    if (template == Guid.Empty || info.Template == template) list.Add(info);
                }
                return list;
            }
            return [];
        }

        /// <summary>One live instance by id; null when there is none.</summary>
        [ServerOnly, TickThreadOnly, RequiresCapability("impact.pool")]
        public static ImpactInstanceInfo? Get(uint impactId)
        {
            Game.AssertTickThread();
            var t = Require(nameof(AbilitiesNative.TableV3.ImpactGet), "impact.pool");
            var r = new AbilitiesNative.ImpactInstanceRaw { Size = (uint)sizeof(AbilitiesNative.ImpactInstanceRaw) };
            var rc = impactId == 0 ? AbilitiesNative.NotFound : t->ImpactGet(impactId, &r);
            if (rc == AbilitiesNative.NotFound) return null;
            Check(rc, "impact.pool", "Abilities.Impacts.Get");
            return new ImpactInstanceInfo(r);
        }

        /// <summary>
        /// Ends one instance through the game's own end path, when nothing else would: an orphan whose impact entity is
        /// gone (<see cref="ImpactOrphanReason.EntityGone"/>) and that the game set up. Kiln makes the call the game's
        /// Impact destroy callback makes when an impact entity goes (impact/ScheduleEnd, with the callback's own check),
        /// outside the game's step, so the game's next impact step runs its shutdown code and frees its memory and its
        /// slot (<see cref="ImpactPool.Live"/> drops then). Never an instance whose entity, or an entity of its entity's
        /// id, lives (<see cref="ImpactReleaseResult.Owned"/>, <see cref="ImpactReleaseResult.EntityAlive"/>): end that
        /// entity instead, when it is yours.
        /// </summary>
        /// <remarks>Kiln checks the instance again (same id, program and entity, the entity still gone) right before the
        /// game's call. Its shutdown code runs as for any impact entity that goes (for the game's melee hit, 0c3a7176, a
        /// single HALT). Instances are server-only: players see nothing change. <see cref="ImpactReleasedEvent"/> follows
        /// when the call is made.</remarks>
        [ServerOnly, TickThreadOnly, RequiresCapability("impact.end")]
        public static ImpactReleaseResult Release(uint impactId)
        {
            Game.AssertTickThread();
            var t = Require(nameof(AbilitiesNative.TableV3.ImpactRelease), "impact.end");
            if (impactId == 0) return ImpactReleaseResult.NotFound;
            uint result = 0;
            var rc = t->ImpactRelease(Services.CallerOwner, impactId, &result);
            if (rc == AbilitiesNative.NotFound) return ImpactReleaseResult.NotFound;
            Check(rc, "impact.end", "Abilities.Impacts.Release");
            ImpactTracking.Ensure();  // its ImpactReleasedEvent
            return result <= 4 ? (ImpactReleaseResult)result : ImpactReleaseResult.NotFound;
        }

        /// <inheritdoc cref="Release(uint)"/>
        [ServerOnly, TickThreadOnly, RequiresCapability("impact.end")]
        public static ImpactReleaseResult Release(ImpactInstanceInfo instance)
        {
            ArgumentNullException.ThrowIfNull(instance);
            return Release(instance.ImpactId);
        }

        /// <summary>
        /// Tracks the instances of an impact program or an impact template (its GUID: the program GUID kiln.log names,
        /// or the entity template that runs it). Kiln records each new one in the step after its creation (its template,
        /// hierarchy and target while its entity lives) and finds those already live within the next Pre; it looks at
        /// them every 250 ms and posts <see cref="ImpactOrphanedEvent"/> (and <see cref="ImpactTracker.Orphaned"/>) the
        /// first time each is orphaned. With <see cref="ImpactTrackOptions.AutoRelease"/> Kiln also ends those whose
        /// entity is gone itself, for this track. The tracker is the calling mod's and goes when it unloads. Since 1.0, a
        /// call from a mod that has unloaded tracks nothing and answers a tracker that is not
        /// <see cref="ImpactTracker.Active"/>.
        /// </summary>
        /// <exception cref="InvalidOperationException">64 tracks are live already (every mod's).</exception>
        [ServerOnly, TickThreadOnly, RequiresCapability("impact.pool")]
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
        public static ImpactTracker Track(Guid programOrTemplate, ImpactTrackOptions? options = null) =>
            TrackFor("Abilities.Impacts.Track", Assembly.GetCallingAssembly(), programOrTemplate, options);

        private static ImpactTracker TrackFor(string api, Assembly calling, Guid programOrTemplate, ImpactTrackOptions? options)
        {
            if (programOrTemplate == Guid.Empty) throw new ArgumentException("an empty GUID", nameof(programOrTemplate));
            options ??= new ImpactTrackOptions();
            if (options.AutoReleaseAfter < TimeSpan.Zero || options.AutoReleaseAfter > TimeSpan.FromHours(24))
                throw new ArgumentOutOfRangeException(nameof(options), "AutoReleaseAfter: 0 to 24 hours");
            if (!ModContext.TryCallerOrRetired(api, calling, out var mod)) return new ImpactTracker(programOrTemplate, options, 0, null);
            Game.AssertTickThread();
            var t = Require(nameof(AbilitiesNative.TableV3.ImpactTrack), options.AutoRelease ? "impact.end" : "impact.pool");
            var raw = new AbilitiesNative.ImpactTrackRaw
            {
                Size = (uint)sizeof(AbilitiesNative.ImpactTrackRaw),
                Release = options.AutoRelease ? 1u << (int)ImpactOrphanReason.EntityGone : 0,
                Guid = programOrTemplate,
                ReleaseAfterMs = (uint)options.AutoReleaseAfter.TotalMilliseconds,
            };
            if (ModContext.LateCall(api, mod)) return new ImpactTracker(programOrTemplate, options, 0, null);
            ulong handle = 0;
            var rc = t->ImpactTrack(mod?.Owner ?? Services.CallerOwner, &raw, &handle);
            if (rc == AbilitiesNative.BufferTooSmall) throw new InvalidOperationException("Abilities.Impacts.Track: 64 tracks are live already");
            Check(rc, options.AutoRelease ? "impact.end" : "impact.pool", "Abilities.Impacts.Track");
            var tracker = new ImpactTracker(programOrTemplate, options, handle, mod);
            ImpactTracking.Add(tracker);
            return tracker;
        }

        /// <summary>Tracks a template by name (<see cref="Spawn.Lookup"/>).</summary>
        /// <exception cref="ArgumentException">No such template.</exception>
        [ServerOnly, TickThreadOnly, RequiresCapability("impact.pool")]
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
        public static ImpactTracker Track(string templateName, ImpactTrackOptions? options = null)
        {
            var calling = Assembly.GetCallingAssembly();
            ArgumentException.ThrowIfNullOrEmpty(templateName);
            var info = Spawn.Lookup(templateName) ?? throw new ArgumentException($"unknown template '{templateName}'", nameof(templateName));
            return TrackFor("Abilities.Impacts.Track", calling, info.Id, options);
        }

        /// <summary>A track whose clean-up ends its orphans whose impact entity is gone by itself, once they have been
        /// orphaned for <paramref name="after"/> (as <see cref="Release(uint)"/> would: never one whose entity lives):
        /// <c>Track(id, new() { AutoRelease = true, AutoReleaseAfter = after })</c>. The rule is the mod's: it goes when
        /// the tracker is disposed or the mod unloads.</summary>
        [ServerOnly, TickThreadOnly, RequiresCapability("impact.end")]
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
        public static ImpactTracker AutoRelease(Guid programOrTemplate, TimeSpan after = default) =>
            TrackFor("Abilities.Impacts.AutoRelease", Assembly.GetCallingAssembly(), programOrTemplate,
                new ImpactTrackOptions { AutoRelease = true, AutoReleaseAfter = after });

        /// <summary>Watches the pool's usage: <see cref="ImpactPoolPressureEvent"/> (and
        /// <see cref="ImpactPressureWatch.Crossed"/>) when it reaches <paramref name="percent"/> of the capacity, again
        /// after it fell below <paramref name="rearmBelow"/> (default: 5 points under the threshold, or half of a threshold
        /// of 5 % or less; 0: it fires once). Read every 12 steps (0.2 s with players, 0.5 s on an empty server) while a watch exists.
        /// The watch is the calling mod's. Since 1.0, a call from a mod that has unloaded watches nothing: the watch it
        /// answers never fires.</summary>
        [ServerOnly, TickThreadOnly, RequiresCapability("impact.pool")]
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
        public static ImpactPressureWatch WatchPressure(double percent, double? rearmBelow = null)
        {
            var calling = Assembly.GetCallingAssembly();
            if (!(percent > 0 && percent <= 100)) throw new ArgumentOutOfRangeException(nameof(percent), "above 0, at most 100");
            var below = rearmBelow ?? DefaultRearm(percent);
            if (!(below >= 0 && below <= percent)) throw new ArgumentOutOfRangeException(nameof(rearmBelow), "0 to the threshold");
            const string api = "Abilities.Impacts.WatchPressure";
            if (!ModContext.TryCallerOrRetired(api, calling, out var mod)) return new ImpactPressureWatch(percent, below, null);
            Game.AssertTickThread();
            Require(nameof(AbilitiesNative.TableV3.ImpactPool), "impact.pool");
            var w = new ImpactPressureWatch(percent, below, mod);
            if (ModContext.LateCall(api, mod)) return w;
            ImpactTracking.Add(w);
            return w;
        }

        // 5 points of hysteresis; a low threshold re-arms at half of it (percent - 5 would be 0 there: it would never re-arm)
        internal static double DefaultRearm(double percent) => percent > 5 ? percent - 5 : percent / 2;

        private static AbilitiesNative.TableV3* Require(string member, string row)
        {
            var t = AbilitiesNative.V3(member);
            if (t != null) return t;
            AbilitiesCaps.Ensure();
            throw ServiceCaps.Unavailable(row, $"Abilities.Impacts needs a native kiln.abilities with impact instances (0.2.0-dev.32.37 or later)");
        }

        private static void Check(int rc, string row, string api)
        {
            if (rc == AbilitiesNative.Ok) return;
            if (rc == AbilitiesNative.Unavailable)
                throw ServiceCaps.Unavailable(row, $"{api}: no server world's impact pool to read (a joined client, no world yet, " +
                                                   "this build lacks the pool's signatures, or kiln/control/impacts says off)");
            if (rc == AbilitiesNative.WrongThread) throw new InvalidOperationException($"{api}: not on the tick thread outside the game's step");
            throw new InvalidOperationException($"{api}: {AbilitiesNative.Describe(rc)}");
        }
    }
}

/// <summary>The managed side of the tracks: the notes drained in the service's tick (no allocation when there are none),
/// the trackers' and watches' callbacks run in their mods' context, and everything of a mod dropped when it retires.</summary>
internal static unsafe class ImpactTracking
{
    private static readonly List<ImpactTracker> Trackers = [];
    private static readonly List<ImpactPressureWatch> Watches = [];
    private static readonly HashSet<ModContext> Hooked = new(ReferenceEqualityComparer.Instance);
    private static readonly AbilitiesNative.ImpactNoteRaw[] Buf = new AbilitiesNative.ImpactNoteRaw[64];
    private static bool _ticking;
    private static ulong _nextPressureStep;
    // In steps, not time: how often a value the game's steps change is read. 0.2 s with players, 0.5 s on an empty server.
    internal const int PressureEverySteps = 12;

    internal static int TrackerCount => Trackers.Count;
    internal static int WatchCount => Watches.Count;

    public static void Ensure()
    {
        if (_ticking) return;
        _ticking = true;
        using var noModFlow = ModAttribution.WithoutModFlow();
        AbilitiesDispatch.Ensure();
        AbilitiesDispatch.Tick += OnTick;
    }

    public static void Add(ImpactTracker t)
    {
        Ensure();
        Trackers.Add(t);
        if (!Retire(t.Mod)) Remove(t);  // it unloaded between the call's check and here
    }

    public static void Add(ImpactPressureWatch w)
    {
        Ensure();
        if (Retire(w.Mod)) Watches.Add(w);
    }

    // False: the mod has unloaded, so nothing is to be kept for it.
    private static bool Retire(ModContext? mod)
    {
        if (mod is null) return true;
        if (Hooked.Contains(mod)) return !mod.Gone;
        if (!mod.TryOnRetiring(() =>
            {
                Hooked.Remove(mod);
                foreach (var t in Trackers.Where(x => ReferenceEquals(x.Mod, mod)).ToList()) Remove(t);
                foreach (var w in Watches.Where(x => ReferenceEquals(x.Mod, mod)).ToList()) Remove(w);
            }))
            return false;
        Hooked.Add(mod);
        return true;
    }

    public static void Remove(ImpactTracker t)
    {
        if (!Trackers.Remove(t) || t.Handle == 0) return;
        var h = t.Handle;
        t.Handle = 0;
        var tab = AbilitiesNative.V3(nameof(AbilitiesNative.TableV3.ImpactUntrack));
        if (tab != null && Game.IsTickThread) tab->ImpactUntrack(h);
        else lock (PendingUntrack) PendingUntrack.Add(h);
    }

    public static void Remove(ImpactPressureWatch w) => Watches.Remove(w);

    private static readonly List<ulong> PendingUntrack = [];

    // A tracker's or watch's handler, in its mod's context; a throw is the mod's (logged), never the service's.
    internal static void InMod(ModContext? mod, Action a, string what)
    {
        if (mod is { Alive: false }) return;
        using var admission = ModAttribution.Admit(mod);
        if (admission.Refused) return;
        var outer = ModAttribution.Capture();
        try
        {
            outer.SwitchTo(mod);
            a();
        }
        catch (Exception e)
        {
            if (mod is not null) mod.Log.Error(e, $"impact tracker {what} handler threw");
            else ModLog.Error($"abilities: impact tracker {what} handler threw: {e}");
        }
        finally
        {
            outer.Restore();
        }
    }

    private static void OnTick(ulong step)
    {
        var t = AbilitiesNative.V3(nameof(AbilitiesNative.TableV3.ImpactNotes));
        if (t == null) return;
        if (PendingUntrack.Count > 0)
            lock (PendingUntrack)
            {
                foreach (var h in PendingUntrack) t->ImpactUntrack(h);
                PendingUntrack.Clear();
            }
        Drain(t);
        if (Watches.Count > 0) Pressure(step);
    }

    private static void Drain(AbilitiesNative.TableV3* t)
    {
        for (var round = 0; round < 32; round++)
        {
            for (var i = 0; i < Buf.Length; i++) Buf[i].Size = (uint)sizeof(AbilitiesNative.ImpactNoteRaw);
            uint n = 0;
            fixed (AbilitiesNative.ImpactNoteRaw* b = Buf)
                if (t->ImpactNotes(b, (uint)Buf.Length, &n) != AbilitiesNative.Ok) return;
            for (var i = 0; i < n; i++) Deliver(in Buf[i]);
            if (n < Buf.Length) return;
        }
    }

    private static void Deliver(in AbilitiesNative.ImpactNoteRaw note)
    {
        var info = new ImpactInstanceInfo(note.Instance);
        if (note.Kind == AbilitiesNative.NoteOrphaned)
        {
            var e = new ImpactOrphanedEvent(info, note.Step);
            foreach (var tr in Trackers.ToArray())
                if (tr.Active && info.Covers(tr.Key, tr.KeyProgram)) tr.RaiseOrphaned(e);
            if (Events.HasSubscribers<ImpactOrphanedEvent>()) Events.Post(e);
        }
        else if (note.Kind == AbilitiesNative.NoteReleased)
        {
            var track = note.Track;
            var by = track != 0 ? Trackers.FirstOrDefault(x => x.Handle == track) : null;
            var e = new ImpactReleasedEvent(info, by, note.Step);
            by?.RaiseReleased(e);
            if (Events.HasSubscribers<ImpactReleasedEvent>()) Events.Post(e);
        }
    }

    private static void Pressure(ulong step)
    {
        if (step < _nextPressureStep) return;
        _nextPressureStep = step + PressureEverySteps;
        if (!Abilities.Impacts.ReadPool(out var p) || p.CapacityBytes == 0) return;
        var pct = p.UsedBytes * 100.0 / p.CapacityBytes;
        ImpactPool? pool = null;
        foreach (var w in Watches.ToArray())
        {
            if (w.Armed && pct >= w.Percent)
            {
                w.Armed = false;
                pool ??= Abilities.Impacts.ToPool(p);
                var e = new ImpactPoolPressureEvent(pool, w.Percent);
                w.Raise(e);
                if (Events.HasSubscribers<ImpactPoolPressureEvent>()) Events.Post(e);
            }
            else if (!w.Armed && pct < w.RearmBelow)
            {
                w.Armed = true;
            }
        }
    }

    // tests: a fresh state per harness
    internal static void Reset()
    {
        Trackers.Clear();
        Watches.Clear();
        Hooked.Clear();
        lock (PendingUntrack) PendingUntrack.Clear();
        _nextPressureStep = 0;
    }
}
