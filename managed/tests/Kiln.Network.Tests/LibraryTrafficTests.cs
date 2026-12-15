// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Network.Tests;

public sealed class LibraryTrafficTests
{
    private static byte[] Grant()
    {
        var bytes = new byte[LibraryProtocol.ChallengeBytes];
        Guid.NewGuid().TryWriteBytes(bytes.AsSpan(16));
        return LibraryProtocol.Authorize(bytes);
    }

    private static byte[] Bytes(int size) => Enumerable.Range(0, size).Select(i => (byte)i).ToArray();

    private static List<byte[]> Encode(LibraryTraffic sender, int size)
    {
        var frames = new List<byte[]>();
        Assert.True(sender.Send(Bytes(size), (id, part) =>
        {
            Assert.Equal(LibraryProtocol.Request, id);
            Assert.InRange(part.Length, 1, LibraryProtocol.MaxFrameBody);
            frames.Add(part);
            return true;
        }));
        return frames;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(256)]
    [InlineData(257)]
    [InlineData(4096)]
    public void EveryPartIsOrderedBoundedAndSingleUse(int size)
    {
        var grant = Grant();
        var sender = new LibraryTraffic(grant, false, () => true);
        var receiver = new LibraryTraffic(grant, true, () => true);
        var parts = Encode(sender, size);
        if (parts.Count > 1) Assert.False(receiver.Accept(LibraryProtocol.Request, parts[1]));
        foreach (var part in parts)
        {
            Assert.False(receiver.Accept(LibraryProtocol.Reply, part));
            Assert.False(receiver.Accept(LibraryProtocol.Request, [.. part, 0, 0, 7]));
            Assert.False(receiver.Accept(LibraryProtocol.Request, [.. part, 0, 0, 0, 0]));
            Assert.False(receiver.Accept(LibraryProtocol.Request, part.AsSpan(0, part.Length - 1)));
            Assert.True(receiver.Accept(LibraryProtocol.Request, [.. part, 0, 0, 0]));
            Assert.False(receiver.Accept(LibraryProtocol.Request, part));
        }
        var delivery = Assert.IsType<LibraryTraffic.Delivery>(receiver.Take());
        Assert.Null(receiver.Take());
        var decodes = 0;
        bool Decode(ReadOnlySpan<byte> bytes, out int length)
        {
            length = bytes.Length;
            decodes++;
            return bytes.SequenceEqual(Bytes(size));
        }
        static bool Execute(int length, out int result) { result = length; return true; }
        Assert.True(delivery.Dispatch<int, int>(Decode, Execute, length => length == size));
        Assert.False(delivery.Dispatch<int, int>(Decode, Execute, _ => true));
        Assert.Equal(1, decodes);
    }

    [Fact]
    public void QueueOverflowDoesNotAllowReplayAndASendFailureNeverRetriesInPlace()
    {
        var grant = Grant();
        var sender = new LibraryTraffic(grant, false, () => true);
        var receiver = new LibraryTraffic(grant, true, () => true);
        for (var i = 0; i < LibraryTraffic.QueueLimit; ++i)
            Assert.True(receiver.Accept(LibraryProtocol.Request, Assert.Single(Encode(sender, 16))));
        var dropped = Assert.Single(Encode(sender, 32));
        Assert.False(receiver.Accept(LibraryProtocol.Request, dropped));
        Assert.NotNull(receiver.Take());
        Assert.False(receiver.Accept(LibraryProtocol.Request, dropped));
        Assert.True(receiver.Accept(LibraryProtocol.Request, Assert.Single(Encode(sender, 16))));
        Assert.False(sender.Send([], (_, _) => true));
        Assert.False(sender.Send(Bytes(LibraryTraffic.Limit + 1), (_, _) => true));
        var sends = 0;
        Assert.False(sender.Send(Bytes(550), (_, _) => ++sends < 2));
        Assert.False(sender.Send(Bytes(1), (_, _) => true));
        Assert.Equal(2, sends);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void DropBeforeDecodeBeforeExecutionAndBeforeCommit(int loss)
    {
        var grant = Grant();
        var sender = new LibraryTraffic(grant, false, () => true);
        var current = true;
        var receiver = new LibraryTraffic(grant, true, () => current);
        Assert.True(receiver.Accept(LibraryProtocol.Request, Assert.Single(Encode(sender, 4))));
        var work = receiver.Take()!;
        var steps = 0;
        current = loss != 0;
        bool Decode(ReadOnlySpan<byte> bytes, out int value) { current = ++steps < loss; value = 1; return true; }
        bool Execute(int value, out int result) { current = ++steps < loss; result = value; return true; }
        Assert.False(work.Dispatch<int, int>(Decode, Execute, _ => { steps++; return true; }));
        Assert.Equal(loss, steps);
        current = true;
        Assert.False(receiver.Current);
        Assert.False(work.Dispatch<int, int>(Decode, Execute, _ => true));
    }
}
