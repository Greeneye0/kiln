// SPDX-License-Identifier: MIT
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Kiln;

/// <summary>permissions.json on disk: created with defaults, read (JSONC), written after edits, re-read when it or
/// enshrouded_server.json changes (looked at once a second off the tick thread, and reloaded there).</summary>
/// <remarks>The poll used to look at both files on the service tick, in the server's Pre: on a disk that answers
/// slowly (HTR, 2026-12-10, client 27234833: "kiln permissions took 2618 ms in Pre" and again 1848 ms, each one a
/// server step held for seconds and a pair of client pauses) one look held the hosted world. The look and the reload
/// after a change now run on a pool timer (<see cref="OffTickPoller"/>, <see cref="PollStamps"/>): a change (a revoked
/// node too) is in force within about a second of the file's save, also while the world does not step, and the
/// tick never waits for the disk to notice it. The model is published whole (<see cref="_model"/> is replaced, never
/// changed), so a reader sees the rules before or after a reload, never a mix. <see cref="Edit"/> still writes the
/// file on the tick thread (an edit is an explicit call, not a poll).</remarks>
internal static class PermissionStore
{
    private static readonly object Lock = new();
    private static volatile PermissionModel _model = PermissionModel.Default();
    private static (long, long) _stamp, _serverStamp;
    private static string? _lastText, _badText, _displaced;
    private static IDisposable? _tick;
    private static OffTickPoller? _poller;
    private static bool _loaded, _readFailing, _serverReadFailing, _commentsLost;
    private const int PollEveryMs = 1000;  // by the clock, not the step count (a 60 Hz world stat'ed 2.4x a second)

    /// <summary>Tests: the pool timer's looks are skipped (a test calls <see cref="PollStamps"/> itself).</summary>
    internal static volatile bool PollerOffForTests;

    /// <summary>Tests: how a file is looked at (the real one stats it).</summary>
    internal static Func<string, (long, long)> StampOf = Stamp;

    /// <summary>Tests: how permissions.json is read (the real one reads the file).</summary>
    internal static Func<string, string> ReadTextOf = File.ReadAllText;
    internal static Action<string, string, string> ReplaceFile = File.Replace;

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string FilePath => Path.Combine(KilnPaths.Config, "permissions.json");
    public static string ServerConfigPath => Path.Combine(KilnPaths.Server, "enshrouded_server.json");

    public static PermissionModel Model
    {
        get
        {
            if (!_loaded) Load("file");
            return _model;
        }
    }

    public static void Start()
    {
        lock (Lock)
        {
            // the tick's part looks only in tests that step the world (OffTickPoller.InlineForTests); in a game it is the timer's
            _tick ??= ServiceTick.Add("kiln permissions", OnTick);
            _poller ??= new OffTickPoller("permissions", PollEveryMs, Look);
        }
        try
        {
            if (!_loaded) Load("file");  // the default file appears as soon as Kiln.Permissions is used
        }
        catch (Exception e)
        {
            Backend.Current.Log(0, LogLevel.Error, $"permissions: first load failed: {e.Message}");
        }
    }

    /// <summary>The service tick: no file is looked at here in a game (see <see cref="OffTickPoller.TickLook"/>).</summary>
    private static void OnTick(in TickInfo tick) => _poller?.TickLook();

    private static void Look()
    {
        if (!PollerOffForTests) PollStamps();
    }

    /// <summary>One look at both files, off the tick thread (the pool timer, once a second): their stamps are taken without
    /// <see cref="Lock"/>, so a disk that takes seconds to answer holds nobody but this look; then, under the lock, they are
    /// compared with what <see cref="Load"/> read last, and a change is loaded right here (its event goes to the next
    /// tick, <see cref="PostChanged"/>). Returns whether a change was seen. The timer never runs two looks at once.</summary>
    internal static bool PollStamps()
    {
        var file = StampOf(FilePath);
        var server = StampOf(ServerConfigPath);
        bool changed;
        lock (Lock) changed = _loaded && (file != _stamp || server != _serverStamp);
        if (changed) Load("file");
        return changed;
    }

    /// <summary>Tests: runs the tick handler once, as the service tick would.</summary>
    internal static void TickForTests() => OnTick(default);

    /// <summary>Tests: the poller's looks so far.</summary>
    internal static int PollerLooks => _poller?.Looks ?? 0;

    /// <summary>Test hook: start over (the next read loads the file again).</summary>
    internal static void Reset()
    {
        lock (Lock)
        {
            _model = PermissionModel.Default();
            _loaded = false;
            _stamp = _serverStamp = default;
            _lastText = _badText = _displaced = null;
            _readFailing = _serverReadFailing = _commentsLost = false;
            StampOf = Stamp;
            ReadTextOf = File.ReadAllText;
            ReplaceFile = File.Replace;
            PollerOffForTests = false;
        }
    }

    public static void Load(string reason)
    {
        bool changed;
        lock (Lock)
        {
            if (_displaced is { } copy && !RestoreOriginal(copy)) return;
            var first = !_loaded;
            _loaded = true;
            var serverGroups = ReadServerGroups(out var serverChanged);
            var model = _model;
            var fileChanged = false;
            _stamp = StampOf(FilePath);
            if (!File.Exists(FilePath))
            {
                _readFailing = false;
                if (first || _lastText is not null)
                {
                    var defaults = PermissionModel.Default();
                    if (Write(defaults))
                    {
                        Backend.Current.Log(0, LogLevel.Info, $"permissions: wrote the default {FilePath}");
                        model = defaults;
                        fileChanged = !first;
                    }
                    else
                    {
                        // Exists also returns false for an inaccessible folder. Keep the last good
                        // rules and retry when the file reappears or on the next explicit edit.
                        _readFailing = true;
                        _stamp = (0, -1);
                    }
                }
            }
            else
            {
                string? text = null;
                try
                {
                    text = ReadTextOf(FilePath);
                    _readFailing = false;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // the stamp is cleared so that the next look reads it again (an editor or a scanner may hold it); a
                    // failure that lasts is logged once, not every second
                    if (!_readFailing) Backend.Current.Log(0, LogLevel.Warn, $"permissions: cannot read {FilePath}: {e.Message} (retrying)");
                    _readFailing = true;
                    _stamp = default;
                    // ReadServerGroups has already consumed its stamp. Publish any change to those
                    // groups against the last good rules even while permissions.json is locked.
                }
                if (text is not null && text == _lastText) _badText = null;  // the editor put the last good file back
                else if (text is not null && text != _badText)
                {
                    if (Parse(text, out var parsed, out var error))
                    {
                        model = parsed;
                        _lastText = text;
                        _badText = null;
                        fileChanged = true;
                    }
                    else
                    {
                        _badText = text;
                        Backend.Current.Log(0, LogLevel.Error, $"permissions: {FilePath}: {error}; keeping the previous rules");
                    }
                }
            }
            if (fileChanged || serverChanged)
            {
                if (!fileChanged) model = model.Clone();
                model.ServerGroups = serverGroups;
                _model = model;
                Backend.Current.Log(0, LogLevel.Info,
                    $"permissions: {(first ? "loaded" : "reloaded")} {model.Groups.Count} group(s), {model.Players.Count} player(s), " +
                    $"{model.UserGroups.Count} user-group mapping(s); server user groups: {string.Join(", ", serverGroups.Select(g => $"{g.Name}=0x{g.Bits:x}"))}");
            }
            changed = !first && (fileChanged || serverChanged);
        }
        if (changed) PostChanged(reason == "file" ? "file" : reason);
    }

    /// <summary>Applies <paramref name="edit"/> to a copy of the model, publishes it and writes the file. Tick thread.</summary>
    public static void Edit(Action<PermissionModel> edit, string what)
    {
        Game.AssertTickThread();
        // Re-read on an explicit edit. A hand edit can have the same size and timestamp as the previous file.
        Load("file");
        PermissionModel before;
        lock (Lock) before = _model;
        var m = before.Clone();
        edit(m); // SetGroup and MapUserGroup can enumerate a mod's own code
        bool written;
        lock (Lock)
        {
            if (_model != before)
            {
                Backend.Current.Log(0, LogLevel.Warn, $"permissions: the rules changed during {what}. Please try again.");
                return;
            }
            // Leave an unreadable, newer, or unprotected hand edit intact. The change still applies in memory.
            if (_readFailing) written = false;
            else if (_badText is { } bad)
                written = SameOnDisk(bad) && KeepBroken(out var backedUp) && Write(m, _lastText, bad, backedUp);
            else
                written = Write(m, _lastText, _lastText, null);
            _model = m;
        }
        if (written) Backend.Current.Log(0, LogLevel.Info, $"permissions: {what} (written to {FilePath})");
        else Backend.Current.Log(0, LogLevel.Warn, $"permissions: {what} (in memory only, may be lost on reload of {FilePath})");
        PostChanged("api");
    }

    private static bool SameOnDisk(string expected)
    {
        try
        {
            if (ReadTextOf(FilePath) == expected) return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Backend.Current.Log(0, LogLevel.Error, $"permissions: cannot write {FilePath} without reading it first: {e.Message}");
        }
        _stamp = default;
        return false;
    }

    private static void PostChanged(string reason)
    {
        if (!Events.HasSubscribers<PermissionsChangedEvent>()) return;
        var ev = new PermissionsChangedEvent(reason);
        if (Game.IsTickThread) Events.Post(ev);
        else Events.Enqueue(ev);
    }

    private static (long, long) Stamp(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists ? (fi.LastWriteTimeUtc.Ticks, fi.Length) : (0, -1);
        }
        catch (IOException)
        {
            return (0, -2);
        }
    }

    private static IReadOnlyList<ServerUserGroup> ReadServerGroups(out bool changed)
    {
        var stamp = StampOf(ServerConfigPath);
        changed = stamp != _serverStamp;
        _serverStamp = stamp;
        if (!changed) return _model.ServerGroups;
        try
        {
            if (!File.Exists(ServerConfigPath))
            {
                _serverReadFailing = false;
                return [];
            }
            var text = File.ReadAllText(ServerConfigPath);
            _serverReadFailing = false;
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
            if (!doc.RootElement.TryGetProperty("userGroups", out var ug) || ug.ValueKind != JsonValueKind.Array) return [];
            var list = new List<ServerUserGroup>();
            foreach (var g in ug.EnumerateArray())
            {
                if (g.ValueKind != JsonValueKind.Object || !g.TryGetProperty("name", out var n) || n.ValueKind != JsonValueKind.String) continue;
                uint bits = 0;
                bool Flag(string key) => g.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True;
                if (Flag("canKickBan")) bits |= 0x01;
                if (Flag("canAccessInventories")) bits |= 0x02;
                if (Flag("canEditBase")) bits |= 0x04;
                if (Flag("canEditWorld")) bits |= 0x08;
                if (Flag("canExtendBase")) bits |= 0x10;
                list.Add(new ServerUserGroup(n.GetString()!, bits));
            }
            return list;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // a file the game or the launcher is writing right now: read it again at the next look, not only after its next
            // change (the stamp already says "read"); the groups stay as they were meanwhile
            if (!_serverReadFailing) Backend.Current.Log(0, LogLevel.Warn, $"permissions: cannot read the user groups from {ServerConfigPath}: {e.Message} (retrying)");
            _serverReadFailing = true;
            _serverStamp = default;
            changed = false;
            return _model.ServerGroups;
        }
        catch (JsonException e)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"permissions: cannot read the user groups from {ServerConfigPath}: {e.Message}");
            return _model.ServerGroups;
        }
    }

    // ---- file format ----

    internal static bool Parse(string text, out PermissionModel model, out string error)
    {
        model = new PermissionModel();
        error = "";
        try
        {
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "the file must hold one { ... } object";
                return false;
            }
            var problems = new List<string>();
            foreach (var p in root.EnumerateObject())
            {
                switch (p.Name.ToLowerInvariant())
                {
                    case "kickbanisadmin":
                        model.KickBanIsAdmin = p.Value.ValueKind != JsonValueKind.False;
                        break;
                    case "defaultgroup":
                        if (p.Value.ValueKind == JsonValueKind.String) model.DefaultGroup = p.Value.GetString()!;
                        break;
                    case "groups" when p.Value.ValueKind == JsonValueKind.Object:
                        foreach (var g in p.Value.EnumerateObject())
                        {
                            var grp = new PermissionGroup(g.Name);
                            if (g.Value.ValueKind == JsonValueKind.Object)
                            {
                                if (g.Value.TryGetProperty("admin", out var a)) grp.Admin = a.ValueKind == JsonValueKind.True;
                                grp.Inherits = Strings(g.Value, "inherits");
                                foreach (var r in Strings(g.Value, "nodes"))
                                    if (PermissionRule.Parse(r) is { } rule) grp.Rules.Add(rule);
                                    else problems.Add($"group {g.Name}: invalid node '{r}'");
                            }
                            model.Groups[g.Name] = grp;
                        }
                        break;
                    case "usergroups" when p.Value.ValueKind == JsonValueKind.Object:
                        foreach (var u in p.Value.EnumerateObject())
                            model.UserGroups[u.Name] = u.Value.ValueKind == JsonValueKind.String
                                ? [u.Value.GetString()!]
                                : u.Value.ValueKind == JsonValueKind.Array
                                    ? u.Value.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
                                    : [];
                        break;
                    case "usergroupids" when p.Value.ValueKind == JsonValueKind.Object:
                        foreach (var u in p.Value.EnumerateObject())
                            if (uint.TryParse(u.Name, out var id) && u.Value.ValueKind == JsonValueKind.String) model.UserGroupIds[id] = u.Value.GetString()!;
                            else problems.Add($"userGroupIds: '{u.Name}' must map a number to a user group name");
                        break;
                    case "players" when p.Value.ValueKind == JsonValueKind.Object:
                        foreach (var pl in p.Value.EnumerateObject())
                        {
                            if (!ulong.TryParse(pl.Name, out var steam) || steam == 0)
                            {
                                problems.Add($"players: '{pl.Name}' is not a SteamID64");
                                continue;
                            }
                            var entry = new PermissionPlayer(steam);
                            if (pl.Value.ValueKind == JsonValueKind.Object)
                            {
                                if (pl.Value.TryGetProperty("name", out var nm) && nm.ValueKind == JsonValueKind.String) entry.Name = nm.GetString();
                                entry.Groups.AddRange(Strings(pl.Value, "groups"));
                                foreach (var r in Strings(pl.Value, "nodes"))
                                    if (PermissionRule.Parse(r) is { } rule) entry.Rules.Add(rule);
                                    else problems.Add($"player {pl.Name}: invalid node '{r}'");
                            }
                            model.Players[steam] = entry;
                        }
                        break;
                }
            }
            if (!model.Groups.ContainsKey(model.DefaultGroup)) model.Groups[model.DefaultGroup] = new PermissionGroup(model.DefaultGroup);
            foreach (var pr in problems) Backend.Current.Log(0, LogLevel.Warn, $"permissions: {pr} (ignored)");
            return true;
        }
        catch (JsonException e)
        {
            error = $"not valid JSON (line {(e.LineNumber ?? 0) + 1}): {e.Message.Split(" LineNumber")[0]}";
            return false;
        }
    }

    private static List<string> Strings(JsonElement o, string key) =>
        o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
            : [];

    internal static string Format(PermissionModel m)
    {
        string S(string s) => JsonSerializer.Serialize(s, Json);
        string L(IEnumerable<string> l) => "[" + string.Join(", ", l.Select(S)) + "]";
        var sb = new StringBuilder();
        sb.Append("""
            // Kiln permissions (like Forge's PermissionAPI). Edit and save: Kiln reloads this file while the server runs.
            // Nodes look like "mymod.command.home". "mymod.*" matches every node below "mymod"; "*" matches every node
            // except console-only ones (those need their exact name). "-node" denies. The most specific rule wins (a deny
            // wins a tie); a player's own rules beat their groups' rules.
            {
              // A node no rule mentions: "everyone" nodes are allowed, "admin" nodes need an admin (a player in a group with
              // "admin": true or, when kickBanIsAdmin is true, whose server user group may kick and ban), "console" nodes
              // are denied to players.

            """);
        sb.Append($"  \"kickBanIsAdmin\": {(m.KickBanIsAdmin ? "true" : "false")},\n");
        sb.Append("  // The group every player is in.\n");
        sb.Append($"  \"defaultGroup\": {S(m.DefaultGroup)},\n");
        sb.Append("  // Kiln groups: \"admin\" (counts as admin), \"inherits\" (other groups), \"nodes\" (rules).\n");
        sb.Append("  \"groups\": {");
        var gi = 0;
        foreach (var g in m.Groups.Values.OrderBy(g => g.Name == m.DefaultGroup ? 0 : 1).ThenBy(g => g.Name, StringComparer.Ordinal))
        {
            sb.Append(gi++ == 0 ? "\n" : ",\n");
            sb.Append($"    {S(g.Name)}: {{ \"admin\": {(g.Admin ? "true" : "false")}, \"inherits\": {L(g.Inherits)}, \"nodes\": {L(g.Rules.Select(r => r.ToString()))} }}");
        }
        sb.Append(gi > 0 ? "\n  },\n" : "},\n");
        sb.Append("  // The server's user groups (enshrouded_server.json \"userGroups\", by name) -> Kiln groups. Kiln finds a\n");
        sb.Append("  // player's user group by its rights (the only user group with exactly those rights) or by userGroupIds.\n");
        sb.Append("  \"userGroups\": {");
        var ui = 0;
        foreach (var (k, v) in m.UserGroups.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            sb.Append(ui++ == 0 ? "\n" : ",\n");
            sb.Append($"    {S(k)}: {L(v)}");
        }
        sb.Append(ui > 0 ? "\n  },\n" : "},\n");
        sb.Append("  // Optional: the game's user-group id (Kiln.Players UserGroupId, logged at join) -> user group name.\n");
        sb.Append("  \"userGroupIds\": {");
        var ii = 0;
        foreach (var (k, v) in m.UserGroupIds.OrderBy(kv => kv.Key))
        {
            sb.Append(ii++ == 0 ? "\n" : ",\n");
            sb.Append($"    \"{k}\": {S(v)}");
        }
        sb.Append(ii > 0 ? "\n  },\n" : "},\n");
        sb.Append("  // Players by SteamID64: extra groups and their own rules (\"name\" is a note for you).\n");
        sb.Append("  \"players\": {");
        var pi = 0;
        foreach (var p in m.Players.Values.OrderBy(p => p.SteamId))
        {
            sb.Append(pi++ == 0 ? "\n" : ",\n");
            sb.Append($"    \"{p.SteamId}\": {{ {(p.Name is { Length: > 0 } ? $"\"name\": {S(p.Name)}, " : "")}\"groups\": {L(p.Groups)}, \"nodes\": {L(p.Rules.Select(r => r.ToString()))} }}");
        }
        sb.Append(pi > 0 ? "\n  }\n" : "}\n");
        sb.Append("}\n");
        return sb.ToString();
    }

    // Lock held. Copy the original bytes, including any damaged encoding. Never replace an earlier recovery copy.
    private static bool KeepBroken(out byte[]? backedUp)
    {
        backedUp = null;
        var name = FilePath + ".broken";
        var copy = name;
        try
        {
            for (var n = 2; File.Exists(copy); n++) copy = $"{name}.{n}";
            File.Copy(FilePath, copy, overwrite: false);
            backedUp = File.ReadAllBytes(copy);
            Backend.Current.Log(0, LogLevel.Warn, $"permissions: kept the invalid hand edit of {FilePath} in {copy}");
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"permissions: cannot keep the invalid hand edit in {copy}. Leaving {FilePath} alone: {e.Message}");
            return false;
        }
    }

    // File.Replace kept the bytes it actually replaced. Remove the copy only if those are the rules
    // we edited (or already backed up). Keep a save that arrived after the last disk check, without
    // overwriting an earlier recovery copy.
    private static void KeepEdit(string copy, string? source, byte[]? backedUp)
    {
        try
        {
            if (backedUp is not null ? File.ReadAllBytes(copy).AsSpan().SequenceEqual(backedUp)
                : source is not null && File.ReadAllText(copy) == source)
            {
                File.Delete(copy);
                return;
            }
            var first = FilePath + ".broken";
            var dest = first;
            for (var n = 2; File.Exists(dest) || Directory.Exists(dest); n++) dest = $"{first}.{n}";
            File.Move(copy, dest);
            copy = dest;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // leave the unique copy in place
        Backend.Current.Log(0, LogLevel.Warn, $"permissions: kept a separate copy of the previous file in {copy}. Check it for edits that could not be applied.");
    }

    // ReplaceFile on Windows can move the original aside and then fail to install the new file.
    // Never overwrite a later save or let a poll create default rules while the original is stranded.
    private static bool RestoreOriginal(string copy)
    {
        try
        {
            File.Move(copy, FilePath);
            _displaced = null;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (_displaced is null)
                Backend.Current.Log(0, LogLevel.Warn, $"permissions: could not restore {FilePath} from {copy}: {e.Message}");
            _displaced = File.Exists(FilePath) ? null : copy;
            _readFailing = true;
            _stamp = default;
            return _displaced is null;
        }
    }

    // `source`: the text the new one replaces, whose comments of an admin's stay at their keys (null: none).
    private static bool Write(PermissionModel m, string? source = null, string? expected = null, byte[]? backedUp = null)
    {
        var text = ConfigComments.Keep(Format(m), source, null, out var problem);
        if (problem is not null && !_commentsLost)
        {
            _commentsLost = true;
            Backend.Current.Log(0, LogLevel.Warn, $"permissions: comments added to {FilePath} could not be kept ({problem}); the file is written without them, its rules are not affected");
        }
        var tmp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(KilnPaths.Config);
            File.WriteAllText(tmp, text, new UTF8Encoding(false));
            if (expected is not null)
            {
                // Leave a save made while the mod supplied its rules in place for the next poll.
                if (ReadTextOf(FilePath) != expected)
                {
                    _stamp = default;
                    return false;
                }
                var copy = FilePath + ".broken." + Guid.NewGuid().ToString("N");
                try { ReplaceFile(tmp, FilePath, copy); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    if (File.Exists(copy) || (e.HResult & 0xffff) == 1177) RestoreOriginal(copy);
                    throw;
                }
                KeepEdit(copy, problem is null && backedUp is null ? source : null, problem is null ? backedUp : null);
            }
            else File.Move(tmp, FilePath);
            _lastText = text;
            _readFailing = false;
            _badText = null;  // the file holds this text now
            // An editor can save immediately after publication with the same size and timestamp.
            // Have the next off-thread poll check the text once, then resume stamp-only polling.
            _stamp = default;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _stamp = default;
            Backend.Current.Log(0, LogLevel.Error, $"permissions: cannot write {FilePath}: {e.Message}");
            return false;
        }
        finally
        {
            try { File.Delete(tmp); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
        }
    }
}
