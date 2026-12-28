// SPDX-License-Identifier: MIT
// Mods' character presets as tiles in the first tab of the game's own creator and barber (0.2.0-dev.33.42;
// CharacterPresetBlock.InCreator, capability ui.character_editor.presets). Native puts the tiles after the game's and hears
// here which there are, with which lock and picture, and which one is the draft's.
//
// THE RULE: an id the game doesn't know draws no body, on every client and in the save. A tile carries its BASE's id, for the
// game it is that preset; a mod's id is only ever a key between native and this file, and goes into Kiln's look layer
// (AppearanceRuntime.Split), never into the game's bytes.
//
// Where a tile is offered, and when it is locked:
//   - the creator: every preset that asks; no character is there yet to ask a rule about, so any rule but Always locks it
//   - the barber in a world this game hosts: the rule is asked on the server tick, about the player
//   - the barber on a joined server: only what that server says it has (message 6 of kiln:character_editor), with its answer
//     to the rule. An older or missing Kiln there can't keep the choice (CharacterEditor.KeepsWholeDraft): no tile. The
//     game's page has no place to say why one is locked.
// A preset asks for nothing: no list, no question, nothing sent.
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Kiln;

/// <summary>One tile as native takes it. <paramref name="Image"/> 0: the base's picture with the name on it.</summary>
internal readonly record struct PresetTile(uint Id, uint Base, bool Locked, bool BaseKnown, ulong Image, string Name);

/// <summary>Server to one client: the mod preset its character has (0: none), and the presets with a tile, each with what its
/// rule says about that player.</summary>
internal sealed record EditorPresetTiles(uint Own, (uint Id, bool Allowed)[] Tiles)
{
    internal const int Most = 1024;
    internal static void Encode(EditorPresetTiles m, NetWriter w)
    {
        w.UInt32(m.Own).UInt16((ushort)m.Tiles.Length);
        foreach (var (id, allowed) in m.Tiles) w.UInt32(id).Bool(allowed);
    }
    internal static EditorPresetTiles Decode(ref NetReader r)
    {
        var own = r.UInt32();
        var count = r.UInt16();
        if (count > Most) throw new NetFormatException("too many preset tiles");
        var tiles = new (uint, bool)[count];
        for (var i = 0; i < count; i++) tiles[i] = (r.UInt32(), r.Bool());
        return CharacterEditorDraftNet.Complete(new EditorPresetTiles(own, tiles), ref r);
    }
    public bool Equals(EditorPresetTiles? o) => o is not null && Own == o.Own && Tiles.AsSpan().SequenceEqual(o.Tiles);
    public override int GetHashCode() => HashCode.Combine(Own, Tiles.Length);
}

internal static class CharacterEditorPresets
{
    /// <summary>What the game's tab holds, its own tiles counted.</summary>
    internal const int TabHolds = 64; // kiln-game-value: sigdb ui/BuildCustomizationTabs (the tab's inline capacity)
    private const int MostModTiles = 39; // kiln-game-value: sigdb ui/BuildCustomizationTabs (64 minus 25 game faces)
    internal const int PictureWidth = 256, PictureHeight = 384;
    private const int MostPictureEdge = 1024;
    private const long MostPictureBytes = 16 << 20;
    private const long AskAgainMs = 10_000, LookMs = 250;

    // Taken before CharacterEditorRuntime.Gate, never inside it or the look layer's locks.
    private static readonly object Sync = new();
    private readonly record struct Seen(int Version, int Revision, uint Session, CharacterEditorMode Mode, bool Hosting, EntityId Player,
        bool Available, bool ServerKeeps);
    private static Seen? _seen;
    private static PresetTile[] _sent = [];
    private static volatile bool _any;     // native has tiles
    private static int _revision;          // a rule's answer, the server's list or a picture changed
    private static string _leftOut = "";   // the last warning about a full tab
    private static bool _saidOff;
    // the page
    private static ulong _pick;
    private static (ulong Key, ulong Pick, uint Flags) _marked;
    // rules (hosted world), asked on the server tick
    private static HashSet<uint> _allowed = [];
    private static EntityId _allowedFor, _askedFor;
    private static (int Version, long Opening) _asked;
    private static long _askedAt;
    // a joined server's word
    private static NetPeer? _from;
    private static EditorPresetTiles? _said;
    // pictures native has, by file
    private readonly record struct Picture(long Length, DateTime Written, ulong Key);
    private static readonly Dictionary<string, Picture> Pictures = new(StringComparer.Ordinal);
    private static int _readFor = -1;
    private static string[] _files = [];
    private static bool _reading;
    // server: what each client was told
    private sealed class Told
    {
        public int Version;
        public long At;
        public CharacterKey For;
        public EditorPresetTiles? Last;
    }
    private static readonly Dictionary<NetPeer, Told> Clients = [];
    private static volatile bool _told;    // somebody was told of tiles
    private static long _lookedAt = long.MinValue;

    // Test seams.
    internal static Func<NetPeer, EditorPresetTiles, bool> Send = LiveSend;
    internal static Action<Action> Background = static work => _ = Task.Run(work);

    private static bool LiveSend(NetPeer peer, EditorPresetTiles m) => CharacterEditorOpenNet.Channel?.SendTo(peer, m) == true;

    internal static bool Available(ICharacterEditorHost host) => !host.IsDedicatedServer && host.NativeAvailable && host.PresetTilesAvailable;

    /// <summary>The presets that have a tile now.</summary>
    internal static IReadOnlyList<CharacterPresetInfo> Current
    {
        get
        {
            if (!_any) return [];
            PresetTile[] sent;
            lock (Sync) sent = _sent;
            return [.. sent.Select(t => CharacterCatalog.Preset(new(t.Id))).OfType<CharacterPresetInfo>()];
        }
    }

    /// <summary>Each UI frame. As long as no preset asks for a tile this reads two fields.</summary>
    internal static void OnUiFrame(CharacterEditorMode mode)
    {
        if (!_any && !ModLooks.AnyInCreator) return;
        var host = CharacterEditorRuntime.Host;
        var now = new Seen(ModLooks.Version, Volatile.Read(ref _revision), host.ClientWorldSession, mode, host.IsHosting, host.LocalPlayer,
            Available(host), CharacterEditorDraftNet.ServerTakesDrafts);
        lock (Sync)
        {
            if (_seen == now) return;
            _seen = now;
            Offer(host, now);
        }
        Mark(host);
    }

    private static void Offer(ICharacterEditorHost host, Seen now)
    {
        var asking = now.Available ? ModLooks.Snapshot().Presets.Where(static p => p.InCreator).ToArray() : [];
        if (!now.Available && !_saidOff && ModLooks.AnyInCreator && host.NativeAvailable)
        {
            _saidOff = true;
            host.Log(LogLevel.Info, "mods' presets get no tiles in the game's creator and barber here " +
                $"({CharacterEditor.PresetTilesCapability} is off): the game's own list stays as it is");
        }
        var tiles = new List<PresetTile>(asking.Length);
        foreach (var p in asking)
        {
            if (Locked(p, now) is not { } locked) continue;
            var listed = CharacterCatalog.Preset(p.Base) is { Offered: true };
            if (!listed && !CharacterCatalog.FromGame) continue;  // nothing says that this game has the base
            tiles.Add(new(p.Id, p.Base.Value, locked, !listed, ImageOf(p), p.Name));
        }
        var room = Math.Clamp(TabHolds - CharacterCatalog.Presets.Count(static p => p.Offered), 0, MostModTiles);
        var left = string.Join(", ", tiles.Skip(room).Select(t => ModLooks.Preset(t.Id) is { } p ? $"{p.Mod}:{p.Block}" : t.Name));
        if (left != _leftOut && left.Length != 0)
            host.Log(LogLevel.Warn, $"the game's tab holds {TabHolds} tiles, {room} beside its own: no tile for {left} (mods' own pickers still have them)");
        _leftOut = left;
        PresetTile[] next = [.. tiles.Take(room)];
        if (!next.AsSpan().SequenceEqual(_sent))
        {
            if (!_any && next.Length == 0) _sent = [];
            else _sent = host.SetPresets(CharacterEditorRuntime.GetDraftOverlayOwner(), next) == 0 ? next : [];
            _any = _sent.Length != 0;
        }
        ReadPictures(host, now, asking);
    }

    /// <summary>Null: no tile here.</summary>
    private static bool? Locked(ModPreset p, in Seen now)
    {
        if (now.Mode == CharacterEditorMode.Creation || now.Session == 0) return !p.Unlock.IsAlways;
        if (now.Hosting) return !p.Unlock.IsAlways && !(_allowedFor == now.Player && _allowed.Contains(p.Id));
        if (!now.ServerKeeps || _said is not { } said || !ReferenceEquals(_from, CharacterEditorOpenNet.Server())) return null;
        foreach (var (id, allowed) in said.Tiles)
            if (id == p.Id) return !allowed;
        return null;
    }

    // ---- which tile is the draft's ----

    /// <summary>The page opened, the player picked a tile, or the barber was reset: answers name this pick from here on.</summary>
    internal static void Picked(ulong key, ulong pick)
    {
        lock (Sync)
        {
            _pick = pick;
            _marked = (key, pick, key != 0 ? CharacterEditorNative.DraftHasMore : 0);  // as native has it already
        }
    }

    /// <summary>The mod preset the character at the barber has (0: none known).</summary>
    internal static uint Held(ICharacterEditorHost host)
    {
        if (host.ClientWorldSession == 0) return 0;
        if (host.IsHosting) return host.HeldPreset(host.LocalPlayer);
        lock (Sync) return _said is { } said && ReferenceEquals(_from, CharacterEditorOpenNet.Server()) ? said.Own : 0;
    }

    /// <summary>Native marks the tile of the draft's preset. Nothing is said as long as there is neither a tile nor a draft.</summary>
    internal static void Mark(ICharacterEditorHost host)
    {
        if (!Available(host)) return;
        var held = _any ? Held(host) : 0;
        lock (Sync)
        {
            var (preset, more) = CharacterEditorRuntime.ChosenPreset(held);
            var key = preset != 0 && Array.Exists(_sent, t => t.Id == preset) ? preset : 0u;
            var kept = more && (host.IsHosting || CharacterEditorDraftNet.ServerTakesDrafts);
            (ulong Key, ulong Pick, uint Flags) want = (key, _pick, kept ? CharacterEditorNative.DraftHasMore : 0u);
            if (want != _marked && host.MarkPreset(want.Key, want.Pick, want.Flags) == 0) _marked = want;
        }
    }

    // ---- the rules, in a world this game hosts ----

    private static bool Conditional(ModPreset p) => p.InCreator && p.Unlock is { IsAlways: false, IsModOnly: false };

    /// <summary>Server tick: asks the presets' rules about this game's own player, at an opening, and every ten seconds while
    /// the barber is open.</summary>
    internal static void AskRules(CharacterEditorMode mode)
    {
        if (!ModLooks.AnyInCreator) return;
        var host = CharacterEditorRuntime.Host;
        var player = host.IsHosting ? host.LocalPlayer : EntityId.None;
        if (player.IsNone) return;
        var now = CharacterEditorOpenNet.Now();
        var asked = (ModLooks.Version, CharacterEditorRuntime.BarberOpening);
        lock (Sync)
        {
            if (_askedFor == player && _asked == asked && (mode != CharacterEditorMode.Barber || now - _askedAt < AskAgainMs)) return;
            (_askedFor, _asked, _askedAt) = (player, asked, now);
        }
        // no lock held: a mod's own test runs here
        HashSet<uint> allowed = [.. ModLooks.Snapshot().Presets.Where(Conditional).Where(p => p.Unlock.Allows(player)).Select(static p => p.Id)];
        lock (Sync)
        {
            if (allowed.SetEquals(_allowed) && _allowedFor == player) return;
            (_allowed, _allowedFor) = (allowed, player);
            _revision++;
        }
    }

    // ---- the pictures ----

    private static ulong ImageOf(ModPreset p) => p.Preview is { } file && Pictures.TryGetValue(file, out var read) ? read.Key : 0;

    // Read off the UI thread, once a page is open: nothing at the game's start. The pixels are native's work. Until then, and for a file that can't be read, the base's picture shows.
    private static void ReadPictures(ICharacterEditorHost host, in Seen now, ModPreset[] asking)
    {
        if (!_any)
        {
            _readFor = -1;
            _files = [];
            if (Pictures.Count == 0) return;
        }
        else if (now.Mode == CharacterEditorMode.None) return;
        if (_reading) return;  // looked at again when that is done
        // The server can change its offer without a local mod reload. Read
        // just the displayed tiles, including ones late in the local catalog.
        string[] files = _any ? [.. asking.Where(p => Array.Exists(_sent, t => t.Id == p.Id))
            .Select(static p => p.Preview).OfType<string>().Distinct(StringComparer.Ordinal)] : [];
        if (_any && _readFor == now.Version && _files.AsSpan().SequenceEqual(files)) return;
        _files = files;
        _readFor = _any ? now.Version : -1;
        if (files.Length == 0 && Pictures.Count == 0) return;
        _reading = true;
        var before = new Dictionary<string, Picture>(Pictures, StringComparer.Ordinal);
        var owner = CharacterEditorRuntime.GetDraftOverlayOwner();
        Background(() =>
        {
            var read = new Dictionary<string, Picture>(StringComparer.Ordinal);
            foreach (var file in files)
            {
                if (!before.TryGetValue(file, out var old)) continue;
                try
                {
                    var info = new FileInfo(file);
                    if (old.Length == info.Length && old.Written == info.LastWriteTimeUtc) read[file] = old;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // retry and report below
            }
            var there = read.Values.Select(static p => p.Key).ToHashSet();
            // Room for the new ones first. A tile that still names an old one shows its base's picture meanwhile.
            foreach (var key in before.Values.Select(static p => p.Key).Distinct().Where(k => !there.Contains(k))) host.ReleaseImage(owner, key);
            foreach (var file in files)
            {
                if (read.ContainsKey(file)) continue;
                try
                {
                    var info = new FileInfo(file);
                    var written = info.LastWriteTimeUtc;
                    var (png, key) = Load(info);
                    if (!there.Contains(key))
                    {
                        var rc = host.SupplyPng(owner, key, png, PictureWidth, PictureHeight);
                        if (rc == CharacterEditorRuntime.ErrInvalidArgument)
                            throw new InvalidDataException($"not a PNG of at most {MostPictureEdge}x{MostPictureEdge}");
                        if (rc != 0) continue;
                    }
                    there.Add(key);
                    read[file] = new(png.Length, written, key);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException or ArgumentException)
                {
                    host.Log(LogLevel.Warn, $"a preset's picture can't be shown on its tile ({Path.GetFileName(file)}): {e.Message}");
                }
            }
            lock (Sync)
            {
                _reading = false;
                if (!ReferenceEquals(host, CharacterEditorRuntime.Host)) return;
                Pictures.Clear();
                if (_any)
                    foreach (var (file, picture) in read) Pictures[file] = picture;
                else  // the last tile went meanwhile
                    foreach (var key in there) host.ReleaseImage(owner, key);
                _revision++;
            }
        });
    }

    // The file's bytes and a key that says which they are.
    private static (byte[] Png, ulong Key) Load(FileInfo file)
    {
        using var stream = file.OpenRead();
        var length = stream.Length;
        if (length > MostPictureBytes) throw new InvalidDataException("the file is over 16 MB");
        var png = new byte[(int)length];
        stream.ReadExactly(png);
        return (png, Math.Max(1, BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(png))));
    }

    // ---- a joined server's word (client) ----

    internal static void OnTiles(NetPeer from, EditorPresetTiles m)
    {
        if (!ReferenceEquals(from, CharacterEditorOpenNet.Server())) return;
        lock (Sync)
        {
            (_from, _said) = (from, m);
            _revision++;
        }
    }

    internal static void OnClientDisconnected()
    {
        lock (Sync)
        {
            if (_said is null) return;
            (_from, _said) = (null, null);
            _revision++;
        }
    }

    // ---- the server's word ----

    /// <summary>Each server tick. Nothing is sent as long as no preset asks for a tile.</summary>
    internal static void ServerPump(IReadOnlyList<EntityId> players)
    {
        if (!ModLooks.AnyInCreator && !_told) return;
        var now = CharacterEditorOpenNet.Now();
        if (_lookedAt != long.MinValue && now - _lookedAt < LookMs) return;
        _lookedAt = now;
        var presets = ModLooks.Snapshot();
        ModPreset[] asking = [.. presets.Presets.Where(static p => p.InCreator).Take(EditorPresetTiles.Most)];
        var again = Array.Exists(asking, Conditional);
        var host = CharacterEditorRuntime.Host;
        foreach (var player in players)
        {
            if (host.IsHosting && host.LocalPlayer == player) continue;  // asked in process
            if (CharacterEditorOpenNet.ReadyPeer(player) is not { } peer) continue;
            // The roster can have changed before the look pump sees the new occupant.
            var key = AppearanceRuntime.BarberKey(player);
            var own = !key.IsNone && key == AppearanceRuntime.HeldBarberKey(player) ? AppearanceRuntime.HeldPreset(player) : 0u;
            Told told;
            lock (Sync)
            {
                if (!Clients.TryGetValue(peer, out told!))
                {
                    if (asking.Length == 0) continue;
                    Clients[peer] = told = new();
                    _told = true;
                }
                if (told.Last is { } last && told.Version == presets.Version && last.Own == own && told.For == key && !(again && now - told.At >= AskAgainMs)) continue;
            }
            var m = new EditorPresetTiles(own, [.. asking.Select(p => (p.Id, p.Unlock.Allows(player)))]);
            if (!m.Equals(told.Last) && !Send(peer, m)) continue;
            if (asking.Length == 0)
            {
                lock (Sync) Clients.Remove(peer);
                continue;
            }
            (told.Version, told.At, told.For, told.Last) = (presets.Version, now, key, m);
        }
        if (asking.Length != 0) return;
        // Keep a failed withdrawal for the next tick. A departing peer is
        // removed by OnPeerLeft, including while it isn't ready to receive.
        lock (Sync) _told = Clients.Count != 0;
    }

    internal static void OnPeerLeft(NetPeer peer)
    {
        lock (Sync)
        {
            Clients.Remove(peer);
            _told = Clients.Count != 0;
        }
    }

    /// <summary>The world this game serves ended: neither what clients were told nor a rule's answer holds in the next.</summary>
    internal static void OnServerStopping()
    {
        lock (Sync)
        {
            Clients.Clear();
            _told = false;
            _askedFor = EntityId.None;
            if (_allowedFor.IsNone) return;
            (_allowed, _allowedFor) = ([], EntityId.None);
            _revision++;
        }
    }

    internal static void ResetForTests()
    {
        lock (Sync)
        {
            _seen = null;
            _sent = [];
            _any = _saidOff = _reading = false;
            _revision = 0;
            _leftOut = "";
            _pick = 0;
            _marked = default;
            _allowed = [];
            _allowedFor = _askedFor = EntityId.None;
            _asked = default;
            _askedAt = 0;
            (_from, _said) = (null, null);
            Pictures.Clear();
            _readFor = -1;
            _files = [];
            Clients.Clear();
            _told = false;
            _lookedAt = long.MinValue;
            Send = LiveSend;
            Background = static work => _ = Task.Run(work);
        }
    }
}
