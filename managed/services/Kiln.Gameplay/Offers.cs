// SPDX-License-Identifier: MIT
// Interaction offers ("E" prompts) on any entity, for C# mods: the equivalent of EMF's offer, offer_remove,
// spawn_offer and offer_active (EmfApi v25/v26). The registry's behaviour is ported from kiln-emf's OfferService
// (native/plugins/emf/src/v26_model.cpp), itself after EMF 0.5.1 (MIT, EMF contributors): the three run-time
// components the game puts on its own interactables (InteractionOfferRuntime, ClientInteractionOffer,
// CheckPlayerInRange) are added with kiln.gameplay's component_change, one owner per entity, only the components Kiln
// added are taken off again, and an offer that the game replaced or whose entity went away is dropped. The accept is
// the game's own InteractionAcceptedEvent, read through kiln.gameplay's INTERACTED event.
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

/// <summary>Prompt words (loca tag ids of the game) for <see cref="Offers.Add"/>. Values from EMF's emf_api.h (MIT).</summary>
public static class OfferVerbs
{
    /// <summary>The loca tag id of the game's prompt word with this field's name (Use, Open, Talk, Read, Sit, Sleep,
    /// Pet, Touch, Activate, Press, Enter, Inspect, Take, Collect, Rest, Release). Pass it as <c>verb</c> to
    /// <see cref="Offers.Add"/>.</summary>
    public const uint Use = 0x26437C13u, Open = 0x0C2E4515u, Talk = 0xD9861C4Bu, Read = 0x631937DCu, Sit = 0xDFB7E778u,
        Sleep = 0xC4E0F1CBu, Pet = 0x6D5B6297u, Touch = 0x18A9222Cu, Activate = 0x811C5D9Eu, Press = 0x6F362030u,
        Enter = 0x785FF179u, Inspect = 0x260798EBu, Take = 0x33E582F6u, Collect = 0x9095E8BDu, Rest = 0x62F329EBu,
        Release = 0xAE94F76Au;
}

/// <summary>What the player plays when accepting (interaction sequences). Values from EMF's emf_api.h (MIT).</summary>
public static class OfferSequences
{
    /// <summary>A short touch, no screen (the default).</summary>
    public const uint Touch = 0x3E5189BFu;
    /// <summary>The button press sequence.</summary>
    public const uint ButtonPress = 0xAF614FD8u;
}

/// <summary>Optional settings of an offer.</summary>
public sealed record OfferOptions
{
    /// <summary>The interaction sequence (<see cref="OfferSequences"/>); 0 = Touch.</summary>
    public uint Sequence { get; init; }
    /// <summary>How close the player must be, in metres (1..255); 0 = 32.</summary>
    public byte RangeMeters { get; init; }
    /// <summary>Other offers nearby win the prompt (the game's reduceInteractionWeight).</summary>
    public bool LowPriority { get; init; }
    /// <summary>Usable in build mode too (allowedAsBuildingSpark).</summary>
    public bool BuildMode { get; init; }
}

/// <summary>Someone accepted an offer of yours.</summary>
/// <param name="Player">The player who accepted the offer.</param>
/// <param name="Entity">The entity the offer is on.</param>
public readonly record struct OfferAccepted(EntityId Player, EntityId Entity);

/// <summary>Where an offer stands.</summary>
public enum OfferStatus
{
    /// <summary>No offer of Kiln's on the entity (or not the caller's).</summary>
    None = 0,
    /// <summary>Asked for; the components land within a step or two.</summary>
    Pending = 1,
    /// <summary>The components are on the entity: a player who comes near it sees the prompt.</summary>
    Active = 2,
    /// <summary>Being taken off.</summary>
    Removing = 3,
}

/// <summary>
/// Interaction offers on any entity: the prompt a player accepts with E, and your handler when they do. Server only,
/// tick thread. An offer belongs to the mod that added it and is taken off when that mod unloads. Kiln removes only the
/// components it added, never an offer the game made (a chest, a bench, a bed refuse an offer).
/// </summary>
[ServerOnly]
[TickThreadOnly]
public static class Offers
{
    internal const uint InteractionOfferRuntime = 0x78EE0F23u, ClientInteractionOffer = 0x8598AD86u,
        CheckPlayerInRange = 0x50311280u;
    internal const int VerifySteps = 10, UpkeepSteps = 30;
    private const byte DefaultRange = 32;
    private const int QueueFull = 5; // KILN_ERR_BUFFER_TOO_SMALL

    internal sealed class Spec
    {
        public uint Verb, Sequence;
        public string? Text;
        public byte Range;
        public bool LowPriority, BuildMode;

        public bool SameAs(Spec o) => Text == o.Text && Verb == o.Verb && Sequence == o.Sequence && Range == o.Range &&
                                      LowPriority == o.LowPriority && BuildMode == o.BuildMode;
    }

    internal sealed class Change(uint hash, bool add)
    {
        public readonly uint Hash = hash;
        public readonly bool Add = add;
        public int Waited;
        public bool RetryRemove;
    }

    internal sealed class Entry
    {
        public required uint Entity;
        public required EntityRef Reference;
        public required long WorldSession;
        public required ModContext? Owner;
        public required Spec Spec;
        public required Action<OfferAccepted> Handler;
        public readonly List<Change> Pending = [];
        public readonly HashSet<uint> Added = [];
        public bool Removing, Lost, RemovesSent;
        public long Accepts;
    }

    private static readonly Dictionary<uint, Entry> Entries = new();
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    private static IDisposable? _tick;
    private static int _tickGeneration = -1;
    private static long _worldSession;
    private static int _steps;
    private static bool _textsDirty;
    private static IOfferWorld? _world;

    internal static IOfferWorld World { get => _world ??= new NativeOfferWorld(); set => _world = value; }

    /// <summary>True when the server can change offer components, intercept interactions, and read positions.</summary>
    public static bool Available => Lifecycle.Phase != ServerPhase.Idle && World.Available;

    /// <summary>
    /// Puts an offer on <paramref name="entity"/>: players near it see a prompt; <paramref name="handler"/> runs (tick
    /// thread, as your mod) each time one accepts. <paramref name="text"/> non-null makes a custom prompt word (its id
    /// is EMF's: FNV-1a of "emf.verb:" + text; matched clients receive the text through content sync), otherwise
    /// <paramref name="verb"/> (<see cref="OfferVerbs"/>) is used. The prompt appears a step or two later. Adding the
    /// same offer again only replaces the handler. Throws <see cref="InvalidOperationException"/> with the reason when
    /// refused (no such entity, a player, the game's own offer, another mod's offer); use <see cref="TryAdd"/> to get
    /// the reason without an exception.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void Add(EntityId entity, string? text, uint verb, Action<OfferAccepted> handler, OfferOptions? options = null)
    {
        // late: nothing is offered and nothing thrown
        if (!ModContext.TryCallerOrRetired("Offers.Add", System.Reflection.Assembly.GetCallingAssembly(), out var mod)) return;
        if (!TryAddAs(mod, entity, text, verb, handler, out var why, options))
            throw new InvalidOperationException($"Offers.Add({entity}): {why}");
    }

    /// <summary><see cref="Add"/> that returns false and the reason instead of throwing.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static bool TryAdd(EntityId entity, string? text, uint verb, Action<OfferAccepted> handler, out string reason,
        OfferOptions? options = null)
    {
        if (!ModContext.TryCallerOrRetired("Offers.TryAdd", System.Reflection.Assembly.GetCallingAssembly(), out var mod))
        {
            reason = "the mod has unloaded";
            return false;
        }
        return TryAddAs(mod, entity, text, verb, handler, out reason, options);
    }

    // TryAdd for a caller already named (also Kiln.Blocks' UpgradeStation.Offer).
    internal static bool TryAddAs(ModContext? owner, EntityId entity, string? text, uint verb, Action<OfferAccepted> handler,
        out string reason, OfferOptions? options)
    {
        Services.RequireTickThread("Offers.Add");
        ArgumentNullException.ThrowIfNull(handler);
        var spec = SpecOf(text, verb, options);
        reason = Offer(entity.Value, spec, owner, handler);
        return reason.Length == 0;
    }

    /// <summary>Spawns <paramref name="template"/> (as <c>Spawn.Entity</c>) and puts an offer on it. The task completes
    /// with the entity once it exists; a refused offer throws (the entity stays: destroy it if you do not want it).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static Task<EntityId> SpawnWithOffer(string template, WorldPosition position, string? text, uint verb,
        Action<OfferAccepted> handler, OfferOptions? options = null, SpawnOptions? spawn = null) =>
        // the offer is the caller's, whatever runs the continuation; late: nothing is spawned
        ModContext.TryCallerOrRetired("Offers.SpawnWithOffer", System.Reflection.Assembly.GetCallingAssembly(), out var owner)
            ? SpawnWithOfferAs(owner, template, position, text, verb, handler, options, spawn)
            : Task.FromResult(EntityId.None);

    private static async Task<EntityId> SpawnWithOfferAs(ModContext? owner, string template, WorldPosition position, string? text,
        uint verb, Action<OfferAccepted> handler, OfferOptions? options, SpawnOptions? spawn)
    {
        Gameplay.Used();
        ArgumentNullException.ThrowIfNull(handler);
        var spec = SpecOf(text, verb, options);  // a bad text throws before anything is spawned
        var e = await Spawn.Entity(template, position, 0, spawn);
        Services.RequireTickThread("Offers.SpawnWithOffer");
        var why = Offer(e.Value, spec, owner, handler);
        if (why.Length > 0) throw new InvalidOperationException($"Offers.SpawnWithOffer({e}): {why}");
        return e;
    }

    /// <summary>Takes your offer off <paramref name="entity"/>: Kiln removes only the components it added (within a step
    /// or two). False when the calling mod has no offer there. Tick thread.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static bool Remove(EntityId entity)
    {
        // the calling mod's offers, also from its own thread (they are filed under it); late: nothing
        if (!ModContext.TryCallerOrRetired("Offers.Remove", System.Reflection.Assembly.GetCallingAssembly(), out var mod)) return false;
        Gameplay.Used();
        Services.RequireTickThread("Offers.Remove");
        return RemoveAs(entity.Value, mod);
    }

    /// <summary>The calling mod has an offer on <paramref name="entity"/> (pending or active; EMF's offer_active).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static bool IsActive(EntityId entity) =>
        ModContext.TryCallerOrRetired("Offers.IsActive", System.Reflection.Assembly.GetCallingAssembly(), out var mod) &&
        StatusAs(mod, entity) is OfferStatus.Pending or OfferStatus.Active;

    /// <summary>Where the calling mod's offer on <paramref name="entity"/> stands.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static OfferStatus Status(EntityId entity) =>
        ModContext.TryCallerOrRetired("Offers.Status", System.Reflection.Assembly.GetCallingAssembly(), out var mod)
            ? StatusAs(mod, entity)
            : OfferStatus.None;

    private static OfferStatus StatusAs(ModContext? owner, EntityId entity)
    {
        Services.RequireTickThread("Offers.Status");
        Gameplay.Used();
        SyncWorld();
        if (!Entries.TryGetValue(entity.Value, out var e) || !ReferenceEquals(e.Owner, owner) || e.Lost || !Present(e))
            return OfferStatus.None;
        if (e.Removing) return OfferStatus.Removing;
        return e.Pending.Count > 0 ? OfferStatus.Pending : OfferStatus.Active;
    }

    /// <summary>The offers of every mod: entity, owner mod id ("kiln" for none), verb id, accepts (for admin tools).</summary>
    public static IReadOnlyList<(EntityId Entity, string Owner, uint Verb, long Accepts)> List()
    {
        Services.RequireTickThread("Offers.List");
        Gameplay.Used();
        SyncWorld();
        return Entries.Values.Where(e => !e.Removing && !e.Lost && Present(e))
            .Select(e => (new EntityId(e.Entity), ModInvoke.Name(e.Owner), e.Spec.Verb, e.Accepts)).ToList();
    }

    // ------------------------------------------------------------------------------------------- internals ----

    /// <summary>The prompt-word id <see cref="Add"/> uses for a custom text (EMF's: FNV-1a-32 of "emf.verb:" + text, UTF-8). Any thread.</summary>
    public static uint CustomVerbId(string text)
    {
        Gameplay.Used();
        var h = 2166136261u;
        foreach (var b in Encoding.UTF8.GetBytes("emf.verb:" + text)) h = (h ^ b) * 16777619u;
        return h;
    }

    internal static Spec SpecOf(string? text, uint verb, OfferOptions? o)
    {
        if (text != null && !OfferTextSync.ValidText(text))
            throw new ArgumentException("text must be 1 to 63 UTF-8 bytes with no NUL", nameof(text));
        return new Spec
        {
            Text = text,
            Verb = text != null ? CustomVerbId(text) : verb != 0 ? verb : OfferVerbs.Use,
            Sequence = o?.Sequence is { } s and not 0 ? s : OfferSequences.Touch,
            Range = o?.RangeMeters is { } r and not 0 ? r : DefaultRange,
            LowPriority = o?.LowPriority ?? false,
            BuildMode = o?.BuildMode ?? false,
        };
    }

    /// <summary>InteractionOfferRuntime (56 bytes): isOffered and offerId stay 0, the game's interaction_offer sets them.</summary>
    internal static byte[] RuntimeBytes(Spec s)
    {
        var b = new byte[56];
        BitConverter.TryWriteBytes(b.AsSpan(8), s.Sequence);  // defaultSequence
        BitConverter.TryWriteBytes(b.AsSpan(16), s.Verb);     // defaultVerbId
        b[47] = s.LowPriority ? (byte)1 : (byte)0;            // reduceInteractionWeight
        b[48] = s.BuildMode ? (byte)1 : (byte)0;              // allowedAsBuildingSpark
        return b;
    }

    // The game turns PlayerInRange (and with it the prompt) on at 2 m less than this number and off at 2 m more, and it
    // measures between whole metres, which reads up to 1.73 m too far. 4 m on top: a player within the range always counts,
    // also one who stands still (docs/re/gameplay.md, "Who sets PlayerInRange").
    private const int RangeMargin = 4;

    /// <summary>CheckPlayerInRange (1 byte, distanceInMeter): the offer's range and the game's margin.</summary>
    internal static byte[] RangeBytes(Spec s) => [(byte)Math.Min(s.Range + RangeMargin, byte.MaxValue)];

    private static void SyncWorld()
    {
        var session = Lifecycle.ServerSession;
        // A host keeps client and both-side mods loaded in the menu. The session counter
        // advances only on the next boot, so drop the previous server's handlers in Idle.
        if (_worldSession == session && Lifecycle.Phase != ServerPhase.Idle) return;
        _worldSession = session;
        if (Entries.Count == 0) return;
        var hadCustom = Entries.Values.Any(static e => e.Spec.Text != null);
        Entries.Clear();
        _steps = 0;
        if (hadCustom)
        {
            _textsDirty = false;
            OfferTextSync.Publish([]);
        }
    }

    // A serial of kiln.world's incarnation read again without one (kiln.world had no answer this time) tells nothing: the
    // same entity, as EntityRef.IsAlive answers then (1.0).
    private static bool SameEntity(Entry e) => e.WorldSession == Lifecycle.ServerSession &&
        (!e.Reference.HasSerial || IdentitySources.SameEntity(e.Reference, World.Reference(e.Entity)));

    private static bool StillOurs(Entry e) => SameEntity(e) && World.ReadRuntime(e.Entity) is { } got &&
        got.Sequence == e.Spec.Sequence && got.Verb == e.Spec.Verb;

    private static bool HasSupport(Entry e) =>
        World.Has(e.Entity, ClientInteractionOffer) && World.Has(e.Entity, CheckPlayerInRange);

    private static bool Complete(Entry e) => StillOurs(e) && HasSupport(e);

    private static bool Present(Entry e) => e.Removing || e.Pending.Count > 0 ? SameEntity(e) : Complete(e);

    private static string Offer(uint entity, Spec spec, ModContext? owner, Action<OfferAccepted> handler)
    {
        SyncWorld();
        if (Lifecycle.Phase == ServerPhase.Idle) return "no server world is running";
        if (owner is { Alive: false }) return "the mod is unloading";
        var w = World;
        if (!w.Available) return "offers need gameplay component changes, interaction events, and world positions";
        if (entity == 0) return "no entity";
        if (Entries.TryGetValue(entity, out var e))
        {
            if (!SameEntity(e) || !w.Exists(entity))
            {
                Entries.Remove(entity);
                _textsDirty |= e.Spec.Text != null;
            }
            else
            {
                if (e.Removing) return "an earlier offer is still being taken off it: try again in a moment";
                if (!ReferenceEquals(e.Owner, owner)) return $"another mod's offer is on it ({ModInvoke.Name(e.Owner)})";
                if (!e.Spec.SameAs(spec)) return "its offer is there already: remove it first, then offer again";
                e.Handler = handler;  // the same offer: a new handler
                return "";
            }
        }
        if (!w.Exists(entity)) return "the entity does not exist";
        if (w.IsPlayer(entity)) return "never a player";
        if (w.Has(entity, InteractionOfferRuntime)) return "it has its own offer from the game (a chest, a bench, a bed...)";
        if (spec.Text is { } text)
        {
            var active = Entries.Values.Where(e => e.Spec.Text != null && !e.Removing && !e.Lost && SameEntity(e)).Select(e => e.Spec.Verb).ToHashSet();
            if (!active.Contains(spec.Verb) && active.Count >= OfferTextSync.MaxActive)
                return "the world's active custom offer-text limit has been reached";
            if (OfferTextSync.Register(spec.Verb, text) is { } refusal) return refusal;
        }

        var entry = new Entry
        {
            Entity = entity, Reference = w.Reference(entity), WorldSession = Lifecycle.ServerSession,
            Owner = owner, Spec = spec, Handler = handler,
        };
        int AddComponent(uint hash, byte[] data)
        {
            var result = w.Change(owner?.Owner ?? 0, entity, hash, data, true);
            if (result == 0) entry.Pending.Add(new Change(hash, true));
            return result;
        }

        var rc = AddComponent(InteractionOfferRuntime, RuntimeBytes(spec));
        if (rc == 0 && !w.Has(entity, ClientInteractionOffer))
            rc = AddComponent(ClientInteractionOffer, new byte[12]);
        if (rc == 0 && !w.Has(entity, CheckPlayerInRange))
            rc = AddComponent(CheckPlayerInRange, RangeBytes(spec));
        var reason = rc == 0 ? "" : $"changing components was refused (kiln error {rc})";
        if (rc != 0)
        {
            if (entry.Pending.Count == 0) return reason;
            // The queue can fill partway through an offer. Track the accepted changes
            // until they land so Step can undo them without ever activating the offer.
            entry.Removing = entry.Lost = true;
            entry.Handler = static _ => { };
        }
        Entries[entity] = entry;
        Watch(owner);
        if (_tick is null || _tickGeneration != ServiceTick.Generation)
        {
            _tickGeneration = ServiceTick.Generation;
            _tick = ServiceTick.Add("kiln offers", static (in TickInfo _) => Step());
        }
        return reason;
    }

    private static void Watch(ModContext? owner)
    {
        // never add first: the cleanup of a gone mod never runs, so the set would keep it
        if (owner != null && !Watched.Contains(owner) && owner.TryOnRetiring(() => Retire(owner))) Watched.Add(owner);
    }

    private static bool RemoveAs(uint entity, ModContext? owner)
    {
        SyncWorld();
        if (!Entries.TryGetValue(entity, out var e)) return false;
        if (!SameEntity(e))
        {
            Entries.Remove(entity);
            _textsDirty |= e.Spec.Text != null;
            return false;
        }
        if (!ReferenceEquals(e.Owner, owner) || e.Removing || e.Lost) return false;
        e.Removing = true;
        _textsDirty |= e.Spec.Text != null;
        if (e.Pending.Count == 0)
        {
            e.RemovesSent = true;
            SendRemoves(e);
        }
        return true;
    }

    /// <summary>Queues the removal of what Kiln added, if the offer is still Kiln's; drops the entry when nothing is left.</summary>
    private static void SendRemoves(Entry e)
    {
        var w = World;
        if (w.Exists(e.Entity) && SameEntity(e) && (!w.Has(e.Entity, InteractionOfferRuntime) || StillOurs(e)))
            foreach (var hash in new[] { InteractionOfferRuntime, ClientInteractionOffer, CheckPlayerInRange })
                if (e.Added.Contains(hash) && w.Has(e.Entity, hash))
                {
                    var rc = w.Change(e.Owner?.Owner ?? 0, e.Entity, hash, null, false);
                    if (rc is 0 or QueueFull) e.Pending.Add(new Change(hash, false) { RetryRemove = rc == QueueFull });
                }
        if (e.Pending.Count == 0) Entries.Remove(e.Entity);
    }

    private static void Retire(ModContext mod)
    {
        Watched.Remove(mod);
        foreach (var e in Entries.Values.Where(x => ReferenceEquals(x.Owner, mod)).ToList())
        {
            e.Handler = static _ => { };
            RemoveAs(e.Entity, mod);
        }
    }

    /// <summary>Once per step (Kiln's service tick): checks queued changes, drops offers whose entity or offer is gone.</summary>
    internal static void Step()
    {
        SyncWorld();
        if (Entries.Count == 0)
        {
            _steps = 0;
            PublishTexts();
            return;  // nothing to do (and nothing allocated) without offers
        }
        var w = World;
        if (Entries.Values.Any(static x => x.Pending.Count > 0))
        {
            foreach (var e in Entries.Values.ToList())
            {
                if (e.Pending.Count == 0) continue;
                var exists = w.Exists(e.Entity) && SameEntity(e);
                for (var i = e.Pending.Count - 1; i >= 0; i--)
                {
                    var c = e.Pending[i];
                    if (exists && w.Has(e.Entity, c.Hash) == c.Add)
                    {
                        if (c.Add) e.Added.Add(c.Hash);
                        else e.Added.Remove(c.Hash);
                        e.Pending.RemoveAt(i);
                    }
                    else if (exists && c.RetryRemove)
                    {
                        // Only retry an unqueued removal. Recheck ownership after every wait,
                        // and start the verification clock only once the queue accepts it.
                        if (w.Has(e.Entity, InteractionOfferRuntime) && !StillOurs(e))
                        {
                            e.Pending.RemoveAt(i);
                            continue;
                        }
                        var rc = w.Change(e.Owner?.Owner ?? 0, e.Entity, c.Hash, null, false);
                        if (rc == 0) c.RetryRemove = false;
                        else if (rc != QueueFull) e.Pending.RemoveAt(i);
                    }
                    else if (!exists || ++c.Waited >= VerifySteps)
                    {
                        e.Pending.RemoveAt(i);
                        if (c.Add && !e.Lost)
                        {
                            e.Lost = true;
                            Log(e, exists ? "did not land: the game did not apply it" : "did not land: the entity is gone");
                        }
                    }
                }
                if (e.Pending.Count > 0) continue;
                _textsDirty |= e.Spec.Text != null;
                // Queued components can land on different steps. Verify the whole offer before
                // activation, including components the entity already had when we queued it.
                if (exists && !e.Lost && !e.Removing && !Complete(e))
                {
                    e.Lost = true;
                    Log(e, "did not land: its offer changed during verification");
                }
                if (!exists) Entries.Remove(e.Entity);
                else if (e.Lost || e.Removing)
                {
                    e.Removing = true;
                    if (e.RemovesSent) Entries.Remove(e.Entity);  // the removal round is over (what stayed is the game's)
                    else
                    {
                        e.RemovesSent = true;
                        SendRemoves(e);
                    }
                }
            }
        }
        if (++_steps >= UpkeepSteps)
        {
            _steps = 0;
            foreach (var e in Entries.Values.ToList())
            {
                if (e.Pending.Count > 0 || e.Removing || e.Lost) continue;
                var here = w.Exists(e.Entity);
                if (here && Complete(e)) continue;
                // A required component can disappear after activation too. Retire only
                // our remaining additions, with the same replacement guard as Remove.
                e.Removing = e.Lost = e.RemovesSent = true;
                SendRemoves(e);
                _textsDirty |= e.Spec.Text != null;
                Log(e, here ? "dropped: its offer changed or lost a component" : "dropped: the entity is gone");
            }
        }
        PublishTexts();
    }

    private static void PublishTexts()
    {
        if (!_textsDirty) return;
        _textsDirty = false;
        OfferTextSync.Publish(Entries.Values.Where(e => e.Spec.Text != null && e.Pending.Count == 0 && !e.Removing && !e.Lost && Complete(e))
            .Select(e => new OfferTextSync.Text(e.Spec.Verb, e.Spec.Text!)).Distinct());
    }

    private static void Log(Entry e, string what)
    {
        var line = $"offer on entity {e.Entity} ({ModInvoke.Name(e.Owner)}) {what}";
        if (e.Owner != null) e.Owner.Log.Warn(line);
        else Backend.Current.Log(0, LogLevel.Warn, "kiln: " + line);
    }

    /// <summary>Kiln.Gameplay asks for interaction requests and results while any offer exists.</summary>
    internal static bool Wanted => Entries.Count > 0;

    // The game checks the current offer id, but its active flag can be set by a different nearby player.
    internal static Entry? CurrentOffer(uint host)
    {
        SyncWorld();
        return Entries.TryGetValue(host, out var entry) && StillOurs(entry) ? entry : null;
    }

    internal static bool RejectRequest(uint guest, Entry? entry)
    {
        if (entry == null) return false;
        if (entry.Pending.Count > 0 || entry.Removing || entry.Lost || entry.Owner is { Alive: false } || !HasSupport(entry)) return true;
        var w = World;
        return w.Position(guest) is not { } from || w.Position(entry.Entity) is not { } to ||
               !(from.DistanceTo(to) <= entry.Spec.Range);
    }

    /// <summary>An accepted interaction (the game's InteractionAcceptedEvent): runs the owner's handler.</summary>
    internal static void OnAccepted(uint guest, uint host)
    {
        SyncWorld();
        if (guest == 0 || !Entries.TryGetValue(host, out var e) || e.Pending.Count > 0 || e.Removing || e.Lost) return;
        if (!Complete(e) || e.Owner is { Alive: false }) return;
        e.Accepts++;
        var h = e.Handler;
        ModInvoke.Run(e.Owner, () => h(new OfferAccepted(new EntityId(guest), new EntityId(host))), "an offer handler");
    }

    /// <summary>Test hook.</summary>
    internal static void Reset()
    {
        Entries.Clear();
        Watched.Clear();
        _tick?.Dispose();
        _tick = null;
        _tickGeneration = -1;
        _worldSession = Lifecycle.ServerSession;
        _steps = 0;
        _world = null;
        _textsDirty = false;
        OfferTextSync.Publish([]);
    }
}

/// <summary>What the offer registry needs from the game (a fake in unit tests).</summary>
internal interface IOfferWorld
{
    bool Available { get; }
    bool Exists(uint entity);
    bool Has(uint entity, uint hash);
    bool IsPlayer(uint entity);
    WorldPosition? Position(uint entity);
    EntityRef Reference(uint entity);
    /// <summary>InteractionOfferRuntime's (defaultSequence, defaultVerbId), or null when the entity has none.</summary>
    (uint Sequence, uint Verb)? ReadRuntime(uint entity);
    /// <summary>Queues an add (data) or a remove; 0 = queued, else the kiln error.</summary>
    int Change(ulong owner, uint entity, uint hash, byte[]? data, bool add);
}

/// <summary>kiln.world for reads, kiln.gameplay's component_change for writes.</summary>
internal sealed unsafe class NativeOfferWorld : IOfferWorld
{
    [StructLayout(LayoutKind.Sequential)]
    private struct WorldTable  // the front of KilnWorldApi up to position
    {
        public ServiceHeader Header;
        public nint RegisterProgram, ProgramSlot, ProgramInfo, IterBegin, IterNext, CurrentEntity, CommandBuffer,
            QueuePush, QueueAdd, QueueRemove, MarkWritten, ReadOther, ComponentHash;
        public delegate* unmanaged[Cdecl]<uint, uint, uint*, void*> Component;
        public delegate* unmanaged[Cdecl]<uint, byte> Exists;
        public nint Transform;
        public delegate* unmanaged[Cdecl]<uint, GameplayNative.Vec3*, int> Position;
    }

    private static readonly uint PlayerInput = Hash("PlayerInput");
    private static readonly ReflectedShape RuntimeLayout = new("keen::ecs::InteractionOfferRuntime",
        ("defaultSequence.value", sizeof(uint)), ("defaultVerbId.value", sizeof(uint)));
    private bool _layoutWarned;
    private WorldTable* _w;

    private static uint Hash(string name)
    {
        var h = 2166136261u;
        foreach (var b in Encoding.ASCII.GetBytes("keen::ecs::" + name)) h = (h ^ b) * 16777619u;
        return h;
    }

    // A probe can precede service publication. Cache only a successful lookup.
    private WorldTable* W => _w != null ? _w : (_w = Services.Get<WorldTable>("kiln.world", 1));

    private static delegate* unmanaged[Cdecl]<ulong, uint, uint, void*, uint, uint, int> ChangeFn =>
        GameplayNative.ComponentChange(GameplayNative.T);

    public bool Available
    {
        get
        {
            // Interception can be present even when the gameplay subscription was
            // refused. Never install a prompt without its request and acceptance events.
            if (!Gameplay.Enable()) return false;
            var t = GameplayNative.T;
            if (W == null || W->Position == null || ChangeFn == null || t == null) return false;
            GameplayNative.Status status = default;
            status.Size = (uint)sizeof(GameplayNative.Status);
            return t->Status(&status) == 0 && status.Intercept != 0;
        }
    }
    public bool Exists(uint entity) => W != null && entity != 0 && W->Exists(entity) != 0;

    public bool Has(uint entity, uint hash)
    {
        if (W == null) return false;
        uint size = 0;
        return W->Component(entity, hash, &size) != null;
    }

    public bool IsPlayer(uint entity) => Has(entity, PlayerInput);

    public WorldPosition? Position(uint entity)
    {
        var w = W;
        GameplayNative.Vec3 result = default;
        return entity != 0 && w != null && w->Position != null && w->Position(entity, &result) == 0 ? result.ToPosition() : null;
    }

    public EntityRef Reference(uint entity)
    {
        // No source can tell now: none, never "the same entity without a serial" (an offer kept with a serial goes).
        try { return EntityRef.Of(new EntityId(entity)); }
        catch (KilnUnavailableException) { return EntityRef.None; }
    }

    public (uint Sequence, uint Verb)? ReadRuntime(uint entity)
    {
        if (W == null) return null;
        var layout = RuntimeLayout.Get();
        if (layout.Why is { } why)
        {
            if (!_layoutWarned) { _layoutWarned = true; Backend.Current.Log(0, LogLevel.Warn, why); }
            return null;
        }
        uint size = 0;
        var p = (byte*)W->Component(entity, Offers.InteractionOfferRuntime, &size);
        if (p == null || size < layout.Size) return null;
        return (*(uint*)(p + layout.Offsets[0]), *(uint*)(p + layout.Offsets[1]));
    }

    public int Change(ulong owner, uint entity, uint hash, byte[]? data, bool add)
    {
        var f = ChangeFn;
        if (f == null) return 3;
        if (!add) return f(owner, entity, hash, null, 0, 2);
        fixed (byte* p = data) return f(owner, entity, hash, p, (uint)(data?.Length ?? 0), 1);
    }
}
