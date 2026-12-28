// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>
/// Base class of a Kiln mod. Kiln creates one instance per load, in the mod's own collectible load context; a hot
/// reload unloads that context and creates a fresh instance from the files on disk.
/// </summary>
/// <remarks>
/// On a dedicated server, <see cref="OnLoad"/> and <see cref="OnUnload"/> run on the server tick thread.
/// A game client normally loads client and both-side mods on the main menu's UI thread, before a world exists.
/// When hosting starts, enabled server-only mods load on the first server step. Client mods can stay loaded
/// across world changes. Use server tick callbacks for work that needs a live server world.
/// Kiln removes everything the mod registers through its <see cref="Context"/> on unload (tick handlers,
/// game-log handlers, scheduled work, IMC handlers and event subscriptions). A mod only has to release what
/// it created itself (threads, files, sockets).
/// Mods load in dependency order (see <c>docs/kiln/modding/manifest.md</c>): when <see cref="OnLoad"/> runs, every
/// required dependency has finished its own <c>OnLoad</c>. <see cref="ModsLoadedEvent"/> follows once all mods are in.
/// </remarks>
/// <example><code>
/// public sealed class Greeter : Mod
/// {
///     public override void OnLoad()
///     {
///         Players.JoinedOrPresent += p =&gt; Chat.Tell(p.Entity, $"Welcome, {p.Name}!");
///         Commands.Register("hello", ctx =&gt; ctx.Reply("Hello!"), description: "Says hello");
///     }
/// }
/// </code></example>
public abstract class Mod
{
    /// <summary>The mod's view of Kiln. Set before <see cref="OnLoad"/>.</summary>
    public ModContext Context { get; internal set; } = null!;

    /// <summary>Shortcut for <c>Context.Log</c>.</summary>
    protected Logger Log => Context.Log;

    /// <summary>A text of the mod, in the game's language (<see cref="Game.Language"/>): <c>Text("shop.buy")</c>,
    /// <c>Text("shop.price", 12)</c> for <c>{0}</c>, <c>Text("welcome", new { name = "Ada" })</c> for <c>{name}</c>. The
    /// strings are the mod's <c>locales/&lt;language&gt;.json</c> files; a language without the key uses its main variety and
    /// then English, and a key no file has comes back as the key. Shortcut for <c>Context.Locale.Get</c>. Any thread.</summary>
    protected string Text(string key, params object?[] args) => Context.Locale.Get(key, args);

    /// <summary>Like <see cref="Text"/> in another language (e.g. one a player chose in your own settings).</summary>
    protected string TextIn(string language, string key, params object?[] args) => Context.Locale.GetIn(language, key, args);

    private Dictionary<(Type, string?), ConfigFile>? _worldConfigs;

    /// <summary>The mod's settings for the world that is open: <c>WorldConfig&lt;MySettings&gt;().Value.Difficulty</c>.
    /// Registers them on the first call (see <see cref="Config.RegisterWorld{T}"/>) and gives the same object afterwards. Tick
    /// thread.</summary>
    /// <param name="name">For a second per-world config of the mod.</param>
    [TickThreadOnly]
    protected WorldConfig<T> WorldConfig<T>(string? name = null) where T : class, new()
    {
        if (RegistryContext.Current is { } registry) return Config.RegistryWorldInput<T>(registry, name, Context);  // this mod's own settings, in whichever frame runs
        Game.AssertTickThread();
        if (!Context.Alive) throw new InvalidOperationException("the mod is unloading");
        _worldConfigs ??= new();
        if (_worldConfigs.TryGetValue((typeof(T), name), out var have)) return (WorldConfig<T>)have;
        var previous = ModContext.CurrentMod;
        ModContext.CurrentMod = Context;
        try
        {
            var cfg = Config.RegisterWorld<T>(name);
            _worldConfigs[(typeof(T), name)] = cfg;
            return cfg;
        }
        finally
        {
            ModContext.CurrentMod = previous;
        }
    }

    /// <summary>Called once after the mod is loaded.</summary>
    public virtual void OnLoad() { }

    /// <summary>The mod's boot phase (its kiln.mod.json says <c>"boot": true</c> or <c>"required"</c>): called once per process, on the boot
    /// thread before the game is entered, on a separate instance that is unloaded right after; stage block definitions with Kiln.Blocks'
    /// <c>BootDefinitions.For(boot)</c>. No tick, world, player or live registry exists here; later instances get <see cref="OnLoad"/> only.</summary>
    [BootThreadOnly, RequiresCapability("mods.boot")]
    public virtual void OnBoot(BootContext boot) { }

    /// <summary>Authors registry edits at the declared points (default: GameStart). Called once per add/alter/final pass;
    /// use Kiln.Registry.Registries.For(context). GameStart uses a retained author instance, not the transient OnBoot owner.
    /// Only world-load or later frames may read per-world settings. The context expires when this call returns. A WorldLoad pass
    /// re-authored on request (Registries.Reauthor) runs on a worker thread of Kiln's, not the world's (0.2.0-dev.32).
    /// For a mod built for the Gate (kiln.mod.json <c>"gate": 1</c>, the SDK's default since 0.2.0-dev.32) the GameStart passes may
    /// not be called at all: when its code, files and configuration and every other input of the start are those of a start the
    /// registry kept a plan of, the edits they made then are taken again. Do per-start work that is not a registry edit (a field,
    /// a log line) in <see cref="OnLoad"/>.</summary>
    [RegistryThreadOnly]
    public virtual void OnRegistry(RegistryContext context) { }

    /// <summary>Called once per process right after the game's base <c>SkillTreeResource</c> (including changes from
    /// ShroudForge, EML, or other loaders) is readable and before Kiln builds the first world's skill tree, on both
    /// dedicated servers and clients across every start mode. Use <c>GameTree.For(context)</c> in <c>Kiln.Skills</c> to
    /// inspect the tree and set node positions and SKILLS page labels from code for nodes this mod's own
    /// <c>skills/*.json</c> does not edit. Runs on a transient instance; the context expires when this call returns.
    /// Since 1.0.</summary>
    public virtual void OnGameTree(GameTreeContext context) { }

    /// <summary>Called once before the mod is unloaded (server shutdown, reload, unload of a dependency, or disable).</summary>
    public virtual void OnUnload() { }
}

/// <summary>Identity and metadata of a loaded mod, from its <c>kiln.mod.json</c>.</summary>
/// <param name="Id">Unique id (<c>[a-z0-9][a-z0-9._-]*</c>, at most 64 characters).</param>
/// <param name="Name">Display name.</param>
/// <param name="Version">The mod's version (semantic versioning).</param>
/// <param name="Directory">The installed folder or <c>.kiln</c> filename. Read content through <see cref="ModContext.Files"/>, not paths beneath this value.</param>
public sealed record ModInfo(string Id, string Name, string Version, string Directory)
{
    /// <summary>Where the mod runs: <c>server</c> (default), <c>client</c> or <c>both</c>.</summary>
    public ModSide Side { get; init; } = ModSide.Server;

    /// <summary>The mod's description from <c>kiln.mod.json</c>; empty when it has none.</summary>
    public string Description { get; init; } = "";
    /// <summary>The mod's authors from <c>kiln.mod.json</c>.</summary>
    public IReadOnlyList<string> Authors { get; init; } = [];
    /// <summary>The license the manifest names; null when it names none.</summary>
    public string? License { get; init; }
    /// <summary>The web address the manifest names; null when it names none.</summary>
    public string? Url { get; init; }

    /// <summary>The Kiln API range the mod declared (<c>apiVersion</c>).</summary>
    public string ApiVersion { get; init; } = "";

    /// <summary>Declared dependencies (required and optional), in manifest order.</summary>
    public IReadOnlyList<ModDependency> Dependencies { get; init; } = [];

    /// <summary>Assemblies (file names) that dependent mods compile against and share at run time.</summary>
    public IReadOnlyList<string> Exports { get; init; } = [];

    /// <summary>Kiln features the mod requires (<see cref="Game.HasFeature"/>).</summary>
    public IReadOnlyList<string> Features { get; init; } = [];

    /// <summary>Legacy manifest metadata. API access is independent of this value.</summary>
    public bool Advanced { get; init; }

    /// <summary>The mod talks to Steam users directly: its kiln.mod.json says <c>"steamMessages": true</c>, so it may open
    /// its own Steam peer message leases (<c>SteamMessages.Open</c> in Kiln.Network refuses every other mod). Since
    /// 0.2.0-dev.30.3.</summary>
    public bool SteamMessages { get; init; }

    /// <summary>The full path of the icon the mod's <c>kiln.mod.json</c> names (<c>"icon"</c>, a PNG in the mod folder:
    /// 256 x 256 px, sRGB, the silhouette inside the middle 214 x 214 px); null when it names none or a path Kiln does not
    /// read (a warning in kiln.log says why). Whether the file is there and readable is not checked here: Kiln.Ui's
    /// <c>ModIcons</c> reads it and gives the default emblem of the mod's engine for a missing or unreadable file, as
    /// Kiln's menus and the launcher show it. Since 0.2.0-dev.32.2.</summary>
    public string? Icon { get; init; }

    /// <summary>The mod's notes per version from its <c>kiln.mod.json</c> <c>"changelog"</c>, newest first; empty when it has none or
    /// none Kiln can read (kiln.log says why). Kiln's main menu shows the new entries once after the mod updates, and the Mods page
    /// lists them all. Since 0.2.0-dev.32.28.</summary>
    public IReadOnlyList<ModChangelogEntry> Changelog { get; init; } = [];

    /// <summary>The mod this one holds the settings of (<c>"settingsFor"</c> in its <c>kiln.mod.json</c>), as Kiln.Host read
    /// it; the engine is empty for a declaration Kiln cannot read; null when the manifest has none. For Kiln's Mods page,
    /// which shows the two as one mod.</summary>
    internal (string Engine, string Id)? SettingsFor { get; init; }
}

/// <summary>One version's notes from the mod's <c>kiln.mod.json</c> <c>"changelog"</c>. Since 0.2.0-dev.32.28.</summary>
/// <param name="Version">The version, normalized (<c>1.2</c> is <c>1.2.0</c>).</param>
/// <param name="Date">The release day as written (<c>yyyy-MM-dd</c>); null when the entry has none.</param>
/// <param name="Notes">The notes as written, in order; plain text, one bullet each.</param>
public sealed record ModChangelogEntry(string Version, string? Date, IReadOnlyList<string> Notes);

/// <summary>Everything a mod gets from Kiln. One per loaded mod instance.</summary>
public sealed class ModContext
{
    internal ModContext(ModInfo info, Logger log, string dataDirectory)
    {
        Info = info;
        Log = log;
        DataDirectoryPath = dataDirectory;
        Files = new ModFiles(info.Directory, info.Name);
        Tick = new TickEvents();
        GameLog = new GameLogEvents();
        Scheduler = new Scheduler(this);
        Messages = new ModMessages(this);
        Tasks = new KilnTasks(this);
    }

    /// <summary>The mod's identity and metadata (its <c>kiln.mod.json</c>).</summary>
    public ModInfo Info { get; }
    /// <summary>The mod's logger: lines go to <c>kiln.log</c> tagged with the mod's id.</summary>
    public Logger Log { get; }

    /// <summary>Server-world tick events (up to 60 a second; about 24.5 on an empty dedicated server).</summary>
    public TickEvents Tick { get; }

    /// <summary>Lines of the game's own log, delivered on the tick thread.</summary>
    public GameLogEvents GameLog { get; }

    /// <summary>Run work on the tick thread from anywhere; await the next tick.</summary>
    public Scheduler Scheduler { get; }

    /// <summary>Inter-mod messages sent to this mod with <see cref="Mods.Send"/> (Forge's InterModComms).</summary>
    public ModMessages Messages { get; }

    private EmfLua? _emfLua;
    /// <summary>Publish versioned functions and hooks to local scripts in Kiln's bundled EMF Lua host.</summary>
    public EmfLua EmfLua => _emfLua ??= new(this);

    /// <summary>The mod's EMF Lua provider when it made one (<see cref="EmfLua"/> was read), else null: the static reads
    /// of every mod's exports (<see cref="Kiln.EmfLua.AllExports"/>) never make one.</summary>
    internal EmfLua? EmfLuaIfMade => Volatile.Read(ref _emfLua);

    /// <summary>Typed contracts with other mods in this process. Declare or bind members during <see cref="Mod.OnLoad"/>.</summary>
    public ModLibraries Libraries { get; internal set; } = ModLibraries.None;

    /// <summary>Run heavy work off the tick, on Kiln's own worker threads, attributed to this mod
    /// (<see cref="KilnTasks"/>).</summary>
    public KilnTasks Tasks { get; }

    /// <summary>Read-only mod-relative files, for folder and package installs alike.</summary>
    public ModFiles Files { get; internal set; }

    /// <summary>Per-mod persistent directory (<c>kiln/data/&lt;id&gt;</c>), created on first use: since 0.2.0-dev.33.35 the first
    /// read of this property makes the folder, and later reads only return the path. A folder that can't be made (a read-only
    /// disk) is one warning in the log and the path is still returned; writing there then fails. A read inside
    /// <see cref="Mod.OnBoot"/> makes nothing (create the folder there yourself). A mod that also runs on an older Kiln calls
    /// <c>Directory.CreateDirectory</c> before it writes.</summary>
    public string DataDirectory
    {
        get
        {
            if (!_dataDirectoryMade) MakeDataDirectory();
            return DataDirectoryPath;
        }
    }

    /// <summary><see cref="DataDirectory"/> without making the folder: what Kiln's own code reads, so a mod that keeps no
    /// files gets no empty folder.</summary>
    internal string DataDirectoryPath { get; }

    /// <summary>False in a boot author's context (Kiln.Host's RunBootAuthor): a read before the game is entered writes nothing
    /// into the game folder.</summary>
    internal bool MakesDataDirectory { get; set; } = true;

    private volatile bool _dataDirectoryMade;
    private readonly object _dataDirectoryGate = new();

    private void MakeDataDirectory()
    {
        if (!MakesDataDirectory) return;
        lock (_dataDirectoryGate)
        {
            if (_dataDirectoryMade) return;
            try
            {
                if (DataDirectoryPath.Length > 0) System.IO.Directory.CreateDirectory(DataDirectoryPath);
            }
            catch (Exception e)
            {
                Log.Warn($"{Info.Id}: its data folder {DataDirectoryPath} can't be made, writing there will fail: {e.Message}");
            }
            _dataDirectoryMade = true;  // after the folder is there: another thread's first read waits on the lock for it
        }
    }

    private ModLocale? _locale;

    /// <summary>The mod's strings from <c>locales/&lt;language&gt;.json</c> (see <see cref="Mod.Text"/>).</summary>
    public ModLocale Locale => _locale ??= ModLocale.Of(this);

    private volatile bool _alive = true;
    internal bool Alive => _alive;

    // Cleanup for a failed callback, including render and client handlers. The host's fault
    // counters and disable policy belong to its own tick thread.
    internal event Action<ModContext>? CallbackFaulted;
    internal void NotifyCallbackFault()
    {
        try { CallbackFaulted?.Invoke(this); }
        catch { /* Cleanup must not interrupt fault handling. */ }
    }

    /// <summary>The instance is no mod's runtime any more: it retired (<see cref="Retire"/> began, so <see cref="Alive"/> is
    /// false) or it is a boot author's context whose OnBoot returned (<see cref="BootEnded"/>). Code of such an instance that
    /// still runs (a thread, a timer or an await that outlived it) makes late calls: a service answers them with its "did
    /// nothing" value (see <see cref="LateCall"/>), never with a change that nobody would undo. Never true
    /// during <see cref="Mod.OnUnload"/>, which runs while the mod is still alive. Any thread; one volatile read each.</summary>
    internal bool Gone => !_alive || _bootEnded;

    /// <summary>A call of <paramref name="caller"/> comes after it was gone: the caller is <see cref="Gone"/>, or it is null (no
    /// mod's callback runs on this thread: a thread, a timer, a <c>Task.Run</c> or a continuation) and the logical thread
    /// descends from a mod that is gone, unless the code that calls is another mod's that still runs
    /// (<see cref="ModAttribution.CallerGone"/>: a library's own thread, first started by the mod that is gone). False for Kiln's
    /// own null caller (no flow, or a live mod's flow), so nothing changes for live mods. Pure: it logs nothing
    /// (<see cref="LateCall"/> does). Any thread.</summary>
    /// <param name="caller">The calling mod as the service resolved it: <see cref="CurrentMod"/>, or
    /// <see cref="ModAttribution.Calling"/>'s answer for an any-thread API.</param>
    internal static bool IsLateCall(ModContext? caller) => caller is null ? ModAttribution.CallerGone : caller.Gone;

    /// <summary>The one check a service makes before it acts for its caller: true when the call is late
    /// (<see cref="IsLateCall"/>), and then it logs once per mod instance and <paramref name="api"/> that the call did nothing,
    /// as Kiln's own line naming the mod (its owner is revoked by then). The service then returns its "did nothing" value
    /// (void, false, null, an inert handle) without a throw: a late caller is a thread, a timer or a pool continuation, where an
    /// exception faults a task nobody observes or ends the process. Any thread.</summary>
    /// <param name="api">The member as the log says it: <c>Hud.Show</c>.</param>
    /// <param name="caller">The calling mod as the service resolved it (null: none on this thread).</param>
    /// <param name="kind">How the log line reads: the call did nothing (the default), or it answered something that still
    /// reads (<see cref="LateCallKind.StillReads"/>). A dispatcher asks <see cref="Skips"/> instead.</param>
    internal static bool LateCall(string api, ModContext? caller, LateCallKind kind = LateCallKind.DidNothing)
    {
        if (!IsLateCall(caller)) return false;
        ModAttribution.LogLate(api, caller, kind);
        return true;
    }

    /// <summary>Whether a call made now, with no caller resolved yet, is late (<see cref="IsLateCall"/> of
    /// <see cref="CurrentMod"/>). Pure and cheap: what a member asks before it looks at its calling assembly, so that a live
    /// mod's write on every tick pays no stack walk. Any thread.</summary>
    internal static bool LateNow => IsLateCall(CurrentMod);

    /// <summary><see cref="LateCall"/> for a member that Kiln's services call as well, some from their cleanups with the
    /// leaving mod on the thread (an invisible player shown again), so only a mod's code is refused
    /// (<paramref name="calling"/> is the member's calling assembly). Null: not late, or a service's own call: go on. True:
    /// late with no mod on the thread: return nothing at once. False: the retired instance's own call: make every check
    /// 33.23 made, then return nothing. Logged once. Any thread.</summary>
    /// <param name="api">The member as the log says it.</param>
    /// <param name="calling">The member's calling assembly.</param>
    internal static bool? LateFromMod(string api, System.Reflection.Assembly calling)
    {
        if (ModAttribution.IsKilnService(calling)) return null;
        if (!TryCallerOrRetired(api, out var caller)) return true;
        return LateCall(api, caller) ? false : null;
    }

    /// <summary>A dispatcher's check before it runs code a mod left with Kiln (a handler, a callback, a rule, a stored
    /// delegate): true when <paramref name="owner"/> is <see cref="Gone"/>, and then it logs once per mod instance and
    /// <paramref name="api"/> that Kiln skipped it (<see cref="LateCallKind.Skipped"/>: the mod made no call). Never true for a
    /// null owner: code no mod owns is Kiln's own, and a dispatcher never skips it. Any thread.</summary>
    /// <param name="api">What was skipped, as the log says it: <c>Terrain.Changed</c>.</param>
    /// <param name="owner">The mod the code belongs to (null: none).</param>
    internal static bool Skips(string api, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] ModContext? owner) => owner is not null && LateCall(api, owner, LateCallKind.Skipped);

    /// <summary><see cref="LateCall"/> for the mod whose callback runs on this thread
    /// (<see cref="CurrentMod"/>): false (log once, do nothing) for a late call, else true with <paramref name="caller"/> that
    /// mod (null for Kiln's own call). The replacement for a raw <c>ModContext.CurrentMod</c> read in a service's caller
    /// helper.</summary>
    /// <param name="api">The member as the log says it.</param>
    /// <param name="caller">The calling mod (set also when false).</param>
    /// <param name="kind">How the log line reads (<see cref="LateCall"/>).</param>
    internal static bool TryCaller(string api, out ModContext? caller, LateCallKind kind = LateCallKind.DidNothing)
    {
        caller = CurrentMod;
        return !LateCall(api, caller, kind);
    }

    /// <summary><see cref="TryCaller"/> for a member that keeps its 33.23 answer for the retired instance's own call (1.0,
    /// DECISIONS "the retired instance keeps its 33.23 throw everywhere", 12-21): Kiln running the mod's code as it unloads
    /// (a <see cref="Retiring"/> handler; the instance, no longer <see cref="Alive"/>, is <see cref="CurrentMod"/>) passes,
    /// with <paramref name="caller"/> that instance and no log line, so the member goes on to its pre-1.0 refusal of a retired
    /// mod (a documented "the mod retired", "live mod code" or "is unloading" throw). A member that acted for that instance
    /// in 33.23 makes every check 33.23 made before acting, in its order, each throwing as there, and then does nothing,
    /// logged once: <c>if (LateCall(api, caller)) return nothing;</c> right after the checks (DECISIONS "Late calls R6", rule
    /// (b), 12-21 4:01 PM). The exception, named per member in its comment: the mod saving a player's data, or cleanup
    /// that Kiln's revoke does not redo, acts as in 33.23. The late shapes still answer false,
    /// logged once, and the member does nothing: no mod on the thread under a gone mod's flow (its own thread, a timer, an
    /// await) and a boot author's code after its OnBoot (alive, but <see cref="BootEnded"/>). Kiln.Ui's
    /// <c>UiModCalls.TryCaller</c> is the same rule (it logs the retired instance's call as well). Any thread.</summary>
    /// <param name="api">The member as the log says it.</param>
    /// <param name="caller">The calling mod (set also when false).</param>
    /// <param name="kind">How the log line reads (<see cref="LateCall"/>).</param>
    internal static bool TryCallerOrRetired(string api, out ModContext? caller, LateCallKind kind = LateCallKind.DidNothing)
    {
        caller = CurrentMod;
        return caller is { Alive: false } || !LateCall(api, caller, kind);
    }

    /// <summary><see cref="TryCaller(string, out ModContext?, LateCallKind)"/> for a member a mod may call off the tick
    /// thread that files what it does under its caller (1.0, DECISIONS "Late calls from unloaded mods: the 1.0 plan",
    /// decision 3): with no mod on the thread (a live mod's own thread, a timer, the rest of an await), the call is the mod's
    /// whose code it is, so it is cleaned up at that mod's unload and reads back as that mod's, never as Kiln's own. In order:
    /// the mod whose callback runs on this thread (<see cref="CurrentMod"/>); else the mod of <paramref name="code"/> when
    /// given (a handler or provider the call hands over: <see cref="OwnerOf"/>); else, with <paramref name="calling"/>, the
    /// mod of the calling code (<see cref="ModAttribution.Calling"/>: its load context, the nearest mod frame above a
    /// framework frame, then the mod this logical thread descends from); else (no <paramref name="calling"/>: a member
    /// reached through a service's shared helper, several frames below the mod's call) the mod this logical thread descends
    /// from (<see cref="ModAttribution.FlowedCaller"/>: a thread, a timer, a <c>Task.Run</c> or an await the mod started in
    /// a Kiln callback; a library's code on such a thread is the library's). On the tick thread, where Kiln sets <see cref="CurrentMod"/> around every entry into a mod, only the
    /// delegate's mod and the calling code's own (<see cref="ModAttribution.CodeOf"/>) count, never the flow under a Kiln frame:
    /// Kiln's own code there clears <see cref="CurrentMod"/> (not always the flow) around what it registers for itself inside a
    /// mod's entry (its own channels and handshake keys), and that must stay Kiln's. False for a late call from any of these
    /// (<see cref="LateCall"/>, logged once): the member does nothing. True with null: Kiln's own call (none of these names a
    /// mod, or the calling code and the delegate are a Kiln service's: <see cref="IsKilnsOwn"/>, asked first). A member that passes
    /// <paramref name="calling"/> is
    /// <c>[MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]</c> (the second keeps its caller's
    /// frame in optimized code) and takes <c>Assembly.GetCallingAssembly()</c> itself, so the assembly is its caller's. Any
    /// thread.</summary>
    /// <param name="api">The member as the log says it.</param>
    /// <param name="calling">The assembly of the code that called the member, or null (the flow alone names the mod).</param>
    /// <param name="caller">The calling mod (set also when false).</param>
    /// <param name="code">A delegate the call hands over, whose mod comes before the calling code's; null when none.</param>
    /// <param name="kind">How the log line reads (<see cref="LateCall"/>).</param>
    internal static bool TryCaller(string api, System.Reflection.Assembly? calling, out ModContext? caller, Delegate? code = null,
        LateCallKind kind = LateCallKind.DidNothing)
    {
        caller = null;
        return IsKilnsOwn(calling, code) ||
               (TryCaller(api, out caller, kind) && (caller is not null || TryAttributed(api, calling, code, out caller, kind)));
    }

    /// <summary><see cref="TryCallerOrRetired(string, out ModContext?, LateCallKind)"/> with the attribution of
    /// <see cref="TryCaller(string, System.Reflection.Assembly?, out ModContext?, Delegate?, LateCallKind)"/>: the retired
    /// instance's own call (Kiln running its code as it unloads, the instance on the thread) passes, for the member's 33.23
    /// refusal; with no mod on the thread a live mod's call is that mod's, and a gone mod's is late (false, logged once).
    /// Any thread.</summary>
    internal static bool TryCallerOrRetired(string api, System.Reflection.Assembly? calling, out ModContext? caller,
        Delegate? code = null, LateCallKind kind = LateCallKind.DidNothing)
    {
        caller = null;
        return IsKilnsOwn(calling, code) ||
               (TryCallerOrRetired(api, out caller, kind) && (caller is not null || TryAttributed(api, calling, code, out caller, kind)));
    }

    /// <summary>With no mod on the thread, a call one of Kiln's services makes for itself: the calling code
    /// (<paramref name="calling"/>) and the delegate it hands over (<paramref name="code"/>), as far as given, are a service's
    /// (<see cref="ModAttribution.IsKilnService(System.Reflection.Assembly)"/>). A service starts at its first use, with
    /// <see cref="CurrentMod"/> cleared but often with the flow of the mod that used it: a live mod's own thread, or the rest
    /// of a gone mod's Kiln task. What it opens and subscribes then is Kiln's, as in 0.2.0-dev.33.23: not that mod's, whose
    /// unload would take it from everyone, and not a late call, whose inert answer the service would keep for the process.
    /// Any thread.</summary>
    internal static bool IsKilnsOwn(System.Reflection.Assembly? calling, Delegate? code = null) =>
        CurrentMod is null && (calling is not null || code is not null) &&
        (code is null || ModAttribution.IsKilnService(code)) && (calling is null || ModAttribution.IsKilnService(calling));

    /// <summary>33.x filed this call as Kiln's own ("kiln"): <paramref name="caller"/> is a mod, but none runs on the thread,
    /// so its flow, its code or its callback named it (<see cref="TryCaller(string, out ModContext?, LateCallKind)"/>). Since
    /// 1.0 the call is the mod's. For a member that keeps something a 33.x game saved or another mod names under the caller's
    /// id, or that refuses what another owner holds: it looks under "kiln" too, and does not throw where 33.x did not. Ask
    /// right after the caller, on the calling thread. Any thread.</summary>
    internal static bool FiledAsKilns(ModContext? caller) => caller is not null && CurrentMod is null;

    /// <summary>Whether <paramref name="caller"/>'s own callback runs on this thread (null: whether none does), rather than the
    /// caller being the mod its code or its flow named (its own thread, a timer, an await). What a member asks when the caller it
    /// read is gone by the time it acts: here it is the retired instance, which keeps 33.23's checks and throws; elsewhere the mod
    /// went during the call, a late call by now (<see cref="LateCall"/>), and an exception would end the process, as nobody on
    /// that thread catches it. Any thread.</summary>
    internal static bool RunsHere(ModContext? caller) => ReferenceEquals(CurrentMod, caller);

    // No mod on the thread and no late flow (TryCaller passed with null): whose code is it?
    private static bool TryAttributed(string api, System.Reflection.Assembly? calling, Delegate? code, out ModContext? caller, LateCallKind kind)
    {
        caller = (code is null ? null : OwnerOf(code)) ??
                 (Backend.Current.IsTickThread ? (calling is null ? null : ModAttribution.CodeOf(calling))
                     : calling is null ? ModAttribution.FlowedCaller : ModAttribution.Calling(api, calling));
        return !LateCall(api, caller, kind);
    }

    /// <summary>The mod whose code calls an any-thread read: the one rule of <c>Markers.Get</c>,
    /// <c>Network.HandshakeProperty</c>, <c>Sound.ReplacementOf</c>, <c>OwnedEntityRecords.Body</c> and the named-code reads
    /// (<c>Blocks.FindBrain</c>, <c>EmfLua.FindExport</c>, ...). The mod whose callback runs on this thread
    /// (<see cref="TryCaller"/>), else the mod whose load context holds <paramref name="calling"/> (its own thread or task,
    /// where no mod is on the thread: <see cref="ModAttribution.CodeOf"/>). False for a late call from either (<see cref="LateCall"/>, logged once): the read
    /// answers its "nothing" value. True with null: no mod's code (Kiln's own). The read passes
    /// <c>Assembly.GetCallingAssembly()</c> and is
    /// <c>[MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]</c>, so the calling assembly is its
    /// caller's.</summary>
    internal static bool TryReader(string api, System.Reflection.Assembly calling, out ModContext? reader)
    {
        if (!TryCaller(api, out reader)) return false;
        if (reader is not null) return true;
        reader = ModAttribution.CodeOf(calling);
        return !LateCall(api, reader);
    }

    // A snapshot's exact metadata object identifies its loaded instance. Weak values avoid retaining a retired
    // context, and reference keys keep equal mod ids (or client/server instances) from sharing a lifetime.
    private static readonly object LiveGate = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ModInfo, WeakReference<ModContext>> LiveByInfo = new();

    // A native owner's mod (its id and name), kept after the mod unloads: an owner number is never given twice, and a reading
    // of an earlier step (Queries.RayUsage) names the mod that used it. Two short strings a loaded instance.
    private static readonly Dictionary<ulong, (string Id, string Name)> ModByOwner = new();

    internal static void TrackLive(ModContext mod)
    {
        lock (LiveGate)
        {
            LiveByInfo.AddOrUpdate(mod.Info, new WeakReference<ModContext>(mod));
            if (mod.Owner != 0) ModByOwner[mod.Owner] = (mod.Info.Id, string.IsNullOrWhiteSpace(mod.Info.Name) ? mod.Info.Id : mod.Info.Name);
        }
    }

    /// <summary>The id and name of the mod a native owner was made for, also once it unloaded; null for 0 and for an owner
    /// that was no mod's (Kiln's own owners).</summary>
    internal static (string Id, string Name)? ModOfOwner(ulong owner)
    {
        lock (LiveGate) return ModByOwner.TryGetValue(owner, out var mod) ? mod : null;
    }

    // The newest instance of each mod that has retired (the order of their making): an older one is replaced for good, also
    // when no instance runs. Under LiveGate; holds no context.
    private static readonly Dictionary<(string Id, ModSide Side), long> NewestRetired = [];
    private static long _made;
    private readonly long _order = Interlocked.Increment(ref _made);

    internal static ModContext? FindLive(ModInfo info)
    {
        lock (LiveGate)
            return LiveByInfo.TryGetValue(info, out var weak) && weak.TryGetTarget(out var mod) && mod.Alive ? mod : null;
    }

    /// <summary>A later instance of <paramref name="mod"/> (the same id and side) runs, or ran since this one retired: a reload
    /// of it. An older one that still runs (the mod's GameStart registry author) is none. What the retired instance still saves
    /// then gives way to what that one saves or saved (Kiln.Saves). A boot author's context whose OnBoot returned runs nothing
    /// and does not count. Any thread.</summary>
    internal static bool Replaced(ModContext mod)
    {
        lock (LiveGate)
        {
            if (NewestRetired.TryGetValue((mod.Info.Id, mod.Info.Side), out var newest) && newest > mod._order) return true;
            foreach (var (info, weak) in LiveByInfo)
                if (info.Side == mod.Info.Side && string.Equals(info.Id, mod.Info.Id, StringComparison.Ordinal) &&
                    weak.TryGetTarget(out var other) && !other.Gone && other._order > mod._order)
                    return true;
        }
        return false;
    }

    /// <summary>Native owner id: everything this mod registers in the core is revoked with it.</summary>
    internal ulong Owner { get; init; }

    /// <summary>The mod's Gate generation (DESIGN 3.3, owner decision D5): 1 for a mod built for the Gate (its writes and registry
    /// edits stack on the value beneath), 0 for one built before it (its numbers stay what they were). Kiln.Host sets it when it
    /// makes the context, from the start's composition (GateGeneration.Of over kiln.mod.json, what the stage's order rows say):
    /// the one managed source of a mod's generation, for the old APIs' front-ends that route a Gate mod's call to the registry
    /// (G11b: Gems.AllowSockets). 0 for Kiln's own contexts and in tests that do not set it.</summary>
    internal int GateGeneration { get; set; }

    /// <summary>The mod API version the mod was made for: kiln.mod.json's <c>kilnBuild.api</c> (the Kiln.Api Kiln.Sdk compiled it
    /// against), else the lowest version its <c>apiVersion</c> admits; a pre-release counts as its release. Null for Kiln's own
    /// contexts, in tests that do not set it, and when neither reads. Kiln.Host sets it when it makes the context
    /// (ModApiBuiltFor.Of). A service keeps a published mod's behaviour with it when a release changes a default the mod cannot
    /// have chosen (Kiln.Ui: the world behind a window is calmed only for mods made for mod API 0.2.35 or later).</summary>
    internal Version? BuiltForApi { get; set; }

    /// <summary>A boot author's context whose OnBoot has returned (Kiln.Host's RunBootAuthor). Its instance is gone and its native
    /// owner is revoked, but a callback it left with the framework can still run its code. That code is not the mod's runtime:
    /// nothing unregisters what it registers (a boot author's context is never retired).</summary>
    internal bool BootEnded => _bootEnded;
    private volatile bool _bootEnded;

    /// <summary>OnBoot returned or threw. The lines its leftover code still logs read as Kiln.Host's own lines about a boot
    /// mod ("boot: id: ..."), not as a revoked owner's. From now on the context is <see cref="Gone"/>, and so is the flow of
    /// the work its OnBoot started.</summary>
    internal void EndBoot()
    {
        _bootEnded = true;
        Interlocked.MemoryBarrier();  // as Retire: a TryRegister that added before this point is seen as gone after it
        ModAttribution.MarkGone(this);
        Log.OwnerGone($"boot: {Info.Id}: ");
    }

    /// <summary>Services use this to attribute work (and callbacks) to the calling mod. Tick thread only.</summary>
    [ThreadStatic] internal static ModContext? CurrentMod;

    // Which mod a load context belongs to. Weak, so it never holds an unloaded mod's context.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<System.Runtime.Loader.AssemblyLoadContext, ModContext> ByLoadContext = new();

    internal static void Remember(System.Reflection.Assembly assembly, ModContext context)
    {
        if (System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(assembly) is { IsCollectible: true } alc)
            ByLoadContext.AddOrUpdate(alc, context);
    }

    /// <summary>The mod whose code <paramref name="work"/> runs. For work handed over from a background thread, where
    /// <see cref="CurrentMod"/> is null. Null when it is not a mod's delegate.</summary>
    internal static ModContext? OwnerOf(Delegate work)
    {
        var assembly = work.Method.Module.Assembly;
        // an await continuation is the runtime's box around the compiler's state machine, a type of the mod
        if (work.Target?.GetType() is { IsGenericType: true } box && box.Assembly == typeof(object).Assembly)
            assembly = box.GetGenericArguments()[^1].Assembly;
        return OwnerOfAssembly(assembly);
    }

    /// <summary>The mod whose load context holds <paramref name="assembly"/> (a mod's own code: an any-thread API's caller, by
    /// <see cref="System.Reflection.Assembly.GetCallingAssembly"/>, off the tick thread where <see cref="CurrentMod"/> is null).
    /// Null when it is no mod's.</summary>
    internal static ModContext? OwnerOfAssembly(System.Reflection.Assembly assembly) =>
        System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(assembly) is { } alc && ByLoadContext.TryGetValue(alc, out var mod) ? mod : null;

    /// <summary>Runs when the mod's unload begins, before its OnUnload (and before <see cref="Retiring"/>): services
    /// that call into the mod's code from other threads stop letting new calls in here and wait a bounded time for the
    /// calls inside (kiln.abilities' sync natives and attachments). A step returns null when no call it let in is still
    /// inside, else what is (the host then defers OnUnload and the disposal until it is null: <see cref="UnloadWaitsFor"/>
    /// asks the same steps again, which only look). A throwing step is logged and counts as nothing inside; it stops
    /// neither the unload nor the other steps. Tick thread.</summary>
    internal event Func<string?>? UnloadStarting;

    private int _unloadStarted;
    internal bool Unloading => Volatile.Read(ref _unloadStarted) != 0;
    private Func<string?>[] _unloadSteps = [];

    /// <summary>Kiln's task system seals this mod's tasks here (set by <see cref="KilnTasks"/> for its mod): run
    /// once when the unload begins, in <see cref="BeginUnload"/> before the <see cref="UnloadStarting"/> steps. It
    /// seals the mod's task admission at the pool and signals every live task through its token; a queued task ends
    /// cancelled (its continuations still run). Never waits: a task that ignores its token keeps running on its
    /// worker, and the host joins it off the tick (its load context stays pinned meanwhile).</summary>
    internal Action? UnloadTaskSeal;

    /// <summary>The mod's live tasks as <c>'name' (State)</c> joined by ", ", or null when none is live. The host
    /// polls this off the tick while it joins the mod's tasks after the unload; nothing on the tick ever waits on
    /// it, and <see cref="Mod.OnUnload"/> never does.</summary>
    internal Func<string?>? UnloadTaskBlocker;

    /// <summary>What keeps this mod's tasks from being quiescent after its unload began, or null when they are.
    /// Off-tick callers only (the host's task join); a throwing probe counts as quiescent, since the pool's own
    /// lease pins still hold the mod's load context until each lease ends.</summary>
    internal string? TaskBlocker()
    {
        try
        {
            return UnloadTaskBlocker?.Invoke();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Begins the unload (once per context): runs the <see cref="UnloadStarting"/> steps. Null when nothing is
    /// inside the mod's code from another thread any more, else what is. The host calls it before OnUnload; Retire
    /// calls it too, for an unload without OnUnload (a harness that gave up its tick thread).</summary>
    internal string? BeginUnload()
    {
        if (Interlocked.Exchange(ref _unloadStarted, 1) != 0) return UnloadWaitsFor();
        // The mod's tasks stop first: admission sealed and every live task signalled before anything can start new
        // work against the unloading mod. This never waits for a task to actually stop.
        try
        {
            UnloadTaskSeal?.Invoke();
        }
        catch (Exception e)
        {
            Log.Warn($"stopping this mod's tasks at the start of its unload threw: {e.GetType().Name}: {e.Message}");
        }
        _unloadSteps = UnloadStarting is { } starting ? Array.ConvertAll(starting.GetInvocationList(), d => (Func<string?>)d) : [];
        UnloadStarting = null;
        return AskUnloadSteps();
    }

    /// <summary>What the unload still waits for (null: nothing): the steps again, after <see cref="BeginUnload"/>.</summary>
    internal string? UnloadWaitsFor() => Volatile.Read(ref _unloadStarted) == 0 ? null : AskUnloadSteps();

    private string? AskUnloadSteps()
    {
        var waiting = Ask(_unloadSteps);
        // A service may subscribe from another service's start step. Run those additions too,
        // before the host can decide that disposal is safe, and retain them for later polls.
        while (UnloadStarting is { } added)
        {
            UnloadStarting = null;
            var steps = Array.ConvertAll(added.GetInvocationList(), d => (Func<string?>)d);
            _unloadSteps = [.. _unloadSteps, .. steps];
            if (Ask(steps) is { } more) waiting = waiting is null ? more : waiting + "; " + more;
        }
        return waiting;
    }

    private string? Ask(Func<string?>[] steps)
    {
        List<string>? inside = null;
        foreach (var step in steps)
        {
            string? what;
            try { what = step(); }
            catch (Exception e)
            {
                Log.Warn($"a service's step at the start of this mod's unload threw: {e.GetType().Name}: {e.Message}");
                what = null;
            }
            if (what is not null) (inside ??= []).Add(what);
        }
        return inside is null ? null : string.Join("; ", inside);
    }

    /// <summary>Runs when the mod unloads, after OnUnload: services drop per-mod state (pending requests,
    /// callbacks) here so the mod's load context can be collected. A handler added while the handlers run (one service's
    /// cleanup that subscribes another) runs too, in the same <see cref="Retire"/>. One added after Retire finished is stored
    /// and never runs: a service that may subscribe for a mod that is already gone (a late call) uses
    /// <see cref="TryOnRetiring"/> or <see cref="TryRegister(Action, Action, Action)"/> instead, which refuse then.</summary>
    internal event Action? Retiring;

    // TryOnRetiring's check-and-subscribe and each round of Retire's cleanup loop take it. Retire marks the mod gone before
    // its first round, so a subscription either lands before a round (and that round runs it) or comes after the last one
    // and sees the mod gone (and is refused): never stored and missed.
    private readonly object _retireLock = new();

    // A cleanup that subscribes a cleanup that subscribes ... must not hang the unload on the tick. Far above any real chain
    // (a service's cleanup reaching another service's tracker is one or two rounds deep).
    private const int MaxRetireRounds = 1000;

    /// <summary>Subscribes <paramref name="cleanup"/> to run once when this mod retires, unless it is already
    /// <see cref="Gone"/>: then it stores nothing and answers false, and the caller backs out of what it was about to register
    /// for the mod (the decision for 1.0: a late subscription never runs later, since running it later would remove state that
    /// a newer load of the same mod id holds). True means <paramref name="cleanup"/> runs in <see cref="Retire"/>, exactly once
    /// (unless removed with <c>Retiring -=</c>). Race-free against Retire on another thread: see <see cref="TryRegister(Action, Action, Action)"/> for
    /// the ordering. A boot author's context is never retired: what its OnBoot subscribes here stays stored and never runs,
    /// as its registrations stay (see <see cref="BootEnded"/>). Any thread.</summary>
    internal bool TryOnRetiring(Action cleanup)
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        lock (_retireLock)
        {
            if (Gone) return false;
            Retiring += cleanup;
            return true;
        }
    }

    // The caller holds its service lock through this check and publishing the entry. Cleanup takes the same
    // lock to drop the entries and the watch. A mod may have gone since its first registration.
    internal bool TryWatchRetirement(HashSet<ModContext> watched, Action<ModContext> cleanup)
    {
        if (Gone) return false;
        if (watched.Contains(this)) return true;
        if (!TryOnRetiring(() => cleanup(this))) return false;
        watched.Add(this);
        return true;
    }

    /// <summary>Registers something for this mod so that its unload cannot miss it, the check, add, check-again-and-undo idiom
    /// of <c>Events.Watch</c> and <c>Overrides.Hook</c> in one place: when the mod is <see cref="Gone"/> it runs nothing and
    /// answers false; else it subscribes <paramref name="cleanup"/> (when given) with <see cref="TryOnRetiring"/>, runs
    /// <paramref name="add"/>, and checks again: a mod that went gone meanwhile has <paramref name="undo"/> run (and the
    /// subscription removed) and the answer is false. True: the registration stands, and the mod's retirement will see it.
    /// Any thread.</summary>
    /// <remarks>
    /// <para>The ordering that makes it race-free. <see cref="Retire"/> (1) sets <see cref="Alive"/> false and issues a full
    /// fence, then (2) runs the <see cref="Retiring"/> handlers in rounds until a round finds none, each round taking them
    /// under the lock <see cref="TryOnRetiring"/> checks and subscribes under. Here: (a) gone? refuse; (b) <see cref="TryOnRetiring"/>; (c)
    /// <paramref name="add"/>; (d) a full fence; (e) gone? undo. Then either (e) sees (1), and the caller undoes, or (1) comes
    /// after (d), so every handler Retire runs in (2) runs after (c) and sees the entry; with the fences on both sides the
    /// two cannot both miss each other (a store-then-load pair on each side). (b) succeeding means the handler runs in (2),
    /// unless (e) saw (1) and removed it before a round took it (then <paramref name="undo"/> alone runs); failing means (1)
    /// already happened.</para>
    /// <para>So <paramref name="add"/>, <paramref name="undo"/> and the mod's cleanup must agree on shared state (the service's
    /// lock, or a concurrent collection), as any state they share already must, and <paramref name="undo"/> and the cleanup
    /// must be idempotent with each other: when the unload races the add, both may run. A cleanup the service subscribed
    /// earlier (a per-mod tracker's) counts as <paramref name="cleanup"/>: pass null for it here.</para>
    /// <para>The gate is <see cref="Gone"/>, never <see cref="Unloading"/>: a registration from <see cref="Mod.OnUnload"/>
    /// still stands (and is removed by the cleanup right after).</para>
    /// </remarks>
    internal bool TryRegister(Action add, Action undo, Action? cleanup = null)
    {
        ArgumentNullException.ThrowIfNull(add);
        ArgumentNullException.ThrowIfNull(undo);
        return TryRegister(() => { add(); return true; }, _ => undo(), cleanup, out _);
    }

    /// <summary><see cref="TryRegister(Action, Action, Action)"/> for a registration that makes something (a handle, an
    /// entry): <paramref name="added"/> is what <paramref name="add"/> returned when the answer is true, else default (and
    /// <paramref name="undo"/> got it when the mod went gone while it was added).</summary>
    internal bool TryRegister<T>(Func<T> add, Action<T> undo, Action? cleanup, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out T added)
    {
        ArgumentNullException.ThrowIfNull(add);
        ArgumentNullException.ThrowIfNull(undo);
        added = default;
        if (Gone) return false;
        if (cleanup is not null && !TryOnRetiring(cleanup)) return false;
        T made;
        try
        {
            made = add();
        }
        catch
        {
            if (cleanup is not null) Retiring -= cleanup;
            throw;
        }
        Interlocked.MemoryBarrier();  // (d): the add is visible before the second look at the flag Retire set
        if (!Gone)
        {
            added = made;
            return true;
        }
        if (cleanup is not null) Retiring -= cleanup;  // no effect when Retire already took it: it runs as well
        undo(made);
        return false;
    }

    /// <summary>How many handlers <see cref="Retiring"/> holds now (0 once the mod retired, unless something was added after
    /// Retire finished: what a late call must never do). For tests and diagnostics.</summary>
    internal int RetiringHandlers => Volatile.Read(ref Retiring)?.GetInvocationList().Length ?? 0;

    internal readonly Queue<Action> Pending = new();
    internal readonly object PendingLock = new();

    internal void Retire()
    {
        if (Volatile.Read(ref _unloadStarted) == 0) BeginUnload();  // the host began it before OnUnload, as a rule
        lock (LiveGate)
        {
            if (!Alive) return;
            _alive = false;
            if (LiveByInfo.TryGetValue(Info, out var weak) && weak.TryGetTarget(out var current) && ReferenceEquals(current, this)) LiveByInfo.Remove(Info);
            // (a boot author's context after its OnBoot ran nothing since: it replaces none)
            if (!BootEnded && _order > NewestRetired.GetValueOrDefault((Info.Id, Info.Side))) NewestRetired[(Info.Id, Info.Side)] = _order;
        }
        // (1) of TryRegister's ordering: whoever adds after this fence sees the mod gone, and whoever added before it is seen
        // by the cleanups below.
        Interlocked.MemoryBarrier();
        ModAttribution.MarkGone(this);
        // (2): every handler, also those subscribed while the handlers run (one service's cleanup reaching another's tracker),
        // until a round finds none. Each round takes them under _retireLock; TryOnRetiring refuses from here on (gone).
        for (var round = 0; ; round++)
        {
            Action? retiring;
            lock (_retireLock) retiring = Interlocked.Exchange(ref Retiring, null);
            if (retiring is null) break;
            if (round == MaxRetireRounds)
            {
                Backend.Current.Log(0, LogLevel.Error,
                    $"{Info.Id}: its unload's cleanups kept subscribing new cleanups for {MaxRetireRounds} rounds; the rest are dropped.");
                break;
            }
            foreach (Action cleanup in retiring.GetInvocationList())
            {
                try { cleanup(); }
                catch (Exception e)
                {
                    // one service's cleanup must not stop the others or the unload; it is Kiln's bug, so Kiln's line says it
                    try
                    {
                        Backend.Current.Log(0, LogLevel.Warn,
                            $"{Info.Id}: a cleanup at its unload threw {e.GetType().Name}: {e.Message} " +
                            $"({cleanup.Method.DeclaringType?.FullName}.{cleanup.Method.Name}); the other cleanups still run");
                    }
                    catch
                    {
                        // a log line must not stop the unload
                    }
                }
            }
        }
        // Retirement finishes polling. A completed step can capture a participant, its assembly
        // and the entire collectible load context even when only a stale ModContext is retained.
        _unloadSteps = [];
        UnloadStarting = null;
        Tick.Clear();
        GameLog.Clear();
        Messages.Clear();
        lock (PendingLock) Pending.Clear();
    }
}

/// <summary>How the log line of a late call reads (<see cref="ModContext.LateCall"/>): what the late code got, so its author
/// is told what happened. Once per mod instance, API and kind.</summary>
internal enum LateCallKind
{
    /// <summary>The mod's call did nothing: "<c>{api} was called after the mod unloaded, so it did nothing</c>".</summary>
    DidNothing,

    /// <summary>A dispatcher skipped code the mod left with Kiln (<see cref="ModContext.Skips"/>): "<c>its {api} was skipped:
    /// Kiln runs no code of a mod that has unloaded</c>". The mod made no call.</summary>
    Skipped,

    /// <summary>The mod's call answered something that still reads (a handle); each change through it does nothing and logs
    /// under its own member: "<c>{api} was called after the mod unloaded: what it answered still reads, and nothing changes
    /// through it</c>".</summary>
    StillReads,
}
