// SPDX-License-Identifier: MIT
// Kiln.Taming in a game: the attempt engine (TamingEngine) over the running world (owners from kiln.players, targets from
// kiln.creatures and the game's own taming, NativeTaming), its costs through kiln.item_costs (ItemCosts) and its tames
// bound to Kiln.Pets records (PetsTamingBinder). Kiln translates a target's template to its creatures registry id here and
// nowhere else; a mod names creatures only by those ids.
namespace Kiln;

/// <summary>Creatures registry ids of a template (docs/kiln/modding/registries/creatures.md): <c>game:&lt;name in lower
/// case&gt;</c>, <c>game:&lt;name&gt;~&lt;first 8 hex digits&gt;</c> for a name two templates share, <c>game:template_&lt;8
/// hex&gt;</c> for a template with no name.</summary>
internal static class TamingCreatureIds
{
    internal static string IdOf(Guid template, string? name, IEnumerable<(Guid Template, string Name)> all)
    {
        var hex = template.ToString("N")[..8];
        if (string.IsNullOrEmpty(name)) return $"game:template_{hex}";
        var shared = all.Count(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)) > 1;
        return shared ? $"game:{name.ToLowerInvariant()}~{hex}" : $"game:{name.ToLowerInvariant()}";
    }
}

/// <summary>The engine's world in a game.</summary>
internal sealed class GameTamingWorld : ITamingWorld
{
    private static double _seconds;

    public ulong WorldEpoch => Lifecycle.IsServerRunning ? (ulong)Lifecycle.ServerSession : 0;

    /// <summary>Seconds of the game's own 60 Hz world clock, as Kiln.Pets and kiln.creature_control count them: a step adds
    /// what the game's clock advanced in it (2 to 4 of its ticks on a dedicated server, which steps 15 to 25 times a
    /// second, never 60). A paused world's clock stands still. One clock for every GameTamingWorld; it holds between
    /// steps.</summary>
    public double Now => Volatile.Read(ref _seconds);

    /// <summary>The same clock, for NativeTaming's attribution window.</summary>
    internal static double Clock => Volatile.Read(ref _seconds);

    /// <summary>Kiln.Taming's service tick, before the engine's (tick thread).</summary>
    internal static void Advance(in TickInfo tick) => Volatile.Write(ref _seconds, _seconds + tick.ClockDelta / 60.0);

    public TamingOwner? Owner(PlayerRef player, out string? reason)
    {
        reason = null;
        Player? p = null;
        try { p = Named(player); }
        catch (NotSupportedException) { /* no kiln.players */ }
        if (p is not { InGame: true })
        {
            reason = "OwnerOffline: the player is not in game";
            return null;
        }
        EntityRef entity;
        try { entity = EntityRef.Of(p.Entity); }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException) { entity = new EntityRef(p.Entity, 0); }
        if (entity.IsNone) entity = new EntityRef(p.Entity, 0);
        return new TamingOwner(new PlayerRef(p.SteamId, p.CharacterId, entity), entity, ((ulong)p.Handle << 32) ^ p.JoinedStep, p.Position ?? default);
    }

    /// <summary>The player <paramref name="player"/> names, now (null: not in game).</summary>
    internal static Player? Named(PlayerRef player) => NamedPlayer(player, Players.Find, Players.FindPerson, SerialOf, p => p.CharacterId);

    private static ulong SerialOf(Player p)
    {
        try { return EntityRef.Of(p.Entity).Serial; }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or KilnUnavailableException) { return 0; }
    }

    /// <summary>The player a ref names: the one in its session entity's slot while that is the same session (its serial)
    /// or, for a ref without one, the same person; else the person wherever they are. Never whoever has the slot now: a
    /// kept ref of a player who left would act for the next player in the slot (they would pay, their character get the pet).</summary>
    internal static Player? NamedPlayer(PlayerRef player, Func<EntityId, Player?> bySlot, Func<PlayerRef, Player?> byPerson,
        Func<Player, ulong> serialOf, Func<Player, Guid> characterOf)
    {
        var knowsPerson = player.SteamId != 0 || player.HasCharacter;
        if (!player.Entity.IsNone && bySlot(player.Entity.Id) is { InGame: true } p)
        {
            // Entity serials belong to one world. A later world can reuse one for a different person.
            var samePerson = !knowsPerson || (player.SteamId != 0 && p.SteamId != 0
                ? player.SteamId == p.SteamId : player.HasCharacter && characterOf(p) == player.CharacterId);
            if (samePerson && (!player.Entity.HasSerial || serialOf(p) == player.Entity.Serial)) return p;
        }
        return knowsPerson && byPerson(player with { Entity = EntityRef.None }) is { InGame: true } found ? found : null;
    }

    public TamingOwner? Returned(PlayerRef person)
    {
        if (person.SteamId == 0 && !person.HasCharacter) return null;
        Player? p = null;
        try { p = Players.FindPerson(person with { Entity = EntityRef.None }); }
        catch (Exception e) when (e is NotSupportedException or KilnUnavailableException) { /* no kiln.players */ }
        if (p is not { InGame: true }) return null;
        PlayerRef now;
        try { now = PlayerRef.Of(p.Entity); }
        catch (Exception e) when (e is NotSupportedException or KilnUnavailableException) { return null; }
        // the same person, and the same character when the attempt knew it (a refund never goes to another character)
        if (!now.IsSamePerson(person) || person.HasCharacter && now.CharacterId != person.CharacterId) return null;
        EntityRef entity;
        try { entity = EntityRef.Of(p.Entity); }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException) { entity = new EntityRef(p.Entity, 0); }
        return new TamingOwner(now, entity, ((ulong)p.Handle << 32) ^ p.JoinedStep, p.Position ?? default);
    }

    public TamingTarget? Target(EntityRef target)
    {
        try
        {
            if (target.IsNone || !target.IsAlive) return null;
            var info = Creatures.Available ? Creatures.Of(target.Id).Inspect() : null;
            if (info is null || World.Position(target.Id) is not { } at) return null;
            var dead = info.Dead || info.State == EnemyState.Dead || info.HealthMax > 0 && info.Health <= 0;
            var health = info.HealthMax > 0 ? Math.Clamp((double)info.Health / info.HealthMax, 0, 1) : 1;
            var key = TamingCreatureIds.IdOf(info.Template, info.TemplateName, Creatures.Templates.Select(t => (t.Id, t.Name)));
            var native = NativeTamingRuntime.Available() ? NativeTamingRuntime.Read(target.Id) : null;
            return new TamingTarget(true, dead, at, health, key, native?.Progress ?? 0, native is { Tameable: true, Phase: not NativeTamingPhase.Tamed })
            {
                Template = info.Template, DisplayName = info.DisplayName, DisplayNameSource = info.DisplayNameSource,
            };
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }
}

/// <summary>The engine's costs in a game: kiln.item_costs, submitted as Kiln's own (the engine consumes every receipt
/// itself, so a cost settles even when the mod whose request it pays unloads meanwhile; its events still name that mod).</summary>
internal sealed class GameTamingCosts : ITamingCosts
{
    public Task<CostReceipt> Take(ItemSelection selection, int count, Guid requestId) => ItemCosts.AsService(() => ItemCosts.Take(selection, count, requestId));
    public Task<CostReceipt> Wear(ItemSelection selection, int wear, Guid requestId, bool allowBreak) =>
        ItemCosts.AsService(() => ItemCosts.Wear(selection, wear, requestId, allowBreak));
    public Task<CostReceipt> Refund(CostReceipt paid, Guid requestId) => ItemCosts.AsService(() => ItemCosts.Refund(paid, requestId));
    public Task<CostReceipt> RefundTo(CostReceipt paid, EntityRef holder, Guid requestId)
    {
        // a receipt of an earlier world session (the Gate's store gave it back after a restart): no ledger of this process
        // knows it, so a stack is given back as new items; a gear cost has no way back (NothingToRefund, reported)
        if (paid.WorldEpoch == 0 && paid.Committed && paid.NativeTicket == 0)
        {
            if (paid.Kind != CostKind.StackTake || paid.Taken <= 0)
                return Task.FromResult(new CostReceipt(paid.Item, paid.Taken, 0, false)
                {
                    RequestId = requestId, Kind = CostKind.GearRestore, RefundOf = paid.RequestId, Refusal = CostRefusal.NothingToRefund,
                    Reason = "a gear cost of an earlier world session cannot be given back after a restart",
                });
            return GiveBack(paid, holder, requestId);
        }
        return ItemCosts.AsService(() => ItemCosts.Refund(paid, requestId, holder));
    }

    private static async Task<CostReceipt> GiveBack(CostReceipt paid, EntityRef holder, Guid requestId)
    {
        var r = await Items.Give(holder.Id, paid.Item, paid.Taken);
        return new CostReceipt(paid.Item, paid.Taken, r.Ok ? paid.Taken : 0, r.Ok)
        {
            RequestId = requestId, Kind = CostKind.StackRefund, RefundOf = paid.RequestId,
            Refusal = r.Ok ? default : CostRefusal.NoRoom, Reason = r.Ok ? "" : "the items could not be given: " + r.Reason,
        };
    }
    public IReadOnlyList<InventorySlot> Slots(EntityRef owner) => Items.Read(owner.Id)?.Slots ?? [];
}

/// <summary>The one engine of the running process, its tick and the mods' definitions.</summary>
internal static class TamingRuntime
{
    private static TamingEngine? _engine;
    // the loaded instances whose unload removes their definitions (instances, not ids: a late call of an unloaded
    // instance must neither take a reload's watch nor leave its id watched for good)
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);

    internal static TamingEngine Engine
    {
        get
        {
            if (_engine is not null) return _engine;
            var world = new GameTamingWorld();
            var e = new TamingEngine(world, new GameTamingCosts(), GateStore(world));
            e.Binder = new PetsTamingBinder();
            // each attempt's steps go to the Gate's petState (taming.progress, taming.steps) as it starts, steps and ends
            var tell = e.Tell;
            e.Tell = ev =>
            {
                if (ev is TamingChangedEvent c) TamingGate.Attempt(c);
                tell(ev);
            };
            e.Warn = m => Backend.Current.Log(0, LogLevel.Warn, m);
            e.ResolveCreature = id => PetCreatures.Resolve(id, out _)?.Template;
            // Taming.Definition reads on any thread: the first engine made is the one (never two)
            return Interlocked.CompareExchange(ref _engine, e, null) ?? e;
        }
        set => _engine = value;
    }

    // the mods' contexts (a held refund's list is written under its taming mod's owner)
    private static readonly Dictionary<string, ModContext> Contexts = new(StringComparer.Ordinal);

    // held refunds through the Gate save (petState taming.heldRefunds, one list per taming mod; the Gate saves it with the world)
    private static TamingGateStore GateStore(GameTamingWorld world) => new()
    {
        Now = () => world.Now,
        Epoch = () => world.WorldEpoch,
        Mods = () => Current?.DefinitionMods ?? [],
        Read = mod => TamingGate.Read(mod),
        Saved = mod => TamingGate.Saved(mod),
        Write = (mod, json) => Contexts.TryGetValue(mod, out var ctx) && TamingGate.Write(ctx, mod, json),
    };

    /// <summary>The engine if one was made (never makes one).</summary>
    internal static TamingEngine? Current => Volatile.Read(ref _engine);

    /// <summary>A mod's definition; its definitions go when it unloads (their running attempts fail DefinitionGone).</summary>
    internal static TamingDefinitionResult Define(TamingDefinition d, string mod, ModContext? ctx)
    {
        if (ctx is not null && ctx.Info.Id != mod) ctx = null;
        if (ctx is not null && !Watch(ctx, mod)) return new TamingDefinitionResult(false, "DefinitionGone: the mod has unloaded", null);
        var r = Engine.Define(d, mod);
        if (ctx is null) return r;
        Contexts[TamingGateStore.ModOf(d.Id)] = ctx;
        // it unloaded meanwhile (its unload's removal may have run before the definition was in): nothing of it stays
        if (ctx.Gone)
        {
            _engine?.RemoveMod(mod);
            return new TamingDefinitionResult(false, "DefinitionGone: the mod has unloaded", null);
        }
        return r;
    }

    // The instance's unload removes its mod's definitions. False when it is gone (check and subscription under the lock).
    private static bool Watch(ModContext ctx, string mod)
    {
        lock (Watched)
        {
            if (Watched.Contains(ctx)) return true;
            if (!ctx.TryOnRetiring(() =>
                {
                    lock (Watched) Watched.Remove(ctx);
                    _engine?.RemoveMod(mod);
                }))
                return false;
            Watched.Add(ctx);
            return true;
        }
    }

    /// <summary>The service tick (every step).</summary>
    internal static void Tick(ulong step)
    {
        if (_engine is { } e && Lifecycle.IsServerRunning)
        {
            e.Tick();
            if (step % 5 == 0) Publish(e);
        }
        else if (step % 25 == 8 && Network.Available && Network.Server is not { State: NetPeerState.Ready }) TamingClient.Disconnected();
        NativeTamingRuntime.Tick(step);
    }

    /// <summary>The owners' views of their attempts (channel kiln:taming).</summary>
    internal static TamingViewPublisher Publisher { get; } = new();

    private static void Publish(TamingEngine e)
    {
        if (TamingClient.Channel is not { } channel || !Network.Available) return;
        var online = new List<(PlayerRef, ulong)>();
        try
        {
            foreach (var p in Players.All)
                if (p.InGame && !p.Entity.IsNone) online.Add((PlayerRef.Of(p.Entity), ((ulong)p.Handle << 32) ^ p.JoinedStep));
        }
        catch (Exception x) when (x is NotSupportedException or KilnUnavailableException) { return; }
        // a game without Kiln, or without kiln:taming, never takes a view: none is built for it
        Publisher.Step(online, e.ViewsOf, e.WorldEpoch, GameTamingWorld.Clock,
            (owner, bytes) => Network.PeerOf(owner.Entity.Id) is { State: NetPeerState.Ready } peer && channel.SendRaw(peer, TamingViewCodec.ViewMessage, bytes),
            owner => Network.PeerOf(owner.Entity.Id) is { State: NetPeerState.Ready } peer && peer.HasChannel(channel.Name),
            // the view's version each owner's game reads (its hello's kiln.taming.view; none: v1, beta 2 and older)
            owner => Network.PeerOf(owner.Entity.Id) is { } p ? TamingViewCodec.ProtocolOf(p.Properties) : TamingViewCodec.Protocol1);
    }

    /// <summary>For tests: a fresh engine on the next use.</summary>
    internal static void Reset()
    {
        _engine = null;
        lock (Watched) Watched.Clear();
    }
}
