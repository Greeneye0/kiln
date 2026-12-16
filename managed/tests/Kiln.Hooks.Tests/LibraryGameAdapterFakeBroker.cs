// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Kiln.Hooks.Tests;

/// <summary>
/// Faithful in-process synthetic broker implementing <see cref="ILibraryClient"/> and
/// <see cref="ILibraryGameCallbackClient"/> directly for adapter tests: models <c>gameFunction</c> declarations,
/// owner/consumer call paths, <c>Before</c> (Pass/Edit/Cancel), <c>Override</c> (latest winner, single-use
/// same-thread <see cref="LibraryOriginal{T, R}"/>), reversed <c>After</c>, read-only <c>Observe</c>
/// (including after cancellation), mode enforcement, world/role/thread checks, query non-escalation,
/// reentrancy/depth limits, fault isolation, and unload retirement.
/// </summary>
internal sealed class FakeLibraryBroker
{
    public const int DepthLimit = 32;

    public sealed class ModPeer : ILibraryClient, ILibraryGameCallbackClient
    {
        private readonly FakeLibraryBroker _broker;
        public ModContext Mod { get; }
        public object Stamp { get; } = new();
        public bool SetupActive { get; set; } = true;
        public bool Ready { get; set; } = true;
        public bool Retired { get; set; }
        public List<object> Rights { get; } = [];
        public int DefineAdapterCalls { get; set; }
        public int RunCallbackCalls { get; set; }
        public Func<LibraryRole, LibraryStatus?>? RunCallbackOverride { get; set; }

        public ModPeer(FakeLibraryBroker broker, ModContext mod)
        {
            _broker = broker;
            Mod = mod;
            mod.Libraries = new ModLibraries(this);
        }

        public bool MayReceiveEvent => Ready && !Retired;
        public bool TryEnterEvent() => Ready && !Retired;
        public void LeaveEvent() { }
        public LibraryWorld Capture() => _broker.Capture(this);
        public string? Origin => _broker.CurrentOrigin;
        public string? Caller => _broker.CurrentCaller;
        public LibraryStatus Post(LibraryWorld world, Action<LibraryWorld> action) => LibraryStatus.Unavailable;

        public LibraryStatus RunGameCallback<TCallback>(LibraryRole role, ref TCallback callback)
            where TCallback : struct, ILibraryOwnedCallback
        {
            RunCallbackCalls++;
            if (RunCallbackOverride is { } custom && custom(role) is { } forced)
                return forced;
            return _broker.RunGameCallback(this, role, ref callback);
        }

        public LibraryToken<T, R> DeclareGameAdapter<T, R>(LibraryDescriptor key, Delegate implementation)
        {
            DefineAdapterCalls++;
            if (_broker.ThrowOnDefineAdapter is { } ex) throw ex;
            return _broker.Declare<T, R>(this, key, implementation, adapter: true);
        }

        public LibraryToken<T, R> Declare<T, R>(LibraryDescriptor key, Delegate? implementation, ILibraryRegistration? source = null) =>
            _broker.Declare<T, R>(this, key, implementation, adapter: false);

        public LibraryToken<T, R> Bind<T, R>(LibraryDescriptor key) =>
            _broker.Bind<T, R>(this, key);

        public LibrarySubscription Subscribe<T, R>(LibraryDescriptor key, Delegate handler, PointOrder order) =>
            _broker.Subscribe<T, R>(this, key, handler, order);
    }

    private sealed class MemberState<T, R>
    {
        public required ModPeer Provider;
        public required string Id;
        public required string Contract;
        public required LibraryRole Role;
        public required bool IsQuery;
        public required HashSet<string> Modes;
        public required Func<T, LibraryAnswer<R>> Original;
        public readonly List<SubEntry> Before = [];
        public readonly List<SubEntry> After = [];
        public readonly List<SubEntry> Observe = [];
        public readonly List<SubEntry> Overrides = [];
        public bool Faulted;
        public long Serial;
        public int ActiveDepth;
    }

    private sealed class SubEntry : ILibraryRegistration
    {
        public required ModPeer Subscriber;
        public required Delegate Handler;
        public required int Priority;
        public required long Serial;
        public required Action<SubEntry> OnRemove;
        public bool Removed;
        public bool Disabled;

        public LibraryStatus Status => Removed ? LibraryStatus.StaleGeneration : Disabled ? LibraryStatus.ProviderFault : LibraryStatus.Success;

        public void Dispose()
        {
            if (Removed) return;
            Removed = true;
            OnRemove(this);
        }
    }

    private sealed class InvocationHandle<T, R>(
        FakeLibraryBroker broker,
        ModPeer caller,
        MemberState<T, R> member,
        bool isSource) : ILibraryInvocation<T, R>
    {
        public LibraryStatus Status
        {
            get
            {
                if (caller.Retired || member.Provider.Retired) return LibraryStatus.StaleGeneration;
                if (member.Faulted) return LibraryStatus.Unavailable;
                if (!caller.Ready || !member.Provider.Ready) return LibraryStatus.Pending;
                return LibraryStatus.Success;
            }
        }

        public LibraryResult<R> Run(LibraryWorld world, T input, R initial, ILibraryProduct? product = null) =>
            broker.Dispatch(caller, member, isSource, world, input);
    }

    private sealed class OriginalCallback<T, R>(Func<T, LibraryAnswer<R>> invoke) : ILibraryOriginal<T, R>
    {
        public LibraryAnswer<R> Invoke(T request) => invoke(request);
    }

    private sealed class FakeBackend(IKilnBackend inner, bool isTickThread, bool onServerWorldThread) : IKilnBackend
    {
        public string Version => inner.Version;
        public bool IsTickThread => isTickThread;
        public bool OnServerWorldThread => onServerWorldThread;
        public bool HasFeature(string name) => inner.HasFeature(name);
        public void Log(ulong owner, LogLevel level, string text) => inner.Log(owner, level, text);
        public nint Service(string name, uint minVersion) => inner.Service(name, minVersion);
        public ulong OwnerCreate(string id) => inner.OwnerCreate(id);
        public bool CanRevokeOwners => inner.CanRevokeOwners;
        public void OwnerRevoke(ulong owner) => inner.OwnerRevoke(owner);
    }

    private sealed class BackendScope : IDisposable
    {
        private readonly IKilnBackend _previous;
        public BackendScope(IKilnBackend replacement)
        {
            _previous = Backend.Current;
            Backend.Current = replacement;
        }
        public void Dispose() => Backend.Current = _previous;
    }

    private readonly Dictionary<string, object> _members = new(StringComparer.Ordinal);
    private readonly Dictionary<LibraryRole, (long Epoch, int ThreadId, bool Active)> _worlds = new()
    {
        [LibraryRole.Authority] = (1, Environment.CurrentManagedThreadId, true),
        [LibraryRole.Client] = (1, Environment.CurrentManagedThreadId, true),
    };

    [ThreadStatic] private static int t_depth;
    [ThreadStatic] private static string? t_origin;
    [ThreadStatic] private static string? t_caller;
    [ThreadStatic] private static bool t_verified;
    [ThreadStatic] private static ModPeer? t_owner;
    [ThreadStatic] private static LibraryRole t_role;
    [ThreadStatic] private static long t_epoch;
    [ThreadStatic] private static bool t_readOnly;

    public string? CurrentOrigin => t_origin;
    public string? CurrentCaller => t_caller;
    public Exception? ThrowOnDefineAdapter { get; set; }
    public List<(string Owner, string Id, LibraryStatus Status)> Faults { get; } = [];
    public int DispatchCount { get; private set; }

    public static ModContext CreateMod(string id, ModSide side, bool advanced = true, ulong owner = 0)
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "no-such-mod-folder", id);
        var info = new ModInfo(id, id, "1.0.0", dir) { Side = side, Advanced = advanced };
        return HostAccess.CreateContext(info, owner, dir);
    }

    public static IDisposable WithBackend(bool isTickThread, bool onServerWorldThread) =>
        new BackendScope(new FakeBackend(Backend.Current, isTickThread, onServerWorldThread));

    public static IDisposable EnterObservation() => new LibraryExecution.Observation();

    public static IDisposable EnterTaskScope(ModContext mod, bool onTick, WorldKind world)
    {
        var run = (TaskRun)RuntimeHelpers.GetUninitializedObject(typeof(TaskRun));
        typeof(TaskRun).GetField("Mod", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(run, mod);
        return TaskExecutionScope.Enter(run, onTick, mod.Scheduler.SynchronizationContext, world);
    }

    public ModPeer RegisterMod(ModContext mod) => new(this, mod);

    public void SetWorld(LibraryRole role, long epoch, int threadId, bool active = true) =>
        _worlds[role] = (epoch, threadId, active);

    public void AdvanceWorld(LibraryRole role)
    {
        var cur = _worlds[role];
        _worlds[role] = (cur.Epoch + 1, cur.ThreadId, cur.Active);
    }

    public void ClearDeclarationsForGcTest(ModPeer peer)
    {
        _members.Clear();
        peer.Rights.Clear();
    }

    public T RunAsTick<T>(ModPeer peer, LibraryRole role, Func<LibraryWorld, T> action, bool readOnly = false)
    {
        var w = _worlds[role];
        var world = new LibraryWorld(LibraryStatus.Success, peer.Stamp, w.Epoch, role);
        var prevVerified = t_verified;
        var prevOwner = t_owner;
        var prevOrigin = t_origin;
        var prevCaller = t_caller;
        var prevRole = t_role;
        var prevEpoch = t_epoch;
        var prevReadOnly = t_readOnly;
        var prevApiReadOnly = LibraryExecution.ReadOnly;
        var prevMod = HostAccess.Current;
        t_verified = true;
        t_owner = peer;
        t_origin = peer.Mod.Info.Id;
        t_caller = null;
        t_role = role;
        t_epoch = w.Epoch;
        t_readOnly = readOnly;
        LibraryExecution.ReadOnly = readOnly;
        HostAccess.Current = peer.Mod;
        try { return action(world); }
        finally
        {
            t_verified = prevVerified;
            t_owner = prevOwner;
            t_origin = prevOrigin;
            t_caller = prevCaller;
            t_role = prevRole;
            t_epoch = prevEpoch;
            t_readOnly = prevReadOnly;
            LibraryExecution.ReadOnly = prevApiReadOnly;
            HostAccess.Current = prevMod;
        }
    }

    public void RunAsTick(ModPeer peer, LibraryRole role, Action<LibraryWorld> action, bool readOnly = false) =>
        RunAsTick<object?>(peer, role, w => { action(w); return null; }, readOnly);

    private LibraryWorld Capture(ModPeer peer)
    {
        if (peer.Retired) return new(LibraryStatus.StaleGeneration);
        if (!t_verified || !ReferenceEquals(t_owner, peer))
            return new(LibraryStatus.UnauthorizedOrigin);
        if (!peer.Ready || t_role == LibraryRole.None)
            return new(LibraryStatus.Pending);
        var w = _worlds[t_role];
        if (!w.Active) return new(LibraryStatus.Pending);
        if (w.Epoch != t_epoch) return new(LibraryStatus.StaleGeneration);
        if (w.ThreadId != Environment.CurrentManagedThreadId)
            return new(LibraryStatus.WrongThread);
        return new(LibraryStatus.Success, peer.Stamp, w.Epoch, t_role);
    }

    private LibraryStatus RunGameCallback<TCallback>(ModPeer peer, LibraryRole role, ref TCallback callback)
        where TCallback : struct, ILibraryOwnedCallback
    {
        if (peer.Retired) return LibraryStatus.StaleGeneration;
        if (!peer.Ready) return LibraryStatus.Pending;
        if (t_depth >= DepthLimit) return LibraryStatus.DepthExceeded;
        var w = _worlds[role];
        if (!w.Active) return LibraryStatus.Pending;
        if (w.ThreadId != Environment.CurrentManagedThreadId) return LibraryStatus.WrongThread;
        if (t_depth > 0 && t_role != role) return LibraryStatus.WrongRole;

        var prevVerified = t_verified;
        var prevOwner = t_owner;
        var prevOrigin = t_origin;
        var prevCaller = t_caller;
        var prevRole = t_role;
        var prevEpoch = t_epoch;
        var prevReadOnly = t_readOnly;
        var prevApiReadOnly = LibraryExecution.ReadOnly;
        var prevMod = HostAccess.Current;

        var inheritedReadOnly = t_readOnly || prevApiReadOnly;
        t_verified = true;
        t_owner = peer;
        t_origin = t_depth > 0 ? t_origin : peer.Mod.Info.Id;
        t_caller = t_depth > 0 ? prevOwner?.Mod.Info.Id : null;
        t_role = role;
        t_epoch = w.Epoch;
        t_readOnly = inheritedReadOnly;
        LibraryExecution.ReadOnly = inheritedReadOnly;
        HostAccess.Current = peer.Mod;
        try
        {
            var world = new LibraryWorld(LibraryStatus.Success, peer.Stamp, w.Epoch, role);
            callback.Invoke(world);
            return LibraryStatus.Success;
        }
        finally
        {
            t_verified = prevVerified;
            t_owner = prevOwner;
            t_origin = prevOrigin;
            t_caller = prevCaller;
            t_role = prevRole;
            t_epoch = prevEpoch;
            t_readOnly = prevReadOnly;
            LibraryExecution.ReadOnly = prevApiReadOnly;
            HostAccess.Current = prevMod;
        }
    }

    private LibraryToken<T, R> Declare<T, R>(ModPeer peer, LibraryDescriptor key, Delegate? implementation, bool adapter)
    {
        if (!peer.SetupActive || peer.Retired)
            throw new InvalidOperationException("No authorized library setup is active.");
        if (key.Kind != LibraryGameHooks.Kind || implementation is not Func<T, LibraryAnswer<R>> orig)
            throw new InvalidOperationException("Unsupported declaration.");
        if (!adapter && implementation.Method.Module.Assembly == typeof(LibraryGameAdapter).Assembly)
            throw new InvalidOperationException("Unauthorized library provision: Kiln.Hooks delegate must use DefineGameAdapter.");
        if (_members.ContainsKey(key.Id))
            throw new InvalidOperationException($"Duplicate binding for {key.Id}.");

        var (role, isQuery, modes) = ParseContract(key.Contract);
        var state = new MemberState<T, R>
        {
            Provider = peer,
            Id = key.Id,
            Contract = key.Contract,
            Role = role,
            IsQuery = isQuery,
            Modes = modes,
            Original = orig,
        };
        _members[key.Id] = state;
        var handle = new InvocationHandle<T, R>(this, peer, state, isSource: true);
        peer.Rights.Add(handle);
        return new(handle);
    }

    private LibraryToken<T, R> Bind<T, R>(ModPeer peer, LibraryDescriptor key)
    {
        if (key.Kind != LibraryGameHooks.Kind || !_members.TryGetValue(key.Id, out var raw))
            return new(LibraryStatus.Unavailable);
        if (raw is not MemberState<T, R> member || member.Contract != key.Contract)
            return new(LibraryStatus.ContractMismatch);
        if (!member.Modes.Contains("call"))
            return new(LibraryStatus.UnauthorizedOrigin);
        var handle = new InvocationHandle<T, R>(this, peer, member, isSource: false);
        peer.Rights.Add(handle);
        return new(handle);
    }

    private LibrarySubscription Subscribe<T, R>(ModPeer peer, LibraryDescriptor key, Delegate handler, PointOrder order)
    {
        if (key.Kind != LibraryGameHooks.Kind || !_members.TryGetValue(key.Id, out var raw) || raw is not MemberState<T, R> member)
            return new(LibraryStatus.Unavailable);
        if (member.Contract != key.Contract)
            return new(LibraryStatus.ContractMismatch);

        List<SubEntry> target;
        string neededMode;
        if (handler is Func<T, LibraryGameChange<T, R>>) { target = member.Before; neededMode = "before"; }
        else if (handler is Func<T, LibraryOriginal<T, R>, LibraryAnswer<R>>) { target = member.Overrides; neededMode = "override"; }
        else if (handler is LibraryGameAfter<T, R>) { target = member.After; neededMode = "after"; }
        else if (handler is LibraryGameObserve<T, R>) { target = member.Observe; neededMode = "observe"; }
        else return new(LibraryStatus.UnauthorizedOrigin);

        if (!member.Modes.Contains(neededMode))
            return new(LibraryStatus.UnauthorizedOrigin);

        var entry = new SubEntry
        {
            Subscriber = peer,
            Handler = handler,
            Priority = order.Priority,
            Serial = ++member.Serial,
            OnRemove = e => target.Remove(e),
        };
        target.Add(entry);
        peer.Rights.Add(entry);
        return new(entry);
    }

    private LibraryResult<R> Dispatch<T, R>(ModPeer caller, MemberState<T, R> member, bool isSource, LibraryWorld world, T input)
    {
        if (caller.Retired || member.Provider.Retired)
            return new(LibraryStatus.StaleGeneration);
        if (member.Faulted)
            return new(LibraryStatus.Unavailable);
        if (!caller.Ready || !member.Provider.Ready)
            return new(LibraryStatus.Pending);
        if (!isSource && !member.Modes.Contains("call"))
            return new(LibraryStatus.UnauthorizedOrigin);
        if (!member.IsQuery && (t_readOnly || LibraryExecution.ReadOnly))
            return new(LibraryStatus.EffectViolation);

        var actual = Capture(caller);
        if (actual.Status != LibraryStatus.Success)
            return new(actual.Status);
        if (world.Status != LibraryStatus.Success)
            return new(world.Status);
        if (!actual.Equals(world))
            return new(LibraryStatus.StaleGeneration);
        if (member.Role != world.Role)
            return new(LibraryStatus.WrongRole);
        if (t_depth >= DepthLimit)
            return new(LibraryStatus.DepthExceeded);
        if (member.ActiveDepth > 0)
            return new(LibraryStatus.Reentrant);

        DispatchCount++;
        member.ActiveDepth++;
        t_depth++;
        var prevOwner = t_owner;
        var prevCaller = t_caller;
        var prevReadOnly = t_readOnly;
        var prevApiReadOnly = LibraryExecution.ReadOnly;
        var prevMod = HostAccess.Current;
        var entered = false;
        try
        {
            t_readOnly = prevReadOnly || member.IsQuery;
            LibraryExecution.ReadOnly = t_readOnly;

            var effectiveRequest = input;
            var beforeSnapshot = member.Before
                .Where(e => !e.Removed && !e.Disabled && !e.Subscriber.Retired && e.Subscriber.Ready)
                .OrderByDescending(e => e.Priority)
                .ThenBy(e => e.Subscriber.Mod.Info.Id, StringComparer.Ordinal)
                .ThenBy(e => e.Serial)
                .ToArray();

            foreach (var sub in beforeSnapshot)
            {
                if (sub.Removed || sub.Disabled || sub.Subscriber.Retired) continue;
                entered = true;
                LibraryGameChange<T, R> change;
                try
                {
                    t_owner = sub.Subscriber;
                    t_caller = member.Provider.Mod.Info.Id;
                    HostAccess.Current = sub.Subscriber.Mod;
                    change = ((Func<T, LibraryGameChange<T, R>>)sub.Handler)(effectiveRequest);
                }
                catch (Exception)
                {
                    sub.Disabled = true;
                    Faults.Add((sub.Subscriber.Mod.Info.Id, member.Id, LibraryStatus.ProviderFault));
                    continue;
                }

                if (change.Verdict == LibraryGameVerdict.Edit)
                {
                    if (!member.Modes.Contains("edit"))
                    {
                        sub.Disabled = true;
                        Faults.Add((sub.Subscriber.Mod.Info.Id, member.Id, LibraryStatus.InvalidResponse));
                        continue;
                    }
                    effectiveRequest = change.Request;
                }
                else if (change.Verdict == LibraryGameVerdict.Cancel)
                {
                    if (!member.Modes.Contains("cancel"))
                    {
                        sub.Disabled = true;
                        Faults.Add((sub.Subscriber.Mod.Info.Id, member.Id, LibraryStatus.InvalidResponse));
                        continue;
                    }
                    RunObserve(member, effectiveRequest, change.Reply);
                    return new(LibraryStatus.Success, change.Reply);
                }
            }

            var winningOverride = member.Overrides
                .Where(e => !e.Removed && !e.Disabled && !e.Subscriber.Retired && e.Subscriber.Ready)
                .LastOrDefault();

            LibraryResult<R> coreResult;
            if (winningOverride is not null)
            {
                var origCalled = false;
                var origThread = Environment.CurrentManagedThreadId;
                var origOpen = true;
                LibraryAnswer<R> origAnswer = default;
                var origFaulted = false;

                LibraryAnswer<R> InvokeOriginalOnce(T req)
                {
                    if (!origOpen || origCalled || Environment.CurrentManagedThreadId != origThread ||
                        !ReferenceEquals(t_owner, winningOverride.Subscriber))
                        return default;
                    origCalled = true;
                    var savedOwner = t_owner;
                    var savedCaller = t_caller;
                    var savedMod = HostAccess.Current;
                    try
                    {
                        t_owner = member.Provider;
                        t_caller = winningOverride.Subscriber.Mod.Info.Id;
                        HostAccess.Current = member.Provider.Mod;
                        origAnswer = member.Original(req);
                        return origAnswer;
                    }
                    catch (Exception)
                    {
                        origFaulted = true;
                        member.Faulted = true;
                        Faults.Add((member.Provider.Mod.Info.Id, member.Id, LibraryStatus.ProviderFault));
                        return default;
                    }
                    finally
                    {
                        t_owner = savedOwner;
                        t_caller = savedCaller;
                        HostAccess.Current = savedMod;
                    }
                }

                var originalProxy = new OriginalCallback<T, R>(InvokeOriginalOnce);
                var originalHandle = new LibraryOriginal<T, R>(originalProxy);
                entered = true;
                LibraryAnswer<R> overrideAnswer;
                try
                {
                    t_owner = winningOverride.Subscriber;
                    t_caller = member.Provider.Mod.Info.Id;
                    HostAccess.Current = winningOverride.Subscriber.Mod;
                    overrideAnswer = ((Func<T, LibraryOriginal<T, R>, LibraryAnswer<R>>)winningOverride.Handler)(effectiveRequest, originalHandle);
                }
                catch (Exception)
                {
                    winningOverride.Disabled = true;
                    Faults.Add((winningOverride.Subscriber.Mod.Info.Id, member.Id, LibraryStatus.ProviderFault));
                    return origCalled && !origFaulted && origAnswer.TryGetValue(out var origVal)
                        ? new(LibraryStatus.ProviderFault, origVal, interrupted: true)
                        : new(LibraryStatus.ProviderFault, interrupted: true);
                }
                finally
                {
                    origOpen = false;
                    GC.KeepAlive(originalProxy);
                }

                if (origFaulted)
                    return new(LibraryStatus.ProviderFault, interrupted: true);

                if (overrideAnswer.TryGetValue(out var ovVal))
                    coreResult = new(LibraryStatus.Success, ovVal);
                else if (overrideAnswer.IsRejected())
                    coreResult = new(LibraryStatus.Rejected);
                else
                {
                    winningOverride.Disabled = true;
                    Faults.Add((winningOverride.Subscriber.Mod.Info.Id, member.Id, LibraryStatus.InvalidResponse));
                    return new(LibraryStatus.InvalidResponse, interrupted: true);
                }
            }
            else
            {
                entered = true;
                LibraryAnswer<R> answer;
                try
                {
                    t_owner = member.Provider;
                    t_caller = caller.Mod.Info.Id;
                    HostAccess.Current = member.Provider.Mod;
                    answer = member.Original(effectiveRequest);
                }
                catch (Exception)
                {
                    member.Faulted = true;
                    Faults.Add((member.Provider.Mod.Info.Id, member.Id, LibraryStatus.ProviderFault));
                    return new(LibraryStatus.ProviderFault, interrupted: true);
                }

                if (answer.TryGetValue(out var val))
                    coreResult = new(LibraryStatus.Success, val);
                else if (answer.IsRejected())
                    coreResult = new(LibraryStatus.Rejected);
                else
                {
                    member.Faulted = true;
                    Faults.Add((member.Provider.Mod.Info.Id, member.Id, LibraryStatus.InvalidResponse));
                    return new(LibraryStatus.InvalidResponse, interrupted: true);
                }
            }

            if (coreResult.Succeeded)
            {
                var afterSnapshot = member.After
                    .Where(e => !e.Removed && !e.Disabled && !e.Subscriber.Retired && e.Subscriber.Ready)
                    .OrderByDescending(e => e.Priority)
                    .ThenBy(e => e.Subscriber.Mod.Info.Id, StringComparer.Ordinal)
                    .ThenBy(e => e.Serial)
                    .Reverse()
                    .ToArray();

                foreach (var sub in afterSnapshot)
                {
                    if (sub.Removed || sub.Disabled || sub.Subscriber.Retired) continue;
                    try
                    {
                        t_owner = sub.Subscriber;
                        t_caller = member.Provider.Mod.Info.Id;
                        HostAccess.Current = sub.Subscriber.Mod;
                        ((LibraryGameAfter<T, R>)sub.Handler)(effectiveRequest, coreResult.Value);
                    }
                    catch (Exception)
                    {
                        sub.Disabled = true;
                        Faults.Add((sub.Subscriber.Mod.Info.Id, member.Id, LibraryStatus.ProviderFault));
                    }
                }

                RunObserve(member, effectiveRequest, coreResult.Value);
            }

            if (_worlds[world.Role].Epoch != world.Epoch)
                return new(LibraryStatus.StaleGeneration, interrupted: entered);

            return coreResult;
        }
        finally
        {
            member.ActiveDepth--;
            t_depth--;
            t_owner = prevOwner;
            t_caller = prevCaller;
            t_readOnly = prevReadOnly;
            LibraryExecution.ReadOnly = prevApiReadOnly;
            HostAccess.Current = prevMod;
        }
    }

    private void RunObserve<T, R>(MemberState<T, R> member, T request, R reply)
    {
        var observeSnapshot = member.Observe
            .Where(e => !e.Removed && !e.Disabled && !e.Subscriber.Retired && e.Subscriber.Ready)
            .OrderByDescending(e => e.Priority)
            .ThenBy(e => e.Subscriber.Mod.Info.Id, StringComparer.Ordinal)
            .ThenBy(e => e.Serial)
            .ToArray();

        var prevReadOnly = t_readOnly;
        var prevApiReadOnly = LibraryExecution.ReadOnly;
        t_readOnly = true;
        LibraryExecution.ReadOnly = true;
        try
        {
            foreach (var sub in observeSnapshot)
            {
                if (sub.Removed || sub.Disabled || sub.Subscriber.Retired) continue;
                try
                {
                    t_owner = sub.Subscriber;
                    t_caller = member.Provider.Mod.Info.Id;
                    HostAccess.Current = sub.Subscriber.Mod;
                    ((LibraryGameObserve<T, R>)sub.Handler)(request, reply);
                }
                catch (Exception)
                {
                    sub.Disabled = true;
                    Faults.Add((sub.Subscriber.Mod.Info.Id, member.Id, LibraryStatus.ProviderFault));
                }
            }
        }
        finally
        {
            t_readOnly = prevReadOnly;
            LibraryExecution.ReadOnly = prevApiReadOnly;
        }
    }

    private static (LibraryRole Role, bool IsQuery, HashSet<string> Modes) ParseContract(string contract)
    {
        using var doc = JsonDocument.Parse(contract);
        var root = doc.RootElement;
        var role = root.GetProperty("role").GetString() == "client" ? LibraryRole.Client : LibraryRole.Authority;
        var isQuery = root.GetProperty("effect").GetString() == "query";
        var modes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in root.GetProperty("modes").EnumerateArray())
            modes.Add(item.GetString()!);
        return (role, isQuery, modes);
    }
}
