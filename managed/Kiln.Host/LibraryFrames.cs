// SPDX-License-Identifier: MIT
namespace Kiln.Host;

internal sealed partial class LibraryRuntime
{
    private const int DepthLimit = 32;
    private const int QueueLimit = 64;

    // A non-flowing stack. Only real setup, host tick and captured work install a root.
    // All popped slots are cleared, including exceptions and nested faults.
    private readonly record struct Frame(Participant Owner, Participant? Caller, string Origin, LibraryRole Role,
        long Epoch, bool Setup, bool ReadOnly, int Depth, Member? Active = null, Participant[]? Ancestors = null,
        Observation? FromObservation = null, NumberPass? Inputs = null);

    [ThreadStatic] private static Frame t_frame;
    [ThreadStatic] private static Frame[]? t_stack;
    [ThreadStatic] private static int t_count;

    private readonly struct FrameScope : IDisposable
    {
        private readonly ModContext? _previous;
        private readonly SynchronizationContext? _sync;
        private readonly ModAttribution.FlowToken? _flow;
        private readonly ulong _decision;
        private readonly bool _verified;
        private readonly bool _readOnly;

        public FrameScope(Frame next)
        {
            var mod = next.Owner.Mod.ModContext;
            t_stack ??= new Frame[2 * DepthLimit + 2];
            t_stack[t_count++] = t_frame;
            t_frame = next;
            _verified = LibraryExecution.Verified;
            LibraryExecution.Verified = true;
            _readOnly = LibraryExecution.ReadOnly;
            LibraryExecution.ReadOnly = _readOnly || next.ReadOnly;
            _previous = ModContext.CurrentMod;
            _flow = ModAttribution.Enter(mod);
            _sync = SynchronizationContext.Current;
            _decision = Events.DecidedBy;
            ModContext.CurrentMod = mod;
            SynchronizationContext.SetSynchronizationContext(LibraryExecution.InObservation ? null : mod.Scheduler.SynchronizationContext);
        }

        public void Dispose()
        {
            ModContext.CurrentMod = _previous;
            ModAttribution.Restore(_flow);
            SynchronizationContext.SetSynchronizationContext(_sync);
            Events.DecidedBy = _decision;
            LibraryExecution.Verified = _verified;
            LibraryExecution.ReadOnly = _readOnly;
            t_frame = t_stack![--t_count];
            t_stack[t_count] = default;
        }
    }

    private static bool Authenticated(Participant owner) =>
        LibraryExecution.Verified && ReferenceEquals(t_frame.Owner, owner) && TaskExecutionScope.Current is null &&
        ReferenceEquals(ModContext.CurrentMod, owner.Mod.ModContext) && ReferenceEquals(ModAttribution.FlowedMod, owner.Mod.ModContext);

    private sealed class World
    {
        // The broker issues increasing sequence numbers independently for each role. Keeping
        // the high-water mark prevents replay without retaining every world ever visited.
        public ulong RetiredThrough;
        public long Epoch, Turn;
        public ulong Token;
        public string? Id;
        public int Thread;
    }
    private readonly World _authority = new(), _client = new();
    private World WorldFor(LibraryRole role) => role == LibraryRole.Authority ? _authority : _client;

    // The id is local evidence only. Never log it, expose it to subscribers, or infer it from a public event.
    internal void WorldChanged(LibraryRole role, ulong token, string? id)
    {
        if (role == LibraryRole.None) return;
        lock (_gate)
        {
            var world = WorldFor(role);
            if (token <= world.RetiredThrough || string.IsNullOrWhiteSpace(id)) id = null;
            if (world.Id == id && world.Token == token) return;
            // Closing a proven world consumes its admission token. A later identity signal for that
            // token cannot re-authorize the old action tree, even after another world intervened.
            if (world.Id is not null)
            {
                world.RetiredThrough = Math.Max(world.RetiredThrough, world.Token);
                if (token <= world.RetiredThrough) id = null;
            }
            world.Token = token;
            world.Id = id;
            world.Thread = 0;
            world.Epoch++;
            if (role == LibraryRole.Authority && id is not null) ApplyNumbers("worldLoad");
            Changed();
            foreach (var owner in _owners.Values)
            {
                if (owner.PeerPump is { } pump && pump.Role == role) pump.Retire();
                RemoveQueued(owner, work => work.World.Role == role);
            }
        }
    }

    internal void BeginTick(LibraryRole role)
    {
        lock (_gate)
        {
            var world = WorldFor(role);
            if (world.Thread == 0 && world.Id is not null) world.Thread = Environment.CurrentManagedThreadId;
            if (role == LibraryRole.Authority && world.Thread == Environment.CurrentManagedThreadId) ApplyNumbers("now");
            world.Turn++;
        }
    }

    private LibraryWorld Capture(Participant owner)
    {
        lock (_gate) return CaptureLocked(owner);
    }

    private LibraryWorld CaptureLocked(Participant owner)
    {
        if (owner.Closing) return new(LibraryStatus.StaleGeneration);
        if (!Authenticated(owner))
            return new(t_frame.Owner is null && (_authority.Thread != 0 || _client.Thread != 0) &&
                _authority.Thread != Environment.CurrentManagedThreadId && _client.Thread != Environment.CurrentManagedThreadId
                ? LibraryStatus.WrongThread : LibraryStatus.UnauthorizedOrigin);
        if (t_frame.Setup || !owner.Ready || t_frame.Role == LibraryRole.None) return new(LibraryStatus.Pending);
        if (t_frame.Role == LibraryRole.Authority && owner.Mod.Manifest.Side == ManifestSide.Client ||
            t_frame.Role == LibraryRole.Client && owner.Mod.Manifest.Side == ManifestSide.Server)
            return new(LibraryStatus.WrongRole);
        var world = WorldFor(t_frame.Role);
        if (world.Epoch != t_frame.Epoch) return new(LibraryStatus.StaleGeneration);
        if (world.Id is null) return new(LibraryStatus.Pending);
        if (world.Thread != Environment.CurrentManagedThreadId) return new(LibraryStatus.WrongThread);
        return new(LibraryStatus.Success, owner.Stamp, world.Epoch, t_frame.Role);
    }

    private LibraryStatus CheckWorld(Participant owner, LibraryWorld supplied)
    {
        var actual = CaptureLocked(owner);
        if (actual.Status != LibraryStatus.Success) return actual.Status;
        if (supplied.Status != LibraryStatus.Success) return supplied.Status;
        if (!ReferenceEquals(actual.Stamp, supplied.Stamp) || actual.Epoch != supplied.Epoch || actual.Role != supplied.Role)
            return LibraryStatus.StaleGeneration;
        return LibraryStatus.Success;
    }

    internal void Tick(Participant owner, LibraryRole role, in TickInfo tick)
    {
        // The host chooses the role from its actual entry. Matching a thread id alone confers no grant.
        if (t_count != 0 || !Game.IsTickThread || TaskExecutionScope.Current is not null ||
            (role == LibraryRole.Authority && !Backend.Current.OnServerWorldThread)) return;
        var world = WorldFor(role);
        long epoch;
        lock (_gate)
        {
            if (!owner.Ready || world.Thread != 0 && world.Thread != Environment.CurrentManagedThreadId) return;
            epoch = world.Epoch;
            owner.Inside++;
        }
        try
        {
            using var frame = new FrameScope(new Frame(owner, null, owner.Id, role, epoch, false, false, 0));
            Drain(owner, world);
            if (owner.Ready && owner.PeerPump is { } pump && pump.Role == role) pump.Tick();
            if (owner.Ready) owner.Mod.ModContext.Tick.RaisePre(in tick);
        }
        finally { lock (_gate) owner.Inside--; }
    }

    internal sealed record Deferred(LibraryWorld World, long Turn, string Origin, bool ReadOnly,
        Participant[] Participants, Action<LibraryWorld> Run, Observation? FromObservation, NumberPass? Inputs);

    private LibraryStatus Post(Participant owner, LibraryWorld world, Action<LibraryWorld> action)
    {
        if (!owner.Owns(action)) return LibraryStatus.UnauthorizedOrigin;
        lock (_gate)
        {
            var status = CheckWorld(owner, world);
            if (status != LibraryStatus.Success) return status;
            if (t_frame.Inputs is { Current: false }) return LibraryStatus.Unavailable;
            if (owner.Pending.Count >= QueueLimit) return LibraryStatus.QueueFull;
            var path = new HashSet<Participant>(t_frame.Ancestors ?? []) { owner };
            for (var i = 1; i < t_count; i++) path.Add(t_stack![i].Owner);
            if (t_frame.FromObservation is { } source)
            {
                if (source.Effective != LibraryStatus.Success) return LibraryStatus.Unavailable;
                path.Add(source.Target.Provider);
            }
            if (path.Any(p => !p.Ready)) return LibraryStatus.StaleGeneration;
            owner.Pending.Enqueue(new(world, WorldFor(world.Role).Turn + 1, t_frame.Origin, t_frame.ReadOnly, path.ToArray(), action,
                t_frame.FromObservation, t_frame.Inputs));
            return LibraryStatus.Success;
        }
    }

    private void CancelCaptures(Participant retired)
    {
        foreach (var owner in _owners.Values)
            RemoveQueued(owner, work => work.Participants.Contains(retired));
    }

    private static void RemoveQueued(Participant owner, Predicate<Deferred> discard)
    {
        var queue = owner.Pending;
        for (var count = queue.Count; count > 0; count--)
        {
            var work = queue.Dequeue();
            if (!discard(work)) queue.Enqueue(work);
        }
    }

    private void Drain(Participant owner, World world)
    {
        int count;
        lock (_gate) count = owner.Pending.Count;
        while (count-- > 0)
        {
            Deferred work;
            lock (_gate)
            {
                if (!owner.Ready || !owner.Pending.TryDequeue(out work!)) return;
                if (work.World.Role != t_frame.Role || work.Turn > world.Turn)
                {
                    owner.Pending.Enqueue(work);
                    continue;
                }
                if (work.World.Epoch != world.Epoch || world.Id is null || work.Participants.Any(p => !p.Ready)
                    || work.Inputs is { Current: false } || work.FromObservation is { } source && !source.TryEnter()) continue;
            }
            using var scope = new FrameScope(t_frame with
            {
                Origin = work.Origin, ReadOnly = work.ReadOnly, Ancestors = work.Participants,
                FromObservation = work.FromObservation, Inputs = work.Inputs,
            });
            try { work.Run(work.World); }
            catch (Exception) { fault(owner.Mod, "scoped work", LibraryStatus.ProviderFault); }
            finally { if (work.FromObservation is { } source) lock (_gate) source.Exit(); }
        }
    }
}
