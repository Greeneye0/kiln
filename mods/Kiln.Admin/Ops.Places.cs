// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln.Admin;

/// <summary>A named spot in the world: where spawners stand, where raids go, where an admin teleports to.</summary>
internal sealed record Place(string Name, double X, double Y, double Z, string Note)
{
    public WorldPosition Position => new(X, Y, Z);

    public JsonObject ToJson() => new() { ["name"] = Name, ["pos"] = Ops.Pos(Position), ["note"] = Note };
}

/// <summary>The places, kept in <c>kiln/data/kiln-admin/places.json</c> (KAP <c>places_list</c>, <c>places_set</c>,
/// <c>places_remove</c>). Names are unique, compared without case.</summary>
internal sealed class PlaceStore(string file)
{
    public const int Max = 128;
    public const int NoteMax = 256;
    private readonly Dictionary<string, Place> _byName = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _order = [];

    /// <summary>What still uses a place (a spawner, a raid), or null: such a place cannot be removed.</summary>
    public Func<string, string?> UsedBy { get; set; } = _ => null;

    public string File => file;
    public int Count => _byName.Count;
    public IEnumerable<Place> All => _order.Select(n => _byName[n]);
    public Place? Get(string? name) => name is not null && _byName.TryGetValue(name, out var p) ? p : null;

    public void Load(Logger log)
    {
        foreach (var o in CreatureDataFile.Read(file, "places", log))
        {
            try
            {
                var p = Parse(o);
                if (!_byName.ContainsKey(p.Name) && _byName.Count >= Max)
                {
                    log.Warn($"{file}: more than {Max} places; '{p.Name}' and the rest skipped");
                    break;
                }
                Put(p);
            }
            catch (AdminError e)
            {
                log.Warn($"{file}: a place skipped ({e.Message})");
            }
        }
    }

    /// <summary>Adds or replaces a place from a <c>places_set</c> request: <c>{name, x, y, z, note?}</c>.</summary>
    public Place Set(JsonObject req)
    {
        var p = Parse(req);
        if (!_byName.ContainsKey(p.Name) && _byName.Count >= Max) throw new AdminError($"at most {Max} places");
        Save(CreatureDataFile.With(All, p, null, x => x.Name, StringComparison.OrdinalIgnoreCase));
        Put(p);
        return p;
    }

    public Place Remove(string? name)
    {
        var p = Get(CreatureDataFile.Name(name)) ?? throw new AdminError($"no place named '{name}'");
        if (UsedBy(p.Name) is { } user) throw new AdminError($"place '{p.Name}' is used by {user}");
        Save(CreatureDataFile.With(All, null, p.Name, x => x.Name, StringComparison.OrdinalIgnoreCase));
        _byName.Remove(p.Name);
        _order.RemoveAll(n => string.Equals(n, p.Name, StringComparison.OrdinalIgnoreCase));
        return p;
    }

    public JsonArray ToJson() => [.. All.Select(p => (JsonNode)p.ToJson())];

    private void Put(Place p)
    {
        if (_byName.Remove(p.Name, out var old)) _order[_order.FindIndex(n => string.Equals(n, old.Name, StringComparison.OrdinalIgnoreCase))] = p.Name;
        else _order.Add(p.Name);
        _byName[p.Name] = p;
    }

    private void Save(IEnumerable<Place> places) => CreatureDataFile.Write(file, "places", [.. places.Select(p => (JsonNode)new JsonObject
    {
        ["name"] = p.Name, ["x"] = p.X, ["y"] = p.Y, ["z"] = p.Z, ["note"] = p.Note,
    })]);

    private static Place Parse(JsonObject o)
    {
        var name = CreatureDataFile.Name(o["name"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null);
        var pos = CreatureDataFile.Position(o);
        var note = o["note"] switch
        {
            null => "",
            JsonValue nv when nv.TryGetValue<string>(out var n) => n.Trim(),
            _ => throw new AdminError("note must be text"),
        };
        if (note.Length > NoteMax || note.Any(char.IsControl)) throw new AdminError($"note: up to {NoteMax} characters, no control characters");
        return new Place(name, pos.X, pos.Y, pos.Z, note);
    }
}

/// <summary>The shared parts of B3's data files (places.json, spawners.json, groups.json, raids.json): an atomic write
/// of <c>{"format": 1, "&lt;kind&gt;": [...]}</c>, a tolerant read, the name and position rules of KAP admin ops.</summary>
internal static class CreatureDataFile
{
    public const int Format = 1;
    public const int NameMax = 48;
    /// <summary>The world's coordinate range the launcher's inputs allow too (±1e6).</summary>
    public const double CoordMax = 1e6;

    /// <summary>The list as it is after putting <paramref name="put"/> (in the place of the one with its id, else at the end)
    /// or removing the one with id <paramref name="removed"/>: what to save before the change is made.</summary>
    public static List<T> With<T>(IEnumerable<T> items, T? put, string? removed, Func<T, string> id,
        StringComparison comparison = StringComparison.Ordinal) where T : class
    {
        var list = new List<T>();
        var placed = false;
        foreach (var x in items)
        {
            if (removed is not null && string.Equals(id(x), removed, comparison)) continue;
            if (put is not null && string.Equals(id(x), id(put), comparison))
            {
                list.Add(put);
                placed = true;
            }
            else list.Add(x);
        }
        if (put is not null && !placed) list.Add(put);
        return list;
    }

    public static void Write(string path, string kind, JsonArray items)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, new JsonObject { ["format"] = Format, [kind] = items }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>The file's items. A file this Kiln.Admin cannot read (broken JSON, another format, e.g. a newer
    /// Kiln.Admin's) is moved aside to <c>&lt;file&gt;.unreadable-&lt;UTC time&gt;</c> and logged, so the next change
    /// writes a new file instead of overwriting what an admin may still want.</summary>
    public static IEnumerable<JsonObject> Read(string path, string kind, Logger log)
    {
        if (!File.Exists(path)) return [];
        try
        {
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject root) throw new JsonException("not a JSON object");
            if (root["format"] is not JsonValue f || !f.TryGetValue<int>(out var format) || format != Format)
                throw new JsonException($"format {root["format"]?.ToJsonString() ?? "missing"} (this Kiln.Admin reads format {Format})");
            return root[kind] is JsonArray a ? [.. a.OfType<JsonObject>()] : [];
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            var stamp = path + ".unreadable-" + DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss.fff'Z'", CultureInfo.InvariantCulture);
            var aside = stamp;
            for (var i = 2; File.Exists(aside); i++) aside = $"{stamp}-{i}";
            try
            {
                File.Move(path, aside);
                log.Warn($"{path}: {e.Message}; starting without it (kept as {Path.GetFileName(aside)})");
            }
            catch (Exception m) when (m is IOException or UnauthorizedAccessException)
            {
                log.Warn($"{path}: {e.Message}; starting without it, and it could not be moved aside ({m.Message}): the next change overwrites it");
            }
            return [];
        }
    }

    /// <summary>A trimmed name of 1 to <see cref="NameMax"/> characters without control characters.</summary>
    public static string Name(string? raw, string what = "name")
    {
        var n = raw?.Trim();
        if (string.IsNullOrEmpty(n) || n.Length > NameMax || n.Any(char.IsControl))
            throw new AdminError($"{what}: 1 to {NameMax} characters, no control characters");
        return n;
    }

    public static WorldPosition Position(JsonObject o)
    {
        double C(string k)
        {
            var d = Ops.Number(o, k);
            return d is > -CoordMax and < CoordMax ? d : throw new AdminError($"{k}: within ±{CoordMax.ToString(CultureInfo.InvariantCulture)}");
        }
        return new WorldPosition(C("x"), C("y"), C("z"));
    }

    public static string? OptString(JsonObject o, string key) => o[key] switch
    {
        null => null,
        JsonValue v when v.TryGetValue<string>(out var s) => s.Trim().Length == 0 ? null : s.Trim(),
        _ => throw new AdminError($"{key} must be text"),
    };

    public static bool Bool(JsonObject o, string key, bool fallback) => o[key] switch
    {
        null => fallback,
        JsonValue v when v.TryGetValue<bool>(out var b) => b,
        _ => throw new AdminError($"{key} must be true or false"),
    };

    /// <summary>A number in [min, max], or <paramref name="fallback"/> when the key is missing or null.</summary>
    public static double Range(JsonObject o, string key, double min, double max, double fallback)
    {
        if (o[key] is null) return fallback;
        var d = Ops.Number(o, key);
        return d >= min && d <= max ? d : throw new AdminError($"{key}: {Fmt(min)} to {Fmt(max)}");
    }

    public static double? OptRange(JsonObject o, string key, double min, double max) =>
        o[key] is null ? null : Range(o, key, min, max, 0);

    public static int Int(JsonObject o, string key, int min, int max, int fallback)
    {
        var d = Range(o, key, min, max, fallback);
        return d == Math.Floor(d) ? (int)d : throw new AdminError($"{key} must be a whole number");
    }

    public static int? OptInt(JsonObject o, string key, int min, int max) => o[key] is null ? null : Int(o, key, min, max, 0);

    public static string Fmt(double d) => d.ToString("0.##", CultureInfo.InvariantCulture);
}

internal static partial class Ops
{
    internal static PlaceStore? Places { get; private set; }

    /// <summary>places_list / places_set / places_remove: plain data, no game service needed.</summary>
    internal static void RegisterPlaces(Bridge bridge, Logger log)
    {
        var store = new PlaceStore(Path.Combine(DataDirectory, "places.json"));
        store.Load(log);
        store.UsedBy = name => SpawnerUsingPlace(name) ?? RaidUsingPlace(name);
        Places = store;
        bridge.Register("places_list", _ => store.ToJson());
        // {name, x, y, z, note?}: adds, or replaces the place of that name
        bridge.Register("places_set", req =>
        {
            var p = store.Set(req);
            log.Info($"kiln-admin: place '{p.Name}' set at ({p.X:F1}, {p.Y:F1}, {p.Z:F1})");
            return store.ToJson();
        });
        bridge.Register("places_remove", req =>
        {
            var p = store.Remove(Str(req, "name"));
            log.Info($"kiln-admin: place '{p.Name}' removed");
            return store.ToJson();
        });
    }

    // the spawners and raids (Ops.Spawners.cs, Ops.Raids.cs) answer these once they are registered
    private static Func<string, string?>? _spawnerUsingPlace, _raidUsingPlace;
    private static string? SpawnerUsingPlace(string place) => _spawnerUsingPlace?.Invoke(place);
    private static string? RaidUsingPlace(string place) => _raidUsingPlace?.Invoke(place);
}
