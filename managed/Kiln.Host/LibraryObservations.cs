// SPDX-License-Identifier: MIT
namespace Kiln.Host;

// The host supplies both pieces. No mod-supplied resolver or public service can
// enable an executable-side mapping. All site and ticket IDs stay inside the host.
internal sealed record LibraryObservationHost(LibrarySiteCatalog Catalog, ILibraryObservationDriver Driver);

internal interface ILibraryObservationDriver
{
    // A nonzero ticket transfers exactly one callback reference, even while installation is pending.
    ulong Stage(int slot, ulong owner, int priority, ILibraryObservation observer);
    bool Publish(int slot);
    bool Ready(int slot, ulong owner, ulong ticket);
    void Close(int slot, ulong owner, ulong ticket);
}

internal interface ILibraryObservation
{
    int Notify(long value);
    void Disabled();
    void Released();
}

internal sealed partial class LibraryRuntime
{
    private static LibrarySiteCatalog.Request Request(Manifest manifest, LibraryFunctionMap map, long generation,
        LibraryFunctionMap.Entry entry) =>
        new(manifest.Id, manifest.Version, generation, map.Digest, entry, []);

    internal bool CompatibleMappings(Participant prior, ModCandidate candidate)
    {
        var next = candidate.LibraryImage?.Functions;
        var old = prior.Members.Values.Select(m => m.Grant).OfType<LibrarySiteCatalog.Grant>().ToArray();
        if (next is null) return old.Length == 0;
        if (_observations is null || old.Length != next.Entries.Count) return false;
        var generation = Interlocked.Increment(ref _generation);
        return old.All(grant => next.Entries.TryGetValue(grant.Request.Id, out var entry)
            && _observations.Catalog.CanReplace(grant, Request(candidate.Manifest!, next, generation, entry)));
    }

    // Reserve the whole inventory, including disjoint components, before running any constructor.
    // Remove failed claims and their required dependents before computing the activation barriers.
    // Otherwise one bad input can accidentally connect two independent healthy providers.
    private Dictionary<string, Publication> PrepareObservations(IReadOnlyList<ModCandidate> order, bool joint)
    {
        if (_observations is null || !order.Any(c => c.LibraryImage?.Functions is not null)) return Plan(order, joint);
        var requests = new List<LibrarySiteCatalog.Request>();
        foreach (var candidate in order)
        {
            if (candidate.LibraryImage?.Functions is not { } map) continue;
            var generation = Interlocked.Increment(ref _generation);
            foreach (var entry in map.Entries.Values)
                requests.Add(Request(candidate.Manifest!, map, generation, entry));
        }
        var batch = _observations.Catalog.Reserve(requests);
        var refused = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var request in requests.OrderBy(r => r.Id, StringComparer.Ordinal))
            if (batch.Refused.TryGetValue(request.Id, out var why)) refused.TryAdd(request.Owner, why);
        foreach (var candidate in order)
        {
            var manifest = candidate.Manifest!;
            foreach (var edge in manifest.Dependencies)
                if (!edge.Optional && refused.ContainsKey(edge.Id))
                    refused.TryAdd(manifest.Id, $"Unavailable: {manifest.Id} {manifest.Version} requires {edge.Id}. Repair its mapping before retrying.");
        }
        var eligible = order.Where(c => !refused.ContainsKey(c.Id)).ToArray();
        var sets = Plan(eligible, joint);
        if (joint && refused.Count != 0)
            foreach (var set in sets.Values) set.Refusal = "The replacement has an unavailable observation. Repair the mapping first.";
        foreach (var (id, reason) in refused) sets[id] = new() { Refusal = reason, Ids = { id } };
        foreach (var grant in batch.Accepted.Values)
        {
            var id = grant.Request.Owner;
            var set = sets[id];
            if (set.Refusal is not null) { grant.Close(); continue; }
            if (!set.Functions.TryGetValue(id, out var list)) set.Functions.Add(id, list = []);
            list.Add(grant);
        }
        return sets;
    }

    private bool PublishObservations(Publication set)
    {
        if (_observations is null) return true;
        var participants = set.Ids.Select(id => _owners[id]).ToArray();
        if (participants.Any(p => p.Members.Values.Any(m => m.Source is { Removed: true })))
            return Refuse("required source retired during staging");
        var claims = participants.SelectMany(p => p.Members.Values).Select(m => m.Grant).OfType<LibrarySiteCatalog.Grant>().ToArray();
        var observers = participants.SelectMany(p => p.Rights).OfType<Observation>().OrderBy(o => o.Serial).ToArray();
        if (claims.Length == 0 && observers.Length == 0) return true;

        bool Refuse(string reason)
        {
            set.Refusal = $"Unavailable: observation publication for {string.Join(", ", set.Ids)} failed ({reason}). Check the mapping and installation.";
            return false;
        }
        if (!_observations.Catalog.Publish(claims)) return Refuse("proof changed");
        foreach (var row in observers)
            if (!row.Install()) return Refuse(row.Target.Declaration.Id);
        foreach (var slot in observers.Select(o => o.Slot).Distinct())
            if (!_observations.Driver.Publish(slot)) return Refuse("shared installation refused");
        if (claims.Any(c => !c.Ready) || observers.Any(o => !o.ProofReady)) return Refuse("lost capability");
        // A dispatch that has already captured the native plan must pass this same gate.
        // Only the caller's single set.Open transition makes author code reachable.
        foreach (var row in observers) row.Refresh();
        return true;
    }

    private long _installation;

    internal sealed class Observation(Participant user, Member target, LibrarySiteCatalog.Grant grant,
        ILibraryObservationDriver driver, Action<long> receive, int priority, long serial)
        : Right(user, target), ILibraryRegistration, ILibraryObservation
    {
        private Action<long>? _receive = receive;
        private ulong _ticket;
        private int _outstanding;
        private long _revision = 1;
        private LibrarySubscriptionState _state = LibrarySubscriptionState.AcceptedPending;
        internal readonly long Serial = serial;
        internal int Priority => priority;
        internal long Sequence, Calls;
        internal string DiagnosticState { get { Refresh(); return _state.ToString(); } }
        internal int Slot => grant.Slot;
        internal bool ProofReady => grant.Ready && grant.Request.Instance == Target.Provider.Generation;

        internal bool Install()
        {
            if (Removed || _ticket != 0 || !ProofReady) return false;
            Interlocked.Increment(ref User.Outstanding);
            Interlocked.Increment(ref Target.Provider.Outstanding);
            Volatile.Write(ref _outstanding, 1);
            try
            {
                _ticket = driver.Stage(Slot, User.Mod.Owner, priority, this);
                if (_ticket != 0) Sequence = ++User.Runtime._installation;
                // A catalog subscription installs synchronously. It must prove the
                // exact checked ticket before any member of this set can open.
                return _ticket != 0 && (!grant.Request.Entry.WeatherTimestamp ||
                    driver.Ready(Slot, User.Mod.Owner, _ticket));
            }
            finally { if (_ticket == 0) Released(); }
        }

        // Native readers can release the last lease on an arbitrary thread, including inside
        // publication reclamation. Never enter the managed gate or run user code here.
        public void Released()
        {
            if (Interlocked.Exchange(ref _outstanding, 0) == 0) return;
            Interlocked.Decrement(ref Target.Provider.Outstanding);
            Interlocked.Decrement(ref User.Outstanding);
        }

        private void Change(LibrarySubscriptionState state)
        {
            if (_state == state) return;
            _state = state;
            _revision++;
            User.Runtime.Changed();
        }

        // Read physical readiness directly. A quiet action needs no artificial first callback.
        // Loss after a successful install is terminal. Recovery requires a new generation.
        internal void Refresh()
        {
            if (Removed || _ticket == 0 || _state is LibrarySubscriptionState.Disabled or LibrarySubscriptionState.Unavailable)
                return;
            if (!ProofReady || Volatile.Read(ref _outstanding) == 0) Change(LibrarySubscriptionState.Unavailable);
            else if (driver.Ready(Slot, User.Mod.Owner, _ticket)) Change(LibrarySubscriptionState.Ready);
            else if (_state == LibrarySubscriptionState.Ready) Change(LibrarySubscriptionState.Unavailable);
        }

        // Called under the host gate, including for a high-level user's matching query.
        internal LibraryStatus Effective
        {
            get
            {
                if (Removed || User.Closing || Target.Provider.Closing) return LibraryStatus.StaleGeneration;
                if (!User.Ready || !Target.Provider.Ready) return LibraryStatus.Pending;
                Refresh();
                return _state switch
                {
                    LibrarySubscriptionState.Ready => LibraryStatus.Success,
                    LibrarySubscriptionState.AcceptedPending => LibraryStatus.Pending,
                    _ => LibraryStatus.Unavailable,
                };
            }
        }

        public override LibraryStatus Status => Readiness.Status;
        public LibraryReadiness Readiness
        {
            get
            {
                lock (User.Runtime._gate)
                {
                    if (Removed)
                        return Volatile.Read(ref _outstanding) != 0
                            ? new(LibrarySubscriptionState.Closing, _revision, LibraryStatus.StaleGeneration, "Waiting for the last observation to return.")
                            : LibraryReadiness.From(LibraryStatus.StaleGeneration);
                    if (!Authenticated(User)) return LibraryReadiness.From(LibraryStatus.UnauthorizedOrigin);
                    var status = Effective;
                    var why = _state switch
                    {
                        LibrarySubscriptionState.Ready => "Observation installed.",
                        LibrarySubscriptionState.AcceptedPending => "Observation accepted. Waiting for installation.",
                        LibrarySubscriptionState.Disabled => "Observer disabled after a fault. Correct the handler and reload.",
                        _ => "Observation lost its mapping or installation. Recheck the provider.",
                    };
                    return new(_state, _revision, status, why);
                }
            }
        }

        internal bool TryEnter()
        {
            if (Effective != LibraryStatus.Success || !grant.TryEnter()) return false;
            if (Effective != LibraryStatus.Success) { grant.Exit(); return false; }
            Target.Provider.Inside++;
            return true;
        }

        internal void Exit()
        {
            Target.Provider.Inside--;
            grant.Exit();
        }

        public void Dispose() { lock (User.Runtime._gate) Detach(); }

        internal override void Detach()
        {
            if (Removed) return;
            base.Detach();
            Change(LibrarySubscriptionState.Closing);
            _receive = null;
            if (_ticket != 0) driver.Close(Slot, User.Mod.Owner, _ticket);
        }

        internal void Disable()
        {
            if (Removed) return;
            _receive = null;
            Change(LibrarySubscriptionState.Disabled);
            User.Runtime.CancelCaptures(this);
        }

        public void Disabled() { lock (User.Runtime._gate) Disable(); }
        public int Notify(long value) => User.Runtime.Notify(this, _receive, value);
    }

    private readonly struct ObservationWork(Frame frame, Action<long> handler, long value) : IOwnedWork
    {
        public void Run()
        {
            using var entry = new FrameScope(frame);
            handler(value);
        }
    }

    private int Notify(Observation row, Action<long>? handler, long value)
    {
        var owner = row.User;
        if (handler is null || LibraryExecution.InObservation || !Game.IsTickThread ||
            !Backend.Current.OnServerWorldThread || TaskExecutionScope.Current is not null) return 1;
        Frame frame;
        bool callerChanged;
        lock (_gate)
        {
            if (!CanEnterPhysical() || !row.TryEnter()) return 1;
            callerChanged = row.Target.LastCaller != row.Target.Provider.Id;
            owner.Inside++;
            row.Target.Inside++;
            row.Calls++;
            row.Target.Calls++;
            row.Target.LastCaller = row.Target.Provider.Id;
            frame = new(owner, t_frame.Owner ?? row.Target.Provider, t_frame.Origin ?? owner.Id,
                LibraryRole.Authority, _authority.Epoch, false, true, t_frame.Depth + 1, row.Target,
                t_frame.Path, row, t_frame.Inputs);
        }
        var result = LibraryStatus.ProviderFault;
        try
        {
            using var phase = new LibraryExecution.Observation();
            var work = new ObservationWork(frame, handler, value);
            OwnedWork<ObservationWork>.Invoke(owner, ref work);
            result = LibraryStatus.Success;
            return 1;
        }
        catch (Exception)
        {
            // Close every link of this owner at this physical site *before* the native broker
            // issues its disable notices. The broker gets one explicit failure and keeps peers.
            lock (_gate)
                foreach (var right in owner.Rights)
                    if (right is Observation other && other.Slot == row.Slot) other.Disable();
            ReportManagedFault(owner.Mod, row.Target.Declaration.Id, LibraryStatus.ProviderFault);
            return 0;
        }
        finally
        {
            lock (_gate)
            {
                var changed = callerChanged || row.Target.LastStatus != result ||
                    row.Target.LastCaller != row.Target.Provider.Id || row.Calls == 1 || row.Target.Calls == 1;
                row.Target.LastCaller = row.Target.Provider.Id;
                row.Target.LastStatus = result;
                if (changed) Changed();
                else Counted();
                row.Target.Inside--;
                owner.Inside--;
                row.Exit();
            }
        }
    }
}
