// SPDX-License-Identifier: MIT
// Loot chests in the game (LootChests.cs, the rules in LootChestCore.cs): the records in kiln.saves' entity data (scope
// kiln:lootchests, strict identity: a record is matched to one chest at its template and place, never to a look-alike),
// fills and payments through kiln.items' transactions polled on the tick thread (TryGetResult, as ContainerRuntime does),
// the lock as a kiln.gameplay object protection (the game refuses the press natively; the refusal comes back as a canceled
// InteractEvent or LootEvent naming the protection), and the hint through Notices (game chat for a game without Kiln).
//
// Start: Kiln.Blocks' first service tick (LootChestsStartup) watches for kiln.saves; the records are taken up as soon as
// kiln.saves runs, which the first LootChests call starts when nothing else has. Server side only.
namespace Kiln;

/// <summary>Where the game runs for loot chests.</summary>
internal enum LootChestSide
{
    /// <summary>No server world runs in this process (yet): a server starting, a game at its menu.</summary>
    NoWorld,
    /// <summary>A server world runs here (a dedicated server, or a game that hosts).</summary>
    Server,
    /// <summary>A game joined to another's server.</summary>
    Joined,
}

/// <summary>A capability row as reported.</summary>
internal readonly record struct LootChestRow(CapabilityState State, CapabilityReason Reason, string Text);

/// <summary>The rows world.loot_chests and world.loot_chests.locks, from their inputs (sigdb/capabilities/blocks.json).</summary>
internal static class LootChestRows
{
    /// <summary>world.loot_chests rests on these rows: kiln.items gives and takes (and Kiln sees what it committed before
    /// the save), kiln.saves keeps the record with the chest, kiln.spawn knows the chest by its template and place.</summary>
    internal static readonly string[] Inputs = ["kiln.items", "items.result_peek", "kiln.saves", "kiln.spawn"];

    /// <summary>world.loot_chests.locks adds these: the object protection that holds the chest shut, and the interaction
    /// events that bring a refused press back to Kiln.</summary>
    internal static readonly string[] LockInputs = ["gameplay.objects", "gameplay.intercept"];

    /// <summary>The row of <see cref="LootChests.Capability"/>. <paramref name="staging"/>: kiln.saves restages Kiln's data
    /// after a save's last step (null: not known yet, kiln.saves has not started).</summary>
    internal static LootChestRow Base(LootChestSide side, bool? staging, Func<string, Capability> row)
    {
        if (side == LootChestSide.Joined)
            return new(CapabilityState.Unavailable, CapabilityReason.WrongSide, "loot chests are kept by the server: a game joined to a server has none of its own");
        if (Off(Inputs, row) is { } off) return off;
        if (staging == false)
            return new(CapabilityState.Unavailable, CapabilityReason.ServiceOlder,
                "this kiln.saves cannot stage Kiln's data after a save's last step (update Kiln): a fill or a payment could reach the save without its record");
        if (side == LootChestSide.NoWorld) return new(CapabilityState.Pending, CapabilityReason.Session, "no server world runs here yet");
        return new(CapabilityState.Available, CapabilityReason.None, "");
    }

    /// <summary>The row of <see cref="LootChests.LocksCapability"/>, on top of <paramref name="loot"/>.</summary>
    internal static LootChestRow Locks(LootChestRow loot, Func<string, Capability> row)
    {
        if (loot.State != CapabilityState.Available) return loot with { Text = $"needs {LootChests.Capability}: {loot.Text}" };
        return Off(LockInputs, row) ?? loot;
    }

    private static LootChestRow? Off(string[] names, Func<string, Capability> row)
    {
        foreach (var name in names)
        {
            var c = row(name);
            if (c.State == CapabilityState.Available) continue;
            var why = string.IsNullOrEmpty(c.ReasonText) ? "" : $" ({c.ReasonText})";
            return c.State == CapabilityState.Pending
                ? new(CapabilityState.Pending, CapabilityReason.Session, $"waits for {name}{why}")
                : new(CapabilityState.Unavailable, CapabilityReason.ServiceMissing, $"needs {name}{why}");
        }
        return null;
    }
}

/// <summary>Kiln.Blocks' start: loot chests' tick and their entity-data scope, from the first service tick (so that a saved
/// policy is taken up as soon as kiln.saves runs, whichever mod started it).</summary>
internal static class LootChestsStartup
{
    static LootChestsStartup() => LootChestRuntime.Boot();
}

internal static class LootChestRuntime
{
    // about once a second: records still there, protections, fills
    private const int CheckEvery = 20;

    private static LootChestCore? _core;
    private static IDisposable? _tick;
    private static EventSubscription? _interact, _loot;
    private static bool _registered, _subscribeWarned;
    private static LootChestRow? _reportedLoot, _reportedLocks;
    private static (uint Host, uint Guest, ulong Step) _lastPress;

    /// <summary>The rules now (tests, the lab); null before the first use or kiln.saves.</summary>
    internal static LootChestCore? Core => _core;

    // ---- the API's side ----

    internal static bool Available()
    {
        Start();
        return Report().Loot.State == CapabilityState.Available;
    }

    internal static bool LocksAvailable()
    {
        Start();
        return Report().Locks.State == CapabilityState.Available;
    }

    /// <summary>The rules for an API call: tick thread, the capability on, kiln.saves running.</summary>
    internal static LootChestCore Require(string api)
    {
        Services.RequireTickThread(api);
        Start();
        var (loot, _) = Report();
        if (loot.State != CapabilityState.Available || _core is null)
            throw ServiceCaps.Unavailable(LootChests.Capability, $"{api}: {(loot.Text.Length > 0 ? loot.Text : "kiln.saves is not running")}");
        return _core;
    }

    // ---- start ----

    /// <summary>Kiln.Blocks' first service tick (LootChestsStartup), or the first LootChests call.</summary>
    internal static void Boot()
    {
        ServiceEntityData.UseStrict(LootChestCore.Scope);  // before kiln.saves' first pump takes up the records
        _tick ??= BlocksBridge.AddTick("kiln blocks loot chests", OnTick);
    }

    // The first LootChests call on the tick thread: kiln.saves is started when nothing has (the records must be found again
    // after a restart). Taking up the records sets protections: never from another thread (Available there only reads).
    private static void Start()
    {
        Boot();
        if (!_registered && Game.IsTickThread && Side() != LootChestSide.Joined) Register(ServiceEntityData.Ensure());
    }

    private static void Register(ServiceEntityData.IStore? store)
    {
        if (_registered || store is null) return;
        _registered = true;
        _core ??= new LootChestCore(new GameWorld(), new SavedStore());
        ServiceEntityData.Register(LootChestCore.Scope, Consumer());
        JournalStates.OnRemoval(LootChestHistory.Removing);  // a removed chest's policy, for undo (since 0.2.0-dev.32.18)
    }

    private static ServiceEntityData.Consumer Consumer() => new()
    {
        Loaded = static (chest, values) =>
        {
            if (values.TryGetValue(LootChestCore.Key, out var json)) Neutral(() => _core?.Loaded(chest, json));
        },
        Staging = static () => _core?.Staging(),
        WorldChanged = static () => _core?.WorldChanged(),
    };

    private static LootChestSide Side()
    {
        try
        {
            if (Lifecycle.IsServerRunning) return LootChestSide.Server;
            return Client.IsRemote ? LootChestSide.Joined : LootChestSide.NoWorld;
        }
        catch (Exception e) when (e is InvalidOperationException or KilnUnavailableException or TypeLoadException or FileNotFoundException)
        {
            return LootChestSide.NoWorld;
        }
    }

    private static void OnTick(ulong step)
    {
        var check = step % CheckEvery == 7;
        if (check)
        {
            if (!_registered && ServiceEntityData.Store is { } store) Register(store);
            Report();
        }
        if (_core is null || Side() != LootChestSide.Server || !Capabilities.Is(LootChests.Capability)) return;
        if (check && _core.Locks) Subscribe();
        using (check ? ServiceEntityData.Store?.BeginHoldBatch(LootChestCore.Scope) : null)
            _core.Tick(check);
    }

    // ---- rows ----

    /// <summary>Kiln.Blocks' rows (BlocksRows), a use, and every check: reported when they change.</summary>
    internal static (LootChestRow Loot, LootChestRow Locks) Report()
    {
        bool? staging = null;
        if (ServiceEntityData.Store is not null)
        {
            try { staging = Saves.SnapshotStagingAvailable; }
            catch (Exception e) when (e is InvalidOperationException or KilnUnavailableException) { staging = false; }
        }
        var loot = LootChestRows.Base(Side(), staging, Capabilities.Get);
        var locks = LootChestRows.Locks(loot, Capabilities.Get);
        if (_reportedLoot != loot)
        {
            ServiceCaps.Report(LootChests.Capability, loot.State, loot.Reason, loot.Text);
            _reportedLoot = loot;
        }
        if (_reportedLocks != locks)
        {
            ServiceCaps.Report(LootChests.LocksCapability, locks.State, locks.Reason, locks.Text);
            _reportedLocks = locks;
        }
        return (loot, locks);
    }

    /// <summary>BlocksRows' refresh (a registry reset forgets the rows): report them again.</summary>
    internal static void ReportRows()
    {
        _reportedLoot = _reportedLocks = null;
        Report();
    }

    // ---- presses ----

    // From the service's own tick and context, so that the subscriptions are the service's (no mod's unload ends them).
    private static void Subscribe()
    {
        if (_interact is not null && _loot is not null) return;
        Neutral(() =>
        {
            try
            {
                Gameplay.Enable();
                _interact ??= Events.On<InteractEvent>(static e => Pressed(e.Host, e.Guest, e.DeniedByObject, e.Step, e.Canceled, e.Injected),
                    EventPriority.Lowest, receiveCanceled: true);
            }
            catch (KilnUnavailableException e)
            {
                if (!_subscribeWarned) BlocksBridge.Log(LogLevel.Warn, $"loot chests: the interaction events are off here ({e.Message}): a locked chest refuses every press and takes no payment");
                _subscribeWarned = true;
                return;
            }
            try
            {
                _loot ??= Events.On<LootEvent>(static e => Pressed(e.Host, e.Guest, e.DeniedByObject, e.Step, e.Canceled, e.Injected),
                    EventPriority.Lowest, receiveCanceled: true);
            }
            catch (KilnUnavailableException)
            {
                // a loot-all on a locked chest is still refused (the protection); it only takes no payment
                _loot = null;
            }
        });
    }

    // A press on a protected object, after every other handler (Lowest): still refused by a protection (no handler let it
    // through), by a player, sent by the game. The interaction and the loot-all of one press come as one.
    private static void Pressed(EntityId host, EntityId guest, uint deniedBy, ulong step, bool canceled, bool injected)
    {
        if (_core is null || !canceled || injected || deniedBy == 0 || !guest.IsPlayer) return;
        if (_lastPress == (host.Value, guest.Value, step)) return;
        _lastPress = (host.Value, guest.Value, step);
        _core.Press(host, guest, deniedBy);
    }

    /// <summary>Runs <paramref name="action"/> as Kiln, not as the mod whose call got here: what it registers (a protection,
    /// a subscription) is the service's and outlives that mod.</summary>
    private static void Neutral(Action action)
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

    // ---- tests ----

    /// <summary>Tests: the rules over <paramref name="world"/> and kiln.saves' store as the test set it
    /// (<see cref="ServiceEntityData.Store"/>), registered with it as the game's are.</summary>
    internal static LootChestCore StartForTests(ILootChestWorld world, Random? random = null)
    {
        ResetForTests();
        ServiceEntityData.UseStrict(LootChestCore.Scope);
        _core = new LootChestCore(world, new SavedStore(), random);
        _registered = true;
        ServiceEntityData.Register(LootChestCore.Scope, Consumer());
        JournalStates.OnRemoval(LootChestHistory.Removing);
        return _core;
    }

    internal static void ResetForTests()
    {
        _core = null;
        _registered = false;
        _reportedLoot = _reportedLocks = null;
        _lastPress = default;
    }

    // ---- the game ----

    /// <summary>kiln.saves' entity data under <see cref="LootChestCore.Scope"/>.</summary>
    internal sealed class SavedStore : ILootChestStore
    {
        public bool Set(EntityId chest, string? json) =>
            ServiceEntityData.Store is { } s && s.Set(chest, LootChestCore.Scope, LootChestCore.Key, json);

        public string? Get(EntityId chest) => ServiceEntityData.Store?.Get(chest, LootChestCore.Scope, LootChestCore.Key);

        public bool Holds(EntityId chest) => ServiceEntityData.Store?.Holds(chest, LootChestCore.Scope, LootChestCore.Key) == true;

        public IReadOnlyList<EntityId> Entities() => ServiceEntityData.Store?.Entities(LootChestCore.Scope) ?? [];

        public int Waiting => ServiceEntityData.Store?.Replays(LootChestCore.Scope, LootChestCore.Key).Count(r => r.Entity.IsNone) ?? 0;
    }

    private sealed class GameWorld : ILootChestWorld
    {
        private readonly Dictionary<uint, ObjectProtectionHandle> _protections = new();

        public long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        public bool OwnerLoaded(string mod) => mod.Length == 0 || (Mods.Get(mod)?.Info is { } info && ModContext.FindLive(info) is not null);

        public LootChestProbe Probe(EntityId chest)
        {
            try
            {
                if (!Spawn.Exists(chest)) return LootChestProbe.NotAChest($"no entity {chest} in the world now");
                if (Items.Read(chest) is not { } inv) return LootChestProbe.NotAChest("it has no inventory");
                if (inv.IsPlayer || inv.IsNpc) return LootChestProbe.NotAChest("a player's or a villager's inventory is no chest");
                return new LootChestProbe(true, inv.Initialized && inv.AvailableSlots > 0, inv.UsedSlots == 0);
            }
            catch (Exception e) when (e is InvalidOperationException or KilnUnavailableException or NotSupportedException)
            {
                return LootChestProbe.NotAChest($"its inventory cannot be read now ({e.Message})");
            }
        }

        public bool Exists(EntityId chest)
        {
            try { return Spawn.Exists(chest); }
            catch (Exception e) when (e is InvalidOperationException or KilnUnavailableException or NotSupportedException) { return false; }
        }

        public string ChestName(EntityId chest) => Spawn.Inspect(chest)?.DisplayName ?? "";

        public bool ItemKnown(ItemId item) => Items.Get(item) is not null;

        public string ItemName(ItemId item) => Items.Get(item)?.DisplayName ?? $"item {item}";

        public int Count(EntityId player, ItemId item) => Items.Read(player)?.Count(item) ?? 0;

        public ulong SteamOf(EntityId player) => Players.Find(player)?.SteamId ?? 0;

        public Task<ItemsResult> Take(EntityId player, ItemId item, int count) => Items.Take(player, item, count);

        public Task<ItemsResult> Give(EntityId chest, LootChestRecord.StackData stack)
        {
            Gear? gear = stack.Gear && (stack.Level > 0 || stack.Rarity >= 0)
                ? new Gear(stack.Level > 0 ? stack.Level : null, stack.Rarity >= 0 ? (ItemRarity)stack.Rarity : null)
                : null;
            return Items.Give(chest, new ItemId(stack.Item), stack.Count, gear);
        }

        public bool TryResult(Task<ItemsResult> transaction, out ItemsResult result)
        {
            if (Items.TryGetResult(transaction, out var r))
            {
                result = r;
                return true;
            }
            result = null!;
            return false;
        }

        public IReadOnlyList<LootChestRolled>? Roll(LootChestRecord.PolicyData policy, Random random, out string? why) =>
            LootChestRolls.Roll(policy, random, LootTableRegistry.Find, Items.Get, Items.Lookup, out why);

        public uint Protect(EntityId chest)
        {
            var deny = GameplayActions.Interact | GameplayActions.Loot | GameplayActions.Transfer;
            if (Capabilities.Is("gameplay.build_hooks")) deny |= GameplayActions.Break;  // no dismantling it for what it holds
            ObjectProtectionHandle? h = null;
            try
            {
                Neutral(() => h = Gameplay.ProtectObject(new ProtectedObject { Entity = chest, Deny = deny, AllowAdmins = false, Name = "loot chest lock" }));
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or KilnUnavailableException)
            {
                BlocksBridge.Log(LogLevel.Warn, $"loot chests: chest {chest}: its lock cannot be held ({e.Message})");
                return 0;
            }
            _protections[h!.Id] = h;
            Subscribe();  // the first press on it already pays
            return h.Id;
        }

        public void Unprotect(uint protection)
        {
            if (_protections.Remove(protection, out var h)) h.Dispose();
        }

        public bool Holding(uint protection) => _protections.TryGetValue(protection, out var h) && h.Active;

        public void Tell(EntityId player, string text, bool ok)
        {
            try
            {
                if (Capabilities.Is(Notices.Capability))
                {
                    Notices.Show(player, text, ok ? ToastKind.Success : ToastKind.Warning, 4);
                    return;
                }
                Chat.Tell(player, text);
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or KilnUnavailableException)
            {
                BlocksBridge.Log(LogLevel.Info, $"loot chests: player {player} was not told \"{text}\" ({e.Message})");
            }
        }

        public void Post(KilnEvent e) => Events.Post(e);

        public void Log(LogLevel level, string text) => BlocksBridge.Log(level, text);
    }
}
