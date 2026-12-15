// SPDX-License-Identifier: MIT
namespace Kiln.TestKit;

/// <summary>Which game process a <see cref="KilnHarness"/> stands for, for its mods' Kiln tasks (#82).</summary>
public enum HarnessSide
{
    /// <summary>A dedicated server: one server world, on the harness's tick thread (the default).</summary>
    DedicatedServer = 0,

    /// <summary>A client that hosts the world: the server world on the harness's tick thread, the client world on a game
    /// main thread of its own (<see cref="KilnHarness.OnMainThread"/>), stepped after the server world in each step.</summary>
    HostingClient = 1,

    /// <summary>A client joined to someone else's server: no server world; the client world steps on the harness's tick
    /// thread, which is the game's main thread and drives the mods.</summary>
    JoinedClient = 2,
}

/// <summary>Settings of one <see cref="KilnHarness"/>.</summary>
public sealed class KilnHarnessOptions
{
    /// <summary>Which game process the harness stands for, for the mods' Kiln tasks: where their hops can go (the server
    /// world, the client world) and on which thread (#82). The other fakes are the same on every side.</summary>
    public HarnessSide Side { get; init; } = HarnessSide.DedicatedServer;

    /// <summary>Admit experimental local query, rule and notification contracts. The harness
    /// waits for its fake world to load. This does not enable physical mappings or mutations.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX036")]
    public bool CommunityLibraries { get; init; }

    // Internal integration tests retain the prerelease negative controls.
    internal bool FixtureLibraries { get; init; }

    // Exclusive to the fixture that supplies a real Blocks application ledger
    // and drives its fake content-ready passes. The stock harness lacks that service.
    internal bool CommunityBlockQueries { get; init; }

    /// <summary>A harness call during which a mod faulted throws <see cref="ModFaultException"/> (default). Off for tests
    /// of the fault policy itself (five faults disable a mod, <see cref="ModDisabledEvent"/>).</summary>
    public bool ThrowOnModFault { get; init; } = true;

    /// <summary>False (default): like a server without the game-log mirror, <see cref="ServerStartedEvent"/> fires at the
    /// first step (source <c>first-step</c>). True: like a server with the mirror, the server stays in
    /// <see cref="ServerPhase.Starting"/> until the game's "world running" line arrives
    /// (<see cref="KilnHarness.ReportWorldRunning"/>, source <c>game-log</c>), or after 2450 steps (source
    /// <c>timeout</c>), so a test can step between starting and started.</summary>
    public bool WaitForWorldRunning { get; init; }

    /// <summary>Wall-clock milliseconds one step stands for (<see cref="TickInfo.WallDeltaMs"/>); 40.8 is a dedicated
    /// server's 24.5 steps a second. The game clock advances by the same time in 60 Hz units (2 or 3 a step at 40.8).</summary>
    public double WallDeltaMs { get; init; } = 40.8;

    /// <summary>Faults within <see cref="FaultWindowSeconds"/> that disable a mod (kiln.json <c>mods.fault_limit</c>).</summary>
    public int FaultLimit { get; init; } = 5;

    /// <summary>The fault window in seconds of the harness's virtual time (steps × <see cref="WallDeltaMs"/>); 0: ever.</summary>
    public double FaultWindowSeconds { get; init; } = 60;

    /// <summary>Crash reports (a mod disabled by the fault policy) are written to <c>kiln/crash-reports</c> in the temp folder.</summary>
    public bool CrashReports { get; init; } = true;

    /// <summary>The timeout of one mod's <c>[KilnTest]</c> run (kiln.json <c>mods.test_timeout_s</c>).</summary>
    public TimeSpan TestTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long an ordinary harness call (including Step, Unload and Reload) may block its tick thread before
    /// the watchdog stops it and abandons the harness. Default 30 s. A running KilnTest uses its own timeout instead.</summary>
    public TimeSpan CallTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long Dispose may spend stopping the server before the watchdog stops the blocked callback and
    /// abandons the harness. Default 30 s, like the game's bounded server stop.</summary>
    public TimeSpan StopTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a new harness waits for the one still alive in this process (harnesses run one at a time: Kiln's
    /// state is process-wide). Then the constructor throws.</summary>
    public TimeSpan WaitForOtherHarness { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Keep the temp server folder after <see cref="KilnHarness.Dispose"/> (also: environment
    /// <c>KILN_TESTKIT_KEEP=1</c>).</summary>
    public bool KeepFolder { get; init; }

    /// <summary>Where the temp server folder is made; default the system's temp folder.</summary>
    public string? TempDirectory { get; init; }

    /// <summary>Run in an isolated test folder instead of a new temp one, e.g. the folder of an earlier harness that kept
    /// it (<see cref="KeepFolder"/>, <see cref="KilnHarness.ServerDirectory"/>): its world, saved mod data and configs are
    /// read as a restarted server reads them. Never point this at a real game/server folder. A nonempty folder without
    /// the kit's <c>savegame/kiln-testkit-world.json</c> marker is refused before anything is written or removed.
    /// Its <c>kiln/mods</c> starts empty (load the mods again); the folder is never removed by the harness.</summary>
    public string? ServerDirectory { get; init; }

    /// <summary>The id of the world the server runs (<see cref="KilnHarness.World"/>); default the world the server folder
    /// ran last, or a new one. Another id in the same folder is another world, with its own saves and mod data.</summary>
    public Guid? WorldId { get; init; }

    /// <summary>Gets every captured log line as it is written (any thread), e.g. to show it in a test's output.</summary>
    public Action<LogLine>? LogSink { get; init; }
}
