// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace Kiln;

/// <summary>
/// One tick for Kiln's own services (not a mod): event pumps (players joined, day started), the config and
/// permission file watchers, the console folder and <see cref="Events.Enqueue"/>'s queue. Handlers run on the tick
/// thread at the start of a step, as Kiln (no current mod), each under its own exception guard.
/// </summary>
/// <remarks>
/// Kiln.Host does not drive it yet, so it rides on the Pre tick of one loaded mod (the first mod that registered;
/// when that mod unloads it moves to another). Its time then shows in that mod's tick statistics. Once the host calls
/// <see cref="Run"/> itself (setting <see cref="HostDriven"/>), the ride ends. Without any loaded mod nothing runs;
/// nothing needs to then (no handler, no config).
/// </remarks>
internal static class ServiceTick
{
    private sealed class Entry(string name, TickHandler handler)
    {
        public readonly string Name = name;
        public readonly TickHandler Handler = handler;
        public readonly PreTiming.Label Label = new(name);  // its time in the host's Pre (PreTiming)
        public int Faults;
        public bool Active = true;
    }

    private sealed class Registration(Entry entry) : IDisposable
    {
        public void Dispose() => Remove(entry);
    }

    /// <summary>Assemblies (in kiln/host) whose startup type is started at the first service tick, so their file
    /// watchers run and their capability rows are reported even when no mod touched them (the console folder lives in
    /// Kiln.Chat; a service's rows: docs/kiln/services/README.md, "Managed rules").</summary>
    internal static readonly (string Assembly, string Type)[] AutoStart =
        [("Kiln.Chat", "Kiln.ConsoleControl"), ("Kiln.Content", "Kiln.Content"),
         ("Kiln.Network", "Kiln.NetworkStartup"), ("Kiln.Ui", "Kiln.UiStartup"), ("Kiln.Skills", "Kiln.SkillsStartup"),
         ("Kiln.Audio", "Kiln.AudioStartup"), ("Kiln.Quests", "Kiln.QuestsStartup"), ("Kiln.Vfx", "Kiln.VfxStartup"),
         ("Kiln.Rules", "Kiln.RulesStartup"), ("Kiln.DevTools", "Kiln.DevToolsStartup"),
         ("Kiln.Spawn", "Kiln.SpawnStartup"), ("Kiln.Items", "Kiln.ItemsStartup"),
         ("Kiln.Players", "Kiln.PlayersStartup"),
         ("Kiln.Saves", "Kiln.ServerCharacterStartup"),
         // dev.27: services with capability rows of their own, which must be there from the first tick, not from the
         // service's first use (a service that only lowers the sigdb features of its missing table is not here: the
         // core's kiln.<service> row says so from the start, and every assembly loaded here costs every start)
         ("Kiln.Assets", "Kiln.AssetsStartup"), ("Kiln.Settings", "Kiln.SettingsStartup"),
         ("Kiln.Gameplay", "Kiln.GameplayStartup"), ("Kiln.Combat", "Kiln.CombatStartup"),
         ("Kiln.Abilities", "Kiln.AbilitiesStartup"), ("Kiln.Time", "Kiln.TimeStartup"),
         // dev.28: the libraries its packages add, reserved here once so that no two packages edit this list. An
         // entry whose assembly or type is not there is skipped (StartServices), so a library that has not landed
         // costs nothing; its package names its startup type Kiln.<Library>Startup. A line whose library did not
         // ship is removed at the wave's end.
         ("Kiln.Queries", "Kiln.QueriesStartup"),
         ("Kiln.Camera", "Kiln.CameraStartup"),
         ("Kiln.Markers", "Kiln.MarkersStartup"),
         ("Kiln.ModValues", "Kiln.ModValuesStartup"),
         ("Kiln.Replication", "Kiln.ReplicationStartup"),
         ("Kiln.Mounts", "Kiln.MountsStartup"),
         ("Kiln.Pets", "Kiln.PetsStartup"),
         ("Kiln.Taming", "Kiln.TamingStartup"),  // dev.32 TAME
         ("Kiln.Terrain", "Kiln.TerrainStartup"),
         ("Kiln.ClientOptions", "Kiln.ClientOptionsStartup"),
         ("Kiln.CreatureControl", "Kiln.CreatureControlStartup"),  // 19d-creature-control (not in the reserved set)
         ("Kiln.SlotUi", "Kiln.SlotUiStartup"),
         ("Kiln.World", "Kiln.WorldStartup"),
         // 0.2.0-dev.29.17 (GitHub #68): the channel kiln:craftstock only, before anyone joins; not Kiln.Blocks' data tick
         ("Kiln.Blocks", "Kiln.CraftStockStartup"),
         // A peer joining an existing world needs the status aura channel before the local mod definitions are ready.
         ("Kiln.Blocks", "Kiln.StatusAuraStartup"),
         // 0.2.0-dev.29.19 (the equipment wave, P7): per-instance gear values kept through loads, written again after each
         ("Kiln.Blocks", "Kiln.GearKeepStartup"),
         // 0.2.0-dev.30.3: client.building_input where only Kiln.Client can say why it is off (an older kiln.client, no core)
         ("Kiln.Client", "Kiln.ClientStartup"),
         // 0.2.0-dev.31 (16a): station menus' runtime, so that "the mods' menus are declared" comes also without any menu
         ("Kiln.Blocks", "Kiln.StationMenuStartup"),
         // dev.31 (09 S5): kiln:ui-command, the receiver of joined players' UI commands, also with no UI block mod
         ("Kiln.Blocks", "Kiln.UiCommandStartup"),
         // 0.2.0-dev.31.33 (B1 pairing): kiln:server-ui, server windows, there before anyone joins (a client lists it in its hello)
         ("Kiln.Blocks", "Kiln.ServerUiStartup"),
         // dev.31 (npc-speech, Marshall/Ryrin's request): the channel kiln:npcspeech, there before anyone joins
         ("Kiln.Blocks", "Kiln.NpcSpeechStartup"),
         // 0.2.0-dev.32.16 (Shaper K12): bases.members and bases.may_build there before any mod asks
         ("Kiln.Blocks", "Kiln.BaseMembersStartup"),
         // 0.2.0-dev.32.37: the base members file's read on the pool (an EarlyStart too: there it runs, here it is done)
         ("Kiln.Blocks", "Kiln.BaseMembersWarm"),
         // 0.2.0-dev.31.33 (Living Legends): the channel kiln:notice, there before anyone joins
         ("Kiln.Blocks", "Kiln.NoticeStartup"),
         // 0.2.0-dev.32.3 (Living Legends, PR #47 review): the game's places read off the tick thread as soon as a world is there
         ("Kiln.Blocks", "Kiln.PlacesStartup"),
         // 0.2.0-dev.32.16 (Shaper K7): loot chests' records taken up as soon as kiln.saves runs, whichever mod started it
         ("Kiln.Blocks", "Kiln.LootChestsStartup"),
         // 0.2.0-dev.32.17 (stations, Jace #14d): station buttons refused by zones / objects denying Station, with no station mod
         ("Kiln.Blocks", "Kiln.StationGuardStartup"),
         // dev.32 (MAP, GitHub issue 154): the channel kiln:map (map actions) before anyone joins, and Kiln.Map's rows
         ("Kiln.Map", "Kiln.MapStartup"),
         // 0.2.0-dev.32.3 (Living Legends #52): villagers.combat from the start, kept in step (its other rows wait for a use)
         ("Kiln.Creatures", "Kiln.VillagerCombatStartup"),
         // 0.2.0-dev.32.37 (kiln#257): animals.read/animals.write from the start, and the tick of Animals' events and AutoRepair
         ("Kiln.Creatures", "Kiln.AnimalsStartup"),
         // 0.2.0-dev.32.16: Kiln.Build's transaction and job rows from the start (Shaper K2), and /build in every Kiln world
         // for hosts and admins without a mod asking for it (owner 12-03); its other rows still start at its first use
         ("Kiln.Build", "Kiln.BuildStartup"),
         // 0.2.0-dev.32.30: Kiln.Visuals' kiln:visuals v1 channel before anyone joins, and its capability rows from startup
         ("Kiln.Visuals", "Kiln.VisualsStartup")];

    /// <summary>Of <see cref="AutoStart"/>, the services the host starts right before the mods load (their OnLoad runs
    /// before the first service tick): rows a mod reads in OnLoad and that depend on no mod. Kiln.World's
    /// <c>world.transform_scale</c> and <c>world.tracked_writes</c> (0.2.0-dev.28 fix round); Kiln.Abilities'
    /// <c>abilities.natives.sync</c> and <c>abilities.natives.attach</c> (0.2.0-dev.29: RegisterSync and Attach are accepted
    /// in OnLoad, so their rows say so there). Started again at the first tick with the rest, which does nothing for a type
    /// whose start already ran.</summary>
    /// 0.2.0-dev.32.37 (HTR): Kiln.Blocks' base members file, read on the pool from here (Kiln.BaseMembersWarm), not at
    /// the first service tick on the tick thread; it reports no rows.
    internal static readonly (string Assembly, string Type)[] EarlyStart =
        [("Kiln.World", "Kiln.WorldStartup"), ("Kiln.Abilities", "Kiln.AbilitiesStartup"), ("Kiln.Blocks", "Kiln.BaseMembersWarm")];

    private static readonly object Lock = new();
    // Kiln's own parts of the run, timed like the handlers (PreTiming); queued events are timed one by one (Events.DrainQueued)
    private static readonly PreTiming.Label NoticesLabel = new("kiln change events"),
        CapRowsLabel = new("kiln capability rows"), LinksLabel = new("kiln event links");
    private static Entry[] _entries = [];
    private static readonly List<ModContext> Candidates = new();
    private static ModContext? _rider;
    private static readonly TickHandler Driver = static (in TickInfo t) => RunFromMod(in t);
    private static ulong _lastStep;
    private static bool _started;
    private static bool _hostDriven;

    /// <summary>The step of the last run (0 before the first).</summary>
    public static ulong Step => _lastStep;

    /// <summary>Changes when <see cref="Reset"/> dropped every handler (tests): a handler added once and kept adds itself
    /// again when it sees another value.</summary>
    internal static int Generation => Volatile.Read(ref _generation);

    private static int _generation;

    /// <summary>True while the first service tick starts the <see cref="AutoStart"/> services (tick thread). That start
    /// is for a service's rows, not a use: a service whose first use does more (Kiln.Gameplay's event listener) leaves
    /// that for a mod's first use.</summary>
    internal static bool StartingServices { get; private set; }

    /// <summary>Whether autostart runs (tests turn it off).</summary>
    internal static bool AutoStartEnabled { get; set; } = true;

    /// <summary>Set by Kiln.Host when it calls <see cref="Run"/> every step itself: Kiln stops riding a mod's tick.</summary>
    internal static bool HostDriven
    {
        get => _hostDriven;
        set
        {
            lock (Lock)
            {
                _hostDriven = value;
                if (value) Detach();
                else Rehome();
            }
        }
    }

    /// <summary>Adds a handler that runs every step (filter with <c>tick.Step % n</c> for less). Any thread.</summary>
    public static IDisposable Add(string name, TickHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var e = new Entry(name, handler);
        lock (Lock) _entries = [.. _entries, e];
        return new Registration(e);
    }

    private static void Remove(Entry e)
    {
        lock (Lock)
        {
            e.Active = false;
            _entries = _entries.Where(x => !ReferenceEquals(x, e)).ToArray();
        }
    }

    /// <summary>A mod registered (Events.Register): it may carry the service tick.</summary>
    internal static void Offer(ModContext context)
    {
        lock (Lock)
        {
            if (!context.Alive || Candidates.Contains(context)) return;
            Candidates.Add(context);
            context.Retiring += () => Retired(context);
            if (_rider is null && !_hostDriven) Attach(context);
        }
    }

    private static void Retired(ModContext context)
    {
        lock (Lock)
        {
            Candidates.Remove(context);
            if (!ReferenceEquals(_rider, context)) return;
            Detach();
            if (!_hostDriven) Rehome();
        }
    }

    private static void Attach(ModContext context)
    {
        _rider = context;
        context.Tick.Pre += Driver;
    }

    private static void Detach()
    {
        if (_rider is null) return;
        _rider.Tick.Pre -= Driver;
        _rider = null;
    }

    private static void Rehome()
    {
        if (_rider is not null) return;
        var next = Candidates.FirstOrDefault(c => c.Alive);
        if (next is not null) Attach(next);
    }

    private static void RunFromMod(in TickInfo tick)
    {
        if (_hostDriven) return;
        Run(in tick);
    }

    /// <summary>Runs every handler once for this step (a second call in the same step does nothing). Tick thread. Each
    /// handler, each queued event and Kiln's own parts are timed (<see cref="PreTiming"/>: a call over 250 ms is logged
    /// once per session by its name).</summary>
    internal static void Run(in TickInfo tick)
    {
        if (tick.Step == _lastStep && _lastStep != 0) return;
        _lastStep = tick.Step;
        var previousMod = ModAttribution.Capture();
        previousMod.SwitchTo(null, null);
        try
        {
            if (!_started)
            {
                _started = true;
                if (AutoStartEnabled) StartServices();  // loading, once: not timed (as the mods' load is not)
            }
            var t = PreTiming.Now();
            // event links a game client's mods subscribed off the server world's thread (OnLoad in the main menu) go in
            // at the server world's first step, before any handler of this step runs (ServerWorldLinks)
            if (ServerWorldLinks.Waiting != 0)
            {
                ServerWorldLinks.Run();
                t = PreTiming.Lap(LinksLabel, t);
            }
            // change events that waited for this step go out first, so whatever the rest of the step writes during a
            // dispatch waits for the next one, whatever order the handlers were added in
            ChangeNoticeQueue.FlushAll();
            t = PreTiming.Lap(NoticesLabel, t);
            try
            {
                ServiceCapRows.Tick(in tick);  // a replaced registry binding, a table published late
            }
            catch (Exception e)
            {
                Backend.Current.Log(0, LogLevel.Warn, $"kiln: capability rows could not be kept in step: {e.Message}");
            }
            t = PreTiming.Lap(CapRowsLabel, t);
            var entries = Volatile.Read(ref _entries);
            if (Events.Diagnostics.Queued > 0)
            {
                Events.DrainQueued();
                if (entries.Length > 0) t = PreTiming.Now();
            }
            for (var i = 0; i < entries.Length; i++)
            {
                var e = entries[i];
                if (!e.Active) continue;
                PreTiming.Enter(e.Label, t);  // named while it runs (Kiln.Host's hosted-world line: a held step is no pause menu)
                try
                {
                    e.Handler(in tick);
                }
                catch (Exception ex)
                {
                    e.Faults++;
                    if (e.Faults <= 5 || e.Faults % 1000 == 0)
                        Backend.Current.Log(0, LogLevel.Error, $"kiln service tick '{e.Name}' threw ({e.Faults}x): {ex}");
                }
                finally
                {
                    PreTiming.Leave();
                }
                t = PreTiming.Lap(e.Label, t);
            }
        }
        finally
        {
            previousMod.Restore();
        }
    }

    /// <summary>Test hook.</summary>
    internal static void Reset()
    {
        lock (Lock)
        {
            Detach();
            Candidates.Clear();
            _entries = [];
            _lastStep = 0;
            _started = false;
            _hostDriven = false;
            _generation++;
        }
        ChangeNoticeQueue.ResetAll();
        ServerWorldLinks.Reset();
    }

    private static void StartServices()
    {
        StartingServices = true;
        try
        {
            StartAutoServices();
        }
        finally
        {
            StartingServices = false;
        }
    }

    /// <summary>The host, right before it loads the mods (tick thread): starts <see cref="EarlyStart"/>, so their rows are
    /// decided when a mod's OnLoad asks. Nothing with autostart off (tests that keep the registry to themselves).</summary>
    internal static void StartEarlyServices()
    {
        if (!AutoStartEnabled) return;
        var previousMod = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try
        {
            Start(EarlyStart);
        }
        finally
        {
            ModContext.CurrentMod = previousMod;
        }
    }

    private static void StartAutoServices() => Start(AutoStart);

    private static void Start((string Assembly, string Type)[] list)
    {
        var self = typeof(ServiceTick).Assembly;
        var alc = AssemblyLoadContext.GetLoadContext(self) ?? AssemblyLoadContext.Default;
        var dir = Path.GetDirectoryName(self.Location) ?? "";
        foreach (var (name, typeName) in list)
        {
            try
            {
                var asm = alc.Assemblies.FirstOrDefault(a => a.GetName().Name == name);
                if (asm is null)
                {
                    var file = Path.Combine(dir, name + ".dll");
                    if (dir.Length == 0 || !File.Exists(file)) continue;
                    try
                    {
                        asm = alc.LoadFromAssemblyName(new AssemblyName(name));
                    }
                    catch (FileNotFoundException)
                    {
                        asm = alc.LoadFromAssemblyPath(file);
                    }
                }
                var type = asm.GetType(typeName, throwOnError: false);
                if (type is not null) RuntimeHelpers.RunClassConstructor(type.TypeHandle);
            }
            catch (Exception e)
            {
                Backend.Current.Log(0, LogLevel.Warn, $"kiln: could not start {name}: {e.InnerException?.Message ?? e.Message}");
            }
        }
    }
}
