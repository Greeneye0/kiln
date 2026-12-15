// SPDX-License-Identifier: MIT
namespace Kiln.Host;

// Private qualification contract. There is deliberately no mapping from a released
// manifest or an observation key to this profile. Each right has to be opt-in on the
// host, physical descriptor, provider and exact admitted recipient.
[Flags]
internal enum LibraryActionMode : uint
{
    Call = 1, Observe = 2, Before = 4, After = 8, Cancel = 16, Override = 32,
    Edit = 1 << 16, Tap = 1 << 17, EditTap = 1 << 18,
}

internal sealed record LibraryActionShape(LibraryActionMode Modes)
{
    internal const string Abi = "win64(u32,u32):u32";
    internal string Canonical => $"action-v1/{(uint)Modes:x8}";
    internal const LibraryActionMode All = LibraryActionMode.Call | LibraryActionMode.Observe | LibraryActionMode.Before |
        LibraryActionMode.After | LibraryActionMode.Cancel | LibraryActionMode.Override | LibraryActionMode.Edit |
        LibraryActionMode.Tap | LibraryActionMode.EditTap;

    internal bool Offers(LibraryActionMode request) => request != 0 && (request & ~Modes) == 0 &&
        (request & ~All) == 0 && ((request & (LibraryActionMode.Edit | LibraryActionMode.Cancel)) == 0 ||
        (request & LibraryActionMode.Before) != 0) && ((request & LibraryActionMode.EditTap) == 0 ||
        (request & LibraryActionMode.Tap) != 0);

    internal bool SinglePhase(LibraryActionMode request) => Offers(request) && System.Numerics.BitOperations.IsPow2(
        (uint)(request & ~(LibraryActionMode.Edit | LibraryActionMode.Cancel | LibraryActionMode.EditTap)));

    internal bool Accepts(LibrarySiteCatalog.Proof proof) => Offers(Modes) && proof.Abi == Abi &&
        proof.Side == "server" && proof.Thread == "serverTick" && proof.Guard == "checked" && proof.Modes == Canonical &&
        (Modes.HasFlag(LibraryActionMode.Tap)
            ? proof.Taps is [{ Prerequisite: "amount:u32:read" or "amount:u32:write" } tap] &&
              (tap.Prerequisite == "amount:u32:write") == Modes.HasFlag(LibraryActionMode.EditTap)
            : proof.Taps.IsEmpty);
}

internal sealed partial class LibraryRuntime
{
    // The experiment's separately admitted C# lifecycle anchor is a world-scoped
    // mutation. No normal service declaration or function binding issues this permit.
    internal sealed record ActionOffer(Participant User, Member Anchor, LibrarySiteCatalog.Grant Mapping,
        LibraryActionMode Allowed);

    internal ActionLease? BindAction(ActionOffer offer, LibraryActionMode mode, Action close)
    {
        lock (_gate)
        {
            var (user, target, grant, allowed) = offer;
            var provider = target.Provider;
            var request = grant.Request;
            if (!grant.Ready || request.Action is not { } shape || !shape.Offers(allowed) || !shape.SinglePhase(mode) ||
                (mode & ~allowed) != 0 || user.Runtime != this || provider.Runtime != this || !user.Ready || !provider.Ready ||
                user.Mod.Manifest.Side == ManifestSide.Client || provider.Mod.Manifest.Side == ManifestSide.Client ||
                !user.Mod.Manifest.Advanced || !provider.Mod.Manifest.Advanced || provider.Generation != request.Instance ||
                request.Owner != provider.Id || request.Version != provider.Mod.Manifest.Version ||
                _owners.GetValueOrDefault(user.Id) != user || _owners.GetValueOrDefault(provider.Id) != provider ||
                provider.Members.GetValueOrDefault(request.Id) != target || target.Faulted ||
                target.Declaration is not { Role: "authority", Effect: "mutation", Kind: "call" } ||
                user != provider && (!user.Declarations.Uses.TryGetValue(request.Id, out var use) ||
                    use.Mismatch(user.Mod.Manifest, provider.Mod.Manifest) != null) || _authority.Id == null) return null;
            return new ActionLease(user, target, grant, mode, _authority.Epoch, close);
        }
    }

    private void ActionFault(ActionLease failed)
    {
        lock (_gate)
        {
            if (failed.Failed) return;
            foreach (var activation in failed.User.Rights.OfType<ActionLease>())
                if (activation.Mapping.Catalog == failed.Mapping.Catalog && activation.Mapping.Slot == failed.Mapping.Slot)
                    activation.MarkFailed();
        }
        ReportManagedFault(failed.User.Mod, failed.Target.Declaration.Id, LibraryStatus.ProviderFault);
    }

    internal sealed class ActionLease(Participant user, Member anchor, LibrarySiteCatalog.Grant grant,
        LibraryActionMode mode, long epoch, Action close) : Right(user, anchor, allowsPost: false), IDisposable
    {
        private Action? _close = close;
        private int _outstanding, _active, _thread;
        private bool _failed;
        internal bool Failed => _failed;
        internal LibrarySiteCatalog.Grant Mapping => grant;
        internal LibraryActionMode Mode => mode;
        internal ulong Owner => User.Mod.Owner;
        private LibraryRuntime Runtime => User.Runtime;
        private bool Live => !_failed && Availability == LibraryStatus.Success && grant.Ready &&
            Runtime._authority.Id != null && Runtime._authority.Epoch == epoch;

        internal bool AcquireContext()
        {
            lock (Runtime._gate)
            {
                if (!Live || _outstanding != 0) return false;
                Interlocked.Increment(ref User.Outstanding);
                Interlocked.Increment(ref Target.Provider.Outstanding);
                Volatile.Write(ref _outstanding, 1);
                return true;
            }
        }

        // Reclamation may run on any reader. It must not enter the host lock or invoke a mod.
        internal void Released()
        {
            if (Interlocked.Exchange(ref _outstanding, 0) == 0) return;
            Interlocked.Decrement(ref Target.Provider.Outstanding);
            Interlocked.Decrement(ref User.Outstanding);
        }

        internal bool Enter()
        {
            lock (Runtime._gate)
            {
                if (!Live || _outstanding == 0 || !Game.IsTickThread || !Backend.Current.OnServerWorldThread ||
                    TaskExecutionScope.Current != null || LibraryExecution.InObservation || LibraryExecution.ReadOnly ||
                    !Runtime.CanEnterPhysical() ||
                    mode == LibraryActionMode.Call && !Authenticated(User) || !grant.TryEnter()) return false;
                _thread = Environment.CurrentManagedThreadId;
                User.Inside++;
                Target.Provider.Inside++;
                Target.Inside++;
                _active++;
                return true;
            }
        }

        internal void Exit()
        {
            lock (Runtime._gate)
            {
                if (_active == 0) throw new InvalidOperationException("Unbalanced action lease.");
                _active--;
                Target.Inside--;
                Target.Provider.Inside--;
                User.Inside--;
                grant.Exit();
            }
        }

        private readonly struct ActionWork(Frame frame, Action callback) : IOwnedWork
        {
            public void Run()
            {
                using var entry = new FrameScope(frame);
                callback();
            }
        }

        // The driver already holds this lease. A cleanup may still be owed after
        // retirement. No tick rights or mutable host state escape into this callback.
        internal bool Visit(Action callback)
        {
            if (_thread != Environment.CurrentManagedThreadId || _active == 0 || mode == LibraryActionMode.Call ||
                LibraryExecution.InObservation) return false;
            var frame = new Frame(User, t_frame.Owner ?? Target.Provider, t_frame.Origin ?? User.Id,
                LibraryRole.Authority, epoch, false, true, t_frame.Depth + 1, Target, t_frame.Path, this, t_frame.Inputs);
            try
            {
                using var phase = new LibraryExecution.Observation();
                var work = new ActionWork(frame, callback);
                OwnedWork<ActionWork>.Invoke(User, ref work);
                return true;
            }
            catch (Exception)
            {
                Runtime.ActionFault(this);
                return false;
            }
        }

        internal void MarkFailed() => _failed = true;
        internal void Disabled() => Runtime.ActionFault(this);

        internal override void Detach()
        {
            if (Removed) return;
            base.Detach();
            Interlocked.Exchange(ref _close, null)?.Invoke();
        }

        public void Dispose() { lock (Runtime._gate) Detach(); }
    }
}
