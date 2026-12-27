// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Kiln.Admin;

/// <summary>A team: players by SteamID64, some of them leaders. Bases have no owner in the game (docs/re/admin-protect.md
/// 4), so a team is Kiln.Admin's own record; PvP groups (Ops.Pvp.cs), protected bases and objects read it.</summary>
internal sealed class Team
{
    public required string Id { get; init; }
    public required string Name { get; set; }
    /// <summary>"#rrggbb".</summary>
    public required string Color { get; set; }
    /// <summary>Members can hit each other while PvP is on.</summary>
    public bool FriendlyFire { get; set; }
    /// <summary>In the order they joined.</summary>
    public List<ulong> Members { get; } = [];
    public HashSet<ulong> Leaders { get; } = [];
    /// <summary>The player who made it with <c>/team create</c>, 0 for a team made on the admin page. A player's team
    /// goes when its last member leaves; an admin's stays.</summary>
    public ulong CreatedBy { get; init; }

    public bool Has(ulong steamId) => Members.Contains(steamId);
    public bool Leads(ulong steamId) => Leaders.Contains(steamId);
}

/// <summary>The teams, kept in <c>kiln/data/kiln-admin/teams.json</c> (KAP <c>teams_list</c>, <c>teams_set</c>,
/// <c>teams_remove</c>, <c>teams_member</c>, and the <c>/team</c> chat commands). A player is in at most one team.
/// Every change raises <see cref="Changed"/> (PvP groups, base and object owners follow).</summary>
internal sealed partial class TeamStore(string file)
{
    // Player-created teams remain bounded; trusted admin writes and saved teams have no quota.
    public const int Max = 32;
    public const int MembersMax = 64;
    private static readonly string[] Palette = ["#e5484d", "#3e63dd", "#30a46c", "#f5d90a", "#8e4ec6", "#f76b15", "#12a594", "#d6409f"];
    private readonly List<Team> _teams = [];
    private readonly Dictionary<ulong, string> _names = [];

    public event Action? Changed;
    public string File => file;
    public IReadOnlyList<Team> All => _teams;
    public int Count => _teams.Count;

    public Team? Get(string? id) => id is null ? null : _teams.FirstOrDefault(t => t.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
    public Team? ByName(string? name) => name is null ? null : _teams.FirstOrDefault(t => t.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));
    /// <summary>A team by id or by name.</summary>
    public Team? Find(string? idOrName) => Get(idOrName) ?? ByName(idOrName);
    public Team? TeamOf(ulong steamId) => _teams.FirstOrDefault(t => t.Has(steamId));

    /// <summary>The SteamID64s of a team's members (none for an unknown team).</summary>
    public IReadOnlyList<ulong> MembersOf(string? id) => Get(id)?.Members.ToArray() ?? [];

    /// <summary>The last name a player was seen with (the chat commands and the page show names); the id when unknown.</summary>
    public string NameOf(ulong steamId) => _names.TryGetValue(steamId, out var n) ? n : steamId.ToString(CultureInfo.InvariantCulture);
    public bool KnowsName(ulong steamId) => _names.ContainsKey(steamId);

    /// <summary>Remembers a player's name (when they join or use a command); kept for members only.</summary>
    public void SeenAs(ulong steamId, string name)
    {
        if (steamId == 0 || string.IsNullOrWhiteSpace(name)) return;
        if (_names.TryGetValue(steamId, out var old) && old == name) return;
        _names[steamId] = name;
        if (TeamOf(steamId) is null) return;
        try { Save(); }
        catch
        {
            if (old is null) _names.Remove(steamId);
            else _names[steamId] = old;
            throw;
        }
    }

    /// <summary>The members of this team a leader means by <paramref name="who"/>: the one with that SteamID64, else every
    /// member last seen with that name (any case). More than one: the name is shared and the caller refuses it (player
    /// names are not unique, and anyone can take a teammate's).</summary>
    public IReadOnlyList<ulong> MembersNamed(Team team, string who)
    {
        who = who.Trim();
        if (ulong.TryParse(who, out var id) && team.Has(id)) return [id];
        return [.. team.Members.Where(m => _names.TryGetValue(m, out var n) && n.Equals(who, StringComparison.OrdinalIgnoreCase))];
    }

    public void Load(Logger log)
    {
        foreach (var o in CreatureDataFile.Read(file, "teams", log))
        {
            try
            {
                var t = Parse(o, null, loading: true);
                if (ByName(t.Name) is not null || Get(t.Id) is not null) throw new AdminError($"team '{t.Name}' is there twice");
                foreach (var m in t.Members.ToList())
                    if (TeamOf(m) is { } other)
                    {
                        log.Warn($"{file}: {m} is in team '{other.Name}' and '{t.Name}': kept in '{other.Name}'");
                        t.Members.Remove(m);
                        t.Leaders.Remove(m);
                    }
                _teams.Add(t);
                if (o["names"] is JsonObject names)
                    foreach (var (k, v) in names)
                        if (ulong.TryParse(k, out var sid) && v is JsonValue nv && nv.TryGetValue<string>(out var n) && n.Length is > 0 and <= 64)
                            _names[sid] = n;
            }
            catch (AdminError e)
            {
                log.Warn($"{file}: a team skipped ({e.Message})");
            }
        }
    }

    /// <summary><c>teams_set</c>: <c>{id?, name, color?, friendlyFire?, members?[], leaders?[]}</c>. Without an id a new
    /// team; with one, that team is replaced (members not listed leave it). A player in another team is refused.</summary>
    public Team Set(JsonObject req)
    {
        var id = CreatureDataFile.OptString(req, "id");
        var old = id is null ? null : Get(id) ?? throw new AdminError($"no team '{id}'");
        var t = Parse(req, old, loading: false);
        if (ByName(t.Name) is { } same && same != old) throw new AdminError($"there is a team named '{same.Name}' already");
        foreach (var m in t.Members)
            if (TeamOf(m) is { } other && other != old) throw new AdminError($"{NameOf(m)} is in team '{other.Name}'");
        var undo = BeforeEdit();
        if (old is null) _teams.Add(t);
        else _teams[_teams.IndexOf(old)] = t;
        Commit(undo);
        return t;
    }

    /// <summary>Makes a team for a player (<c>/team create</c>): they are its first member and leader.</summary>
    public Team Create(string name, ulong founder)
    {
        name = CreatureDataFile.Name(name, "team name");
        if (_teams.Count >= Max) throw new AdminError($"the server has {Max} teams already");
        if (ByName(name) is { } same) throw new AdminError($"there is a team named '{same.Name}' already");
        if (TeamOf(founder) is { } mine) throw new AdminError($"you are in team '{mine.Name}': leave it first");
        var t = new Team { Id = NewId(), Name = name, Color = Palette[_teams.Count % Palette.Length], CreatedBy = founder };
        t.Members.Add(founder);
        t.Leaders.Add(founder);
        var undo = BeforeEdit();
        _teams.Add(t);
        Commit(undo);
        return t;
    }

    public Team Remove(string? id)
    {
        var t = Get(id) ?? throw new AdminError($"no team '{id}'");
        var undo = BeforeEdit();
        _teams.Remove(t);
        Commit(undo);
        return t;
    }

    /// <summary><c>teams_member</c>: <c>{team, steamId, action: add | remove | lead | unlead}</c>. An add moves the player
    /// out of any other team (the answer's log line says which). Returns what changed, for the log. The spec's field name
    /// <c>op</c> cannot be used: it is the request's own op name in KAP and in the file bridge.</summary>
    public string Member(JsonObject req)
    {
        var t = Find(CreatureDataFile.OptString(req, "team")) ?? throw new AdminError($"no team '{CreatureDataFile.OptString(req, "team")}'");
        var who = Ops.ParseSteamId(req["steamId"]);
        var op = CreatureDataFile.OptString(req, "action") ?? throw new AdminError("action: add, remove, lead or unlead");
        var undo = BeforeEdit(t, TeamOf(who));
        switch (op)
        {
            case "add":
            {
                var moved = "";
                // refused before anything changes: leaving the old team can delete it (a player's, left empty) or hand on its lead
                if (!t.Has(who) && t.Members.Count >= MembersMax) throw new AdminError($"team '{t.Name}' has {MembersMax} members already");
                if (TeamOf(who) is { } other && other != t)
                {
                    Leave(other, who);
                    moved = $" (moved out of '{other.Name}')";
                }
                if (!t.Has(who)) t.Members.Add(who);
                Commit(undo);
                return $"{NameOf(who)} added to team '{t.Name}'{moved}";
            }
            case "remove":
                if (!t.Has(who)) throw new AdminError($"{NameOf(who)} is not in team '{t.Name}'");
                Leave(t, who, keepEmpty: true);
                Commit(undo);
                return $"{NameOf(who)} removed from team '{t.Name}'";
            case "lead":
                if (!t.Has(who)) throw new AdminError($"{NameOf(who)} is not in team '{t.Name}'");
                t.Leaders.Add(who);
                Commit(undo);
                return $"{NameOf(who)} leads team '{t.Name}'";
            case "unlead":
                if (!t.Leaders.Remove(who)) throw new AdminError($"{NameOf(who)} does not lead team '{t.Name}'");
                Commit(undo);
                return $"{NameOf(who)} no longer leads team '{t.Name}'";
            default:
                throw new AdminError("action: add, remove, lead or unlead");
        }
    }

    /// <summary>Adds a player to a team (an accepted invite). False when it is full.</summary>
    public bool Join(Team t, ulong who)
    {
        if (TeamOf(who) is { } other && other != t) throw new AdminError($"you are in team '{other.Name}': leave it first");
        if (t.Has(who)) return true;
        if (t.Members.Count >= MembersMax) return false;
        var undo = BeforeEdit(t);
        t.Members.Add(who);
        Commit(undo);
        return true;
    }

    /// <summary>A member leaves (or is removed). When the last leader goes, the longest member leads; a team that had no
    /// leader (an admin's, run from the page) gets none. A team a player made goes when it is empty (unless
    /// <paramref name="keepEmpty"/>). True when the team went.</summary>
    public bool Leave(Team t, ulong who, bool keepEmpty = false, bool commit = false)
    {
        var undo = commit ? BeforeEdit(t) : null;
        t.Members.Remove(who);
        var wasLeader = t.Leaders.Remove(who);
        if (wasLeader && t.Leaders.Count == 0 && t.Members.Count > 0) t.Leaders.Add(t.Members[0]);
        var gone = t.Members.Count == 0 && t.CreatedBy != 0 && !keepEmpty;
        if (gone) _teams.Remove(t);
        if (undo != null) Commit(undo);
        return gone;
    }

    public void Promote(Team t, ulong who)
    {
        var undo = BeforeEdit(t);
        t.Leaders.Add(who);
        Commit(undo);
    }

    public JsonArray ToJson(Func<ulong, bool>? online = null) => [.. _teams.Select(t => (JsonNode)TeamJson(t, online))];

    public JsonObject TeamJson(Team t, Func<ulong, bool>? online = null) => new()
    {
        ["id"] = t.Id, ["name"] = t.Name, ["color"] = t.Color, ["friendlyFire"] = t.FriendlyFire,
        ["members"] = new JsonArray([.. t.Members.Select(m => (JsonNode)m.ToString(CultureInfo.InvariantCulture))]),
        ["leaders"] = new JsonArray([.. t.Members.Where(t.Leads).Select(m => (JsonNode)m.ToString(CultureInfo.InvariantCulture))]),
        ["names"] = new JsonObject(t.Members.Where(KnowsName).Select(m => KeyValuePair.Create(m.ToString(CultureInfo.InvariantCulture), (JsonNode?)NameOf(m)))),
        ["online"] = online is null ? null : new JsonArray([.. t.Members.Where(online).Select(m => (JsonNode)m.ToString(CultureInfo.InvariantCulture))]),
        ["createdBy"] = t.CreatedBy == 0 ? null : t.CreatedBy.ToString(CultureInfo.InvariantCulture),
    };

    // Callers keep Team references. Restore those objects and their order if the write fails,
    // including the team a player left in the same move.
    private Action BeforeEdit(params Team?[] touched)
    {
        var order = _teams.ToArray();
        var before = touched.OfType<Team>().Distinct().Select(t => (Team: t, Members: t.Members.ToArray(), Leaders: t.Leaders.ToArray())).ToArray();
        return () =>
        {
            _teams.Clear();
            _teams.AddRange(order);
            foreach (var (team, members, leaders) in before)
            {
                team.Members.Clear();
                team.Members.AddRange(members);
                team.Leaders.Clear();
                team.Leaders.UnionWith(leaders);
            }
        };
    }

    private void Commit(Action undo)
    {
        try { Save(); }
        catch
        {
            undo();
            throw;
        }
        Changed?.Invoke();
    }

    private void Save() => CreatureDataFile.Write(file, "teams", [.. _teams.Select(t =>
    {
        var o = TeamJson(t);
        o.Remove("online");
        return (JsonNode)o;
    })]);

    public static string NewId() => "t-" + Guid.NewGuid().ToString("N")[..8];

    [GeneratedRegex("^#[0-9a-fA-F]{6}$")]
    private static partial Regex ColorRule();

    private Team Parse(JsonObject o, Team? old, bool loading)
    {
        var name = CreatureDataFile.Name(CreatureDataFile.OptString(o, "name"), "name");
        var color = CreatureDataFile.OptString(o, "color") ?? old?.Color ?? Palette[_teams.Count % Palette.Length];
        if (!ColorRule().IsMatch(color)) throw new AdminError("color must be #rrggbb");
        var t = new Team
        {
            Id = old?.Id ?? (loading ? CreatureDataFile.OptString(o, "id") : null) ?? NewId(),
            Name = name, Color = color.ToLowerInvariant(),
            FriendlyFire = CreatureDataFile.Bool(o, "friendlyFire", old?.FriendlyFire ?? false),
            CreatedBy = loading && o["createdBy"] is { } c ? Ops.ParseSteamId(c) : old?.CreatedBy ?? 0,
        };
        var members = o["members"] switch
        {
            null => old?.Members.ToList() ?? [],
            JsonArray a => [.. a.Select(Ops.ParseSteamId)],
            _ => throw new AdminError("members must be a list of SteamID64s"),
        };
        foreach (var m in members.Distinct()) t.Members.Add(m);
        if (t.Members.Count > MembersMax) throw new AdminError($"at most {MembersMax} members");
        var leaders = o["leaders"] switch
        {
            null => old?.Leaders.Where(t.Has).ToList() ?? [],
            JsonArray a => [.. a.Select(Ops.ParseSteamId)],
            _ => throw new AdminError("leaders must be a list of SteamID64s"),
        };
        foreach (var l in leaders)
        {
            if (!t.Has(l)) throw new AdminError($"leader {NameOf(l)} is not a member");
            t.Leaders.Add(l);
        }
        return t;
    }
}

internal static partial class Ops
{
    internal static TeamStore? Teams { get; private set; }

    /// <summary>teams_list / teams_set / teams_remove / teams_member: plain data, no game service needed.</summary>
    internal static TeamStore RegisterTeams(Bridge bridge, Logger log, Func<ulong, bool>? online = null)
    {
        var store = new TeamStore(Path.Combine(DataDirectory, "teams.json"));
        store.Load(log);
        Teams = store;
        bridge.Register("teams_list", _ => store.ToJson(online));
        // {id?, name, color?, friendlyFire?, members?[], leaders?[]}
        bridge.Register("teams_set", req =>
        {
            var t = store.Set(req);
            log.Info($"kiln-admin: team '{t.Name}' ({t.Id}) set: {t.Members.Count} member(s), {t.Leaders.Count} leader(s), friendly fire {(t.FriendlyFire ? "on" : "off")}");
            return store.ToJson(online);
        });
        bridge.Register("teams_remove", req =>
        {
            var t = store.Remove(Str(req, "id"));
            log.Info($"kiln-admin: team '{t.Name}' ({t.Id}) removed");
            return store.ToJson(online);
        });
        // {team: id or name, steamId, action: add | remove | lead | unlead} ("op" is the request's op name)
        bridge.Register("teams_member", req =>
        {
            var what = store.Member(req);
            log.Info($"kiln-admin: {what}");
            return store.ToJson(online);
        });
        return store;
    }
}
