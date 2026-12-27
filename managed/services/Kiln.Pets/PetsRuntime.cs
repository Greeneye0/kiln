// SPDX-License-Identifier: MIT
// Kiln.Pets' runtime: the definitions, the service tick and the rows.
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Kiln;

internal static partial class PetsRuntime
{
    private static readonly object Gate = new();
    // by id: the definition, its mod's id, and that mod's context when it was the one running at Define (weak: never keeps
    // an unloaded mod alive)
    // A data-only block has a ledger owner even without a ModContext. Pending is separate from the
    // numeric item id: uint.MaxValue can also be the id of a real item.
    internal sealed record Registration(PetDefinition Definition, string? Mod, WeakReference<ModContext>? Context, ulong? BlockOwner, bool PendingCost);
    private static readonly Dictionary<string, Registration> Defs = new(StringComparer.Ordinal);
    private static readonly Queue<KilnEvent> PendingEvents = new();
    private static int _defCount;
    private static int _pendingCount;
    private static IDisposable? _tick;
    private static int _tickGeneration = -1;

    /// <summary>Number of currently registered pet definitions (lock-free read for tick early-out).</summary>
    internal static int RegisteredPets => Volatile.Read(ref _defCount);

    private static readonly JsonSerializerOptions Canon = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>Whether a definition's pets have a live body, an attempt or a revive running: then it cannot change.
    /// PetRoster answers; tests may replace it.</summary>
    internal static Func<string, bool> InUse = _ => false;

    internal static string CanonicalJson(PetDefinition d)
    {
        var json = (JsonObject)JsonSerializer.SerializeToNode(d, Canon)!;
        if (d.AlsoTakes is not { Count: > 0 }) json.Remove("alsoTakes");   // a definition that names none reads as it did
        return json.ToJsonString(Canon);
    }

    /// <summary>Why <paramref name="c"/> cannot be a body of a pet of <paramref name="d"/> (null: it can).</summary>
    internal static string? BodyProblem(PetDefinition d, PetCreatureInfo c) => c.Problem ?? PetRoster.MovementProblem(d, c) ?? BrainProblem(d, c);

    private static string? BrainProblem(PetDefinition d, PetCreatureInfo c) =>
        d.Movement.Mode == PetMovementMode.Brain && (c.Variant is null || Brains?.HasBrain(c.Variant) != true)
            ? $"CreatureUnsupported: movement mode Brain needs a creature block with a brain (BehaviourBlock.Brain); {c.Id} has none"
            : null;

    internal static PetDefinitionResult Define(PetDefinition d, string? mod, ModContext? caller = null,
        ulong? blockOwner = null, bool pendingCost = false, PetDefinition? expected = null)
    {
        var levelMax = (int?)null;
        string? note = null;
        if (d.Movement.Mode == PetMovementMode.Brain && !PetCreatures.IsBlock(d.Creature))
            return new PetDefinitionResult(false, $"CreatureUnsupported: movement mode Brain needs a creature block with a brain (BehaviourBlock.Brain); {d.Creature} is not a creature block", null);
        if (PetCreatures.IsBlock(d.Creature) || PetCreatures.Source.Ready)
        {
            var info = PetCreatures.Resolve(d.Creature, out var why);
            if (info is null) return new PetDefinitionResult(false, why, null);
            if (info.Problem is { } problem) return new PetDefinitionResult(false, problem, null);
            if (BrainProblem(d, info) is { } brainless) return new PetDefinitionResult(false, brainless, null);
            if (PetRoster.MovementProblem(d, info) is { } movement) return new PetDefinitionResult(false, movement, null);
            levelMax = info.LevelMax;
        }
        else note = "the game's creatures are not readable yet: the creature is checked when a body is first made";
        if (PetDefinitionRules.Check(d, levelMax) is { } bad) throw new ArgumentException($"pet {d.Id}, {bad.Field}: {bad.Problem}", nameof(d));
        for (var i = 0; i < d.AlsoTakes.Count; i++)
        {
            var other = d.AlsoTakes[i];
            if (!PetCreatures.IsBlock(other) && !PetCreatures.Source.Ready) continue;   // as Creature: judged when one is offered
            var info = PetCreatures.Resolve(other, out var why);
            if ((info is null ? why : BodyProblem(d, info)) is { } no) return new PetDefinitionResult(false, $"{no} (alsoTakes[{i}])", null);
        }
        d = Owned(d);
        PetDefinition? before;
        lock (Gate)
        {
            Defs.TryGetValue(d.Id, out var have);
            if (expected is not null && (have is null || !ReferenceEquals(have.Definition, expected) || have.BlockOwner != blockOwner || !have.PendingCost))
                return new PetDefinitionResult(false, "DefinitionUnloaded: the pending definition was replaced", null);
            var owner = caller ?? ModContext.CurrentMod;
            if (owner is not null && !string.Equals(owner.Info.Id, mod, StringComparison.OrdinalIgnoreCase)) owner = null;
            if (owner is not null && Watched.Add(owner))
                owner.Retiring += () => ModUnloaded(owner.Info.Id, retiring: owner);
            if (owner is { Alive: false })
            {
                Watched.Remove(owner);
                return new PetDefinitionResult(false, "DefinitionUnloaded: the defining mod unloaded", null);
            }
            before = have?.Definition;
            var context = owner is not null ? new WeakReference<ModContext>(owner) : null;
            if (have is not null)
            {
                if (have.Mod is not null && !string.Equals(have.Mod, mod, StringComparison.OrdinalIgnoreCase))
                    return new PetDefinitionResult(false, "NotOwner: the definition belongs to another mod", null);
                if (have.BlockOwner == blockOwner) context ??= have.Context;
                if (have.Mod == mod && have.PendingCost == pendingCost && CanonicalJson(have.Definition) == CanonicalJson(d))
                {
                    // Different unresolved item names can have the same numeric placeholder. Only the
                    // latest block's ready check may resolve it, even when the count did not change.
                    var accepted = pendingCost ? d : have.Definition;
                    Defs[d.Id] = have with { Definition = accepted, BlockOwner = blockOwner, Context = context };
                    return new PetDefinitionResult(true, null, accepted);
                }
                if (InUse(d.Id))
                    return new PetDefinitionResult(false, $"DefinitionInUse: a pet of {d.Id} has a live body or a revive running; the definition changes once none has", have.Definition);
            }
            Defs[d.Id] = new(d, mod, context, blockOwner, pendingCost);
            Volatile.Write(ref _defCount, Defs.Count);
            PendingEvents.Enqueue(new PetDefinitionChangedEvent(before, d));
            Volatile.Write(ref _pendingCount, PendingEvents.Count);
        }
        PetDeclared.Changed();  // kiln:itemCosts and kiln:clearance at the next pets tick
        if (note is not null) Log(LogLevel.Info, $"Kiln.Pets: pet {d.Id}: {note}");
        PetClearance.WatchFiles(d.Id);  // its clearance files read on the pool now, not at its first walk on the tick
        EnsureTick();
        return new PetDefinitionResult(true, null, d);
    }

    /// <summary>The definition as Kiln keeps it: its lists are Kiln's read-only copies, never the mod's own (any thread reads
    /// it, and a mod that keeps and changes its list must change nothing), as Kiln.Taming's Define does.</summary>
    internal static PetDefinition Owned(PetDefinition d)
    {
        if (d.Targets.HostileFactions is { } list) d = d with { Targets = d.Targets with { HostileFactions = Array.AsReadOnly(list.ToArray()) } };
        return d.AlsoTakes.Count == 0 ? d : d with { AlsoTakes = Array.AsReadOnly(d.AlsoTakes.ToArray()) };
    }

    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);

    /// <summary>A mod unloaded: its definitions go (records of them stay dormant) and the roster retires their bodies.</summary>
    internal static void ModUnloaded(string mod, ulong? blockOwner = null, ModContext? retiring = null, ulong? dataOwner = null)
    {
        List<string> ids;
        lock (Gate)
        {
            if (retiring is not null) Watched.Remove(retiring);
            ids = Defs.Where(kv => string.Equals(kv.Value.Mod, mod, StringComparison.OrdinalIgnoreCase)
                && (blockOwner is null || kv.Value.BlockOwner == blockOwner || (dataOwner.HasValue && kv.Value.BlockOwner == dataOwner))
                && (retiring is null || (kv.Value.Context is { } weak && weak.TryGetTarget(out var owner) && owner == retiring)))
                .Select(kv => kv.Key).ToList();
            foreach (var id in ids) Defs.Remove(id);
            Volatile.Write(ref _defCount, Defs.Count);
        }
        if (ids.Count == 0) return;
        PetDeclared.Changed();  // their entries leave kiln:itemCosts and kiln:clearance at the next pets tick
        Roster?.Unload(ids);
    }

    /// <summary>The loaded mod that defined <paramref name="id"/>, or null (none is loaded, or no mod defined it). Kiln.Pets
    /// makes and orders that pet's bodies as this mod: Kiln.Creatures keeps every change a mod's (a layer it reverts when
    /// the mod unloads), and Kiln.Pets' own step runs no mod's code.</summary>
    internal static ModContext? DefiningMod(string id)
    {
        string mod;
        WeakReference<ModContext>? seen;
        lock (Gate)
        {
            if (!Defs.TryGetValue(id, out var d) || d.Mod is null) return null;
            (mod, seen) = (d.Mod, d.Context);
        }
        if (seen is not null && seen.TryGetTarget(out var known) && known.Alive) return known;
        if (ModContext.CurrentMod is { Alive: true } current && string.Equals(current.Info.Id, mod, StringComparison.OrdinalIgnoreCase))
            return current;
        try { return Mods.Get(mod)?.Info is { } info ? ModContext.FindLive(info) : null; }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException) { return null; }
    }

    /// <summary>Runs <paramref name="action"/> as <paramref name="mod"/> (tick thread), as Kiln.Blocks runs a creature
    /// block's brain; null: as whoever runs now.</summary>
    internal static void As(ModContext? mod, Action action)
    {
        var previous = ModAttribution.Capture();
        if (mod is not null) previous.SwitchTo(mod);
        try { action(); }
        finally { previous.Restore(); }
    }

    internal static PetDefinition? Definition(string id)
    {
        lock (Gate) return Defs.TryGetValue(id, out var d) ? d.Definition : null;
    }

    internal static IReadOnlyList<PetDefinition> AllDefinitions()
    {
        lock (Gate) return Defs.Values.Select(v => v.Definition).OrderBy(d => d.Id, StringComparer.Ordinal).ToList();
    }

    internal static IReadOnlyList<Registration> DeclaredDefinitions()
    {
        lock (Gate) return Defs.Values.Where(v => v.Mod is not null).OrderBy(v => v.Definition.Id, StringComparer.Ordinal).ToList();
    }

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            Defs.Clear();
            PendingEvents.Clear();
            Volatile.Write(ref _defCount, 0);
            Volatile.Write(ref _pendingCount, 0);
        }
        InUse = _ => false;
        PetDeclared.ResetForTests();
    }

    /// <summary>Events waiting for the tick (definitions may change off the tick thread, as a game client's OnLoad).</summary>
    internal static void Enqueue(KilnEvent ev)
    {
        lock (Gate)
        {
            PendingEvents.Enqueue(ev);
            Volatile.Write(ref _pendingCount, PendingEvents.Count);
        }
        EnsureTick();
    }

    internal static void Start() => EnsureTick();

    private static void EnsureTick()
    {
        lock (Gate)
        {
            if (_tick is not null && _tickGeneration == ServiceTick.Generation) return;
            _tickGeneration = ServiceTick.Generation;
            _tick = ServiceTick.Add("kiln.pets", Tick);
        }
    }

    /// <summary>The service tick (start of each step, tick thread): the pets' clock, queued events, then the roster's step.</summary>
    internal static void Tick(in TickInfo tick)
    {
        GamePetWorld.Advance(in tick);
        PetDeclared.Step();  // Kiln's kiln:itemCosts and kiln:clearance entries, when due
        if (Volatile.Read(ref _pendingCount) > 0) DrainEvents();
        if (Roster is null && Lifecycle.IsServerRunning && !_testOwned)
        {
            Roster = MakeRoster(new GamePetWorld(), new GamePetStore());
            Roster.Mover = new GamePetMover();
        }
        if (Roster is { } roster)
        {
            PetsGate.Serve(roster);  // petState's Gate requests (since 1.0): answers out, waiting requests in
            // Immediate zero-work early-out when no pet definitions and no active/pending pet state exist.
            if (RegisteredPets == 0 && roster.ActivePets == 0 && !roster.HasPendingWork)
            {
                if (Commands.Waiting > 0) FlushCommands();
                if (Volatile.Read(ref _pendingCount) > 0) DrainEvents();
                return;
            }
            var online = roster.StepWithOnline(tick.LimitSeconds);
            if (!_testOwned) Publish(roster, online);
        }
        if (Commands.Waiting > 0) FlushCommands();
        if (Volatile.Read(ref _pendingCount) > 0) DrainEvents();
    }

    /// <summary>Owners' commands from their games (PetsClient.Send): taken on the server tick thread, answered at the pets
    /// tick after they settle, to the sending peer alone.</summary>
    internal static PetCommandHost Commands { get; set; } = new();

    // server tick thread (kiln.net dispatches a server's frames there): a peer's command, as its own player
    internal static void ReceiveCommand(NetPeer sender, ReadOnlySpan<byte> body)
    {
        if (!Lifecycle.IsServerRunning) return;
        var player = sender.State == NetPeerState.Ready ? sender.Player : EntityId.None;
        Commands.Receive(new PetCommandHost.Sender(sender.Id, player), body, GamePetWorld.Clock);
    }

    private static void FlushCommands()
    {
        if (Commands.Waiting == 0 || PetsClient.Channel is not { } channel || !Network.Available) return;
        Commands.Flush((peer, bytes) =>
        {
            foreach (var p in Network.Peers)
                if (p.Id == peer && p.State == NetPeerState.Ready) return channel.SendRaw(p, PetCommandCodec.AnswerMessage, bytes);
            return false;
        });
    }

    internal static void DrainEvents()
    {
        if (Volatile.Read(ref _pendingCount) == 0) return;
        while (true)
        {
            KilnEvent ev;
            lock (Gate)
            {
                if (PendingEvents.Count == 0)
                {
                    Volatile.Write(ref _pendingCount, 0);
                    return;
                }
                ev = PendingEvents.Dequeue();
                Volatile.Write(ref _pendingCount, PendingEvents.Count);
            }
            try { Events.Post(ev); }
            catch (Exception e) { Log(LogLevel.Warn, $"Kiln.Pets: a handler of {ev.GetType().Name} threw: {e.Message}"); }
        }
    }

    /// <summary>Tests: takes the queued events without posting them.</summary>
    internal static void DrainEventsForTests(out List<KilnEvent> events)
    {
        lock (Gate)
        {
            events = [.. PendingEvents];
            PendingEvents.Clear();
            Volatile.Write(ref _pendingCount, 0);
        }
    }

    internal static void Log(LogLevel level, string text)
    {
        try { Backend.Current.Log(0, level, text); }
        catch (Exception) { /* no backend (tests without a kit) */ }
    }
}

internal static partial class PetsRuntime
{
    internal const string ServiceName = "kiln.pets";

    /// <summary>The world's pets (server side, once a server world runs); null on a joined client.</summary>
    internal static PetRoster? Roster { get; private set; }
    private static bool _testOwned;

    /// <summary>Tests that drive a roster without a capability registry: every row counts as on.</summary>
    internal static bool TestRows;

    /// <summary>Wires the packages' parts onto a roster (the broker, the follower, the guard, the owners' view).</summary>
    internal static Action<PetRoster>? Wire;

    /// <summary>The owners' view publisher of the world's roster.</summary>
    internal static PetViewPublisher Publisher { get; private set; } = new();

    private static void Publish(PetRoster r, IReadOnlyList<PetOwner> online)
    {
        if (PetsClient.Channel is not { } channel || !Network.Available) return;
        // a game without Kiln, or without kiln:pets, never takes a view: none is built for it
        Publisher.Step(r, online, r.World.WorldEpoch, r.World.Now,
            (owner, bytes) => Network.PeerOf(owner.Entity.Id) is { State: NetPeerState.Ready } peer && channel.SendRaw(peer, PetViewCodec.ViewMessage, bytes),
            owner => Network.PeerOf(owner.Entity.Id) is { State: NetPeerState.Ready } peer && peer.HasChannel(channel.Name),
            (owner, bytes) => Network.PeerOf(owner.Entity.Id) is { State: NetPeerState.Ready } peer && channel.SendRaw(peer, PetViewCodec.OrdersMessage, bytes));
    }

    private static PetRoster MakeRoster(IPetWorld world, IPetStore store)
    {
        var r = new PetRoster(world, store);
        GateNet.PetOf = PetsGate.Target;
        Publisher = new PetViewPublisher();
        r.Changes += p => Publisher.MarkDirty(p.Owner);
        r.Changes += p => PetsGate.Changed(p.View(r.World.WorldEpoch));  // the Gate's petState (kiln.pets serves it)
        InUse = id => Roster?.DefinitionInUse(id) ?? false;
        Wire?.Invoke(r);
        return r;
    }

    /// <summary>Tests: a roster on a fake world and store (no game tick drives it; the test calls Step).</summary>
    internal static PetRoster UseForTests(IPetWorld world, IPetStore store)
    {
        Roster?.Detach();
        _testOwned = true;
        Roster = MakeRoster(world, store);
        return Roster;
    }

    internal static void StopForTests()
    {
        Roster?.Detach();
        Roster = null;
        GateNet.PetOf = null;
        _testOwned = false;
    }

    /// <summary>The world's id (anchors remember it).</summary>
    internal static string? WorldId
    {
        get
        {
            try { return Saves.WorldId; }
            catch (Exception) { return null; }
        }
    }

    /// <summary>The rows besides kiln.pets and pets.definitions.</summary>
    internal static void ReportRows()
    {
        var server = Lifecycle.IsServerRunning;
        if (Roster is not null || server)
            ServiceCaps.Report(Pets.Caps.Records, CapabilityState.Available);
        else
            ServiceCaps.Report(Pets.Caps.Records, CapabilityState.Unavailable, CapabilityReason.WrongSide, "pet records live on the server (no server world here)");
        var world = Roster?.World;
        var why = "";
        if (world is not null && world.CanMakeBodies(out why)) ServiceCaps.Report(Pets.Caps.Summon, CapabilityState.Available);
        else ServiceCaps.Report(Pets.Caps.Summon, CapabilityState.Unavailable, server ? CapabilityReason.Session : CapabilityReason.WrongSide,
            world is not null ? why : "bodies are made on the server");
        ReportLaterRows();
    }

    static partial void ReportLaterRows();

    private static unsafe bool PetsNativeAvailable()
    {
        try { return PetsNative.T != null; }
        catch (Exception) { return false; }
    }
}

internal static partial class PetsRuntime
{
    /// <summary>The rows of mechanisms that are not in this Kiln yet say so (each package fills its own).</summary>
    static partial void ReportLaterRows()
    {
        var control = Capabilities.Get("creature_control");
        if (control.State == CapabilityState.Available) ServiceCaps.Report(Pets.Caps.Control, CapabilityState.Available);
        else ServiceCaps.Report(Pets.Caps.Control, CapabilityState.Unavailable, control.Reason == CapabilityReason.None ? CapabilityReason.ServiceMissing : control.Reason,
            $"needs creature_control: {control.ReasonText}");
        var server = Lifecycle.IsServerRunning;
        var native = PetsNativeAvailable();
        var follow = Capabilities.Get(Pets.Caps.Control).State == CapabilityState.Available;
        ServiceCaps.Report(Pets.Caps.Follow, follow ? CapabilityState.Available : CapabilityState.Unavailable,
            follow ? CapabilityReason.None : CapabilityReason.ServiceMissing, follow ? "" : "needs pets.control");
        if (native && Capabilities.Is("kiln.combat")) ServiceCaps.Report(Pets.Caps.Fight, CapabilityState.Available);
        else ServiceCaps.Report(Pets.Caps.Fight, CapabilityState.Unavailable, CapabilityReason.ServiceMissing,
            native ? "needs kiln.combat (its hit seam asks the pets' target rule)" : "needs kiln.pets' native safety module (kiln-creature-control.dll of dev.32)");
        var guards = Capabilities.Get("decisions.native_guards");
        if (native && guards.State != CapabilityState.Unavailable) ServiceCaps.Report(Pets.Caps.Downed, CapabilityState.Available);
        else ServiceCaps.Report(Pets.Caps.Downed, CapabilityState.Unavailable, native ? guards.Reason : CapabilityReason.ServiceMissing,
            native ? $"needs decisions.native_guards: {guards.ReasonText}" : "needs kiln.pets' native safety module");
        var net = Network.Available && PetsClient.Channel is not null;
        if (server && net) ServiceCaps.Report(Pets.Caps.HudServer, CapabilityState.Available);
        else ServiceCaps.Report(Pets.Caps.HudServer, CapabilityState.Unavailable, server ? CapabilityReason.ServiceMissing : CapabilityReason.WrongSide,
            server ? "needs Kiln.Network (kiln.net) for the channel kiln:pets" : "owners' views are sent by the server");
        if (net && Render.Available) ServiceCaps.Report(Pets.Caps.HudClient, CapabilityState.Available);
        else
        {
            // no renderer: wrong-side where kiln.render's row says it is the game client's (a dedicated server)
            var (reason, why) = net ? ServiceCaps.MissingService("kiln.render", "needs the renderer (kiln.render) for the bar")
                : (CapabilityReason.ServiceMissing, "needs Kiln.Network (kiln.net) for the channel kiln:pets");
            ServiceCaps.Report(Pets.Caps.HudClient, CapabilityState.Unavailable, reason, why);
        }
        if (net) ServiceCaps.Report(Pets.Caps.Commands, CapabilityState.Available);
        else ServiceCaps.Report(Pets.Caps.Commands, CapabilityState.Unavailable, CapabilityReason.ServiceMissing, "needs Kiln.Network (kiln.net) for the channel kiln:pets");
    }
}
