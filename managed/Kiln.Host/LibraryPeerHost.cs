// SPDX-License-Identifier: MIT
namespace Kiln.Host;

/// <summary>Only the host has both the selected server packages and the Kiln-owned admission reservation.</summary>
internal sealed record LibraryPeerHost(LibraryPeerPlan Plan, ILibraryPeerAdmission Admission)
{
    internal bool Reserved => Admission.Protects(Plan.Revision);
    internal bool Matches(ModCandidate package) => Reserved && package.Package is { } p &&
        Plan.Server.TryGetValue(package.Id, out var pin) && pin == p.Hash;
}

internal sealed partial class LibraryRuntime
{
    private bool PeerActive => _authority.Id is not null && _peerHost is { } host &&
        host.Admission.Active(host.Plan.Revision, _authority.Token);

    // A snapshot never holds a mod, its delegates or its load context. Check the actually configured
    // generations under the admission lock, even when the replacement has identical archive bytes.
    private sealed record PeerStamp(string Id, long Generation);
    private sealed record PeerScope(WeakReference<LibraryRuntime> Runtime, LibraryRole Role, long Epoch, PeerStamp[] Packages)
    {
        internal bool Matches() => Runtime.TryGetTarget(out var host) && host.Matches(this);
    }

    private bool Matches(PeerScope scope)
    {
        lock (_gate)
        {
            var world = WorldFor(scope.Role);
            if (world.Epoch != scope.Epoch || world.Id is null) return false;
            foreach (var stamp in scope.Packages)
            {
                if (!_owners.TryGetValue(stamp.Id, out var owner) || owner.Generation != stamp.Generation ||
                    !owner.Published || !owner.Mod.Loaded) return false;
                foreach (var member in owner.Members.Values)
                    if (member.Faulted) return false;
            }
            return true;
        }
    }

    internal LibraryPeerEvidence? CapturePeer(LibraryEndpoint endpoint, LibraryPeerAgreement agreement)
    {
        lock (_gate)
        {
            // A hosted client can supply an inventory while only the authority ticks. This does
            // not create a client tick, world, queue or permission to invoke its members.
            var role = endpoint == LibraryEndpoint.JoinedClient ? LibraryRole.Client : LibraryRole.Authority;
            var world = WorldFor(role);
            if (world.Id is null || world.Token == 0) return null;
            var stamps = new List<PeerStamp>();
            string selection;
            if (endpoint == LibraryEndpoint.Authority)
            {
                if (_peerHost is not { Reserved: true } peer || peer.Plan.Revision != agreement.Revision) return null;
                foreach (var (id, hash) in peer.Plan.Server)
                {
                    if (!_owners.TryGetValue(id, out var owner) || owner.Mod.PackageHash != hash ||
                        owner.Mod.Manifest.Side == ManifestSide.Client) return null;
                    stamps.Add(new(id, owner.Generation));
                }
                selection = peer.Plan.Revision;
            }
            else
            {
                if (agreement.Clients.Count is < 1 or > 64) return null;
                foreach (var (id, pin) in agreement.Clients)
                {
                    if (!_owners.TryGetValue(id, out var owner) || owner.Mod.PackageHash != pin.Hash ||
                        owner.Mod.Manifest.Version != pin.Version || owner.Mod.Manifest.Side == ManifestSide.Server ||
                        pin.Side != (owner.Mod.Manifest.Side == ManifestSide.Client ? ModSide.Client : ModSide.Both)) return null;
                    stamps.Add(new(id, owner.Generation));
                }
                foreach (var (name, wire) in agreement.Protocols)
                    if (!stamps.Exists(p => _owners[p.Id].Declarations.Protocols.GetValueOrDefault(name) == wire)) return null;
                selection = LibraryPeerPlan.Digest([], agreement.Clients.Select(p =>
                    KeyValuePair.Create(p.Key, _owners[p.Key].Mod.PackageHash!)));
                if (selection != agreement.ClientDigest) return null;
            }
            var scope = new PeerScope(new(this), role, world.Epoch, stamps.ToArray());
            return scope.Matches() ? new(endpoint, selection, world.Token, scope.Matches) { LocalScope = scope } : null;
        }
    }

    internal bool ProtectsPackage(string id)
    {
        lock (_gate)
            return _authority.Id is not null && _peerHost is { } host &&
                (host.Plan.Server.ContainsKey(id) || host.Plan.Client.ContainsKey(id));
    }
}

internal sealed partial class ModManager
{
    internal LibraryPeerEvidence? PeerEvidence(LibraryEndpoint endpoint, LibraryPeerAgreement agreement)
    {
        var legal = endpoint switch
        {
            LibraryEndpoint.Authority => _options.Side == ManifestSide.Server || Hosting,
            LibraryEndpoint.JoinedClient => _options.Side == ManifestSide.Client && !Hosting,
            LibraryEndpoint.HostedClient => _options.Side == ManifestSide.Client && Hosting && _options.PeerHost?.Plan.Revision == agreement.Revision,
            _ => false,
        };
        return legal ? _libraries?.CapturePeer(endpoint, agreement) : null;
    }
}
