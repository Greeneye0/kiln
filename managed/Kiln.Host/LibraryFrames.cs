// SPDX-License-Identifier: MIT
namespace Kiln.Host;

internal sealed partial class LibraryRuntime
{
    private const int DepthLimit = 32;
    private const int QueueLimit = 64;

    // A non-flowing stack. Only real setup, host tick and captured work install a root.
    // All popped slots are cleared, including exceptions and nested faults.
    private readonly record struct Frame(Participant Owner, Participant? Caller, string Origin, LibraryRole Role,
        long Epoch, bool Setup, bool ReadOnly, int Depth, Member? Active = null, DeferredPath? Path = null,
        Right? Admission = null, InputPass? Inputs = null);

    [ThreadStatic] private static Frame t_frame;
    [ThreadStatic] private static Frame[]? t_stack;
    [ThreadStatic] private static int t_count;

    private readonly struct FrameScope : IDisposable
    {
        private readonly ModContext? _previous;
        private readonly SynchronizationContext? _sync;
        private readonly ModAttribution.FlowToken? _flow;
        private readonly bool _switched;
        private readonly ulong _decision;
        private readonly bool _verified;
        private readonly bool _readOnly;

        public FrameScope(Frame next)
        {
            var mod = next.Owner.Mod.ModContext;
            t_stack ??= new Frame[3 * DepthLimit + 4];
            if (t_count == t_stack.Length) Array.Resize(ref t_stack, t_stack.Length * 2);
            t_stack[t_count++] = t_frame;
            t_frame = next;
            _verified = LibraryExecution.Verified;
            LibraryExecution.Verified = true;
            _readOnly = LibraryExecution.ReadOnly;
            LibraryExecution.ReadOnly = _readOnly || next.ReadOnly;
            _previous = ModContext.CurrentMod;
            _switched = !ReferenceEquals(ModAttribution.FlowedMod, mod);
            if (_switched) _flow = ModAttribution.Enter(mod);
            _sync = SynchronizationContext.Current;
            _decision = Events.DecidedBy;
            ModContext.CurrentMod = mod;
            SynchronizationContext.SetSynchronizationContext(LibraryExecution.InObservation ? null : mod.Scheduler.SynchronizationContext);
        }

        public void Dispose()
        {
            ModContext.CurrentMod = _previous;
            if (_switched) ModAttribution.Restore(_flow);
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
            if (_owners.Count > 0) Changed();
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
        if (t_frame.Path is { Current: false }) return new(LibraryStatus.StaleGeneration);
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

    // A physical entry can be a root, or it can be reached inside a brokered
    // callback. The callback may finish after an ancestor retires, but it can
    // no longer start work. Recheck both the captured and synchronous paths
    // under _gate before acquiring the next physical lease.
    private bool CanEnterPhysical()
    {
        if (_authority.Id is null || _authority.Thread != Environment.CurrentManagedThreadId ||
            t_frame.Depth >= DepthLimit) return false;
        if (t_count == 0) return true;
        return t_frame.Owner.Runtime == this && t_frame.Role == LibraryRole.Authority &&
            CaptureLocked(t_frame.Owner).Status == LibraryStatus.Success &&
            t_frame.Inputs is not { Current: false } && CheckCallPath() == LibraryStatus.Success;
    }

    internal void Tick(Participant owner, LibraryRole role, in TickInfo tick)
    {
        // The host chooses the role from its actual entry. Matching a thread id alone confers no grant.
        if (t_count != 0 || !Game.IsTickThread || TaskExecutionScope.Current is not null ||
            (role == LibraryRole.Authority && !Backend.Current.OnServerWorldThread)) return;
        var world = WorldFor(role);
        long epoch;
        bool hasPending;
        lock (_gate)
        {
            if (!owner.Ready || world.Thread != 0 && world.Thread != Environment.CurrentManagedThreadId) return;
            epoch = world.Epoch;
            hasPending = owner.Pending.Count != 0;
            owner.Inside++;
        }
        try
        {
            using var frame = new FrameScope(new Frame(owner, null, owner.Id, role, epoch, false, false, 0));
            if (hasPending) Drain(owner, world);
            if (owner.Ready && owner.PeerPump is { } pump && pump.Role == role) pump.Tick();
            if (owner.Ready) owner.Mod.ModContext.Tick.RaiseLibrary(in tick, owner.Mod.ModContext.Libraries, post: false);
        }
        finally { lock (_gate) owner.Inside--; }
    }

    // Created only for an explicit post. A mod can keep running after one of its
    // listeners, imported observations or individual operations has been withdrawn.
    internal sealed record DeferredPath(Participant[] Participants, Right[] Bindings)
    {
        internal bool Current => Participants.All(p => p.Ready) &&
            Bindings.All(r => r is Observation observed ? observed.Effective == LibraryStatus.Success :
                r is not Link { Handler: null } && r.Availability == LibraryStatus.Success);

        // Acquire each physical proof in the path, including a high-level operation's
        // observation and any outer observation that posted the current turn.
        internal bool Enter()
        {
            if (!Current) return false;
            for (int i = 0; i < Bindings.Length; i++)
            {
                if (Bindings[i] is not Observation source || source.TryEnter()) continue;
                Exit(i);
                return false;
            }
            return true;
        }

        internal void Exit() => Exit(Bindings.Length);
        private void Exit(int through)
        {
            while (through > 0)
                if (Bindings[--through] is Observation source) source.Exit();
        }
    }

    internal sealed record Deferred(LibraryWorld World, long Turn, string Origin, bool ReadOnly,
        DeferredPath Path, Action<LibraryWorld> Run, InputPass? Inputs);

    private LibraryStatus Post(Participant owner, LibraryWorld world, Action<LibraryWorld> action)
    {
        if (!owner.Owns(action)) return LibraryStatus.UnauthorizedOrigin;
        lock (_gate)
        {
            var status = CheckWorld(owner, world);
            if (status != LibraryStatus.Success) return status;
            if (t_frame.Inputs is { Current: false }) return LibraryStatus.Unavailable;
            if (owner.Pending.Count >= QueueLimit) return LibraryStatus.QueueFull;
            var participants = new HashSet<Participant>(t_frame.Path?.Participants ?? []);
            var bindings = new HashSet<Right>(t_frame.Path?.Bindings ?? []);
            for (var i = 1; i <= t_count; i++)
            {
                var via = i == t_count ? t_frame : t_stack![i];
                participants.Add(via.Owner);
                if (via.Admission is not { } right) continue;
                if (!right.AllowsPost) return LibraryStatus.UnauthorizedOrigin;
                // The scheduler's own member and every subscription in the chain
                // must survive. Ordinary upstream calls require a live generation
                // but a later fault in the caller cannot undo a callee's own work.
                if (i == t_count || right is Link or Observation) bindings.Add(right);
                if (right.Target.Source is { } source) bindings.Add(source);
            }
            foreach (var binding in bindings) participants.Add(binding.Target.Provider);
            if (participants.Count > 3 * DepthLimit || bindings.Count > 3 * DepthLimit) return LibraryStatus.DepthExceeded;
            var path = new DeferredPath(participants.ToArray(), bindings.ToArray());
            if (!path.Current) return LibraryStatus.StaleGeneration;
            owner.Pending.Add(new(world, WorldFor(world.Role).Turn + 1, t_frame.Origin,
                t_frame.ReadOnly || LibraryExecution.ReadOnly, path, action, t_frame.Inputs));
            return LibraryStatus.Success;
        }
    }

    private void CancelCaptures(Participant retired)
    {
        foreach (var owner in _owners.Values)
            RemoveQueued(owner, work => work.Path.Participants.Contains(retired));
    }

    private void CancelCaptures(Right revoked)
    {
        foreach (var owner in _owners.Values)
            if (owner.Pending.Count != 0) RemoveQueued(owner, work => work.Path.Bindings.Contains(revoked));
    }

    private void CancelCaptures(Member failed)
    {
        foreach (var owner in _owners.Values)
            if (owner.Pending.Count != 0) RemoveQueued(owner, work => work.Path.Bindings.Any(r => r.Target == failed));
    }

    private static void RemoveQueued(Participant owner, Predicate<Deferred> discard) => owner.Pending.RemoveAll(discard);

    private void Drain(Participant owner, World world)
    {
        int count;
        lock (_gate) count = owner.Pending.Count;
        while (count-- > 0)
        {
            Deferred work;
            lock (_gate)
            {
                if (!owner.Ready) return;
                // A callback may cancel the entire tail and immediately post
                // more work. Take only the first entry for this role, leaving
                // both other roles and future turns in their original order.
                var pending = owner.Pending;
                int index = 0;
                while (index < pending.Count && pending[index].World.Role != t_frame.Role) index++;
                if (index == pending.Count || pending[index].Turn > world.Turn) return;
                work = pending[index];
                pending.RemoveAt(index);
                if (work.World.Epoch != world.Epoch || world.Id is null || work.Inputs is { Current: false }
                    || !work.Path.Enter()) continue;
            }
            using var scope = new FrameScope(t_frame with
            {
                Origin = work.Origin, ReadOnly = work.ReadOnly, Path = work.Path, Inputs = work.Inputs,
            });
            try { work.Run(work.World); }
            catch (Exception) { ReportManagedFault(owner.Mod, "scoped work", LibraryStatus.ProviderFault); }
            finally { lock (_gate) work.Path.Exit(); }
        }
    }
}
