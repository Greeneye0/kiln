// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Kiln.Api.Tests")]
[assembly: InternalsVisibleTo("Kiln.Ui.Tests")]
[assembly: InternalsVisibleTo("Kiln.Ui.Preview")]

namespace Kiln;

/// <summary>Base class of every event on Kiln's event bus (<see cref="Events"/>).</summary>
/// <remarks>Services define their events in their own assembly (e.g. <c>Kiln.Combat</c> defines its damage event);
/// mods may define their own events and post them for other mods. A handler subscribed to a base class also receives
/// every derived event. An event class's static constructor runs when the first handler subscribes to that exact
/// class: services use it to start producing the event only once someone listens.</remarks>
public abstract class KilnEvent
{
    // Services with a private dispatch thread must not also run on the tick bus.
    internal virtual bool TickDispatchAllowed => true;
}

/// <summary>An event whose default outcome a handler can stop by setting <see cref="Canceled"/>.</summary>
public abstract class CancelableEvent : KilnEvent
{
    /// <summary>Set by a handler to stop the default outcome. Later handlers only see a canceled event if they
    /// subscribed with <c>receiveCanceled</c> (and may set it back to false).</summary>
    public bool Canceled { get; set; }

    /// <summary>Cancels the event: sets <see cref="Canceled"/>.</summary>
    public void Cancel() => Canceled = true;

    /// <summary>Who canceled it: the id of the mod whose handler set <see cref="Canceled"/> ("kiln" for Kiln's own
    /// handlers); null while it is not canceled or when the poster canceled it before posting.</summary>
    public string? CanceledBy { get; internal set; }

    // The Gate (dev.32, lane G10's review): the owner of the mod whose handler set Canceled (0: Kiln's own handler, or not
    // canceled), so services count a cancel for the mod that made it however it made it (Cancel(), the setter)
    internal ulong CanceledByOwner { get; set; }
}

/// <summary>Outcome of an event that asks for a decision (Forge's <c>Event.Result</c>).</summary>
public enum EventResult
{
    /// <summary>Nobody decided: the poster does what it would do without Kiln.</summary>
    Default = 0,
    /// <summary>Force the outcome even where the game would refuse it.</summary>
    Allow = 1,
    /// <summary>Refuse the outcome.</summary>
    Deny = 2,
}

/// <summary>An event with an <see cref="EventResult"/>; see <see cref="ResultEvent"/>.</summary>
public interface IResultEvent
{
    /// <summary>The decision so far; <see cref="EventResult.Default"/> until a handler sets one.</summary>
    EventResult Result { get; set; }
}

/// <summary>An event that asks handlers for a decision: Allow, Deny or Default (Forge's <c>@HasResult</c>). The last
/// handler to set <see cref="Result"/> wins; <see cref="EventPriority.Monitor"/> handlers must only read it.</summary>
public abstract class ResultEvent : KilnEvent, IResultEvent
{
    /// <summary>The decision so far; <see cref="EventResult.Default"/> until a handler sets one. The last handler to
    /// set it wins.</summary>
    public EventResult Result { get; set; }
    /// <summary>Sets <see cref="Result"/> to <see cref="EventResult.Allow"/>.</summary>
    public void Allow() => Result = EventResult.Allow;
    /// <summary>Sets <see cref="Result"/> to <see cref="EventResult.Deny"/>.</summary>
    public void Deny() => Result = EventResult.Deny;

    /// <summary>The decision, with <paramref name="vanilla"/> for <see cref="EventResult.Default"/>.</summary>
    public bool Decide(bool vanilla) => Result switch
    {
        EventResult.Allow => true,
        EventResult.Deny => false,
        _ => vanilla,
    };
}

/// <summary>A <see cref="CancelableEvent"/> that also carries an <see cref="EventResult"/>.</summary>
public abstract class CancelableResultEvent : CancelableEvent, IResultEvent
{
    /// <summary>The decision so far; <see cref="EventResult.Default"/> until a handler sets one. The last handler to
    /// set it wins.</summary>
    public EventResult Result { get; set; }
    /// <summary>Sets <see cref="Result"/> to <see cref="EventResult.Allow"/>.</summary>
    public void Allow() => Result = EventResult.Allow;
    /// <summary>Sets <see cref="Result"/> to <see cref="EventResult.Deny"/>.</summary>
    public void Deny() => Result = EventResult.Deny;

    /// <summary>The decision, with <paramref name="vanilla"/> for <see cref="EventResult.Default"/>.</summary>
    public bool Decide(bool vanilla) => Result switch
    {
        EventResult.Allow => true,
        EventResult.Deny => false,
        _ => vanilla,
    };
}

/// <summary>Order in which handlers run. <see cref="Monitor"/> runs last and must only observe the final result.</summary>
public enum EventPriority
{
    /// <summary>Runs first.</summary>
    Highest = 0,
    /// <summary>Runs after <see cref="Highest"/>, before <see cref="Normal"/>.</summary>
    High = 1,
    /// <summary>The default.</summary>
    Normal = 2,
    /// <summary>Runs after <see cref="Normal"/>, before <see cref="Lowest"/>.</summary>
    Low = 3,
    /// <summary>Runs after <see cref="Low"/>, before the <see cref="Monitor"/> handlers.</summary>
    Lowest = 4,
    /// <summary>Runs last, and must only observe the final result.</summary>
    Monitor = 5,
}

/// <summary>Marks a method of a <see cref="Mod"/> (or of an object passed to <see cref="Events.Register"/>) as an
/// event handler. The method takes exactly one parameter, the event type, and returns void.</summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class SubscribeAttribute : Attribute
{
    /// <summary>Marks the method as a handler that runs at <paramref name="priority"/>.</summary>
    public SubscribeAttribute(EventPriority priority = EventPriority.Normal) => Priority = priority;

    /// <summary>Where the handler runs among the handlers of the event.</summary>
    public EventPriority Priority { get; }

    /// <summary>Also run for events an earlier handler canceled.</summary>
    public bool ReceiveCanceled { get; init; }
}

/// <summary>Time spent in one handler since it subscribed (or since <see cref="Events.Diagnostics.ResetStats"/>).</summary>
/// <param name="Calls">How many times the handler ran.</param>
/// <param name="TotalMs">The time spent in it, in milliseconds.</param>
/// <param name="MaxMs">The longest single call, in milliseconds.</param>
/// <param name="Faults">The exceptions it threw.</param>
public readonly record struct EventHandlerStats(long Calls, double TotalMs, double MaxMs, int Faults)
{
    /// <summary><see cref="EventHandlerStats.TotalMs"/> divided by <see cref="EventHandlerStats.Calls"/>; 0 before the
    /// first call.</summary>
    public double AverageMs => Calls == 0 ? 0 : TotalMs / Calls;
}

/// <summary>One handler on the bus. Dispose to unsubscribe; a mod's subscriptions also end when it unloads.</summary>
public sealed class EventSubscription : IDisposable
{
    internal EventSubscription(Type type, Delegate handler, EventPriority priority, bool receiveCanceled, ModContext? mod,
        long order, EventFilter? filter = null)
    {
        Filter = filter;
        Type = type;
        Handler = handler;
        Priority = priority;
        ReceiveCanceled = receiveCanceled;
        Mod = mod;
        Order = order;
        Owner = mod?.Info.Id ?? "kiln";
        Name = $"{handler.Method.DeclaringType?.Name}.{handler.Method.Name}";
    }

    /// <summary>The event type the handler subscribed to; a handler of a base class also receives derived
    /// events.</summary>
    public Type Type { get; }
    /// <summary>Where the handler runs among the handlers of the event.</summary>
    public EventPriority Priority { get; }
    /// <summary>Whether it also runs for events an earlier handler canceled.</summary>
    public bool ReceiveCanceled { get; }

    /// <summary>What this handler receives (<see cref="Events.On{T}(Action{T}, EventFilter, EventPriority, bool)"/>); null:
    /// every event of its type. Since 0.2.0-dev.27.</summary>
    public EventFilter? Filter { get; }

    /// <summary>Id of the mod that subscribed ("kiln" for Kiln's own code).</summary>
    public string Owner { get; }

    /// <summary>"Type.Method" of the handler (diagnostics).</summary>
    public string Name { get; }

    internal Delegate Handler { get; }
    internal ModContext? Mod { get; }
    internal long Order { get; }
    internal object? Target { get; init; }
    internal Action<object>? Invoke { get; set; }
    private bool _active = true;
    /// <summary>False once the subscription was removed: disposed, its mod unloaded, or too many faults.</summary>
    public bool Active { get => Volatile.Read(ref _active); internal set => Volatile.Write(ref _active, value); }

    // Selection can check several entities and read a decision. Any of
    // those callbacks can retire the owner or dispose this subscription.
    internal bool MaySelect => Active && (Mod is null || Mod.Alive && Mod.Libraries.MayReceiveEvent);

    // Also written by service dispatchers (e.g. the render thread).
    internal long Calls, TotalTicks, MaxTicks;
    internal int Faults;

    /// <summary>The time this handler has used.</summary>
    public EventHandlerStats Stats => new(Interlocked.Read(ref Calls), Interlocked.Read(ref TotalTicks) * 1000.0 / Stopwatch.Frequency,
        Interlocked.Read(ref MaxTicks) * 1000.0 / Stopwatch.Frequency, Volatile.Read(ref Faults));

    /// <summary>Unsubscribes the handler. A call already admitted may finish. Disposing during
    /// filtering or while reading the current decision prevents that handler from starting.</summary>
    public void Dispose() => Events.Remove(this);

    /// <summary>The event type, the owner, the handler and the priority, for logs.</summary>
    public override string ToString() => $"{Type.Name} -> {Owner}:{Name} ({Priority})";
}

/// <summary>A row of <see cref="Events.Diagnostics.Handlers"/>.</summary>
/// <param name="Event">The event type's full name.</param>
/// <param name="Owner">The id of the mod that subscribed ("kiln" for Kiln's own code).</param>
/// <param name="Handler">"Type.Method" of the handler.</param>
/// <param name="Priority">Where the handler runs.</param>
/// <param name="ReceiveCanceled">Whether it also runs for canceled events.</param>
/// <param name="Stats">The time it has used.</param>
public sealed record EventHandlerInfo(string Event, string Owner, string Handler, EventPriority Priority,
    bool ReceiveCanceled, EventHandlerStats Stats);

/// <summary>Kiln's event bus, shared by all mods and services (Forge's <c>EVENT_BUS</c>).</summary>
/// <remarks>
/// <para>Events are posted and handled on the tick thread (<see cref="Enqueue"/> posts from other threads at the next
/// step). Each handler runs as the mod that subscribed it, so work it starts (service calls, scheduled tasks) is
/// attributed to that mod; an exception in one handler is logged and the remaining handlers still run. A handler that
/// throws <see cref="MaxFaults"/> times is removed.</para>
/// <para>Dispatch works on a snapshot: a handler may post other events (up to <see cref="MaxDepth"/> levels deep),
/// subscribe (the new handler sees the next post, not the current one) or unsubscribe (takes effect at once: a removed
/// handler later in the current dispatch does not run). <see cref="On{T}(Action{T}, EventPriority, bool)"/>, <see cref="Register"/> and
/// <c>Dispose</c> work from any thread; <see cref="HasSubscribers{T}"/> is lock-free and costs two memory reads.</para>
/// <para>A subscription belongs to the mod whose code runs, also on a thread or timer of its own or after an <c>await</c>
/// (since 1.0; before, a handler subscribed there counted as Kiln's and outlived the mod). Code of a mod that has unloaded
/// subscribes nothing: it gets a subscription that is not <see cref="EventSubscription.Active"/>, without an exception, and
/// one log line says so.</para>
/// </remarks>
public static class Events
{
    /// <summary>A handler is removed after this many exceptions.</summary>
    public const int MaxFaults = 5;

    /// <summary>How deep posts inside handlers may nest before <see cref="Post{T}"/> refuses (a loop between handlers).</summary>
    public const int MaxDepth = 32;

    private static readonly object Lock = new();
    private static readonly Dictionary<Type, List<EventSubscription>> ByType = new();
    // Written only under Lock (and cleared on every change); read without it.
    private static readonly ConcurrentDictionary<Type, EventSubscription[]> Resolved = new();
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    private static readonly ConcurrentQueue<KilnEvent> Queued = new();
    private static long _order;
    private static int _version;
    private static int _depth;      // tick thread only
    private static long _posts, _dispatched;

    // Per-type answer of HasSubscribers<T>: (version << 1) | has, in one word so readers never see a torn pair. Holds
    // no references, so a mod's event type in here never keeps the mod's load context alive.
    private static class SubscriberCache<T>
    {
        public static long State = -1;
    }

    /// <summary>Subscribes <paramref name="handler"/> to <typeparamref name="T"/> and every event derived from it.</summary>
    /// <exception cref="KilnUnavailableException"><typeparamref name="T"/> is an event that needs a capability which
    /// is off here (the cancelable decisions of 0.2.0-dev.29, such as a death that can be refused): the exception names
    /// it, and nothing was subscribed. Check <see cref="Capabilities.Is"/> first. A handler for a base class
    /// (<see cref="KilnEvent"/>, <see cref="CancelableEvent"/>) never throws this: it receives what is produced here.</exception>
    /// <example><code>
    /// // In OnLoad. Kiln removes the subscription when the mod unloads.
    /// Events.On&lt;EntityDamagedEvent&gt;(e =&gt;
    /// {
    ///     if (e.Attacker.IsPlayer) Log.Info($"{e.Attacker} hit {e.Target} for {e.Amount}");
    /// });
    /// </code></example>
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: the code that subscribes
    public static EventSubscription On<T>(Action<T> handler, EventPriority priority = EventPriority.Normal,
        bool receiveCanceled = false) where T : KilnEvent
    {
        ArgumentNullException.ThrowIfNull(handler);
        var calling = ModContext.CurrentMod is null ? Assembly.GetCallingAssembly() : null;
        return TryOwner(OnApi, calling, handler, out var mod)
            ? Add(OnApi, mod, typeof(T), handler, priority, receiveCanceled, e => handler((T)e), null)
            : Inert(mod, typeof(T), handler, priority, receiveCanceled);
    }

    /// <summary>Subscribes <paramref name="handler"/> to the events of <typeparamref name="T"/> that pass
    /// <paramref name="filter"/>: with <see cref="EventFilter.Entities"/>, only events about one of those entities
    /// (<see cref="IEntityEvent"/>). A service that holds something for its handlers (kiln.combat holds every hit while
    /// a handler wants hits) holds only what some handler's filter lets through, so watching one entity does not slow
    /// the rest of the world. Since 0.2.0-dev.27.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> or <paramref name="filter"/> is null.</exception>
    /// <exception cref="ArgumentException">An entity filter on events that do not say which entities they are about
    /// (<typeparamref name="T"/> is not an <see cref="IEntityEvent"/>), or an entity filter with no entity.</exception>
    /// <exception cref="KilnUnavailableException"><typeparamref name="T"/> needs a capability that is off here; nothing
    /// was subscribed.</exception>
    [AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: the code that subscribes
    public static EventSubscription On<T>(Action<T> handler, EventFilter filter, EventPriority priority = EventPriority.Normal,
        bool receiveCanceled = false) where T : KilnEvent
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(filter);
        var calling = ModContext.CurrentMod is null ? Assembly.GetCallingAssembly() : null;
        if (!TryOwner(OnApi, calling, handler, out var mod)) return Inert(mod, typeof(T), handler, priority, receiveCanceled, filter);
        if (filter.Entities is { } entities)
        {
            if (!typeof(IEntityEvent).IsAssignableFrom(typeof(T)))
                throw new ArgumentException($"{typeof(T).Name} does not say which entities it is about (it is no IEntityEvent): an entity filter cannot apply", nameof(filter));
            if (entities.Count == 0) throw new ArgumentException("an entity filter names no entity", nameof(filter));
        }
        return Add(OnApi, mod, typeof(T), handler, priority, receiveCanceled, e => handler((T)e), null, filter);
    }

    /// <summary>A service forwards a mod's filtered subscription. Keep the assembly of the code calling the service
    /// for ownership on workers. A new API may stop before even validating the filter when the mod has gone.</summary>
    internal static EventSubscription On<T>(string api, Assembly calling, Action<T> handler, Func<EventFilter> filter)
        where T : KilnEvent
    {
        if (!ModContext.TryCaller(api, calling, out var mod, handler))
            return Inert(mod, typeof(T), handler ?? (_ => { }), EventPriority.Normal, false);
        ArgumentNullException.ThrowIfNull(handler);
        return Add(api, mod, typeof(T), handler, EventPriority.Normal, false, e => handler((T)e), null, filter());
    }

    /// <summary>Kiln's own handler of <typeparamref name="T"/> that runs before every mod's handler, also their
    /// <see cref="EventPriority.Highest"/> ones, whenever either subscribed: for a service that changes an event for everyone
    /// (kiln.combat's healing received scales a heal before any mod sees it), so the order never depends on who subscribed
    /// first. Subscribe it with no mod current (it is Kiln's, not the calling mod's, and never a late call: no mod can call
    /// this). Since 0.2.0-dev.32.37.</summary>
    internal static EventSubscription OnBeforeMods<T>(Action<T> handler) where T : KilnEvent
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Add(OnApi, ModContext.CurrentMod, typeof(T), handler, EventPriority.Highest, false, e => handler((T)e), null, null, beforeMods: true);
    }

    // ---- whose a subscription is ----

    private const string OnApi = "Events.On", RegisterApi = "Events.Register";

    /// <summary>The mod a handler is subscribed for (<paramref name="mod"/>; null: Kiln's own), for the bus,
    /// <see cref="ConfigFile.Changed"/> and <see cref="Overrides"/>' claims. In order: the mod whose callback runs on this thread
    /// (<see cref="ModContext.CurrentMod"/>); the mod whose code <paramref name="handler"/> is (its unload must take it back,
    /// whoever hands it over); the mod of the calling code; Kiln, when one of its services subscribes its own code; and last
    /// what is known of the thread (<see cref="ModContext.TryCallerOrRetired(string, Assembly?, out ModContext?, Delegate?, LateCallKind)"/>:
    /// the mod frame above a framework frame, the mod whose thread it is). The code comes before the thread, so on a thread
    /// that another mod started, or left behind when it unloaded, a loaded mod still subscribes as itself, and a service that starts
    /// at its first use there subscribes for everyone and for good. A service's closure counts as its own code here (not in
    /// <see cref="ModContext.IsKilnsOwn"/>): one that holds a mod's delegate has to resolve the mod itself, which
    /// EventSubscriptionSitesTests checks for every place in Kiln. False: a late call (logged once); the member does nothing.
    /// The retired instance on the thread passes, for the member's 33.23 refusal. Any thread.</summary>
    /// <param name="api">The member as the log says it.</param>
    /// <param name="calling">The assembly of the code that called the member (null when a mod runs on the thread).</param>
    /// <param name="handler">The handler; null for an object's methods (then <paramref name="calling"/> is the object's).</param>
    /// <param name="mod">Whose it is (set also when false, where it is known).</param>
    internal static bool TryOwner(string api, Assembly? calling, Delegate? handler, out ModContext? mod)
    {
        if (ModContext.CurrentMod is not null) return ModContext.TryCallerOrRetired(api, out mod);
        mod = (handler is null ? null : ModContext.OwnerOf(handler)) ?? (calling is null ? null : ModContext.OwnerOfAssembly(calling));
        if (mod is not null) return !ModContext.LateCall(api, mod);
        if (calling is not null && ModAttribution.IsKilnService(calling) &&
            (handler is null || ModAttribution.IsKilnService(handler.Method.Module.Assembly))) return true;
        return ModContext.TryCallerOrRetired(api, calling, out mod, handler);
    }

    /// <summary>What a late call gets: a subscription that was never on the bus.</summary>
    private static EventSubscription Inert(ModContext? mod, Type type, Delegate handler, EventPriority priority, bool receiveCanceled,
        EventFilter? filter = null) =>
        new(type, handler, priority, receiveCanceled, mod ?? ModAttribution.FlowedMod, 0, filter) { Active = false };

    /// <summary>The entities the handlers of <paramref name="type"/> filter for, for a service that holds work for them
    /// (kiln.combat's hit hold): null when any handler takes every event of the type (no entity filter), else the union of
    /// their entity filters. Any thread; computed on demand (cache it by <see cref="Version"/>).</summary>
    internal static IReadOnlySet<EntityId>? EntityFilterUnion(Type type)
    {
        HashSet<EntityId>? union = null;
        foreach (var sub in HandlersFor(type))
        {
            if (!sub.Active) continue;
            if (sub.Filter?.Entities is not { } set) return null;
            (union ??= []).UnionWith(set);
        }
        return union ?? (IReadOnlySet<EntityId>)new HashSet<EntityId>();
    }

    /// <summary>Changes whenever a subscription is added or removed (wraps around). Any thread.</summary>
    internal static int Version => Volatile.Read(ref _version);

    /// <summary>Raised when a subscription was added, on the subscribing thread, before <c>On</c> returns and outside the
    /// bus's lock: a service that holds work for subscribers (<see cref="EntityWatch"/>) widens what it holds at once.</summary>
    internal static event Action? SubscriptionAdded;

    /// <summary>As <see cref="SubscriptionAdded"/>, with the event type subscribed to (<see cref="ServiceUse"/>).</summary>
    internal static event Action<Type>? SubscriptionTypeAdded;

    /// <summary>Subscribes every <see cref="SubscribeAttribute"/> method of <paramref name="target"/> (instance and
    /// static methods of its type; pass a <see cref="Type"/> for its static methods only). Kiln calls this for each
    /// <see cref="Mod"/> before <c>OnLoad</c>, and then also registers the mod's <c>[Command]</c> methods (Kiln.Chat).
    /// Nothing is subscribed when one method has the wrong shape, or when one of the events needs a capability that is
    /// off here (<see cref="KilnUnavailableException"/>). Code of a mod that has unloaded subscribes nothing and gets an empty
    /// list (since 1.0).</summary>
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: the code that registers
    public static IReadOnlyList<EventSubscription> Register(object target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var staticOnly = target is Type;
        var type = target as Type ?? target.GetType();
        // With no mod on the thread the object's own mod comes first, also when Kiln hands it over.
        var calling = ModContext.CurrentMod is not null ? null
            : ModContext.OwnerOfAssembly(type.Assembly) is not null ? type.Assembly : Assembly.GetCallingAssembly();
        if (!TryOwner(RegisterApi, calling, null, out var owner)) return [];
        var flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly |
                    (staticOnly ? 0 : BindingFlags.Instance);
        var plan = new List<(Type Event, Delegate Handler, SubscribeAttribute Attr)>();
        for (var t = type; t != null && t != typeof(object) && t != typeof(Mod); t = t.BaseType)
        {
            foreach (var m in t.GetMethods(flags))
            {
                var attr = m.GetCustomAttribute<SubscribeAttribute>();
                if (attr == null) continue;
                var ps = m.GetParameters();
                if (ps.Length != 1 || !typeof(KilnEvent).IsAssignableFrom(ps[0].ParameterType) || m.ReturnType != typeof(void) ||
                    m.IsGenericMethodDefinition)
                    throw new ArgumentException($"[Subscribe] method {t.Name}.{m.Name} must be void and take one KilnEvent");
                var evType = ps[0].ParameterType;
                var delegateType = typeof(Action<>).MakeGenericType(evType);
                var del = m.IsStatic ? m.CreateDelegate(delegateType) : m.CreateDelegate(delegateType, target);
                plan.Add((evType, del, attr));
            }
        }
        var subs = new List<EventSubscription>(plan.Count);
        try
        {
            foreach (var (evType, del, attr) in plan)
                subs.Add(Add(RegisterApi, owner, evType, del, attr.Priority, attr.ReceiveCanceled, MakeInvoker(evType, del), target));
        }
        catch
        {
            foreach (var made in subs) Remove(made);  // an event that is not produced here (KilnUnavailableException)
            throw;
        }
        if (ModContext.LateCall(RegisterApi, owner)) return subs;  // the retired instance, and nothing above refused it: no command either
        if (target is Mod mod && mod.Context is { } context)
        {
            Watch(context);
            ServiceTick.Offer(context);
            ModScan.RegisterCommands(mod);
        }
        return subs;
    }

    /// <summary>Removes every subscription <see cref="Register"/> made for <paramref name="target"/>.</summary>
    public static int Unregister(object target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var n = 0;
        lock (Lock)
        {
            foreach (var list in ByType.Values)
                n += list.RemoveAll(s =>
                {
                    if (!ReferenceEquals(s.Target, target)) return false;
                    s.Active = false;
                    return true;
                });
            if (n > 0) ChangedLocked();
        }
        return n;
    }

    /// <summary>Runs every handler for <paramref name="ev"/> in priority order (then subscription order) and returns
    /// it, so the poster can read <see cref="CancelableEvent.Canceled"/>, a <see cref="ResultEvent.Result"/> and fields
    /// handlers changed. Tick thread.</summary>
    public static T Post<T>(T ev) where T : KilnEvent
    {
        ArgumentNullException.ThrowIfNull(ev);
        RequireTickDispatch(ev);
        // Observations can deliver ordinary local facts on the physical tick thread. No
        // handler regains access to the interrupted world step or a tick scheduler.
        if (!LibraryExecution.InObservation || !Backend.Current.IsTickThread || TaskExecutionScope.InMenuHop || SliceGuard.Depth > 0)
            Game.AssertTickThread();
        var handlers = HandlersFor(ev.GetType());
        if (handlers.Length == 0) return ev;
        using var restricted = new LibraryExecution.Suspension();
        if (_depth >= MaxDepth)
            throw new InvalidOperationException($"event {ev.GetType().Name} posted {MaxDepth} levels deep inside handlers (a loop?)");
        _depth++;
        _posts++;
        var cancelable = ev as CancelableEvent;
        var decision = ev as IResultEvent;
        var outer = ModContext.CurrentMod;
        var outerSync = SynchronizationContext.Current;
        var outerFlow = ModAttribution.Outer;  // a post inside a mod's entry: each handler's workers descend from its own mod
        // Involves and Result can execute the poster's code between
        // handlers. Never charge its registrations to the last listener.
        void RestorePoster()
        {
            ModContext.CurrentMod = outer;
            if (outerFlow is not null) ModAttribution.Restore(outerFlow);
            SynchronizationContext.SetSynchronizationContext(outerSync);
        }
        try
        {
            foreach (var sub in handlers)
            {
                if (!sub.Active) continue;
                if (sub.Filter is { } filter)
                {
                    RestorePoster();
                    if (!filter.Passes(ev, sub)) continue;
                }
                var wasCanceled = cancelable is { Canceled: true };
                if (wasCanceled && !sub.ReceiveCanceled) continue;
                if (decision is not null && !sub.MaySelect) continue;
                var wasResult = decision?.Result ?? EventResult.Default;
                var mod = sub.Mod;
                if (mod is { Alive: false }) continue;
                using var admission = new ModLibraries.EventAdmission(mod?.Libraries);
                // An event's Involves or Result can run author code and
                // dispose this subscription after the snapshot check.
                if (admission.Refused || !sub.Active) continue;
                ModContext.CurrentMod = mod;
                ModAttribution.Within(outerFlow, mod);
                SynchronizationContext.SetSynchronizationContext(LibraryExecution.InObservation ? null : mod?.Scheduler.SynchronizationContext ?? outerSync);
                var start = Stopwatch.GetTimestamp();
                try
                {
                    sub.Invoke!(ev);
                }
                catch (Exception e)
                {
                    Fault(sub, ev, e);
                }
                var ticks = Stopwatch.GetTimestamp() - start;
                RecordCall(sub, ticks);
                if (decision is not null) RestorePoster();
                if (cancelable != null && cancelable.Canceled != wasCanceled)
                {
                    cancelable.CanceledBy = cancelable.Canceled ? sub.Owner : null;
                    cancelable.CanceledByOwner = cancelable.Canceled ? mod?.Owner ?? 0 : 0;
                    DecidedBy = mod?.Owner ?? 0;
                }
                else if (decision != null && decision.Result != wasResult)
                {
                    DecidedBy = mod?.Owner ?? 0;
                }
            }
        }
        finally
        {
            _depth--;
            RestorePoster();
        }
        return ev;
    }

    // The Gate (dev.32, lane G10's review): the owner of the mod whose handler last changed an event's outcome (Canceled, or
    // an IResultEvent's Result) on this thread; 0: Kiln's own handler. The decision broker reads it around a producer's
    // Decide so the answer is counted for the mod that decided it (kiln.decisions answer_by).
    [ThreadStatic] internal static ulong DecidedBy;

    /// <summary>Posts <paramref name="ev"/> on the tick thread at the start of the next step. Any thread. Use it from
    /// background work; the poster cannot read the outcome.</summary>
    public static void Enqueue(KilnEvent ev)
    {
        ArgumentNullException.ThrowIfNull(ev);
        RequireTickDispatch(ev);
        if (Queued.Count >= 65536) throw new InvalidOperationException("more than 65536 events are waiting for the tick thread");
        _ = QueuedLabel(ev.GetType()); // prepare an unseen derived event's timing name before the tick's drain
        Queued.Enqueue(ev);
    }

    /// <summary>Whether anything listens for <typeparamref name="T"/> (or a base class of it). Services check this
    /// before building an event, so unused events cost nothing. Lock-free; any thread.</summary>
    public static bool HasSubscribers<T>() where T : KilnEvent
    {
        var state = Volatile.Read(ref SubscriberCache<T>.State);
        return (state >> 1) == Volatile.Read(ref _version) ? (state & 1) != 0 : RefreshHas<T>();
    }

    /// <summary>Whether anything listens for events of <paramref name="type"/>.</summary>
    public static bool HasSubscribers(Type type) => HandlersFor(type).Length > 0;

    /// <summary>Raised (tick thread) when a handler throws; the loader counts faults per mod.</summary>
    internal static event Action<EventSubscription, Exception>? HandlerFaulted;

    /// <summary>All active subscriptions (diagnostics).</summary>
    public static IReadOnlyList<EventSubscription> Subscriptions
    {
        get
        {
            lock (Lock) return ByType.Values.SelectMany(l => l).ToArray();
        }
    }

    /// <summary>Handler timings and counters.</summary>
    public static class Diagnostics
    {
        /// <summary>Every active handler with its timing, slowest total first.</summary>
        public static IReadOnlyList<EventHandlerInfo> Handlers =>
            Subscriptions.Select(s => new EventHandlerInfo(s.Type.FullName ?? s.Type.Name, s.Owner, s.Name, s.Priority,
                    s.ReceiveCanceled, s.Stats))
                .OrderByDescending(h => h.Stats.TotalMs).ToArray();

        /// <summary>Posts that had at least one handler, since the start.</summary>
        public static long Posts => Interlocked.Read(ref _posts);

        /// <summary>Handler calls, since the start.</summary>
        public static long HandlerCalls => Interlocked.Read(ref _dispatched);

        /// <summary>Events waiting in <see cref="Enqueue"/>'s queue.</summary>
        public static int Queued => Events.Queued.Count;

        /// <summary>Zeroes every handler's timing (not the fault counts).</summary>
        public static void ResetStats()
        {
            foreach (var s in Subscriptions)
            {
                Interlocked.Exchange(ref s.Calls, 0);
                Interlocked.Exchange(ref s.TotalTicks, 0);
                Interlocked.Exchange(ref s.MaxTicks, 0);
            }
        }
    }

    private static void RequireTickDispatch(KilnEvent ev)
    {
        if (!ev.TickDispatchAllowed)
            throw new InvalidOperationException($"{ev.GetType().Name} is dispatched only by its service, not by Events.Post or Events.Enqueue");
    }

    internal static void RecordCall(EventSubscription sub, long ticks)
    {
        Interlocked.Increment(ref sub.Calls);
        Interlocked.Add(ref sub.TotalTicks, ticks);
        var max = Interlocked.Read(ref sub.MaxTicks);
        while (ticks > max)
        {
            var seen = Interlocked.CompareExchange(ref sub.MaxTicks, ticks, max);
            if (seen == max) break;
            max = seen;
        }
        Interlocked.Increment(ref _dispatched);
    }

    internal static void Remove(EventSubscription sub)
    {
        lock (Lock)
        {
            if (!sub.Active) return;
            sub.Active = false;
            if (ByType.TryGetValue(sub.Type, out var list))
            {
                list.Remove(sub);
                if (list.Count == 0) ByType.Remove(sub.Type);
            }
            ChangedLocked();
        }
    }

    /// <summary>Drops every subscription of <paramref name="mod"/> (also done automatically when it retires).</summary>
    internal static void RemoveAll(ModContext mod)
    {
        lock (Lock)
        {
            foreach (var list in ByType.Values)
                list.RemoveAll(s =>
                {
                    if (!ReferenceEquals(s.Mod, mod)) return false;
                    s.Active = false;
                    return true;
                });
            foreach (var key in ByType.Where(kv => kv.Value.Count == 0).Select(kv => kv.Key).ToList()) ByType.Remove(key);
            ChangedLocked();  // also forgets cached handler arrays of the mod's own event types
            Watched.Remove(mod);
        }
    }

    /// <summary>Test hook: forget everything.</summary>
    internal static void Reset()
    {
        lock (Lock)
        {
            foreach (var s in ByType.Values.SelectMany(l => l)) s.Active = false;
            ByType.Clear();
            Watched.Clear();
            ChangedLocked();
        }
        while (Queued.TryDequeue(out _)) { }
        _depth = 0;
    }

    /// <summary>Posts what <see cref="Enqueue"/> queued before this call (the service tick runs it every step).</summary>
    internal static void DrainQueued()
    {
        var t = PreTiming.Now();
        for (var n = Queued.Count; n > 0 && Queued.TryDequeue(out var ev); n--)
        {
            try
            {
                Post(ev);
            }
            catch (Exception e)
            {
                Backend.Current.Log(0, LogLevel.Error, $"events: queued {ev.GetType().Name} failed: {e.Message}");
            }
            // each queued event's dispatch is timed; its name was prepared at registration or enqueue
            var now = PreTiming.Now();
            if (now - t >= PreTiming.NoteTicks) PreTiming.Account(QueuedLabel(ev.GetType()), now - t);
            t = PreTiming.Now(); // exclude timing/warning output from the next event's dispatch
        }
    }

    // Names are prepared before dispatch, without keeping a collectible mod's event type alive after unload.
    private static readonly ConditionalWeakTable<Type, PreTiming.Label> QueuedLabels = new();

    private static PreTiming.Label QueuedLabel(Type type)
    {
        return QueuedLabels.GetValue(type, static t => new PreTiming.Label("kiln queued event " + t.Name));
    }

    /// <summary>Makes <paramref name="mod"/>'s unload drop its subscriptions and the bus's caches of its types. False when the
    /// mod is gone already: its cleanup would never run, so nothing may be subscribed for it.</summary>
    internal static bool Watch(ModContext mod)
    {
        lock (Lock)
        {
            if (Watched.Contains(mod)) return true;
            if (!mod.TryOnRetiring(() => RemoveAll(mod))) return false;
            Watched.Add(mod);
            return true;
        }
    }

    private static EventSubscription Add(string api, ModContext? mod, Type type, Delegate handler, EventPriority priority, bool receiveCanceled,
        Action<object> invoke, object? target, EventFilter? filter = null, bool beforeMods = false)
    {
        if (!typeof(KilnEvent).IsAssignableFrom(type)) throw new ArgumentException($"{type} is not a KilnEvent");
        _ = QueuedLabel(type);
        // The instance on the thread keeps 33.23's refusal. A mod that went since its own thread's call was read is a late call by now
        // (TryRegister below): nobody there catches an exception, it would end the process.
        if (mod is { Alive: false } && ModContext.RunsHere(mod)) throw new InvalidOperationException("the mod is unloading");
        EventSubscription Insert()
        {
            lock (Lock)
            {
                // OnBeforeMods: an order below every other handler's, so it sorts first among the Highest ones (their own order kept)
                var order = ++_order;
                if (beforeMods) order += long.MinValue / 2;
                var made = new EventSubscription(type, handler, priority, receiveCanceled, mod, order, filter)
                {
                    Invoke = invoke,
                    Target = target,
                };
                if (!ByType.TryGetValue(type, out var list)) ByType[type] = list = new List<EventSubscription>();
                list.Add(made);
                ChangedLocked();
                return made;
            }
        }
        EventSubscription? sub;
        if (mod is null) sub = Insert();
        else if (!Watch(mod) || !mod.TryRegister(Insert, Remove, null, out sub))
        {
            // the mod went while its own thread subscribed: a late call by now
            ModContext.LateCall(api, mod);
            return Inert(mod, type, handler, priority, receiveCanceled, filter);
        }
        StartProducers(type);
        // A producer that registered for this event (EventProducers) and cannot produce it here: the subscription is
        // refused by name, after the type's static constructors ran (they are what registers the producer).
        if (EventProducers.Off(type) is { } off)
        {
            Remove(sub);
            throw off;
        }
        try
        {
            SubscriptionAdded?.Invoke();
            SubscriptionTypeAdded?.Invoke(type);
        }
        catch (Exception e)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"events: a service could not follow the new subscription to {type.Name}: {e.Message}");
        }
        return sub;
    }

    /// <summary>Runs the static constructors of the subscribed class and its bases, so a service can start producing
    /// an event lazily (e.g. Kiln.Players' join pump) the first time someone subscribes to it.</summary>
    private static void StartProducers(Type type)
    {
        for (var t = type; t != null && t != typeof(KilnEvent) && t != typeof(object); t = t.BaseType)
        {
            if (t.Assembly == typeof(KilnEvent).Assembly) break;
            try
            {
                RuntimeHelpers.RunClassConstructor(t.TypeHandle);
            }
            catch (Exception e)
            {
                Backend.Current.Log(0, LogLevel.Warn, $"events: static constructor of {t.Name} failed: {e.InnerException?.Message ?? e.Message}");
            }
        }
    }

    private static void ChangedLocked()
    {
        Resolved.Clear();
        Volatile.Write(ref _version, (_version + 1) & 0x3FFFFFFF);
    }

    private static EventSubscription[] HandlersFor(Type type)
    {
        if (Resolved.TryGetValue(type, out var cached)) return cached;
        lock (Lock) return HandlersForLocked(type);
    }

    /// <summary>The handlers <see cref="Post{T}"/> would run for <paramref name="type"/>, in order (a cached array: the
    /// same instance until a subscription changes). For services that dispatch an event on a thread of their own
    /// (Kiln.Ui's render events on the render thread). Any thread.</summary>
    internal static EventSubscription[] HandlersOf(Type type) => HandlersFor(type);

    private static EventSubscription[] HandlersForLocked(Type type)
    {
        if (Resolved.TryGetValue(type, out var cached)) return cached;
        List<EventSubscription>? all = null;
        for (var t = type; t != null && t != typeof(object); t = t.BaseType)
            if (ByType.TryGetValue(t, out var list) && list.Count > 0)
                (all ??= new List<EventSubscription>()).AddRange(list);
        var arr = all is null ? Array.Empty<EventSubscription>() : all.OrderBy(s => s.Priority).ThenBy(s => s.Order).ToArray();
        Resolved[type] = arr;
        return arr;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool RefreshHas<T>() where T : KilnEvent
    {
        int version;
        bool has;
        lock (Lock)
        {
            version = _version;
            has = HandlersForLocked(typeof(T)).Length > 0;
        }
        Volatile.Write(ref SubscriberCache<T>.State, ((long)version << 1) | (has ? 1L : 0L));
        return has;
    }

    private static void Fault(EventSubscription sub, KilnEvent ev, Exception e)
    {
        sub.Mod?.NotifyCallbackFault();
        Interlocked.Increment(ref sub.Faults);
        var what = $"event {ev.GetType().Name}: handler {sub.Name} threw ({sub.Faults}/{MaxFaults})";
        ReportHandlerFault(sub.Mod, what, e);
        if (sub.Faults >= MaxFaults)
        {
            Remove(sub);
            var gone = $"event {ev.GetType().Name}: handler {sub.Name} removed after {MaxFaults} faults";
            ReportHandlerFault(sub.Mod, gone);
        }
        try
        {
            HandlerFaulted?.Invoke(sub, e);
        }
        catch
        {
            // a fault counter must not break dispatch
        }
    }

    private static void ReportHandlerFault(ModContext? owner, string message, Exception? error = null)
    {
        try
        {
            if (owner == null) Backend.Current.Log(0, LogLevel.Error, error == null ? message : $"{message}: {error}");
            else if (error == null) owner.Log.Error(message);
            else owner.Log.Error(error, message);
        }
        catch (Exception) when (owner != null && owner.Libraries != ModLibraries.None)
        {
            // The listener still needs its charge and the next owner still gets the event.
        }
    }

    private static Action<object> MakeInvoker(Type evType, Delegate del)
    {
        var m = typeof(Events).GetMethod(nameof(Typed), BindingFlags.NonPublic | BindingFlags.Static)!.MakeGenericMethod(evType);
        return (Action<object>)m.Invoke(null, [del])!;
    }

    private static Action<object> Typed<T>(Delegate del)
    {
        var a = (Action<T>)del;
        return e => a((T)e);
    }
}

/// <summary>Which capability an event type needs to be produced at all (since 0.2.0-dev.29). A service whose event is a
/// decision (a death, a pickup, an equipment change a handler may refuse) registers the event's type here, from the
/// type's static constructor or from the service's start. <c>Events.On</c> then refuses a subscription to that type
/// while the capability is off, with a <see cref="KilnUnavailableException"/> that names it: a mod that asks for
/// refusable deaths on a build without them is told so at once, instead of waiting for an event that never comes.
/// Subscriptions to a base class (<see cref="KilnEvent"/>, <see cref="CancelableEvent"/>) are never refused.</summary>
/// <remarks>Only Kiln's own event types belong here: the registry keeps the type for the life of the process.</remarks>
internal static class EventProducers
{
    private static readonly ConcurrentDictionary<Type, (string Capability, Func<string?>? Off, bool AllowPending)> Needs = new();

    /// <summary>Says that <paramref name="eventType"/> is produced only while <paramref name="capability"/> is
    /// available. <paramref name="off"/>, when given, is asked at every subscription as well: it returns why the event
    /// cannot be produced right now although the row reads available (the service behind it is not there), or null.
    /// A refusal always names <paramref name="capability"/>. Any thread; registering a type again replaces its entry.</summary>
    public static void Register(Type eventType, string capability, Func<string?>? off = null, bool allowPending = false)
    {
        ArgumentNullException.ThrowIfNull(eventType);
        ArgumentException.ThrowIfNullOrEmpty(capability);
        if (!typeof(KilnEvent).IsAssignableFrom(eventType)) throw new ArgumentException($"{eventType} is not a KilnEvent", nameof(eventType));
        Needs[eventType] = (capability, off, allowPending);
    }

    /// <summary>The capability <paramref name="eventType"/> itself was registered with; null when none.</summary>
    public static string? Of(Type eventType) => Needs.TryGetValue(eventType, out var need) ? need.Capability : null;

    /// <summary>The refusal for a subscription to <paramref name="subscribed"/>: it, or a class it derives from, was
    /// registered and cannot be produced now. Decided from what is true at this call (the row as it reads now, then the
    /// producer's own check), never from an answer kept from an earlier one. Null: subscribe.</summary>
    public static KilnUnavailableException? Off(Type subscribed)
    {
        if (Needs.IsEmpty) return null;
        for (var t = subscribed; t != null && t != typeof(KilnEvent) && t != typeof(object); t = t.BaseType)
        {
            if (!Needs.TryGetValue(t, out var need)) continue;
            if (!Capabilities.Is(need.Capability) && !(need.AllowPending && Capabilities.Get(need.Capability).State == CapabilityState.Pending)) return ServiceCaps.Unavailable(need.Capability, $"{t.Name} is not produced here");
            if (need.Off?.Invoke() is { } why) return new KilnUnavailableException(need.Capability, $"{t.Name} is not produced here: {why}");
        }
        return null;
    }

    /// <summary>Test hook: forget one type.</summary>
    internal static void Forget(Type eventType) => Needs.TryRemove(eventType, out _);
}
