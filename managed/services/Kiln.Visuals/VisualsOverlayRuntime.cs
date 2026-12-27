// SPDX-License-Identifier: MIT
// Whole-character overlays (1.0): the server's layers, their fades and events, the client's synced copy and previews,
// what is pushed to kiln.render, and kiln:visuals_overlay v1 replication. A layer belongs to the mod instance that set
// it and goes when that instance unloads. Server changes happen on the tick thread; previews and reads on any thread.
// Gate guards the state; PushGate (taken before Gate, never inside it) orders what reaches kiln.render. Images are read
// and decoded on a pool thread, outside both.
using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Kiln;

internal static class VisualsOverlayRuntime
{
    private const int DespawnCheckIntervalSteps = 15;
    private const int MaxBadPacketLogs = 8;
    // How long an image no layer uses is kept: the next fight comes minutes later.
    private const long UnusedImageMs = 5 * 60_000;
    // How long overlays stay off before a joined player is told (the renderer may still be starting).
    private const long OffGraceMs = 5_000;
    private const int MaxLogged = 64, MaxNamed = 8;
    private const int MaxImageSide = 4096;
    private const int HardMaxImageSide = 16384;  // the most many graphics cards make: a larger one would fail for some players
    private const int MaxPngBytes = 64 << 20;  // matches native overlay_store_core.cpp kMaxPng (Class 3)

    private sealed class ServerLayer
    {
        public required ModContext Mod;
        public required OverlayLayer Layer;
        public required OverlayStyle Style;
        public float From, To;
        public long StartMs;
        public uint DurationMs;
        public bool RemoveAtEnd;
        public float StrengthAt(long now) => Strength(From, To, StartMs, DurationMs, now);
    }

    private sealed class ServerEntity
    {
        public readonly List<ServerLayer> Layers = [];  // bottom to top
        public bool SeenAlive;
        public uint Generation;  // the entity's incarnation when first seen alive; 0: not known
    }

    private sealed class StyleUse
    {
        public uint Id;
        public int Uses;
    }

    private readonly record struct SyncedLayer(uint Style, float From, float To, long StartMs, uint DurationMs);

    private sealed class Preview
    {
        public required ModContext Mod;
        public required OverlayLayer Layer;
        public required OverlayStyle Style;
        public float From, To;
        public long StartMs;
        public uint DurationMs;
    }

    // One layer as a client draws it.
    private readonly record struct Shown(OverlayStyle Style, float From, float To, long StartMs, uint DurationMs);

    // What one operation changed, sent and raised after it.
    private sealed class Changes
    {
        public readonly List<(uint Id, OverlayStyle Style)> NewStyles = [];
        public readonly SortedSet<uint> Entities = [];
        public readonly List<uint> GoneStyles = [];
        public bool Broadcast = true;
    }

    private sealed class ImageUse
    {
        public ulong Handle;
        public int Uses;
        public long UnusedSince;
    }

    // A mod's texture with the content the server's layer names.
    private readonly record struct FileKey(string Mod, string Path, string Wanted);

    // A texture as this client found it: Sha "" when it could not be read.
    private sealed record FileRead(object Token, string Sha);

    // A texture on its way, and the entities to push again when it is there.
    private sealed class Load(object token)
    {
        public readonly object Token = token;
        public readonly HashSet<uint> Entities = [];
    }

    private enum Found { Missing, Loading, Ready }

    private readonly record struct ChangedHandler(Action<EntityId> Fn, ModContext? Mod);

    private static readonly object Gate = new();
    private static readonly object PushGate = new();
    private static IOverlayHost _host = LiveOverlayHost.Instance;
    internal static NetChannel? Channel;

    // Server
    private static readonly Dictionary<uint, ServerEntity> Server = [];
    private static readonly Dictionary<OverlayStyle, StyleUse> ServerStyles = [];
    private static uint _nextStyleId;
    private static long _nextEndMs = long.MaxValue;
    private static uint _lastServerSession;
    private static ulong _despawnCounter;
    private static readonly Dictionary<(ModContext Mod, string Path), string> Hashes = [];

    // Joined client
    private static readonly Dictionary<uint, OverlayStyle> SyncedStyles = [];
    private static readonly Dictionary<uint, List<SyncedLayer>> Synced = [];
    private static uint _syncSession;
    private static int _badPackets;

    // Previews (this client only)
    private static readonly Dictionary<(ModContext Mod, string Key), Preview> Previews = [];
    private static uint _previewEntity, _previewSession;

    // kiln.render (under PushGate, but Dirty under Gate)
    private static readonly HashSet<uint> Dirty = [];
    private static readonly Dictionary<uint, string[]> Applied = [];
    private static readonly Dictionary<string, ImageUse> Images = new(StringComparer.Ordinal);
    private static readonly Dictionary<FileKey, FileRead> Files = [];
    private static readonly Dictionary<FileKey, Load> Loading = [];
    private static readonly HashSet<string> Logged = new(StringComparer.Ordinal);
    private static ulong _clientOwner;
    private static uint _nativeSession;
    private static long? _offSince;  // overlays are off here while the joined server shows some
    private static bool _offSaid;

    // Mods
    private static ChangedHandler[] _changed = [];
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);

    internal static void Reset(IOverlayHost? host = null)
    {
        lock (PushGate)
        lock (Gate)
        {
            try { Channel?.Dispose(); } catch { /* closing on reset */ }
            Channel = null;
            Server.Clear();
            ServerStyles.Clear();
            Hashes.Clear();
            SyncedStyles.Clear();
            Synced.Clear();
            Previews.Clear();
            Dirty.Clear();
            Applied.Clear();
            Images.Clear();
            Files.Clear();
            Loading.Clear();
            Logged.Clear();
            Watched.Clear();
            _changed = [];
            _nextStyleId = 0;
            _nextEndMs = long.MaxValue;
            _lastServerSession = 0;
            _despawnCounter = 0;
            _syncSession = 0;
            _badPackets = 0;
            _previewEntity = 0;
            _previewSession = 0;
            _clientOwner = 0;
            _nativeSession = 0;
            _offSince = null;
            _offSaid = false;
            _host = host ?? LiveOverlayHost.Instance;
        }
        VisualsOverlayNative.Reset();
    }

    internal static void OpenChannel()
    {
        if (Channel is not null) return;
        var channel = Network.Channel(VisualsOverlayWire.ChannelName, VisualsOverlayWire.ChannelVersion, required: false,
            maxMessageBytes: VisualsWire.MaxMessageBytes);
        channel.OnRaw(static (ctx, id, body) => OnWireMessage(ctx.Direction == NetDirection.ToServer || !ctx.Sender.IsServer, id, body));
        channel.Ready += OnChannelReady;
        Channel = channel;
    }

    /// <summary>Overlays work here: a server keeps and sends them; a client (a host too) draws them.</summary>
    internal static bool IsAvailable()
    {
        if (!_host.IsClient) return _host.ServerAvailable;
        return _host.TryStatus(out var available, out _, out _) && available;
    }

    /// <summary>The <c>visuals.overlay</c> row.</summary>
    internal static (bool Available, CapabilityReason Reason, string Detail) Row()
    {
        if (!_host.IsClient)
            return (_host.ServerAvailable, CapabilityReason.ServiceMissing, "neither kiln.visuals nor kiln.net is loaded");
        _ = _host.TryStatus(out var available, out var reason, out var detail);
        return (available, reason, detail.Length > 0 ? detail : "kiln.render character overlays are unavailable on this client");
    }

    // ---- Mods ----

    // True when the mod's unload will reach OnModRetired; false when the mod is already gone.
    private static bool Watch(ModContext mod)
    {
        lock (Watched)
            if (Watched.Contains(mod)) return !mod.Gone;
        return mod.TryRegister(() => { lock (Watched) Watched.Add(mod); }, () => { lock (Watched) Watched.Remove(mod); },
            () => OnModRetired(mod));
    }

    private static void OnModRetired(ModContext mod)
    {
        lock (Watched) Watched.Remove(mod);
        var changes = new Changes();
        lock (Gate)
        {
            _changed = Array.FindAll(_changed, h => !ReferenceEquals(h.Mod, mod));
            foreach (var key in Hashes.Keys.Where(k => ReferenceEquals(k.Mod, mod)).ToList()) Hashes.Remove(key);
            var previews = Previews.Keys.Where(k => ReferenceEquals(k.Mod, mod)).ToList();
            foreach (var key in previews) Previews.Remove(key);
            if (previews.Count > 0) MarkPreviewLocked();
            foreach (var (entity, state) in Server.ToList())
                for (var i = state.Layers.Count - 1; i >= 0; i--)
                    if (ReferenceEquals(state.Layers[i].Mod, mod))
                        RemoveLayerLocked(entity, state, i, changes);
        }
        Publish(changes);
    }

    internal static void AddChanged(Action<EntityId>? handler, Assembly callerAssembly)
    {
        const string api = "Visuals.OverlaysChanged";
        if (handler is null || !ModContext.TryCaller(api, callerAssembly, out var mod, handler)) return;
        VisualsRuntime.EnsureStarted();
        var added = new ChangedHandler(handler, mod);
        if (mod is null)
        {
            lock (Gate) _changed = [.. _changed, added];
            return;
        }
        if (!Watch(mod) || !mod.TryRegister(() => { lock (Gate) _changed = [.. _changed, added]; }, () => Drop(added)))
            ModContext.LateCall(api, mod);
    }

    internal static void RemoveChanged(Action<EntityId>? handler)
    {
        const string api = "Visuals.OverlaysChanged";
        if (handler is null || !ModContext.TryCaller(api, null, out var mod, handler)) return;
        lock (Gate)
        {
            for (var i = _changed.Length - 1; i >= 0; i--)
            {
                if (_changed[i].Fn != handler || (mod is not null && !ReferenceEquals(_changed[i].Mod, mod))) continue;
                _changed = [.. _changed[..i], .. _changed[(i + 1)..]];
                return;
            }
        }
    }

    private static void Drop(ChangedHandler handler)
    {
        lock (Gate)
        {
            var i = Array.LastIndexOf(_changed, handler);
            if (i >= 0) _changed = [.. _changed[..i], .. _changed[(i + 1)..]];
        }
    }

    private static void Raise(IReadOnlyCollection<uint> entities)
    {
        ChangedHandler[] snapshot;
        lock (Gate) snapshot = _changed;
        if (snapshot.Length == 0 || entities.Count == 0) return;
        var outer = ModAttribution.Capture();
        try
        {
            foreach (var entity in entities)
                foreach (var sub in snapshot)
                {
                    if (sub.Mod is { Alive: false }) continue;
                    using var admission = ModAttribution.Admit(sub.Mod);
                    if (admission.Refused) continue;
                    outer.SwitchTo(sub.Mod);
                    try { sub.Fn(new EntityId(entity)); }
                    catch (Exception e)
                    {
                        try
                        {
                            if (sub.Mod is not null)
                                sub.Mod.Log.Error(e, $"Visuals.OverlaysChanged handler {sub.Fn.Method.DeclaringType?.Name}.{sub.Fn.Method.Name} threw");
                            else
                                _host.Log(LogLevel.Error, $"Visuals.OverlaysChanged handler threw: {e.Message}");
                        }
                        catch { /* logging must never break other handlers */ }
                    }
                }
        }
        finally
        {
            outer.Restore();
        }
    }

    // ---- Server API ----

    // On a game client the call itself asks for overlays. Kiln looks for them in the mods' own assemblies before the game
    // makes its shaders, and a mod may name them only in a library it loads later, or through reflection.
    private static void RequireOverlays()
    {
        if (_host.IsClient && _host.TryStatus(out var available, out var reason, out _) && !available && reason == CapabilityReason.Policy)
        {
            lock (PushGate) AskLocked();
            if (!IsAvailable()) throw VisualsCaps.Off(VisualsCaps.Overlay, "restart the game");
        }
        VisualsCaps.Require(VisualsCaps.Overlay);
    }

    // A layer nobody can see: kiln.render draws overlays from here on when the game has not made its shaders yet, and
    // remembers it for the next start when it has.
    private static void AskLocked()
    {
        const uint anyone = 1;
        if (_clientOwner == 0) _clientOwner = _host.CreateOwner();
        if (_clientOwner == 0) return;
        var unseen = OverlayStyle.Of("", new OverlayLayer { Opacity = 0f }, "");
        if (_host.Set(_clientOwner, anyone, [ToNative(new Shown(unseen, 0f, 0f, 0, 0), 0)]) == VisualsNative.Ok)
            _ = _host.Set(_clientOwner, anyone, []);
    }

    internal static void Set(EntityId entity, OverlayLayer layer, Assembly caller)
    {
        const string api = "Visuals.SetOverlay";
        if (!ModContext.TryCaller(api, caller, out var mod)) return;
        VisualsRuntime.RequireServerTick(api);
        if (entity.IsNone) throw new ArgumentException($"{api}: entity must not be EntityId.None", nameof(entity));
        OverlayLayer.Validate(layer, api);
        VisualsRuntime.EnsureStarted();
        RequireOverlays();
        if (mod is null) throw new InvalidOperationException($"{api}: call it from mod code (an overlay belongs to a mod)");
        if (!Watch(mod))  // before anything of the mod is kept
        {
            ModContext.LateCall(api, mod);
            return;
        }
        var sha = layer.Texture is null ? "" : TextureHash(mod, layer.Texture, api);
        WarnLongFade(mod, layer.FadeTime, api);
        var style = OverlayStyle.Of(mod.Info.Id, layer, sha);
        var changes = new Changes();
        if (!mod.TryRegister(() => { lock (Gate) SetLocked(entity, mod, layer, style, changes); }, () => OnModRetired(mod)))
        {
            ModContext.LateCall(api, mod);
            return;
        }
        Publish(changes);
    }

    private static void SetLocked(EntityId entity, ModContext mod, OverlayLayer layer, in OverlayStyle style, Changes changes)
    {
        var now = _host.Now;
        if (Server.TryGetValue(entity.Value, out var state) && state.Generation != 0 && _host.WorldAvailable)
        {
            var current = _host.Generation(entity);
            if (current != 0 && current != state.Generation)
            {
                PurgeLocked(entity.Value, changes);
                state = null;
            }
        }
        if (state is null)
        {
            var alive = _host.WorldAvailable && _host.WorldExists(entity);
            Server[entity.Value] = state = new ServerEntity
            {
                SeenAlive = alive,
                Generation = alive ? _host.Generation(entity) : 0,
            };
        }
        var at = IndexLocked(state, mod.Info.Id, layer.Key);
        var from = 0f;
        if (at >= 0)
        {
            var old = state.Layers[at];
            // the same call again (a mod that sets it every step) leaves a running fade alone
            if (!old.RemoveAtEnd && old.Layer == layer && old.Style == style) return;
            from = old.StrengthAt(now);
        }
        var duration = (uint)Math.Round((double)layer.FadeTime * 1000.0);
        var next = new ServerLayer
        {
            Mod = mod,
            Layer = layer,
            Style = style,
            From = duration == 0 ? layer.Strength : from,
            To = layer.Strength,
            StartMs = now,
            DurationMs = duration,
        };
        AddStyleLocked(style, changes);  // before the old one is released: an unchanged style keeps its id
        if (at >= 0)
        {
            ReleaseStyleLocked(state.Layers[at].Style, changes);
            state.Layers.RemoveAt(at);
        }
        state.Layers.Insert(PlaceLocked(state, mod, style), next);
        TouchLocked(entity.Value, changes);
    }

    internal static bool Clear(EntityId entity, string key, float fadeTime, Assembly caller)
    {
        const string api = "Visuals.ClearOverlay";
        if (!ModContext.TryCaller(api, caller, out var mod)) return false;
        RequireClear(api, entity, fadeTime);
        OverlayLayer.ValidateKey(key, api, nameof(key));
        if (mod is null) throw new InvalidOperationException($"{api}: call it from mod code (an overlay belongs to a mod)");
        WarnLongFade(mod, fadeTime, api);
        return ClearWhere(entity, fadeTime, l => l.Style.Owner == mod.Info.Id && l.Style.Key == key);
    }

    internal static bool ClearAll(EntityId entity, float fadeTime, Assembly caller)
    {
        const string api = "Visuals.ClearOverlays";
        if (!ModContext.TryCaller(api, caller, out var mod)) return false;
        RequireClear(api, entity, fadeTime);
        if (mod is null) throw new InvalidOperationException($"{api}: call it from mod code (an overlay belongs to a mod)");
        WarnLongFade(mod, fadeTime, api);
        return ClearWhere(entity, fadeTime, l => l.Style.Owner == mod.Info.Id);
    }

    private static void WarnLongFade(ModContext mod, float fadeTime, string api)
    {
        if (fadeTime > OverlayLayer.TestedMaxFadeSeconds) SayLongFade(mod, fadeTime, api);
    }

    private static void SayLongFade(ModContext mod, float fadeTime, string api) =>
        SoftLimits.WarnOnce("Visuals.Overlay.FadeTime",
            () => $"{api}: fadeTime {fadeTime:G} s exceeds the tested {OverlayLayer.TestedMaxFadeSeconds:0} s (wire holds up to {OverlayLayer.MaxFadeSeconds:0} s); running as asked",
            mod, sink: msg => _host.Log(LogLevel.Warn, msg));

    private static void RequireClear(string api, EntityId entity, float fadeTime)
    {
        VisualsRuntime.RequireServerTick(api);
        if (entity.IsNone) throw new ArgumentException($"{api}: entity must not be EntityId.None", nameof(entity));
        if (!float.IsFinite(fadeTime) || fadeTime < 0f || fadeTime > OverlayLayer.MaxFadeSeconds)
            throw new ArgumentOutOfRangeException(nameof(fadeTime), fadeTime, $"{api}: fadeTime is 0..{OverlayLayer.MaxFadeSeconds} seconds");
        VisualsRuntime.EnsureStarted();
    }

    private static bool ClearWhere(EntityId entity, float fadeTime, Func<ServerLayer, bool> match)
    {
        var changes = new Changes();
        var found = false;
        lock (Gate)
        {
            if (!Server.TryGetValue(entity.Value, out var state)) return false;
            var now = _host.Now;
            var duration = (uint)Math.Round((double)fadeTime * 1000.0);
            for (var i = state.Layers.Count - 1; i >= 0; i--)
            {
                var layer = state.Layers[i];
                if (!match(layer)) continue;
                found = true;
                var strength = layer.StrengthAt(now);
                if (duration == 0 || strength <= 0f)
                {
                    RemoveLayerLocked(entity.Value, state, i, changes);
                    continue;
                }
                if (layer.RemoveAtEnd && layer.DurationMs == duration) continue;  // already fading out that way
                layer.From = strength;
                layer.To = 0f;
                layer.StartMs = now;
                layer.DurationMs = duration;
                layer.RemoveAtEnd = true;
                _nextEndMs = Math.Min(_nextEndMs, now + duration);
                TouchLocked(entity.Value, changes);
            }
        }
        Publish(changes);
        return found;
    }

    // ---- Reads ----

    internal static OverlayState? Of(EntityId entity, string key, Assembly caller)
    {
        const string api = "Visuals.OverlayOf";
        if (!ModContext.TryReader(api, caller, out var mod)) return null;
        OverlayLayer.ValidateKey(key, api, nameof(key));
        if (mod is null || entity.IsNone) return null;
        var id = mod.Info.Id;
        lock (Gate) return StatesLocked(entity.Value, id).FirstOrDefault(s => s.Mine && s.Key == key);
    }

    internal static IReadOnlyList<OverlayState> All(EntityId entity, Assembly caller)
    {
        if (!ModContext.TryReader("Visuals.OverlaysOf", caller, out var mod) || entity.IsNone) return [];
        lock (Gate) return StatesLocked(entity.Value, mod?.Info.Id);
    }

    private static List<OverlayState> StatesLocked(uint entity, string? reader)
    {
        var now = _host.Now;
        var states = new List<OverlayState>();
        if (_host.IsClient && !_host.IsHosting)
        {
            if (Synced.TryGetValue(entity, out var synced))
                foreach (var l in synced)
                    if (SyncedStyles.TryGetValue(l.Style, out var style))
                        states.Add(State(style, reader, style.ToLayer(l.To, l.DurationMs / 1000f), l.From, l.To, l.StartMs, l.DurationMs, now));
        }
        else if (Server.TryGetValue(entity, out var server))
        {
            foreach (var l in server.Layers)
            {
                // one being cleared reads as what it is on its way to, as a joined client reads it
                var layer = l.RemoveAtEnd ? l.Layer with { Strength = 0f, FadeTime = l.DurationMs / 1000f } : l.Layer;
                states.Add(State(l.Style, reader, layer, l.From, l.To, l.StartMs, l.DurationMs, now));
            }
        }
        return states;
    }

    private static OverlayState State(in OverlayStyle style, string? reader, OverlayLayer layer, float from, float to, long start, uint duration, long now) => new()
    {
        Mod = style.Owner,
        Mine = style.Owner == reader,
        Key = style.Key,
        Layer = layer,
        CurrentStrength = Strength(from, to, start, duration, now),
        FadeRemaining = duration == 0 ? 0f : Math.Max(0L, start + duration - now) / 1000f,
    };

    internal static float Strength(float from, float to, long start, uint duration, long now)
    {
        if (duration == 0 || now - start >= duration) return to;
        return from + (to - from) * (Math.Max(0L, now - start) / (float)duration);
    }

    // ---- Previews ----

    private static void RequireClientSide(string api)
    {
        if (!_host.IsClient && VisualsRuntime.LocalPlayerOverride is null)
            throw new InvalidOperationException($"{api} is client-only");
    }

    internal static void SetPreview(OverlayLayer layer, Assembly caller)
    {
        const string api = "Visuals.SetLocalOverlayPreview";
        if (!ModContext.TryCaller(api, caller, out var mod)) return;
        RequireClientSide(api);
        OverlayLayer.Validate(layer, api);
        VisualsRuntime.EnsureStarted();
        RequireOverlays();
        if (mod is null) throw new InvalidOperationException($"{api}: call it from mod code (a preview belongs to a mod)");
        if (!Watch(mod))  // before anything of the mod is kept
        {
            ModContext.LateCall(api, mod);
            return;
        }
        var sha = layer.Texture is null ? "" : TextureHash(mod, layer.Texture, api);
        WarnLongFade(mod, layer.FadeTime, api);
        var style = OverlayStyle.Of(mod.Info.Id, layer, sha);
        var key = (mod, layer.Key);
        if (!mod.TryRegister(Add, () => { lock (Gate) Previews.Remove(key); }))
        {
            ModContext.LateCall(api, mod);
            return;
        }

        void Add()
        {
            lock (Gate)
            {
                if (!PreviewWorldLocked()) return;
                var now = _host.Now;
                var from = 0f;
                if (Previews.TryGetValue(key, out var old))
                {
                    if (old.Layer == layer && old.Style == style) return;
                    from = Strength(old.From, old.To, old.StartMs, old.DurationMs, now);
                }
                var duration = (uint)Math.Round((double)layer.FadeTime * 1000.0);
                Previews[key] = new Preview
                {
                    Mod = mod,
                    Layer = layer,
                    Style = style,
                    From = duration == 0 ? layer.Strength : from,
                    To = layer.Strength,
                    StartMs = now,
                    DurationMs = duration,
                };
                _previewSession = _host.ClientWorldSession;
                MarkPreviewLocked();
            }
        }
    }

    internal static void ClearPreview(string key, Assembly caller)
    {
        const string api = "Visuals.ClearLocalOverlayPreview";
        if (!ModContext.TryCaller(api, caller, out var mod)) return;
        RequireClientSide(api);
        OverlayLayer.ValidateKey(key, api, nameof(key));
        VisualsRuntime.EnsureStarted();
        if (mod is null) throw new InvalidOperationException($"{api}: call it from mod code (a preview belongs to a mod)");
        lock (Gate)
        {
            if (!PreviewWorldLocked() || !Previews.Remove((mod, key))) return;
            MarkPreviewLocked();
        }
    }

    internal static OverlayLayer? PreviewOf(string key, Assembly caller)
    {
        const string api = "Visuals.LocalOverlayPreview";
        if (!ModContext.TryReader(api, caller, out var mod)) return null;
        RequireClientSide(api);
        OverlayLayer.ValidateKey(key, api, nameof(key));
        if (mod is null) return null;
        lock (Gate) return PreviewWorldLocked() && Previews.TryGetValue((mod, key), out var p) ? p.Layer : null;
    }

    // Previews are the local player's, in the world they were set in: a world change or a new character ends them.
    // False when there is no world.
    private static bool PreviewWorldLocked()
    {
        var active = _host.InGame || VisualsRuntime.LocalPlayerOverride is { IsNone: false };
        var local = _host.LocalPlayer;
        var session = _host.ClientWorldSession;
        if (!active || (_previewSession != 0 && session != _previewSession) ||
            (_previewEntity != 0 && local.Value != _previewEntity))
        {
            if (_previewEntity != 0) Dirty.Add(_previewEntity);
            Previews.Clear();
            _previewEntity = 0;
            _previewSession = 0;
        }
        if (!active) return false;
        if (Previews.Count > 0 && _previewEntity == 0 && !local.IsNone)
        {
            _previewEntity = local.Value;
            Dirty.Add(_previewEntity);
        }
        return true;
    }

    private static void MarkPreviewLocked()
    {
        if (_previewEntity == 0 && !_host.LocalPlayer.IsNone) _previewEntity = _host.LocalPlayer.Value;
        if (_previewEntity != 0) Dirty.Add(_previewEntity);
    }

    // ---- Server state ----

    private static string TextureHash(ModContext mod, string path, string api)
    {
        lock (Gate)
            if (Hashes.TryGetValue((mod, path), out var known)) return known;
        byte[] bytes;
        try
        {
            if (!mod.Files.Exists(path))
                throw new ArgumentException($"{api}: the mod has no file \"{path}\"", "layer");
            bytes = mod.Files.ReadAllBytes(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new ArgumentException($"{api}: \"{path}\" could not be read: {e.Message}", "layer", e);
        }
        if (bytes.Length > MaxPngBytes)
            throw new ArgumentException($"{api}: \"{path}\" is larger than {MaxPngBytes} bytes", "layer");
        if (!TryReadPngSize(bytes, out var width, out var height))
            throw new ArgumentException($"{api}: \"{path}\" is not a PNG of at most {HardMaxImageSide} x {HardMaxImageSide}", "layer");
        if (width > MaxImageSide || height > MaxImageSide)
            SoftLimits.WarnOnce($"Visuals.Overlay.ImageSize.{path}",
                () => $"{api}: \"{path}\" is {width}x{height}, exceeding the tested {MaxImageSide} px side (uses more VRAM and exceeds Vulkan's guaranteed 4096 px baseline); loading as asked",
                mod, sink: msg => _host.Log(LogLevel.Warn, msg));
        var sha = Convert.ToHexString(SHA256.HashData(bytes));
        // a mod that unloads meanwhile isn't kept here; the caller's own registration then refuses
        _ = mod.TryRegister(() => { lock (Gate) Hashes[(mod, path)] = sha; }, () => { lock (Gate) Hashes.Remove((mod, path)); });
        return sha;
    }

    // The signature and the IHDR chunk; the decoder checks the rest.
    internal static bool IsPng(ReadOnlySpan<byte> png) => TryReadPngSize(png, out _, out _);

    private static bool TryReadPngSize(ReadOnlySpan<byte> png, out uint width, out uint height)
    {
        width = height = 0;
        ReadOnlySpan<byte> start = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R'];  // kiln-game-value: not a game value: the PNG file format's signature and first chunk
        if (png.Length < 33 || !png[..start.Length].SequenceEqual(start)) return false;
        width = BinaryPrimitives.ReadUInt32BigEndian(png[16..]);
        height = BinaryPrimitives.ReadUInt32BigEndian(png[20..]);
        return width is > 0 and <= HardMaxImageSide && height is > 0 and <= HardMaxImageSide;
    }

    private static int IndexLocked(ServerEntity state, string owner, string key) =>
        state.Layers.FindIndex(l => l.Style.Owner == owner && l.Style.Key == key);

    // Bottom to top: priority, then the mod's owner id, then the key.
    private static int PlaceLocked(ServerEntity state, ModContext mod, in OverlayStyle style)
    {
        var i = 0;
        for (; i < state.Layers.Count; i++)
        {
            var other = state.Layers[i];
            if (other.Style.Priority != style.Priority)
            {
                if (other.Style.Priority > style.Priority) break;
            }
            else if (other.Mod.Owner != mod.Owner)
            {
                if (other.Mod.Owner > mod.Owner) break;
            }
            else if (string.CompareOrdinal(other.Style.Key, style.Key) > 0) break;
        }
        return i;
    }

    private static void AddStyleLocked(in OverlayStyle style, Changes changes)
    {
        if (!ServerStyles.TryGetValue(style, out var use))
        {
            ServerStyles[style] = use = new StyleUse { Id = ++_nextStyleId };
            changes.NewStyles.Add((use.Id, style));
        }
        use.Uses++;
    }

    private static void ReleaseStyleLocked(in OverlayStyle style, Changes changes)
    {
        if (!ServerStyles.TryGetValue(style, out var use) || --use.Uses > 0) return;
        ServerStyles.Remove(style);
        changes.GoneStyles.Add(use.Id);
    }

    private static void TouchLocked(uint entity, Changes changes)
    {
        changes.Entities.Add(entity);
        if (_host.IsClient) Dirty.Add(entity);  // a host draws the server's own state
    }

    private static void RemoveLayerLocked(uint entity, ServerEntity state, int index, Changes changes)
    {
        ReleaseStyleLocked(state.Layers[index].Style, changes);
        state.Layers.RemoveAt(index);
        if (state.Layers.Count == 0) Server.Remove(entity);
        TouchLocked(entity, changes);
    }

    private static void PurgeLocked(uint entity, Changes changes)
    {
        if (!Server.TryGetValue(entity, out var state)) return;
        for (var i = state.Layers.Count - 1; i >= 0; i--) RemoveLayerLocked(entity, state, i, changes);
    }

    internal static void Purge(EntityId entity)
    {
        if (entity.IsNone) return;
        var changes = new Changes();
        lock (Gate) PurgeLocked(entity.Value, changes);
        Publish(changes);
    }

    // ---- Replication ----

    private static OverlayWireEntity WireEntityLocked(uint entity, long now)
    {
        if (!Server.TryGetValue(entity, out var state)) return new OverlayWireEntity(entity, false, []);
        var layers = state.Layers.Select(l => new OverlayWireLayer(ServerStyles[l.Style].Id, l.From, l.To,
            (uint)Math.Clamp(now - l.StartMs, 0, l.DurationMs), l.DurationMs, l.RemoveAtEnd)).ToList();
        return new OverlayWireEntity(entity, false, layers);
    }

    private static void Publish(Changes changes)
    {
        if (changes.Entities.Count == 0) return;
        if (changes.Broadcast && _host.HasReadyPeers)
        {
            var max = _host.MaxWireMessageBytes;
            List<byte[]> styles, entities;
            lock (Gate)
            {
                var now = _host.Now;
                styles = VisualsOverlayWire.EncodeStyles(changes.NewStyles, max);
                entities = VisualsOverlayWire.EncodeEntities(
                    changes.Entities.Select(e => WireEntityLocked(e, now)).ToList(), reset: false, max);
            }
            foreach (var body in styles) _host.Broadcast(VisualsOverlayWire.MsgStyles, body);
            foreach (var body in entities) _host.Broadcast(VisualsOverlayWire.MsgEntities, body);
            foreach (var body in VisualsOverlayWire.EncodeStylesGone(changes.GoneStyles, max))
                _host.Broadcast(VisualsOverlayWire.MsgStylesGone, body);
        }
        Raise(changes.Entities);
    }

    internal static void OnChannelReady(NetPeer peer)
    {
        if (peer.IsServer || VisualsRuntime.IsLocalHostPeer(peer, _host.IsHosting, _host.LocalPlayer)) return;
        SendSnapshot(peer);
    }

    internal static void SendSnapshot(object peer)
    {
        var max = _host.MaxWireMessageBytes;
        List<byte[]> styles, entities;
        lock (Gate)
        {
            var now = _host.Now;
            styles = VisualsOverlayWire.EncodeStyles(
                ServerStyles.OrderBy(p => p.Value.Id).Select(p => (p.Value.Id, p.Key)).ToList(), max);
            entities = VisualsOverlayWire.EncodeEntities(
                Server.Keys.Order().Select(e => WireEntityLocked(e, now)).ToList(), reset: true, max);
        }
        foreach (var body in styles) _host.Send(peer, VisualsOverlayWire.MsgStyles, body);
        foreach (var body in entities) _host.Send(peer, VisualsOverlayWire.MsgEntities, body);
    }

    internal static bool OnWireMessage(bool toServer, ushort messageId, ReadOnlySpan<byte> body)
    {
        if (toServer) return false;
        if (_host.IsHosting) return true;
        var max = _host.MaxWireMessageBytes;
        switch (messageId)
        {
            case VisualsOverlayWire.MsgStyles:
                if (!VisualsOverlayWire.TryDecodeStyles(body, max, out var styles)) return BadPacket("rejected malformed styles");
                lock (Gate)
                    foreach (var (id, style) in styles) SyncedStyles[id] = style;
                return true;

            case VisualsOverlayWire.MsgEntities:
                if (!VisualsOverlayWire.TryDecodeEntities(body, max, out var reset, out var entities))
                    return BadPacket("rejected malformed entities");
                Raise(ApplyEntities(reset, entities));
                return true;

            case VisualsOverlayWire.MsgStylesGone:
                if (!VisualsOverlayWire.TryDecodeStylesGone(body, max, out var gone)) return BadPacket("rejected malformed style list");
                lock (Gate)
                    foreach (var id in gone) SyncedStyles.Remove(id);
                return true;

            default:
                return BadPacket($"ignored unknown message id {messageId}");
        }
    }

    private static SortedSet<uint> ApplyEntities(bool reset, List<OverlayWireEntity> entities)
    {
        var touched = new SortedSet<uint>();
        var unknown = false;
        lock (Gate)
        {
            if (reset)
            {
                touched.UnionWith(Synced.Keys);
                Synced.Clear();
                _syncSession = 0;
            }
            if (_syncSession == 0 && _host.InGame) _syncSession = _host.ClientWorldSession;
            var now = _host.Now;
            foreach (var entity in entities)
            {
                if (!entity.Append || !Synced.TryGetValue(entity.Entity, out var list)) list = [];
                foreach (var l in entity.Layers)
                {
                    if (SyncedStyles.ContainsKey(l.Style))
                        list.Add(new SyncedLayer(l.Style, l.From, l.To, now - l.ElapsedMs, l.DurationMs));
                    else
                        unknown = true;
                }
                if (list.Count > 0) Synced[entity.Entity] = list;
                else Synced.Remove(entity.Entity);
                touched.Add(entity.Entity);
            }
            Dirty.UnionWith(touched);
        }
        if (unknown) BadPacket("skipped a layer whose style never arrived");
        return touched;
    }

    private static bool BadPacket(string detail)
    {
        if (Interlocked.Increment(ref _badPackets) <= MaxBadPacketLogs)
            _host.Log(LogLevel.Warn, $"{VisualsOverlayWire.ChannelName}: {detail}");
        return false;
    }

    // ---- Server tick and lifecycle ----

    internal static void ServerPump()
    {
        var session = _host.ServerWorldSession;
        var changes = new Changes();
        lock (Gate)
        {
            if (session != _lastServerSession)
            {
                if (_lastServerSession != 0 && Server.Count > 0)
                {
                    changes.Broadcast = false;  // the world they were for is gone, and so are its players
                    foreach (var entity in Server.Keys.ToList()) PurgeLocked(entity, changes);
                }
                _lastServerSession = session;
            }
            if (changes.Broadcast && Server.Count > 0 && !(_host.IsClient && !_host.IsHosting))
            {
                var now = _host.Now;
                if (now >= _nextEndMs) EndFadesLocked(now, changes);
                if (++_despawnCounter % DespawnCheckIntervalSteps == 0 && _host.WorldAvailable)
                {
                    foreach (var (entity, state) in Server.ToList())
                    {
                        if (_host.WorldExists(new EntityId(entity)))
                        {
                            // the id has another incarnation: the entity went and another got the id since the last look
                            var generation = _host.Generation(new EntityId(entity));
                            if (state.SeenAlive && state.Generation != 0 && generation != 0 && generation != state.Generation)
                            {
                                PurgeLocked(entity, changes);
                                continue;
                            }
                            state.SeenAlive = true;
                            if (state.Generation == 0) state.Generation = generation;
                        }
                        else if (state.SeenAlive) PurgeLocked(entity, changes);
                    }
                }
            }
        }
        Publish(changes);
    }

    private static void EndFadesLocked(long now, Changes changes)
    {
        _nextEndMs = long.MaxValue;
        foreach (var (entity, state) in Server.ToList())
            for (var i = state.Layers.Count - 1; i >= 0; i--)
            {
                var layer = state.Layers[i];
                if (!layer.RemoveAtEnd) continue;
                var end = layer.StartMs + layer.DurationMs;
                if (now >= end) RemoveLayerLocked(entity, state, i, changes);
                else _nextEndMs = Math.Min(_nextEndMs, end);
            }
    }

    internal static void OnServerStopping()
    {
        var changes = new Changes { Broadcast = false };
        lock (Gate)
        {
            foreach (var entity in Server.Keys.ToList()) PurgeLocked(entity, changes);
            _nextEndMs = long.MaxValue;
        }
        Publish(changes);
    }

    internal static void OnClientDisconnected()
    {
        List<uint> left;
        lock (PushGate)
        {
            lock (Gate)
            {
                left = [.. Synced.Keys.Order()];
                Synced.Clear();
                SyncedStyles.Clear();
                _syncSession = 0;
                Previews.Clear();
                _previewEntity = 0;
                _previewSession = 0;
                Dirty.Clear();
            }
            DropNativeLocked();
            Logged.Clear();  // the next server's reasons are said again
            _offSince = null;
            _offSaid = false;
        }
        Raise(left);  // as ClientPump does when the world is left first: the layers are gone with the entities
    }

    internal static bool HasClientState()
    {
        lock (Gate) return Synced.Count > 0 || Previews.Count > 0 || Dirty.Count > 0 || _clientOwner != 0;
    }

    // ---- Client: what kiln.render draws ----

    internal static void ClientPump()
    {
        var inGame = _host.InGame;
        var session = _host.ClientWorldSession;
        SortedSet<uint>? left = null;
        lock (Gate)
        {
            if (Previews.Count > 0 || _previewEntity != 0) _ = PreviewWorldLocked();
            if (Synced.Count > 0 && !_host.IsHosting)
            {
                if (_syncSession == 0 && inGame && session != 0)
                    _syncSession = session;
                else if (_syncSession != 0 && (!inGame || (session != 0 && session != _syncSession)))
                {
                    left = [.. Synced.Keys];
                    Synced.Clear();
                    _syncSession = 0;
                    Dirty.UnionWith(left);
                }
            }
        }
        if (left is not null) Raise(left);
        Push(session);
    }

    private static List<Shown> ShownLocked(uint entity)
    {
        var list = new List<Shown>();
        if (_host.IsHosting || !_host.IsClient)
        {
            if (Server.TryGetValue(entity, out var state))
                foreach (var l in state.Layers)
                    list.Add(new Shown(l.Style, l.From, l.To, l.StartMs, l.DurationMs));
        }
        else if (Synced.TryGetValue(entity, out var synced))
        {
            foreach (var l in synced)
                if (SyncedStyles.TryGetValue(l.Style, out var style))
                    list.Add(new Shown(style, l.From, l.To, l.StartMs, l.DurationMs));
        }
        if (entity != _previewEntity || Previews.Count == 0) return list;
        // a preview takes the place of the mod's own layer with that key, and sits above others of its priority
        foreach (var p in Previews.Values.OrderBy(p => p.Style.Priority).ThenBy(p => p.Mod.Owner).ThenBy(p => p.Style.Key, StringComparer.Ordinal))
        {
            list.RemoveAll(l => l.Style.Owner == p.Style.Owner && l.Style.Key == p.Style.Key);
            var at = list.FindLastIndex(l => l.Style.Priority <= p.Style.Priority) + 1;
            list.Insert(at, new Shown(p.Style, p.From, p.To, p.StartMs, p.DurationMs));
        }
        return list;
    }

    private static void Push(uint session)
    {
        lock (PushGate)
        {
            if (!_host.IsClient)
            {
                lock (Gate) Dirty.Clear();
                return;
            }
            // kiln.render keeps layers for the client world they were set in: another world gets everything again
            if (session != _nativeSession)
            {
                if (_clientOwner != 0)
                {
                    DropNativeLocked();
                    lock (Gate)
                    {
                        if (_host.IsHosting) Dirty.UnionWith(Server.Keys);
                        else Dirty.UnionWith(Synced.Keys);
                        if (_previewEntity != 0) Dirty.Add(_previewEntity);
                    }
                }
                _nativeSession = session;
            }
            var now = _host.Now;
            bool work;
            lock (Gate) work = Dirty.Count > 0;
            // off or not ready: what is dirty stays so, and is pushed when kiln.render draws
            if (work && !(_host.TryStatus(out var available, out _, out _) && available)) SayOffLocked(now);
            else if (work)
            {
                _offSince = null;
                if (_clientOwner == 0) _clientOwner = _host.CreateOwner();
                if (_clientOwner != 0)
                {
                    List<(uint Entity, List<Shown> Layers)> todo;
                    lock (Gate)
                    {
                        todo = Dirty.Order().Select(e => (e, ShownLocked(e))).ToList();
                        Dirty.Clear();
                    }
                    foreach (var (entity, layers) in todo) PushEntityLocked(entity, layers);
                }
            }
            FreeUnusedLocked(now);
        }
    }

    // A joined player whose game draws no overlays while the server shows some: nothing else would tell them (a host's mod
    // gets the reason from SetOverlay). Once per server, with what to do.
    private static void SayOffLocked(long now)
    {
        if (_host.IsHosting || _offSaid) return;
        _offSince ??= now;
        if (now - _offSince < OffGraceMs) return;
        List<OverlayStyle> styles;
        lock (Gate)
            styles = Synced.Values.SelectMany(l => l).Select(l => l.Style).Distinct()
                .Where(SyncedStyles.ContainsKey).Select(id => SyncedStyles[id]).ToList();
        if (styles.Count == 0) return;
        _offSaid = true;
        AskLocked();  // so that a restart helps: the server's mod may not be installed here, or not be one Kiln finds
        _ = _host.TryStatus(out _, out _, out var detail);
        if (detail.Length == 0) detail = "kiln.render draws none on this client";
        var missing = styles.Where(s => s.HasTexture && !_host.TryModContent(s.Owner, out _, out _)).Select(s => s.Owner);
        var also = Names(missing);
        _host.Log(LogLevel.Warn, $"{Names(styles.Select(s => s.Owner))}: this server's character overlays are not drawn: {detail}" +
            (also.Length > 0 ? $"; also install {also}, since Kiln does not send images" : ""));
    }

    private static string Names(IEnumerable<string> mods)
    {
        var all = mods.Distinct().Order(StringComparer.Ordinal).ToList();
        return string.Join(", ", all.Take(MaxNamed)) + (all.Count > MaxNamed ? $" and {all.Count - MaxNamed} more" : "");
    }

    private static void PushEntityLocked(uint entity, List<Shown> layers)
    {
        var native = new List<VisualsOverlayNative.Layer>(layers.Count);
        var used = new List<string>();
        var loading = false;
        foreach (var l in layers)
        {
            ulong image = 0;
            if (l.Style.HasTexture)
            {
                var found = ResolveLocked(entity, l.Style, out var sha, out image);
                loading |= found == Found.Loading;
                if (found != Found.Ready) continue;
                used.Add(sha);
                Images[sha].Uses++;
            }
            native.Add(ToNative(in l, image));
        }
        if (loading)  // what is drawn now stays for the few frames until the image is there
        {
            ReleaseLocked(used);
            return;
        }
        var rc = _host.Set(_clientOwner, entity, CollectionsMarshal.AsSpan(native));
        if (rc == VisualsNative.Ok)
        {
            if (Applied.Remove(entity, out var before)) ReleaseLocked(before);
            if (native.Count > 0) Applied[entity] = [.. used];
            return;
        }
        ReleaseLocked(used);
        LogOnce($"kiln.render refused the overlay layers ({rc})");
        if (rc == VisualsNative.ErrUnavailable)
            lock (Gate) Dirty.Add(entity);
    }

    private static VisualsOverlayNative.Layer ToNative(in Shown l, ulong image) => new()
    {
        Size = (uint)Marshal.SizeOf<VisualsOverlayNative.Layer>(),
        Flags = l.Style.Growth == OverlayGrowth.Fade ? VisualsOverlayNative.FlagFade : 0u,
        Image = image,
        Rgb = l.Style.Rgb,
        Opacity = l.Style.Opacity,
        Cover = l.Style.Cover,
        Roughness = l.Style.Roughness,
        Tile = l.Style.Tile,
        Softness = l.Style.Softness,
        From = l.From,
        To = l.To,
        StartMs = (ulong)Math.Max(0L, l.StartMs),
        FadeMs = l.DurationMs,
    };

    // The image of a layer's texture, from this client's own copy of the mod. Loading: the entity is pushed again later.
    private static Found ResolveLocked(uint entity, in OverlayStyle style, out string sha, out ulong image)
    {
        sha = "";
        image = 0;
        var key = new FileKey(style.Owner, style.Path, style.Sha256);
        if (!_host.TryModContent(key.Mod, out var files, out var token) || files is null || token is null)
        {
            LogOnce($"{key.Mod} is not installed on this client, so its overlay \"{key.Path}\" is not drawn: install it (Kiln does not send images)");
            return Found.Missing;
        }
        if (Files.TryGetValue(key, out var read) && ReferenceEquals(read.Token, token))
        {
            if (read.Sha.Length == 0) return Found.Missing;
            sha = read.Sha;
            image = Images[sha].Handle;  // FreeUnusedLocked drops the reads with their image
            return Found.Ready;
        }
        var known = Loading.GetValueOrDefault(key);
        if (known is not null && ReferenceEquals(known.Token, token))
        {
            known.Entities.Add(entity);
            return Found.Loading;
        }
        var load = new Load(token);
        load.Entities.Add(entity);
        if (known is not null) load.Entities.UnionWith(known.Entities);  // the mod was reloaded: from its new files
        Loading[key] = load;
        var (host, owner) = (_host, _clientOwner);
        host.Background(() => ReadImage(host, owner, key, load, files));
        return Found.Loading;
    }

    // On a pool thread: reading and decoding a large image takes longer than a frame.
    private static void ReadImage(IOverlayHost host, ulong owner, FileKey key, Load load, ModFiles files)
    {
        var (sha, image, failed, off) = ("", 0ul, "", false);
        try
        {
            var bytes = files.ReadAllBytes(key.Path);
            sha = Convert.ToHexString(SHA256.HashData(bytes));
            var rc = host.ImageCreate(owner, bytes, out image);
            off = rc == VisualsNative.ErrUnavailable;
            if (rc != VisualsNative.Ok) failed = $"kiln.render refused the image ({rc})";
        }
        catch (Exception e)  // whatever it is, the other layers are still drawn
        {
            failed = e.Message;
        }
        lock (PushGate)
        {
            // another world, another server or a reload of the mod came first
            if (!Loading.TryGetValue(key, out var now) || !ReferenceEquals(now, load))
            {
                if (image != 0) _ = host.ImageDestroy(owner, image);
                return;
            }
            Loading.Remove(key);
            if (failed.Length == 0)
            {
                if (sha != key.Wanted)
                    LogOnce($"{key.Mod}: this client's \"{key.Path}\" differs from the server's; this client's is drawn");
                if (!Images.TryAdd(sha, new ImageUse { Handle = image, UnusedSince = host.Now }))
                    _ = host.ImageDestroy(owner, image);  // another path with the same bytes was first
                Files[key] = new FileRead(load.Token, sha);
            }
            else if (!off)  // off since the push began: tried again when kiln.render draws
            {
                Files[key] = new FileRead(load.Token, "");
                LogOnce($"{key.Mod}: overlay \"{key.Path}\" is not drawn: {failed}");
            }
            lock (Gate) Dirty.UnionWith(load.Entities);
        }
    }

    private static void ReleaseLocked(IEnumerable<string> used)
    {
        var now = _host.Now;
        foreach (var sha in used)
            if (Images.TryGetValue(sha, out var use) && --use.Uses == 0)
                use.UnusedSince = now;
    }

    private static void FreeUnusedLocked(long now)
    {
        List<string>? free = null;
        foreach (var (sha, use) in Images)
            if (use.Uses <= 0 && now - use.UnusedSince >= UnusedImageMs)
                (free ??= []).Add(sha);
        if (free is null) return;
        foreach (var sha in free)
        {
            _host.ImageDestroy(_clientOwner, Images[sha].Handle);
            Images.Remove(sha);
            foreach (var key in Files.Where(f => f.Value.Sha == sha).Select(f => f.Key).ToList()) Files.Remove(key);
        }
    }

    // Every layer and image kiln.render holds for us.
    private static void DropNativeLocked()
    {
        if (_clientOwner != 0) _host.ClearOwner(_clientOwner);
        Applied.Clear();
        Images.Clear();
        Files.Clear();
        Loading.Clear();
    }

    private static void LogOnce(string message)
    {
        // a server names the mods and files: the log has an end
        if (Logged.Count < MaxLogged && Logged.Add(message)) _host.Log(LogLevel.Warn, message);
    }
}
