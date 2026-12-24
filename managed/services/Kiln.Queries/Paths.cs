// SPDX-License-Identifier: MIT
// Queries, paths: the game's own path search (docs/kiln/services/queries.md, "Paths"). A request is queued with
// kiln.queries under a lease of the calling mod; the pump (PathPump.cs) takes what the service has for the lease on the
// service tick, posts PathQueryChangedEvent and completes the request's task.
namespace Kiln;

public static unsafe partial class Queries
{
    /// <summary>The farthest apart <c>From</c> and <c>To</c> of a path request may be, in metres. Longer single-shot routes
    /// are not built in this version: split longer trips into legs of at most 200 m.</summary>
    public const double MaxPathDistance = 200;

    /// <summary>Asks for a walking route. The ticket's <see cref="QueryPathTicket.Completion"/> ends some server steps
    /// later with a copy of the route as it was then. Nothing is moved. The native queue no longer imposes a deadline
    /// in mod API 0.2.47; cancel requests whose answer is no longer needed (older runtimes time out after 10 s and 150 steps).
    /// A refusal (the anchor has no SpawnTime marker, an endpoint is outside the world's grid, an older runtime's queue is full) is a
    /// ticket with <c>Ok = false</c>. A late call (code of the mod after it unloaded: from a thread, a timer or an await) asks
    /// nothing: <c>Ok = false</c>,
    /// <see cref="QueryPathStatus.OwnerRetired"/> (since 1.0).</summary>
    /// <exception cref="ArgumentException">Numbers that are no request: not finite, more than <see cref="MaxPathDistance"/>
    /// apart, a space outside 0..16 m, iterations outside 1..65535, no anchor.</exception>
    /// <exception cref="KilnUnavailableException"><c>queries.path</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or inside a world program's update, a wrap
    /// stage or a game system hook (the world is mid-step there).</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability("queries.path")]
    public static QueryPathTicket RequestPath(QueryPathRequest request) => Submit(request, QueriesCaps.Path, "Queries.RequestPath");

    /// <summary><see cref="RequestPath"/> as a task. Cancelling <paramref name="cancellationToken"/> cancels the request:
    /// the task still completes normally, with <see cref="QueryPathStatus.Cancelled"/>.</summary>
    [ServerOnly, TickThreadOnly, RequiresCapability("queries.path")]
    public static Task<QueryPathResult> FindPath(QueryPathRequest request, CancellationToken cancellationToken = default)
    {
        var ticket = Submit(request, QueriesCaps.Path, "Queries.FindPath");
        if (ticket.Ok) PathPump.CancelWith(ticket.Request, cancellationToken);
        return ticket.Completion;
    }

    /// <summary>Cancels a request of the calling mod that has not ended. One that is unknown, another mod's or already
    /// ended answers <c>Ok = false</c>, <c>UnknownRequest</c>. A late call (code of the mod after it unloaded: from a thread, a
    /// timer or an await) answers <c>Ok = false</c>, <c>OwnerRetired</c>: its requests ended
    /// with the unload (since 1.0).</summary>
    [ServerOnly, TickThreadOnly, RequiresCapability("queries.path")]
    public static QueryCancelResult CancelPath(ulong request)
    {
        // a late call (code of the mod after it unloaded: its thread, a timer, an await) cancels nothing, before the tick check.
        // The unloading instance's own call (a Retiring handler) is checked as 0.2.0-dev.33.23 checked it, then cancels nothing
        if (!ModContext.TryCallerOrRetired("Queries.CancelPath", out var mod)) return new QueryCancelResult(false, "OwnerRetired", request);
        Services.RequireTickThread("Queries.CancelPath");
        if (request == 0) throw new ArgumentException("Queries.CancelPath: request 0", nameof(request));
        QueriesCaps.Rows.Ensure();
        var t = QueriesNative.T;
        if (t == null) throw ServiceCaps.Unavailable(QueriesCaps.Path);
        if (ModContext.LateCall("Queries.CancelPath", mod)) return new QueryCancelResult(false, "OwnerRetired", request);
        if (!PathPump.TryOwnerOfCaller("Queries.CancelPath", out var owner)) return new QueryCancelResult(false, "OwnerRetired", request);  // it went meanwhile
        return PathPump.Cancel(t, owner, request);
    }

    /// <summary>Whether <c>To</c> can be walked to from <c>From</c>: the same search as <see cref="FindPath"/>, its route
    /// thrown away. Repeated calls without a cancellable token share a search for one step; cancellable calls own
    /// separate searches so that cancelling one does not cancel another. A late call (code of the mod after it unloaded: from a
    /// thread, a timer or an await) asks nothing: <c>Ok = false</c>,
    /// <see cref="QueryPathStatus.OwnerRetired"/> (since 1.0).</summary>
    [ServerOnly, TickThreadOnly, RequiresCapability("queries.reachability")]
    public static Task<QueryReachabilityResult> CanReach(QueryPathRequest request, CancellationToken cancellationToken = default)
    {
        // a late call (code of the mod after it unloaded: its thread, a timer, an await) asks nothing, before the tick check.
        // The unloading instance's own call is checked as 0.2.0-dev.33.23 checked it, then asks nothing
        if (!ModContext.TryCallerOrRetired("Queries.CanReach", out var mod)) return Task.FromResult(LateReach);
        Services.RequireTickThread("Queries.CanReach");
        RequirePath(request, "Queries.CanReach");
        QueriesCaps.Require(QueriesCaps.Reachability);
        if (ModContext.LateCall("Queries.CanReach", mod)) return Task.FromResult(LateReach);
        if (!PathPump.TryOwnerOfCaller("Queries.CanReach", out var owner)) return Task.FromResult(LateReach);  // it went meanwhile
        var key = PathPump.ReachKey(owner, request);
        // Each cancellable call owns its cancellation; sharing its search would cancel an unrelated caller too.
        if (!cancellationToken.CanBeCanceled && PathPump.Cached(key) is { } known) return known;
        var ticket = Submit(request, QueriesCaps.Reachability, "Queries.CanReach");
        if (ticket.Ok) PathPump.CancelWith(ticket.Request, cancellationToken);
        var task = PathMaps.Reachability(ticket.Completion);
        if (ticket.Ok && !cancellationToken.CanBeCanceled) PathPump.Cache(key, task);
        return task;
    }

    // a late call's answer: as a request of a retired mod ends
    private static QueryReachabilityResult LateReach => new(false, "OwnerRetired", false, QueryPathStatus.OwnerRetired, null);

    /// <summary>What a path result says about reaching the target. A route that arrives: yes. One that ends elsewhere, or no
    /// route: no. Anything else: not known.</summary>
    internal static QueryReachabilityResult Reachability(QueryPathResult r) => r.Status switch
    {
        QueryPathStatus.Found => new QueryReachabilityResult(true, null, true, r.Status, r.GameResult),
        QueryPathStatus.Partial or QueryPathStatus.NoPath => new QueryReachabilityResult(true, null, false, r.Status, r.GameResult),
        _ => new QueryReachabilityResult(false, r.Reason ?? r.Status.ToString(), false, r.Status, r.GameResult),
    };

    internal static void RequirePath(QueryPathRequest request, string api)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Anchor.IsNone) throw new ArgumentException($"{api}: no anchor entity", nameof(request));
        if (!RayRules.Finite(request.From) || !RayRules.Finite(request.To)) throw new ArgumentException($"{api}: {request.From} to {request.To} has a coordinate that is not a finite number", nameof(request));
        if (!(request.From.DistanceTo(request.To) <= MaxPathDistance)) throw new ArgumentException($"{api}: {request.From} to {request.To} is more than {MaxPathDistance} m apart", nameof(request));
        foreach (var (name, v) in new[] { (nameof(request.HorizontalSpace), request.HorizontalSpace), (nameof(request.VerticalSpace), request.VerticalSpace) })
            if (!double.IsFinite(v) || v < 0 || v > 16) throw new ArgumentException($"{api}: {name} {v} is not 0 to 16 m", nameof(request));
        if (request.MaxIterations is < 1 or > 65535) throw new ArgumentException($"{api}: MaxIterations {request.MaxIterations} is not 1 to 65535", nameof(request));
    }

    private static QueryPathTicket Submit(QueryPathRequest request, string capability, string api)
    {
        // a late call (code of the mod after it unloaded: its thread, a timer, an await) asks nothing: the refusal a request
        // of a retired mod ends with, before the tick check, so it never throws there. The unloading instance's own call is
        // checked as 0.2.0-dev.33.23 checked it, then asks nothing
        if (!ModContext.TryCallerOrRetired(api, out var mod)) return Refused(QueryPathStatus.OwnerRetired, "OwnerRetired");
        Services.RequireTickThread(api);
        RequirePath(request, api);
        QueriesCaps.Require(capability);
        if (!Capabilities.Is(QueriesCaps.Path)) throw ServiceCaps.Unavailable(capability);
        var t = QueriesNative.T;
        if (ModContext.LateCall(api, mod)) return Refused(QueryPathStatus.OwnerRetired, "OwnerRetired");
        if (!PathPump.TryOwnerOfCaller(api, out var owner)) return Refused(QueryPathStatus.OwnerRetired, "OwnerRetired");  // it went meanwhile
        var native = new QueriesNative.PathRequest
        {
            Size = (uint)sizeof(QueriesNative.PathRequest), Anchor = request.Anchor.Value, From = new(request.From), To = new(request.To),
            HorizontalSpace = request.HorizontalSpace, VerticalSpace = request.VerticalSpace, MaxIterations = request.MaxIterations, ClosestFallback = request.ClosestFallback ? 1u : 0,
        };
        var admission = new QueriesNative.PathAdmission { Size = (uint)sizeof(QueriesNative.PathAdmission) };
        switch (t->PathSubmit(owner, &native, &admission))
        {
            case QueriesNative.Ok: break;
            case QueriesNative.InvalidArgument: throw new ArgumentException($"{api}: kiln.queries refused the request's numbers", nameof(request));
            case QueriesNative.WrongThread: throw WrongThread(api, admission.Reason);
            case QueriesNative.Revoked: return Refused(QueryPathStatus.OwnerRetired, "OwnerRetired");
            case QueriesNative.Unavailable:
                // the row reads on and the service says no: no server world runs here right now, or the path half just went off
                if (!Capabilities.Is(QueriesCaps.Path)) throw QueriesCaps.Off(capability);
                return Refused(QueryPathStatus.WorldClosed, "WorldNotReady");
            case var rc: throw new InvalidOperationException($"{api}: kiln.queries failed ({rc})");
        }
        if (admission.Ok == 0)
        {
            var status = Enum.IsDefined((QueryPathStatus)admission.Status) && admission.Status != 0 ? (QueryPathStatus)admission.Status : QueryPathStatus.Refused;
            return Refused(status, Reason(admission.Reason));
        }
        var completion = PathPump.Track(owner, admission.Request, request.Anchor);
        return new QueryPathTicket(true, null, admission.Request, completion);

        static QueryPathTicket Refused(QueryPathStatus status, string reason) =>
            new(false, reason, 0, Task.FromResult(new QueryPathResult(false, reason, 0, 0, status, null, false, [], 0, 0)));
    }
}
