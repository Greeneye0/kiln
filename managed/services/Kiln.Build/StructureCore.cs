// SPDX-License-Identifier: MIT
// Data-pack structures (K13, since 0.2.0-dev.32.16), the part with no game: the "structures" section of a mod's
// content/*.json (StructureRules), the book of every pack file's rules (StructureBook) and the runner that decides what to
// place when (StructureRunner). Structures.cs binds them to kiln.content's pack sections and places through
// Build.PlaceOnce / Schematic.Paste as the pack's mod. Usage: docs/kiln/services/build.md, "Structures in data packs".
using System.Globalization;
using System.Text.Json;

namespace Kiln;

/// <summary>One structure of a data pack: a schematic in the mod's <c>structures/</c> folder and when it is placed.</summary>
internal sealed class StructureRule
{
    public required string Owner { get; init; }
    public required string Source { get; init; }
    public required string Mod { get; init; }
    public required string Name { get; init; }
    public required string File { get; init; }
    public required string DisplayName { get; init; }
    public required Schematic Schematic { get; init; }
    public StructurePlacement Placement { get; init; }
    public string? Event { get; init; }
    public WorldPosition? At { get; init; }
    public int Rotation { get; init; }
    public PasteMode Mode { get; init; }
    public bool ClearProps { get; init; }
    public BuildFlags Flags { get; init; }
    public bool Repeat { get; init; }

    /// <summary><c>&lt;mod&gt;:&lt;name&gt;</c>.</summary>
    public string Id => Mod + ":" + Name;

    /// <summary>The PlaceOnce key under the mod (<see cref="Build.PlaceOnce(string, Schematic, WorldPosition, PasteOptions)"/>).</summary>
    public string Key => "structure:" + Name;
}

/// <summary>What one "structures" section held: its rules, and what was wrong with the others.</summary>
internal sealed record StructureParse(List<StructureRule> Rules, List<string> Errors, List<string> Warnings);

/// <summary>Reads a "structures" section.</summary>
internal static class StructureRules
{
    /// <summary>The section's name in content/*.json.</summary>
    public const string Section = "structures";

    /// <summary>The mod folder's subfolder the schematics are in.</summary>
    public const string Folder = "structures";

    private const int MaxName = 64;
    private const int MaxFile = 128;
    private const int MaxEvent = 128;

    private static readonly HashSet<string> Known =
        ["schematic", "place", "at", "rotation", "mode", "clearProps", "flags", "event", "repeat", "displayName", "comment"];

    private static readonly Dictionary<string, BuildFlags> FlagNames = new(StringComparer.Ordinal)
    {
        ["inBases"] = BuildFlags.InBases,
        ["respectZones"] = BuildFlags.RespectZones,
        ["allowAltars"] = BuildFlags.AllowAltars,
        ["transient"] = BuildFlags.Transient,
        ["gameSave"] = BuildFlags.GameSave,
    };

    private static readonly JsonDocumentOptions Options = new() { CommentHandling = JsonCommentHandling.Skip };

    /// <summary>The mod an owner of kiln.content names: <c>pack:&lt;mod&gt;</c> (a data pack), <c>mod:&lt;mod&gt;</c>
    /// (<c>Content.Apply</c>); null for the content sync's layer (<c>sync</c>) and anything else.</summary>
    public static string? ModOf(string owner) =>
        owner.StartsWith("pack:", StringComparison.Ordinal) ? owner[5..]
        : owner.StartsWith("mod:", StringComparison.Ordinal) ? owner[4..]
        : null;

    /// <summary>Reads one section's value. <paramref name="modDirectory"/> gives a mod's folder (null when it is not
    /// known), <paramref name="load"/> reads a schematic file. A bad structure is an error naming it; the others still
    /// read. The content sync's layer (owner <c>sync</c>, a joined game's copy of the server's packs) reads as nothing:
    /// structures are the server's.</summary>
    public static StructureParse Parse(string json, string owner, string source, Func<string, string?> modDirectory,
        Func<string, Schematic> load)
    {
        var result = new StructureParse([], [], []);
        if (owner == "sync") return result;
        var mod = ModOf(owner);
        if (string.IsNullOrEmpty(mod))
        {
            result.Warnings.Add($"structures from {owner} are not read: only a mod's data packs and Content.Apply name a mod");
            return result;
        }
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, Options);
        }
        catch (JsonException e)
        {
            result.Errors.Add($"the structures section is not valid JSON: {e.Message}");
            return result;
        }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                result.Errors.Add("the structures section must be an object of structures by name ({ \"<name>\": { ... } })");
                return result;
            }
            var directory = modDirectory(mod);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (p.Name.StartsWith('@')) continue;  // the content sync's @fields
                if (p.Name == "comment" && p.Value.ValueKind == JsonValueKind.String) continue;  // a note, as in other sections
                if (!seen.Add(p.Name))
                {
                    result.Errors.Add($"structure '{p.Name}': declared twice in this section");
                    continue;
                }
                var rule = One(p.Name, p.Value, owner, source, mod, directory, load, result.Warnings, out var error);
                if (rule is null) result.Errors.Add($"structure '{p.Name}': {error}");
                else result.Rules.Add(rule);
            }
        }
        return result;
    }

    private static StructureRule? One(string name, JsonElement v, string owner, string source, string mod, string? directory,
        Func<string, Schematic> load, List<string> warnings, out string error)
    {
        error = "";
        if (!IsName(name, MaxName))
        {
            error = $"a structure's name has letters, digits, '-', '_' and '.' (at most {MaxName})";
            return null;
        }
        if (v.ValueKind != JsonValueKind.Object)
        {
            error = "must be an object ({ \"schematic\": ..., \"place\": ..., \"at\": [x, y, z] })";
            return null;
        }
        foreach (var k in v.EnumerateObject())
            if (!Known.Contains(k.Name))
                warnings.Add($"structure '{name}': unknown key '{k.Name}' (ignored)");

        // when
        var placement = StructurePlacement.Once;
        if (v.TryGetProperty("place", out var pl))
        {
            placement = pl.ValueKind == JsonValueKind.String ? pl.GetString() switch
            {
                "once" => StructurePlacement.Once,
                "command" => StructurePlacement.Command,
                "event" => StructurePlacement.Event,
                _ => (StructurePlacement)(-1),
            } : (StructurePlacement)(-1);
            if ((int)placement < 0)
            {
                error = "\"place\" is \"once\", \"command\" or \"event\"";
                return null;
            }
        }
        string? ev = null;
        if (v.TryGetProperty("event", out var e))
        {
            if (e.ValueKind != JsonValueKind.String || e.GetString()!.Trim() is not { Length: > 0 and <= MaxEvent } name2)
            {
                error = $"\"event\" is the event's name (text, 1 to {MaxEvent} characters)";
                return null;
            }
            if (placement == StructurePlacement.Event) ev = name2;
            else warnings.Add($"structure '{name}': \"event\" is ignored: it is placed {Word(placement)}, not on an event");
        }
        if (placement == StructurePlacement.Event && ev is null)
        {
            error = "a structure placed on an event names it: \"event\": \"<name>\"";
            return null;
        }
        var repeat = false;
        if (v.TryGetProperty("repeat", out var rp))
        {
            if (rp.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                error = "\"repeat\" is true or false";
                return null;
            }
            repeat = rp.GetBoolean();
            if (repeat && placement == StructurePlacement.Once)
            {
                error = "\"repeat\" is for structures placed on a command or an event: \"once\" places once per world";
                return null;
            }
        }

        // where
        WorldPosition? at = null;
        if (v.TryGetProperty("at", out var a))
        {
            if (a.ValueKind != JsonValueKind.Array || a.GetArrayLength() != 3 || a.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.Number)
                || a.EnumerateArray().Select(x => x.GetDouble()).Any(d => !double.IsFinite(d)))
            {
                error = "\"at\" is a position in world metres: [x, y, z]";
                return null;
            }
            var xyz = a.EnumerateArray().Select(x => x.GetDouble()).ToArray();
            at = new WorldPosition(xyz[0], xyz[1], xyz[2]);
        }
        if (placement == StructurePlacement.Once && at is null)
        {
            error = "a structure placed once per world needs its point: \"at\": [x, y, z] in world metres";
            return null;
        }
        var rotation = 0;
        if (v.TryGetProperty("rotation", out var r))
        {
            if (r.ValueKind != JsonValueKind.Number || !r.TryGetInt32(out var deg) || deg is not (0 or 90 or 180 or 270))
            {
                error = "\"rotation\" is 0, 90, 180 or 270 (degrees about the vertical)";
                return null;
            }
            rotation = deg / 90;
        }

        // how
        var mode = PasteMode.Replace;
        if (v.TryGetProperty("mode", out var m))
        {
            switch (m.ValueKind == JsonValueKind.String ? m.GetString() : null)
            {
                case "replace": mode = PasteMode.Replace; break;
                case "merge": mode = PasteMode.Merge; break;
                default:
                    error = "\"mode\" is \"replace\" (every cell, air too) or \"merge\" (only the schematic's solid cells)";
                    return null;
            }
        }
        var clearProps = false;
        if (v.TryGetProperty("clearProps", out var cp))
        {
            if (cp.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                error = "\"clearProps\" is true or false";
                return null;
            }
            clearProps = cp.GetBoolean();
        }
        var flags = BuildFlags.None;
        if (v.TryGetProperty("flags", out var fl))
        {
            if (fl.ValueKind != JsonValueKind.Array)
            {
                error = $"\"flags\" is a list of {string.Join(", ", FlagNames.Keys)}";
                return null;
            }
            foreach (var f in fl.EnumerateArray())
            {
                var s = f.ValueKind == JsonValueKind.String ? f.GetString() : f.GetRawText();
                if (s is null || !FlagNames.TryGetValue(s, out var bit))
                {
                    error = $"flag '{s}' is not one a structure takes ({string.Join(", ", FlagNames.Keys)})";
                    return null;
                }
                flags |= bit;
            }
        }
        if ((flags & BuildFlags.Transient) != 0 && (flags & BuildFlags.GameSave) != 0)
        {
            error = "flags transient and gameSave exclude each other";
            return null;
        }
        if ((flags & BuildFlags.Transient) != 0 && !repeat)
        {
            error = "a transient structure is gone after a restart, so a once-per-world record would claim one the world no longer " +
                    "has: transient needs \"repeat\": true (and a command or an event)";
            return null;
        }
        var display = (string?)null;
        if (v.TryGetProperty("displayName", out var dn))
        {
            if (dn.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(dn.GetString()))
            {
                error = "\"displayName\" is a text players read";
                return null;
            }
            display = dn.GetString()!.Trim();
        }

        // what
        var file = name;
        if (v.TryGetProperty("schematic", out var sc))
        {
            if (sc.ValueKind != JsonValueKind.String)
            {
                error = "\"schematic\" is a file name in the mod's structures/ folder";
                return null;
            }
            file = sc.GetString()!;
        }
        if (!file.EndsWith(".kschem", StringComparison.OrdinalIgnoreCase)) file += ".kschem";
        if (!IsName(file, MaxFile) || file.StartsWith('.'))
        {
            error = $"\"schematic\" names a file in the mod's structures/ folder (letters, digits, '-', '_' and '.'; no path): '{file}'";
            return null;
        }
        var relative = Folder + "/" + file;
        if (directory is null)
        {
            error = $"the folder of mod {mod} is not known, so {relative} cannot be read";
            return null;
        }
        var folder = Path.GetFullPath(Path.Combine(ModFiles.ContentDirectory(directory), Folder));
        var path = Path.GetFullPath(Path.Combine(folder, file));
        if (!path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            error = $"\"schematic\" names a file in the mod's structures/ folder: '{file}'";
            return null;
        }
        if (!System.IO.File.Exists(path))
        {
            error = $"{relative} is not in mod {mod}'s folder";
            return null;
        }
        Schematic schematic;
        try
        {
            schematic = load(path);
        }
        catch (Exception x) when (x is not OutOfMemoryException)  // a mod's file: whatever the reader throws on it
        {
            error = $"{relative} cannot be read as a schematic: {x.Message}";
            return null;
        }
        if (display is null) display = string.IsNullOrWhiteSpace(schematic.Name) ? name : schematic.Name.Trim();
        return new StructureRule
        {
            Owner = owner, Source = source, Mod = mod, Name = name, File = relative, DisplayName = display, Schematic = schematic,
            Placement = placement, Event = ev, At = at, Rotation = rotation, Mode = mode, ClearProps = clearProps, Flags = flags,
            Repeat = repeat,
        };
    }

    /// <summary>How a structure is placed, in words.</summary>
    public static string Word(StructurePlacement p) => p switch
    {
        StructurePlacement.Once => "once per world",
        StructurePlacement.Command => "on a command",
        StructurePlacement.Event => "on an event",
        _ => p.ToString(),
    };

    private static bool IsName(string s, int max) =>
        s.Length is > 0 and <= 128 && s.Length <= max && !s.Contains("..", StringComparison.Ordinal)
        && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}

/// <summary>Every pack file's structures, in the order kiln.content applied them. A structure a later file of the same mod
/// declares again replaces the earlier one. Tick thread (kiln.content's pack application and the service tick).</summary>
internal sealed class StructureBook
{
    private readonly List<(string Owner, string Source, List<StructureRule> Rules)> _files = [];

    /// <summary>Grows with every change.</summary>
    public int Version { get; private set; }

    /// <summary>The rules of one pack file (replacing what it had). Returns a warning per structure another file of the mod
    /// declared already.</summary>
    public IReadOnlyList<string> Apply(string owner, string source, List<StructureRule> rules)
    {
        var warnings = new List<string>();
        foreach (var r in rules)
            foreach (var other in _files)
                if (other.Source != source && other.Rules.Any(o => string.Equals(o.Id, r.Id, StringComparison.OrdinalIgnoreCase)))
                    warnings.Add($"structure '{r.Name}' of {r.Mod} is also declared in {other.Source}: the one that applies later wins");
        var i = _files.FindIndex(f => f.Owner == owner && f.Source == source);
        if (i >= 0) _files[i] = (owner, source, rules);
        else _files.Add((owner, source, rules));
        Version++;
        return warnings;
    }

    /// <summary>What kiln.content takes off: one pack file (<paramref name="source"/>), every file of an owner (source
    /// null), or everything (owner empty: the world reset).</summary>
    public void Revert(string owner, string? source)
    {
        if (owner.Length == 0) _files.Clear();
        else _files.RemoveAll(f => f.Owner == owner && (source is null || f.Source == source));
        Version++;
    }

    /// <summary>Every structure, each id once (the declaration applied last), in the order ids were first declared.</summary>
    public IReadOnlyList<StructureRule> All()
    {
        var byId = new Dictionary<string, StructureRule>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        foreach (var f in _files)
            foreach (var r in f.Rules)
            {
                if (!byId.ContainsKey(r.Id)) order.Add(r.Id);
                byId[r.Id] = r;
            }
        return order.Select(id => byId[id]).ToList();
    }

    /// <summary>The structure <c>&lt;mod&gt;:&lt;name&gt;</c> (ignoring case), or null.</summary>
    public StructureRule? Find(string id)
    {
        StructureRule? found = null;
        foreach (var f in _files)
            foreach (var r in f.Rules)
                if (string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase))
                    found = r;
        return found;
    }

    /// <summary>The mods with at least one structure.</summary>
    public IEnumerable<string> Mods => _files.SelectMany(f => f.Rules).Select(r => r.Mod).Distinct(StringComparer.Ordinal);
}

/// <summary>Where the runner places: the game (Structures.cs) or a test's fake.</summary>
internal interface IStructureWorld
{
    /// <summary>A server world runs in this process and its mod data (WorldData) is this world's.</summary>
    bool Ready { get; }

    /// <summary>The row <c>build.structures</c> is on. Nothing is placed at the start while it is off: without
    /// <c>build.persist</c> a "once" structure would be gone after a restart while its record stays.</summary>
    bool On { get; }

    /// <summary>The running world's id (null when not known).</summary>
    string? WorldId { get; }

    /// <summary>The server session (a new one each time a server world starts in this process).</summary>
    long Session => 0;

    /// <summary>The mod is loaded and alive.</summary>
    bool ModLoaded(string mod);

    /// <summary>Places the structure as its mod: once per world (PlaceOnce under <see cref="StructureRule.Key"/>), or a
    /// paste when it repeats.</summary>
    Task<StructureResult> Place(StructureRule rule, WorldPosition at, int rotation, EntityId actor);

    /// <summary>The mod's once-per-world record of the structure in this world, or null.</summary>
    PlaceOnceRecord? Record(StructureRule rule);

    /// <summary>Forgets the mod's once-per-world record of the structure.</summary>
    bool Forget(StructureRule rule);

    void Log(LogLevel level, string text);
}

/// <summary>Places the "once" structures as soon as the world runs (once per world and rule), and the others when asked.
/// Tick thread.</summary>
internal sealed class StructureRunner(StructureBook book, IStructureWorld world)
{
    private readonly Dictionary<string, StructureRule> _tried = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (StructureRule Rule, TaskCompletionSource<StructureResult> Done)> _running =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _failures = new(StringComparer.OrdinalIgnoreCase);
    private (string World, long Session)? _world;

    private void CheckWorld()
    {
        var now = (World: world.WorldId ?? "", world.Session);
        if (_world == now) return;
        var previous = _world;
        _world = now;
        _tried.Clear();
        _failures.Clear();
        // A first save can supply a world id without ending the session. Only a new session cuts off a paste.
        if (previous?.Session == now.Session || _running.Count == 0) return;
        var ended = _running.Values.ToArray();
        _running.Clear();
        foreach (var (rule, done) in ended)
            done.TrySetResult(StructureResult.Failed(rule, StructureRefusal.WorldNotRunning,
                $"the world ended while {rule.Id} was being placed"));
    }

    /// <summary>The service tick's part.</summary>
    public void Tick()
    {
        var ready = world.Ready;
        if (ready) CheckWorld();
        // a placement whose mod unloaded meanwhile never finishes: the mod's scheduler drops its continuations
        foreach (var (id, run) in _running.ToList())
            if (!world.ModLoaded(run.Rule.Mod))
                Finish(id, run.Done, StructureResult.Failed(run.Rule, StructureRefusal.ModNotLoaded,
                    $"{run.Rule.Mod} was unloaded while {run.Rule.Id} was placed"), automatic: false);
        if (!ready || !world.On) return;
        foreach (var rule in book.All())
        {
            if (rule.Placement != StructurePlacement.Once || rule.At is not { } at) continue;
            if (_tried.TryGetValue(rule.Id, out var was) && ReferenceEquals(was, rule)) continue;
            if (_running.ContainsKey(rule.Id) || !world.ModLoaded(rule.Mod)) continue;
            _tried[rule.Id] = rule;
            _ = Start(rule, at, rule.Rotation, EntityId.None, automatic: true);
        }
    }

    /// <summary>Places one structure (its rule's once or repeat applies).</summary>
    public Task<StructureResult> Place(string id, PlaceStructureOptions? options)
    {
        var rule = book.Find(id);
        if (rule is null)
            return Task.FromResult(StructureResult.Unknown(id, $"no structure '{id}' in the loaded mods' data packs (<mod>:<name>)"));
        return Ask(rule, options, fallback: false);
    }

    /// <summary>Places every structure that waits for the event <paramref name="name"/> (ignoring case), in pack order.
    /// <paramref name="options"/>' point is for the structures without a point of their own.</summary>
    public async Task<IReadOnlyList<StructureResult>> Raise(string name, PlaceStructureOptions? options)
    {
        var rules = book.All().Where(r => r.Placement == StructurePlacement.Event &&
                                          string.Equals(r.Event, name.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        if (rules.Count == 0) return [];
        return await Task.WhenAll(rules.Select(r => Ask(r, options, fallback: true)));
    }

    /// <summary>Forgets a structure's once-per-world record in this world (it is placed again the next time it is asked
    /// for, or at the next start for a "once" structure). False for an unknown id or no record.</summary>
    public bool Forget(string id) => book.Find(id) is { } rule && world.Ready && world.ModLoaded(rule.Mod) && world.Forget(rule);

    /// <summary>Every structure, with its record in this world and why its last placement failed.</summary>
    public IReadOnlyList<PackStructure> List()
    {
        if (world.Ready) CheckWorld();
        var list = new List<PackStructure>();
        foreach (var r in book.All())
        {
            var record = !r.Repeat && world.Ready && world.ModLoaded(r.Mod) ? world.Record(r) : null;
            list.Add(new PackStructure(r, record, _failures.GetValueOrDefault(r.Id)));
        }
        return list;
    }

    // fallback: options' point is only for a rule without one (an event); otherwise it replaces the rule's (a request).
    private Task<StructureResult> Ask(StructureRule rule, PlaceStructureOptions? options, bool fallback)
    {
        if (!world.Ready)
            return Task.FromResult(StructureResult.Failed(rule, StructureRefusal.WorldNotRunning,
                "no server world runs here yet (or its saved data is not read yet)"));
        CheckWorld();
        if (!world.ModLoaded(rule.Mod))
            return Task.FromResult(StructureResult.Failed(rule, StructureRefusal.ModNotLoaded, $"{rule.Mod} is not loaded"));
        if ((fallback ? rule.At ?? options?.At : options?.At ?? rule.At) is not { } at)
            return Task.FromResult(StructureResult.Failed(rule, StructureRefusal.NoPosition,
                $"{rule.Id} has no point of its own (\"at\"): give one"));
        if (_running.ContainsKey(rule.Id))
            return Task.FromResult(StructureResult.Failed(rule, StructureRefusal.Busy, $"{rule.Id} is being placed now"));
        var rotation = options?.Rotation is { } q ? ((q % 4) + 4) % 4 : rule.Rotation;
        return Start(rule, at, rotation, options?.Actor ?? EntityId.None, automatic: false);
    }

    private Task<StructureResult> Start(StructureRule rule, WorldPosition at, int rotation, EntityId actor, bool automatic)
    {
        var done = new TaskCompletionSource<StructureResult>();
        _running[rule.Id] = (rule, done);
        Task<StructureResult> inner;
        try
        {
            inner = world.Place(rule, at, rotation, actor);
        }
        catch (Exception e)
        {
            inner = Task.FromResult(StructureResult.Failed(rule, StructureRefusal.PasteFailed, e.Message));
        }
        inner.ContinueWith(t => Finish(rule.Id, done, t.IsCompletedSuccessfully
                ? t.Result
                : StructureResult.Failed(rule, StructureRefusal.PasteFailed, t.Exception?.InnerException?.Message ?? "the placement was canceled"),
            automatic), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return done.Task;
    }

    private void Finish(string id, TaskCompletionSource<StructureResult> done, StructureResult r, bool automatic)
    {
        if (_running.TryGetValue(id, out var run) && ReferenceEquals(run.Done, done)) _running.Remove(id);
        else return;  // a late answer after the mod unloaded or the world ended
        if (r.Ok) _failures.Remove(id);
        else
        {
            _failures[id] = r.Reason ?? r.Refusal.ToString();
            if (automatic) world.Log(LogLevel.Warn, $"structures: {id} was not placed: {r.Reason}");
        }
        done.TrySetResult(r);
    }
}

/// <summary>How the row <c>build.structures</c> stands on its inputs.</summary>
internal enum StructureRowState
{
    /// <summary>Every input is available.</summary>
    On,
    /// <summary>An input is off for good (unavailable for a reason a later tick does not change).</summary>
    Off,
    /// <summary>No input is off, and one is still pending or not reported yet: decide again on a later tick.</summary>
    Waiting,
}

/// <summary>Decides the row <c>build.structures</c> from its inputs (Structures.cs reports it).</summary>
internal static class StructureRow
{
    /// <summary>Off as soon as one input is unavailable with a reason (not <see cref="CapabilityReason.Unknown"/>, which
    /// only means "no row yet"); waiting while one is pending or has no row; on when all are available.</summary>
    public static StructureRowState Decide(IEnumerable<string> needs, Func<string, Capability> get)
    {
        var waiting = false;
        foreach (var n in needs)
        {
            var c = get(n);
            if (c.State == CapabilityState.Available) continue;
            if (c.State == CapabilityState.Pending || c.Reason == CapabilityReason.Unknown) waiting = true;
            else return StructureRowState.Off;
        }
        return waiting ? StructureRowState.Waiting : StructureRowState.On;
    }
}

/// <summary>Formats for the /structure command.</summary>
internal static class StructureText
{
    public static string Position(WorldPosition p) =>
        string.Create(CultureInfo.InvariantCulture, $"{p.X:0.#} {p.Y:0.#} {p.Z:0.#}");
}
