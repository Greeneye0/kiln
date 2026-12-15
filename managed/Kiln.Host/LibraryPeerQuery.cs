// SPDX-License-Identifier: MIT
namespace Kiln.Host;

/// <summary>Installed by trusted host code for a single, explicitly chosen local query.
/// The adapter supplies the expected descriptor before any frames are read. Messages
/// contain only the adapter's validated input, never a lookup key or a callback.</summary>
internal sealed record LibraryPeerPort(string Protocol, int Wire, string Member, int Major, string Fingerprint);

internal sealed partial class LibraryRuntime
{
    internal interface IPeerPump
    {
        LibraryRole Role { get; }
        void Tick();
        void Retire();
    }

    private sealed class PeerPump<T, R> : IPeerPump
    {
        private readonly LibraryPeerEvidence _proof;
        private readonly Invocation<T, R> _right;
        private readonly Func<T, LibraryResult<R>> _query;
        private Action<Func<T, LibraryResult<R>>>? _pump;
        private bool _inside;
        public LibraryRole Role => _right.Target.Role;

        internal PeerPump(LibraryPeerEvidence proof, Member<T, R> member, Action<Func<T, LibraryResult<R>>> pump)
        {
            _proof = proof;
            // The adapter owns connection-scoped delivery. Local Post has no transport generation.
            _right = new(member.Provider, member, allowsPost: false);
            _pump = pump;
            _query = WeakCall(new(this));
        }

        // A delayed adapter cannot keep the participant alive or call it off its verified tick.
        private static Func<T, LibraryResult<R>> WeakCall(WeakReference<PeerPump<T, R>> reference) => input =>
            reference.TryGetTarget(out var port) && port._inside && port._proof.Current &&
            Authenticated(port._right.User) && t_frame.Depth == 0
                ? port._right.Run(port._right.User.Capture(), input, default!)
                : new(LibraryStatus.UnauthorizedOrigin);

        public void Tick()
        {
            if (!_proof.Current)
            {
                lock (_right.User.Runtime._gate) Retire();
                return;
            }
            _inside = true;
            try { _pump?.Invoke(_query); }
            finally { _inside = false; }
        }

        public void Retire()
        {
            _pump = null;
            _right.Detach();
            if (_right.User.PeerPump == this) _right.User.PeerPump = null;
        }
    }

    internal bool AttachPeerQuery<T, R>(LibraryPeerEvidence proof, LibraryPeerPort port,
        Action<Func<T, LibraryResult<R>>> pump)
    {
        ArgumentNullException.ThrowIfNull(pump);
        lock (_gate)
        {
            if (proof.Role == LibraryEndpoint.HostedClient || proof.LocalScope is not PeerScope scope ||
                !scope.Runtime.TryGetTarget(out var origin) || origin != this || !proof.Current) return false;
            foreach (var pin in scope.Packages)
            {
                var owner = _owners[pin.Id];
                if (!owner.Members.TryGetValue(port.Member, out var target)) continue;
                if (owner.PeerPump is not null || target is not Member<T, R> member ||
                    member.Role != scope.Role || member.Declaration.Kind != "call" || !member.Query ||
                    member.Call is null || member.Source is not null || member.Number is not null ||
                    member.Declaration.Major != port.Major || member.Declaration.Fingerprint != port.Fingerprint)
                    return false;
                var wire = scope.Role == LibraryRole.Authority
                    ? owner.Declarations.Peers.GetValueOrDefault(port.Protocol)?.Wire
                    : owner.Declarations.Protocols.GetValueOrDefault(port.Protocol);
                if (port.Wire < 1 || wire != port.Wire) return false;
                owner.PeerPump = new PeerPump<T, R>(proof, member, pump);
                return true;
            }
            return false;
        }
    }
}

internal sealed partial class ModManager
{
    internal bool AttachPeerQuery<T, R>(LibraryPeerEvidence proof, LibraryPeerPort port,
        Action<Func<T, LibraryResult<R>>> pump) =>
        _options.Libraries == LibraryTarget.Fixture && _libraries?.AttachPeerQuery(proof, port, pump) == true;
}
