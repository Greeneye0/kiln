// SPDX-License-Identifier: MIT
using System.Collections.Frozen;
using Xunit;

namespace Kiln.Network.Tests;

public sealed class LibraryProtocolTests
{
    internal static readonly LibraryPeerAgreement Agreement = new(new('a', 64), new('b', 64),
        new Dictionary<string, LibraryPeerPackage> {
            ["stall"] = new("1.1.2", ModSide.Client, new('c', 64)),
            ["signs"] = new("1.0.0", ModSide.Client, new('d', 64))
        }.ToFrozenDictionary(StringComparer.Ordinal),
        new Dictionary<string, int> { ["orchard:stall.prices"] = 1 }.ToFrozenDictionary(StringComparer.Ordinal),
        "Install Stall 1.1.2 and its Signs helper for orchard:stall.prices wire 1.");
    internal static readonly string Output = new('e', 64);
    private readonly LibraryProtocol _protocol = new(Agreement, Output);

    internal static Wire.Hello Hello(string declaration) => new(Wire.Protocol, Game.KilnVersion, 7,
        [new("signs", "1.0.0", ModSide.Client), new("stall", "1.1.2", ModSide.Client), new("personal", "4", ModSide.Client)],
        [new(0, LibraryProtocol.Channel, LibraryProtocol.Version, false)],
        new Dictionary<string, string> { [LibraryProtocol.Property] = declaration });

    [Theory]
    [InlineData("duplicate")]
    [InlineData("suffix")]
    [InlineData("overpad")]
    [InlineData("valid")]
    public void AmbiguousOrIncompleteDeclarationsCannotGrantReadiness(string caseName)
    {
        var nonce = Guid.NewGuid();
        var hello = Hello($"{nonce:N}.{_protocol.Commitment}");
        var w = Wire.Begin(Wire.Type.Hello, 512);
        w.UInt16(hello.Protocol).String(hello.KilnVersion).UInt32(hello.Nonce);
        w.VarUInt((ulong)hello.Mods.Count);
        foreach (var mod in hello.Mods) w.String(mod.Id).String(mod.Version).Byte((byte)mod.Side);
        Wire.WriteChannels(w, hello.Channels);
        w.VarUInt(caseName == "duplicate" ? 2UL : 1UL);
        if (caseName == "duplicate") w.String(LibraryProtocol.Property).String("other-output");
        w.String(LibraryProtocol.Property).String(hello.Properties[LibraryProtocol.Property]);
        if (caseName == "suffix") w.Byte(7);
        if (caseName == "overpad") w.UInt32(0);
        if (caseName == "valid") w.Byte(0).Byte(0).Byte(0);
        Assert.Equal(caseName == "valid", _protocol.Check(w.WrittenSpan, out var actual, out _));
        if (caseName == "valid") Assert.Equal(nonce, actual);
        Assert.False(_protocol.Check(Wire.EncodeHello(hello)[..^1], out _, out _));
    }

    [Fact]
    public void ClientNeedsCurrentInventoryButNoWorldTickAndCannotAcceptAStaleGrant()
    {
        var present = true;
        var client = new LibraryClientProof(_protocol, new(LibraryEndpoint.JoinedClient, Agreement.ClientDigest, 1, () => present));
        var server = new LibraryPeerEvidence(LibraryEndpoint.Authority, Agreement.Revision, 8, () => true);
        byte[] Start()
        {
            var hello = Hello(client.Declare()!);
            Assert.True(_protocol.Compatible(hello, out var nonce));
            return _protocol.Begin(nonce, server);
        }
        var replies = new List<ushort>();
        bool Send(ushort id, byte[] bytes) { replies.Add(id); return true; }
        var old = Start();
        Assert.True(client.Receive(LibraryProtocol.Challenge, old, Send));
        Assert.False(client.Active);
        var current = Start();
        Assert.False(client.Receive(LibraryProtocol.Challenge, old, Send));
        Assert.True(client.Receive(LibraryProtocol.Challenge, current, Send));
        Assert.False(client.Receive(LibraryProtocol.Grant, LibraryProtocol.Authorize(old), Send));
        var grant = LibraryProtocol.Authorize(current);
        Assert.True(client.Receive(LibraryProtocol.Grant, grant, Send));
        Assert.False(client.Active);
        Assert.True(client.Receive(LibraryProtocol.Start, grant, Send));
        Assert.True(client.Active);
        Assert.False(client.Receive(LibraryProtocol.Grant, grant, Send));
        Assert.Equal([LibraryProtocol.Response, LibraryProtocol.Response, LibraryProtocol.Receipt], replies);
        present = false;
        Assert.False(client.Active);
        present = true;
        Assert.False(client.Active);
        Assert.Null(client.Declare());
        Assert.Null(new LibraryClientProof(_protocol, server).Declare());
    }

    [Fact]
    public void AnUnchangedChannelDoesNotProveAnOutputVersionWorldOrPackage()
    {
        var nonce = Guid.NewGuid();
        var proof = new LibraryPeerEvidence(LibraryEndpoint.Authority, Agreement.Revision, 3, () => true);
        var challenge = _protocol.Begin(nonce, proof);
        Assert.True(_protocol.Matches(challenge, nonce));
        Assert.False(_protocol.Matches(challenge, Guid.NewGuid()));
        Assert.NotEqual(challenge, _protocol.Begin(nonce, proof));
        var changed = new[] {
            new LibraryProtocol(Agreement, new('f', 64)),
            new LibraryProtocol(Agreement with { ClientDigest = new('9', 64) }, Output),
            new LibraryProtocol(Agreement with { Revision = new('9', 64) }, Output),
            new LibraryProtocol(Agreement with { Protocols = new Dictionary<string, int> { ["orchard:stall.prices"] = 2 }.ToFrozenDictionary() }, Output)
        };
        foreach (var other in changed)
            Assert.False(other.Matches(challenge, nonce));
        Assert.NotEqual(LibraryProtocol.Authorize(challenge), LibraryProtocol.Authorize(challenge));
        Assert.Throws<ArgumentException>(() => new LibraryProtocol(Agreement, "arbitrary config"));
    }
}
