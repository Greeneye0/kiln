// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;

namespace Kiln.Host;

internal sealed partial class LibraryRuntime
{
    [Flags]
    internal enum GameModes : byte
    {
        None = 0,
        After = 1 << 0,
        Before = 1 << 1,
        Call = 1 << 2,
        Cancel = 1 << 3,
        Edit = 1 << 4,
        Observe = 1 << 5,
        Override = 1 << 6,
    }

    internal enum GamePhase : byte
    {
        None = 0,
        Before = 1,
        Override = 2,
        After = 3,
        Observe = 4,
    }

    internal readonly record struct GameSnapshot(Link[] Before, Link[] Overrides, Link[] After, Link[] Observe);

    internal static GameModes ParseGameModes(JsonElement definition, out string[] modeNames)
    {
        if (!definition.TryGetProperty("modes", out var array) || array.ValueKind != JsonValueKind.Array ||
            array.GetArrayLength() is < 1 or > 7)
            throw new InvalidDataException("ContractMismatch: invalid gameFunction modes.");

        var mask = GameModes.None;
        var names = new List<string>(array.GetArrayLength());
        string? prior = null;
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } name ||
                string.CompareOrdinal(prior, name) >= 0)
                throw new InvalidDataException("ContractMismatch: invalid, repeated or unordered gameFunction modes.");
            var bit = name switch
            {
                "after" => GameModes.After,
                "before" => GameModes.Before,
                "call" => GameModes.Call,
                "cancel" => GameModes.Cancel,
                "edit" => GameModes.Edit,
                "observe" => GameModes.Observe,
                "override" => GameModes.Override,
                _ => GameModes.None,
            };
            if (bit == GameModes.None || (mask & bit) != 0)
                throw new InvalidDataException($"ContractMismatch: unsupported gameFunction mode '{name}'.");
            mask |= bit;
            names.Add(name);
            prior = name;
        }
        if ((mask & (GameModes.Cancel | GameModes.Edit)) != 0 && (mask & GameModes.Before) == 0)
            throw new InvalidDataException("ContractMismatch: cancel and edit require before mode.");
        modeNames = names.ToArray();
        return mask;
    }

    private static bool ResolveGamePhase<T, R>(Delegate handler, out GamePhase phase, out GameModes required, out string name)
    {
        switch (handler)
        {
            case Func<T, LibraryGameChange<T, R>>:
                phase = GamePhase.Before; required = GameModes.Before; name = "before"; return true;
            case Func<T, LibraryOriginal<T, R>, LibraryAnswer<R>>:
                phase = GamePhase.Override; required = GameModes.Override; name = "override"; return true;
            case LibraryGameAfter<T, R>:
                phase = GamePhase.After; required = GameModes.After; name = "after"; return true;
            case LibraryGameObserve<T, R>:
                phase = GamePhase.Observe; required = GameModes.Observe; name = "observe"; return true;
            default:
                phase = GamePhase.None; required = GameModes.None; name = ""; return false;
        }
    }

    // Only the internal hook adapter classes in the host-context Kiln.Hooks assembly may use DeclareGameAdapter.
    // Ordinary mod delegates and caller-supplied delegates from any other assembly or ALC are rejected.
    internal static bool TrustedGameAdapter(Delegate handler)
    {
        if (handler.GetInvocationList().Length != 1 || handler.Method.IsDefined(typeof(AsyncStateMachineAttribute), false))
            return false;
        var method = handler.Method;
        if (!method.IsPrivate || !string.Equals(method.Name, "InvokeOriginal", StringComparison.Ordinal))
            return false;
        var assembly = method.Module.Assembly;
        if (assembly.IsCollectible || assembly.IsDynamic ||
            !string.Equals(assembly.GetName().Name, "Kiln.Hooks", StringComparison.Ordinal) ||
            AssemblyLoadContext.GetLoadContext(assembly) != AssemblyLoadContext.GetLoadContext(typeof(LibraryRuntime).Assembly))
            return false;
        if (handler.Target is not ILibraryGameAdapterState || method.DeclaringType is not { Namespace: "Kiln", IsGenericType: true } declaring ||
            !ReferenceEquals(declaring.Assembly, assembly) || !ReferenceEquals(handler.Target.GetType(), declaring))
            return false;
        var genericName = declaring.GetGenericTypeDefinition().Name;
        return genericName is "LibraryGameAdapter`2" or "LibraryGameBridge`2";
    }

    private void PublishCatalog(List<Participant> toAttach)
    {
        foreach (var owner in toAttach)
        {
            LibraryGameCatalog.Attach(owner.Mod.ModContext, owner.SnapshotGameFunctions);
            bool detach;
            lock (_gate)
            {
                detach = owner.Closing;
                if (detach) owner.CatalogAttached = false;
            }
            if (detach) LibraryGameCatalog.Detach(owner.Mod.ModContext);
        }
    }

    private static void DetachCatalog(ModContext context) => LibraryGameCatalog.Detach(context);

    private void DisableGameLink(Link link, Member member, LibraryStatus status)
    {
        lock (_gate)
        {
            link.Disable(status);
            CancelCaptures(link);
            Changed();
        }
        ReportManagedFault(link.User.Mod, member.Declaration.Id, status);
    }

    private LibraryStatus CheckGameStepLocked(Member member, ref Participant? admitted)
    {
        if (admitted is not null)
        {
            admitted.Inside--;
            admitted = null;
        }
        if (t_frame.Inputs is { Current: false }) return LibraryStatus.Unavailable;
        if (!member.Provider.Ready || WorldFor(member.Role).Epoch != t_frame.Epoch ||
            t_frame.Path is { Current: false } || CheckCallPath() != LibraryStatus.Success)
            return LibraryStatus.StaleGeneration;
        if (member.Faulted) return LibraryStatus.Unavailable;
        return member.AdapterStatus;
    }

    private LibraryResult<R> RunGameFunction<T, R>(Invocation<T, R> right, Member<T, R> member,
        Func<T, LibraryAnswer<R>> implementation, GameSnapshot snapshot, T input,
        ref bool entered, ref Participant? admitted)
    {
        var current = input;
        var cancelled = false;
        var hasReply = false;
        R finalReply = default!;

        // 1. Before hooks (priority DESC, serial ASC)
        foreach (var link in snapshot.Before)
        {
            Func<T, LibraryGameChange<T, R>>? handler;
            lock (_gate)
            {
                var step = CheckGameStepLocked(member, ref admitted);
                if (step != LibraryStatus.Success) return new(step, interrupted: entered);
                if (link.Removed || !link.User.Ready || link.Handler is not Func<T, LibraryGameChange<T, R>> typed)
                    continue;
                handler = typed;
                link.Calls++;
                admitted = link.User;
                admitted.Inside++;
                entered = true;
            }

            var visit = new BeforeWork<T, R>(member, link, handler, current);
            OwnedWork<BeforeWork<T, R>>.Invoke(link.User, ref visit);

            if (visit.Threw)
            {
                DisableGameLink(link, member, LibraryStatus.ProviderFault);
                continue;
            }

            switch (visit.Change.Verdict)
            {
                case LibraryGameVerdict.Pass:
                    break;
                case LibraryGameVerdict.Edit:
                    if (member.HasMode(GameModes.Edit) && member.ValidInput(visit.Change.Request))
                        current = visit.Change.Request;
                    else
                        DisableGameLink(link, member, LibraryStatus.InvalidResponse);
                    break;
                case LibraryGameVerdict.Cancel:
                    if (member.HasMode(GameModes.Cancel) && member.ValidValue!(visit.Change.Reply))
                    {
                        cancelled = true;
                        finalReply = visit.Change.Reply;
                        hasReply = true;
                    }
                    else
                        DisableGameLink(link, member, LibraryStatus.InvalidResponse);
                    break;
                default:
                    DisableGameLink(link, member, LibraryStatus.InvalidResponse);
                    break;
            }

            if (cancelled) break;
        }

        // 2. Winning override (latest eligible in registration order) or direct original
        if (!cancelled)
        {
            Link? winner = null;
            Func<T, LibraryOriginal<T, R>, LibraryAnswer<R>>? winnerHandler = null;
            lock (_gate)
            {
                var step = CheckGameStepLocked(member, ref admitted);
                if (step != LibraryStatus.Success) return new(step, interrupted: entered);
                for (var i = snapshot.Overrides.Length - 1; i >= 0; --i)
                {
                    var candidate = snapshot.Overrides[i];
                    if (candidate.Removed || !candidate.User.Ready ||
                        candidate.Handler is not Func<T, LibraryOriginal<T, R>, LibraryAnswer<R>> typed)
                        continue;
                    winner = candidate;
                    winnerHandler = typed;
                    winner.Calls++;
                    admitted = winner.User;
                    admitted.Inside++;
                    entered = true;
                    break;
                }
            }

            if (winner is not null && winnerHandler is not null)
            {
                var gate = new OriginalGate<T, R>(this, right, member, implementation, winner, Environment.CurrentManagedThreadId);
                var handle = new LibraryOriginal<T, R>(gate);
                var visit = new OverrideWork<T, R>(member, winner, winnerHandler, current, handle, gate);
                try
                {
                    OwnedWork<OverrideWork<T, R>>.Invoke(winner.User, ref visit);
                }
                finally
                {
                    gate.Close();
                    GC.KeepAlive(gate);
                }

                // A provider failure during original.Invoke outranks any override answer.
                if (gate.OriginalStatus is LibraryStatus.ProviderFault or LibraryStatus.InvalidResponse)
                {
                    if (visit.Threw) DisableGameLink(winner, member, LibraryStatus.ProviderFault);
                    return new(gate.OriginalStatus);
                }
                if (gate.OriginalEntered && gate.OriginalStatus is not (LibraryStatus.Success or LibraryStatus.Rejected))
                {
                    if (visit.Threw) DisableGameLink(winner, member, LibraryStatus.ProviderFault);
                    return new(gate.OriginalStatus, interrupted: entered);
                }

                if (!visit.Threw && visit.Answer.Status == LibraryStatus.Rejected)
                    return new(LibraryStatus.Rejected);

                if (!visit.Threw && visit.Answer.Status == LibraryStatus.Success && member.ValidValue!(visit.Answer.Value))
                {
                    finalReply = visit.Answer.Value;
                    hasReply = true;
                }
                else
                {
                    // Do not fault an innocent override when original.Invoke returned default because the
                    // world, inputs, provider, call path or this subscription retired during the override.
                    if (!visit.Threw && visit.Answer.Status == LibraryStatus.Unavailable)
                    {
                        LibraryStatus lifecycle;
                        lock (_gate)
                        {
                            if (t_frame.Inputs is { Current: false } || member.Faulted)
                                lifecycle = LibraryStatus.Unavailable;
                            else if (winner.Removed || !winner.User.Ready || !member.Provider.Ready ||
                                WorldFor(member.Role).Epoch != t_frame.Epoch ||
                                t_frame.Path is { Current: false } || CheckCallPath() != LibraryStatus.Success)
                                lifecycle = LibraryStatus.StaleGeneration;
                            else
                                lifecycle = LibraryStatus.Success;
                        }
                        if (lifecycle != LibraryStatus.Success)
                            return new(lifecycle, interrupted: entered);
                    }

                    // Override threw or returned an invalid reply: disable this override link once.
                    DisableGameLink(winner, member, visit.Threw ? LibraryStatus.ProviderFault : LibraryStatus.InvalidResponse);
                    if (gate.OriginalEntered)
                    {
                        // Preserve once-only original without re-invoking the provider.
                        if (gate.OriginalStatus == LibraryStatus.Success)
                        {
                            finalReply = gate.OriginalValue;
                            hasReply = true;
                        }
                        else if (gate.OriginalStatus == LibraryStatus.Rejected)
                            return new(LibraryStatus.Rejected);
                        else
                            return new(gate.OriginalStatus, interrupted: entered);
                    }
                    else
                    {
                        // Original has not run yet: fall back once to provider's original.
                        lock (_gate)
                        {
                            var step = CheckGameStepLocked(member, ref admitted);
                            if (step != LibraryStatus.Success) return new(step, interrupted: entered);
                        }
                        var direct = InvokeOriginalDirect(member, implementation, current, ref entered, out finalReply, out hasReply);
                        if (direct is { } failedDirect) return failedDirect;
                    }
                }
            }
            else
            {
                var direct = InvokeOriginalDirect(member, implementation, current, ref entered, out finalReply, out hasReply);
                if (direct is { } failedDirect) return failedDirect;
            }
        }

        // 3. After hooks (priority ASC, serial DESC — reverse of Before; skipped on cancel/reject/fault)
        if (!cancelled && hasReply)
        {
            foreach (var link in snapshot.After)
            {
                LibraryGameAfter<T, R>? handler;
                lock (_gate)
                {
                    var step = CheckGameStepLocked(member, ref admitted);
                    if (step != LibraryStatus.Success) return new(step, interrupted: entered);
                    if (link.Removed || !link.User.Ready || link.Handler is not LibraryGameAfter<T, R> typed)
                        continue;
                    handler = typed;
                    link.Calls++;
                    admitted = link.User;
                    admitted.Inside++;
                    entered = true;
                }

                var visit = new AfterWork<T, R>(member, link, handler, current, finalReply);
                OwnedWork<AfterWork<T, R>>.Invoke(link.User, ref visit);
                if (visit.Threw) DisableGameLink(link, member, LibraryStatus.ProviderFault);
            }
        }

        // 4. Observe hooks (priority DESC, serial ASC; always read-only; runs on normal, override, and valid cancel)
        if (hasReply)
        {
            foreach (var link in snapshot.Observe)
            {
                LibraryGameObserve<T, R>? handler;
                lock (_gate)
                {
                    var step = CheckGameStepLocked(member, ref admitted);
                    if (step != LibraryStatus.Success) return new(step, interrupted: entered);
                    if (link.Removed || !link.User.Ready || link.Handler is not LibraryGameObserve<T, R> typed)
                        continue;
                    handler = typed;
                    link.Calls++;
                    admitted = link.User;
                    admitted.Inside++;
                    entered = true;
                }

                var visit = new ObserveWork<T, R>(member, link, handler, current, finalReply);
                OwnedWork<ObserveWork<T, R>>.Invoke(link.User, ref visit);
                if (visit.Threw) DisableGameLink(link, member, LibraryStatus.ProviderFault);
            }
        }

        return new(LibraryStatus.Success, finalReply);
    }

    private LibraryResult<R>? InvokeOriginalDirect<T, R>(Member<T, R> member, Func<T, LibraryAnswer<R>> implementation,
        T current, ref bool entered, out R value, out bool hasReply)
    {
        value = default!;
        hasReply = false;
        entered = true;
        LibraryAnswer<R> reply;
        try { reply = implementation(current); }
        catch (Exception)
        {
            Fail(member, LibraryStatus.ProviderFault);
            return new(LibraryStatus.ProviderFault);
        }
        if (reply.Status == LibraryStatus.Rejected) return new(LibraryStatus.Rejected);
        if (reply.Status == LibraryStatus.Success && member.ValidValue!(reply.Value))
        {
            value = reply.Value;
            hasReply = true;
            return null;
        }
        Fail(member, LibraryStatus.InvalidResponse);
        return new(LibraryStatus.InvalidResponse);
    }

    private struct BeforeWork<T, R>(Member<T, R> member, Link link, Func<T, LibraryGameChange<T, R>> handler, T request) : IOwnedWork
    {
        internal LibraryGameChange<T, R> Change;
        internal bool Threw;

        public void Run()
        {
            using var entry = new FrameScope(t_frame with { Owner = link.User, Caller = member.Provider, Admission = link });
            try { Change = handler(request); }
            catch (Exception) { Threw = true; }
        }
    }

    private struct OverrideWork<T, R>(Member<T, R> member, Link link,
        Func<T, LibraryOriginal<T, R>, LibraryAnswer<R>> handler, T request,
        LibraryOriginal<T, R> original, OriginalGate<T, R> gate) : IOwnedWork
    {
        internal LibraryAnswer<R> Answer;
        internal bool Threw;

        public void Run()
        {
            using var entry = new FrameScope(t_frame with { Owner = link.User, Caller = member.Provider, Admission = link });
            gate.Activate(t_count);
            try { Answer = handler(request, original); }
            catch (Exception) { Threw = true; }
            finally { gate.Close(); }
        }
    }

    private struct OriginalWork<T, R>(Invocation<T, R> right, Member<T, R> member, Participant caller,
        Func<T, LibraryAnswer<R>> implementation, T request) : IOwnedWork
    {
        internal bool Accepted, Rejected, Faulted;
        internal LibraryStatus FaultStatus;
        internal R Value = default!;

        public void Run()
        {
            using var entry = new FrameScope(t_frame with
            {
                Owner = member.Provider,
                Caller = caller,
                Active = member,
                Admission = right,
                ReadOnly = t_frame.ReadOnly || member.Query,
            });
            LibraryAnswer<R> reply;
            try { reply = implementation(request); }
            catch (Exception)
            {
                Faulted = true;
                FaultStatus = LibraryStatus.ProviderFault;
                return;
            }
            if (reply.Status == LibraryStatus.Rejected) Rejected = true;
            else if (reply.Status == LibraryStatus.Success && member.ValidValue!(reply.Value))
            {
                Accepted = true;
                Value = reply.Value;
            }
            else
            {
                Faulted = true;
                FaultStatus = LibraryStatus.InvalidResponse;
            }
        }
    }

    private struct AfterWork<T, R>(Member<T, R> member, Link link, LibraryGameAfter<T, R> handler, T request, R reply) : IOwnedWork
    {
        internal bool Threw;

        public void Run()
        {
            using var entry = new FrameScope(t_frame with { Owner = link.User, Caller = member.Provider, Admission = link });
            try { handler(request, reply); }
            catch (Exception) { Threw = true; }
        }
    }

    private struct ObserveWork<T, R>(Member<T, R> member, Link link, LibraryGameObserve<T, R> handler, T request, R reply) : IOwnedWork
    {
        internal bool Threw;

        public void Run()
        {
            using var entry = new FrameScope(t_frame with
            {
                Owner = link.User,
                Caller = member.Provider,
                ReadOnly = true,
                Admission = link,
            });
            try { handler(request, reply); }
            catch (Exception) { Threw = true; }
        }
    }

    private sealed class OriginalGate<T, R>(LibraryRuntime runtime, Invocation<T, R> right, Member<T, R> member,
        Func<T, LibraryAnswer<R>> implementation, Link winner, int threadId) : ILibraryOriginal<T, R>
    {
        private int _overrideStackCount;
        private bool _closed;
        private bool _consumed;

        internal bool OriginalEntered;
        internal LibraryStatus OriginalStatus = LibraryStatus.Unavailable;
        internal R OriginalValue = default!;

        internal void Activate(int stackCount) => _overrideStackCount = stackCount;
        internal void Close() => Volatile.Write(ref _closed, true);

        public LibraryAnswer<R> Invoke(T request)
        {
            if (Volatile.Read(ref _closed) || Environment.CurrentManagedThreadId != threadId)
                return default;
            if (LibraryExecution.InObservation || !Authenticated(winner.User) ||
                t_count != _overrideStackCount || !ReferenceEquals(t_frame.Admission, winner))
                return default;
            if (_consumed || !member.ValidInput(request))
                return default;
            lock (runtime._gate)
            {
                if (member.Faulted || t_frame.Inputs is { Current: false })
                    return default;
                if (winner.Removed || !winner.User.Ready || !member.Provider.Ready ||
                    runtime.WorldFor(member.Role).Epoch != t_frame.Epoch ||
                    t_frame.Path is { Current: false } || CheckCallPath() != LibraryStatus.Success)
                    return default;
            }

            _consumed = true;
            OriginalEntered = true;
            var work = new OriginalWork<T, R>(right, member, winner.User, implementation, request);
            OwnedWork<OriginalWork<T, R>>.Invoke(member.Provider, ref work);

            if (work.Faulted)
            {
                OriginalStatus = work.FaultStatus;
                runtime.Fail(member, work.FaultStatus);
                return default;
            }
            LibraryStatus postStatus = LibraryStatus.Success;
            lock (runtime._gate)
            {
                if (t_frame.Inputs is { Current: false })
                    postStatus = LibraryStatus.Unavailable;
                else if (runtime.WorldFor(member.Role).Epoch != t_frame.Epoch ||
                    !member.Provider.Ready || !winner.User.Ready || winner.Removed ||
                    t_frame.Path is { Current: false } || CheckCallPath() != LibraryStatus.Success)
                    postStatus = LibraryStatus.StaleGeneration;
            }
            if (postStatus != LibraryStatus.Success)
            {
                OriginalStatus = postStatus;
                return default;
            }
            if (work.Rejected)
            {
                OriginalStatus = LibraryStatus.Rejected;
                return LibraryAnswer<R>.Reject();
            }
            OriginalStatus = LibraryStatus.Success;
            OriginalValue = work.Value;
            return LibraryAnswer<R>.Accept(work.Value);
        }
    }

    internal sealed partial class Participant
    {
        internal bool CatalogAttached;

        internal bool HasGameFunctions => Members.Values.Any(static m => m.GameFunction);

        internal LibraryGameRow[] SnapshotGameFunctions()
        {
            lock (runtime._gate)
            {
                if (!Published) return [];
                List<LibraryGameRow>? rows = null;
                foreach (var member in Members.Values)
                {
                    if (!member.GameFunction) continue;
                    (rows ??= []).Add(BuildGameRowLocked(member));
                }
                if (rows is null) return [];
                if (rows.Count > 1) rows.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
                return rows.ToArray();
            }
        }

        private LibraryGameRow BuildGameRowLocked(Member member)
        {
            string[] subArray = [];
            string[] ovArray = [];
            bool available = Ready && member.AdapterStatus == LibraryStatus.Success;
            if (!member.Faulted && available)
            {
                List<Link>? orderedLinks = null;
                foreach (var link in member.Links)
                {
                    if (link.Removed || link.Handler is null || !link.User.Ready) continue;
                    (orderedLinks ??= []).Add(link);
                }
                if (orderedLinks is not null)
                {
                    if (orderedLinks.Count > 1) orderedLinks.Sort(static (a, b) => a.Serial.CompareTo(b.Serial));
                    subArray = new string[orderedLinks.Count];
                    for (var i = 0; i < orderedLinks.Count; i++) subArray[i] = orderedLinks[i].User.Id;
                }

                List<string>? overrides = null;
                foreach (var link in member.GameOverrides)
                {
                    if (link.Removed || link.Handler is null || !link.User.Ready) continue;
                    (overrides ??= []).Add(link.User.Id);
                }
                if (overrides is not null) ovArray = overrides.ToArray();
            }

            var state = member.Faulted ? "faulted"
                : !available ? "unavailable"
                : subArray.Length > 0 ? "hooked"
                : "resolved";
            var version = member.Declaration.Version?.ToString() ?? Mod.Manifest.Version;
            return new LibraryGameRow(
                member.Declaration.Id,
                Id,
                version,
                member.Role,
                member.ModeNames.ToArray(),
                state,
                subArray,
                ovArray);
        }
    }
}
