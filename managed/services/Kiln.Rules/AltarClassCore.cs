// SPDX-License-Identifier: MIT
// Altar classes' rules (AltarClasses.cs) and the game behind them. A class is kept with its altar in kiln.saves' entity
// data (scope kiln:altarclasses, strict identity: the altar is matched by its template and place after a restart, never to
// a look-alike); the teleport gate is TeleportEvent canceled on the server (after every other handler) when a living
// player who is not exempt travels to a gated altar. The rows: rules.altar_classes from its inputs; the uncounted and
// hidden parts (AltarClassParts.cs, since 0.2.0-dev.32.16) from theirs (docs/kiln/services/rule-zones.md "Altar classes").
using System.Text.Json;

namespace Kiln;

/// <summary>The rows rules.altar_classes, .uncounted and .hidden (sigdb/capabilities/rules.json; the parts in
/// AltarClassParts.cs).</summary>
internal static partial class AltarClassRows
{
    /// <summary>rules.altar_classes rests on these rows: kiln.gameplay's teleport events (the gate), kiln.build's bases
    /// (which entity is a Flame Altar), kiln.saves (the class kept with the altar).</summary>
    internal static readonly string[] Inputs = ["kiln.gameplay", "kiln.build", "kiln.saves"];

    internal static RuleZoneRow Base(RuleZoneSide side, Func<string, Capability> row)
    {
        if (side == RuleZoneSide.Joined)
            return new(CapabilityState.Unavailable, CapabilityReason.WrongSide, "altar classes are kept by the server: a game joined to a server has none of its own");
        if (RuleZoneRows.Off(Inputs, row) is { } off) return off;
        if (side == RuleZoneSide.NoWorld) return new(CapabilityState.Pending, CapabilityReason.Session, "no server world runs here yet");
        return new(CapabilityState.Available, CapabilityReason.None, "");
    }
}

/// <summary>The game behind <see cref="AltarClassCore"/>.</summary>
internal partial interface IAltarClassGame
{
    /// <summary>A capability row now.</summary>
    Capability Row(string name);

    /// <summary>Whether the mod <paramref name="owner"/> is loaded (its classes apply only then).</summary>
    bool ModLoaded(string owner);

    /// <summary>Whether <paramref name="entity"/> is a Flame Altar of Build.Bases; null when the bases cannot be read.</summary>
    bool? IsAltar(EntityId entity);

    /// <summary>Keeps <paramref name="json"/> with the altar (null: removes it); true when it is kept for a restart.</summary>
    bool Keep(EntityId altar, string? json);

    /// <summary>Whether <paramref name="player"/> is exempt by group, permission node or as an admin (Kiln.Permissions).</summary>
    bool Exempt(RulePlayer player, RuleExemptions exempt);
}

/// <summary>A class as kept with its altar.</summary>
internal sealed class AltarClassRecord
{
    public string Owner { get; set; } = "";
    public string Name { get; set; } = "";
    public bool NoTeleport { get; set; }
    public bool Uncounted { get; set; }
    public bool Hidden { get; set; }
    public List<string> ExemptGroups { get; set; } = new();
    public List<ulong> ExemptSteamIds { get; set; } = new();
    public string? ExemptPermission { get; set; }
    public bool ExemptAdmins { get; set; }
}

/// <summary>The rules of altar classes (pure; AltarClassRuntime runs it on the tick thread).</summary>
internal sealed partial class AltarClassCore(IAltarClassGame game)
{
    internal const string Scope = "kiln:altarclasses";
    internal const string Key = "class";

    private readonly Dictionary<EntityId, (string Owner, AltarClass Class, bool Kept)> _altars = new();

    /// <summary>True when a class gates teleports (the runtime subscribes then).</summary>
    internal bool Gates => _altars.Values.Any(a => a.Class.NoTeleport);

    /// <summary>The argument checks of <see cref="Set"/> alone.</summary>
    internal static void Check(AltarClass value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Name is null) throw new ArgumentException("Name is null", nameof(value));
        RuleZoneCore.CheckExempt(value.Exempt, nameof(value));
    }

    public AltarClassResult Set(string owner, EntityId altar, AltarClass value)
    {
        Check(value);
        if (value.Uncounted && Off(AltarClasses.UncountedCapability) is { } u) return new(altar, AltarClassStatus.PartUnavailable, $"Uncounted: {u}");
        if (value.Hidden && Off(AltarClasses.HiddenCapability) is { } h) return new(altar, AltarClassStatus.PartUnavailable, $"Hidden: {h}");
        if (value.Uncounted && NoRoom(altar) is { } room) return new(altar, AltarClassStatus.PartUnavailable, $"Uncounted: {room}");
        switch (game.IsAltar(altar))
        {
            case null:
                return new(altar, AltarClassStatus.NotAnAltar, "the bases cannot be read now (kiln.build)");
            case false:
                return new(altar, AltarClassStatus.NotAnAltar, $"entity {altar} is no Flame Altar of Build.Bases");
        }
        var kept = game.Keep(altar, ToJson(owner, value));
        _altars[altar] = (owner, value, kept);
        return new(altar, AltarClassStatus.Ok, null);
    }

    public AltarClassResult Remove(EntityId altar)
    {
        if (!_altars.Remove(altar)) return new(altar, AltarClassStatus.NotFound, $"altar {altar} has no class");
        game.Keep(altar, null);
        return new(altar, AltarClassStatus.Ok, null);
    }

    public AltarClassInfo? Get(EntityId altar) => _altars.TryGetValue(altar, out var a) ? Info(altar, a) : null;

    public IReadOnlyList<AltarClassInfo> All() => _altars.Select(p => Info(p.Key, p.Value)).OrderBy(i => i.Altar.Value).ToList();

    /// <summary>kiln.saves found a kept class on <paramref name="altar"/> (after a restart).</summary>
    public void Loaded(EntityId altar, string json)
    {
        if (FromJson(json) is { } r) _altars[altar] = (r.Owner, r.Class, true);
    }

    /// <summary>The world's data was let go: entity ids from before mean nothing now.</summary>
    public void Clear() => _altars.Clear();

    /// <summary>The class that refuses <paramref name="player"/>'s teleport to <paramref name="target"/>; null when none
    /// does (no class, no gate, its mod not loaded, the player exempt or the host, or a dead player's respawn).</summary>
    public AltarClassInfo? RefusesTeleport(RulePlayer player, EntityId target, bool dead)
    {
        if (dead || target.IsNone || !_altars.TryGetValue(target, out var a) || !a.Class.NoTeleport) return null;
        if (!Loaded(a.Owner) || player.Host) return null;
        var x = a.Class.Exempt;
        if (player.SteamId != 0 && x.SteamIds.Contains(player.SteamId)) return null;
        if ((x.Groups.Count > 0 || x.Permission is not null || x.Admins) && game.Exempt(player, x)) return null;
        return Info(target, a);
    }

    private bool Loaded(string owner) => owner == RuleZoneCore.KilnOwner || game.ModLoaded(owner);

    private string? Off(string row)
    {
        var c = game.Row(row);
        return c.State == CapabilityState.Available ? null : $"{row} is off{(c.ReasonText.Length > 0 ? $": {c.ReasonText}" : "")}";
    }

    private AltarClassInfo Info(EntityId altar, (string Owner, AltarClass Class, bool Kept) a) => new()
    {
        Altar = altar, Owner = a.Owner, DisplayName = a.Class.Name.Length > 0 ? a.Class.Name : $"altar {altar}", Class = a.Class,
        Active = Loaded(a.Owner), Kept = a.Kept,
    };

    internal static string ToJson(string owner, AltarClass c) => JsonSerializer.Serialize(new AltarClassRecord
    {
        Owner = owner, Name = c.Name, NoTeleport = c.NoTeleport, Uncounted = c.Uncounted, Hidden = c.Hidden,
        ExemptGroups = c.Exempt.Groups.ToList(), ExemptSteamIds = c.Exempt.SteamIds.ToList(), ExemptPermission = c.Exempt.Permission,
        ExemptAdmins = c.Exempt.Admins,
    });

    internal static (string Owner, AltarClass Class)? FromJson(string json)
    {
        try
        {
            if (JsonSerializer.Deserialize<AltarClassRecord>(json) is not { Owner.Length: > 0 } r) return null;
            return (r.Owner, new AltarClass
            {
                Name = r.Name ?? "", NoTeleport = r.NoTeleport, Uncounted = r.Uncounted, Hidden = r.Hidden,
                Exempt = new RuleExemptions
                {
                    Groups = r.ExemptGroups ?? [], SteamIds = r.ExemptSteamIds ?? [], Permission = r.ExemptPermission, Admins = r.ExemptAdmins,
                },
            });
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>Altar classes in the game. Server side.</summary>
internal static class AltarClassRuntime
{
    private static AltarClassCore? _core;
    private static bool _booted, _subscribed;

    /// <summary>The rules now (tests, the lab); null before the first use.</summary>
    internal static AltarClassCore? Core => _core;

    /// <summary>Tests: the rules an API call gets, without a server world.</summary>
    internal static AltarClassCore? CoreOverride;

    /// <summary>The answer to a late <see cref="AltarClasses.Set"/> or <see cref="AltarClasses.Remove"/> (code of a mod that
    /// already unloaded; <see cref="RuleZoneRuntime.TryCaller"/>): nothing changed.</summary>
    internal static AltarClassResult ModUnloaded(EntityId altar) => new(altar, AltarClassStatus.ModUnloaded, "the calling mod has unloaded");

    internal static bool Available()
    {
        Boot();
        if (Report().State != CapabilityState.Available) return false;
        // the kept classes come back only once kiln.saves runs: a mod that asks this in OnLoad has its gates after a restart
        ServiceEntityData.Ensure();
        return true;
    }

    /// <summary>The rules for an API call: tick thread, the row available, kiln.saves started (a class is kept with its altar).</summary>
    internal static AltarClassCore Require(string api)
    {
        Services.RequireTickThread(api);
        if (CoreOverride is { } test) return test;
        Boot();
        var row = Report();
        if (row.State != CapabilityState.Available) throw ServiceCaps.Unavailable(AltarClasses.Capability, $"{api}: {row.Text}");
        ServiceEntityData.Ensure();
        Subscribe();
        return _core!;
    }

    /// <summary>Kiln.Rules' first service tick (RulesStartup), or the first AltarClasses call: the rows, and the scope whose
    /// kept classes kiln.saves hands over once it runs (this starts nothing).</summary>
    internal static void Boot()
    {
        if (_booted) return;
        _booted = true;
        _core = new AltarClassCore(new GameSeam());
        ServiceEntityData.UseStrict(AltarClassCore.Scope);
        AltarClassParts.Start();
        ServiceEntityData.Register(AltarClassCore.Scope, new ServiceEntityData.Consumer
        {
            Loaded = static (altar, values) =>
            {
                if (!values.TryGetValue(AltarClassCore.Key, out var json) || RuleZoneRuntime.Side() != RuleZoneSide.Server) return;
                _core?.Loaded(altar, json);
                Subscribe();
            },
            WorldChanged = static () => _core?.Clear(),
        });
        Report();
    }

    /// <summary>AltarClasses.Room: never throws; off the tick thread (the rules and kiln.rules.base_count are read there)
    /// and where the part is off it answers unavailable with the reason.</summary>
    internal static AltarRoom Room()
    {
        if (!Game.IsTickThread) return AltarRoom.Unavailable("AltarClasses.Room reads the world on the server's tick thread: call it there");
        try
        {
            Boot();
            Report();
            return _core is { } core ? core.Room() : AltarRoom.Unavailable("altar classes did not start here");
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            return AltarRoom.Unavailable($"altar classes cannot be read now: {e.Message}");
        }
    }

    /// <summary>The three rows now (reported when they changed).</summary>
    internal static RuleZoneRow Report()
    {
        var classes = AltarClassRows.Base(RuleZoneRuntime.Side(), Capabilities.Get);
        ServiceCaps.Report(AltarClasses.Capability, classes.State, classes.Reason, classes.Text);
        var (uncounted, hidden) = AltarClassParts.Rows(classes);
        ServiceCaps.Report(AltarClasses.UncountedCapability, uncounted.State, uncounted.Reason, uncounted.Text);
        ServiceCaps.Report(AltarClasses.HiddenCapability, hidden.State, hidden.Reason, hidden.Text);
        return classes;
    }

    // The gate: TeleportEvent, after every other handler, once a class gates teleports.
    private static void Subscribe()
    {
        if (_subscribed || _core is not { Gates: true }) return;
        _subscribed = true;
        RuleZoneRuntime.Neutral(() =>
        {
            try
            {
                Gameplay.Enable();
                Events.On<TeleportEvent>(OnTeleport, EventPriority.Lowest);
            }
            catch (KilnUnavailableException e)
            {
                RulesRuntime.Log(LogLevel.Warn, $"altar classes: the teleport events are off here ({e.Message}): no altar's teleport is gated");
            }
        });
    }

    private static void OnTeleport(TeleportEvent e)
    {
        if (_core is null || e.Canceled || !e.IsPlayer || e.TargetEntity.IsNone) return;
        var dead = Combat.TryGetHealth(e.Entity, out var h) && h.Dead;
        if (_core.RefusesTeleport(RuleZoneRuntime.PlayerOf(e.Entity), e.TargetEntity, dead) is not { } altar) return;
        e.Canceled = true;
        Events.Post(new AltarTeleportRefusedEvent { Player = e.Entity, Altar = altar, From = e.From });
    }

    private sealed class GameSeam : IAltarClassGame
    {
        public Capability Row(string name) => Capabilities.Get(name);

        public bool ModLoaded(string owner) => Mods.IsLoaded(owner);

        public bool? IsAltar(EntityId entity)
        {
            if (!Capabilities.Is(RuleZoneParts.BasesRow)) return null;
            try
            {
                return Build.Bases.Any(b => b.Altar == entity);
            }
            catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
            {
                return null;
            }
        }

        public bool Keep(EntityId altar, string? json) =>
            ServiceEntityData.Ensure() is { } store && store.Set(altar, AltarClassCore.Scope, AltarClassCore.Key, json);

        public bool Exempt(RulePlayer player, RuleExemptions exempt) => RuleZoneRuntime.ExemptByPermissions(player, exempt);

        public AltarBaseCount? BaseCount() => AltarClassParts.BaseCount();

        public IReadOnlyCollection<EntityId>? KeptAltars() =>
            ServiceEntityData.Store is { } store ? store.Entities(AltarClassCore.Scope).ToHashSet() : null;
    }
}
