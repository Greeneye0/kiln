// SPDX-License-Identifier: MIT
// Private to the paired query qualification. There is no remote lookup of library members.
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Kiln;

internal sealed class LibraryProtocol
{
    internal const string Channel = "kiln:libraries", Version = "1", Property = "kiln.libraries";
    internal const ushort Challenge = 1, Response = 2, Grant = 3, Receipt = 4, Request = 5, Reply = 6,
        Start = 7, Revoke = 8;
    internal const int ChallengeBytes = 88, GrantBytes = ChallengeBytes + 16;
    internal const int MaxFrameBody = 512;
    internal LibraryPeerAgreement Agreement { get; }
    internal string Commitment { get; }
    internal string Output { get; }

    // The protocol commits to exactly one explicit endpoint. Multiple wire protocols need their
    // own independent adapters before they can be reserved. The offer hash includes actual code,
    // manifests, compiled pins and each dependency, including any transitive helper.
    internal LibraryProtocol(LibraryPeerAgreement agreement, string output)
    {
        static bool Digest(string value) => value.Length == 64 && value.All(c => c is >= 'a' and <= 'f' or >= '0' and <= '9');
        if (!Digest(output) || !Digest(agreement.ClientDigest) || !Digest(agreement.Revision) ||
            agreement.Clients.Count is < 1 or > 64 || agreement.Protocols.Count != 1)
            throw new ArgumentException("Select one validated client protocol, its packages and a canonical output digest.");
        var (name, version) = agreement.Protocols.Single();
        if (version < 1 || string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl))
            throw new ArgumentException("Invalid peer protocol.");
        Agreement = agreement;
        Output = output;
        var fields = FormattableString.Invariant($"kiln/library/1\n{agreement.Revision}\n{agreement.ClientDigest}\n{name}\n{version}\n{output}\n");
        Commitment = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(fields)));
    }

    internal bool Check(ReadOnlySpan<byte> frame, out Guid client, out Wire.Hello hello, bool whole = false)
    {
        hello = null!;
        client = default;
        if (!Wire.TryHeader(frame, out var type) || type != Wire.Type.Hello) return false;
        try
        {
            hello = Wire.DecodeHello(frame, strict: true, whole);
            return Compatible(hello, out client);
        }
        catch (NetFormatException) { return false; }
    }

    internal bool Compatible(Wire.Hello hello, out Guid client)
    {
        client = default;
        if (hello.Protocol != Wire.Protocol ||
            hello.Channels.Count(c => c.Name == Channel) != 1 ||
            !hello.Channels.Any(c => c.Name == Channel && c.Version == Version) ||
            !hello.Properties.TryGetValue(Property, out var value) || value.Length != 32 + 1 + 64 ||
            value[32] != '.' || !value.AsSpan(33).SequenceEqual(Commitment) ||
            !Guid.TryParseExact(value.AsSpan(0, 32), "N", out client) || client == Guid.Empty) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in hello.Mods)
            if (Agreement.Clients.TryGetValue(m.Id, out var pin) &&
                (!seen.Add(m.Id) || m.Side != pin.Side || m.Version != pin.Version)) return false;
        return seen.Count == Agreement.Clients.Count;
    }

    internal byte[] Begin(Guid client, LibraryPeerEvidence authority)
    {
        var bytes = new byte[ChallengeBytes];
        client.TryWriteBytes(bytes);
        Guid.NewGuid().TryWriteBytes(bytes.AsSpan(16));
        authority.Instance.TryWriteBytes(bytes.AsSpan(32));
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(48), authority.World);
        Convert.FromHexString(Commitment).CopyTo(bytes, 56);
        return bytes;
    }

    internal bool Matches(ReadOnlySpan<byte> challenge, Guid client) =>
        challenge.Length == ChallengeBytes && new Guid(challenge[..16]) == client &&
        new Guid(challenge.Slice(16, 16)) != Guid.Empty && new Guid(challenge.Slice(32, 16)) != Guid.Empty &&
        BinaryPrimitives.ReadUInt64LittleEndian(challenge[48..]) != 0 &&
        challenge[56..].SequenceEqual(Convert.FromHexString(Commitment));

    internal static byte[] Authorize(byte[] challenge)
    {
        var grant = new byte[GrantBytes];
        challenge.CopyTo(grant, 0);
        Guid.NewGuid().TryWriteBytes(grant.AsSpan(ChallengeBytes));
        return grant;
    }
}
