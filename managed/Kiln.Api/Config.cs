// SPDX-License-Identifier: MIT
// Typed mod configs (Forge's ForgeConfigSpec / ModConfig): a mod declares a class, Kiln writes it as commented JSONC
// to <configDir>/<id>.json (kiln/config unless the profile names another configDir), a schema snapshot to
// <configDir>/.schema/<id>.json, keeps the user's values, validates and clamps them, reloads the file while the server runs
// and keeps a registry the dashboard can edit. Usage: docs/kiln/config.md.
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>What changed a config.</summary>
public enum ConfigChangeSource
{
    /// <summary>Someone edited the file.</summary>
    File = 0,
    /// <summary><see cref="ConfigFile.Set"/> (a mod, Kiln.Admin, a command).</summary>
    Api = 1,
    /// <summary>Client side: values of <see cref="SyncedAttribute"/> entries arrived from the server (Kiln.Network's
    /// config sync), or the local values came back after leaving it.</summary>
    Server = 2,
    /// <summary>A per-world config (<see cref="Config.RegisterWorld{T}"/>): the world changed, so the values of the new
    /// world's file (or the defaults) replaced the old world's.</summary>
    World = 3,
}

/// <summary>A config's values changed while the server runs (not raised for the first load). Posted on the tick
/// thread, after the new values are in place. Not cancelable.</summary>
public sealed class ConfigChangedEvent : KilnEvent
{
    internal ConfigChangedEvent(ConfigFile config, IReadOnlyList<string> changed, IReadOnlyList<string> pending,
        ConfigChangeSource source)
    {
        Config = config;
        Changed = changed;
        PendingRestart = pending;
        Source = source;
    }

    /// <summary>The config that changed.</summary>
    public ConfigFile Config { get; }
    /// <summary>The id of the mod that registered the config ("kiln" for Kiln's own).</summary>
    public string ModId => Config.ModId;

    /// <summary>Key paths ("pvp.enabled") whose running value changed.</summary>
    public IReadOnlyList<string> Changed { get; }

    /// <summary>Key paths marked <see cref="RequiresRestartAttribute"/> whose file value changed: the running value
    /// stays until the mod reloads.</summary>
    public IReadOnlyList<string> PendingRestart { get; }

    /// <summary>What changed the config.</summary>
    public ConfigChangeSource Source { get; }

    /// <summary>True when the key path (compared without regard to case) is in <see cref="Changed"/>.</summary>
    public bool Has(string path) => Changed.Contains(path, StringComparer.OrdinalIgnoreCase);

    /// <summary>The config id and the changed key paths, with the ones that wait for a restart, for logs.</summary>
    public override string ToString() =>
        $"{Config.Id}: {string.Join(", ", Changed)}{(PendingRestart.Count > 0 ? $" (after restart: {string.Join(", ", PendingRestart)})" : "")}";
}

/// <summary>One entry of a config, as of now. <c>Path</c> is the dotted key path ("pvp.enabled"); <c>Type</c> is
/// "bool", "int", "float", "string", "enum", "duration" or "list&lt;...&gt;"; <c>Value</c> is the running value and
/// <c>FileValue</c> the value in the file (they differ while a restart is pending).</summary>
/// <param name="Path">The dotted key path ("pvp.enabled").</param>
/// <param name="Type">"bool", "int", "float", "string", "enum", "duration" or "list&lt;...&gt;".</param>
/// <param name="Comment">The text of the entry's <see cref="CommentAttribute"/>; null when it has none.</param>
/// <param name="Default">The default value.</param>
/// <param name="Value">The running value.</param>
/// <param name="FileValue">The value in the file; it differs from <paramref name="Value"/> while a restart is
/// pending.</param>
/// <param name="Min">The lowest allowed value of a number or duration (its <see cref="RangeAttribute"/>); null when
/// there is none. With <see cref="SoftMin"/> only where a slider starts: lower values are allowed.</param>
/// <param name="Max">The highest allowed value; null when there is none. With <see cref="SoftMax"/> only where a
/// slider ends: higher values are allowed.</param>
/// <param name="Options">The names an enum entry (or a list of enums) accepts; empty for any other entry.</param>
/// <param name="RequiresRestart">The entry has <see cref="RequiresRestartAttribute"/>.</param>
/// <param name="Synced">The entry is marked <see cref="SyncedAttribute"/> (or sits in a section that is).</param>
public sealed record ConfigEntry(string Path, string Type, string? Comment, object? Default, object? Value, object? FileValue,
    double? Min, double? Max, IReadOnlyList<string> Options, bool RequiresRestart, bool Synced)
{
    /// <summary>The running value came from the server (client side, while connected; see
    /// <see cref="ConfigFile.IsFromServer"/>). <c>FileValue</c> is then this game's own value, which comes back on leave.</summary>
    public bool FromServer { get; init; }

    /// <summary>The author's <see cref="PersonalAttribute"/> hint on the entry, a section around it or the config class:
    /// null when there is none, "" when it gives no reason, else the reason. A hint for a server's admin only: a server
    /// that locks settings can still send this entry. Mod API 0.2.56.</summary>
    public string? Personal { get; init; }

    /// <summary>The entry is marked <c>[Personal(ServerReads = true)]</c>: a player's game sends its value to the server
    /// it joins, whose mods read it (<see cref="ConfigFile.PlayerValue"/>). Since 0.2.0-dev.33.28.</summary>
    public bool ServerReads { get; init; }

    /// <summary>What the entry needs to be used (<see cref="ShowWhenAttribute"/>): the conditions of the sections around it, the
    /// outermost first, then its own; all of them have to hold. Empty when there is none, or it was not valid. Kiln's settings
    /// form hides the entry (or greys it out) while one does not hold; <see cref="ConfigFile.IsUsed"/> answers for a page
    /// of your own. Display only. Since 0.2.0-dev.33.42 (mod API 0.2.82).</summary>
    public IReadOnlyList<ConfigCondition> ShowWhen { get; init; } = [];

    /// <summary>The slider step of the entry's <see cref="RangeAttribute"/> (<c>[Range(min, max, step)]</c>): editors
    /// move a slider from <see cref="Min"/> in steps of this size. Null when there is none or it does not suit the
    /// entry (not a positive finite number, larger than <c>Max - Min</c>, too small to change a value of the range,
    /// not whole for an "int" entry or one whose <see cref="Min"/> is not whole; only "int" and "float" entries have
    /// one). Editor metadata only: values typed, read from the file or set in code are not rounded to it.</summary>
    public double? Step { get; init; }

    /// <summary>The low end of the entry's <see cref="RangeAttribute"/> is soft (<see cref="RangeAttribute.SoftMin"/>):
    /// <see cref="Min"/> is where a slider stops, not a limit; values below it are allowed. Mod API 0.2.26.</summary>
    public bool SoftMin { get; init; }

    /// <summary>The high end of the entry's <see cref="RangeAttribute"/> is soft (<see cref="RangeAttribute.SoftMax"/>):
    /// <see cref="Max"/> is where a slider stops, not a limit; values above it are allowed. Mod API 0.2.26.</summary>
    public bool SoftMax { get; init; }

    /// <summary>The unit of an "int" or "float" entry (<see cref="RangeAttribute.Unit"/>: "m", "%"), trimmed; null when it
    /// has none or it was not valid. Kiln's settings form writes it after the entry's numbers. Display only. Since
    /// 0.2.0-dev.32.2 (mod API 0.2.35).</summary>
    public string? Unit { get; init; }

    // The option tags below are Kiln's own (its settings form, Kiln.Ui), not public API: three parallel lists are not the
    // shape to keep for good. When code outside Kiln needs an option's colour or item, it gets one per-option type instead.

    /// <summary>The <see cref="SwatchAttribute"/> colours of the enum's options as "#RRGGBB" (upper case), in the order of
    /// <see cref="Options"/>: empty when no option has one, else one per option, null for an option without one (or with a
    /// colour that is not valid). Kiln's settings form draws the entry as swatches only when none is null.</summary>
    internal IReadOnlyList<string?> OptionColors { get; init; } = [];

    /// <summary>The <see cref="ItemIconAttribute"/> items of the enum's options (a debug name or an id, trimmed, as the mod
    /// wrote it), in the order of <see cref="Options"/>: empty when no option has one, else one per option, null for an
    /// option without one. Whether Kiln knows the item is decided where it is drawn: Kiln's settings form draws the entry
    /// as item slots only when none is null and every item is known.</summary>
    internal IReadOnlyList<string?> OptionItems { get; init; } = [];

    /// <summary>The entry has <see cref="ItemPickerAttribute"/> and is of a type that can hold items: the categories it offers
    /// (trimmed, as the mod wrote them; empty: every item). Null: no item picker.</summary>
    internal IReadOnlyList<string>? ItemCategories { get; init; }

    /// <summary>With <see cref="ItemCategories"/>: the entry holds item ids as numbers, not texts.</summary>
    internal bool ItemIds { get; init; }

    /// <summary>The setting's optional local PNG or sprite-sheet preview (<see cref="PreviewImageAttribute"/>); null when
    /// none is declared or the attribute is invalid. Display only; never written to the config file or schema snapshot.</summary>
    public ConfigPreview? Preview { get; init; }

    /// <summary>The <see cref="PreviewImageAttribute"/> metadata of the enum's options in <see cref="Options"/>' order:
    /// empty when no option has one, else one per option (null for an option without one or with an invalid one).</summary>
#pragma warning disable KILNX033
    internal IReadOnlyList<ConfigPreview?> OptionPreviews { get; init; } = [];
#pragma warning restore KILNX033

    /// <summary>The preview declared on enum <paramref name="option"/> (matched by option name, case-insensitive), or
    /// <see cref="Preview"/> when the option has none; null when neither declares a valid preview.</summary>
    public ConfigPreview? PreviewFor(string option)
    {
        if (!string.IsNullOrEmpty(option) && OptionPreviews.Count == Options.Count)
            for (var i = 0; i < Options.Count; i++)
                if (string.Equals(Options[i], option, StringComparison.OrdinalIgnoreCase))
                    return OptionPreviews[i] ?? Preview;
        return Preview;
    }

    /// <summary>True when the file's value differs from the running one, so the change waits for a reload or restart.
    /// Never true for a value that came from the server.</summary>
    public bool PendingRestart => !FromServer && !ConfigSchema.ValueEquals(Value, FileValue);
}

/// <summary>A registered config file (see <see cref="Config"/>). Members that change state run on the tick thread.</summary>
public abstract partial class ConfigFile
{
    private readonly List<ConfigNode> _nodes;
    private readonly List<(ConfigNode Node, ConfigNode[] Chain)> _values = new();
    private readonly Dictionary<string, (ConfigNode Node, ConfigNode[] Chain)> _byPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, object?> _file = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, List<(string Key, string Raw)>> _unknown = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(Action<ConfigChangedEvent> Handler, ModContext? Owner)> _handlers = new();
    // Client side, while connected to a Kiln server: [Synced] entries whose running value is the server's (path ->
    // the server's value). Tick thread; _serverPaths is the snapshot other threads read.
    private readonly Dictionary<string, object?> _server = new(StringComparer.OrdinalIgnoreCase);
    private volatile string[] _serverPaths = [];
    private string? _lastText;
    private string? _lastBadText;
    // Publish the stamp and the actual text together for the off-tick look, including text we refused.
    // After a bad edit the last good text would be the wrong thing to compare a repair against.
    internal sealed record DiskVersion((long Ticks, long Length) Stamp, string Text);
    internal volatile DiskVersion? Seen;
    internal (long Ticks, long Length) Stamp => Seen?.Stamp ?? default;
    internal string? SignalledPath, RecheckPath;
    internal readonly ModContext? Owner;

    private protected ConfigFile(ModContext? owner, string id, ConfigKind kind, Type type, object value, bool perWorld = false)
    {
        Owner = owner;
        Id = id;
        ModId = owner?.Info.Id ?? "kiln";
        Kind = kind;
        Type = type;
        _value = value;
        PerWorld = perWorld;
        FilePath = perWorld ? "" : System.IO.Path.Combine(KilnPaths.Config, id + ".json");
        var defaults = Activator.CreateInstance(type)!;
        _nodes = ConfigSchema.Build(type, defaults, _tagWarnings);
        Collect(_nodes, []);
        _initialized = true;
    }

    private void Collect(List<ConfigNode> nodes, ConfigNode[] chain)
    {
        foreach (var n in nodes)
        {
            if (n.IsSection) Collect(n.Children, [.. chain, n]);
            else
            {
                if (n.Condition is not null || Array.Exists(chain, s => s.Condition is not null))
                    n.Conditions = Array.AsReadOnly(Conditions(n, chain).ToArray());
                _values.Add((n, chain));
                _byPath[n.Path] = (n, chain);
            }
        }
    }

    /// <summary>The file name without ".json": "&lt;modid&gt;", "&lt;modid&gt;-server", "&lt;modid&gt;-&lt;name&gt;".</summary>
    public string Id { get; }

    /// <summary>The mod that registered it ("kiln" for Kiln's own).</summary>
    public string ModId { get; }

    /// <summary>The kind of config: where it applies and which file it is.</summary>
    public ConfigKind Kind { get; }

    /// <summary>The config class.</summary>
    public Type Type { get; }

    /// <summary>Full path of the JSONC file. A per-world config (<see cref="PerWorld"/>) has the file of the world that
    /// is open now, and an empty path while no world is (its values are the defaults, in memory only).</summary>
    public string FilePath { get; internal set; }

    /// <summary>The config belongs to a world (<see cref="Config.RegisterWorld{T}"/>): its file lies in the world's
    /// sidecar folder beside <c>WorldData</c> (<c>kiln/data/worlds/&lt;world id&gt;/config/&lt;id&gt;.json</c>) and its values
    /// follow the world that is open.</summary>
    public bool PerWorld { get; }

    /// <summary>Per-world configs: the id of the world whose file is loaded, or null (no world open yet).</summary>
    public string? WorldId => WorldDirectory is { } d ? System.IO.Path.GetFileName(d) : null;

    /// <summary>Per-world configs: the world's sidecar folder, or null.</summary>
    internal string? WorldDirectory { get; private set; }

    /// <summary>The live config object (the mod's <c>Value</c>).</summary>
    private readonly object _value;
    private readonly bool _initialized;
    internal bool RegistryInputOnly;
    internal object ValueObject { get { if (_initialized) RegistryContext.Observe(this); return _value; } }

    /// <summary>When the file was last read (UTC); null before.</summary>
    public DateTime? LoadedAt { get; private set; }

    /// <summary>Why the last read of the file was refused (bad JSON), or null.</summary>
    public string? LastError { get; private set; }

    /// <summary>Why the last write of the file failed ("cannot write", the file and the reason: a read-only folder, a
    /// full disk), or null when the last write succeeded or nothing was written yet. <see cref="Set"/> and
    /// <see cref="Save"/> do not throw for it: look here after them when you tell a player "saved".
    /// <see cref="TrySet"/> answers false instead. Since 0.2.0-dev.28.</summary>
    public string? LastWriteError { get; private set; }

    // Set or Save changed the file's values and the write failed: the file on disk is behind them until a write succeeds.
    private bool _unsaved;

    /// <summary>Corrections made at the last read (out-of-range values clamped, bad values replaced).</summary>
    public IReadOnlyList<string> Warnings { get; private set; } = [];

    /// <summary>Raised on the tick thread after values changed (file edit or <see cref="Set"/>), in the context of the
    /// mod that added the handler. Also posted on the bus as <see cref="ConfigChangedEvent"/>. Not in
    /// <see cref="Mod.OnBoot"/> (the boot author's instance is gone before the first change): add it in OnLoad. A handler added
    /// from the mod's own thread is the mod's too, and code of a mod that has unloaded adds nothing (since 1.0).</summary>
    public event Action<ConfigChangedEvent>? Changed
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: the code that adds it
        add
        {
            if (value is null) return;
            var calling = ModContext.CurrentMod is null ? System.Reflection.Assembly.GetCallingAssembly() : null;
            if (!Events.TryOwner("ConfigFile.Changed", calling, value, out var mod)) return;
            if (RegistryInputOnly) throw new RegistryContextException(RegistryContextError.ReadOnly, "registry input snapshots are read-only; register live settings in OnLoad");
            if (Game.InBoot) throw new InvalidOperationException(Game.NotInBoot("ConfigFile.Changed"));
            if (ModContext.LateCall("ConfigFile.Changed", mod)) return;  // the retired instance, after the checks above
            void Add() { lock (_handlers) _handlers.Add((value, mod)); }
            if (mod is null || ReferenceEquals(mod, Owner)) Add();  // its own config goes with it
            else if (!mod.TryRegister(Add, () => RemoveHandlersOf(mod), HandlersCleanup(this, mod))) ModContext.LateCall("ConfigFile.Changed", mod);
        }
        remove
        {
            if (value is null) return;
            lock (_handlers)
            {
                var i = _handlers.FindLastIndex(h => h.Handler == value);
                if (i >= 0) _handlers.RemoveAt(i);
            }
        }
    }

    private void RemoveHandlersOf(ModContext mod) { lock (_handlers) _handlers.RemoveAll(h => ReferenceEquals(h.Owner, mod)); }

    // The handler's mod (a library, say) can stay loaded longer than the mod whose config this is: what it runs at its unload holds
    // the config weakly, or the config's mod could not be collected. A method of its own, so the closure does not hold the file.
    private static Action HandlersCleanup(ConfigFile file, ModContext mod)
    {
        var weak = new WeakReference<ConfigFile>(file);
        return () =>
        {
            if (weak.TryGetTarget(out var config)) config.RemoveHandlersOf(mod);
        };
    }

    /// <summary>How many handlers <see cref="Changed"/> holds (tests).</summary>
    internal int ChangedHandlers { get { lock (_handlers) return _handlers.Count; } }

    /// <summary>Every entry with its running and file value.</summary>
    public IReadOnlyList<ConfigEntry> Entries =>
        _values.Select(v => Entry(v.Node, v.Chain)).ToArray();

    /// <summary>Whether the entry at <paramref name="path"/> is used now (<see cref="ShowWhenAttribute"/>): every condition in its
    /// <see cref="ConfigEntry.ShowWhen"/> holds, and so do those of the settings they name. Always true for an entry without
    /// one. Since 0.2.0-dev.33.42 (mod API 0.2.82).</summary>
    /// <param name="path">The entry's key path.</param>
    /// <param name="valueOf">The value a setting has, by its key path, for a page that shows values not saved yet; null: the
    /// running values.</param>
    /// <exception cref="KeyNotFoundException">unknown path</exception>
    public bool IsUsed(string path, Func<string, object?>? valueOf = null)
    {
        return Unmet(Find(path).Node, valueOf ?? Get) is null;
    }

    /// <summary>The first condition that does not hold for the entry (its own and its sections', then those of the settings they
    /// name), and whether the entry is left out rather than greyed out for it; null: it is used. (Kiln.Ui)</summary>
    internal (ConfigCondition Needs, bool Hidden)? UnmetCondition(string path, Func<string, object?> valueOf) =>
        _byPath.TryGetValue(path, out var e) ? Unmet(e.Node, valueOf) : null;

    // A condition names a sibling. Its enclosing sections have already been checked, so follow only the sibling's
    // own condition. Recursing into each sibling's sections would multiply the work with every level of nesting.
    private (ConfigCondition Needs, bool Hidden)? Unmet(ConfigNode node, Func<string, object?> valueOf)
    {
        ConfigCondition? first = null;
        for (var i = 0; i < node.Conditions.Count; i++)
        {
            var condition = node.Conditions[i];
            var next = condition;
            ConfigCondition? unmet = null;
            // ResolveConditions removes cycles. Bound the walk also for ambiguous dotted [ConfigKey] paths.
            for (var left = _values.Count; unmet is null && left > 0; left--)
            {
                if (!next.Holds(valueOf(next.Path))) unmet = next;
                else if (_byPath.TryGetValue(next.Path, out var other) && other.Node.Condition is { } sibling) next = sibling;
                else break;
            }
            if (unmet is null) continue;
            first ??= unmet;
            if (!condition.Greyed) return (first, true);
        }
        return first is null ? null : (first, false);
    }

    /// <summary>The entry's own [ShowWhen], without those of the sections around it; null: none. (Kiln.Ui)</summary>
    internal ConfigCondition? OwnCondition(string path) => _byPath.TryGetValue(path, out var e) ? e.Node.Condition : null;

    private static IEnumerable<ConfigCondition> Conditions(ConfigNode node, ConfigNode[] chain)
    {
        foreach (var s in chain)
            if (s.Condition is { } c) yield return c;
        if (node.Condition is { } own) yield return own;
    }

    /// <summary>The section at <paramref name="path"/> starts closed (<see cref="CollapsedAttribute"/>). (Kiln.Ui)</summary>
    internal bool StartsClosed(string path) =>
        Sections(_nodes).Any(s => s.Collapsed && string.Equals(s.Path, path, StringComparison.OrdinalIgnoreCase));

    /// <summary>Key paths waiting for a restart (file value differs from the running value).</summary>
    public IReadOnlyList<string> PendingRestart => Entries.Where(e => e.PendingRestart).Select(e => e.Path).ToArray();

    /// <summary>Client side: the key paths whose running value is the server's ([Synced] entries of a server or common
    /// config, while connected to a Kiln server). They are read-only meanwhile; the local values come back on leave.
    /// Any thread.</summary>
    public IReadOnlyList<string> ServerValues => _serverPaths;

    /// <summary>Whether <paramref name="path"/>'s running value is the server's (see <see cref="ServerValues"/>).</summary>
    public bool IsFromServer(string path) => Array.Exists(_serverPaths, p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));

    /// <summary>The running value at <paramref name="path"/>. <exception cref="KeyNotFoundException">unknown path</exception></summary>
    public object? Get(string path)
    {
        var (node, chain) = Find(path);
        return node.Get(Holder(chain));
    }

    /// <summary>Like <see cref="TrySet"/>, but throws <see cref="ArgumentException"/> when the value is refused. A
    /// file that cannot be written does not stop it, as before 0.2.0-dev.28: the value applies for this session, the
    /// failure is logged, and <see cref="LastWriteError"/> says why the file does not hold it. Use
    /// <see cref="TrySet"/> where the caller must know the value was saved.</summary>
    public void Set(string path, object? value)
    {
        if (RegistryInputOnly) throw new RegistryContextException(RegistryContextError.ReadOnly, "registry input snapshots are read-only; register live settings in OnLoad");
        if (Game.InBoot) throw new InvalidOperationException(Game.NotInBoot("ConfigFile.Set"));
        Game.AssertTickThread();
        if (!TrySetCore(path, value, strict: false, out var error)) throw new ArgumentException(error, nameof(value));
    }

    /// <summary>Changes one entry: validates it (out of range is refused, not clamped), applies it (unless it
    /// requires a restart: then only the file changes), writes the file and raises <see cref="Changed"/>.
    /// <paramref name="value"/>: a CLR value, a <see cref="JsonElement"/>/<see cref="JsonNode"/> or text ("12",
    /// "on", "Hard", "5m", "[1, 2]"). True means the value is set and the file holds it. All or nothing: when it
    /// returns false it has changed nothing. That includes a file that cannot be written
    /// (<paramref name="error"/> then says "cannot write" and why): the entry keeps its running value and its file
    /// value, and <see cref="Changed"/> is not raised. Tick thread; not in <see cref="Mod.OnBoot"/>.</summary>
    public bool TrySet(string path, object? value, out string error)
    {
        if (RegistryInputOnly) throw new RegistryContextException(RegistryContextError.ReadOnly, "registry input snapshots are read-only; register live settings in OnLoad");
        if (Game.InBoot) throw new InvalidOperationException(Game.NotInBoot("ConfigFile.Set"));
        Game.AssertTickThread();
        return TrySetCore(path, value, strict: true, out error);
    }

    // A menu edit can reach the tick before the watcher has seen a save from the launcher or a text editor.
    // TrySet writes the whole config. Take the other values from disk first, even for an edit with the same
    // length and timestamp. A broken or locked file must survive for its writer to finish or repair.
    internal bool TrySetFromMenu(string path, object value, out string error)
    {
        Game.AssertTickThread();
        if (FilePath.Length > 0)
        {
            var stamp = ReadStamp();
            string? text = null;
            try { text = File.ReadAllText(FilePath); }
            catch (FileNotFoundException) { }      // TrySet can still create a missing file
            catch (DirectoryNotFoundException) { }
            if (text is not null && (text != _lastText || LastError is not null))
            {
                _readStamp = stamp;
                Apply(text, initial: false, write: false);
                if (LastError is { } problem)
                {
                    error = $"{Id}: cannot save '{path}': {problem}";
                    return false;
                }
            }
        }
        return TrySet(path, value, out error);
    }

    // strict (TrySet): a write that fails takes the change back and answers false. Not strict (Set): the change stays
    // for this session, as it always did, and the answer is true.
    private bool TrySetCore(string path, object? value, bool strict, out string error)
    {
        if (!_byPath.TryGetValue(path ?? "", out var entry))
        {
            error = $"{Id} has no entry '{path}'";
            return false;
        }
        var (node, chain) = entry;
        if (_server.ContainsKey(node.Path))
        {
            error = $"{Id}: '{node.Path}' is the server's value while you are connected (synced); it can be changed after leaving";
            return false;
        }
        if (!ConfigSchema.FromObject(node, value, out var v, out error)) return false;
        var holder = Holder(chain);
        var running = node.Get(holder);
        var inFile = _file.TryGetValue(node.Path, out var before);
        if (ConfigSchema.ValueEquals(before, v) && (node.RequiresRestart || ConfigSchema.ValueEquals(running, v)))
        {
            // nothing to change; but a value an earlier Set or Save could not write is not in the file, and TrySet
            // does not say it is
            if (!strict || !_unsaved || TryWrite(out var again)) return true;
            error = $"{Id}: '{node.Path}' holds that value for this session, but it is not saved: {again}";
            return false;
        }
        _file[node.Path] = ConfigSchema.Copy(node, v);
        IReadOnlyList<string> changed = [], pending = [];
        if (node.RequiresRestart && !ConfigSchema.ValueEquals(running, v)) pending = [node.Path];
        else if (!ConfigSchema.ValueEquals(running, v))
        {
            node.Set(holder, v);
            changed = [node.Path];
        }
        if (!TryWrite(out var failure))
        {
            if (strict)
            {
                // all or nothing: a value the file does not hold would be gone at the next start, while the caller
                // was told it is set. The entry goes back to what it was, in the game and in the file's values.
                if (changed.Count > 0) node.Set(holder, running);
                if (inFile) _file[node.Path] = before;
                else _file.Remove(node.Path);
                error = $"{Id}: '{node.Path}' was not changed: {failure}";
                return false;
            }
            _unsaved = true;  // Set: the value applies for this session; LastWriteError says why the file lacks it
        }
        Log(LogLevel.Info, $"config {Id}: {node.Path} = {ConfigSchema.Format(node, v)}{(pending.Count > 0 ? " (applies after a restart)" : "")}");
        Raise(changed, pending, ConfigChangeSource.Api);
        return true;
    }

    /// <summary>Writes the running values into the file (after the mod changed its <c>Value</c> in code). Entries
    /// waiting for a restart keep their file value. A file that cannot be written does not make it throw: the failure
    /// is logged, <see cref="LastWriteError"/> says why (it is null after a write that succeeded), the running values
    /// stay and a later <c>Save</c> writes them. Tick thread; not in <see cref="Mod.OnBoot"/>.</summary>
    public void Save()
    {
        if (RegistryInputOnly) throw new RegistryContextException(RegistryContextError.ReadOnly, "registry input snapshots are read-only; register live settings in OnLoad");
        if (Game.InBoot) throw new InvalidOperationException(Game.NotInBoot("ConfigFile.Save"));
        Game.AssertTickThread();
        foreach (var (node, chain) in _values)
        {
            if (_server.ContainsKey(node.Path)) continue;  // the server's value: the file keeps this game's own
            var running = node.Get(Holder(chain));
            var pending = node.RequiresRestart && _file.TryGetValue(node.Path, out var fv) && !ConfigSchema.ValueEquals(fv, running);
            if (!pending) _file[node.Path] = ConfigSchema.Copy(node, running);
        }
        if (!TryWrite(out _)) _unsaved = true;
    }

    /// <summary>Reads the file now (Kiln also does this by itself when the file changes). Tick thread; not in
    /// <see cref="Mod.OnBoot"/>.</summary>
    public void Reload()
    {
        if (RegistryInputOnly) throw new RegistryContextException(RegistryContextError.ReadOnly, "registry input snapshots are read-only; register live settings in OnLoad");
        if (Game.InBoot) throw new InvalidOperationException(Game.NotInBoot("ConfigFile.Reload"));
        Game.AssertTickThread();
        Load(initial: false, force: true);
    }

    /// <summary>The schema and values as JSON (for the dashboard and an in-game editor).</summary>
    public JsonObject Schema()
    {
        var entries = new JsonArray();
        foreach (var (node, chain) in _values)
        {
            var e = Entry(node, chain);
            var o = new JsonObject
            {
                ["path"] = e.Path,
                ["type"] = e.Type,
                ["comment"] = e.Comment,
                ["default"] = ConfigSchema.ToJson(node, e.Default),
                ["value"] = ConfigSchema.ToJson(node, e.Value),
                ["requiresRestart"] = e.RequiresRestart,
                ["synced"] = e.Synced,
            };
            if (e.PendingRestart || e.FromServer) o["fileValue"] = ConfigSchema.ToJson(node, e.FileValue);
            if (e.FromServer) o["fromServer"] = true;
            if (e.Personal is { } personal) o["personal"] = personal;
            if (e.ServerReads) o["serverReads"] = true;
            if (ConditionJson(node) is { } needs) o["showWhen"] = needs;
            if (e.Min is { } min) o["min"] = min;
            if (e.Max is { } max) o["max"] = max;
            if (e.Step is { } step) o["step"] = step;
            if (e.SoftMin) o["softMin"] = true;
            if (e.SoftMax) o["softMax"] = true;
            if (e.Options.Count > 0) o["options"] = new JsonArray([.. e.Options.Select(x => (JsonNode)x)]);
            entries.Add(o);
        }
        var sections = new JsonArray();
        foreach (var s in Sections(_nodes)) sections.Add(SectionJson(s));
        return new JsonObject
        {
            ["id"] = Id,
            ["mod"] = ModId,
            ["kind"] = Kind.ToString().ToLowerInvariant(),
            ["file"] = FilePath,
            ["perWorld"] = PerWorld,
            ["world"] = WorldId,
            ["loadedAt"] = LoadedAt?.ToString("O"),
            ["error"] = LastError,
            ["warnings"] = new JsonArray([.. Warnings.Select(w => (JsonNode)w)]),
            ["sections"] = sections,
            ["entries"] = entries,
        };
    }

    /// <summary><see cref="Schema"/> as JSON text, indented unless <paramref name="indented"/> is false.</summary>
    public string SchemaJson(bool indented = true) => Schema().ToJsonString(new JsonSerializerOptions { WriteIndented = indented });

    /// <summary>The offline schema snapshot (schema/config-schema.schema.json): <see cref="Schema"/> without values,
    /// for the launcher to edit the file while the game is not running. Kiln writes it to
    /// <c>&lt;configDir&gt;/.schema/&lt;id&gt;.json</c> on <see cref="Config.Register{T}"/>.</summary>
    public JsonObject SchemaSnapshot()
    {
        var entries = new JsonArray();
        foreach (var (node, _) in _values)
        {
            var o = new JsonObject
            {
                ["path"] = node.Path,
                ["type"] = node.TypeName,
                ["comment"] = node.Comment,
                ["default"] = ConfigSchema.ToJson(node, node.Default),
                ["requiresRestart"] = node.RequiresRestart,
                ["synced"] = node.Synced,
            };
            if (node.Personal is { } personal) o["personal"] = personal;
            if (node.ServerReads) o["serverReads"] = true;
            if (ConditionJson(node) is { } needs) o["showWhen"] = needs;
            if (node.Min is { } min) o["min"] = min;
            if (node.Max is { } max) o["max"] = max;
            if (node.Step is { } step) o["step"] = step;
            if (node.SoftMin) o["softMin"] = true;
            if (node.SoftMax) o["softMax"] = true;
            if (node.Options.Length > 0) o["options"] = new JsonArray([.. node.Options.Select(x => (JsonNode)x)]);
            entries.Add(o);
        }
        var sections = new JsonArray();
        foreach (var sec in Sections(_nodes)) sections.Add(SectionJson(sec));
        return new JsonObject
        {
            ["format"] = 1,
            ["source"] = "kiln",
            ["file"] = Id + ".json",
            ["valueFormat"] = "jsonc",
            ["id"] = Id,
            ["mod"] = ModId,
            ["modVersion"] = Owner?.Info.Version,
            ["kind"] = Kind.ToString().ToLowerInvariant(),
            ["kiln"] = Kiln.Backend.Current.Version,
            ["sections"] = sections,
            ["entries"] = entries,
        };
    }

    /// <summary><c>&lt;configDir&gt;/.schema/&lt;id&gt;.json</c> (contracts.md 5.5).</summary>
    public string SnapshotPath => System.IO.Path.Combine(System.IO.Path.GetDirectoryName(FilePath)!, ".schema", Id + ".json");

    /// <summary>Writes the snapshot atomically unless the file already holds the same schema (its
    /// <c>schemaHash</c>, a sha256 of everything but <c>written</c>): a reload with an unchanged config class leaves
    /// it alone; a changed class or mod version rewrites it.</summary>
    internal bool WriteSnapshot() => WriteSnapshot(SnapshotPath);

    private bool WriteSnapshot(string file)
    {
        var snap = SchemaSnapshot();
        var hash = "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(snap.ToJsonString(ConfigSchema.JsonText))));
        try
        {
            if (File.Exists(file) && JsonNode.Parse(File.ReadAllText(file)) is JsonObject old &&
                old["schemaHash"]?.GetValue<string>() == hash)
                return false;
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidOperationException or UnauthorizedAccessException
                                      or ArgumentException or FormatException)
        {
            // unreadable: write it again
        }
        _earlierLines ??= EarlierLines();  // the record of what the file may still say goes now
        snap["written"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
        snap["schemaHash"] = hash;
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
            File.WriteAllText(file + ".tmp", snap.ToJsonString(new JsonSerializerOptions(ConfigSchema.JsonText) { WriteIndented = true }) + "\n",
                new UTF8Encoding(false));
            File.Move(file + ".tmp", file, overwrite: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log(LogLevel.Warn, $"config {Id}: cannot write its schema snapshot {file}: {e.Message}");
            return false;
        }
    }

    /// <summary>The running values as a JSON object (only <see cref="SyncedAttribute"/> entries with
    /// <paramref name="syncedOnly"/>): what a server would send its clients.</summary>
    public string ValuesJson(bool syncedOnly = false) => ValuesJson(syncedOnly ? static (string _, bool synced) => synced : null);

    /// <summary>The running values of the entries <paramref name="include"/> (path, synced) takes, as a JSON object; all of
    /// them when it is null. Locked settings (Kiln.Network's config sync) send what the server's rules lock.</summary>
    internal string ValuesJson(Func<string, bool, bool>? include)
    {
        var root = new JsonObject();
        foreach (var (node, chain) in _values)
        {
            if (include is not null && !include(node.Path, node.Synced)) continue;
            var o = root;
            foreach (var s in chain)
            {
                if (o[s.Key] is not JsonObject child) o[s.Key] = child = new JsonObject();
                o = child;
            }
            o[node.Key] = ConfigSchema.ToJson(node, node.Get(Holder(chain)));
        }
        return root.ToJsonString();
    }

    /// <summary>The values marked <see cref="SyncedAttribute"/>, as JSON.</summary>
    public string SyncedValuesJson() => ValuesJson(syncedOnly: true);

    /// <summary>The id, the kind and the file path, for logs.</summary>
    public override string ToString() => $"{Id} ({Kind}, {FilePath})";

    // ---------------------------------------------------------------------------------------- internals ----------

    private JsonObject SectionJson(ConfigNode s)
    {
        var o = new JsonObject { ["path"] = s.Path, ["comment"] = s.Comment, ["synced"] = s.Synced };
        if (s.Personal is { } personal) o["personal"] = personal;
        if (s.Collapsed) o["collapsed"] = true;
        if (ConditionJson(s) is { } needs) o["showWhen"] = needs;
        return o;
    }

    // [ShowWhen] of an entry or a section, its own only (a reader adds the sections'); the values as they stand in the file
    private JsonObject? ConditionJson(ConfigNode node)
    {
        if (node.Condition is not { } c || !_byPath.TryGetValue(c.Path, out var other)) return null;
        var o = new JsonObject
        {
            ["path"] = c.Path,
            ["values"] = new JsonArray([.. c.Values.Select(v => ConfigSchema.ToJson(other.Node, v))]),
        };
        if (c.Greyed) o["greyed"] = true;
        return o;
    }

    private static IEnumerable<ConfigNode> Sections(IEnumerable<ConfigNode> nodes) =>
        nodes.Where(n => n.IsSection).SelectMany(n => new[] { n }.Concat(Sections(n.Children)));

    private (ConfigNode Node, ConfigNode[] Chain) Find(string path) =>
        _byPath.TryGetValue(path ?? "", out var e) ? e : throw new KeyNotFoundException($"{Id} has no entry '{path}'");

    private ConfigEntry Entry(ConfigNode node, ConfigNode[] chain)
    {
        var running = node.Get(Holder(chain));
        var file = _file.TryGetValue(node.Path, out var f) ? f : running;
        return new ConfigEntry(node.Path, node.TypeName, node.Comment, node.Default, running, file, node.Min, node.Max,
            node.Options, node.RequiresRestart, node.Synced)
        {
            ShowWhen = node.Conditions,
            FromServer = IsFromServer(node.Path), Personal = node.Personal, ServerReads = node.ServerReads, Step = node.Step, SoftMin = node.SoftMin, SoftMax = node.SoftMax,
#pragma warning disable KILNX033 // the display tags of mod API 0.2.35 and setting previews
            Unit = node.Unit, Preview = node.Preview, OptionPreviews = node.OptionPreviews,
#pragma warning restore KILNX033
            OptionColors = node.OptionColors, OptionItems = node.OptionItems, ItemCategories = node.ItemCategories, ItemIds = node.ItemIds,
        };
    }

    /// <summary>The object holding a value: the config object or one of its sections (created when null).</summary>
    private object Holder(ConfigNode[] chain)
    {
        var o = ValueObject;
        foreach (var s in chain)
        {
            var child = s.Get(o);
            if (child is null)
            {
                child = Activator.CreateInstance(s.ClrType)!;
                s.Set(o, child);
            }
            o = child;
        }
        return o;
    }

    /// <summary>Reads (or creates) the file, applies its values, rewrites it in canonical form when needed.
    /// <paramref name="adopted"/>: what the mod's OnBoot read of this file (<see cref="LoadForBoot"/>); while the file is unchanged
    /// since, its text is used and the file is not read again.</summary>
    internal void Load(bool initial, Config.BootRead? adopted = null, bool force = false)
    {
        if (FilePath.Length == 0) return;  // a per-world config while no world is open: the defaults, in memory
        if (adopted is not null)
        {
            // OnBoot could not read the file: it is there, so it is no missing file to write from the defaults. Read it again now.
            if (adopted.Unreadable)
                Log(LogLevel.Warn, $"config {Id}: the mod's OnBoot could not read {FilePath} and used the defaults; reading the file again");
            else if (adopted.Stamp == ReadStamp())
            {
                if (adopted.Text is null) LoadMissing(initial, write: true);
                else Apply(adopted.Text, initial, write: true);
                return;
            }
            else Log(LogLevel.Warn, $"config {Id}: {FilePath} changed after the mod's OnBoot read it; OnBoot used the earlier values, from now on the file's apply");
        }
        if (ReadText(initial, write: true, out _) is { } text) Apply(text, initial, write: true, force);
    }

    /// <summary>OnBoot (the boot thread, before the first tick): the file's values (or the defaults when there is none) without writing
    /// anything; what was read, for the runtime registration to take over. A file that cannot be read is no missing file: OnBoot has
    /// the defaults in memory, and the runtime registration reads the file again instead of writing it.</summary>
    internal Config.BootRead LoadForBoot()
    {
        string? text = null;
        var unreadable = false;
        if (FilePath.Length > 0 && ReadText(initial: true, write: false, out unreadable) is { } t)
        {
            text = t;
            Apply(t, initial: true, write: false);
        }
        if (unreadable)
            Log(LogLevel.Warn, $"config {Id}: OnBoot uses the defaults in memory; {FilePath} is left as it is and read again when the mod loads");
        return new Config.BootRead(ModId, text, text is null ? ReadStamp() : Stamp, BootFrame.Current, unreadable);
    }

    // The file's text; null when there is none (the running values become the file's, written when `write`) or it cannot be read
    // (`unreadable`: logged, nothing written, the stamp cleared so the next poll reads it again).
    private string? ReadText(bool initial, bool write, out bool unreadable)
    {
        unreadable = false;
        try
        {
            if (!File.Exists(FilePath))
            {
                LoadMissing(initial, write);
                return null;
            }
            // the stamp before the read: a write that lands during the read leaves a newer stamp on the file, so the next look
            // reads it again (a stamp taken after the read would take that write for read and lose it)
            _readStamp = ReadStamp();
            return File.ReadAllText(FilePath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _readStamp = null;
            Log(LogLevel.Warn, $"config {Id}: cannot read {FilePath}: {e.Message} (retrying)");
            Seen = null;
            unreadable = true;
            return null;
        }
    }

    private void LoadMissing(bool initial, bool write)
    {
        foreach (var (node, chain) in _values)
        {
            // an entry running the server's value (config sync, locked settings) keeps this game's own value in the file
            if (_server.ContainsKey(node.Path))
            {
                if (!_file.ContainsKey(node.Path)) _file[node.Path] = ConfigSchema.Copy(node, node.Default);
                continue;
            }
            _file[node.Path] = ConfigSchema.Copy(node, node.Get(Holder(chain)));
        }
        if (!initial) Log(LogLevel.Warn, $"config {Id}: {FilePath} disappeared; written again with the running values");
        if (write) Write();
        LoadedAt = DateTime.UtcNow;
    }

    private (long, long)? _readStamp;  // ReadText's stamp of the text Apply gets next

    private void ClearReadError()
    {
        LastError = null;
        _lastBadText = null;
    }

    private void Apply(string text, bool initial, bool write, bool force = false)
    {
        Seen = new(_readStamp ?? ReadStamp(), text);
        _readStamp = null;
        if (text == _lastBadText) return;
        // Reload must reapply even unchanged values, but a refused reload must keep the last good text.
        if (!force && text == _lastText)
        {
            // Undoing a broken edit repairs the file without replaying any pending restart changes.
            if (LastError is not null)
            {
                ClearReadError();
                LoadedAt = DateTime.UtcNow;
            }
            return;
        }
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(text, ConfigSchema.ReadOptions);
        }
        catch (JsonException e)
        {
            _lastBadText = text;
            LastError = $"line {(e.LineNumber ?? 0) + 1}: {e.Message.Split(" LineNumber")[0]}";
            Log(LogLevel.Error, $"config {Id}: {FilePath} is not valid JSON ({LastError}); keeping the previous values");
            return;
        }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                _lastBadText = text;
                LastError = "the file must hold one { ... } object";
                Log(LogLevel.Error, $"config {Id}: {LastError}; keeping the previous values");
                return;
            }
            ClearReadError();
            var warnings = new List<string>();
            var unknown = new Dictionary<string, List<(string, string)>>(StringComparer.OrdinalIgnoreCase);
            var read = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            var missing = 0;
            ReadSection(_nodes, doc.RootElement, "", read, warnings, unknown, ref missing);
            UpdateDefaults(text, read, write);
            _unknown = unknown;
            var changed = new List<string>();
            var pending = new List<string>();
            foreach (var (node, chain) in _values)
            {
                var v = read.TryGetValue(node.Path, out var fv) ? fv : ConfigSchema.Copy(node, node.Default);
                var alreadyPending = node.RequiresRestart && _file.TryGetValue(node.Path, out var previous) &&
                    ConfigSchema.ValueEquals(previous, v);
                _file[node.Path] = v;
                if (_server.ContainsKey(node.Path)) continue;  // the server's value runs; this one comes back on leave
                var holder = Holder(chain);
                var running = node.Get(holder);
                if (ConfigSchema.ValueEquals(running, v)) continue;
                if (!initial && node.RequiresRestart)
                {
                    if (!alreadyPending) pending.Add(node.Path);
                    continue;
                }
                node.Set(holder, ConfigSchema.Copy(node, v));
                if (!initial) changed.Add(node.Path);
            }
            Warnings = warnings;
            foreach (var w in warnings) Log(LogLevel.Warn, $"config {Id}: {w}");
            if (unknown.Count > 0)
                Log(LogLevel.Warn, $"config {Id}: unknown key(s) kept: {string.Join(", ", unknown.SelectMany(kv => kv.Value.Select(k => (kv.Key.Length > 0 ? kv.Key + "." : "") + k.Item1)))}");
            // These values now reflect the edit. A successful rewrite replaces this text with the
            // canonical one, but even if it fails, restoring the previous file must undo the edit.
            _lastText = text;
            if (write)
            {
                var canonical = Compose(text);
                if (canonical != text) Write(canonical);
                else WriteWorldRecord();
            }
            LoadedAt = DateTime.UtcNow;
            if (!initial)
            {
                Log(LogLevel.Info, $"config {Id}: reloaded from the file: {(changed.Count == 0 && pending.Count == 0 ? "no changes" : string.Join(", ", changed.Concat(pending.Select(p => p + " (after restart)"))))}");
                if (changed.Count > 0 || pending.Count > 0) Raise(changed, pending, ConfigChangeSource.File);
            }
        }
    }

    // An entry that stands in the file as an earlier Kiln wrote it, value and all ([EarlierDefault]), was never the admin's
    // choice: it takes today's default. The rewrite puts today's comment above it, so this happens once (again where the old
    // text comes back: a backup, an older Kiln in between, a file Kiln cannot write; a comment of the admin's holds in all three).
    private void UpdateDefaults(string text, Dictionary<string, object?> read, bool write)
    {
        foreach (var (node, _) in _values)
        {
            if (node.EarlierDefaults.Length == 0 || !read.TryGetValue(node.Path, out var value)) continue;
            foreach (var earlier in node.EarlierDefaults)
            {
                if (!ConfigSchema.ValueEquals(value, earlier.Value) || ConfigSchema.ValueEquals(value, node.Default) ||
                    !ConfigComments.StandsWith(text, node.Path, ConfigSchema.EarlierBlock(node, earlier))) continue;
                read[node.Path] = ConfigSchema.Copy(node, node.Default);
                if (write)
                    Log(LogLevel.Info, $"config {Id}: {node.Path} was {ConfigSchema.Format(node, value)}, an earlier Kiln's default nobody had changed; it is now {ConfigSchema.Format(node, node.Default)}, this version's. To keep the old value, set it again in {FilePath}, best with a comment of your own above it");
                break;
            }
        }
    }

    private void ReadSection(List<ConfigNode> nodes, JsonElement obj, string sectionPath, Dictionary<string, object?> read,
        List<string> warnings, Dictionary<string, List<(string, string)>> unknown, ref int missing)
    {
        var seen = new HashSet<ConfigNode>(ReferenceEqualityComparer.Instance);
        foreach (var p in obj.EnumerateObject())
        {
            var node = nodes.FirstOrDefault(n => string.Equals(n.Key, p.Name, StringComparison.OrdinalIgnoreCase));
            if (node is null)
            {
                if (!unknown.TryGetValue(sectionPath, out var list)) unknown[sectionPath] = list = new();
                list.RemoveAll(x => x.Item1 == p.Name);
                list.Add((p.Name, p.Value.GetRawText()));
                continue;
            }
            seen.Add(node);
            if (node.IsSection)
            {
                if (p.Value.ValueKind != JsonValueKind.Object)
                {
                    warnings.Add($"\"{node.Path}\" must be a section ({{ ... }}); using its defaults");
                    continue;
                }
                ReadSection(node.Children, p.Value, node.Path, read, warnings, unknown, ref missing);
                continue;
            }
            if (ConfigSchema.FromJson(node, p.Value, out var v, warnings)) read[node.Path] = v;
        }
        foreach (var n in nodes)
            if (!seen.Contains(n))
                missing++;
    }

    // Kiln's own text of the file, from the running schema and values.
    private string Generate()
    {
        var sb = new StringBuilder();
        sb.Append(PerWorld
            ? $"// {Id}: config of mod \"{ModId}\" for the world {WorldId}, written by Kiln from the mod's schema. Every world has its own.\n"
            : $"// {Id}: {Kind.ToString().ToLowerInvariant()} config of mod \"{ModId}\", written by Kiln from the mod's schema.\n");
        sb.Append("// Edit and save while the server runs: Kiln reloads it. Entries marked \"Requires a restart\" apply after the\n");
        sb.Append("// mod reloads. Values outside a range are clamped; keys the mod does not know are kept.\n");
        sb.Append("{\n");
        ConfigSchema.WriteSection(sb, _nodes, ValueObject, 1, (node, _) => _file.GetValueOrDefault(node.Path), _unknown, "");
        sb.Append("}\n");
        return sb.ToString();
    }

    // The file's text: Kiln's own, with an admin's comments of `source`, the text it replaces (null: none), where they stand
    // there (ConfigComments.cs). When they cannot be kept safely, Kiln's own.
    private string Compose(string? source)
    {
        var plain = Generate();
        if (source is null || source == _bareText) return _bareText = plain;  // nothing of an admin's to keep
        var text = ConfigComments.Keep(plain, source, () => _earlierLines ??= EarlierLines(), out var problem);
        _bareText = text == plain ? plain : null;
        if (problem is not null && !_commentsLost)
        {
            _commentsLost = true;
            Log(LogLevel.Warn, $"config {Id}: comments added to {FilePath} could not be kept ({problem}); the file is written without them, its values are not affected");
        }
        return text;
    }

    private string? _bareText;  // the text made last, when it holds Kiln's comments only: a Set of a file without an admin's costs no more
    private bool _commentsLost;  // logged once
    private List<(string, string[])>? _earlierLines;

    // What an earlier schema wrote above this file's keys (a mod's update rewords them), from the record of the start before.
    // The launcher's snapshot of a global config is that record; a world's file
    // has none, so Kiln keeps one beside it. No name in a world's folder may start with a dot: the launcher refuses a save
    // transfer that holds one (normalize_transfer_path, crates/kiln-manage/src/saves/transfer.rs).
    private string RecordPath => PerWorld
        ? System.IO.Path.Combine(System.IO.Path.GetDirectoryName(FilePath)!, "schema", Id + ".json")
        : SnapshotPath;

    private List<(string, string[])> EarlierLines()
    {
        var lines = ConfigSchema.EarlierLines(_nodes).ToList();
        try
        {
            if (File.Exists(RecordPath) && JsonNode.Parse(File.ReadAllText(RecordPath)) is JsonObject record)
                lines.AddRange(ConfigSchema.SnapshotLines(record));
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // unreadable: an earlier comment stays in the file as an admin's would
        }
        return lines;
    }

    private bool _recorded;  // the open world's record is written, or was right

    private void WriteWorldRecord()
    {
        if (!PerWorld || FilePath.Length == 0 || _recorded) return;
        _recorded = true;
        try
        {
            WriteSnapshot(RecordPath);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Log(LogLevel.Warn, $"config {Id}: cannot write {RecordPath}: {e.Message}");
        }
    }

    // The text a write replaces: the file as it is (an admin may have saved since the last read), else the last good one.
    private string? CurrentText()
    {
        try
        {
            string text;
            if (Seen is { } seen && seen.Stamp == ReadStamp()) text = seen.Text;
            else
            {
                // Don't hold up a concurrent save or replacement on Windows.
                using var stream = File.Open(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                text = reader.ReadToEnd();
            }
            if (text == _lastText || ConfigComments.Readable(text)) return text;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // gone, held by an editor or half saved
        }
        return _lastText;
    }

    // Reading a config never fails because its file cannot be rewritten: the load paths log and go on.
    private void Write(string? text = null) => TryWrite(out _, text);

    /// <summary>Synchronous config writes that take at least this long log a warning so slow-disk holds are pinned.</summary>
    internal const double SlowWriteWarnMs = 250;

    internal static readonly long SlowWriteWarnTicks = (long)Math.Ceiling(SlowWriteWarnMs * Stopwatch.Frequency / 1000.0);

    /// <summary>Tests: a clock in Stopwatch ticks in place of <see cref="Stopwatch.GetTimestamp"/> for <see cref="TryWrite"/>.</summary>
    internal static Func<long>? WriteClock;

    // False (logged, `error` = "cannot write <file>: <why>", also in LastWriteError) when the file could not be written;
    // its earlier content is then still there. True also for a per-world config while no world is open: its values
    // live in memory.
    private bool TryWrite(out string error, string? text = null)
    {
        error = "";
        if (FilePath.Length == 0) return true;  // per-world, no world open
        var tmp = FilePath + ".tmp";
        var clock = WriteClock;
        var start = Quiet ? 0L : (clock is null ? Stopwatch.GetTimestamp() : clock());
        try
        {
            text ??= Compose(CurrentText());
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(tmp, text, new UTF8Encoding(false));
            File.Move(tmp, FilePath, overwrite: true);
            _lastText = text;
            ClearReadError();
            Seen = new(ReadStamp(), text);
            LastWriteError = null;
            _unsaved = false;  // the file holds every value now
            WriteWorldRecord();
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            error = $"cannot write {FilePath}: {e.Message}";
            LastWriteError = error;
            Log(LogLevel.Error, $"config {Id}: {error}");
            try
            {
                File.Delete(tmp);  // nothing half-written stays beside the file
            }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException)
            {
            }
            return false;
        }
        finally
        {
            NoteSlowWrite(start, clock);
        }
    }

    private void NoteSlowWrite(long start, Func<long>? clock)
    {
        if (Quiet) return;
        try
        {
            var elapsed = (clock is null ? Stopwatch.GetTimestamp() : clock()) - start;
            if (elapsed < SlowWriteWarnTicks) return;
            var ms = elapsed * 1000.0 / Stopwatch.Frequency;
            Log(LogLevel.Warn, SlowWriteText(Id, FilePath, ms, Game.IsTickThread));
        }
        catch
        {
            // diagnostic logging never fails or interrupts a config write
        }
    }

    internal static string SlowWriteText(string id, string filePath, double ms, bool onTickThread)
    {
        var file = System.IO.Path.GetFileName(filePath);
        if (string.IsNullOrEmpty(file)) file = filePath;
        return onTickThread
            ? string.Create(CultureInfo.InvariantCulture, $"config {id}: writing {file} took {ms:F0} ms on the tick thread")
            : string.Create(CultureInfo.InvariantCulture, $"config {id}: writing {file} took {ms:F0} ms");
    }

    internal (long, long) ReadStamp() => FilePath.Length == 0 ? (0, 0) : StampOf(FilePath);

    /// <summary>A file's stamp: its last write and length, (0, -1) when there is none. Any thread; tests replace it.</summary>
    internal static Func<string, (long, long)> StampOf = DiskStamp;

    internal static (long, long) DiskStamp(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists ? (fi.LastWriteTimeUtc.Ticks, fi.Length) : (0, -1);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (0, -2);
        }
    }

    private void Raise(IReadOnlyList<string> changed, IReadOnlyList<string> pending, ConfigChangeSource source)
    {
        if (changed.Count == 0 && pending.Count == 0) return;
        Config.NotifyChanged(this);
        var ev = new ConfigChangedEvent(this, changed, pending, source);
        (Action<ConfigChangedEvent> Handler, ModContext? Owner)[] handlers;
        lock (_handlers) handlers = _handlers.ToArray();
        foreach (var h in handlers) ModInvoke.Run(h.Owner, () => h.Handler(ev), $"config {Id} Changed handler");
        if (Events.HasSubscribers<ConfigChangedEvent>()) Events.Post(ev);
    }

    // ---------------------------------------------------------------------------------------- per-world -----------
    // A per-world config (WorldConfig.cs): the file lies in the open world's sidecar folder, and a world switch (a game
    // client hosts one world after another) moves the values with it: the old world's values are left in its file, the new
    // world's file (or the defaults) is read in their place.

    /// <summary>Makes <paramref name="worldDirectory"/> (the world's sidecar folder; null: no world is open) the
    /// folder of this config's file. Leaving a world puts the defaults back first, so nothing of the old world is kept;
    /// a new world without a file gets one written from the defaults. Raises <see cref="Changed"/> with
    /// <see cref="ConfigChangeSource.World"/> for every entry whose value differs afterwards. Tick thread.</summary>
    internal void LoadRegistryInput(string? worldDirectory)
    {
        RegistryInputOnly = true;
        if (PerWorld)
        {
            WorldDirectory = worldDirectory;
            FilePath = worldDirectory is null ? "" : System.IO.Path.Combine(worldDirectory, "config", Id + ".json");
        }
        RegistryContext.WithoutObservation(() => { LoadForBoot(); }); // hash only complete validated values when the author reads them
    }

    internal void BindWorld(string? worldDirectory)
    {
        if (!PerWorld || string.Equals(worldDirectory, WorldDirectory, StringComparison.Ordinal)) return;
        var before = _values.ToDictionary(v => v.Node.Path, v => ConfigSchema.Copy(v.Node, v.Node.Get(Holder(v.Chain))), StringComparer.OrdinalIgnoreCase);
        var leaving = WorldDirectory is not null;
        var from = WorldId;
        WorldDirectory = worldDirectory;
        if (leaving) ResetToDefaults();
        FilePath = worldDirectory is null ? "" : System.IO.Path.Combine(worldDirectory, "config", Id + ".json");
        _lastText = null;
        _earlierLines = null;
        _recorded = false;
        Seen = null;
        ClearReadError();
        LastWriteError = null;  // the other world's file
        _unsaved = false;
        Warnings = [];
        if (worldDirectory is not null) Load(initial: true);  // reads the file, or writes it from the running values
        var changed = new List<string>();
        foreach (var (node, chain) in _values)
            if (!ConfigSchema.ValueEquals(before[node.Path], node.Get(Holder(chain)))) changed.Add(node.Path);
        Log(LogLevel.Info, worldDirectory is null
            ? $"config {Id}: no world open; the defaults apply{(changed.Count > 0 ? $" ({string.Join(", ", changed)})" : "")}"
            : $"config {Id}: world {WorldId}: {(changed.Count == 0 ? "no values differ from before" : string.Join(", ", changed.Select(p => $"{p} = {FormatPath(p)}")))} ({FilePath})" +
              (from is not null ? $" (was world {from})" : ""));
        Raise(changed, [], ConfigChangeSource.World);
    }

    private void ResetToDefaults()
    {
        _unknown = new Dictionary<string, List<(string Key, string Raw)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (node, chain) in _values)
        {
            var def = ConfigSchema.Copy(node, node.Default);
            _file[node.Path] = def;
            if (_server.ContainsKey(node.Path)) continue;  // the server's value runs while connected
            node.Set(Holder(chain), ConfigSchema.Copy(node, def));
        }
    }

    // ---------------------------------------------------------------------------------------- config sync -------
    // Client side of Kiln.Network's config sync (docs/kiln/sync.md): the server's values of [Synced] entries replace
    // the running values while connected; the file keeps this game's own values, which come back on leave.

    /// <summary>Takes the server's values (a JSON object shaped like <see cref="SyncedValuesJson"/>) for the
    /// [Synced] entries it holds; synced entries it no longer holds go back to the local value. Values the schema
    /// refuses (another mod version) keep the local value and are listed in Errors. <paramref name="initial"/>: the
    /// config is being registered (mod load while connected): [RequiresRestart] entries apply too and nothing is
    /// raised. <paramref name="all"/>: the server's locked settings (docs/kiln/server-locked-settings.md): every entry
    /// the object holds takes the server's value, [Synced] or not, in a config of any kind. Tick thread.</summary>
    internal (List<string> Changed, List<string> Pending, List<string> Errors) ApplyServerValues(JsonElement root, bool initial = false, bool all = false)
    {
        Game.AssertTickThread();
        var changed = new List<string>();
        var pending = new List<string>();
        var errors = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (root.ValueKind == JsonValueKind.Object)
        {
            foreach (var (node, chain) in _values)
            {
                if (!(all || node.Synced) || !TryElement(root, chain, node.Key, out var el)) continue;
                if (!ConfigSchema.FromObject(node, el, out var v, out var err))
                {
                    errors.Add($"{node.Path}: {err}");
                    continue;
                }
                seen.Add(node.Path);
                _server[node.Path] = ConfigSchema.Copy(node, v);
                var holder = Holder(chain);
                if (ConfigSchema.ValueEquals(node.Get(holder), v)) continue;
                if (node.RequiresRestart && !initial)
                {
                    pending.Add(node.Path);
                    continue;
                }
                node.Set(holder, ConfigSchema.Copy(node, v));
                changed.Add(node.Path);
            }
        }
        foreach (var path in _server.Keys.Where(k => !seen.Contains(k)).ToList())
            if (RestoreLocal(path, initial)) changed.Add(path);
            else if (_byPath.TryGetValue(path, out var e) && e.Node.RequiresRestart) pending.Add(path);
        _serverPaths = [.. _server.Keys];
        Config.BumpChangeRevision();
        if (changed.Count > 0 || pending.Count > 0 || errors.Count > 0)
            Log(errors.Count > 0 ? LogLevel.Warn : LogLevel.Info,
                $"config {Id}: server values {(changed.Count == 0 ? "(no change)" : string.Join(", ", changed.Select(p => $"{p} = {FormatPath(p)}")))}" +
                (pending.Count > 0 ? $"; after a restart: {string.Join(", ", pending)}" : "") +
                (errors.Count > 0 ? $"; refused: {string.Join("; ", errors)}" : ""));
        if (!initial) Raise(changed, pending, ConfigChangeSource.Server);
        return (changed, pending, errors);
    }

    /// <summary>Back to this game's own values for every entry that held the server's (leaving the server). Tick
    /// thread. Returns the paths whose running value changed.</summary>
    internal List<string> ClearServerValues()
    {
        Game.AssertTickThread();
        var changed = new List<string>();
        var pending = new List<string>();
        foreach (var path in _server.Keys.ToList())
            if (RestoreLocal(path, initial: false)) changed.Add(path);
            else if (_byPath.TryGetValue(path, out var e) && e.Node.RequiresRestart &&
                     !ConfigSchema.ValueEquals(e.Node.Get(Holder(e.Chain)), _file.GetValueOrDefault(path))) pending.Add(path);
        _server.Clear();
        _serverPaths = [];
        Config.BumpChangeRevision();
        if (changed.Count > 0 || pending.Count > 0)
            Log(LogLevel.Info, $"config {Id}: local values back ({string.Join(", ", changed.Concat(pending.Select(p => p + " (after a restart)")))})");
        Raise(changed, pending, ConfigChangeSource.Server);
        return changed;
    }

    internal bool HasServerValues => _server.Count > 0;

    private bool RestoreLocal(string path, bool initial)
    {
        _server.Remove(path);
        if (!_byPath.TryGetValue(path, out var e)) return false;
        var holder = Holder(e.Chain);
        var local = _file.TryGetValue(path, out var fv) ? fv : e.Node.Default;
        if (ConfigSchema.ValueEquals(e.Node.Get(holder), local)) return false;
        if (e.Node.RequiresRestart && !initial) return false;
        e.Node.Set(holder, ConfigSchema.Copy(e.Node, local));
        return true;
    }

    private string FormatPath(string path) =>
        _byPath.TryGetValue(path, out var e) ? ConfigSchema.Format(e.Node, e.Node.Get(Holder(e.Chain))) : "?";

    private static bool TryElement(JsonElement root, ConfigNode[] chain, string key, out JsonElement el)
    {
        el = root;
        foreach (var s in chain)
            if (!TryProperty(el, s.Key, out el) || el.ValueKind != JsonValueKind.Object) return false;
        return TryProperty(el, key, out el);
    }

    private static bool TryProperty(JsonElement obj, string key, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
            foreach (var p in obj.EnumerateObject())
                if (string.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase))
                {
                    value = p.Value;
                    return true;
                }
        value = default;
        return false;
    }

    /// <summary>A reading that only compares values (Kiln.Host's restart check of a boot mod's config): logs nothing.</summary>
    internal bool Quiet;

    // what is wrong with the entries' display tags ([Swatch], [ItemIcon], [ItemPicker], [ShowWhen], a [Range] unit): logged once, when the config joins
    // the registry (Register, RegisterWorld), not for the throwaway reads of Kiln.Host and OnBoot
    private readonly List<string> _tagWarnings = [];
    private bool _tagsReported;

    /// <summary>Logs, once per config, why display tags of its entries are not used (the mod's log: the mod is named there).</summary>
    internal void ReportTagWarnings()
    {
        if (_tagsReported) return;
        _tagsReported = true;
        foreach (var w in _tagWarnings) Log(LogLevel.Warn, $"config {Id} ({Owner?.Info.Name ?? ModId}): {w}");
    }

    /// <summary>The display-tag warnings (tests).</summary>
    internal IReadOnlyList<string> TagWarnings => _tagWarnings;

    private void Log(LogLevel level, string text)
    {
        if (Quiet) return;
        if (Owner is not null) Owner.Log.Write(level, text);
        else Backend.Current.Log(0, level, text);
    }
}

/// <summary>A mod's typed config. <see cref="Value"/> is updated in place when the file changes, so references to it
/// (and to its sections) stay current.</summary>
public sealed class ModConfig<T> : ConfigFile where T : class, new()
{
    internal ModConfig(ModContext? owner, string id, ConfigKind kind) : base(owner, id, kind, typeof(T), new T())
    {
    }

    /// <summary>The running values. Read them where you need them (on the tick thread, or in <see cref="Mod.OnBoot"/>); after
    /// changing them in code call <see cref="ConfigFile.Save"/>.</summary>
    public T Value => (T)ValueObject;
}

/// <summary>The registry of every loaded mod's configs (Forge's <c>ModLoadingContext.registerConfig</c> +
/// <c>ConfigTracker</c>).</summary>
/// <remarks>
/// A config class has public read-write properties or fields of type bool, whole numbers, float/double/decimal,
/// string, enums, <see cref="TimeSpan"/>, lists/arrays of those, and nested classes (sections). Members take
/// <see cref="CommentAttribute"/>, <see cref="RangeAttribute"/>, <see cref="RequiresRestartAttribute"/>,
/// <see cref="SyncedAttribute"/>, <see cref="ConfigKeyAttribute"/>, <see cref="ConfigIgnoreAttribute"/>.
/// Kiln notices file edits within a step or two (file watcher), with a safety poll every five seconds, or every
/// second when the watcher could not start. Reloads run on the service tick, so wait while it is paused.
/// </remarks>
public static partial class Config
{
    private static readonly object Lock = new();
    private static readonly List<ConfigFile> Files = new();
    private static IDisposable? _tick;
    private static FileSystemWatcher? _watcher;
    private static OffTickPoller? _poller;
    // A load already superseded by a read, a save or a world switch must not touch the disk on the tick.
    private readonly record struct PendingLoad(string Path, ConfigFile.DiskVersion? Version);
    private static readonly Dictionary<ConfigFile, PendingLoad> Due = new(ReferenceEqualityComparer.Instance);
    // The look stats every registered file, off the tick thread (OffTickPoller): by the clock, not the step count; with a
    // working file watcher it is only a safety net, so it runs less often. A watcher signal brings the next look forward.
    private const int PollEveryMs = 1000, WatchedPollEveryMs = 5000, SignalLookMs = 50;  // editors write in pieces: look a moment later

    /// <summary>The folder of the config files: the profile's configDir (KILN_PATH_CONFIG), else <c>kiln/config</c>.</summary>
    public static string Directory => KilnPaths.Config;

    /// <summary>Every registered config, by id.</summary>
    public static IReadOnlyList<ConfigFile> All
    {
        get
        {
            lock (Lock) return Files.OrderBy(f => f.Id, StringComparer.Ordinal).ToArray();
        }
    }

    /// <summary>A config by id ("mymod", "mymod-server"), or null.</summary>
    public static ConfigFile? Find(string id)
    {
        lock (Lock) return Files.FirstOrDefault(f => string.Equals(f.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Registers the calling mod's config of type <typeparamref name="T"/> and loads it: the file
    /// <c>&lt;configDir&gt;/&lt;modid&gt;[-&lt;name&gt;][-server|-client].json</c> is created from the schema when
    /// missing, otherwise read (values validated and clamped, missing entries added, comments refreshed), and the
    /// schema snapshot <c>&lt;configDir&gt;/.schema/&lt;id&gt;.json</c> is written for the launcher. The config goes
    /// away when the mod unloads. Tick thread (e.g. <c>OnLoad</c>), or <see cref="Mod.OnBoot"/>.
    /// </summary>
    /// <remarks>
    /// In <see cref="Mod.OnBoot"/> (on the boot thread, before the game's first tick) it reads the file and its defaults as in
    /// OnLoad and <see cref="ModConfig{T}.Value"/> holds them, so a boot-time change can use a setting. Nothing is written
    /// then: a missing file, its canonical form and the schema snapshot are written when the mod's runtime registers the
    /// config (its OnLoad), which takes over what OnBoot read (the same text, not read again while the file is unchanged),
    /// so both see the same values. <see cref="ConfigFile.Set"/>, <see cref="ConfigFile.Save"/>, <see cref="ConfigFile.Reload"/>
    /// and <see cref="ConfigFile.Changed"/> are refused in OnBoot; the config is not in <see cref="All"/> until the runtime
    /// registers it.
    /// </remarks>
    /// <param name="kind">Common, Server or Client: picks the file name.</param>
    /// <param name="name">For a second config of the same kind: becomes part of the file name.</param>
    /// <example><code>
    /// public sealed class Settings { public int Bonus { get; set; } = 2; }
    ///
    /// public sealed class BonusMod : Mod
    /// {
    ///     public override void OnLoad()
    ///     {
    ///         var config = Config.Register&lt;Settings&gt;(ConfigKind.Server);
    ///         Log.Info($"bonus: {config.Value.Bonus}");
    ///     }
    /// }
    /// </code></example>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: the code that registers
    public static ModConfig<T> Register<T>(ConfigKind kind = ConfigKind.Common, string? name = null) where T : class, new()
    {
        var caller = System.Reflection.Assembly.GetCallingAssembly();
        if (RegistryContext.Current is { } registry) return RegistryInput<T>(registry, kind, name, caller);
        if (Game.InBoot) return RegisterInBoot<T>(kind, name, caller);
        Game.AssertTickThread();
        var mod = Registrant(caller, ModContext.CurrentMod);
        if (mod is { Alive: false }) throw new InvalidOperationException("the mod is unloading");
        if (mod is { BootEnded: true }) return ReadOutsideItsBoot<T>(mod, kind, name);  // a callback its OnBoot left: the id is its runtime's
        var id = ConfigId(mod, kind, name);
        var file = new ModConfig<T>(mod, id, kind);
        lock (Lock)
        {
            if (Files.Any(f => string.Equals(f.Id, id, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"config '{id}' is already registered");
            if (mod is not null && !mod.TryOnRetiring(() => Unregister(file))) throw new InvalidOperationException("the mod is unloading");
            Files.Add(file);
        }
        file.Load(initial: true, TakeBootRead(id, file.ModId));
        StartWatching(); // cover snapshot work and registration callbacks even for the first config
        file.WriteSnapshot();
        file.ReportTagWarnings();
        try
        {
            if (ServerValuesFor?.Invoke(file) is { } server) file.ApplyServerValues(server.Values, initial: true, all: server.All);
        }
        catch (Exception e)
        {
            Backend.Current.Log(0, LogLevel.Error, $"config {id}: server values could not be applied: {e.Message}");
        }
        BumpChangeRevision();
        RegistryChanged?.Invoke();
        return file;
    }

    private static string ConfigId(ModContext? mod, ConfigKind kind, string? name)
    {
        if (mod is null && string.IsNullOrEmpty(name)) throw new InvalidOperationException("Config.Register outside a mod needs a name");
        if (name is not null && !ValidName(name)) throw new ArgumentException($"config name '{name}' must be [a-z0-9_.-]", nameof(name));
        var id = (mod?.Info.Id ?? "") is { Length: > 0 } modId ? modId + (name is null ? "" : "-" + name) : name!;
        return id + kind switch
        {
            ConfigKind.Server => "-server",
            ConfigKind.Client => "-client",
            _ => "",
        };
    }

    // ---------------------------------------------------------------------------------------- whose config ---------
    // A config is the settings of the mod whose code registers it: the id, the file and the unload follow that mod. Kiln names
    // the mod it runs on a thread (ModContext.CurrentMod; a registry frame's owner) and switches it for every callback Kiln
    // makes, so in a mod's own code the two agree. A callback the framework runs does not switch it: a CancellationToken
    // callback or a continuation run inline, of mod A's, run inside mod B's OnBoot or tick, still finds B named there. Its
    // Register is A's: the calling code's load context says so (ModContext.OwnerOfAssembly, the first answer of
    // ModAttribution.Calling). Register takes its caller itself (Assembly.GetCallingAssembly) and keeps that caller's frame
    // (System.Security.DynamicSecurityMethod). ModAttribution.Calling's later answers (the nearest mod frame above a framework
    // frame, the flowed mod) are for a thread where Kiln names no mod; here it always names one, or says on purpose that none
    // runs (ConfigLocks: Kiln's own config).

    /// <summary>Which mod a registration belongs to: the mod whose code called Register, when that code is a mod's own (in
    /// its load context, bound by Kiln.Host) and not <paramref name="running"/>, the mod Kiln runs on this thread. For any
    /// other caller (Kiln's own code, the framework's: Register itself handed over as a delegate; a mod's code Kiln never bound)
    /// <paramref name="running"/>, as before and as every other API does. An assembly the calling mod exports (kiln.mod.json
    /// <c>exports</c>) is an API its dependents call directly, sharing its code without a Kiln entry of the provider's: code
    /// there registers for the mod that runs, as it always has.</summary>
    private static ModContext? Registrant(System.Reflection.Assembly caller, ModContext? running)
    {
        if (ModContext.OwnerOfAssembly(caller) is not { } code || ReferenceEquals(code, running)) return running;
        return running is not null && Exports(code, caller) ? running : code;
    }

    private static bool Exports(ModContext mod, System.Reflection.Assembly assembly) =>
        assembly.GetName().Name is { } name && mod.Info.Exports.Any(x => x.Equals(name + ".dll", StringComparison.OrdinalIgnoreCase));

    // ---------------------------------------------------------------------------------------- OnBoot -------------
    // A boot mod's OnBoot runs in a transient author instance (its own load context, unloaded when OnBoot returns), on the boot
    // thread, before the first tick. Its Register reads the file without writing and without joining the registry; the read is
    // kept by id until the mod's runtime registers the same config, which takes it over (the runtime's T is another type: the
    // author's assembly is gone).

    /// <summary>What a mod's OnBoot read of a config file: its text (null: there was no file, or <c>Unreadable</c>: it could not
    /// be read) and the file's stamp then.</summary>
    internal sealed record BootRead(string ModId, string? Text, (long, long) Stamp, BootContext? Frame, bool Unreadable = false);

    private static readonly Dictionary<string, BootRead> BootReads = new(StringComparer.OrdinalIgnoreCase);

    private static ModConfig<T> RegisterInBoot<T>(ConfigKind kind, string? name, System.Reflection.Assembly caller) where T : class, new()
    {
        var mod = ModContext.CurrentMod;  // the author whose OnBoot runs on this thread (Kiln.Host's RunBootAuthor)
        // Boot authors share no exports (their load contexts resolve none), so code of another mod here is only ever
        // something an author whose OnBoot already returned left behind.
        if (ModContext.OwnerOfAssembly(caller) is { } code && !ReferenceEquals(code, mod)) return ReadOutsideItsBoot<T>(code, kind, name);
        var id = ConfigId(mod, kind, name);
        var file = new ModConfig<T>(mod, id, kind);
        var frame = BootFrame.Current;
        lock (Lock)
            if (BootReads.TryGetValue(id, out var earlier) && ReferenceEquals(earlier.Frame, frame))
                throw new InvalidOperationException($"config '{id}' is already registered");
        var read = file.LoadForBoot();
        lock (Lock)
        {
            BootReads[id] = read;
            // the effective values the boot generation may depend on: Kiln.Host freezes them with the mod's files (BootInputs)
            if (mod is not null)
            {
                if (!BootValueReads.TryGetValue(mod.Info.Id, out var list)) BootValueReads[mod.Info.Id] = list = [];
                list.RemoveAll(v => string.Equals(v.Id, id, StringComparison.OrdinalIgnoreCase));
                list.Add(new BootValues(id, kind, typeof(T).Assembly.GetName().Name ?? "", typeof(T).FullName ?? typeof(T).Name, file.ValuesJson()));
            }
        }
        return file;
    }

    /// <summary>A callback that <paramref name="mod"/>'s OnBoot left with the framework (a CancellationToken's, a continuation run
    /// inline) calls Register after that OnBoot returned: in a later author's OnBoot, or on the tick. The config is that mod's own: its
    /// id, its file and its values, read as its OnBoot would have read them. Nothing is kept. In boot, Kiln.Host has already frozen what
    /// the OnBoot read (<see cref="TakeBootValues"/>), and the running author's registration of the same name goes on as if this never
    /// ran. On the tick, the id is the runtime's to register, and nothing would unregister a boot author's config
    /// (<see cref="ModContext.BootEnded"/>). It is no exception, unlike a retired mod's call: CancellationTokenSource.Cancel rethrows
    /// what its callbacks throw, so one would end the running mod's OnBoot or OnLoad, which did nothing wrong. kiln.log says why.</summary>
    private static ModConfig<T> ReadOutsideItsBoot<T>(ModContext mod, ConfigKind kind, string? name) where T : class, new()
    {
        if (!mod.Alive) throw new InvalidOperationException("the mod is unloading");
        var id = ConfigId(mod, kind, name);
        var file = new ModConfig<T>(mod, id, kind);
        file.LoadForBoot();
        var where = BootFrame.Current is { } frame ? $"in {frame.ModId}'s OnBoot" : "on the tick thread";
        mod.Log.Write(LogLevel.Warn,
            $"config {id}: Config.Register ran {where}, from a callback {mod.Info.Id}'s OnBoot left behind. That OnBoot has returned, so these " +
            "values are kept neither for its boot content nor for its runtime. Read the config in OnBoot itself, or in OnLoad");
        return file;
    }

    /// <summary>A config a mod's OnBoot registered: its id and kind, the settings type (assembly simple name, full name) and the
    /// effective values OnBoot read (<see cref="ConfigFile.ValuesJson(bool)"/>: the file's values, validated and clamped, else the defaults).</summary>
    internal sealed record BootValues(string Id, ConfigKind Kind, string Assembly, string Type, string Values);

    private static readonly Dictionary<string, List<BootValues>> BootValueReads = new(StringComparer.Ordinal);

    /// <summary>The configs <paramref name="modId"/>'s OnBoot registered, taken (Kiln.Host, after the author ran).</summary>
    internal static IReadOnlyList<BootValues> TakeBootValues(string modId)
    {
        lock (Lock) return BootValueReads.Remove(modId, out var list) ? list : [];
    }

    /// <summary>The effective values of config <paramref name="id"/> as its file gives them now (the values OnBoot would read), without
    /// registering, writing or logging anything. <typeparamref name="T"/> is the settings type, from a throwaway load of the mod.</summary>
    internal static string ValuesNow<T>(string id, ConfigKind kind) where T : class, new()
    {
        var file = new ModConfig<T>(null, id, kind) { Quiet = true };
        file.LoadForBoot();
        return file.ValuesJson();
    }

    /// <summary>The settings config <paramref name="id"/>'s file gives now (validated and clamped; the defaults where there is no file
    /// or it cannot be read), without registering, writing or logging anything. Any thread. Kiln.Rules' policy before rules.json is
    /// registered (since 0.2.0-dev.33.24).</summary>
    internal static T ReadNow<T>(string id, ConfigKind kind = ConfigKind.Common) where T : class, new()
    {
        var file = new ModConfig<T>(null, id, kind) { Quiet = true };
        file.LoadForBoot();
        return file.Value;
    }

    /// <summary>The runtime registration of <paramref name="id"/> takes over what the same mod's OnBoot read (null: none).</summary>
    private static BootRead? TakeBootRead(string id, string modId)
    {
        lock (Lock)
        {
            if (!BootReads.Remove(id, out var read)) return null;
            return string.Equals(read.ModId, modId, StringComparison.Ordinal) ? read with { Frame = null } : null;
        }
    }

    /// <summary>Schema and values of every config, as one JSON array.</summary>
    public static JsonArray Schema() => new([.. All.Select(f => (JsonNode)f.Schema())]);

    /// <summary>Kiln.Network's config sync (client side): the server's values for a config being registered while
    /// connected, applied before <see cref="Register{T}"/> returns. <c>All</c>: the server's locked settings (every entry
    /// in the object), else its [Synced] entries only.</summary>
    internal static Func<ConfigFile, (JsonElement Values, bool All)?>? ServerValuesFor;

    /// <summary>Kiln.Network's config sync (server side): a config's values changed (tick thread).</summary>
    internal static event Action<ConfigFile>? AnyChanged;

    /// <summary>A config was registered or unregistered (any thread).</summary>
    internal static event Action? RegistryChanged;

    private static long _changeRevision;

    /// <summary>Counts every change of any registered config (file edit, API set, server sync/lock, world switch): any thread.</summary>
    internal static long ChangeRevision => Interlocked.Read(ref _changeRevision);

    internal static void BumpChangeRevision() => Interlocked.Increment(ref _changeRevision);

    internal static void NotifyChanged(ConfigFile file)
    {
        BumpChangeRevision();
        try { AnyChanged?.Invoke(file); }
        catch (Exception e) { Backend.Current.Log(0, LogLevel.Error, $"config: change hook threw: {e}"); }
    }

    internal static void Unregister(ConfigFile file)
    {
        lock (Lock)
        {
            Files.Remove(file);
            Due.Remove(file);
        }
        BumpChangeRevision();
        RegistryChanged?.Invoke();
    }

    /// <summary>Test hook: forget every config and stop watching.</summary>
    internal static void Reset()
    {
        FileSystemWatcher? watcher;
        lock (Lock)
        {
            Files.Clear();
            BootReads.Clear();
            BootValueReads.Clear();
            Due.Clear();
            _tick?.Dispose();
            _tick = null;
            watcher = _watcher;
            _watcher = null;
            _poller?.Dispose();
            _poller = null;
        }
        watcher?.Dispose(); // a callback may be waiting for Lock
        WorldConfigs.Reset();
        ConfigLocks.Reset();
        ConfigFile.WriteClock = null;
    }

    /// <summary>One look at every file and a load of those that changed, on the calling thread (tests; Kiln itself looks
    /// off the tick and loads on it).</summary>
    internal static void Poll()
    {
        Look();
        LoadDue();
    }

    /// <summary>Poll stamps off the tick. Only a watcher signal for this file warrants checking its text when
    /// the stamp matches: a fast edit or replacement may have preserved both the length and the write time.</summary>
    internal static void Look()
    {
        foreach (var f in All)
        {
            if (f.Owner is { Alive: false }) continue;
            var signalled = Interlocked.Exchange(ref f.SignalledPath, null);
            var recheck = Interlocked.Exchange(ref f.RecheckPath, null);
            var path = f.FilePath;
            if (path.Length == 0) continue;
            var seen = f.Seen;
            if (ConfigFile.StampOf(path) == (seen?.Stamp ?? default))
            {
                if (seen is null || (signalled != path && recheck != path)) continue;
                try
                {
                    // Don't hold up a concurrent save or replacement on Windows.
                    using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream);
                    if (reader.ReadToEnd() == seen.Text) continue;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // An editor may still have it locked. Allow one normal poll to retry, never another wakeup.
                    if (signalled == path) Interlocked.CompareExchange(ref f.RecheckPath, path, null);
                    continue;
                }
            }
            lock (Lock)
                if (Files.Contains(f)) Due[f] = new(path, seen);
        }
    }

    /// <summary>The tick: loads the files the look found changed (a read after a change, not a look at every file).</summary>
    private static void LoadDue()
    {
        KeyValuePair<ConfigFile, PendingLoad>[] due;
        lock (Lock)
        {
            if (Due.Count == 0) return;
            due = [.. Due];
            Due.Clear();
        }
        foreach (var (f, (path, seen)) in due)
        {
            if (f.Owner is { Alive: false }) continue;
            lock (Lock)
                if (!Files.Contains(f)) continue;  // unregistered meanwhile
            if (!string.Equals(f.FilePath, path, StringComparison.Ordinal)) continue;  // another world's file now: loaded by the switch
            if (!ReferenceEquals(f.Seen, seen))
            {
                // A look can overlap the previous load. Verify against its newer text on the next poll
                // in case the signal was for a second edit that landed during that load.
                Interlocked.CompareExchange(ref f.RecheckPath, path, null);
                continue;
            }
            try
            {
                f.Load(initial: false);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // its stamp is not taken: the next look finds it changed again; the other files load as usual
                Backend.Current.Log(0, LogLevel.Error, $"config {f.Id}: reloading {path} failed: {e.Message}");
            }
        }
    }

    private static bool ValidName(string s) =>
        s.Length is > 0 and <= 48 && s.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '_' or '.' or '-');

    private static void StartWatching()
    {
        lock (Lock)
        {
            if (_tick is not null) return;
            _tick = ServiceTick.Add("kiln config", OnTick);
            try
            {
                System.IO.Directory.CreateDirectory(KilnPaths.Config);
                var w = new FileSystemWatcher(KilnPaths.Config, "*.json")
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                    IncludeSubdirectories = false,
                };
                w.Changed += WatcherSignal;
                w.Created += WatcherSignal;
                w.Renamed += WatcherSignal;
                w.Error += (_, e) => Backend.Current.Log(0, LogLevel.Warn, $"config: file watcher error ({e.GetException().Message}); polling continues");
                _watcher = w;
                w.EnableRaisingEvents = true;
                Backend.Current.Log(0, LogLevel.Info, $"config: watching {KilnPaths.Config} (file watcher, polling every {WatchedPollEveryMs / 1000} s as fallback)");
            }
            catch (Exception e)
            {
                _watcher?.Dispose();
                _watcher = null;
                Backend.Current.Log(0, LogLevel.Info, $"config: no file watcher ({e.Message}); polling {KilnPaths.Config} every {PollEveryMs / 1000} s");
            }
            _poller = new OffTickPoller("config", _watcher is null ? PollEveryMs : WatchedPollEveryMs, Look);
        }
    }

    // Coalesce signals per registration. Ignore late callbacks from a disposed watcher and unrelated JSON files.
    internal static void WatcherSignal(object sender, FileSystemEventArgs change)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        lock (Lock)
        {
            if (sender != _watcher && !WorldConfigs.IsWatcher(sender)) return;
            foreach (var f in Files)
            {
                var path = f.FilePath;
                if (!string.Equals(path, change.FullPath, comparison)) continue;
                Volatile.Write(ref f.SignalledPath, path);
                _poller?.Soon(SignalLookMs);
                break;
            }
        }
    }

    /// <summary>The service tick: loads what the look found changed. In a game no file is looked at here (0.2.0-dev.32, HTR
    /// 2026-12-10: Kiln's file polls in the server's Pre held the hosted world for seconds on a slow disk); with
    /// <see cref="OffTickPoller.InlineForTests"/> the look runs here first, as it did before.</summary>
    private static void OnTick(in TickInfo tick)
    {
        Volatile.Read(ref _poller)?.TickLook();
        LoadDue();
    }
}
