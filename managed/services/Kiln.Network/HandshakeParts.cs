// SPDX-License-Identifier: MIT
// A HELLO, WELCOME or channel table that cannot go as it is in one frame (1.0; docs/kiln/network.md "A handshake in parts"). One side offers
// the whole frame (Offer), the other pulls it a window of parts at a time (Pull, Part), and only the whole is decoded and decided on. Nothing
// is cut from the whole. A Kiln 33.x side ignores the three frames (its switches have no default), so it gets the shortened frame it
// always got. This file holds the frames, the limits and the state of one connection's transfers; EngineParts.cs says what they mean.
namespace Kiln;

internal sealed class HandshakeParts
{
    /// <summary>Kiln's own handshake property in HELLO and WELCOME: this side takes parts. The value is the version of the three frames.
    /// A side that does not know it keeps it and ignores it.</summary>
    internal const string Mark = "kiln.handshake.parts", MarkValue = "1";

    /// <summary>The largest whole: far above any real pack (300 mods with 1,000 channels stay under 100 KB), and the most one peer makes
    /// this side hold.</summary>
    internal const int MaxWhole = 1 << 20;
    /// <summary>Parts sent per Pull (64 KB of 8,000-byte frames): well inside the game transport's packet pool and ack list.</summary>
    internal const int Window = 8;
    /// <summary>The bytes of a Part before its data.</summary>
    internal const int PartHeader = Wire.HeaderSize + 1 + 4 + 4 + 2;
    /// <summary>Every part but the last has at least this much, so a whole takes at most about 1,200 of them.</summary>
    internal const int MinPartBytes = 900;
    /// <summary>No part for this long: the receiver pulls again from what it holds.</summary>
    internal const double RetrySeconds = 2;
    /// <summary>A Pull for bytes that were sent is served again only this long after the last one, and <see cref="MaxResends"/> times per
    /// whole: a repeated Pull makes a sender send at most <see cref="MaxResends"/> windows more.</summary>
    internal const double ResendSeconds = 2;
    internal const int MaxResends = 5;
    /// <summary>An offer nobody pulled is sent again after this long, <see cref="MaxOffers"/> times in all.</summary>
    internal const double OfferRetrySeconds = 3;
    internal const int MaxOffers = 3;
    /// <summary>A transfer gets <c>handshakeTimeoutSeconds</c>, but never more than this: under admission's 25 s hold and kiln.net's
    /// 30 s for a held peer.</summary>
    internal const double MaxSeconds = 20;
    /// <summary>A server starts to pull one new whole per peer in this time; a later offer's first Pull waits.</summary>
    internal const double IncomingSeconds = 1;
    /// <summary>A server answers a joined peer's HELLOs with one WELCOME in parts in this time; the last HELLO's answer waits.</summary>
    internal const double AnswerSeconds = 1;

    /// <summary>One whole this side offers.</summary>
    internal sealed class Outgoing(Wire.Type what, uint id, byte[] whole)
    {
        public readonly Wire.Type What = what;
        public readonly uint Id = id;
        public readonly byte[] Whole = whole;
        /// <summary>A client's join HELLO: the shortened frame that goes beside the offer, for a server that takes no parts.</summary>
        public byte[]? Short;
        /// <summary>A client's HELLO: the channels it names (name and version).</summary>
        public HashSet<string>? Channels;
        /// <summary>A server's WELCOME or channel table: the channels it names (name and id).</summary>
        public HashSet<(string Name, ushort Id)>? Table;
        /// <summary>What waits until the other side has it all.</summary>
        public Action? Done;
        /// <summary>The end of the furthest part sent.</summary>
        public int SentTo;
        public int Resends;
        public int Offers = 1;
        public bool Pulled;
        public DateTime OfferedAt, ServedAt;
    }

    /// <summary>The one whole this side is taking.</summary>
    internal sealed class Incoming(Wire.Type what, uint id, int length)
    {
        public readonly Wire.Type What = what;
        public readonly uint Id = id;
        public readonly int Length = length;
        /// <summary>Grows as bytes arrive, never past <see cref="Length"/>.</summary>
        public byte[] Buffer = [];
        public int Have;
        /// <summary>Parts taken since the last Pull.</summary>
        public int InWindow;
        public DateTime ProgressAt;
        /// <summary>A server's first Pull for it waits until then (<see cref="IncomingSeconds"/>).</summary>
        public DateTime? PullAt;
    }

    internal readonly record struct Offer(Wire.Type What, uint Id, uint Length, bool ShortFollows);
    internal readonly record struct Pull(Wire.Type What, uint Id, uint Offset);
    internal readonly record struct Part(Wire.Type What, uint Id, uint Offset, ushort Count);

    /// <summary>What <see cref="Take"/> did with a part.</summary>
    internal enum Taken
    {
        /// <summary>Of a whole this side does not take (any more).</summary>
        Stale,
        /// <summary>Taken, or passed over (out of order, twice): nothing to do yet.</summary>
        Waiting,
        /// <summary>It cannot be part of that whole.</summary>
        Bad,
        /// <summary>The window is in: pull the next one.</summary>
        More,
        /// <summary>The whole is in.</summary>
        Whole,
    }

    /// <summary>Whether the other side takes parts: its mark, an offer or a pull said so (true), a WELCOME without the mark that it does
    /// not (false), or nothing yet.</summary>
    public bool? TheyTake;
    public Incoming? In;
    public readonly Dictionary<Wire.Type, Outgoing> Out = new();
    private uint _nextId;
    /// <summary>When the transfers that are open are given up.</summary>
    public DateTime? Deadline;
    /// <summary>Server role: the deadline of the connection's first transfer while it joined. Past it a joining peer is judged by the
    /// vanilla clock again, whatever it goes on to offer. <see cref="Drop"/> keeps it.</summary>
    public DateTime? JoinDeadline;

    // server role
    /// <summary>The next plain HELLO is the shortened form of the whole it offered.</summary>
    public bool IgnorePlainHello;
    public DateTime NextIncomingAt;
    /// <summary>When a joined peer's next HELLO is answered (<see cref="AnswerSeconds"/>), and the nonce of the one that waits for it.</summary>
    public DateTime NextAnswerAt;
    public uint? Unanswered;
    /// <summary>A newer channel table waits until the whole on its way is in.</summary>
    public bool TableQueued;
    /// <summary>The channels of the last WELCOME or table this side knows the peer to have (name and id).</summary>
    public HashSet<(string Name, ushort Id)> Delivered = [];
    public AdmissionHold? Hold;

    // client role
    /// <summary>The channels the server knows this game to have (name and version): those of the last HELLO it has. One opened since waits
    /// to be mapped until the server has the HELLO that names it. Null: no HELLO is there yet. Never changed, only replaced: a mod's
    /// thread reads it too.</summary>
    public volatile HashSet<string>? Acked;
    /// <summary>The server is to get a new HELLO at the client's next step: something changed on another thread, or while a HELLO was on
    /// its way in parts. However much changed until then, it is one HELLO.</summary>
    public volatile bool HelloDue;
    /// <summary>What the log has to say if the server turns out to get the shortened HELLO only.</summary>
    public List<Action>? HeldNotes;

    /// <summary>A transfer is open either way.</summary>
    public bool Open => In is not null || Out.Count > 0;

    /// <summary>A server's WELCOME or channel table is on its way: a sender uses no channel the peer does not know yet.</summary>
    public bool TableOpen => Out.ContainsKey(Wire.Type.Welcome) || Out.ContainsKey(Wire.Type.Channels);

    public Outgoing Start(Wire.Type what, byte[] whole, DateTime now)
    {
        var o = new Outgoing(what, ++_nextId, whole) { OfferedAt = now };
        Out[what] = o;
        return o;
    }

    /// <summary>Drops every transfer (not what is known about the other side).</summary>
    public void Drop()
    {
        In = null;
        Out.Clear();
        Deadline = null;
        IgnorePlainHello = false;
        TableQueued = false;
        HeldNotes = null;
    }

    // ------------------------------------------------------------------------------------------------ the sender

    /// <summary>Answers a Pull: the frames to send go into <paramref name="send"/>. Returns the whole it is for, or null when the Pull
    /// is for none this side offers or asks past what was sent. <paramref name="done"/>: the other side has all of it, and it is no
    /// longer offered.</summary>
    public Outgoing? Serve(in Pull pull, DateTime now, int maxFrame, List<byte[]> send, out bool done)
    {
        done = false;
        if (!Out.TryGetValue(pull.What, out var o) || o.Id != pull.Id || pull.Offset > o.SentTo) return null;
        o.Pulled = true;
        if (pull.Offset == o.Whole.Length)
        {
            Out.Remove(pull.What);
            done = true;
            return o;
        }
        if (pull.Offset < o.SentTo)
        {
            if ((now - o.ServedAt).TotalSeconds < ResendSeconds || o.Resends >= MaxResends) return o;
            o.Resends++;
        }
        var size = Math.Min(maxFrame - PartHeader, ushort.MaxValue);
        var at = (int)pull.Offset;
        for (var i = 0; i < Window && at < o.Whole.Length; i++)
        {
            var count = Math.Min(size, o.Whole.Length - at);
            var w = Wire.Begin(Wire.Type.Part, PartHeader + count);
            w.Byte((byte)o.What).UInt32(o.Id).UInt32((uint)at).UInt16((ushort)count).Raw(o.Whole.AsSpan(at, count));
            send.Add(w.ToArray());
            at += count;
        }
        o.SentTo = Math.Max(o.SentTo, at);
        o.ServedAt = now;
        return o;
    }

    // ------------------------------------------------------------------------------------------------ the receiver

    /// <summary>Whether this part is the next one this side asked for.</summary>
    public bool Asked(in Part part) =>
        In is { PullAt: null } i && i.What == part.What && i.Id == part.Id && part.Offset == (uint)i.Have && i.InWindow < Window;

    public Taken Take(in Part part, ReadOnlySpan<byte> bytes, DateTime now)
    {
        if (In is not { } i || i.What != part.What || i.Id != part.Id) return Taken.Stale;
        if (part.Offset != (uint)i.Have || i.PullAt is not null) return Taken.Waiting;
        var count = bytes.Length;
        if (count == 0 || count > i.Length - i.Have || count < MinPartBytes && count != i.Length - i.Have) return Taken.Bad;
        if (i.Buffer.Length < i.Have + count)
            Array.Resize(ref i.Buffer, Math.Min(i.Length, Math.Max(i.Have + count, i.Buffer.Length * 2)));
        bytes.CopyTo(i.Buffer.AsSpan(i.Have));
        i.Have += count;
        i.InWindow++;
        i.ProgressAt = now;
        if (i.Have == i.Length) return Taken.Whole;
        return i.InWindow >= Window ? Taken.More : Taken.Waiting;
    }

    // ------------------------------------------------------------------------------------------------ the frames

    public static byte[] Encode(in Offer o)
    {
        var w = Wire.Begin(Wire.Type.Offer, 16);
        w.Byte((byte)o.What).UInt32(o.Id).UInt32(o.Length).Byte(o.ShortFollows ? (byte)1 : (byte)0);
        return w.ToArray();
    }

    public static byte[] Encode(in Pull p)
    {
        var w = Wire.Begin(Wire.Type.Pull, 16);
        w.Byte((byte)p.What).UInt32(p.Id).UInt32(p.Offset);
        return w.ToArray();
    }

    // The game transport pads a frame to a multiple of 4 bytes: what follows the last field is not read.

    public static Offer DecodeOffer(ReadOnlySpan<byte> frame)
    {
        var r = new NetReader(frame[Wire.HeaderSize..]);
        return new Offer((Wire.Type)r.Byte(), r.UInt32(), r.UInt32(), (r.Byte() & 1) != 0);
    }

    public static Pull DecodePull(ReadOnlySpan<byte> frame)
    {
        var r = new NetReader(frame[Wire.HeaderSize..]);
        return new Pull((Wire.Type)r.Byte(), r.UInt32(), r.UInt32());
    }

    public static Part DecodePart(ReadOnlySpan<byte> frame, out ReadOnlySpan<byte> bytes)
    {
        var r = new NetReader(frame[Wire.HeaderSize..]);
        var part = new Part((Wire.Type)r.Byte(), r.UInt32(), r.UInt32(), r.UInt16());
        bytes = r.Raw(part.Count);
        return part;
    }
}
