// SPDX-License-Identifier: MIT
// A barber draft on a server the player only joined (1.0), over the channel kiln:character_editor v1 (CharacterEditorOpenNet
// has the channel and messages 1 and 2). The game's half of a draft goes to the server as the game sends it; what the game
// has no place for (a shape, custom parts, a mod's preset, styles and colours) goes here. Nothing is sent for a player no mod
// drafts for, and nothing to a server without the channel (33.x).
// Messages (integers little-endian):
//   3 client -> server  news:    u64 opening (which barber visit, rising), u8 what (1 opened, 2 a draft is staged, 3 none is)
//   4 client -> server  draft:   u64 opening, 44 bytes the game's customization setup as finished, str the layer (JSON)
//   5 server -> client  size:    str the shape the player's own character has (JSON, empty: the game's size)
//
// The server believes little of it:
//   - only a ready client's word, only about its own player, one draft a visit, one a second at most
//   - the setup in message 4 only says what to wait for: the game's half is what the game itself put in the character
//   - the layer is read field by field: contents this server doesn't know, contents of the game's own (which the game's
//     barber checks), data by newer Kilns and hidden regions are left out; every mod content has its unlock rule asked
// A server can't see whether that player stands at a barber: the game has no such state in the world.
//
// One change: the game's own update arrives some frames before the draft, so once a client says that a draft is staged, the
// next update of its look waits for the draft, HoldMs at most (AppearanceRuntime.ObservePlayer).
using System.Text;
using System.Text.Json;

namespace Kiln;

internal sealed record EditorBarberNews(ulong Opening, byte What)
{
    internal const byte Opened = 1, Staged = 2, Nothing = 3;
    internal static void Encode(EditorBarberNews m, NetWriter w) => w.UInt64(m.Opening).Byte(m.What);
    internal static EditorBarberNews Decode(ref NetReader r) => new(r.UInt64(), r.Byte());
}

internal sealed record EditorBarberDraft(ulong Opening, byte[] Setup, string Layer)
{
    internal const int LayerBytes = 32 * 1024;
    internal static void Encode(EditorBarberDraft m, NetWriter w) => w.UInt64(m.Opening).Raw(m.Setup).String(m.Layer);
    internal static EditorBarberDraft Decode(ref NetReader r) =>
        new(r.UInt64(), r.Raw(CharacterEditorNative.SetupBytes).ToArray(), r.String(LayerBytes));
}

internal sealed record EditorOwnSize(string Shape)
{
    internal static void Encode(EditorOwnSize m, NetWriter w) => w.String(m.Shape);
    internal static EditorOwnSize Decode(ref NetReader r) => new(r.String(EditorBarberDraft.LayerBytes));
}

internal static class CharacterEditorDraftNet
{
    /// <summary>How long a player's update of the game waits for its draft.</summary>
    internal const long HoldMs = 3_000;
    /// <summary>After a wait for nothing: no other for that client meanwhile.</summary>
    internal const long NoHoldMs = 30_000;
    /// <summary>How long a draft waits for the game's half of it.</summary>
    internal const long GameMs = 2_000;
    /// <summary>How long a draft waits for a character that can't be read.</summary>
    internal const long GiveUpMs = 10_000;
    internal const long BetweenDraftsMs = 1_000;
    private const long OwedMs = 60_000;
    private const int MostPlaces = 64;

    private sealed class Visit
    {
        public ulong Opening, Finished;
        public bool Staged;
        public long HeldSince = -1, NoHoldBefore = long.MinValue, NoDraftBefore = long.MinValue;
        public (EntityId Player, LookOverlayValue Layer, CharacterLook Game, long At)? Draft;
    }

    private static readonly object Sync = new();
    // Server: only clients that said something.
    private static readonly Dictionary<NetPeer, Visit> Visits = [];
    // Server: characters whose size their own player hasn't been told yet, and since when; and those it was told of.
    private static readonly Dictionary<EntityId, (BodyShape Shape, long Since)> Owed = [];
    private static readonly HashSet<EntityId> Told = [];
    // Joined client.
    private static BodyShape? _own;
    private static NetPeer? _ownFrom, _saidTo;
    private static bool _staged;

    // Test seams, beside CharacterEditorOpenNet's PeerOf, Server and Now.
    internal static Func<EditorBarberNews, bool> SendNews = LiveSend;
    internal static Func<EditorBarberDraft, bool> SendDraft = LiveSend;
    internal static Func<NetPeer, EditorOwnSize, bool> SendOwn = static (peer, m) => CharacterEditorOpenNet.Channel?.SendTo(peer, m) == true;
    internal static Func<EntityId, LookOverlayValue, CharacterLook, long, bool?> Apply = AppearanceRuntime.ApplyJoinedBarberDraft;

    private static bool LiveSend<T>(T m) where T : class => CharacterEditorOpenNet.Channel?.SendToServer(m) == true;

    internal static NetChannel Register(NetChannel channel) => channel
        .Register<EditorBarberNews>(3, EditorBarberNews.Encode, static (ref NetReader r) => EditorBarberNews.Decode(ref r),
            static (m, ctx) => OnNews(ctx.Sender, m), NetDirection.ToServer)
        .Register<EditorBarberDraft>(4, EditorBarberDraft.Encode, static (ref NetReader r) => EditorBarberDraft.Decode(ref r),
            static (m, ctx) => OnDraft(ctx.Sender, m), NetDirection.ToServer)
        .Register<EditorOwnSize>(5, EditorOwnSize.Encode, static (ref NetReader r) => EditorOwnSize.Decode(ref r),
            static (m, ctx) => OnOwnSize(ctx.Sender, m), NetDirection.ToClient);

    // ---- Joined client ----

    private static NetPeer? Server => CharacterEditorOpenNet.Server() is { IsServer: true, State: NetPeerState.Ready } s &&
        s.HasChannel(CharacterEditorOpenNet.ChannelName) ? s : null;

    /// <summary>The server this client joined takes whole drafts.</summary>
    internal static bool ServerTakesDrafts => Server is not null;

    internal static void Opened(long opening)
    {
        lock (Sync)
        {
            _staged = false;
            // a visit without a draft matters only to a server that had one of this player: what it still expects is over
            if (Server is not { } server || !ReferenceEquals(server, _saidTo)) return;
            SendNews(new((ulong)opening, EditorBarberNews.Opened));
        }
    }

    internal static void Staged(long opening, bool any)
    {
        lock (Sync)
        {
            if (Server is not { } server || (any == _staged && ReferenceEquals(server, _saidTo))) return;
            if (!any && !_staged) return;
            _staged = any;
            _saidTo = server;
            SendNews(new((ulong)opening, any ? EditorBarberNews.Staged : EditorBarberNews.Nothing));
        }
    }

    /// <summary>The barber closed. <paramref name="layer"/> null: cancelled, or nothing left that the game has no place for.</summary>
    internal static void Finished(long opening, LookOverlayValue? layer, ReadOnlySpan<byte> setup)
    {
        lock (Sync)
        {
            if (Server is not { } server)
            {
                _staged = false;
                return;
            }
            var told = layer is { IsEmpty: false } && SendDraft(new((ulong)opening, setup.ToArray(), Write(layer)));
            if (told) (_staged, _saidTo) = (false, server);
            else Staged(opening, false);
        }
    }

    /// <summary>The own character's shape with its proportions, as this server told it. Null: it told none.</summary>
    internal static BodyShape? OwnShape
    {
        get { lock (Sync) return _own is not null && ReferenceEquals(_ownFrom, CharacterEditorOpenNet.Server()) ? _own : null; }
    }

    internal static void OnOwnSize(NetPeer from, EditorOwnSize m)
    {
        if (!ReferenceEquals(from, Server)) return;
        lock (Sync) (_own, _ownFrom) = (Read<LookShapeValue>(m.Shape)?.ToShape(), from);
        CharacterEditorShape.OwnMayHaveChanged(any: false);  // what is drawn comes with everybody's frames
    }

    // ---- Server ----

    private static bool Serves(NetPeer from) => from is { IsServer: false, State: NetPeerState.Ready } && !from.Player.IsNone &&
        !(CharacterEditorRuntime.Host is { IsHosting: true } host && host.LocalPlayer == from.Player);  // its own drafts go in process

    internal static void OnNews(NetPeer from, EditorBarberNews m)
    {
        if (!Serves(from) || m.What is < EditorBarberNews.Opened or > EditorBarberNews.Nothing) return;
        lock (Sync)
        {
            var v = VisitOf(from);
            if (m.Opening < v.Opening) return;
            v.Opening = m.Opening;
            v.Staged = m.What == EditorBarberNews.Staged && CharacterEditorOpenNet.Now() >= v.NoHoldBefore;
            v.HeldSince = -1;
        }
    }

    internal static void OnDraft(NetPeer from, EditorBarberDraft m)
    {
        if (!Serves(from)) return;
        var now = CharacterEditorOpenNet.Now();
        lock (Sync)
        {
            var v = VisitOf(from);
            v.Staged = false;
            v.HeldSince = -1;
            if (m.Opening <= v.Finished || m.Opening < v.Opening || now < v.NoDraftBefore)
            {
                Drop(from, "it came twice, or too soon after another");
                return;
            }
            (v.Opening, v.Finished, v.NoDraftBefore) = (m.Opening, m.Opening, now + BetweenDraftsMs);
            if (Read<LookOverlayValue>(m.Layer) is not { } read)
            {
                Drop(from, "it can't be read");
                return;
            }
            var layer = Known(read, out var unknown);
            if (unknown.Count != 0) Log(LogLevel.Info, $"player {from.Player.Value}: the barber draft goes on without {string.Join(", ", unknown.Take(8))}: not this server's");
            if (layer.IsEmpty) return;
            v.Draft = (from.Player, layer, CharacterLook.DecodeComponent(m.Setup), now);
        }
    }

    /// <summary>An update of the game's for this player waits: a draft with the rest of the choice is on its way, or here.</summary>
    internal static bool Holds(EntityId player)
    {
        lock (Sync)
        {
            if (Visits.Count == 0 || Of(player) is not { } v) return false;
            if (v.Draft is not null) return true;
            if (!v.Staged) return false;
            var now = CharacterEditorOpenNet.Now();
            if (v.HeldSince < 0) v.HeldSince = now;
            if (now - v.HeldSince < HoldMs) return true;
            v.Staged = false;
            v.NoHoldBefore = now + NoHoldMs;
            return false;
        }
    }

    /// <summary>The barber visit of a joined player that spoke of one, else null.</summary>
    internal static long? OpeningOf(EntityId player)
    {
        lock (Sync) return Visits.Count != 0 && Of(player) is { } v ? (long)v.Opening : null;
    }

    /// <summary>Each server tick, before the players' looks are read: drafts whose game half is there become one change.</summary>
    internal static void Pump(Func<EntityId, CharacterLook?> gameOf)
    {
        List<(NetPeer Peer, Visit Visit, EntityId Player, LookOverlayValue Layer, CharacterLook Game, long At)> due = [];
        lock (Sync)
        {
            if (Visits.Count == 0 && Owed.Count == 0) return;
            foreach (var (peer, v) in Visits)
                if (v.Draft is { } d) due.Add((peer, v, d.Player, d.Layer, d.Game, d.At));
            TellOwedLocked();
        }
        foreach (var d in due)
        {
            var waited = CharacterEditorOpenNet.Now() - d.At;
            var game = d.Peer.Player == d.Player ? gameOf(d.Player) : null;
            if (game is null ? waited < GiveUpMs && d.Peer.Player == d.Player : game != d.Game && waited < GameMs) continue;
            bool? done = false;
            try
            {
                if (game is not null) done = Apply(d.Player, d.Layer, game, (long)d.Visit.Opening);
            }
            catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException or InvalidDataException)
            {
                Log(LogLevel.Warn, $"player {d.Player.Value}: the barber draft can't be applied: {e.Message}");
            }
            if (done is null && waited < GiveUpMs) continue;
            lock (Sync)
                if (d.Visit.Draft is { } now && ReferenceEquals(now.Layer, d.Layer)) d.Visit.Draft = null;
        }
    }

    /// <summary>Server: the shape of a character changed. Its own player's client gets it whole: the frames everybody gets have
    /// the proportions resolved to bones, and a slider has to start somewhere.</summary>
    internal static void OwnShapeChanged(EntityId player, BodyShape? shape)
    {
        if (!player.IsPlayer) return;
        lock (Sync)
        {
            var normal = shape is null || shape.IsNormal;
            if (normal && !Told.Contains(player))
            {
                Owed.Remove(player);
                return;
            }
            Owed[player] = (normal ? BodyShape.Normal : shape!, CharacterEditorOpenNet.Now());
        }
    }

    private static void TellOwedLocked()
    {
        if (Owed.Count == 0) return;
        foreach (var (player, (shape, since)) in Owed.ToArray())
        {
            if (CharacterEditorOpenNet.ReadyPeer(player) is { } peer)
            {
                SendOwn(peer, new(shape.IsNormal ? "" : JsonSerializer.Serialize(LookShapeValue.From(shape), CharacterEditorRuntime.OverlayJsonOptions)));
                if (shape.IsNormal) Told.Remove(player);
                else Told.Add(player);
            }
            else if (CharacterEditorOpenNet.Now() - since < OwedMs) continue;  // still joining; or it has no Kiln 1.0
            Owed.Remove(player);
        }
    }

    internal static void OnPeerLeft(NetPeer peer)
    {
        lock (Sync)
        {
            Visits.Remove(peer);
            Owed.Remove(peer.Player);
            Told.Remove(peer.Player);
        }
    }

    internal static void OnServerStopping()
    {
        lock (Sync)
        {
            Visits.Clear();
            Owed.Clear();
            Told.Clear();
        }
    }

    private static Visit VisitOf(NetPeer peer) => Visits.TryGetValue(peer, out var v) ? v : Visits[peer] = new();

    private static Visit? Of(EntityId player)
    {
        foreach (var (peer, v) in Visits)
            if (peer.Player == player) return v;
        return null;
    }

    private static void Drop(NetPeer from, string why) => Log(LogLevel.Info, $"player {from.Player.Value}: a barber draft is left out: {why}");
    private static void Log(LogLevel level, string text) => CharacterEditorRuntime.Host.Log(level, text);

    // ---- The layer ----

    /// <summary>What a draft says: no hidden regions (a mod's own switch, no choice at a barber), nothing this Kiln can't name.</summary>
    internal static string Write(LookOverlayValue layer)
    {
        var said = layer.Copy();
        (said.Regions, said.Extra) = (null, null);
        return JsonSerializer.Serialize(said, CharacterEditorRuntime.OverlayJsonOptions);
    }

    private static T? Read<T>(string json) where T : class
    {
        if (json.Length == 0) return null;
        try { return JsonSerializer.Deserialize<T>(json, CharacterEditorRuntime.OverlayJsonOptions); }
        catch (Exception e) when (e is JsonException or NotSupportedException or ArgumentException) { return null; }
    }

    /// <summary>A client's layer with only what this server knows and the game's own barber doesn't decide.</summary>
    internal static LookOverlayValue Known(LookOverlayValue said, out List<string> unknown)
    {
        List<string> left = [];
        var o = new LookOverlayValue
        {
            Body = said.Body is { } body && body is not ((byte)BodyType.Female or (byte)BodyType.Male) ? body : null,
            Preset = Id(said.Preset, "a preset", static id => !CharacterCatalog.IsGamePreset(new(id)) && ModLooks.Preset(id) is not null),
            Voice = Id(said.Voice, "a voice", static id => !CharacterCatalog.IsGameVoice(new(id)) && CharacterCatalog.Voice(new(id)) is not null),
            Hair = Id(said.Hair, "a hairstyle", Style),
            Beard = Id(said.Beard, "a beard", Style),
            HairColor = Id(said.HairColor, "a hair colour", Color),
            BeardColor = Id(said.BeardColor, "a beard colour", Color),
            Skin = Id(said.Skin, "a skin colour", Color),
            EyeBrows = Id(said.EyeBrows, "an eyebrow colour", Color),
            Eyes = Id(said.Eyes, "an eye colour", Color),
        };
        if (said.Shape is { } shape)
        {
            var size = shape.ToShape();  // a factor that is none reads as the game's
            o.Shape = LookShapeValue.From(size) ?? new();
            o.NormalShape = size.IsNormal;
        }
        foreach (var (name, item) in said.Parts ?? [])
        {
            if (LookOverlayValue.TryParsePartKey(name, out var slot) && (item == 0 || CharacterCatalog.Part(new(item)) is not null))
                (o.Parts ??= new(StringComparer.OrdinalIgnoreCase))[slot.ToString()] = item;
            else left.Add("a body part");
        }
        foreach (var (place, part) in said.Places ?? [])
        {
            if (part is not null && (o.Places?.Count ?? 0) < MostPlaces && BodyPlaceCatalog.Place(place) is not null &&
                BodyPlaceCatalog.PartByItem(part.Part) is not null)
                (o.Places ??= new(StringComparer.Ordinal))[place] = new() { Part = part.Part, Colors = part.Colors is { Length: <= 16 } c ? [.. c] : null };
            else left.Add("a part in a mod's place");
        }
        unknown = left;
        return o;

        uint Id(uint id, string what, Func<uint, bool> known)
        {
            if (id == 0 || known(id)) return id;
            left.Add(what);
            return 0;
        }
        static bool Style(uint id) => !CharacterCatalog.IsGameStyle(new(id)) && (CharacterCatalog.Style(new(id)) is not null || CharacterCatalog.Part(new(id)) is not null);
        static bool Color(uint id) => ModLooks.Color(id) is not null;
    }

    internal static void ResetForTests()
    {
        OnServerStopping();
        lock (Sync) (_own, _ownFrom, _saidTo, _staged) = (null, null, null, false);
        SendNews = LiveSend;
        SendDraft = LiveSend;
        SendOwn = static (peer, m) => CharacterEditorOpenNet.Channel?.SendTo(peer, m) == true;
        Apply = AppearanceRuntime.ApplyJoinedBarberDraft;
    }
}
