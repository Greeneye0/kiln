// SPDX-License-Identifier: MIT
// How the players' games learn what stands on placed things, and the text window's messages: channel kiln:texts (since 1.0),
// required: false. A game without Kiln, or with one before 1.0, has no such channel: it is sent nothing and shows the bare wood.
//
// The server sends the places too (TextStyleRow), so a player's game draws a sign of a mod it does not have. One message carries
// everything (TextUpdate): places, what is gone, what stands where; at most PartBytes, so that a market does not stall the
// connection. A player who joins gets it in parts, one a step, each with what is true when it goes out; changes meanwhile go to
// everybody as usual.
using System.Numerics;

namespace Kiln;

/// <summary>A text place as a player's game gets it, under a number of the server's session.</summary>
internal sealed record TextStyleRow(uint Id, Vector3 At, float Width, float Height, Vector3 Facing, Vector3 Up, UiFont Font, uint Color,
    float LetterSize, float Smallest, ushort Lines, bool Wrap, TextAlign Align, bool Glows, float SurfaceBrightness, float SeenFrom, float DepthBias, bool Marks, float Night)
{
    internal const int Bytes = 100;

    internal static TextStyleRow Of(uint id, TextPlace p)
    {
        var c = PlacedTextColor.Parse(p.Paint) ?? default;
        return new(id, p.At, p.Width, p.Height, Vector3.Normalize(p.Facing), Vector3.Normalize(p.Up), p.Font,
            (uint)c.R << 24 | (uint)c.G << 16 | (uint)c.B << 8 | c.A, p.LetterSize ?? 0, p.SmallestLetters, (ushort)p.Lines, p.Wrap, p.Align,
            p.Glows, p.SurfaceBrightness, p.SeenFrom, p.DepthBias, p.Formatting, p.NightBrightness);
    }

    internal bool Same(TextPlace place) => Of(Id, place) == this;

    internal static void Write(TextStyleRow s, NetWriter w)
    {
        w.UInt32(s.Id);
        V(w, s.At);
        w.Single(s.Width).Single(s.Height);
        V(w, s.Facing);
        V(w, s.Up);
        w.Byte((byte)s.Font).UInt32(s.Color).Single(s.LetterSize).Single(s.Smallest).UInt16(s.Lines).Bool(s.Wrap).Byte((byte)s.Align).Bool(s.Glows)
            .Single(s.SurfaceBrightness).Single(s.SeenFrom).Single(s.DepthBias).Bool(s.Marks).Single(s.Night);
    }

    internal static TextStyleRow Read(ref NetReader r) => new(r.UInt32(), V(ref r), r.Single(), r.Single(), V(ref r), V(ref r), (UiFont)r.Byte(), r.UInt32(),
        r.Single(), r.Single(), r.UInt16(), r.Bool(), (TextAlign)r.Byte(), r.Bool(), r.Single(), r.Single(), r.Single(), r.Bool(), r.Single());

    /// <summary>A server is not trusted either: numbers that would break the drawing are left out.</summary>
    internal bool Sound => At.Length() <= 1e9f && Facing.Length() is > 0.5f and < 2 && Up.Length() is > 0.5f and < 2 &&
        Vector3.Cross(Facing, Up).Length() > 1e-3f && Width is > 0 and <= 65536 && Height is > 0 and <= 65536 &&
        LetterSize is >= 0 and <= 65536 && Smallest is > 0 and <= 65536 && Lines >= 1 &&
        SurfaceBrightness is >= 0.0625f and <= 1 && SeenFrom > 0 && float.IsFinite(SeenFrom) &&
        DepthBias is >= 0 and <= 1000 && Night is >= 0 and <= 1 && Enum.IsDefined(Font) && Enum.IsDefined(Align);

    /// <summary>As Kiln.Ui draws it.</summary>
    internal SurfaceTextStyle Drawn => new(Font, Kiln.Color.FromRgba(Color), Width, Height, LetterSize, Smallest, Lines, Wrap, Align, Glows,
        SurfaceBrightness, SeenFrom, DepthBias, Marks, Night);

    internal static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
    internal static void V(NetWriter w, Vector3 v) => w.Single(v.X).Single(v.Y).Single(v.Z);
    internal static Vector3 V(ref NetReader r) => new(r.Single(), r.Single(), r.Single());
}

/// <summary>One text where it stands.</summary>
internal sealed record PlacedTextRow(uint Entity, uint Style, TextPose Pose, string Text)
{
    internal const int MaxText = 64 * 1024;  // 16,000 letters of 4 bytes

    /// <summary>Its size in a message, at most.</summary>
    internal int Bytes => 80 + System.Text.Encoding.UTF8.GetByteCount(Text);

    internal static void Write(PlacedTextRow t, NetWriter w)
    {
        w.UInt32(t.Entity).UInt32(t.Style).Position(t.Pose.Position);
        w.Single(t.Pose.Rotation.X).Single(t.Pose.Rotation.Y).Single(t.Pose.Rotation.Z).Single(t.Pose.Rotation.W);
        TextStyleRow.V(w, t.Pose.Scale);
        w.String(t.Text);
    }

    internal static PlacedTextRow Read(ref NetReader r) => new(r.UInt32(), r.UInt32(),
        new TextPose(r.Position3(), new Quaternion(r.Single(), r.Single(), r.Single(), r.Single()), TextStyleRow.V(ref r)), r.String(MaxText));

    internal bool Sound => double.IsFinite(Pose.Position.X) && double.IsFinite(Pose.Position.Y) && double.IsFinite(Pose.Position.Z) &&
        Math.Abs(Pose.Position.X) < 1e8 && Math.Abs(Pose.Position.Y) < 1e8 && Math.Abs(Pose.Position.Z) < 1e8 &&
        Pose.Rotation.LengthSquared() is > 0.5f and < 2f && TextStyleRow.Finite(Pose.Scale) && Pose.Scale.Length() is > 1e-3f and < 1e3f;
}

/// <summary>Server to client: what changed. In this order: everything goes (<paramref name="Reset"/>), places, what is gone, what is there.</summary>
internal sealed record TextUpdate(bool Reset, TextStyleRow[] Styles, (uint Entity, uint Style)[] Gone, PlacedTextRow[] Rows)
{
    public const ushort Id = 1;

    public static void Encode(TextUpdate m, NetWriter w)
    {
        w.Bool(m.Reset).UInt16((ushort)m.Styles.Length).UInt16((ushort)m.Gone.Length).UInt16((ushort)m.Rows.Length);
        foreach (var s in m.Styles) TextStyleRow.Write(s, w);
        foreach (var (entity, style) in m.Gone) w.UInt32(entity).UInt32(style);
        foreach (var t in m.Rows) PlacedTextRow.Write(t, w);
    }

    public static TextUpdate Decode(ref NetReader r)
    {
        var reset = r.Bool();
        int styles = r.UInt16(), gone = r.UInt16(), rows = r.UInt16();
        // the counts are the sender's word: lists grow as rows really come
        var s = new List<TextStyleRow>();
        for (var i = 0; i < styles; i++) s.Add(TextStyleRow.Read(ref r));
        var g = new List<(uint, uint)>();
        for (var i = 0; i < gone; i++) g.Add((r.UInt32(), r.UInt32()));
        var t = new List<PlacedTextRow>();
        for (var i = 0; i < rows; i++) t.Add(PlacedTextRow.Read(ref r));
        return new(reset, [.. s], [.. g], [.. t]);
    }
}

/// <summary>Server to client: open the text window.</summary>
/// <param name="Style">The place, so that the window can show the sign and its buttons; null: neither.</param>
internal sealed record TextAsk(uint Token, string Title, string Text, int Letters, int Lines, TextStyleRow? Style = null)
{
    public const ushort Id = 2;
    public static void Encode(TextAsk m, NetWriter w)
    {
        w.UInt32(m.Token).String(Wire.Cut(m.Title, 512)).String(m.Text).UInt16((ushort)m.Letters).UInt16((ushort)m.Lines).Bool(m.Style is not null);
        if (m.Style is { } s) TextStyleRow.Write(s, w);
    }

    public static TextAsk Decode(ref NetReader r) => new(r.UInt32(), r.String(512), r.String(PlacedTextRow.MaxText), Math.Clamp((int)r.UInt16(), 1, PlainText.Longest),
        Math.Max((int)r.UInt16(), 1), r.Bool() && TextStyleRow.Read(ref r) is { Sound: true } s ? s : null);
}

/// <summary>Server to client: a confirmed text was taken (<paramref name="Token"/>'s window closes), or why not.</summary>
internal sealed record TextAnswer(uint Token, bool Ok, string Text)
{
    public const ushort Id = 3;
    public static void Encode(TextAnswer m, NetWriter w) => w.UInt32(m.Token).Bool(m.Ok).String(Wire.Cut(m.Text, 2048));
    public static TextAnswer Decode(ref NetReader r) => new(r.UInt32(), r.Bool(), r.String(2048));
}

/// <summary>Client to server: the player confirmed.</summary>
internal sealed record TextWrite(uint Token, string Text)
{
    public const ushort Id = 4;
    public static void Encode(TextWrite m, NetWriter w) => w.UInt32(m.Token).String(m.Text);
    public static TextWrite Decode(ref NetReader r) => new(r.UInt32(), r.String(PlacedTextRow.MaxText));
}

/// <summary>Who is told, as PlacedTextSync sees them.</summary>
internal interface ITextNet
{
    /// <summary>The players' games with the channel, ready, without this process's own.</summary>
    IReadOnlyList<object> Peers { get; }
    bool Ready(object peer);
    bool Send(object peer, TextUpdate m);
    /// <summary>This process draws too: a game that hosts.</summary>
    void Local(TextUpdate m);
    /// <summary>Called for each game whose channel becomes ready.</summary>
    Action<object>? Joined { set; }
}

/// <summary>Brings every player's game to what the server has.</summary>
internal sealed class PlacedTextSync : ITextSink
{
    internal const int PartBytes = 16 * 1024, PartsPerStep = 4, MostTries = 300;

    private sealed class Joining
    {
        public (uint Entity, uint Style)[]? Rows;
        public int Style, Row, Tries;
    }

    private readonly ITextNet _net;
    private readonly object _gate = new();  // a peer joins on the network's thread
    private readonly Dictionary<uint, TextStyleRow> _styles = [];
    private readonly Dictionary<(uint Entity, uint Style), PlacedTextRow> _rows = [];
    private readonly List<TextStyleRow> _newStyles = [];
    private readonly HashSet<(uint, uint)> _gone = [];
    private readonly Queue<(uint, uint)> _order = [];
    private readonly HashSet<(uint, uint)> _changed = [];
    private readonly Dictionary<object, Joining> _joining = [];
    private bool _reset;

    internal PlacedTextSync(ITextNet net)
    {
        _net = net;
        net.Joined = Join;
    }

    public void Style(TextStyleRow style)
    {
        lock (_gate)
        {
            _styles[style.Id] = style;
            _newStyles.Add(style);
        }
    }

    public void Set(PlacedTextRow row)
    {
        lock (_gate)
        {
            var key = (row.Entity, row.Style);
            _rows[key] = row;
            _gone.Remove(key);
            if (_changed.Add(key)) _order.Enqueue(key);
        }
    }

    public void Clear(uint entity, uint style)
    {
        lock (_gate)
            if (_rows.Remove((entity, style))) _gone.Add((entity, style));
    }

    public void Reset()
    {
        lock (_gate)
        {
            if (_styles.Count + _rows.Count + _gone.Count > 0) _reset = true;
            _styles.Clear();
            _rows.Clear();
            _newStyles.Clear();
            _gone.Clear();
            _order.Clear();
            _changed.Clear();
            _joining.Clear();
        }
    }

    private void Join(object peer)
    {
        lock (_gate)
            if (_styles.Count > 0) _joining[peer] = new Joining();
    }

    public void Step()
    {
        for (var n = 0; n < PartsPerStep && NextChange() is { } part; n++)
        {
            _net.Local(part);
            foreach (var peer in _net.Peers)
            {
                // The first reset would erase this change. Until the peer has all styles, the
                // snapshot below includes it. After that, live changes run alongside the rows.
                lock (_gate) if (_joining.TryGetValue(peer, out var j) && j.Rows is null) continue;
                if (!_net.Send(peer, part))
                    lock (_gate) _joining[peer] = new Joining();  // recover even a lost removal
            }
        }
        KeyValuePair<object, Joining>[] joining;
        lock (_gate)
        {
            if (_joining.Count == 0) return;
            joining = [.. _joining];
        }
        foreach (var (peer, j) in joining) StepJoin(peer, j);
    }

    private TextUpdate? NextChange()
    {
        lock (_gate)
        {
            if (!_reset && _newStyles.Count + _gone.Count + _order.Count == 0) return null;
            var reset = _reset;
            _reset = false;
            var room = PartBytes - 7;  // reset and the three counts
            var styles = _newStyles.Take(room / TextStyleRow.Bytes).ToArray();
            _newStyles.RemoveRange(0, styles.Length);
            room -= styles.Length * TextStyleRow.Bytes;
            // no text before its place: with places left over, the rest waits for the next part
            var gone = _gone.Take(room / 8).ToArray();
            foreach (var g in gone) _gone.Remove(g);
            room -= gone.Length * 8;
            var rows = new List<PlacedTextRow>();
            while (_newStyles.Count == 0 && _order.TryPeek(out var key))
            {
                if (_rows.TryGetValue(key, out var row))
                {
                    if (rows.Count + styles.Length + gone.Length > 0 && row.Bytes > room) break;  // one text alone may be larger than a part
                    room -= row.Bytes;
                    rows.Add(row);
                }
                _order.Dequeue();
                _changed.Remove(key);
            }
            return new(reset, styles, gone, [.. rows]);
        }
    }

    private void StepJoin(object peer, Joining j)
    {
        TextUpdate part;
        int style = j.Style, row = j.Row;
        lock (_gate)
        {
            if (!_joining.TryGetValue(peer, out var now) || now != j) return;
            var room = PartBytes - 7;
            // Styles only append until Reset. Take the row snapshot on the tick thread, after the
            // last style, so a new prop cannot slip between a join and the first accepted part.
            var styles = j.Rows is null ? _styles.Values.Skip(style).Take(room / TextStyleRow.Bytes).ToArray() : [];
            style += styles.Length;
            room -= styles.Length * TextStyleRow.Bytes;
            var rows = new List<PlacedTextRow>();
            if (j.Rows is null && style == _styles.Count) j.Rows = [.. _rows.Keys];
            for (; j.Rows is { } keys && row < keys.Length; row++)
                if (_rows.TryGetValue(keys[row], out var t))
                {
                    if (rows.Count + styles.Length > 0 && t.Bytes > room) break;
                    room -= t.Bytes;
                    rows.Add(t);
                }
            part = new(j.Style == 0 && j.Row == 0, styles, [], [.. rows]);
        }
        var ready = _net.Ready(peer);
        var sent = ready && _net.Send(peer, part);
        lock (_gate)
        {
            if (!_joining.TryGetValue(peer, out var now) || now != j) return;
            if (!sent)
            {
                if (j.Style != style) j.Rows = null;
                if (++j.Tries >= MostTries || !ready) _joining.Remove(peer);
                return;
            }
            (j.Style, j.Row, j.Tries) = (style, row, 0);
            if (j.Rows is { } rest && row == rest.Length) _joining.Remove(peer);
        }
    }
}

/// <summary>The channel kiln:texts, opened at the first service tick so that it is there before anyone joins.</summary>
internal sealed class TextNet : ITextNet
{
    internal const string ChannelName = "kiln:texts", ChannelVersion = "1";
    private static readonly object Gate = new();
    private static NetChannel? _channel;
    private static bool _started;
    private static Action<object>? _joined;
    private static readonly Queue<(EntityId Player, TextWrite Text)> Inbox = [];
    private static readonly Dictionary<EntityId, long> NextWrite = [];
    private const int QueueLimit = 256, WriteIntervalMs = 250;

    internal static void Start()
    {
        lock (Gate)
        {
            if (_started) return;
            _started = true;
        }
        if (!Network.Available) return;
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;  // Kiln's own channel, not a mod's
        try
        {
            using var noModFlow = ModAttribution.WithoutModFlow();
            var ch = Network.Channel(ChannelName, ChannelVersion, required: false)
                .Register<TextUpdate>(TextUpdate.Id, static (m, w) => TextUpdate.Encode(m, w), static (ref NetReader r) => TextUpdate.Decode(ref r),
                    static (m, _) => { if (!Client.IsHosting) PlacedTextView.Apply(m); }, NetDirection.ToClient)
                .Register<TextAsk>(TextAsk.Id, static (m, w) => TextAsk.Encode(m, w), static (ref NetReader r) => TextAsk.Decode(ref r),
                    static (m, _) => { if (!Client.IsHosting) TextWindow.Show(m); }, NetDirection.ToClient)
                .Register<TextAnswer>(TextAnswer.Id, static (m, w) => TextAnswer.Encode(m, w), static (ref NetReader r) => TextAnswer.Decode(ref r),
                    static (m, _) => { if (!Client.IsHosting) TextWindow.Answered(m); }, NetDirection.ToClient)
                .Register<TextWrite>(TextWrite.Id, static (m, w) => TextWrite.Encode(m, w), static (ref NetReader r) => TextWrite.Decode(ref r),
                    static (m, ctx) => Enqueue(ctx.Player, m), NetDirection.ToServer);
            ch.Ready += static peer =>
            {
                if (!peer.IsServer) _joined?.Invoke(peer);
            };
            if (Client.IsClient) Network.Disconnected += static peer => { if (peer.IsServer) PlacedTextView.Left(); };
            _channel = ch;
        }
        catch (Exception e)
        {
            BlocksBridge.Log(LogLevel.Warn, $"kiln.blocks: the channel {ChannelName} is unavailable: {e.Message}");
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    // Only a server with a text tick needs an inbox. Charge even invalid tokens to their sender
    // before doing any world lookups or replying. A stalled tick never drains an unbounded producer.
    internal static bool Enqueue(EntityId player, TextWrite m)
    {
        if (player.IsNone || !PlacedTextRules.Ticking) return false;
        lock (Gate)
        {
            var now = PlacedTextRules.World.NowMs;
            if (Inbox.Count >= QueueLimit || NextWrite.TryGetValue(player, out var next) && now < next) return false;
            if (NextWrite.Count >= QueueLimit)
            {
                foreach (var old in NextWrite.Where(x => x.Value <= now).Select(x => x.Key).ToArray()) NextWrite.Remove(old);
                if (NextWrite.Count >= QueueLimit) return false;
            }
            NextWrite[player] = now + WriteIntervalMs;
            Inbox.Enqueue((player, m));
            return true;
        }
    }

    internal static void Pump()
    {
        (EntityId Player, TextWrite Text)[] batch;
        lock (Gate)
        {
            if (Inbox.Count == 0) return;
            batch = Inbox.ToArray();
            Inbox.Clear();
        }
        foreach (var x in batch) PlacedTextRules.Written(x.Player, x.Text);
    }

    internal static void Clear()
    {
        lock (Gate)
        {
            Inbox.Clear();
            NextWrite.Clear();
        }
    }

    internal static bool IsLocal(EntityId player) => Client.Available && Client.IsHosting && Client.HasLocalPlayer && Client.LocalPlayer == player;

    internal static NetPeer? PeerOf(EntityId player) =>
        _channel is not null && Network.PeerOf(player) is { } peer && peer.HasChannel(ChannelName) ? peer : null;

    internal static bool SendTo<T>(EntityId player, T message) where T : notnull => PeerOf(player) is { } peer && _channel!.SendTo(peer, message);

    /// <summary>The client's confirmed text: to the server, or to this process's own server half.</summary>
    internal static bool SendWrite(TextWrite m) =>
        Client.Available && Client.IsHosting && Client.HasLocalPlayer ? Enqueue(Client.LocalPlayer, m) : _channel?.SendToServer(m) == true;

    public Action<object>? Joined { set => _joined = value; }

    public IReadOnlyList<object> Peers
    {
        get
        {
            if (_channel is null) return [];
            var local = Client.Available && Client.IsHosting && Client.HasLocalPlayer ? Client.LocalPlayer : EntityId.None;
            return [.. Network.Peers.Where(p => p.State == NetPeerState.Ready && !p.IsServer && p.HasChannel(ChannelName) && (local.IsNone || p.Player != local))];
        }
    }

    public bool Ready(object peer) => peer is NetPeer { State: NetPeerState.Ready };
    public bool Send(object peer, TextUpdate m) => _channel is { } ch && peer is NetPeer p && ch.SendTo(p, m);

    public void Local(TextUpdate m)
    {
        if (Client.Available && Client.IsHosting) PlacedTextView.Apply(m);
    }
}
