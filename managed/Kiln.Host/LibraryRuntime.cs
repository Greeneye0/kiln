// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;

namespace Kiln.Host;

/// <summary>One broker for the resolved mod set. The gate protects membership, admission counts and world
/// epochs. No delegate supplied by a mod runs under it. Resolution, activation and dispatch have separate lifetimes.</summary>
internal sealed partial class LibraryRuntime(Action<LoadedMod, string, LibraryStatus> fault,
    LibraryObservationHost? observations = null, ILibraryNumberSource? numbers = null, Func<string, LoadedMod?>? find = null,
    LibraryPeerHost? peers = null, ILibraryGameRegistry? gameRegistry = null)
{
    private readonly object _gate = new();
    private readonly LibraryObservationHost? _observations = observations;
    private readonly ILibraryNumberSource? _numberSource = numbers;
    private readonly Func<string, LoadedMod?>? _find = find;
    private readonly LibraryPeerHost? _peerHost = peers;
    private readonly ILibraryGameRegistry? _gameRegistry = gameRegistry;
    private readonly Dictionary<string, Participant> _owners = new(StringComparer.Ordinal);
    private long _generation;
    private long _serial;

    internal sealed class Publication
    {
        internal readonly List<string> Ids = [];
        internal readonly Dictionary<string, List<LibrarySiteCatalog.Grant>> Functions = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, FrozenNumber> Numbers = new(StringComparer.Ordinal);
        internal string? Refusal;
        internal bool Open;
    }

    // At cold start, a failed required integration rolls back its component. An unrelated library
    // and an optional base get their own barriers. A replacement can request one joint barrier.
    internal static Dictionary<string, Publication> Plan(IReadOnlyList<ModCandidate> order, bool together = false)
    {
        var sets = new Dictionary<string, Publication>(StringComparer.Ordinal);
        // A required path can cross an ordinary data pack or legacy mod. Keep
        // the nearest library ids, not the sets, since a later join can merge
        // two sets. An optional edge never joins activation barriers.
        Dictionary<string, string[]>? through = null;
        foreach (var c in order)
        {
            var manifest = c.Manifest!;
            if (manifest.Libraries is null && sets.Count == 0) continue;
            var roots = new HashSet<string>(StringComparer.Ordinal);
            foreach (var d in manifest.Dependencies)
            {
                if (d.Optional) continue;
                if (sets.ContainsKey(d.Id)) roots.Add(d.Id);
                else if (through?.TryGetValue(d.Id, out var parents) == true) roots.UnionWith(parents);
            }
            if (manifest.Libraries is null)
            {
                if (roots.Count != 0) (through ??= new(StringComparer.Ordinal)).Add(c.Id, [.. roots]);
                continue;
            }
            var prior = roots.Select(id => sets[id]).Distinct().ToArray();
            var set = (together ? sets.Values.FirstOrDefault() : prior.FirstOrDefault()) ?? new Publication();
            foreach (var group in prior)
                if (group != set)
                    foreach (var id in group.Ids)
                    {
                        sets[id] = set;
                        set.Ids.Add(id);
                    }
            set.Ids.Add(c.Id);
            sets.Add(c.Id, set);
        }
        return sets;
    }

    internal Dictionary<string, Publication> Prepare(IReadOnlyList<ModCandidate> order, bool joint)
    {
        var sets = PrepareObservations(order, joint);
        PrepareNumbers(order, sets);
        foreach (var candidate in order)
            if (candidate.Manifest?.Libraries is { Peers.Count: > 0 } && _peerHost?.Matches(candidate) != true)
                sets[candidate.Id].Refusal ??= $"Unavailable: {candidate.Id} needs the exact reserved peer selection. Review the server offer.";
        return sets;
    }

    internal string? Preflight(Manifest manifest)
    {
        if (manifest.Libraries is not { } declarations) return null;
        lock (_gate)
            foreach (var use in declarations.Uses.Values)
                if (!use.Optional && (!_owners.TryGetValue(use.Owner, out var owner) || owner.Closing || !owner.Configured
                    || !owner.Members.TryGetValue(use.Id, out var member) || member.Faulted ||
                    member.Source is { } source && (source.Removed ||
                        owner.Ready && source.Effective is LibraryStatus.Unavailable or LibraryStatus.StaleGeneration)))
                    return $"Unavailable: {manifest.Id} {manifest.Version} requires {use.Id}. The provider did not register a healthy implementation. Repair it before loading this consumer.";
        return null;
    }

    // Called under the staging gate. Keep identity tokens only. A late
    // Subscribe must not attach an already running mod to a new optional
    // provider outside the package set selected for its activation.
    private HashSet<object>? SelectedOptionalProviders(Manifest manifest)
    {
        HashSet<object>? selected = null;
        foreach (var dependency in manifest.Dependencies)
            if (dependency.Optional && _owners.GetValueOrDefault(dependency.Id) is { Configured: true, Closing: false } owner)
                (selected ??= []).Add(owner.Stamp);
        return selected;
    }

    internal Participant Stage(LoadedMod mod, Publication set)
    {
        lock (_gate)
        {
            set.Functions.Remove(mod.Id, out var grants);
            var owner = new Participant(this, mod, set, grants?[0].Request.Instance ?? Interlocked.Increment(ref _generation));
            _owners.Add(mod.Id, owner);
            mod.ModContext.Libraries = new ModLibraries(owner);
            mod.ModContext.UnloadStarting += owner.Close;
            if (grants is not null)
                foreach (var grant in grants)
                {
                    var declaration = owner.Declarations.Provides[grant.Request.Id];
                    owner.Members.Add(declaration.Id, grant.Request.Entry.WeatherTimestamp
                        ? new Member<long, bool>(owner, declaration, null) { Grant = grant }
                        : new Member<uint, bool>(owner, declaration, null) { Grant = grant });
                }
            return owner;
        }
    }

    internal string[] Publish(Dictionary<string, Publication> sets)
    {
        var failed = new List<string>();
        List<Participant>? toAttach = null;
        List<ModContext>? toDetach = null;
        List<(Publication Set, List<(Member Member, DynamicPublishSpec Spec)> Items)>? toPublishNative = null;
        List<(uint Sid, ulong Gen)>? toRetireNative = null;
        List<(uint Sid, ulong Gen)>? toFreezeNative = null;
        List<Member>? toSyncNative = null;

        lock (_gate)
        {
            foreach (var set in sets.Values.Distinct())
            {
                if (set.Refusal is null && set.Ids.All(id => _owners.TryGetValue(id, out var mod)
                    && mod.Set == set && mod.Configured && !mod.Closing) && PublishObservations(set))
                {
                    if (_gameRegistry is not null)
                    {
                        List<(Member Member, DynamicPublishSpec Spec)>? items = null;
                        foreach (var id in set.Ids)
                        {
                            if (!_owners.TryGetValue(id, out var owner)) continue;
                            foreach (var member in owner.Members.Values)
                            {
                                if (!member.GameFunction) continue;
                                (items ??= []).Add((member, BuildPublishSpecLocked(member)));
                            }
                        }
                        if (items is not null)
                        {
                            (toPublishNative ??= []).Add((set, items));
                            continue;
                        }
                    }

                    set.Open = true;
                    Changed();
                    if (_gameRegistry is null)
                    {
                        foreach (var id in set.Ids)
                            if (_owners.TryGetValue(id, out var owner) && owner.HasGameFunctions)
                            {
                                owner.CatalogAttached = true;
                                (toAttach ??= []).Add(owner);
                            }
                    }
                    else
                    {
                        // A set without new providers may still have subscribed to an already-published provider's gameFunction.
                        CollectSubscribedGameMembersLocked(set, ref toSyncNative);
                    }
                }
                else
                {
                    failed.AddRange(set.Ids);
                    // Do not let another alias publish a ticket left behind by a failed candidate.
                    foreach (var id in set.Ids)
                        if (_owners.TryGetValue(id, out var owner) && owner.Set == set &&
                            owner.CloseLocked(ref toRetireNative, ref toSyncNative))
                            (toDetach ??= []).Add(owner.Mod.ModContext);
                    foreach (var group in set.Functions.Values)
                        foreach (var grant in group) grant.Close();
                }
            }
        }

        if (toPublishNative is not null && _gameRegistry is { } reg)
        {
            foreach (var (set, items) in toPublishNative)
            {
                var published = new List<(Member Member, uint Sid, ulong Gen)>(items.Count);
                var ok = true;
                foreach (var (member, spec) in items)
                {
                    Interlocked.Increment(ref member.Provider.Outstanding);
                    if (reg.TryPublish(in spec, out var sid, out var gen, out _))
                    {
                        published.Add((member, sid, gen));
                    }
                    else
                    {
                        Interlocked.Decrement(ref member.Provider.Outstanding);
                        ok = false;
                        break;
                    }
                }

                if (ok)
                {
                    var committed = false;
                    lock (_gate)
                    {
                        if (set.Refusal is null && set.Ids.All(id => _owners.TryGetValue(id, out var mod)
                            && mod.Set == set && mod.Configured && !mod.Closing))
                        {
                            foreach (var (member, sid, gen) in published)
                            {
                                member.NativeStableId = sid;
                                member.NativeGeneration = gen;
                                member.NativeFrozen = false;
                                member.NativeRetired = false;
                                if (member.Adapter is ILibraryGameAdapterNotifier notifier)
                                {
                                    var captured = member;
                                    notifier.SetStateObserver(() => OnAdapterStateChanged(captured));
                                }
                                if (member.AdapterStatus is LibraryStatus.Unavailable or LibraryStatus.StaleGeneration)
                                {
                                    member.NativeFrozen = true;
                                    (toFreezeNative ??= []).Add((sid, gen));
                                }
                                else
                                {
                                    (toSyncNative ??= []).Add(member);
                                }
                            }
                            set.Open = true;
                            Changed();
                            CollectSubscribedGameMembersLocked(set, ref toSyncNative);
                            committed = true;
                        }
                        else
                        {
                            failed.AddRange(set.Ids);
                            foreach (var id in set.Ids)
                                if (_owners.TryGetValue(id, out var owner) && owner.Set == set &&
                                    owner.CloseLocked(ref toRetireNative, ref toSyncNative))
                                    (toDetach ??= []).Add(owner.Mod.ModContext);
                            foreach (var group in set.Functions.Values)
                                foreach (var grant in group) grant.Close();
                        }
                    }
                    if (!committed)
                    {
                        foreach (var (_, sid, gen) in published)
                            reg.Retire(sid, gen);
                    }
                }
                else
                {
                    foreach (var (_, sid, gen) in published)
                        reg.Retire(sid, gen);
                    lock (_gate)
                    {
                        set.Refusal ??= "Unavailable: community game function publication was refused by the core registry.";
                        failed.AddRange(set.Ids);
                        foreach (var id in set.Ids)
                            if (_owners.TryGetValue(id, out var owner) && owner.Set == set &&
                                owner.CloseLocked(ref toRetireNative, ref toSyncNative))
                                (toDetach ??= []).Add(owner.Mod.ModContext);
                        foreach (var group in set.Functions.Values)
                            foreach (var grant in group) grant.Close();
                    }
                }
            }
        }

        if (toRetireNative is not null && _gameRegistry is { } retireReg)
            foreach (var (sid, gen) in toRetireNative) retireReg.Retire(sid, gen);
        if (toFreezeNative is not null && _gameRegistry is { } freezeReg)
            foreach (var (sid, gen) in toFreezeNative) freezeReg.Freeze(sid, gen, NativeLibraryGameRegistry.StateUnavailable);
        if (toDetach is not null)
            foreach (var context in toDetach) DetachCatalog(context);
        if (toAttach is not null) PublishCatalog(toAttach);
        if (toSyncNative is not null)
        {
            var seen = new HashSet<Member>();
            foreach (var member in toSyncNative)
                if (seen.Add(member)) SyncDynamicMember(member);
        }
        return failed.ToArray();
    }

    private void CollectSubscribedGameMembersLocked(Publication set, ref List<Member>? toSync)
    {
        foreach (var id in set.Ids)
        {
            if (!_owners.TryGetValue(id, out var owner)) continue;
            foreach (var right in owner.Rights)
                if (right is Link && right.Target.GameFunction && right.Target.NativeGeneration != 0 && !right.Target.NativeRetired)
                    (toSync ??= []).Add(right.Target);
        }
    }

    internal void Stop()
    {
        List<ModContext>? toDetach = null;
        List<(uint Sid, ulong Gen)>? toRetire = null;
        List<Member>? toSync = null;
        lock (_gate)
            foreach (var owner in _owners.Values.ToArray())
                if (owner.CloseLocked(ref toRetire, ref toSync)) (toDetach ??= []).Add(owner.Mod.ModContext);
        if (toRetire is not null && _gameRegistry is { } reg)
            foreach (var (sid, gen) in toRetire) reg.Retire(sid, gen);
        if (toDetach is not null)
            foreach (var context in toDetach) DetachCatalog(context);
    }

    internal sealed partial class Participant(LibraryRuntime runtime, LoadedMod mod, Publication set, long generation)
        : ILibraryClient, ILibraryGameCallbackClient
    {
        internal readonly LoadedMod Mod = mod;
        internal readonly OwnerFlow Flow = new(mod.ModContext);
        internal readonly Publication Set = set;
        internal readonly long Generation = generation;
        internal readonly object Stamp = new();
        private readonly HashSet<object>? _optionalProviders = runtime.SelectedOptionalProviders(mod.Manifest);
        private readonly bool _needsPeer = mod.Manifest.Libraries?.Peers.Count > 0;
        internal readonly Dictionary<string, Member> Members = new(StringComparer.Ordinal);
        internal readonly HashSet<Right> Rights = [];
        // At most one removal per declared import. No retained provider or delegate.
        internal Dictionary<string, ListenerRemoval>? LastRemoval;
        internal readonly List<Deferred> Pending = [];
        internal IPeerPump? PeerPump;
        internal LibraryRuntime Runtime => runtime;
        internal string Id => Mod.Id;
        internal LibraryManifest Declarations => Mod.Manifest.Libraries!;
        internal bool Configured, Closing;
        internal int Inside, Outstanding;
        internal bool Published => !Closing && Set.Open && Configured && !Mod.Disabled && Mod.ModContext.Alive && !Mod.ModContext.Unloading;
        internal bool Ready => Published && (!_needsPeer || runtime.PeerActive);

        bool ILibraryClient.MayReceiveEvent
        {
            get { lock (runtime._gate) return Ready; }
        }

        public bool TryEnterEvent()
        {
            lock (runtime._gate)
            {
                if (!Ready) return false;
                Inside++;
                return true;
            }
        }

        public void LeaveEvent()
        {
            lock (runtime._gate) Inside--;
        }

        internal void Configure()
        {
            using var entry = new FrameScope(new Frame(this, null, Id, LibraryRole.None, 0, true, false, 0));
            Events.Register(Mod.Instance);
            Mod.Instance.OnLoad();
            lock (runtime._gate)
            {
                if (Closing) throw new InvalidOperationException("The participant retired during setup.");
                foreach (var entryPoint in Declarations.Provides.Keys)
                {
                    if (!Members.TryGetValue(entryPoint, out var member))
                        throw new InvalidOperationException($"Missing library binding {entryPoint}. Register every provision during OnLoad.");
                    if (member.Source is { Removed: true })
                        throw new InvalidOperationException($"{entryPoint} needs its observation to remain registered at the end of setup.");
                }
                Configured = true;
            }
        }

        internal string? Close()
        {
            bool detach;
            List<(uint Sid, ulong Gen)>? toRetire = null;
            List<Member>? toSync = null;
            lock (runtime._gate)
            {
                detach = CloseLocked(ref toRetire, ref toSync);
            }
            if (toRetire is not null && runtime._gameRegistry is { } reg)
                foreach (var (sid, gen) in toRetire) reg.Retire(sid, gen);
            if (toSync is not null)
            {
                var seen = new HashSet<Member>();
                foreach (var m in toSync)
                    if (seen.Add(m)) runtime.SyncDynamicMember(m);
            }
            if (detach) DetachCatalog(Mod.ModContext);
            lock (runtime._gate)
            {
                var pending = Volatile.Read(ref Outstanding);
                return Inside == 0 && pending == 0 ? null :
                    $"library generation {Generation} has {Inside} active admissions and {pending} retiring observations";
            }
        }

        internal bool CloseLocked(ref List<(uint Sid, ulong Gen)>? toRetire, ref List<Member>? toSync)
        {
            var detach = CatalogAttached;
            CatalogAttached = false;
            if (Closing) return detach;
            Closing = true;
            if (runtime._owners.GetValueOrDefault(Id) == this) runtime._owners.Remove(Id);
            PeerPump?.Retire();
            foreach (var right in Rights.ToArray())
            {
                if (right is Link && right.Target.GameFunction && right.Target.Provider != this &&
                    right.Target.NativeGeneration != 0 && !right.Target.NativeRetired)
                    (toSync ??= []).Add(right.Target);
                right.Detach();
            }
            foreach (var member in Members.Values)
            {
                if (member.Adapter is ILibraryGameAdapterNotifier notifier)
                    notifier.SetStateObserver(null);
                if (member.GameFunction && member.NativeGeneration != 0 && !member.NativeRetired)
                {
                    member.NativeFrozen = true;
                    member.NativeRetired = true;
                    (toRetire ??= []).Add((member.NativeStableId, member.NativeGeneration));
                }
                foreach (var right in member.Rights.ToArray()) right.Detach();
                member.Grant?.Close();
                member.Release();
            }
            Members.Clear();
            Pending.Clear();
            runtime.CancelCaptures(this);
            runtime.Changed();
            return detach;
        }

        public LibraryWorld Capture() => runtime.Capture(this);
        public string? Origin => Authenticated(this) ? t_frame.Origin : null;
        public string? Caller => Authenticated(this) ? t_frame.Caller?.Id : null;
        public LibraryStatus Post(LibraryWorld world, Action<LibraryWorld> action) => runtime.Post(this, world, action);

        internal bool Owns(Delegate handler)
        {
            // Multicast and async-void handlers could execute foreign code or escape the synchronous admission.
            if (handler.GetInvocationList().Length != 1 || handler.Method.IsDefined(typeof(AsyncStateMachineAttribute), false)) return false;
            return ReferenceEquals(handler.Method.Module.Assembly, Mod.Instance.GetType().Assembly) &&
                (handler.Target is null || ReferenceEquals(handler.Target.GetType().Assembly, Mod.Instance.GetType().Assembly));
        }

        private bool Setup => Authenticated(this) && t_frame.Setup && !Configured && !Closing;

        public LibraryToken<T, R> Declare<T, R>(LibraryDescriptor key, Delegate? implementation, ILibraryRegistration? source = null) =>
            DeclareCore<T, R>(key, implementation, source, adapter: false);

        public LibraryToken<T, R> DeclareGameAdapter<T, R>(LibraryDescriptor key, Delegate implementation) =>
            DeclareCore<T, R>(key, implementation ?? throw new ArgumentNullException(nameof(implementation)), source: null, adapter: true);

        private LibraryToken<T, R> DeclareCore<T, R>(LibraryDescriptor key, Delegate? implementation, ILibraryRegistration? source, bool adapter)
        {
            if (!Setup || string.IsNullOrEmpty(key.Id) || !Declarations.Provides.TryGetValue(key.Id, out var declaration) ||
                declaration.Kind != key.Kind || declaration.Canonical != key.Contract ||
                (adapter
                    ? key.Kind != LibraryGameHooks.Kind || implementation is null || !TrustedGameAdapter(implementation)
                    : implementation is not null && !Owns(implementation)))
                throw new InvalidOperationException("Unauthorized library provision or mismatched contract. Check the owner, key and handler.");
            var member = new Member<T, R>(this, declaration, implementation);
            // Only the trusted host adapter can be polled while the runtime lock is held.
            if (adapter) member.Adapter = (ILibraryGameAdapterState)implementation!.Target!;
            lock (runtime._gate)
            {
                if (Declarations.Observations.TryGetValue(key.Id, out var expected))
                {
                    if (source is not Observation row || row.User != this || row.Removed || row.Target.Declaration.Id != expected
                        || row.Target.Provider.Closing || row.Target.Grant is null)
                        throw new InvalidOperationException($"{key.Id} requires your exact {expected} observation during setup.");
                    member.Source = row;
                }
                else if (source is not null)
                    throw new InvalidOperationException($"Declare the required observation for {key.Id} before binding it.");
                if (Declarations.Numbers.TryGetValue(key.Id, out var number))
                {
                    WeakReference<LoadedMod>? contributor = null;
                    var input = Set.Numbers.GetValueOrDefault(key.Id);
                    if ((number.DataPack ?? number.Contributor) is { } id && runtime._find?.Invoke(id) is { } loaded &&
                        (number.DataPack is null || input?.Pack?.Matches(loaded) == true) &&
                        Mod.Manifest.Dependencies.Any(d => d.Id == id && d.Range.Satisfies(loaded.Manifest.ParsedVersion)))
                        contributor = new(loaded);
                    member.Number = new(input, contributor, number.DataPack is not null);
                }
                if (!Setup || !Members.TryAdd(key.Id, member))
                    throw new InvalidOperationException($"Duplicate or late binding for {declaration.Id}.");
                return new(new Invocation<T, R>(this, member, ownerDispatch: member.GameFunction));
            }
        }

        private (Member<T, R>? Member, LibraryStatus Status, string? Why) Resolve<T, R>(LibraryDescriptor key)
        {
            if (string.IsNullOrEmpty(key.Id) || !Declarations.Uses.TryGetValue(key.Id, out var use))
                return (null, LibraryStatus.UnauthorizedOrigin, null);
            if (use.Kind != key.Kind || use.Canonical != key.Contract) return (null, LibraryStatus.ContractMismatch, null);
            var owner = runtime._owners.GetValueOrDefault(use.Owner);
            var mismatch = use.Mismatch(Mod.Manifest, owner?.Mod.Manifest);
            if (mismatch is not null) return (null, LibraryStatus.Unavailable, mismatch);
            if (owner is not { Configured: true, Closing: false } || (!Setup && !owner.Ready)
                || !owner.Members.TryGetValue(key.Id, out var target) || target.Faulted)
                return (null, LibraryStatus.Unavailable, null);
            if (use.Optional && _optionalProviders?.Contains(owner.Stamp) != true)
                return (null, LibraryStatus.Unavailable, $"Reload {Id} to use {use.Owner} after installation or replacement.");
            return target is Member<T, R> typed ? (typed, LibraryStatus.Success, null) : (null, LibraryStatus.ContractMismatch, null);
        }

        public LibraryToken<T, R> Bind<T, R>(LibraryDescriptor key)
        {
            lock (runtime._gate)
            {
                if (!Setup) return new(LibraryStatus.UnauthorizedOrigin);
                var (member, status, why) = Resolve<T, R>(key);
                if (member is null) return new(status, why);
                if (member.GameFunction)
                {
                    if (!member.HasMode(GameModes.Call))
                        return new(LibraryStatus.UnauthorizedOrigin, $"{member.Declaration.Id} does not allow direct calls.");
                }
                else if (member.Declaration.Kind != "call")
                    return new(LibraryStatus.ContractMismatch);
                return new(new Invocation<T, R>(this, member));
            }
        }

        public LibrarySubscription Subscribe<T, R>(LibraryDescriptor key, Delegate handler, PointOrder order)
        {
            if (!Authenticated(this) || !Owns(handler)) return new(LibraryStatus.UnauthorizedOrigin);
            var requested = new PointOrder { Priority = order.Priority, Before = order.Before.ToArray(), After = order.After.ToArray() };
            Member? syncTarget = null;
            LibrarySubscription result;
            lock (runtime._gate)
            {
                if (!Setup && runtime.CaptureLocked(this).Status != LibraryStatus.Success)
                    return new(LibraryStatus.UnauthorizedOrigin);
                var (member, status, why) = Resolve<T, R>(key);
                if (member is null) return new(status, why);
                if (member.GameFunction)
                {
                    if (!Setup)
                    {
                        if (LibraryExecution.InObservation)
                            return new(LibraryStatus.WrongThread);
                        if (t_frame.ReadOnly || LibraryExecution.ReadOnly)
                            return new(LibraryStatus.EffectViolation);
                        if (t_frame.Role != member.Role)
                            return new(LibraryStatus.WrongRole);
                    }
                    if (!ResolveGamePhase<T, R>(handler, out var phase, out var required, out var stageName))
                        return new(LibraryStatus.UnauthorizedOrigin, "Invalid game function hook handler.");
                    if (!member.HasMode(required))
                        return new(LibraryStatus.UnauthorizedOrigin, $"{member.Declaration.Id} does not allow {stageName} hooks.");
                    var hook = new Link(this, member, handler, requested, ++runtime._serial, phase);
                    LastRemoval?.Remove(member.Declaration.Id);
                    member.Links.Add(hook);
                    member.Reorder();
                    if (member.NativeGeneration != 0 && !member.NativeRetired) syncTarget = member;
                    result = new(hook);
                }
                else if (member.Grant is { } grant)
                {
                    if (!Setup || runtime._observations is not { } host || grant.Closed)
                        return new(LibraryStatus.UnauthorizedOrigin);
                    if (grant.Request.Entry.WeatherTimestamp)
                    {
                        if (handler is not Action<long> clock || Declarations.BindingPin != LibraryManifest.LocalPin)
                            return new(LibraryStatus.ContractMismatch);
                        var observed = new Observation(this, member, grant, host.Driver, clock, requested.Priority, ++runtime._serial);
                        runtime.Changed();
                        return new(observed);
                    }
                    if (handler is not Action<uint> receive)
                        return new(LibraryStatus.UnauthorizedOrigin);
                    var subscription = new Observation(this, member, grant, host.Driver, value => receive(checked((uint)value)),
                        requested.Priority, ++runtime._serial);
                    runtime.Changed();
                    return new(subscription);
                }
                else
                {
                    var row = new Link(this, member, handler, requested, ++runtime._serial);
                    LastRemoval?.Remove(member.Declaration.Id);
                    member.Links.Add(row);
                    member.Reorder();
                    return new(row);
                }
            }
            if (syncTarget is not null) runtime.SyncDynamicMember(syncTarget);
            return result;
        }
    }
}

internal sealed partial class ModManager
{
    // A verified host signal with a new increasing token per role and world. A joined client
    // cannot create authority by presenting a server role. A public lifecycle event supplies no evidence.
    internal void LibraryWorldChanged(LibraryRole role, ulong token, string? identity)
    {
        if (_libraries is null) return;
        var legal = role == LibraryRole.Authority ? _options.Side == ManifestSide.Server || Hosting
            : role == LibraryRole.Client && _options.Side == ManifestSide.Client && !Hosting;
        _libraries.WorldChanged(role, legal ? token : 0, legal ? identity : null);
    }
}
