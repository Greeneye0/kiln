// SPDX-License-Identifier: MIT
// Rule zones' rules (RuleZones.cs): a zone once checked, which zone decides where (the smallest, ties to the newest: the
// order of native/services/gameplay/zone_rank.h, so kiln.gameplay and this file decide a position alike), who is exempt,
// what each rule asks of kiln.gameplay and which rows it needs, the respawn destination, and the book kept with the world.
// Pure: the game is behind IRuleZoneGame (RuleZoneRuntime.cs binds it), so the unit tests run it without one.
using System.Text.Json.Serialization;

namespace Kiln;

/// <summary>Shapes and the "smallest wins" order, as native/services/gameplay/zone_rank.h computes them (the same
/// operations in the same order, so a volume compares the same on both sides).</summary>
internal static class RuleZoneMath
{
    internal static double Volume(ZoneShape shape, double radius, WorldPosition min, WorldPosition max) => shape switch
    {
        ZoneShape.Sphere => 4.0 / 3.0 * Math.PI * radius * radius * radius,
        ZoneShape.Cylinder => Math.PI * radius * radius * (max.Y - min.Y),
        _ => (max.X - min.X) * (max.Y - min.Y) * (max.Z - min.Z),
    };

    internal static bool Contains(ZoneShape shape, WorldPosition c, double radius, WorldPosition min, WorldPosition max, WorldPosition p)
    {
        switch (shape)
        {
            case ZoneShape.Sphere:
            {
                double dx = p.X - c.X, dy = p.Y - c.Y, dz = p.Z - c.Z;
                return dx * dx + dy * dy + dz * dz <= radius * radius;
            }
            case ZoneShape.Cylinder:
            {
                double dx = p.X - c.X, dz = p.Z - c.Z;
                return dx * dx + dz * dz <= radius * radius && p.Y >= min.Y && p.Y <= max.Y;
            }
            default:
                return p.X >= min.X && p.X <= max.X && p.Y >= min.Y && p.Y <= max.Y && p.Z >= min.Z && p.Z <= max.Z;
        }
    }

    /// <summary>True when zone a (volume, order) decides before zone b where both hold: the smaller, and of two the same
    /// size the newer.</summary>
    internal static bool Before(double volumeA, long orderA, double volumeB, long orderB) =>
        volumeA < volumeB || (volumeA == volumeB && orderA > orderB);
}

/// <summary>What each rule asks of kiln.gameplay and which capability rows it needs (sigdb/capabilities/rules.json,
/// rules.zones: its "note" lists them).</summary>
internal static class RuleZoneParts
{
    internal const ZoneRules Known = ZoneRules.NoBuilding | ZoneRules.NoTerraforming | ZoneRules.NoGlider | ZoneRules.NoRespawn |
                                     ZoneRules.VisitorsOnly;

    /// <summary>The rules kiln.gameplay's zone enforces (the rest Kiln.Rules enforces itself).</summary>
    internal const ZoneRules Native = ZoneRules.NoBuilding | ZoneRules.NoTerraforming | ZoneRules.VisitorsOnly;

    /// <summary>What "visitors only" refuses: taking (loot, harvest, pick up; item moves, sort, area deposit, upgrade),
    /// crafting at stations, Flame Altar actions, dismantling and picking props up. Interaction itself stays allowed.</summary>
    internal const GameplayActions Visitors = GameplayActions.Loot | GameplayActions.Transfer | GameplayActions.Craft |
                                              GameplayActions.Altar | GameplayActions.Break;

    /// <summary>kiln.gameplay's denies for <paramref name="rules"/>.</summary>
    internal static GameplayActions Deny(ZoneRules rules) =>
        ((rules & ZoneRules.NoBuilding) != 0 ? GameplayActions.Build | GameplayActions.Break : GameplayActions.None) |
        ((rules & ZoneRules.NoTerraforming) != 0 ? GameplayActions.Terraform : GameplayActions.None) |
        ((rules & ZoneRules.VisitorsOnly) != 0 ? Visitors : GameplayActions.None);

    /// <summary>The rules that hold fully with <paramref name="deny"/> in kiln.gameplay's table.</summary>
    internal static ZoneRules HeldBy(ZoneRules rules, GameplayActions deny) =>
        rules & Native & ~(((deny & (GameplayActions.Build | GameplayActions.Break)) != (GameplayActions.Build | GameplayActions.Break)
                               ? ZoneRules.NoBuilding : ZoneRules.None) |
                           ((deny & GameplayActions.Terraform) == 0 ? ZoneRules.NoTerraforming : ZoneRules.None) |
                           ((deny & Visitors) != Visitors ? ZoneRules.VisitorsOnly : ZoneRules.None));

    /// <summary>The rows one rule needs, besides <see cref="RuleZoneRows.Inputs"/>.</summary>
    internal static string[] Inputs(ZoneRules rule) => rule switch
    {
        ZoneRules.NoBuilding => ["gameplay.build_hooks"],
        ZoneRules.NoTerraforming => ["gameplay.terraform_hooks"],
        ZoneRules.NoGlider => ["kiln.rules", "rules.no_glider"],
        ZoneRules.NoRespawn => ["kiln.combat", "kiln.world"],
        ZoneRules.VisitorsOnly => ["gameplay.intercept", "gameplay.transfer", "gameplay.altar_actions", "gameplay.build_hooks"],
        _ => [],
    };

    /// <summary>A <see cref="RuleZone.VisitorKinds"/> limit needs this row.</summary>
    internal const string KindsRow = "gameplay.kinds";

    /// <summary>An altar zone reads the bases through this row.</summary>
    internal const string BasesRow = "kiln.build";

    /// <summary>The rule a refusal of <paramref name="action"/> by a zone with <paramref name="rules"/> stands for.</summary>
    internal static ZoneRules RuleOf(ZoneRules rules, GameplayActions action) => action switch
    {
        GameplayActions.Build => ZoneRules.NoBuilding,
        GameplayActions.Terraform => ZoneRules.NoTerraforming,
        GameplayActions.Break => (rules & ZoneRules.NoBuilding) != 0 ? ZoneRules.NoBuilding : ZoneRules.VisitorsOnly,
        _ => ZoneRules.VisitorsOnly,
    };

    /// <summary>Why <paramref name="rule"/> cannot hold here (a row it needs is off), or null (on, or waiting).</summary>
    internal static string? Off(ZoneRules rule, Func<string, Capability> row)
    {
        foreach (var name in Inputs(rule))
        {
            var c = row(name);
            if (c.State != CapabilityState.Unavailable) continue;
            return $"{Name(rule)} needs {name}{(string.IsNullOrEmpty(c.ReasonText) ? "" : $" ({c.ReasonText})")}";
        }
        return null;
    }

    /// <summary>Why <paramref name="rule"/> does not hold yet (a row it needs is pending), or null.</summary>
    internal static string? Waiting(ZoneRules rule, Func<string, Capability> row)
    {
        foreach (var name in Inputs(rule))
        {
            var c = row(name);
            if (c.State == CapabilityState.Pending)
                return $"{Name(rule)} waits for {name}{(string.IsNullOrEmpty(c.ReasonText) ? "" : $" ({c.ReasonText})")}";
        }
        return null;
    }

    /// <summary>The rules that can hold here now or once their mechanism is in (none of their rows is off).</summary>
    internal static ZoneRules Available(Func<string, Capability> row) =>
        Each(Known).Where(r => Off(r, row) is null).Aggregate(ZoneRules.None, (a, r) => a | r);

    internal static string Name(ZoneRules rule) => rule switch
    {
        ZoneRules.NoBuilding => "no building",
        ZoneRules.NoTerraforming => "no terraforming",
        ZoneRules.NoGlider => "no glider",
        ZoneRules.NoRespawn => "no respawn",
        ZoneRules.VisitorsOnly => "visitors only",
        _ => rule.ToString(),
    };

    internal static IEnumerable<ZoneRules> Each(ZoneRules rules)
    {
        for (var bit = 1u; bit <= (uint)ZoneRules.VisitorsOnly; bit <<= 1)
            if (((uint)rules & bit) != 0) yield return (ZoneRules)bit;
    }
}

/// <summary>Where the game runs for rule zones.</summary>
internal enum RuleZoneSide
{
    /// <summary>No server world runs in this process (yet).</summary>
    NoWorld,
    /// <summary>A server world runs here (a dedicated server, or a game that hosts).</summary>
    Server,
    /// <summary>A game joined to another's server.</summary>
    Joined,
}

/// <summary>A capability row as reported.</summary>
internal readonly record struct RuleZoneRow(CapabilityState State, CapabilityReason Reason, string Text);

/// <summary>The row rules.zones from its inputs (sigdb/capabilities/rules.json).</summary>
internal static class RuleZoneRows
{
    /// <summary>rules.zones rests on these rows: kiln.gameplay's zone table and its overlap order (the rules it enforces
    /// and the order every rule follows), the players and their positions, and kiln.saves for the world's data.</summary>
    internal static readonly string[] Inputs = ["kiln.gameplay", "gameplay.zone_overlap", "kiln.players", "kiln.saves"];

    internal static RuleZoneRow Base(RuleZoneSide side, Func<string, Capability> row)
    {
        if (side == RuleZoneSide.Joined)
            return new(CapabilityState.Unavailable, CapabilityReason.WrongSide, "rule zones are kept by the server: a game joined to a server has none of its own");
        if (Off(Inputs, row) is { } off) return off;
        if (side == RuleZoneSide.NoWorld) return new(CapabilityState.Pending, CapabilityReason.Session, "no server world runs here yet");
        return new(CapabilityState.Available, CapabilityReason.None, "");
    }

    internal static RuleZoneRow? Off(string[] names, Func<string, Capability> row)
    {
        foreach (var name in names)
        {
            var c = row(name);
            if (c.State == CapabilityState.Available) continue;
            var why = string.IsNullOrEmpty(c.ReasonText) ? "" : $" ({c.ReasonText})";
            return c.State == CapabilityState.Pending
                ? new(CapabilityState.Pending, CapabilityReason.Session, $"waits for {name}{why}")
                : new(CapabilityState.Unavailable, c.Reason is CapabilityReason.None or CapabilityReason.Unknown ? CapabilityReason.ServiceMissing : c.Reason,
                    $"needs {name}{why}");
        }
        return null;
    }
}

/// <summary>A player as rule zones see them.</summary>
/// <param name="Entity">The player's entity.</param>
/// <param name="SteamId">Their SteamID64 (0: not known).</param>
/// <param name="Position">Where they are; null when not known.</param>
/// <param name="Host">The host of a hosted world (always exempt).</param>
internal readonly record struct RulePlayer(EntityId Entity, ulong SteamId, WorldPosition? Position, bool Host);

/// <summary>The game behind <see cref="RuleZoneCore"/>.</summary>
internal interface IRuleZoneGame
{
    /// <summary>A capability row now.</summary>
    Capability Row(string name);

    /// <summary>Whether the mod <paramref name="owner"/> is loaded (its zones hold only then).</summary>
    bool ModLoaded(string owner);

    /// <summary>The player bases (Build.Bases); null when they cannot be read here.</summary>
    IReadOnlyList<PlayerBase>? Bases();

    /// <summary>The players online now.</summary>
    IReadOnlyList<RulePlayer> Players();

    /// <summary>Whether <paramref name="player"/> is exempt by group, permission node or as an admin (Kiln.Permissions).
    /// The host and <see cref="RuleExemptions.SteamIds"/> are the core's to check.</summary>
    bool Exempt(RulePlayer player, RuleExemptions exempt);

    /// <summary>The world's book; null while the world's data cannot be read (a hosted world before its load). With
    /// <paramref name="create"/> false: null also when the world has no book yet.</summary>
    RuleZoneBook? Book(bool create);

    /// <summary>Registers a kiln.gameplay zone; its id.</summary>
    /// <exception cref="KilnUnavailableException">A deny waits for its hooks (nothing registered).</exception>
    uint Protect(ProtectionZone zone);

    /// <summary>Replaces zone <paramref name="id"/>.</summary>
    /// <exception cref="KilnUnavailableException">A deny waits for its hooks (the zone is unchanged).</exception>
    void Update(uint id, ProtectionZone zone);

    /// <summary>Removes zone <paramref name="id"/>.</summary>
    void Unprotect(uint id);

    /// <summary>The glider rule of <paramref name="player"/>: on in the zone named <paramref name="zone"/>, or off (null).</summary>
    void NoGlider(EntityId player, string? zone);

    /// <summary>Posts an event on Kiln's bus.</summary>
    void Post(KilnEvent ev);

    /// <summary>Kiln's log.</summary>
    void Log(LogLevel level, string text);
}

/// <summary>A point of the book.</summary>
internal sealed class RuleZonePoint
{
    public double X { get; set; }
    public double Y { get; set; }
    public double Z { get; set; }

    public static RuleZonePoint Of(WorldPosition p) => new() { X = p.X, Y = p.Y, Z = p.Z };

    [JsonIgnore]
    public WorldPosition Position => new(X, Y, Z);
}

/// <summary>One zone in the book.</summary>
internal sealed class RuleZoneRecord
{
    public string Owner { get; set; } = "";
    public string Key { get; set; } = "";
    public long Order { get; set; }
    public string Name { get; set; } = "";
    public uint Rules { get; set; }
    public int Shape { get; set; }
    public RuleZonePoint Center { get; set; } = new();
    public double Radius { get; set; }
    public RuleZonePoint Min { get; set; } = new();
    public RuleZonePoint Max { get; set; } = new();
    /// <summary>An altar zone: the centre of the base it is bound to (the altar's entity id is gone after a restart).</summary>
    public RuleZonePoint? Altar { get; set; }
    public List<string> ExemptGroups { get; set; } = new();
    public List<ulong> ExemptSteamIds { get; set; } = new();
    public string? ExemptPermission { get; set; }
    public bool ExemptAdmins { get; set; }
    public uint VisitorKinds { get; set; } = (uint)InteractionKinds.All;
    public RuleZonePoint? RespawnFallback { get; set; }
}

/// <summary>Rule zones' book in the world's Kiln data (WorldData key <see cref="RuleZoneCore.BookKey"/>, owner kiln-rules).</summary>
internal sealed class RuleZoneBook
{
    public int Version { get; set; } = 1;
    /// <summary>The next zone's place in the order.</summary>
    public long Next { get; set; } = 1;
    public List<RuleZoneRecord> Zones { get; set; } = new();
    /// <summary>Each player's last respawn point no zone refused, by "steam/&lt;id&gt;".</summary>
    public Dictionary<string, RuleZonePoint> Respawns { get; set; } = new();
}

/// <summary>One rule zone as the core keeps it.</summary>
internal sealed class RuleZoneEntry
{
    public required string Owner;
    public required string Key;
    public required RuleZone Zone;
    public long Order;
    /// <summary>An altar zone: the base centre it is bound to (kept; found again after a restart).</summary>
    public WorldPosition? AltarCenter;
    /// <summary>The altar now (None: not found).</summary>
    public EntityId Altar;
    // the area now
    public bool HasArea;
    public ZoneShape Shape;
    public WorldPosition Center, Min, Max;
    public double Radius, Volume;
    public bool OwnerLoaded = true;
    // kiln.gameplay's zone
    public uint NativeId;
    public GameplayActions NativeDeny;
    public string? SentKey;
    // why its building denies (NativeWait) or terraforming deny (TerraformWait) are left out for now
    public string NativeWait = "";
    public string TerraformWait = "";
    // who is exempt now (online players), the host included
    public HashSet<EntityId> ExemptNow = new();
    public ZoneRules Enforced;
    public string Reason = "";

    public bool Active => OwnerLoaded && HasArea;
    public string DisplayName => Zone.Name.Length > 0 ? Zone.Name : Key;

    public bool Holds(WorldPosition p) => HasArea && RuleZoneMath.Contains(Shape, Center, Radius, Min, Max, p);
}

/// <summary>The rules of rule zones (pure; RuleZoneRuntime runs it on the tick thread).</summary>
internal sealed class RuleZoneCore(IRuleZoneGame game)
{
    internal const int MaxZones = 1024;
    internal const int MaxKey = 100;
    internal const string BookKey = "rule-zones";
    /// <summary>The owner of zones set with no mod's context (Kiln itself, a console command): always loaded.</summary>
    internal const string KilnOwner = "kiln";
    /// <summary>An altar zone finds its base again after a restart by the base's centre, within this distance.</summary>
    internal const double AltarRebind = 1.0;
    private const double MaxCoordinate = 1e7;

    private readonly List<RuleZoneEntry> _zones = new();  // in Order
    private readonly Dictionary<string, RuleZonePoint> _respawns = new(StringComparer.Ordinal);
    private readonly Dictionary<EntityId, (string? Zone, ZoneRules Rules, bool Glider)> _players = new();
    private RuleZoneBook? _book;
    private long _next = 1;

    /// <summary>The zones in order (tests, the runtime).</summary>
    internal IReadOnlyList<RuleZoneEntry> Zones => _zones;

    /// <summary>True when a zone holds or waits for a rule of <paramref name="rules"/> (the runtime subscribes then).</summary>
    internal bool Wants(ZoneRules rules) => _zones.Any(z => z.Active && (z.Zone.Rules & rules) != 0);

    // ---------------------------------------------------------------------------------------- the API ------

    /// <summary>The argument checks of <see cref="Set"/> alone (<paramref name="zone"/> null: of <see cref="Remove"/>).</summary>
    internal void Check(string key, RuleZone? zone)
    {
        CheckKey(key);
        if (zone is not null) Checked(zone, out _);
    }

    public RuleZoneResult Set(string owner, string key, RuleZone zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        CheckKey(key);
        Sync();
        zone = Checked(zone, out var off);
        if (off is not null) return new(key, RuleZoneStatus.RuleUnavailable, off);
        var existing = Find(owner, key);
        if (existing is null && _zones.Count >= MaxZones)
            return new(key, RuleZoneStatus.TooMany, $"the world holds {MaxZones} rule zones already");
        WorldPosition? altarCenter = null;
        IReadOnlyList<PlayerBase>? bases = null;
        if (!zone.Altar.IsNone)
        {
            bases = game.Bases();
            if (bases is null)
                return new(key, RuleZoneStatus.RuleUnavailable, $"an altar zone needs {RuleZoneParts.BasesRow} (the bases cannot be read here)");
            var b = bases.FirstOrDefault(x => x.Altar == zone.Altar);
            if (b is null) return new(key, RuleZoneStatus.NoAltar, $"entity {zone.Altar} is no Flame Altar of Build.Bases");
            altarCenter = b.Center;
        }
        var e = existing ?? new RuleZoneEntry { Owner = owner, Key = key, Zone = zone, Order = _next++ };
        e.Zone = zone;
        e.AltarCenter = altarCenter;
        e.Altar = zone.Altar;
        Area(e, bases);
        if (existing is null) _zones.Add(e);
        Save();
        Reconcile(game.Players(), bases: false);
        return new(key, RuleZoneStatus.Ok, null);
    }

    public RuleZoneResult Remove(string owner, string key)
    {
        CheckKey(key);
        Sync();
        if (Find(owner, key) is not { } e) return new(key, RuleZoneStatus.NotFound, $"no rule zone {key} of {owner}");
        Unregister(e);
        _zones.Remove(e);
        Save();
        Step(game.Players());
        return new(key, RuleZoneStatus.Ok, null);
    }

    public RuleZoneInfo? Get(string owner, string key)
    {
        CheckKey(key);
        Sync();
        return Find(owner, key) is { } e ? Info(e) : null;
    }

    public IReadOnlyList<RuleZoneInfo> All()
    {
        Sync();
        return _zones.Select(Info).ToList();
    }

    public RuleZoneInfo? At(WorldPosition p)
    {
        Sync();
        return Winner(p) is { } w ? Info(w) : null;
    }

    public ZoneRules RulesFor(EntityId player, WorldPosition p)
    {
        Sync();
        if (Winner(p) is not { } w) return ZoneRules.None;
        var who = game.Players().FirstOrDefault(x => x.Entity == player);
        if (who.Entity.IsNone) who = new RulePlayer(player, 0, p, false);
        return Exempt(w, who, live: true) ? ZoneRules.None : w.Enforced;
    }

    public WorldPosition? LastAllowedRespawn(EntityId player)
    {
        Sync();
        var who = game.Players().FirstOrDefault(x => x.Entity == player);
        return KeyOf(who) is { } k && _respawns.TryGetValue(k, out var p) ? p.Position : null;
    }

    // ---------------------------------------------------------------------------------------- the game -----

    /// <summary>The world's book read (the first time, or another world's after a load): its zones come in, and the zones
    /// set before it (a hosted world's mods set theirs before the game loads the world) stay, as the newest.</summary>
    public void Sync()
    {
        var b = game.Book(create: false);
        if (b is null && _book is null && (_zones.Any(z => z.Zone.Persistent) || _respawns.Count > 0)) b = game.Book(create: true);
        if (b is null || ReferenceEquals(b, _book)) return;
        var before = _zones.OrderBy(z => z.Order).ToList();
        _zones.Clear();
        var next = Math.Max(1, b.Next);
        foreach (var r in b.Zones)
        {
            if (before.Any(z => z.Owner == r.Owner && z.Key == r.Key)) continue;  // set again since: the new one stands
            if (FromRecord(r) is not { } e) continue;
            _zones.Add(e);
            next = Math.Max(next, e.Order + 1);
        }
        foreach (var e in before)
        {
            e.Order = next++;
            _zones.Add(e);
        }
        _zones.Sort((a, c) => a.Order.CompareTo(c.Order));
        _next = next;
        foreach (var (k, p) in b.Respawns) _respawns.TryAdd(k, p);
        _book = b;
        Save();
    }

    /// <summary>Every second (and after a change): the owners loaded, the altar zones' areas, kiln.gameplay's zones (in
    /// order), who is exempt, what holds.</summary>
    public void Reconcile(IReadOnlyList<RulePlayer> players, bool bases)
    {
        Sync();
        // kiln.build is asked only for altar zones: a world where kiln.saves runs takes the zones up with none
        var list = bases && _zones.Any(z => z.AltarCenter is not null) ? game.Bases() : null;
        var readd = false;
        foreach (var e in _zones)
        {
            e.OwnerLoaded = e.Owner == KilnOwner || game.ModLoaded(e.Owner);
            if (bases && e.AltarCenter is not null) Area(e, list);
            Exemptions(e, players);
            if (!e.Active)
            {
                Unregister(e);
                Hold(e);
                continue;
            }
            var wanted = NativeZone(e, players);
            var key = KeyOf(wanted);
            // a zone added anew gets a new id, so every zone after it in the order is added anew too: the native order of
            // ties (newer id) then follows the zones' order
            if (e.NativeId == 0 || readd)
            {
                Register(e, wanted, key, fresh: true);
                readd = true;
            }
            else if (key != e.SentKey || e.NativeDeny != wanted.Deny)
            {
                Register(e, wanted, key, fresh: false);
            }
            Hold(e);
        }
        Step(players);
    }

    /// <summary>Four times a second: which zone decides where each player stands, their glider, and the change events.</summary>
    public void Step(IReadOnlyList<RulePlayer> players)
    {
        var seen = new HashSet<EntityId>();
        foreach (var p in players)
        {
            if (p.Entity.IsNone) continue;
            seen.Add(p.Entity);
            var w = p.Position is { } at ? Winner(at) : null;
            var rules = w is null || Exempt(w, p, live: false) ? ZoneRules.None : w.Enforced;
            var glider = (rules & ZoneRules.NoGlider) != 0;
            var zone = w is null ? null : w.Owner + "/" + w.Key;
            _players.TryGetValue(p.Entity, out var was);
            if (glider != was.Glider) game.NoGlider(p.Entity, glider ? w!.DisplayName : null);
            if (zone != was.Zone || rules != was.Rules)
            {
                var from = was.Zone is null ? null : _zones.FirstOrDefault(z => z.Owner + "/" + z.Key == was.Zone);
                game.Post(new PlayerRuleZoneChangedEvent
                {
                    Player = p.Entity, From = from is null ? null : Info(from), To = w is null ? null : Info(w), Rules = rules,
                });
            }
            _players[p.Entity] = (zone, rules, glider);
        }
        foreach (var gone in _players.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            if (_players[gone].Glider) game.NoGlider(gone, null);
            _players.Remove(gone);
        }
    }

    /// <summary>A respawn at <paramref name="target"/>: null when no zone refuses it; else the zone and where the player
    /// goes instead (null: nowhere known, the respawn stands).</summary>
    public (RuleZoneEntry Zone, WorldPosition? To)? Respawn(RulePlayer player, WorldPosition target)
    {
        if (RefusesRespawn(player, target) is not { } w) return null;
        if (KeyOf(player) is { } k && _respawns.TryGetValue(k, out var last) && RefusesRespawn(player, last.Position) is null)
            return (w, last.Position);
        return (w, w.Zone.RespawnFallback);
    }

    /// <summary>The player respawned at <paramref name="at"/> (where no zone sent them away): their last allowed point.</summary>
    public void Respawned(RulePlayer player, WorldPosition at)
    {
        if (RefusesRespawn(player, at) is not null || KeyOf(player) is not { } k) return;
        Sync();
        _respawns[k] = RuleZonePoint.Of(at);
        Save();
    }

    /// <summary>The rule zone behind kiln.gameplay's zone <paramref name="nativeId"/>; null for another zone.</summary>
    public RuleZoneEntry? ByNative(uint nativeId) => nativeId == 0 ? null : _zones.FirstOrDefault(z => z.NativeId == nativeId);

    /// <summary>A refusal kiln.gameplay reported for zone <paramref name="nativeId"/>: Kiln's event, when it is a rule zone's.</summary>
    public bool Refused(uint nativeId, EntityId player, GameplayActions action, WorldPosition? position)
    {
        if (ByNative(nativeId) is not { } e) return false;
        game.Post(new RuleZoneRefusedEvent
        {
            Player = player, Zone = Info(e), Rule = RuleZoneParts.RuleOf(e.Zone.Rules, action), Action = action, Position = position,
        });
        return true;
    }

    /// <summary>The world closes: kiln.gameplay's zones and the glider rules go; the next world's book is read anew.</summary>
    public void Clear()
    {
        foreach (var e in _zones) Unregister(e);
        foreach (var (p, s) in _players)
            if (s.Glider) game.NoGlider(p, null);
        _players.Clear();
        _zones.Clear();
        _respawns.Clear();
        _book = null;
        _next = 1;
    }

    internal RuleZoneInfo Info(RuleZoneEntry e) => new()
    {
        Key = e.Key, Owner = e.Owner, DisplayName = e.DisplayName, Zone = e.Zone with { Altar = e.Altar }, Active = e.Active,
        Enforced = e.Active ? e.Enforced : ZoneRules.None, Reason = e.Reason, Min = e.Min, Max = e.Max, Volume = e.Volume,
        Order = e.Order,
    };

    // ---------------------------------------------------------------------------------------- inside -------

    private static void CheckKey(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length is 0 or > MaxKey) throw new ArgumentException($"a rule zone's key is 1 to {MaxKey} characters", nameof(key));
    }

    /// <summary>Throws ArgumentException for exemptions that name nothing (null lists, empty group names or node).</summary>
    internal static void CheckExempt(RuleExemptions? x, string param)
    {
        if (x is null) throw new ArgumentException("Exempt is null", param);
        if (x.Groups is null || x.SteamIds is null || x.Groups.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Exempt.Groups and Exempt.SteamIds must not be null or hold empty names", param);
        if (x.Permission is { } node && string.IsNullOrWhiteSpace(node))
            throw new ArgumentException("Exempt.Permission is empty (null: no node)", param);
    }

    private RuleZoneEntry? Find(string owner, string key) => _zones.FirstOrDefault(z => z.Owner == owner && z.Key == key);

    // The zone as kept (box corners ordered), or ArgumentException; `off`: why a rule cannot hold here.
    private RuleZone Checked(RuleZone zone, out string? off)
    {
        if ((zone.Rules & ~RuleZoneParts.Known) != 0) throw new ArgumentException($"unknown rules 0x{(uint)(zone.Rules & ~RuleZoneParts.Known):x}", nameof(zone));
        if (zone.Name is null) throw new ArgumentException("Name is null", nameof(zone));
        CheckExempt(zone.Exempt, nameof(zone));
        if (zone.RespawnFallback is { } f && !Finite(f)) throw new ArgumentException("RespawnFallback is not a finite position", nameof(zone));
        if (zone.Altar.IsNone)
        {
            switch (zone.Shape)
            {
                case ZoneShape.Sphere:
                case ZoneShape.Cylinder:
                    if (!Finite(zone.Center) || !double.IsFinite(zone.Radius) || zone.Radius <= 0 || zone.Radius > MaxCoordinate)
                        throw new ArgumentException("a sphere or cylinder needs a finite Center and a Radius above 0", nameof(zone));
                    if (zone.Shape == ZoneShape.Cylinder && !(double.IsFinite(zone.Min.Y) && double.IsFinite(zone.Max.Y) && zone.Max.Y > zone.Min.Y))
                        throw new ArgumentException("a cylinder needs Max.Y above Min.Y", nameof(zone));
                    break;
                case ZoneShape.Box:
                    if (!Finite(zone.Min) || !Finite(zone.Max))
                        throw new ArgumentException("a box needs finite Min and Max corners", nameof(zone));
                    var lo = new WorldPosition(Math.Min(zone.Min.X, zone.Max.X), Math.Min(zone.Min.Y, zone.Max.Y), Math.Min(zone.Min.Z, zone.Max.Z));
                    var hi = new WorldPosition(Math.Max(zone.Min.X, zone.Max.X), Math.Max(zone.Min.Y, zone.Max.Y), Math.Max(zone.Min.Z, zone.Max.Z));
                    if (hi.X == lo.X || hi.Y == lo.Y || hi.Z == lo.Z) throw new ArgumentException("a box needs a size above 0 on every axis", nameof(zone));
                    zone = zone with { Min = lo, Max = hi };
                    break;
                default:
                    throw new ArgumentException($"unknown shape {zone.Shape}", nameof(zone));
            }
        }
        off = null;
        foreach (var r in RuleZoneParts.Each(zone.Rules))
            if (RuleZoneParts.Off(r, game.Row) is { } why)
            {
                off = why;
                return zone;
            }
        if ((zone.Rules & ZoneRules.VisitorsOnly) != 0 && zone.VisitorKinds != InteractionKinds.All &&
            game.Row(RuleZoneParts.KindsRow) is { State: CapabilityState.Unavailable } k)
            off = $"VisitorKinds needs {RuleZoneParts.KindsRow}{(k.ReasonText.Length > 0 ? $" ({k.ReasonText})" : "")}";
        return zone;
    }

    private static bool Finite(WorldPosition p) =>
        double.IsFinite(p.X) && double.IsFinite(p.Y) && double.IsFinite(p.Z) &&
        Math.Abs(p.X) <= MaxCoordinate && Math.Abs(p.Y) <= MaxCoordinate && Math.Abs(p.Z) <= MaxCoordinate;

    // The area now: the shape as set, or the altar's base (found by its id, else by the centre it was set on).
    private static void Area(RuleZoneEntry e, IReadOnlyList<PlayerBase>? bases)
    {
        if (e.AltarCenter is not { } c)
        {
            var z = e.Zone;
            e.HasArea = true;
            e.Shape = z.Shape;
            e.Center = z.Center;
            e.Radius = z.Radius;
            e.Min = z.Shape == ZoneShape.Box ? z.Min : z.Shape == ZoneShape.Cylinder ? new(z.Center.X - z.Radius, z.Min.Y, z.Center.Z - z.Radius)
                : new(z.Center.X - z.Radius, z.Center.Y - z.Radius, z.Center.Z - z.Radius);
            e.Max = z.Shape == ZoneShape.Box ? z.Max : z.Shape == ZoneShape.Cylinder ? new(z.Center.X + z.Radius, z.Max.Y, z.Center.Z + z.Radius)
                : new(z.Center.X + z.Radius, z.Center.Y + z.Radius, z.Center.Z + z.Radius);
            e.Volume = RuleZoneMath.Volume(z.Shape, z.Radius, z.Min, z.Max);
            return;
        }
        if (bases is null) return;  // not read now: the area as it was
        var b = (e.Altar.IsNone ? null : bases.FirstOrDefault(x => x.Altar == e.Altar)) ??
                bases.Where(x => x.Center.DistanceTo(c) <= AltarRebind).OrderBy(x => x.Center.DistanceTo(c)).FirstOrDefault();
        if (b is null)
        {
            e.HasArea = false;
            e.Altar = EntityId.None;
            return;
        }
        e.Altar = b.Altar;
        e.HasArea = true;
        e.Shape = ZoneShape.Box;
        e.Center = b.Center;
        e.Radius = 0;
        e.Min = new(b.Center.X - b.Half.X, b.Center.Y - b.Half.Y, b.Center.Z - b.Half.Z);
        e.Max = new(b.Center.X + b.Half.X, b.Center.Y + b.Half.Y, b.Center.Z + b.Half.Z);
        e.Volume = RuleZoneMath.Volume(ZoneShape.Box, 0, e.Min, e.Max);
    }

    // The smallest active zone that holds the position, ties to the newest.
    private RuleZoneEntry? Winner(WorldPosition p)
    {
        RuleZoneEntry? best = null;
        foreach (var e in _zones)
            if (e.Active && (best is null || RuleZoneMath.Before(e.Volume, e.Order, best.Volume, best.Order)) && e.Holds(p))
                best = e;
        return best;
    }

    private bool Exempt(RuleZoneEntry e, RulePlayer p, bool live)
    {
        if (p.Host || (p.SteamId != 0 && e.Zone.Exempt.SteamIds.Contains(p.SteamId))) return true;
        if (!live) return e.ExemptNow.Contains(p.Entity);
        return HasExemption(e.Zone.Exempt) && game.Exempt(p, e.Zone.Exempt);
    }

    private static bool HasExemption(RuleExemptions x) => x.Groups.Count > 0 || x.Permission is not null || x.Admins;

    private void Exemptions(RuleZoneEntry e, IReadOnlyList<RulePlayer> players)
    {
        e.ExemptNow.Clear();
        foreach (var p in players)
            if (!p.Entity.IsNone && (p.Host || (p.SteamId != 0 && e.Zone.Exempt.SteamIds.Contains(p.SteamId)) ||
                                     (HasExemption(e.Zone.Exempt) && game.Exempt(p, e.Zone.Exempt))))
                e.ExemptNow.Add(p.Entity);
    }

    private ProtectionZone NativeZone(RuleZoneEntry e, IReadOnlyList<RulePlayer> players)
    {
        var allowed = new SortedSet<ulong>(e.Zone.Exempt.SteamIds);
        foreach (var p in players)
            if (p.SteamId != 0 && e.ExemptNow.Contains(p.Entity))
                allowed.Add(p.SteamId);
        return new ProtectionZone
        {
            Name = e.DisplayName, Deny = RuleZoneParts.Deny(e.Zone.Rules), Shape = e.Shape, Center = e.Center, Radius = e.Radius,
            Min = e.Min, Max = e.Max, AllowedSteamIds = allowed.ToArray(), AllowAdmins = false,
            Kinds = (e.Zone.Rules & ZoneRules.VisitorsOnly) != 0 ? e.Zone.VisitorKinds : InteractionKinds.All,
            Overlap = ZoneOverlap.SmallestWins,
        };
    }

    private static string KeyOf(ProtectionZone z) =>
        $"{z.Name}|{(uint)z.Shape}|{z.Center}|{z.Radius}|{z.Min}|{z.Max}|{(uint)z.Kinds}|{string.Join(",", z.AllowedSteamIds)}";

    // Adds (fresh: a copy first, then the old one goes) or updates kiln.gameplay's zone; a deny whose hooks are not in yet
    // is left out until they are (the other rules hold meanwhile).
    private void Register(RuleZoneEntry e, ProtectionZone wanted, string key, bool fresh)
    {
        var deny = wanted.Deny;
        string wait = "", terraform = "";
        while (true)
        {
            try
            {
                var z = wanted with { Deny = deny };
                if (fresh)
                {
                    var id = game.Protect(z);
                    if (e.NativeId != 0) game.Unprotect(e.NativeId);
                    e.NativeId = id;
                }
                else
                {
                    game.Update(e.NativeId, z);
                }
                e.SentKey = key;
                e.NativeDeny = deny;
                e.NativeWait = wait;
                e.TerraformWait = terraform;
                return;
            }
            catch (KilnUnavailableException x)
            {
                // kiln.gameplay names the hooks the zone waits for: building first, then terraforming
                var drop = x.Capability == TerraformHooks ? deny & GameplayActions.Terraform
                    : x.Capability == BuildHooks ? deny & (GameplayActions.Build | GameplayActions.Break) : GameplayActions.None;
                if (drop == GameplayActions.None)
                {
                    // nothing it can wait for: kiln.gameplay refused the zone itself
                    game.Log(LogLevel.Warn, $"rule zone {e.Owner}/{e.Key}: kiln.gameplay refused its zone ({x.Message})");
                    if (!fresh) Unregister(e);
                    e.NativeWait = e.TerraformWait = WaitOf(x);
                    return;
                }
                deny &= ~drop;
                if (drop == GameplayActions.Terraform) terraform = WaitOf(x);
                else wait = WaitOf(x);
            }
        }
    }

    private const string BuildHooks = "gameplay.build_hooks", TerraformHooks = "gameplay.terraform_hooks";

    private static string WaitOf(KilnUnavailableException x) =>
        string.IsNullOrEmpty(x.Reason) ? x.Capability : $"{x.Capability} ({x.Reason})";

    private void Unregister(RuleZoneEntry e)
    {
        if (e.NativeId != 0) game.Unprotect(e.NativeId);
        e.NativeId = 0;
        e.NativeDeny = GameplayActions.None;
        e.SentKey = null;
    }

    // What holds now, and why the rest does not.
    private void Hold(RuleZoneEntry e)
    {
        if (!e.OwnerLoaded)
        {
            e.Enforced = ZoneRules.None;
            e.Reason = $"its mod {e.Owner} is not loaded";
            return;
        }
        if (!e.HasArea)
        {
            e.Enforced = ZoneRules.None;
            e.Reason = "its Flame Altar is not found (gone, or its base is not loaded)";
            return;
        }
        var held = ZoneRules.None;
        var why = new List<string>();
        foreach (var r in RuleZoneParts.Each(e.Zone.Rules))
        {
            if (RuleZoneParts.Off(r, game.Row) is { } off)
            {
                why.Add(off);
                continue;
            }
            if ((r & RuleZoneParts.Native) != 0)
            {
                if (e.NativeId != 0 && (RuleZoneParts.HeldBy(r, e.NativeDeny) & r) != 0) held |= r;
                else if ((r == ZoneRules.NoTerraforming ? e.TerraformWait : e.NativeWait) is { Length: > 0 } w)
                    why.Add($"{RuleZoneParts.Name(r)} waits for {w}");
                else why.Add($"{RuleZoneParts.Name(r)} waits: kiln.gameplay's zone is not registered");
                continue;
            }
            if (RuleZoneParts.Waiting(r, game.Row) is { } wait) why.Add(wait);
            else held |= r;
        }
        e.Enforced = held;
        e.Reason = string.Join("; ", why);
    }

    private RuleZoneEntry? RefusesRespawn(RulePlayer p, WorldPosition at) =>
        Winner(at) is { } w && (w.Enforced & ZoneRules.NoRespawn) != 0 && !Exempt(w, p, live: true) ? w : null;

    private static string? KeyOf(RulePlayer p) => p.SteamId != 0 ? $"steam/{p.SteamId}" : null;

    // ---- the book ----

    // The book now (Sync reads or makes it, and comes back here): every kept zone and respawn point.
    private void Save()
    {
        if (_book is null)
        {
            Sync();
            return;
        }
        _book.Next = _next;
        _book.Zones = _zones.Where(z => z.Zone.Persistent).Select(ToRecord).ToList();
        _book.Respawns = new Dictionary<string, RuleZonePoint>(_respawns, StringComparer.Ordinal);
    }

    private static RuleZoneRecord ToRecord(RuleZoneEntry e)
    {
        var z = e.Zone;
        return new RuleZoneRecord
        {
            Owner = e.Owner, Key = e.Key, Order = e.Order, Name = z.Name, Rules = (uint)z.Rules, Shape = (int)z.Shape,
            Center = RuleZonePoint.Of(z.Center), Radius = z.Radius, Min = RuleZonePoint.Of(z.Min), Max = RuleZonePoint.Of(z.Max),
            Altar = e.AltarCenter is { } a ? RuleZonePoint.Of(a) : null, ExemptGroups = z.Exempt.Groups.ToList(),
            ExemptSteamIds = z.Exempt.SteamIds.ToList(), ExemptPermission = z.Exempt.Permission, ExemptAdmins = z.Exempt.Admins,
            VisitorKinds = (uint)z.VisitorKinds, RespawnFallback = z.RespawnFallback is { } f ? RuleZonePoint.Of(f) : null,
        };
    }

    private RuleZoneEntry? FromRecord(RuleZoneRecord r)
    {
        if (string.IsNullOrEmpty(r.Owner) || string.IsNullOrEmpty(r.Key) || r.Key.Length > MaxKey) return null;
        var zone = new RuleZone
        {
            Name = r.Name ?? "", Rules = (ZoneRules)r.Rules & RuleZoneParts.Known, Shape = (ZoneShape)r.Shape,
            Center = r.Center?.Position ?? default, Radius = r.Radius, Min = r.Min?.Position ?? default, Max = r.Max?.Position ?? default,
            Exempt = new RuleExemptions
            {
                Groups = r.ExemptGroups ?? [], SteamIds = r.ExemptSteamIds ?? [], Permission = r.ExemptPermission, Admins = r.ExemptAdmins,
            },
            VisitorKinds = (InteractionKinds)r.VisitorKinds, RespawnFallback = r.RespawnFallback?.Position,
        };
        var e = new RuleZoneEntry { Owner = r.Owner, Key = r.Key, Zone = zone, Order = r.Order, AltarCenter = r.Altar?.Position };
        if (e.AltarCenter is null) Area(e, null);
        return e;
    }
}
