// SPDX-License-Identifier: MIT
// Host and Kiln.Network only. A protocol declaration is neither a grant nor an RPC binding.
using System.Collections.Frozen;

namespace Kiln;

internal enum LibraryEndpoint { Authority, JoinedClient, HostedClient }
internal sealed record LibraryPeerPackage(string Version, ModSide Side, string Hash);

/// <summary>Only the client selection is shared with the companion. No implementation, source path,
/// configuration or private mapping belongs in this record.</summary>
internal sealed record LibraryPeerAgreement(string Revision, string ClientDigest,
    FrozenDictionary<string, LibraryPeerPackage> Clients, FrozenDictionary<string, int> Protocols, string Remedy);

/// <summary>The host keeps the authority and client code epochs separate even when both are local.
/// A proof holds scalar pins and a weak host check. It must not keep a retired mod alive.</summary>
internal sealed class LibraryPeerEvidence(LibraryEndpoint role, string selection, ulong world, Func<bool> current)
{
    internal LibraryEndpoint Role { get; } = role;
    internal string Selection { get; } = selection;
    internal ulong World { get; } = world;
    internal Guid Instance { get; } = Guid.NewGuid();
    internal object? LocalScope { get; init; } // host-only scalar generation pins, never serialized
    private int _lost;
    internal bool Current
    {
        get
        {
            if (Volatile.Read(ref _lost) != 0) return false;
            if (current()) return true;
            Interlocked.Exchange(ref _lost, 1);
            return false;
        }
    }
}

/// <summary>A Kiln-owned reservation exists before configuring the provider. No activation
/// permits use until the running generation and active server world have also been proved.</summary>
internal interface ILibraryPeerAdmission
{
    bool Protects(string revision);
    bool Active(string revision, ulong world);
}
