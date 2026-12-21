// SPDX-License-Identifier: MIT
// Mod-declared registries (kiln.registry.declared, native/core/abi/services/kiln_registry_declared.h; the Gate, DESIGN 6.2;
// docs/kiln/modding/registries/declared.md). A mod declares a registry of its own, "<mod>:<name>", by a file
// registries/<name>.json in its folder or by Registries.Declare in OnLoad; other mods edit it as they edit the game's registries
// (data packs' "registry" sections, OnRegistry through RegistryStage.Entries("<mod>:<name>"), Registry.ChangeDeclared after
// the stage), Conflicts shows every writer, and the declaring mod reads the resolved values (Registries.Declared, WatchDeclared, or the
// typed class its build generates from registries/*.json). Kiln's own data is declared the same way: kiln:rarityRolls,
// kiln:lootTables, kiln:itemCosts, kiln:playerRules, kiln:modValues, kiln:toolFamilies, kiln:clearance, kiln:stationMenus,
// kiln:gemSockets (G11b).
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Kiln.Registry;

/// <summary>What a declaration or a binder's entries came to: <see cref="Ok"/>, else every reason Kiln refused it.</summary>
[Experimental("KILNX031")]
public sealed class RegistryDeclareResult
{
    internal RegistryDeclareResult(bool ok, IReadOnlyList<string> errors) => (Ok, Errors) = (ok, errors);
    /// <summary>Taken.</summary>
    public bool Ok { get; }
    /// <summary>Why not (every problem found), in Kiln words.</summary>
    public IReadOnlyList<string> Errors { get; }
    /// <inheritdoc/>
    public override string ToString() => Ok ? "ok" : string.Join("; ", Errors);
}

/// <summary>A live change of declared registries (<see cref="Registries.ChangeDeclared"/>): its handle (0 when nothing of it
/// was taken), how many edits were taken, and why the others were refused.</summary>
[Experimental("KILNX031")]
public sealed class DeclaredChange
{
    internal DeclaredChange(ulong handle, int accepted, IReadOnlyList<string> refused) => (Handle, Accepted, Refused) = (handle, accepted, refused);
    /// <summary>What <see cref="Registries.RevertDeclared"/> takes back; 0 when nothing of it was taken.</summary>
    public ulong Handle { get; }
    /// <summary>The edits taken.</summary>
    public int Accepted { get; }
    /// <summary>Why each refused edit was refused, in Kiln words.</summary>
    public IReadOnlyList<string> Refused { get; }
}

/// <summary>A copied snapshot of a declared registry's resolved values: its entries by Kiln id, each field by its Kiln path
/// (<c>"speed"</c>, <c>"cost.fuel"</c>, a list whole). Values are what every writer's layers composed to, in load order, with
/// the schema's defaults for what nobody gave.</summary>
[Experimental("KILNX031")]
public sealed class DeclaredRegistryValues
{
    private readonly JsonObject _entries;
    internal DeclaredRegistryValues(string registry, ulong generation, JsonObject entries, bool staged)
        => (Registry, Generation, _entries, Staged) = (registry, generation, entries, staged);

    /// <summary>The registry's name (<c>"busy-hands:workshops"</c>).</summary>
    public string Registry { get; }
    /// <summary>Grows whenever the resolved values change.</summary>
    public ulong Generation { get; }
    /// <summary>False before the stage ran: the values are the declaration's and its binder's, no mod's edits yet.</summary>
    public bool Staged { get; }
    /// <summary>The entries' Kiln ids, in the registry's order.</summary>
    public IReadOnlyList<string> Ids => _entries.Select(x => x.Key).ToArray();
    /// <summary>Whether the registry has the entry.</summary>
    /// <param name="id">Its Kiln id.</param>
    public bool Contains(string id) => _entries.ContainsKey(id);

    /// <summary>A field's value as JSON (a number, true/false, a name, an id, a list); null when the entry has none.</summary>
    /// <param name="id">The entry's Kiln id.</param>
    /// <param name="field">The field's Kiln path.</param>
    /// <exception cref="KeyNotFoundException">No such entry.</exception>
    public JsonNode? Value(string id, string field)
    {
        ArgumentException.ThrowIfNullOrEmpty(id); ArgumentException.ThrowIfNullOrEmpty(field);
        if (_entries[id] is not JsonObject e) throw new KeyNotFoundException($"{Registry} has no entry {id}");
        return e[field]?.DeepClone();
    }

    /// <summary>A field's value converted to <typeparamref name="T"/> (<see cref="int"/>, <see cref="long"/>,
    /// <see cref="double"/>, <see cref="float"/>, <see cref="bool"/>, <see cref="string"/>, <see cref="string"/>[],
    /// <see cref="RegistryId"/>, <see cref="TimeSpan"/> from seconds); <paramref name="fallback"/> when the entry has none.</summary>
    /// <param name="id">The entry's Kiln id.</param>
    /// <param name="field">The field's Kiln path.</param>
    /// <param name="fallback">The value when the entry has no value of the field.</param>
    public T Get<T>(string id, string field, T fallback = default!)
    {
        var v = Value(id, field);
        if (v is null) return fallback;
        object? o = typeof(T) switch
        {
            var t when t == typeof(int) => checked((int)Math.Round(double.Parse(v.ToJsonString(), CultureInfo.InvariantCulture))),
            var t when t == typeof(long) => v is JsonValue number && number.TryGetValue<long>(out var whole)
                ? whole
                : checked((long)Math.Round(double.Parse(v.ToJsonString(), CultureInfo.InvariantCulture))),
            var t when t == typeof(double) => double.Parse(v.ToJsonString(), CultureInfo.InvariantCulture),
            var t when t == typeof(float) => (float)double.Parse(v.ToJsonString(), CultureInfo.InvariantCulture),
            var t when t == typeof(bool) => v.GetValue<bool>(),
            var t when t == typeof(string) => v.GetValue<string>(),
            var t when t == typeof(string[]) => ((JsonArray)v).Select(x => x!.GetValue<string>()).ToArray(),
            var t when t == typeof(RegistryId) => new RegistryId(v.GetValue<string>()),
            var t when t == typeof(TimeSpan) => TimeSpan.FromSeconds(double.Parse(v.ToJsonString(), CultureInfo.InvariantCulture)),
            _ => throw new InvalidCastException($"{Registry}.{field}: {typeof(T).Name} is not a registry value type"),
        };
        return (T)o!;
    }

    /// <summary>One entry's fields as a copied JSON object; null when there is no such entry.</summary>
    /// <param name="id">Its Kiln id.</param>
    public JsonObject? Entry(string id) => _entries[id]?.DeepClone() as JsonObject;

    internal static DeclaredRegistryValues? Parse(string text)
    {
        if (JsonNode.Parse(text) is not JsonObject o || o["registry"]?.GetValue<string>() is not { } name) return null;
        return new(name, o["generation"]?.GetValue<ulong>() ?? 0, o["entries"] as JsonObject ?? [], o["staged"]?.GetValue<bool>() ?? true);
    }
}

/// <summary>Exact input for a named integer edit. Version is a minimum within the declared breaking line.
/// AllowRelativeChanges must match the field's number operations policy.</summary>
/// <param name="Registry">Qualified name of the registry that declares the field.</param>
/// <param name="Entry">Qualified name of the entry to edit.</param>
/// <param name="Field">Name of the integer field within the entry.</param>
/// <param name="Version">Minimum compatible schema version.</param>
/// <param name="Minimum">Declared inclusive lower bound.</param>
/// <param name="Maximum">Declared inclusive upper bound.</param>
/// <param name="Default">Default value declared by the schema, independent of the current edit.</param>
/// <param name="AllowRelativeChanges">Whether the schema permits relative number operations.</param>
/// <param name="Applies">Point at which the registry applies this field's edits.</param>
[Experimental("KILNX031")]
public readonly record struct DeclaredNumberField(string Registry, string Entry, string Field, string Version,
    int Minimum, int Maximum, int Default, bool AllowRelativeChanges, RegistryApplies Applies);

public static partial class Registries
{
    /// <summary>Declares a registry of this mod from a schema document (the format of <c>registries/&lt;name&gt;.json</c>:
    /// registrySchema 1 with <c>"registry": "&lt;this mod&gt;:&lt;name&gt;"</c>, <c>"declaredBy"</c>, <c>"backend"</c>, the
    /// fields and optional entries). Call it in OnLoad, before the stage; a file in the mod's registries/ folder declares the
    /// same way without code. Other mods edit it from then on as they edit the game's registries. Since 0.2.0-dev.32.</summary>
    /// <param name="schemaJson">The schema document.</param>
    /// <returns>Ok, or every reason Kiln refused it. A late call (code of a mod that already unloaded: its own thread, a timer
    /// or an await that resumed after it; a boot-time author's code after its OnBoot) declares nothing: not Ok, "the mod has
    /// unloaded" (since 1.0).</returns>
    /// <exception cref="RegistryContextException">The retired instance's own call (the mod's code that Kiln runs as it unloads,
    /// after its OnUnload): the mod retired, as before 1.0.</exception>
    [AnyThread, RequiresCapability("kiln.registry")]
    [Experimental("KILNX031")]
    public static RegistryDeclareResult Declare(string schemaJson)
    {
        ArgumentException.ThrowIfNullOrEmpty(schemaJson);
        if (CallingMod("Registries.Declare", out _) is not { } mod) return LateDeclare;
        var (rc, text) = DeclaredNative.Require().Declare(mod.Owner, schemaJson);
        return Result(rc, text);
    }

    /// <summary>A declared registry's resolved values (this mod's, another mod's, Kiln's kiln:*): a copied snapshot; null when
    /// no registry of that name is declared. Before the stage it holds the declaration's and its binder's entries.</summary>
    /// <param name="registry">The registry's name (<c>"busy-hands:workshops"</c>, <c>"kiln:rarityRolls"</c>).</param>
    [AnyThread]
    [Experimental("KILNX031")]
    public static DeclaredRegistryValues? Declared(string registry)
    {
        ArgumentException.ThrowIfNullOrEmpty(registry);
        var b = DeclaredNative.Backend();
        if (b is null) return null;
        var (rc, text) = b.Resolved(registry);
        return rc == DeclaredNative.Ok ? DeclaredRegistryValues.Parse(text) : null;
    }

    /// <summary>A binder registry's entries ("backend": "binder"), from the mod that declared it: <c>{"&lt;kiln id&gt;":
    /// {"&lt;field&gt;": value}}</c>, replacing the ones given before. They are the registry's values below every edit; after
    /// the stage the registry composes again with every mod's edits on top and <see cref="WatchDeclared"/> handlers get the
    /// new values.</summary>
    /// <param name="registry">The registry's name.</param>
    /// <param name="entries">The entries.</param>
    /// <returns>Ok, or every reason Kiln refused them. A late call (as for <see cref="Declare"/>) sets nothing: not Ok, "the
    /// mod has unloaded" (since 1.0).</returns>
    /// <exception cref="RegistryContextException">The retired instance's own call: the mod retired, as before 1.0 (see
    /// <see cref="Declare"/>).</exception>
    [AnyThread, RequiresCapability("kiln.registry")]
    [Experimental("KILNX031")]
    public static RegistryDeclareResult SetDeclaredEntries(string registry, JsonObject entries)
    {
        ArgumentException.ThrowIfNullOrEmpty(registry); ArgumentNullException.ThrowIfNull(entries);
        var native = DeclaredNative.Require();
        if (CallingMod("Registries.SetDeclaredEntries", out _) is not { } mod) return LateDeclare;
        var (rc, text) = native.Entries(mod.Owner, registry, entries.ToJsonString());
        return Result(rc, text);
    }

    /// <summary>Calls <paramref name="changed"/> on this mod's tick with a declared registry's resolved values at the stage's
    /// end and whenever they change (a binder's new entries, a live change); at once with the current ones when the stage
    /// already ran. Dispose to stop; the mod's unload stops it too.</summary>
    /// <param name="registry">The registry's name.</param>
    /// <param name="changed">The handler.</param>
    /// <returns>The watch. A late call (as for <see cref="Declare"/>) watches nothing: its watch never calls, and disposing it
    /// does nothing (since 1.0).</returns>
    /// <exception cref="RegistryContextException">The retired instance's own call: the mod retired, as before 1.0 (see
    /// <see cref="Declare"/>).</exception>
    [AnyThread, RequiresCapability("kiln.registry")]
    [Experimental("KILNX031")]
    public static IDisposable WatchDeclared(string registry, Action<DeclaredRegistryValues> changed)
    {
        ArgumentException.ThrowIfNullOrEmpty(registry); ArgumentNullException.ThrowIfNull(changed);
        if (CallingMod("Registries.WatchDeclared", out _) is not { } mod) return DeclaredWatchers.None;
        return DeclaredWatchers.Add(registry, values => { if (mod.Alive) mod.Scheduler.Post(() => ModInvoke.Run(mod, () => changed(values), "declared registry")); }, mod);
    }

    /// <summary>A live change of declared registries after the stage, in this mod's name: IR edits (field and list edits; the
    /// edit IR of a data pack's "registry" section, one batch). It is this mod's layer until <see cref="RevertDeclared"/> or
    /// the mod's unload; the result names the edits Kiln refused and why.</summary>
    /// <param name="edits">The edits, as an IR "edits" array.</param>
    /// <returns>The change. A late call (as for <see cref="Declare"/>) changes nothing: handle 0, nothing taken, refused with
    /// "the mod has unloaded" (since 1.0).</returns>
    /// <exception cref="RegistryContextException">The retired instance's own call: the mod retired, as before 1.0 (see
    /// <see cref="Declare"/>).</exception>
    [AnyThread, RequiresCapability("kiln.registry")]
    [Experimental("KILNX031")]
    public static DeclaredChange ChangeDeclared(JsonArray edits)
    {
        ArgumentNullException.ThrowIfNull(edits);
        if (CallingMod("Registries.ChangeDeclared", out _) is not { } mod) return LateChange;
        var ir = new JsonObject { ["ir"] = 1, ["mod"] = mod.Info.Id.ToLowerInvariant(), ["stage"] = "alter", ["source"] = "managed:" + mod.Info.Id, ["edits"] = edits.DeepClone() };
        return SubmitDeclared(mod, ir);
    }

    /// <summary>Submit one reversible set under a key local to this mod. Revert the handle before reusing the key.
    /// A successful submission can still be overridden by another writer. Older registry hosts refuse the envelope. A late
    /// call (as for <see cref="Declare"/>) submits nothing: handle 0, refused with "the mod has unloaded" (since 1.0).</summary>
    /// <exception cref="RegistryContextException">The retired instance's own call: the mod retired, as before 1.0 (see
    /// <see cref="Declare"/>).</exception>
    [Experimental("KILNX031"), TickThreadOnly, RequiresCapability("kiln.registry")]
    public static DeclaredChange SetDeclaredNumber(string key, DeclaredNumberField target, int value)
    {
        if (CallingMod("Registries.SetDeclaredNumber", out _) is not { } mod) return LateChange;
        if (LibraryExecution.ReadOnly || LibraryExecution.InObservation || !Game.IsTickThread || !Kiln.Backend.Current.OnServerWorldThread)
            throw new InvalidOperationException("Submit a named registry edit from an independent server tick.");
        if (key is null || !Regex.IsMatch(key, @"\A[a-z][a-zA-Z0-9]{0,63}\z"))
            throw new ArgumentException("Use a lower camel case edit key.", nameof(key));
        if (value < target.Minimum || value > target.Maximum) throw new ArgumentOutOfRangeException(nameof(value));
        string applies = target.Applies switch
        {
            RegistryApplies.Now => "now", RegistryApplies.WorldLoad => "worldLoad", RegistryApplies.Restart => "restart",
            _ => throw new ArgumentOutOfRangeException(nameof(target)),
        };
        var edit = new JsonObject { ["registry"] = target.Registry, ["select"] = new JsonObject { ["id"] = target.Entry },
            ["field"] = target.Field, ["op"] = value };
        var pin = new JsonObject { ["version"] = target.Version, ["type"] = "int", ["min"] = target.Minimum,
            ["max"] = target.Maximum, ["default"] = target.Default, ["ops"] = target.AllowRelativeChanges ? "number" : "set",
            ["applies"] = applies };
        var batch = new JsonObject { ["ir"] = 1, ["mod"] = mod.Info.Id.ToLowerInvariant(), ["stage"] = "alter",
            ["edits"] = new JsonArray(edit) };
        return SubmitDeclared(mod, new JsonObject { ["libraryEdit"] = 1, ["key"] = key, ["requires"] = pin, ["batch"] = batch });
    }

    private static DeclaredChange SubmitDeclared(ModContext mod, JsonObject ir)
    {
        var (rc, handle, text) = DeclaredNative.Require().Change(mod.Owner, ir.ToJsonString());
        var j = JsonNode.Parse(text) as JsonObject;
        var refused = (j?["refused"] as JsonArray)?.Select(x => x?["reason"]?.GetValue<string>() ?? "").ToArray() ?? [];
        if (rc != DeclaredNative.Ok && j?["error"]?.GetValue<string>() is { } e) refused = [.. refused, e];
        return new(handle, j?["accepted"]?.GetValue<int>() ?? 0, refused);
    }

    /// <summary>Takes back a live change of declared registries this mod made.</summary>
    /// <param name="handle">What <see cref="ChangeDeclared"/> gave.</param>
    /// <returns>True when it was taken back. False for a late call (as for <see cref="Declare"/>), which takes back nothing
    /// (an unloaded mod's changes went with it; since 1.0).</returns>
    /// <exception cref="RegistryContextException">The retired instance's own call: the mod retired, as before 1.0 (see
    /// <see cref="Declare"/>).</exception>
    [AnyThread, RequiresCapability("kiln.registry")]
    [Experimental("KILNX031")]
    public static bool RevertDeclared(ulong handle)
    {
        if (handle == 0) return false;
        var native = DeclaredNative.Require();
        return CallingMod("Registries.RevertDeclared", out _) is { } mod && native.Revert(mod.Owner, handle) == DeclaredNative.Ok;
    }

    // A late call (code of a mod that already unloaded: its own thread, a timer or an await that resumed after it; a boot-time
    // author's code after its OnBoot) reaches no back-end: these are its answers (CallingMod).
    private static RegistryDeclareResult LateDeclare => new(false, [UnloadedReason]);
    private static DeclaredChange LateChange => new(0, 0, [UnloadedReason]);

    private static RegistryDeclareResult Result(int rc, string text)
    {
        var j = JsonNode.Parse(text) as JsonObject;
        var errors = (j?["errors"] as JsonArray)?.Select(x => x?.GetValue<string>() ?? "").ToList() ?? [];
        if (j?["error"]?.GetValue<string>() is { } e) errors.Add(e);
        if (rc != DeclaredNative.Ok && errors.Count == 0) errors.Add($"kiln.registry.declared refused it ({rc})");
        return new(rc == DeclaredNative.Ok, errors);
    }
}

/// <summary>Kiln's own declared registries (kiln:*): the binder side Kiln's services use, under a Kiln owner. Internal.</summary>
internal static class KilnDeclared
{
    private static ulong _owner;
    private static ulong Owner
    {
        get
        {
            if (_owner == 0) _owner = Kiln.Backend.Current.OwnerCreate("kiln.registry.declared");
            return _owner;
        }
    }

    /// <summary>Replaces a kiln: binder registry's entries; null when taken, else why not. False when kiln.content has no
    /// declared registries (an older one, or none here).</summary>
    internal static string? Provide(string registry, JsonObject entries)
    {
        var b = DeclaredNative.Backend();
        if (b is null) return "kiln.registry.declared is not here";
        var (rc, text) = b.Entries(Owner, registry, entries.ToJsonString());
        if (rc == DeclaredNative.Ok) return null;
        return (JsonNode.Parse(text) as JsonObject)?["error"]?.GetValue<string>() ?? $"refused ({rc})";
    }

    /// <summary>changed gets the registry's values at the stage's end and after every change, on the thread that changed
    /// them (never under a Kiln lock): a service marshals to its own thread.</summary>
    internal static IDisposable Watch(string registry, Action<DeclaredRegistryValues> changed) => DeclaredWatchers.Add(registry, changed, null);

    internal static DeclaredRegistryValues? Values(string registry) => Registries.Declared(registry);
}

/// <summary>The process's one native subscription ("*") and the managed handlers by registry.</summary>
internal static unsafe class DeclaredWatchers
{
    private static readonly object Gate = new();
    private static readonly List<(string Registry, Action<DeclaredRegistryValues> Fn, ModContext? Mod)> Handlers = [];
    private static bool _subscribed;

    /// <summary>A watch that never calls: a late WatchDeclared's answer.</summary>
    internal static readonly IDisposable None = new Stop(() => { });

    internal static IDisposable Add(string registry, Action<DeclaredRegistryValues> fn, ModContext? mod)
    {
        var item = (registry, fn, mod);
        Action remove = () => { lock (Gate) Handlers.Remove(item); };
        // a mod that went gone after its late check stores nothing (its Retiring would never run, and the handler would hold it)
        if (mod is null) lock (Gate) Handlers.Add(item);
        else if (!mod.TryRegister(() => { lock (Gate) Handlers.Add(item); }, remove, remove)) return None;
        EnsureSubscribed();
        // already resolved: the current values at once (as the native subscription gives a new subscriber)
        if (Registries.Declared(registry) is { Staged: true } now) fn(now);
        return new Stop(() => { lock (Gate) Handlers.Remove(item); });
    }

    internal static void Dispatch(string registry, string text)
    {
        var values = DeclaredRegistryValues.Parse(text);
        if (values is null) return;
        (string Registry, Action<DeclaredRegistryValues> Fn, ModContext? Mod)[] handlers;
        lock (Gate) handlers = [.. Handlers];
        foreach (var (reg, fn, mod) in handlers)
        {
            if (reg != "*" && reg != registry) continue;
            try { fn(values); }
            catch (Exception e) { (mod?.Log ?? null)?.Warn($"registry: a declared registry handler of {registry} threw: {e.Message}"); }
        }
    }

    private static void EnsureSubscribed()
    {
        lock (Gate)
        {
            if (_subscribed) return;
            var b = DeclaredNative.Backend();
            if (b is null) return;
            _subscribed = b.SubscribeAll(Dispatch);
        }
    }

    private sealed class Stop(Action stop) : IDisposable
    {
        private Action? _stop = stop;
        public void Dispose() => Interlocked.Exchange(ref _stop, null)?.Invoke();
    }
}

/// <summary>kiln.registry.declared v1's table (kiln_registry_declared.h), or a test's backend.</summary>
internal static unsafe class DeclaredNative
{
    internal const string Service = "kiln.registry.declared";
    internal const int Ok = 0;

    internal interface IBackend
    {
        (int Rc, string Text) Declare(ulong owner, string schema);
        (int Rc, string Text) Entries(ulong owner, string registry, string entries);
        (int Rc, string Text) Resolved(string registry);
        (int Rc, ulong Handle, string Text) Change(ulong owner, string ir);
        int Revert(ulong owner, ulong handle);
        bool SubscribeAll(Action<string, string> fn);
        (int Rc, string Text) List();
    }

    /// <summary>Tests: a fake instead of the native table.</summary>
    internal static IBackend? TestBackend;

    internal static IBackend? Backend() => TestBackend ?? NativeBackend.Instance;
    internal static IBackend Require() => Backend() ?? throw new KilnUnavailableException(Service, "kiln.content serves no declared registries here");

    [StructLayout(LayoutKind.Sequential)]
    internal struct Table  // internal: the tests' fake table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<ulong, NativeStr, byte*, nuint, nuint*, int> Declare;
        public delegate* unmanaged[Cdecl]<ulong, NativeStr, NativeStr, byte*, nuint, nuint*, int> Entries;
        public delegate* unmanaged[Cdecl]<NativeStr, byte*, nuint, nuint*, int> Resolved;
        public delegate* unmanaged[Cdecl]<uint, NativeStr, NativeStr, NativeStr, byte*, nuint, nuint*, int> Read;
        public delegate* unmanaged[Cdecl]<ulong, NativeStr, ulong*, byte*, nuint, nuint*, int> Change;
        public delegate* unmanaged[Cdecl]<ulong, ulong, int> Revert;
        public delegate* unmanaged[Cdecl]<ulong, NativeStr, delegate* unmanaged[Cdecl]<NativeStr, NativeStr, ulong, void*, void>, void*, ulong*, int> Subscribe;
        public delegate* unmanaged[Cdecl]<ulong, int> Unsubscribe;
        public delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, int> List;
    }

    internal sealed class NativeBackend : IBackend  // internal: the tests' fake table under it
    {
        private static readonly object Gate = new();
        private static NativeBackend? _instance;
        private static Action<string, string>? _all;
        private readonly Table* _t;
        internal NativeBackend(Table* t) => _t = t;

        internal static NativeBackend? Instance
        {
            get
            {
                if (_instance is not null) return _instance;
                lock (Gate)
                {
                    if (_instance is not null) return _instance;
                    var t = (Table*)Kiln.Backend.Current.Service(Service, 1);
                    if (t == null || t->Header.Size < (uint)sizeof(Table) || t->List == null) return null;
                    return _instance = new NativeBackend(t);
                }
            }
        }

        private static (int, string) Text(Func<nint, nuint, nint, int> call)
        {
            var buf = new byte[8192];
            while (true)
            {
                nuint len = 0;
                int rc;
                fixed (byte* b = buf) rc = call((nint)b, (nuint)buf.Length, (nint)(&len));
                if ((int)len < buf.Length) return (rc, Encoding.UTF8.GetString(buf, 0, (int)len));
                buf = new byte[(int)len + 1024];
            }
        }

        // A changing member runs once (review-gate-g13 R11): its report is never BUFFER_TOO_SMALL (kiln_registry_declared.h), and
        // calling it again for a longer buffer made the change twice (a second layer, a relative op applied twice, the first
        // handle lost). A report longer than the buffer is cut: what it says first (accepted, the whole refusal rows it holds)
        // is read, and one more row says how many bytes it had.
        private static (int, string) Once(Func<nint, nuint, nint, int> call)
        {
            var buf = new byte[65536];
            nuint len = 0;
            int rc;
            fixed (byte* b = buf) rc = call((nint)b, (nuint)buf.Length, (nint)(&len));
            if (len < (nuint)buf.Length) return (rc, Encoding.UTF8.GetString(buf, 0, (int)len));
            var cut = Encoding.UTF8.GetString(buf, 0, buf.Length - 1);
            var accepted = Regex.Match(cut, "\"accepted\":(\\d+)");
            var rows = new JsonArray();
            foreach (Match row in Regex.Matches(cut, "\\{\"n\":(\\d+),\"reason\":(\"(?:[^\"\\\\]|\\\\.)*\")\\}"))
                rows.Add(new JsonObject { ["n"] = long.Parse(row.Groups[1].Value, CultureInfo.InvariantCulture), ["reason"] = JsonNode.Parse(row.Groups[2].Value)?.GetValue<string>() });
            rows.Add(new JsonObject { ["n"] = -1, ["reason"] = string.Create(CultureInfo.InvariantCulture, $"kiln.registry.declared's report of this change had {len} bytes: the refusals past the first {rows.Count} are not here") });
            return (rc, new JsonObject { ["accepted"] = accepted.Success ? int.Parse(accepted.Groups[1].Value, CultureInfo.InvariantCulture) : 0, ["refused"] = rows }.ToJsonString());
        }

        private static T With<T>(string a, Func<NativeStr, T> call)
        {
            var bytes = Encoding.UTF8.GetBytes(a);
            fixed (byte* p = bytes) return call(new NativeStr { Ptr = p, Len = (nuint)bytes.Length });
        }

        public (int Rc, string Text) Declare(ulong owner, string schema) =>
            With(schema, s => Text((b, c, l) => _t->Declare(owner, s, (byte*)b, c, (nuint*)l)));
        public (int Rc, string Text) Entries(ulong owner, string registry, string entries) =>
            With(registry, r => With(entries, e => Text((b, c, l) => _t->Entries(owner, r, e, (byte*)b, c, (nuint*)l))));
        public (int Rc, string Text) Resolved(string registry) => With(registry, r => Text((b, c, l) => _t->Resolved(r, (byte*)b, c, (nuint*)l)));
        public (int Rc, ulong Handle, string Text) Change(ulong owner, string ir)
        {
            var h = new ulong[1];
            var (rc, text) = With(ir, s => Once((b, c, l) => { fixed (ulong* hp = h) return _t->Change(owner, s, hp, (byte*)b, c, (nuint*)l); }));
            return (rc, h[0], text);
        }
        public int Revert(ulong owner, ulong handle) => _t->Revert(owner, handle);
        public (int Rc, string Text) List() => Text((b, c, l) => _t->List((byte*)b, c, (nuint*)l));
        public bool SubscribeAll(Action<string, string> fn)
        {
            _all = fn;
            var handle = new ulong[1];
            var owner = Kiln.Backend.Current.OwnerCreate("kiln.registry.declared.watch");
            return With("*", r => { fixed (ulong* hp = handle) return _t->Subscribe(owner, r, &OnValues, null, hp); }) == Ok;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void OnValues(NativeStr registry, NativeStr text, ulong generation, void* user)
        {
            try { _all?.Invoke(registry.ToString(), text.ToString()); }
            catch (Exception) { /* a managed handler's fault never reaches native code */ }
        }
    }
}
