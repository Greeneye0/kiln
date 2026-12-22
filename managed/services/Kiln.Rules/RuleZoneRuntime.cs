// SPDX-License-Identifier: MIT
// Rule zones in the game (RuleZones.cs; the rules in RuleZoneCore.cs): kiln.gameplay's zones (ZoneOverlap.SmallestWins,
// as Kiln, so no mod's unload ends them), the glider rule as a per-player rule set (Kiln.Rules), the respawn's teleport
// (TeleportEvent while the player is dead; PlayerRespawnEvent and Teleport.To when no teleport was seen), the refusals
// kiln.gameplay reports (its events, after every handler), and the book in the world's Kiln data (kiln-rules' WorldData).
//
// Start: Kiln.Rules' first service tick (RulesStartup) reports the row and adds the tick; the zones are taken up at the
// first RuleZones call, or as soon as kiln.saves runs (another mod or service started it). Server side only. The event
// subscriptions are made when a zone first needs them: a world without rule zones subscribes to nothing.
namespace Kiln;

internal static class RuleZoneRuntime
{
    private const int RowEvery = 20;
    private const int ReconcileEvery = 24;           // about once a second: owners, exemptions, kiln.gameplay's zones
    private const int BasesEvery = 48;               // altar zones follow their base about every two seconds
    private const int StepEvery = 6;                 // about four times a second: who stands where (the glider)
    private const ulong RespawnHandledSteps = 24 * 20;  // a respawn's teleport moved by Kiln: its PlayerRespawnEvent within ~20 s
    internal const double ReviveDistance = 6;        // alive again within this of where they fell: revived, not respawned

    private static RuleZoneCore? _core;
    private static IDisposable? _tick;
    private static bool _dirty, _refusals, _respawns;
    private static ulong _step;
    private static (EntityId Player, uint Zone, ulong Step) _lastRefusal;
    private static readonly Dictionary<EntityId, WorldPosition> Deaths = new();
    private static readonly Dictionary<EntityId, ulong> Moved = new();

    /// <summary>The rules now (tests, the lab); null before the first use.</summary>
    internal static RuleZoneCore? Core => _core;

    /// <summary>Tests: the rules an API call gets, without a server world.</summary>
    internal static RuleZoneCore? CoreOverride;

    /// <summary>The calling mod of a change or a read (null: Kiln's own call); false for a late call: code of a mod that already
    /// unloaded with no mod on its thread (its own thread, a timer, an await; <see cref="ModContext.LateCall"/> logs it once),
    /// which the caller answers with nothing (ModUnloaded for a change, null for a read), never as Kiln. The retired instance itself
    /// (Kiln running its code as it unloads) passes: a zone and a class are kept with the world, and nothing else takes back
    /// what a mod's own clean-up takes back, so it acts as on 33.x (<see cref="MayChange"/>).</summary>
    internal static bool TryCaller(string api, out ModContext? mod) => ModContext.TryCallerOrRetired(api, out mod);

    /// <summary>The owner a zone or a class is kept under.</summary>
    internal static string IdOf(ModContext? mod) => mod?.Info.Id ?? RuleZoneCore.KilnOwner;

    /// <summary>False, logged once, for the retired <paramref name="mod"/> when a reload of it already runs or ran: the zones and
    /// classes of its id are that one's now. Ask after every check 33.x made.</summary>
    internal static bool MayChange(string api, ModContext? mod) =>
        mod is not { Alive: false } || !ModContext.Replaced(mod) || !ModContext.LateCall(api, mod);

    /// <summary>The answer to a late <see cref="RuleZones.Set"/> or <see cref="RuleZones.Remove"/>: nothing changed.</summary>
    internal static RuleZoneResult ModUnloaded(string key) => new(key, RuleZoneStatus.ModUnloaded, "the calling mod has unloaded");

    // ---- the API's side ----

    internal static bool Available()
    {
        Boot();
        Start();
        return Report().State == CapabilityState.Available;
    }

    /// <summary>The rules for an API call: tick thread, the row available, the zones taken up.</summary>
    internal static RuleZoneCore Require(string api)
    {
        Services.RequireTickThread(api);
        if (CoreOverride is { } test) return test;
        Boot();
        var row = Report();
        if (row.State != CapabilityState.Available)
            throw ServiceCaps.Unavailable(RuleZones.Capability, $"{api}: {row.Text}");
        Start();
        return _core ?? throw ServiceCaps.Unavailable(RuleZones.Capability, $"{api}: no server world runs here");
    }

    // ---- start ----

    /// <summary>Kiln.Rules' first service tick (RulesStartup), or the first RuleZones call: the row and the tick.</summary>
    internal static void Boot()
    {
        _tick ??= ServiceTick.Add("kiln rule zones", static (in TickInfo t) => OnTick(t.Step));
        Report();
    }

    // On the tick thread of a server world: the rules, the world's book, and what a world change needs.
    private static void Start()
    {
        if (_core is not null || !Game.IsTickThread || Side() != RuleZoneSide.Server) return;
        if (Report().State != CapabilityState.Available) return;
        _core = new RuleZoneCore(new GameSeam());
        Neutral(() =>
        {
            Events.On<ServerStoppingEvent>(_ => Closing(), EventPriority.Lowest);
            if (Players.Available)
            {
                Events.On<PlayerJoinedEvent>(_ => _dirty = true, EventPriority.Monitor);
                Events.On<PlayerLeftEvent>(_ => _dirty = true, EventPriority.Monitor);
            }
            Events.On<PermissionsChangedEvent>(_ => _dirty = true, EventPriority.Monitor);
        });
        _core.Sync();
        _dirty = true;
    }

    internal static RuleZoneSide Side()
    {
        try
        {
            if (Lifecycle.IsServerRunning) return RuleZoneSide.Server;
            return Client.IsRemote ? RuleZoneSide.Joined : RuleZoneSide.NoWorld;
        }
        catch (Exception e) when (e is InvalidOperationException or KilnUnavailableException or TypeLoadException or FileNotFoundException)
        {
            return RuleZoneSide.NoWorld;
        }
    }

    /// <summary>The row rules.zones now (reported when it changed).</summary>
    internal static RuleZoneRow Report()
    {
        var row = RuleZoneRows.Base(Side(), Capabilities.Get);
        ServiceCaps.Report(RuleZones.Capability, row.State, row.Reason, row.Text);
        return row;
    }

    private static void OnTick(ulong step)
    {
        _step = step;
        if (step % RowEvery == 3)
        {
            Report();
            AltarClassRuntime.Report();
            // kiln.saves runs (someone started it): the saved zones are taken up without a RuleZones call
            if (_core is null && ServiceEntityData.Store is not null) Start();
        }
        if (_core is null || Side() != RuleZoneSide.Server) return;
        try
        {
            if (_core.Zones.Count == 0)
            {
                if (step % RowEvery == 3) _core.Sync();  // a hosted world's book once the game loaded it
                if (!_dirty) return;
            }
            if (_dirty || step % ReconcileEvery == 0)
            {
                var bases = _dirty || step % BasesEvery == 0;
                _dirty = false;
                _core.Reconcile(PlayersNow(), bases);
                Subscribe();
            }
            else if (step % StepEvery == 0)
            {
                _core.Step(PlayersNow());
            }
        }
        catch (Exception e)
        {
            RulesRuntime.Log(LogLevel.Warn, $"rule zones: {e.GetType().Name}: {e.Message}");
        }
    }

    private static void Closing()
    {
        _core?.Clear();
        Deaths.Clear();
        Moved.Clear();
    }

    internal static IReadOnlyList<RulePlayer> PlayersNow()
    {
        if (!Players.Available) return [];
        var host = HostEntity();
        var list = new List<RulePlayer>();
        foreach (var p in Players.All)
            if (!p.Entity.IsNone) list.Add(new RulePlayer(p.Entity, p.SteamId, p.Position, !host.IsNone && p.Entity == host));
        return list;
    }

    internal static RulePlayer PlayerOf(EntityId entity)
    {
        foreach (var p in PlayersNow())
            if (p.Entity == entity) return p;
        return new RulePlayer(entity, 0, null, false);
    }

    private static EntityId HostEntity()
    {
        try
        {
            return Client.IsHosting ? Client.LocalPlayer : EntityId.None;
        }
        catch (Exception)
        {
            return EntityId.None;  // no kiln.client: a dedicated server
        }
    }

    // ---- refusals and respawns (subscribed when a zone first needs them) ----

    private static void Subscribe()
    {
        if (_core is null) return;
        if (!_refusals && _core.Wants(RuleZoneParts.Native))
        {
            _refusals = true;
            Neutral(SubscribeRefusals);
        }
        if (!_respawns && _core.Wants(ZoneRules.NoRespawn))
        {
            _respawns = true;
            Neutral(SubscribeRespawns);
        }
    }

    // kiln.gameplay's refusals come back as its events, already canceled and naming the zone; Kiln's own event follows
    // after every handler (Lowest: a handler that let the action through has the last word before it).
    private static void SubscribeRefusals()
    {
        Try("building", () => Events.On<BuildEvent>(static e =>
        {
            if (e.Outcome == BuildOutcome.DeniedByZone)
                Refused(e.DeniedByZone, e.Player, e.Kind == BuildKind.Terraform ? GameplayActions.Terraform
                    : e.IsPlacement ? GameplayActions.Build : GameplayActions.Break, e.Position, e.Step);
        }, EventPriority.Monitor));
        Try("loot", () => Events.On<LootEvent>(static e =>
        {
            if (e.Canceled && !e.Injected) Refused(e.DeniedByZone, e.Guest, GameplayActions.Loot, e.HostPosition, e.Step);
        }, EventPriority.Lowest, receiveCanceled: true));
        Try("crafting", () => Events.On<CraftEvent>(static e =>
        {
            if (e.Canceled && !e.Injected) Refused(e.DeniedByZone, e.Operator, GameplayActions.Craft, e.StationPosition, e.Step);
        }, EventPriority.Lowest, receiveCanceled: true));
        Try("item moves", () => Events.On<ContainerTransferEvent>(static e =>
        {
            if (e.Canceled && !e.Injected) Refused(e.DeniedByZone, e.Player, GameplayActions.Transfer, null, e.Step);
        }, EventPriority.Lowest, receiveCanceled: true));
        Try("container actions", () => Events.On<ContainerActionEvent>(static e =>
        {
            if (e.Canceled && !e.Injected) Refused(e.DeniedByZone, e.Player, GameplayActions.Transfer, null, e.Step);
        }, EventPriority.Lowest, receiveCanceled: true));
        Try("altar actions", () => Events.On<AltarActionEvent>(static e =>
        {
            if (e.Canceled && !e.Injected) Refused(e.DeniedByZone, e.Player, GameplayActions.Altar, e.Position, e.Step);
        }, EventPriority.Lowest, receiveCanceled: true));
    }

    private static void Refused(uint zone, EntityId player, GameplayActions action, WorldPosition? at, ulong step)
    {
        if (_core is null || zone == 0 || !player.IsPlayer) return;
        if (_lastRefusal == (player, zone, step)) return;  // one press, several events (a loot-all and its moves)
        _lastRefusal = (player, zone, step);
        _core.Refused(zone, player, action, at);
    }

    private static void SubscribeRespawns()
    {
        Try("teleports", () =>
        {
            Gameplay.Enable();
            return Events.On<TeleportEvent>(OnTeleport, EventPriority.Lowest);  // the destination as every handler left it
        });
        Try("deaths", () => Events.On<EntityDeathEvent>(static e =>
        {
            if (e.IsPlayer) Deaths[e.Victim] = e.Position;
        }, EventPriority.Monitor));
        Try("respawns", () => Events.On<PlayerRespawnEvent>(OnRespawned, EventPriority.Monitor));
    }

    // A dead player's teleport is their respawn: moved before the game reads it.
    private static void OnTeleport(TeleportEvent e)
    {
        if (_core is null || e.Canceled || !e.IsPlayer) return;
        if (!Combat.TryGetHealth(e.Entity, out var h) || !h.Dead) return;
        var target = e.Target;
        if (_core.Respawn(PlayerOf(e.Entity), target) is not { } r) return;
        Moved[e.Entity] = _step;
        if (r.To is { } to) e.Target = to;
        Events.Post(new RuleZoneRefusedEvent
        {
            Player = e.Entity, Zone = _core.Info(r.Zone), Rule = ZoneRules.NoRespawn, Action = GameplayActions.None, Position = target,
            MovedTo = r.To,
        });
    }

    // Alive again: a respawn Kiln moved already, a revive where they fell, or a respawn no teleport event showed (moved now).
    private static void OnRespawned(PlayerRespawnEvent e)
    {
        if (_core is null) return;
        var handled = Moved.Remove(e.Player, out var at) && _step - at <= RespawnHandledSteps;
        var fell = Deaths.Remove(e.Player, out var d) ? d : (WorldPosition?)null;
        if (handled || (fell is { } f && f.DistanceTo(e.Position) < ReviveDistance)) return;
        var p = PlayerOf(e.Player);
        if (_core.Respawn(p, e.Position) is not { } r)
        {
            _core.Respawned(p, e.Position);
            return;
        }
        WorldPosition? moved = null;
        if (r.To is { } to && Teleport.Available)
        {
            Neutral(() => _ = Teleport.To(e.Player, to));
            moved = to;
        }
        Events.Post(new RuleZoneRefusedEvent
        {
            Player = e.Player, Zone = _core.Info(r.Zone), Rule = ZoneRules.NoRespawn, Action = GameplayActions.None, Position = e.Position,
            MovedTo = moved,
        });
    }

    private static void Try(string what, Func<EventSubscription> subscribe)
    {
        try
        {
            subscribe();
        }
        catch (KilnUnavailableException e)
        {
            RulesRuntime.Log(LogLevel.Warn, $"rule zones: the {what} events are off here ({e.Message}): their refusals come without Kiln's event");
        }
    }

    /// <summary>Runs <paramref name="action"/> as Kiln, not as the mod whose call got here: what it registers (a zone, a
    /// rule set, a subscription) is the service's and outlives that mod.</summary>
    internal static void Neutral(Action action)
    {
        var outer = ModAttribution.Capture();
        outer.SwitchTo(null);
        try
        {
            action();
        }
        finally
        {
            outer.Restore();
        }
    }

    // ---- the game ----

    /// <summary>Whether Kiln.Permissions exempts <paramref name="player"/>: an admin, the permission node, or one of the
    /// groups (their own, their server user group's, inherited).</summary>
    internal static bool ExemptByPermissions(RulePlayer player, RuleExemptions exempt)
    {
        try
        {
            var subject = Players.Find(player.Entity) is { } p ? PermissionSubject.ForPlayer(p) : PermissionSubject.ForSteamId(player.SteamId);
            if (exempt.Admins && Permissions.IsAdmin(subject)) return true;
            if (exempt.Permission is { } node && Permissions.Has(subject, node)) return true;
            if (exempt.Groups.Count == 0) return false;
            var groups = Permissions.GroupsOf(subject);
            return exempt.Groups.Any(g => groups.Contains(g, StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException or FileNotFoundException or TypeLoadException)
        {
            return false;  // no Kiln.Permissions: nobody exempt but the host and the listed SteamIDs
        }
    }

    private static ModContext? _dataOwner;

    // The book is Kiln.Rules' own data in the world's sidecar (as NoClip's return book), whichever mod's call led here.
    private static ModContext DataOwner => _dataOwner ??= HostAccess.CreateContext(
        new ModInfo("kiln-rules", "Kiln rules", "1.0.0", Path.Combine(KilnDir(), "host")), 0, Path.Combine(KilnDir(), "data", "kiln-rules"));

    private static string KilnDir()
    {
        var host = Path.GetDirectoryName(typeof(RuleZoneRuntime).Assembly.Location) ?? ".";
        return Path.GetDirectoryName(host) ?? host;
    }

    private sealed class GameSeam : IRuleZoneGame
    {
        private readonly Dictionary<uint, ZoneHandle> _handles = new();
        private readonly Dictionary<EntityId, RuleSet> _gliders = new();
        private bool _bookWarned;

        public Capability Row(string name) => Capabilities.Get(name);

        public bool ModLoaded(string owner) => Mods.IsLoaded(owner);

        public IReadOnlyList<PlayerBase>? Bases()
        {
            if (!Capabilities.Is(RuleZoneParts.BasesRow)) return null;
            try
            {
                return Build.Bases;
            }
            catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
            {
                return null;
            }
        }

        public IReadOnlyList<RulePlayer> Players() => PlayersNow();

        public bool Exempt(RulePlayer player, RuleExemptions exempt) => ExemptByPermissions(player, exempt);

        public RuleZoneBook? Book(bool create)
        {
            if (!Saves.WorldDataReady) return null;
            var outer = ModAttribution.Capture();
            outer.SwitchTo(DataOwner);
            try
            {
                if (create) return WorldData.Get<RuleZoneBook>(RuleZoneCore.BookKey);
                return WorldData.TryGet<RuleZoneBook>(RuleZoneCore.BookKey, out var b) ? b : null;
            }
            catch (InvalidDataException e)
            {
                if (!_bookWarned) RulesRuntime.Log(LogLevel.Warn, $"rule zones: the world's book does not read ({e.Message}); it is kept as it is and zones live for this session only");
                _bookWarned = true;
                return null;
            }
            finally
            {
                outer.Restore();
            }
        }

        public uint Protect(ProtectionZone zone)
        {
            ZoneHandle? h = null;
            Neutral(() => h = Gameplay.Protect(zone));
            _handles[h!.Id] = h;
            return h.Id;
        }

        public void Update(uint id, ProtectionZone zone)
        {
            if (_handles.TryGetValue(id, out var h)) Neutral(() => h.Update(zone));
        }

        public void Unprotect(uint id)
        {
            if (_handles.Remove(id, out var h)) h.Dispose();
        }

        public void NoGlider(EntityId player, string? zone)
        {
            if (zone is null)
            {
                if (_gliders.Remove(player, out var s)) s.Dispose();
                return;
            }
            if (_gliders.ContainsKey(player)) return;
            RuleSet? set = null;
            Neutral(() => set = Rules.Apply(player, new PlayerRules { NoGlider = true }, label: $"rule zone {zone}"));
            _gliders[player] = set!;
        }

        public void Post(KilnEvent ev) => Events.Post(ev);

        public void Log(LogLevel level, string text) => RulesRuntime.Log(level, $"rule zones: {text}");
    }
}
