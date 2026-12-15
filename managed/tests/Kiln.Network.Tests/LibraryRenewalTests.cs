// SPDX-License-Identifier: MIT
using Xunit;
using static Kiln.Network.Tests.LibraryProtocolTests;

namespace Kiln.Network.Tests;

public sealed partial class LibrarySessionTests
{
    private void Acknowledge(NetPeer peer, LibraryClientProof client)
    {
        bool Echo(ushort id, byte[] bytes) => Send(peer, id, bytes);
        Announce(peer, client);
        Assert.True(client.Receive(LibraryProtocol.Challenge, Last(peer, LibraryProtocol.Challenge), Echo));
        Assert.True(client.Receive(LibraryProtocol.Grant, Last(peer, LibraryProtocol.Grant), Echo));
        Assert.False(client.Active);
        Assert.False(NetLibrarySession.Reserved!.Admitted(peer));
    }

    private static bool NoSend(ushort id, byte[] body) => throw new InvalidOperationException($"unexpected {id}");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NewOutputRequiresEveryoneAndCannotReviveAQueuedRequestOrAnIncompleteMessage(bool hosted)
    {
        var gate = Start(hosted);
        var peer = Connect(hosted ? Local : A);
        var client = Inventory(hosted);
        Announce(peer, client);
        Prove(peer, client);
        var other = Connect(B);
        var second = Inventory();
        Announce(other, second);
        Prove(other, second);
        NetAdmission.Step(DateTime.UtcNow);

        var replacement = new LibraryProtocol(Agreement, new('f', 64));
        Assert.False(gate.StageOutput(replacement.Output, NetLibrarySession.OutputUse.ExternalReplication));
        Assert.Equal(Output, gate.AppliedOutput);
        Assert.True(gate.Admitted(peer));
        var channel = gate.ChannelId;
        var oldAck = Last(peer, LibraryProtocol.Grant);
        var previous = new List<byte[]>();
        Assert.True(client.Send([1, 2, 3], (id, frame) => { previous.Add(frame); return Send(peer, id, frame); }));
        var scheduled = Assert.IsType<LibraryTraffic.Delivery>(gate.Take(peer));
        Assert.True(client.Send([2], (id, frame) => Send(peer, id, frame))); // still in the service queue
        Assert.True(client.Send(new byte[480], (id, frame) => { previous.Add(frame); return true; }));
        Assert.Equal(3, previous.Count);
        Send(peer, LibraryProtocol.Request, previous[1]);
        Assert.True(gate.Reply(peer, [9]));
        var staleReply = Last(peer, LibraryProtocol.Reply);
        Assert.True(client.Receive(LibraryProtocol.Reply, staleReply, NoSend));
        var scheduledReply = Assert.IsType<LibraryTraffic.Delivery>(client.Take());

        Assert.True(gate.StageOutput(replacement.Output, NetLibrarySession.OutputUse.Query));
        Assert.False(gate.Active(Agreement.Revision, 19));
        Assert.False(gate.PublishOutput());
        Assert.False(gate.Reply(peer, [8]));
        Assert.True(client.Receive(LibraryProtocol.Revoke, Last(peer, LibraryProtocol.Revoke), NoSend));
        Assert.True(second.Receive(LibraryProtocol.Revoke, Last(other, LibraryProtocol.Revoke), NoSend));
        Assert.False(client.Send([3], NoSend));
        Assert.Null(gate.Take(peer));
        Assert.True(NetAdmission.MayRelease(peer, out _));
        Assert.True(NetAdmission.MayRelease(other, out _));
        Send(peer, LibraryProtocol.Receipt, oldAck);
        Assert.False(gate.PublishOutput());

        var next = new LibraryClientProof(replacement, hosted ? Hosted :
            new(LibraryEndpoint.JoinedClient, Agreement.ClientDigest, 2, () => true));
        Acknowledge(peer, next);
        Assert.False(gate.PublishOutput()); // B has not answered
        Assert.Equal(Output, gate.AppliedOutput);
        var nextOther = new LibraryClientProof(replacement, new(LibraryEndpoint.JoinedClient, Agreement.ClientDigest, 2, () => true));
        Acknowledge(other, nextOther);
        Assert.True(gate.PublishOutput());
        Assert.False(gate.PublishOutput());
        Assert.Equal(replacement.Output, gate.AppliedOutput);
        Assert.Equal(channel, gate.ChannelId);
        Assert.True(next.Receive(LibraryProtocol.Start, Last(peer, LibraryProtocol.Start), NoSend));
        Assert.True(nextOther.Receive(LibraryProtocol.Start, Last(other, LibraryProtocol.Start), NoSend));
        Assert.False(next.Receive(LibraryProtocol.Revoke, oldAck, NoSend));
        Assert.True(gate.Admitted(peer));
        Assert.True(gate.Admitted(other));

        var decodes = 0;
        var calls = 0;
        var commits = 0;
        bool Decode(ReadOnlySpan<byte> input, out int value) { decodes++; value = input[0]; return input.Length == 1; }
        bool Execute(int value, out int result) { calls++; result = value + 1; return true; }
        bool Commit(int value) { commits++; return value == 8; }
        Assert.False(scheduled.Dispatch<int, int>(Decode, Execute, Commit));
        Assert.False(scheduledReply.Dispatch<int, int>(Decode, Execute, Commit));
        Assert.False(next.Receive(LibraryProtocol.Reply, staleReply, NoSend));
        Send(peer, LibraryProtocol.Request, previous[2]); // finish the old partial after the new proof
        Send(peer, LibraryProtocol.Request, previous[0]); // sequence 1 is otherwise valid again
        Assert.Null(gate.Take(peer));
        Assert.Equal(0, decodes);
        Assert.True(next.Send([7], (id, frame) => Send(peer, id, frame) && Send(peer, id, frame)));
        Assert.True(gate.Take(peer)!.Dispatch<int, int>(Decode, Execute, Commit));
        Assert.Null(gate.Take(peer));
        Assert.Equal((1, 1, 1), (decodes, calls, commits));
    }

    [Fact]
    public void UntaggedFragmentsCannotReassembleOnTheServiceChannel()
    {
        var gate = Start();
        var peer = Connect();
        var client = Inventory();
        Announce(peer, client);
        Prove(peer, client);
        var before = peer.Dropped;
        var legacy = Wire.Begin(Wire.Type.Fragment).UInt16(gate.ChannelId).UInt32(7).UInt16(0).UInt16(2)
            .UInt16(LibraryProtocol.Request).UInt32(16).UInt32(1).ToArray();
        NetEngine.OnFrame(peer.Id, legacy);
        Assert.Empty(peer.Partial);
        Assert.Equal(before + 1, peer.Dropped);
        Assert.Null(gate.Take(peer));
    }

    [Fact]
    public void AReplacementInTheMiddleOfADeliveryCannotPublishTheOldResult()
    {
        var gate = Start();
        var peer = Connect();
        var client = Inventory();
        Announce(peer, client);
        Prove(peer, client);
        Assert.True(client.Send([7], (id, bytes) => Send(peer, id, bytes)));
        var work = gate.Take(peer)!;
        static bool Decode(ReadOnlySpan<byte> input, out int value) { value = input[0]; return true; }
        bool Execute(int value, out int result)
        {
            Announce(peer, client);
            Prove(peer, client);
            result = value * 3;
            return true;
        }
        Assert.False(work.Dispatch<int, int>(Decode, Execute, _ => throw new InvalidOperationException("stale reply")));
        Assert.True(gate.Admitted(peer));
    }
}
