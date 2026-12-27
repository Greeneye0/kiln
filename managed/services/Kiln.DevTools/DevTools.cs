// SPDX-License-Identifier: MIT
// Kiln's developer tools over kiln.types (docs/kiln/services/types.md): the game's types, systems and components from
// commands, and the Systems and Types windows in the game. Switching systems and writing components change the world:
// those commands are Admin. Everything turns itself off when kiln.types is unavailable.
using System.Globalization;
using System.Collections.Concurrent;
using System.Text;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Kiln.DevTools.Tests")]

namespace Kiln;

/// <summary>Started at the first service tick (or by <see cref="Start"/>): registers the commands and, in the game,
/// the windows.</summary>
public static partial class KilnDevTools
{
    private static readonly object StartGate = new();
    private static int _started;
    private static UiWindow? _systems, _types;
    private static readonly ConcurrentQueue<Action> Changes = new();
    // Who started the profiler from a command, told in chat should kiln.types switch it off for its cost.
    private static CommandContext? _profileBy;
    private static long _profileSession;
    private static ChatPlayer? _profilePlayer;
    // How kiln.types begins that note in its status (native/services/types/types.cpp).
    private const string ProfilerStopped = "the profiler switched itself off";

    /// <summary>Registers the commands (once). Safe to call from any mod.</summary>
    public static void Start()
    {
        // Other callers must not return while the first call is still registering the shared commands.
        lock (StartGate) StartCore();
    }

    private static void StartCore()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        var caller = ModContext.CurrentMod;
        try
        {
            ModContext.CurrentMod = null; // Shared tools outlive whichever mod first asks to start them.
            using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
            RegisterCommands();
            ServiceTick.Add("kiln developer tools", static (in TickInfo _) => { RunChanges(); PumpPanels(); WatchProfiler(); });
            var root = InfoCommands(Commands.Literal("devtools").Describe("Kiln's developer windows (in the game) and their text forms"));
            if (Ui.Available) CreateWindows(root);
            Commands.Register(root, CommandPermission.Everyone);
        }
        finally { ModContext.CurrentMod = caller; }
    }

    private static void RegisterCommands()
    {
        Commands.Register(Commands.Literal("types").Describe("lists the game's reflected types whose name holds every word")
            .Then(Commands.Argument("words", Arg.Greedy()).Executes(c => c.Reply(ListTypes(c.Get<string>("words"))))), CommandPermission.Everyone);
        Commands.Register(Commands.Literal("type").Describe("a reflected type's fields (offset, type) or enum values")
            .Then(Commands.Argument("name", Arg.Word()).Executes(c => c.Reply(DescribeType(c.Get<string>("name"))))), CommandPermission.Everyone);
        Commands.Register(Commands.Literal("systems").Describe("the game's ECS systems: list, profile, top, off, allon")
            .Executes(c => c.Reply(ListSystems("")))
            .Then(Commands.Literal("off").Executes(c => c.Reply(OffSystems())))
            .Then(Commands.Literal("allon").Requires(CommandPermission.Admin).Executes(c => c.Reply($"{GameSystems.TurnAllOn()} system(s) switched back on")))
            .Then(Commands.Literal("profile").Requires(CommandPermission.Admin)
                .Then(Commands.Literal("on").Executes(c =>
                {
                    GameSystems.Profile(true);
                    _profileBy = c;
                    _profileSession = Lifecycle.ServerSession;
                    _profilePlayer = c.Source.Player.IsNone ? null : Chat.FindPlayer(c.Source.Player);
                    c.Reply("profiling every system from now");
                }))
                .Then(Commands.Literal("off").Executes(c => { GameSystems.Profile(false); c.Reply(Top(30)); })))
            .Then(Commands.Literal("top").Executes(c => c.Reply(Top(30)))
                .Then(Commands.Argument("count", Arg.Int(1, 500)).Executes(c => c.Reply(Top(c.Get<int>("count"))))))
            .Then(Commands.Literal("find").Then(Commands.Argument("words", Arg.Greedy()).Executes(c => c.Reply(ListSystems(c.Get<string>("words")))))),
            CommandPermission.Everyone);
        Commands.Register(Commands.Literal("system").Requires(CommandPermission.Admin)
            .Describe("switches one of the game's systems off or on, in every world, until switched back or restart")
            .Then(Commands.Argument("name", Arg.Word())
                .Then(Commands.Literal("on").Executes(c => c.Reply(Switch(c.Get<string>("name"), true))))
                .Then(Commands.Literal("off").Executes(c => c.Reply(Switch(c.Get<string>("name"), false))))), CommandPermission.Admin);
        var value = Commands.Argument("value", Arg.Word()).Requires(CommandPermission.Admin)
            .Executes(c =>
            {
                if (!c.Source.IsAdmin) throw new CommandException("component writes require an admin");
                c.Reply(WriteComponent(c.Get<int>("entity"), c.Get<string>("component"), c.Get<string>("path"), c.Get<string>("value")));
            });
        var path = Commands.Argument("path", Arg.Word())
            .Executes(c => c.Reply(ReadComponent(c.Get<int>("entity"), c.Get<string>("component"), c.Get<string>("path"))))
            .Then(value);
        var component = Commands.Argument("component", Arg.Word())
            .Executes(c => c.Reply(ReadComponent(c.Get<int>("entity"), c.Get<string>("component"), null)))
            .Then(path);
        Commands.Register(Commands.Literal("component").Describe("reads (or, for admins, writes) an entity's component by name")
            .Then(Commands.Argument("entity", Arg.Int(1, int.MaxValue)).Then(component)), CommandPermission.Everyone);
    }

    internal static string ListTypes(string words)
    {
        if (!GameTypes.Available) return "the game's types are unavailable: " + GameTypes.Status;
        var hits = GameTypes.Search(words).ToList();
        var sb = new StringBuilder($"{hits.Count} type(s)");
        foreach (var t in hits.Take(40)) sb.Append('\n').Append($"{t.QualifiedName} ({t.Kind}, {t.Size} B)");
        if (hits.Count > 40) sb.Append("\n...");
        return sb.ToString();
    }

    internal static string DescribeType(string name)
    {
        var t = GameTypes.Find(name);
        if (t == null) return $"no type '{name}' (or several share the name: use the qualified name)";
        var sb = new StringBuilder($"{t.QualifiedName}: {t.Kind}, {t.Size} B, hash 0x{t.Hash:x8}");
        if (t.Base is { } b) sb.Append(", base ").Append(b.QualifiedName);
        if (t.Defaults != null) sb.Append(", has defaults");
        foreach (var f in t.AllFields) sb.Append('\n').Append($"  +0x{f.Offset:x}  {f.Name}: {f.Type.QualifiedName}");
        foreach (var (n, v) in t.EnumValues) sb.Append('\n').Append($"  {n} = {v}");
        return sb.ToString();
    }

    internal static string ListSystems(string words)
    {
        var all = (words.Length == 0 ? GameSystems.All : GameSystems.Search(words)).ToList();
        if (all.Count == 0) return GameSystems.All.Count == 0 ? "the game's systems are unavailable: " + GameTypes.Status : "no system matches";
        var sb = new StringBuilder($"{all.Count} system(s){(GameSystems.Available ? "" : " (switching unavailable)")}");
        foreach (var s in all.Take(60)) sb.Append('\n').Append($"{(s.Enabled ? "  " : "x ")}{s.Name}  exe+{s.Rva:x}");
        if (all.Count > 60) sb.Append("\n...");
        return sb.ToString();
    }

    internal static string OffSystems()
    {
        var off = GameSystems.All.Where(s => !s.Enabled).ToList();
        return off.Count == 0 ? "every system is on" : $"{off.Count} off: " + string.Join(", ", off.Select(s => s.Name));
    }

    internal static string Top(int n)
    {
        var stats = GameSystems.Stats();
        var secs = Math.Max(GameSystems.ProfileSeconds, 1e-9);
        var stopped = ProfilerNote(GameTypes.Status);
        if (stats.Count == 0) return stopped ?? (GameSystems.Profiling ? "no system ran yet" : "the profiler has not run: /systems profile on");
        var sb = new StringBuilder($"top {Math.Min(n, stats.Count)} of {stats.Count} systems over {secs:F1} s (summed elapsed ms per second, calls per second, world)");
        foreach (var s in stats.Take(n))
            sb.Append('\n').Append(string.Create(CultureInfo.InvariantCulture, $"{s.Milliseconds / secs,8:F3} ms/s {s.Calls / secs,8:F1}/s  {s.World,-6} {s.Name}"));
        if (stopped is not null) sb.Append('\n').Append(stopped);
        return sb.ToString();
    }

    /// <summary>kiln.types' note that its cost guard switched the profiler off, out of its status text; null when the
    /// status has none.</summary>
    internal static string? ProfilerNote(string status)
    {
        var at = status.IndexOf(ProfilerStopped, StringComparison.Ordinal);
        return at < 0 ? null : status[at..];
    }

    // Tick thread: one line to whoever started the profiler when it ended by itself.
    internal static void WatchProfiler()
    {
        if (_profileBy is not { } by) return;
        bool sameWorld = _profileSession == Lifecycle.ServerSession;
        if (sameWorld && GameSystems.Profiling) return;
        _profileBy = null;
        var starter = _profilePlayer;
        _profilePlayer = null;
        if (!sameWorld || ProfilerNote(GameTypes.Status) is not { } note) return;
        // Entity numbers can be reused after a disconnect, even within a world.
        if (!by.Source.Player.IsNone && (starter is null || Chat.FindPlayer(by.Source.Player) is not { } now ||
            now.Connection != starter.Connection || now.Account != starter.Account ||
            (now.Account == 0 && now.Name != starter.Name))) return;
        by.Reply(note + "; /systems top shows what it measured");
    }

    // "no system named ...", and where the profiler's words belong when somebody typed them after /system.
    private static string NoSystem(string name, bool on)
    {
        if (GameSystems.All.Count == 0) return "the game's systems are unavailable: " + GameTypes.Status;
        var meant = name.ToLowerInvariant() switch
        {
            "profile" => on ? "/systems profile on" : "/systems profile off",
            "top" => "/systems top",
            "list" => "/systems",
            "allon" => "/systems allon",
            _ => null,
        };
        return meant is null ? $"no system named '{name}'; /systems find <words> searches them"
            : $"no system named '{name}'; did you mean {meant}?";
    }

    internal static string Switch(string name, bool on)
    {
        if (GameSystems.Find(name) is null) throw new CommandException(NoSystem(name, on));
        GameSystems.SetEnabled(name, on);
        var enabled = GameSystems.Find(name)?.Enabled == true;
        KilnLog.Info($"devtools: system {name} is {(enabled ? "on" : "off")}");
        return enabled ? $"{name} is on" : on ? $"{name} remains off: another owner still disables it"
            : $"{name} is off until this owner's switch is released or it unloads";
    }

    internal static string ReadComponent(int entity, string component, string? path)
    {
        var v = Reflected.Component(new EntityId((uint)entity), component);
        if (v == null) return $"entity {entity} has no {component}";
        return path == null ? $"{v.Type.QualifiedName} of {entity}:\n{v.Describe()}" : $"{path} = {v[path]}";
    }

    internal static string WriteComponent(int entity, string component, string path, string value)
    {
        var v = Reflected.Component(new EntityId((uint)entity), component) ?? throw new CommandException($"entity {entity} has no {component}");
        object parsed = value.Equals("true", StringComparison.OrdinalIgnoreCase) ? true
            : value.Equals("false", StringComparison.OrdinalIgnoreCase) ? false
            : long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? l
            : double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : value;
        var before = v[path];
        try
        {
            v[path] = parsed;
        }
        catch (ArgumentException e)
        {
            throw new CommandException(e.Message);
        }
        KilnLog.Info($"devtools: {component}.{path} of {entity}: {before} -> {v[path]}");
        return $"{path}: {before} -> {v[path]}";
    }

    // ------------------------------------------------------------------------------------------------ windows ----
    private static string _sysFilter = "", _typeFilter = "";
    private static bool _offOnly;
    private static GameType? _selected;

    private static void CreateWindows(LiteralNode root)
    {
        _systems = Ui.Window(KilnText.T("dev.systems.title"), DrawSystems, new UiWindowOptions { Width = 560, Height = 520, StartOpen = false, PlacementId = "dev.systems" });
        _types = Ui.Window(KilnText.T("dev.types.title"), DrawTypes, new UiWindowOptions { Width = 720, Height = 560, StartOpen = false, PlacementId = "dev.types" });
        _systems.NoBackdrop = _types.NoBackdrop = true;  // developer tools: the world they inspect stays sharp
        var sysKey = KeyBindings.Register("kiln.devtools.systems", "None", () => _systems.Toggle(), KilnText.T("dev.window_key", ("window", KilnText.T("dev.systems.title"))));
        var typesKey = KeyBindings.Register("kiln.devtools.types", "None", () => _types.Toggle(), KilnText.T("dev.window_key", ("window", KilnText.T("dev.types.title"))));
        Relabels.Add(() =>
        {
            _systems?.Retitle(KilnText.T("dev.systems.title"));
            _types?.Retitle(KilnText.T("dev.types.title"));
            sysKey.Description = KilnText.T("dev.window_key", ("window", KilnText.T("dev.systems.title")));
            typesKey.Description = KilnText.T("dev.window_key", ("window", KilnText.T("dev.types.title")));
        });
        CreatePanelWindows();
        KilnText.Changed += Relabel;  // the windows' titles and keys follow the language of Kiln's texts
        root.Then(Commands.Literal("systems").Executes(c => { _systems.Toggle(); c.Reply("Systems window toggled"); }))
            .Then(Commands.Literal("types").Executes(c => { _types.Toggle(); c.Reply("Types window toggled"); }))
            .Then(Commands.Literal("open").Then(Commands.Argument("window", Arg.Word()).Executes(c =>
            {
                var id = c.Get<string>("window");
                if (!WindowsById.TryGetValue(id, out var w)) throw new CommandException("windows: " + string.Join(", ", WindowsById.Keys));
                w.Toggle();
                c.Reply(id + " window toggled");
            })));
    }

    private static void DrawSystems(UiDraw ui)
    {
        if (!GameSystems.Available) { ui.TextWrapped(KilnText.T("dev.systems.unavailable", ("status", GameTypes.Status))); return; }
        ui.InputText(KilnText.T("dev.filter") + "##filter", ref _sysFilter, 64);
        ui.SameLine();
        ui.Checkbox(KilnText.T("dev.systems.off_only") + "##offonly", ref _offOnly);
        var profiling = GameSystems.Profiling;
        if (ui.Button((profiling ? KilnText.T("dev.systems.stop_profiling") : KilnText.T("dev.systems.profile")) + "##profile")) ChangeOnTick(() => GameSystems.Profile(!profiling));
        ui.SameLine();
        if (ui.Button(KilnText.T("dev.systems.all_on") + "##allon")) ChangeOnTick(() => GameSystems.TurnAllOn());
        ui.SameLine();
        if (ui.Button(KilnText.T("dev.systems.log_top") + "##logtop")) KilnLog.Info(Top(30));
        var secs = Math.Max(GameSystems.ProfileSeconds, 1e-9);
        IEnumerable<GameSystem> list = _sysFilter.Length == 0 ? GameSystems.All : GameSystems.Search(_sysFilter);
        if (_offOnly) list = list.Where(s => !s.Enabled);
        if (profiling || GameSystems.ProfileSeconds > 0) list = list.OrderByDescending(s => s.Milliseconds);
        if (ui.BeginTable("systems", KilnText.T("dev.systems.col_on"), KilnText.T("dev.systems.col_system"), "ms/s", KilnText.T("dev.systems.col_calls"),
                KilnText.T("dev.systems.col_world"), "exe+"))
        {
            foreach (var s in list.Take(400))
            {
                ui.NextRow();
                var on = s.Enabled;
                if (ui.Checkbox("##" + s.Name, ref on)) ChangeOnTick(() => GameSystems.SetEnabled(s.Name, on));
                ui.NextColumn();
                ui.Text(s.Name);
                ui.NextColumn();
                ui.Text(s.Calls == 0 ? "" : (s.Milliseconds / secs).ToString("F3", CultureInfo.InvariantCulture));
                ui.NextColumn();
                ui.Text(s.Calls == 0 ? "" : (s.Calls / secs).ToString("F1", CultureInfo.InvariantCulture));
                ui.NextColumn();
                ui.Text(s.World);
                ui.NextColumn();
                ui.Text(s.Rva.ToString("x", CultureInfo.InvariantCulture));
            }
            ui.EndTable();
        }
    }

    internal static void ChangeOnTick(Action change)
    {
        if (Changes.Count >= 128) return;
        Changes.Enqueue(change);
    }

    internal static void RunChanges()
    {
        Services.RequireTickThread("developer tools changes");
        while (Changes.TryDequeue(out var change))
        {
            try { change(); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or InvalidOperationException)
            {
                KilnLog.Warn($"devtools: {e.Message}");
            }
        }
    }

    private static void DrawTypes(UiDraw ui)
    {
        if (!GameTypes.Available) { ui.TextWrapped(KilnText.T("dev.types.unavailable", ("status", GameTypes.Status))); return; }
        ui.InputText(KilnText.T("dev.types.search") + "##search", ref _typeFilter, 96);
        if (ui.BeginChild("list", 300 * ui.Scale, 0))
        {
            if (_typeFilter.Length >= 2)
                foreach (var t in GameTypes.Search(_typeFilter).Take(300))
                    if (ui.Selectable(t.QualifiedName, t == _selected)) _selected = t;
        }
        ui.EndChild();
        ui.SameLine();
        if (ui.BeginChild("detail", 0, 0))
        {
            if (_selected is { } s)
            {
                ui.Text(DescribeType(s.QualifiedName));
                if (s.Base is { } b && ui.Button(KilnText.T("dev.types.base", ("type", b.Name)) + "##base")) _selected = b;
            }
        }
        ui.EndChild();
    }
}

/// <summary>Started at the first service tick by Kiln (the AutoStart list in Kiln.Api).</summary>
internal static class DevToolsStartup
{
    static DevToolsStartup()
    {
        try
        {
            KilnDevTools.Start();
        }
        catch (Exception e) when (e is FileNotFoundException or FileLoadException or TypeLoadException or InvalidOperationException)
        {
            KilnLog.Warn($"devtools: not available: {e.Message}");
        }
    }
}
