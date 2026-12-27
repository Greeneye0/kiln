// SPDX-License-Identifier: MIT
namespace Kiln;

// The schedule goes one way. Nothing in the reply supplies a position, an edit or a server displacement.
internal readonly record struct AirMessage(ulong Session, AirChange Change, long From = 0);
internal readonly record struct AirReport(ulong Session, bool Active, AirSample[] Samples);

internal static class AirWire
{
    internal const int Batch = 16;

    internal static void Write(AirMessage m, NetWriter w)
    {
        var edit = m.Change;
        w.UInt64(m.Session).Int64(m.From).UInt64(edit.Id).Int64(edit.At).Bool(edit.Column != null);
        if (edit.Column is not { } c) return;
        w.Position(c.Foot).Double(c.Ceiling).Double(c.Radius).Double(c.Speed).Double(c.Duration)
            .Double(c.HalfDepth ?? 0).Double(c.SoftEdge).Double(c.SoftTop).Double(c.SoftBottom)
            .Double(c.RampIn).Double(c.RampOut).Double(c.Delay).String(edit.Owner).Bool(edit.Named);
    }

    internal static AirMessage Read(ref NetReader r)
    {
        var session = r.UInt64();
        var from = r.Int64();
        var id = r.UInt64();
        var at = r.Int64();
        AirColumn? column = null;
        var owner = "";
        var named = false;
        if (r.Bool())
        {
            var c = new AirColumn(r.Position3(), r.Double(), r.Double(), r.Double(), r.Double());
            var depth = r.Double();
            column = c with { HalfDepth = depth == 0 ? null : depth, SoftEdge = r.Double(), SoftTop = r.Double(),
                SoftBottom = r.Double(), RampIn = r.Double(), RampOut = r.Double(), Delay = r.Double() };
            owner = r.String();
            named = r.Bool();
        }
        if (session == 0 || id == 0 || at < 0 || from < 0 || column is { Valid: false } || !TransportPadding.Is(r.Rest()))
            throw new NetFormatException("invalid air current");
        return new(session, new(id, at, column, owner, named), from);
    }

    internal static void WriteReport(AirReport m, NetWriter w)
    {
        w.UInt64(m.Session).Bool(m.Active).Byte(checked((byte)m.Samples.Length));
        foreach (var s in m.Samples) w.Int64(s.Clock).Byte((byte)s.Ticks).UInt64(s.Id).Int64(s.Units);
    }

    internal static AirReport ReadReport(ref NetReader r)
    {
        var session = r.UInt64();
        var active = r.Bool();
        var count = r.Byte();
        if (session == 0 || count > Batch || !active && count > 0) throw new NetFormatException("invalid air report");
        var samples = new AirSample[count];
        for (var i = 0; i < count; i++)
        {
            var clock = r.Int64();
            var ticks = r.Byte();
            if (ticks is < 1 or > 3) throw new NetFormatException("invalid air step");
            samples[i] = new(clock, ticks, r.UInt64(), 0, r.Int64());
        }
        if (!TransportPadding.Is(r.Rest())) throw new NetFormatException("trailing air report data");
        return new(session, active, samples);
    }
}
