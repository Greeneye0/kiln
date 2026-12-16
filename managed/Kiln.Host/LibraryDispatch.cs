// SPDX-License-Identifier: MIT
using System.Diagnostics;

namespace Kiln.Host;

internal sealed partial class LibraryRuntime
{
    internal abstract class Member
    {
        internal readonly Participant Provider;
        internal readonly LibraryMember Declaration;
        internal readonly LibraryRole Role;
        internal readonly bool Query;
        internal readonly bool Modifier;
        internal readonly bool Decision;
        internal readonly bool Notice;
        internal readonly bool GameFunction;
        internal readonly GameModes Modes;
        internal readonly string[] ModeNames;
        internal LibrarySiteCatalog.Grant? Grant;
        internal Observation? Source;
        internal NumberBinding? Number;
        internal ILibraryGameAdapterState? Adapter;
        internal LibraryStatus AdapterStatus => Adapter?.RegistrationStatus ?? LibraryStatus.Success;
        internal readonly HashSet<Right> Rights = [];
        internal readonly List<Link> Links = [];
        internal Link[] Chain = [];
        internal Link[] GameBefore = [], GameOverrides = [], GameAfter = [], GameObserve = [];
        internal bool Cycle;
        // Later refusals update LastStatus. Keep the original reason until replacement.
        internal LibraryStatus? Failure;
        internal bool Faulted => Failure.HasValue;
        internal int Inside;
        internal long Calls, Elapsed, Refusals;
        internal string? LastCaller;
        internal LibraryStatus LastStatus = LibraryStatus.Pending;
        internal LibraryCallRefusal? LastCallRefusal;

        protected Member(Participant provider, LibraryMember declaration)
        {
            Provider = provider;
            Declaration = declaration;
            Role = declaration.Role == "authority" ? LibraryRole.Authority : LibraryRole.Client;
            Query = declaration.Effect == "query";
            Modifier = declaration.Kind == "modifier";
            Decision = declaration.Kind == "decision";
            Notice = declaration.Kind == "notice";
            GameFunction = declaration.Kind == LibraryGameHooks.Kind;
            if (GameFunction) Modes = ParseGameModes(declaration.Definition, out ModeNames);
            else ModeNames = [];
        }

        internal bool HasMode(GameModes mode) => (Modes & mode) == mode;
        internal abstract void Release();

        internal void Reorder()
        {
            if (GameFunction)
            {
                GameBefore = Links.Where(static l => l.Phase == GamePhase.Before)
                    .OrderByDescending(static l => l.Order.Priority).ThenBy(static l => l.Serial).ToArray();
                GameOverrides = Links.Where(static l => l.Phase == GamePhase.Override)
                    .OrderBy(static l => l.Serial).ToArray();
                GameAfter = Links.Where(static l => l.Phase == GamePhase.After)
                    .OrderBy(static l => l.Order.Priority).ThenByDescending(static l => l.Serial).ToArray();
                GameObserve = Links.Where(static l => l.Phase == GamePhase.Observe)
                    .OrderByDescending(static l => l.Order.Priority).ThenBy(static l => l.Serial).ToArray();
                Chain = [.. GameBefore, .. GameOverrides, .. GameAfter, .. GameObserve];
                Cycle = false;
            }
            else Chain = PointRegistry.OrderLinks(Links, l => l.Order, l => l.User.Id, l => l.Serial, out Cycle);
            Provider.Runtime.Changed();
        }
    }

    internal sealed class Member<T, R> : Member
    {
        internal Func<T, LibraryAnswer<R>>? Call;
        internal Func<T, int, LibraryAnswer<R>>? NumberCall;
        internal readonly Func<T, bool> ValidInput;
        internal readonly Func<R, bool>? ValidValue;
        internal readonly bool DefaultAllow, FaultAllow;

        internal Member(Participant owner, LibraryMember declaration, Delegate? implementation) : base(owner, declaration)
        {
            var shape = declaration.Definition;
            ValidInput = LibraryProjection.Compile<T>(shape.GetProperty("input"));
            if (Decision || Notice || declaration.Kind == "function")
            {
                if (typeof(R) != typeof(bool)) throw new InvalidDataException("ContractMismatch: invalid rule result.");
                if (Decision)
                {
                    DefaultAllow = shape.GetProperty("default").GetString() == "allow";
                    FaultAllow = shape.GetProperty("fault").GetString() == "allow";
                }
            }
            else
            {
                ValidValue = LibraryProjection.Compile<R>(shape.GetProperty("output"));
                if (owner.Declarations.Numbers.ContainsKey(declaration.Id))
                    NumberCall = implementation as Func<T, int, LibraryAnswer<R>> ??
                        throw new InvalidDataException("ContractMismatch: use ProvideFromNumber with this declared field.");
                else if (!Modifier) Call = implementation as Func<T, LibraryAnswer<R>> ??
                    throw new InvalidDataException("ContractMismatch: invalid call handler type.");
            }
        }

        internal override void Release()
        {
            Call = null; NumberCall = null; Number = null; Source = null; Adapter = null;
            Chain = []; GameBefore = []; GameOverrides = []; GameAfter = []; GameObserve = [];
            Links.Clear();
        }
    }

    internal abstract class Right
    {
        internal readonly Participant User;
        internal readonly Member Target;
        internal readonly bool AllowsPost;
        internal bool Removed;

        protected Right(Participant user, Member target, bool allowsPost = true)
        {
            User = user;
            Target = target;
            AllowsPost = allowsPost;
            user.Rights.Add(this);
            target.Rights.Add(this);
        }

        internal virtual void Detach()
        {
            if (Removed) return;
            Removed = true;
            User.Rights.Remove(this);
            Target.Rights.Remove(this);
            // Whole-owner retirement discards the entire participant path in one pass.
            if (!User.Closing && !Target.Provider.Closing) User.Runtime.CancelCaptures(this);
        }

        internal LibraryStatus Availability => Removed || User.Closing || Target.Provider.Closing
            ? LibraryStatus.StaleGeneration : Target.Faulted ? LibraryStatus.Unavailable
            : !User.Ready || !Target.Provider.Ready ? LibraryStatus.Pending
            : Target.Source?.Effective ?? Target.Number?.Effective ?? Target.AdapterStatus;
        public virtual LibraryStatus Status { get { lock (User.Runtime._gate) return Availability; } }
    }

    private sealed class Invocation<T, R>(Participant owner, Member<T, R> member, bool allowsPost = true, bool ownerDispatch = false)
        : Right(owner, member, allowsPost), ILibraryInvocation<T, R>
    {
        internal readonly bool OwnerDispatch = ownerDispatch;
        public LibraryResult<R> Run(LibraryWorld world, T input, R initial, ILibraryProduct? product = null) =>
            User.Runtime.Invoke(this, (Member<T, R>)Target, world, input, initial, product);
    }

    internal readonly record struct ListenerRemoval(long Generation, long Serial, bool Failed);

    internal sealed class Link(Participant user, Member target, Delegate handler, PointOrder order, long serial,
        GamePhase phase = GamePhase.None)
        : Right(user, target), ILibraryRegistration
    {
        internal readonly PointOrder Order = order;
        internal readonly long Serial = serial;
        internal readonly GamePhase Phase = phase;
        internal Delegate? Handler = handler;
        internal LibraryStatus Failure;
        internal long Calls;

        public override LibraryStatus Status
        {
            get { lock (User.Runtime._gate) return Removed || Handler is not null ? Availability : Failure; }
        }

        public void Dispose()
        {
            lock (User.Runtime._gate)
            {
                if (Removed) return;
                var failed = Handler == null;
                Detach();
                if (!Target.Links.Any(link => link.User == User))
                    (User.LastRemoval ??= new(StringComparer.Ordinal))[Target.Declaration.Id] =
                        new(Target.Provider.Generation, Serial, failed);
            }
        }

        internal void Disable(LibraryStatus failed)
        {
            // A failed voter stays in the chain with its declared failure policy.
            Handler = null;
            Failure = failed;
            // An admitted listener can finish after Dispose. Its fault must not
            // overwrite the state of a replacement, even in the same generation.
            var id = Target.Declaration.Id;
            if (Removed && User.LastRemoval is { } rows && rows.TryGetValue(id, out var prior) && prior.Serial == Serial)
                rows[id] = prior with { Failed = true };
        }

        internal override void Detach()
        {
            if (Removed) return;
            base.Detach();
            Handler = null;
            Target.Links.Remove(this);
            Target.Reorder();
        }
    }

    // Finishing an admitted callback is distinct from starting a child call or
    // reaching another subscriber. Check the whole synchronous path under the
    // same gate as Detach. A popped subscriber no longer affects its siblings.
    private static LibraryStatus CheckCallPath(Member? next = null)
    {
        if (t_frame.Depth == 0) return LibraryStatus.Success;
        for (var i = t_count; i > 0; --i)
        {
            ref readonly var frame = ref (i == t_count ? ref t_frame : ref t_stack![i]);
            if (frame.Admission is { } via && (via.Removed || !via.User.Ready || !via.Target.Provider.Ready))
                return LibraryStatus.StaleGeneration;
            if (next != null && frame.Active == next) return LibraryStatus.Reentrant;
        }
        return LibraryStatus.Success;
    }

    private LibraryStatus Admit(Right right, LibraryWorld world)
    {
        var target = right.Target;
        var available = right.Availability;
        if (available != LibraryStatus.Success) return available;
        if (t_frame.Inputs is { Current: false }) return LibraryStatus.Unavailable;
        if (target.Number is not null && t_frame.Inputs is { Depth: >= DepthLimit }) return LibraryStatus.DepthExceeded;
        // Preserve the stronger effect restriction even in a public callback nested inside a query.
        if (!target.Query && (t_frame.ReadOnly || LibraryExecution.ReadOnly)) return LibraryStatus.EffectViolation;
        if (LibraryExecution.InObservation) return LibraryStatus.WrongThread;
        var status = CheckWorld(right.User, world);
        if (status != LibraryStatus.Success) return status;
        if (target.Role != world.Role) return LibraryStatus.WrongRole;
        if (t_frame.Depth >= DepthLimit) return LibraryStatus.DepthExceeded;
        return CheckCallPath(target);
    }

    private LibraryResult<R> Invoke<T, R>(Invocation<T, R> right, Member<T, R> member, LibraryWorld world, T input, R initial,
        ILibraryProduct? product)
    {
        Func<T, LibraryAnswer<R>>? implementation;
        Func<T, int, LibraryAnswer<R>>? numberCall;
        var inputs = t_frame.Inputs;
        Link[] snapshot;
        GameSnapshot gameSnapshot = default;
        Observation? source;
        var provider = member.Provider;
        bool ownedRule;
        lock (_gate)
        {
            var status = Admit(right, world);
            if (status == LibraryStatus.Success && member.GameFunction && !right.OwnerDispatch && !member.HasMode(GameModes.Call))
                status = LibraryStatus.UnauthorizedOrigin;
            if (status == LibraryStatus.Success && product is not null)
            {
                if (!member.Query || member.Declaration.Kind != "call" || member.Role != LibraryRole.Authority ||
                    !product.Matches(right.User.Mod.ModContext, member.Declaration.Id, member.Declaration.Canonical))
                    status = LibraryStatus.ContractMismatch;
                else if ((inputs?.Depth ?? 0) + (member.Number is null ? 1 : 2) > DepthLimit)
                    status = LibraryStatus.DepthExceeded;
                else if (!product.Current) status = LibraryStatus.Unavailable;
                else inputs = ProductPass.Acquire(product, inputs);
            }
            if (status == LibraryStatus.Success && (!member.ValidInput(input) || (member.Modifier && !member.ValidValue!(initial))))
                status = LibraryStatus.InvalidRequest;
            if (status == LibraryStatus.Success && member.Number is { } field && (inputs = field.Acquire(inputs)) is null)
                status = LibraryStatus.Unavailable;
            source = member.Source;
            if (status == LibraryStatus.Success && source is not null && !source.TryEnter())
                status = LibraryStatus.Unavailable;
            if (status != LibraryStatus.Success)
            {
                if (member.LastStatus != status || member.Refusals == 0) Changed();
                member.Refusals++;
                member.LastCaller = right.User.Id;
                member.LastStatus = status;
                if (status is LibraryStatus.Reentrant or LibraryStatus.DepthExceeded)
                {
                    member.LastCallRefusal = CaptureRefusal(member, right.User.Id, status);
                    Changed();
                }
                return new(status);
            }
            implementation = member.Call;
            numberCall = member.NumberCall;
            snapshot = member.Chain;
            if (member.GameFunction)
                gameSnapshot = new(member.GameBefore, member.GameOverrides, member.GameAfter, member.GameObserve);
            member.Calls++;
            member.LastCaller = right.User.Id;
            ownedRule = inputs is null && source is null && right.User == provider &&
                (member.Modifier || member.Decision || member.Notice);
            if (ownedRule && snapshot.Length == 0)
            {
                // Validation and completion are linearized by this same lock.
                // No callback can run and no external input needs a final read.
                var began = Stopwatch.GetTimestamp();
                var result = member.Decision ? Verdict<R>(member.DefaultAllow) : new LibraryResult<R>(LibraryStatus.Success, initial);
                if (member.LastStatus != result.Status || member.Calls == 1) Changed();
                member.LastStatus = result.Status;
                member.Elapsed += Stopwatch.GetTimestamp() - began;
                return result;
            }
            member.Inside++;
            right.User.Inside++;
            provider.Inside++;
        }

        var start = Stopwatch.GetTimestamp();
        var work = new MemberWork<T, R>(right, member, input, initial, inputs, implementation, numberCall, snapshot, gameSnapshot);
        try
        {
            // A provider running its own chain is already in the issuing mod's
            // context. Only the broker runs here. Every listener still enters
            // its own isolated execution context in RunLinks.
            if (ownedRule) work.Run();
            else OwnedWork<MemberWork<T, R>>.Invoke(provider, ref work);
        }
        finally
        {
            lock (_gate)
            {
                // The final listener drains with the member on every exit, including
                // a refusal or exception. Intermediate listeners drain in RunLinks.
                if (work.Admitted is { } last) last.Inside--;
                ref var answer = ref work.Answer;
                // Commit the reply under the same gate as world transitions. A
                // previously admitted callback may finish. Its value belongs
                // only to the world and applied inputs that authorized it.
                if (answer.Outcome == LibraryOutcome.Completed)
                {
                    if (WorldFor(world.Role).Epoch != world.Epoch)
                        answer = new(LibraryStatus.StaleGeneration, interrupted: work.Entered);
                    else if (inputs is { Current: false })
                        answer = new(LibraryStatus.Unavailable, interrupted: work.Entered);
                }
                if (member.LastStatus != answer.Status || member.Calls == 1) Changed();
                member.LastCaller = right.User.Id;
                member.LastStatus = answer.Status;
                member.Elapsed += Stopwatch.GetTimestamp() - start;
                source?.Exit();
                member.Inside--;
                provider.Inside--;
                right.User.Inside--;
            }
        }
        return work.Answer;
    }

    private struct MemberWork<T, R>(Invocation<T, R> right, Member<T, R> member, T input, R initial,
        InputPass? inputs, Func<T, LibraryAnswer<R>>? implementation, Func<T, int, LibraryAnswer<R>>? numberCall,
        Link[] snapshot, GameSnapshot gameSnapshot) : IOwnedWork
    {
        internal LibraryResult<R> Answer = new(LibraryStatus.ProviderFault);
        internal bool Entered;
        internal Participant? Admitted;

        public void Run()
        {
            using var entry = new FrameScope(t_frame with
            {
                Owner = member.Provider, Caller = right.User, ReadOnly = t_frame.ReadOnly || LibraryExecution.ReadOnly || member.Query,
                Depth = t_frame.Depth + 1, Active = member, Admission = right, Inputs = inputs,
            });
            if (inputs is { Current: false }) { Answer = new(LibraryStatus.Unavailable); return; }
            if (member.GameFunction)
            {
                Answer = member.Provider.Runtime.RunGameFunction(right, member, implementation!, gameSnapshot, input, ref Entered, ref Admitted);
                return;
            }
            if (implementation is not null || numberCall is not null)
            {
                Entered = true;
                LibraryAnswer<R> reply;
                try { reply = numberCall is not null ? numberCall(input, ((NumberPass)inputs!).Stamp.Value) : implementation!(input); }
                catch (Exception)
                {
                    member.Provider.Runtime.Fail(member, LibraryStatus.ProviderFault);
                    return;
                }
                if (reply.Status == LibraryStatus.Rejected) Answer = new(LibraryStatus.Rejected);
                else if (reply.Status == LibraryStatus.Success && member.ValidValue!(reply.Value))
                    Answer = new(LibraryStatus.Success, reply.Value);
                else
                {
                    Answer = new(LibraryStatus.InvalidResponse);
                    member.Provider.Runtime.Fail(member, Answer.Status);
                }
            }
            else Answer = member.Provider.Runtime.RunLinks(member, snapshot, input, initial, ref Entered, ref Admitted);
        }
    }

    private void ReportManagedFault(LoadedMod owner, string id, LibraryStatus status)
    {
        // A reporter can run synchronously under the failed callback. It is
        // neither an action initiator nor a new failure of the enclosing mod.
        using var suspended = new LibraryExecution.Suspension();
        try { fault(owner, id, status); }
        catch (Exception) { /* The endpoint failure is already recorded. Never retry the report. */ }
    }

    private void Fail(Member member, LibraryStatus status)
    {
        lock (_gate)
        {
            member.Failure = status;
            CancelCaptures(member);
            member.Release();
            Changed();
        }
        ReportManagedFault(member.Provider.Mod, member.Declaration.Id, status);
    }

    private LibraryResult<R> RunLinks<T, R>(Member<T, R> member, Link[] snapshot, T input, R initial,
        ref bool entered, ref Participant? admitted)
    {
        var current = initial;
        foreach (var link in snapshot)
        {
            Delegate? handler;
            lock (_gate)
            {
                // Leave the previous listener and validate the next under one
                // lock. No callback or world check runs with a stale admission.
                if (admitted is not null)
                {
                    admitted.Inside--;
                    admitted = null;
                }
                if (t_frame.Inputs is { Current: false }) return new(LibraryStatus.Unavailable, interrupted: entered);
                if (!member.Provider.Ready || WorldFor(member.Role).Epoch != t_frame.Epoch ||
                    t_frame.Path is { Current: false } || t_frame.Depth > 1 && CheckCallPath() != LibraryStatus.Success)
                    return new(LibraryStatus.StaleGeneration, interrupted: entered);
                if (link.Removed || !link.User.Ready) continue;
                handler = link.Handler;
                if (handler is null)
                {
                    if (member.Decision) return Verdict<R>(member.FaultAllow);
                    continue;
                }
                link.Calls++;
                admitted = link.User;
                admitted.Inside++;
                entered = true;
            }
            var visit = new Visit<T, R>(member, link, handler, input, initial, current);
            OwnedWork<Visit<T, R>>.Invoke(link.User, ref visit);
            if (visit.Result is { } answer) return answer;
            current = visit.Current;
        }
        return member.Decision ? Verdict<R>(member.DefaultAllow) : new(LibraryStatus.Success, current);
    }

    private struct Visit<T, R>(Member<T, R> member, Link link, Delegate handler, T input, R initial, R current) : IOwnedWork
    {
        internal R Current = current;
        internal LibraryResult<R>? Result;

        public void Run()
        {
            using var entry = new FrameScope(t_frame with { Owner = link.User, Caller = member.Provider, Admission = link });
            LibraryStatus failed;
            try
            {
                if (member.Notice)
                {
                    ((Action<T>)handler)(input);
                    return;
                }
                if (member.Decision)
                {
                    switch (((Func<T, LibraryVote>)handler)(input))
                    {
                        case LibraryVote.Pass: return;
                        case LibraryVote.Allow: Result = Verdict<R>(true); return;
                        case LibraryVote.Deny: Result = Verdict<R>(false); return;
                    }
                }
                else
                {
                    var change = ((Func<T, R, R, LibraryChange<R>>)handler)(input, initial, Current);
                    switch (change.Verdict)
                    {
                        case PointVerdict.Pass: return;
                        case PointVerdict.Set when member.ValidValue!(change.Value): Current = change.Value; return;
                        case PointVerdict.Refuse: Result = new LibraryResult<R>(LibraryStatus.Rejected); return;
                    }
                }
                failed = LibraryStatus.InvalidResponse;
            }
            catch (Exception) { failed = LibraryStatus.ProviderFault; }
            var runtime = member.Provider.Runtime;
            lock (runtime._gate)
            {
                link.Disable(failed);
                runtime.CancelCaptures(link);
                runtime.Changed();
            }
            runtime.ReportManagedFault(link.User.Mod, member.Declaration.Id, failed);
            if (member.Decision) Result = Verdict<R>(member.FaultAllow);
        }
    }

    // A decision's result was proven to be bool at declaration.
    private static LibraryResult<R> Verdict<R>(bool allowed) => new(LibraryStatus.Success, (R)(object)allowed);
}
