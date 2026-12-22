// SPDX-License-Identifier: MIT
// A mod's own value on entities, sent to the Kiln clients that have it on Kiln's channel kiln:repl (the dossier's chapter 15
// M2, "sidecars"; DESIGN "Wire"). This file: what every extension is whatever its value type (name, version, size, layout
// hash, the id this process gave it) and the per-peer "has it" decision from the handshake property repl.ext.
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

/// <summary>
/// A replicated extension: a mod's own value on entities (a struct of numbers), sent by the server to every Kiln client
/// that has the same extension, beside the game's own replication (<see cref="Replication.Extension{T}"/>). This base type
/// is what every extension is, whatever its value type: <see cref="Peers.With"/> and <see cref="Peers.Without"/> take it.
/// </summary>
/// <remarks>
/// <para>Two sides have the same extension when its <see cref="Name"/>, <see cref="Version"/>, <see cref="Size"/> and
/// <see cref="LayoutHash"/> are all equal. A Kiln client advertises its extensions when it joins (the handshake property
/// <c>repl.ext</c>); an extension that differs counts as missing for that peer, and the server says so once in its log
/// (<c>repl: extension &lt;name&gt; differs on peer 0x..: ...</c>).</para>
/// </remarks>
public abstract class ReplicatedExtension
{
    /// <summary>The handshake property a Kiln client advertises its extensions in: <c>name@version:size:hash8</c>
    /// joined by <c>;</c>.</summary>
    internal const string Property = "repl.ext";

    internal ReplicatedExtension(string name, int version, int size, uint layoutHash)
    {
        Name = name;
        Version = version;
        Size = size;
        LayoutHash = layoutHash;
    }

    /// <summary>The extension's name, unique in the process (by convention "&lt;mod id&gt;:&lt;name&gt;").</summary>
    public string Name { get; }

    /// <summary>Its version (1 or more): a value type that changes gets a new version.</summary>
    public int Version { get; }

    /// <summary>The value's size in bytes on the wire (at most 1,024).</summary>
    public int Size { get; }

    /// <summary>The value type's layout hash: FNV-1a-32 over every leaf field's path, type and offset
    /// (docs/kiln/services/replication.md "Sidecars").</summary>
    public uint LayoutHash { get; }

    /// <summary>The extension is registered: not disposed, and its mod is loaded.</summary>
    public bool IsRegistered => Volatile.Read(ref _registered);

    private bool _registered = true;

    /// <summary>The id this process gave it on the wire (kiln:repl DEFS); a new one after a hot reload.</summary>
    internal ushort Id { get; init; }
    internal Func<byte[], (ulong World, uint Generation)>? Incarnation { get; init; }
    internal bool StrictOrder => Incarnation is not null;

    /// <summary>The mod that registered it (null: Kiln's own code).</summary>
    internal ModContext? Owner { get; init; }

    /// <summary>The values this process knows, by entity (a remote client: what the server sent for the generation it
    /// has; a server or a hosted world: what the providers gave last). Replaced, never changed: TryGet reads it from any
    /// thread.</summary>
    private IReadOnlyDictionary<uint, byte[]> _view = EmptyView;

    private static readonly IReadOnlyDictionary<uint, byte[]> EmptyView = new Dictionary<uint, byte[]>();

    /// <summary>Publishes a new view (once per frame, by the part that owns the values here).</summary>
    internal void Publish(IReadOnlyDictionary<uint, byte[]> view) => Volatile.Write(ref _view, view);

    /// <summary>The value bytes of an entity in the current view.</summary>
    internal bool TryView(uint entity, out byte[] bytes)
    {
        if (Volatile.Read(ref _view).TryGetValue(entity, out var b) && b.Length == Size)
        {
            bytes = b;
            return true;
        }
        bytes = [];
        return false;
    }

    /// <summary>The providers (server): component hash, name, and how to call one.</summary>
    internal abstract IReadOnlyList<SidecarProvider> Providers { get; }

    /// <summary>Raises Changed (the owner's mod as the current mod; a handler's exception is logged, never thrown on).
    /// <paramref name="value"/> empty: the value went.</summary>
    internal abstract void RaiseChanged(EntityId entity, uint createTick, ReadOnlySpan<byte> value, NetPeer? peer);

    /// <summary>A late call got it (<see cref="Sidecars.Register{T}"/>: code of a mod that already unloaded): it was never
    /// registered, and its <see cref="ReplicatedExtension{T}.On{TComponent}"/> adds nothing rather than throw as for one
    /// disposed. Before 1.0 that call registered the extension and On added the provider.</summary>
    internal bool MadeLate { get; set; }

    /// <summary>Marks it gone (dispose, its mod's unload); its view empties.</summary>
    internal void MarkUnregistered()
    {
        Volatile.Write(ref _registered, false);
        Volatile.Write(ref _view, EmptyView);
    }

    /// <summary>
    /// Whether <paramref name="peer"/> has this extension: a Kiln client whose handshake advertised the same name,
    /// version, size and layout hash. A vanilla client, a client still connecting and one without the extension (or with
    /// another version, size or layout of it) do not; the server logs a difference once per peer.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="peer"/> is null.</exception>
    [ServerOnly]
    [TickThreadOnly]
    public bool IsAvailableFor(NetPeer peer)
    {
        ArgumentNullException.ThrowIfNull(peer);
        return IsRegistered && peer.State == NetPeerState.Ready && AvailableFor(peer);
    }

    /// <summary>The has-it decision without the state check (selectors check the state themselves).</summary>
    internal bool AvailableFor(NetPeer peer)
    {
        var advert = ExtensionAdvert.Of(peer);
        if (!advert.TryGetValue(Name, out var theirs)) return false;
        var difference = ExtensionAdvert.Difference(this, theirs);
        if (difference is null) return true;
        ExtensionAdvert.WarnOnce(peer.Id, Name, difference);
        return false;
    }

    /// <summary>What this side advertises for it: <c>name@version:size:hash8</c>.</summary>
    internal string Advertised => ExtensionAdvert.Format(Name, Version, Size, LayoutHash);

    /// <inheritdoc/>
    public override string ToString() => $"{Name}@{Version.ToString(CultureInfo.InvariantCulture)}";
}

/// <summary>One extension as the other side advertised it.</summary>
internal readonly record struct AdvertisedExtension(int Version, int Size, uint LayoutHash);

/// <summary>The handshake property <c>repl.ext</c>: <c>name@version:size:hash8</c> joined by <c>;</c>.</summary>
internal static class ExtensionAdvert
{
    private static readonly ConditionalWeakTable<IReadOnlyDictionary<string, string>, IReadOnlyDictionary<string, AdvertisedExtension>> Cache = new();
    private static readonly HashSet<(uint Peer, string Name, string What)> Warned = [];
    private static readonly IReadOnlyDictionary<string, AdvertisedExtension> None = new Dictionary<string, AdvertisedExtension>();

    internal static string Format(string name, int version, int size, uint hash) =>
        string.Create(CultureInfo.InvariantCulture, $"{name}@{version}:{size}:{hash:x8}");

    /// <summary>The value of the property for these extensions (empty: none).</summary>
    internal static string Join(IEnumerable<ReplicatedExtension> extensions) => string.Join(";", extensions.Select(e => e.Advertised));

    /// <summary>The whole entries of <paramref name="value"/> that fit a handshake property; one over its limit would not be sent at all.
    /// The client sends the rest as an ANNOUNCE once it is in (<see cref="SidecarClient"/>).</summary>
    internal static string ForHandshake(string value)
    {
        if (Encoding.UTF8.GetByteCount(value) <= Wire.MaxPropertyValueBytes) return value;
        var fits = Wire.Cut(value, Wire.MaxPropertyValueBytes, "");
        return value[fits.Length] == ';' ? fits : fits[..Math.Max(0, fits.LastIndexOf(';'))];
    }

    private static readonly Dictionary<uint, IReadOnlyDictionary<string, AdvertisedExtension>> Announced = new();

    /// <summary>A Kiln client's ANNOUNCE (kiln:repl message 4): its extensions now, in place of its handshake's.</summary>
    internal static void Announce(uint peer, string value)
    {
        var parsed = Parse(value);
        lock (Announced) Announced[peer] = parsed;
    }

    /// <summary>The peer is gone: its announcement with it.</summary>
    internal static void Forget(uint peer)
    {
        lock (Announced) Announced.Remove(peer);
    }

    /// <summary>What a peer advertised (parsed once per handshake; a later ANNOUNCE replaces it).</summary>
    internal static IReadOnlyDictionary<string, AdvertisedExtension> Of(NetPeer peer)
    {
        lock (Announced)
            if (Announced.TryGetValue(peer.Id, out var announced)) return announced;
        var props = peer.Properties;
        if (!props.TryGetValue(ReplicatedExtension.Property, out var value) || string.IsNullOrEmpty(value)) return None;
        lock (Cache) return Cache.GetValue(props, _ => Parse(value));
    }

    /// <summary>The entries of a property value; malformed entries are skipped (a later Kiln may add fields after them).</summary>
    internal static IReadOnlyDictionary<string, AdvertisedExtension> Parse(string value)
    {
        var d = new Dictionary<string, AdvertisedExtension>(StringComparer.Ordinal);
        foreach (var entry in value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var at = entry.LastIndexOf('@');
            if (at <= 0) continue;
            var parts = entry[(at + 1)..].Split(':');
            if (parts.Length < 3 ||
                !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var version) ||
                !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var size) ||
                !uint.TryParse(parts[2], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var hash))
                continue;
            d[entry[..at]] = new AdvertisedExtension(version, size, hash);
        }
        return d;
    }

    /// <summary>Why the peer's entry is not this extension (null: it is).</summary>
    internal static string? Difference(ReplicatedExtension mine, AdvertisedExtension theirs) =>
        theirs.Version != mine.Version ? $"version {mine.Version} here, {theirs.Version} there" :
        theirs.Size != mine.Size ? $"size {mine.Size} here, {theirs.Size} there" :
        theirs.LayoutHash != mine.LayoutHash ? $"layout {mine.LayoutHash:x8} here, {theirs.LayoutHash:x8} there" :
        null;

    /// <summary>"repl: extension &lt;name&gt; differs on peer 0x..: ..." once per peer, extension and difference.</summary>
    internal static void WarnOnce(uint peer, string name, string what)
    {
        lock (Warned)
            if (!Warned.Add((peer, name, what))) return;
        try
        {
            Backend.Current.Log(0, LogLevel.Warn, $"repl: extension {name} differs on peer 0x{peer:x}: {what}");
        }
        catch
        {
            // a log that cannot be written must not change the decision
        }
    }

    /// <summary>Tests: forget the warnings given.</summary>
    internal static void ResetWarnings()
    {
        lock (Warned) Warned.Clear();
    }
}

/// <summary>
/// Computes an extension's value for one entity on the server (tick thread). Fill <paramref name="value"/> and return
/// true to send it; return false when the entity has no value (a value sent before is cleared on the clients).
/// <paramref name="value"/> starts as default.
/// </summary>
public delegate bool ExtensionProvider<T>(EntityId entity, ref T value) where T : unmanaged;

/// <summary>An extension's value changed: on a server, a value was sent to <see cref="Peer"/> (or cleared there); on a
/// client, a value arrived from the server or went (<see cref="Value"/> null).</summary>
/// <param name="Entity">The entity (the server's id).</param>
/// <param name="CreateTick">The entity's generation on that peer (the server tick of its create; 0 when the server's
/// tracking began after it).</param>
/// <param name="Value">The new value; null when it went (cleared, the entity was destroyed or left the peer's view).</param>
/// <param name="Peer">Server: the peer it was sent to (null for a hosted world's own client). Client: null.</param>
public sealed record ReplExtensionChanged<T>(EntityId Entity, uint CreateTick, T? Value, NetPeer? Peer) where T : struct;

/// <summary>One provider of an extension (server).</summary>
internal sealed class SidecarProvider(uint componentHash, string componentName, Func<EntityId, byte[]?> provide, ModContext? mod)
{
    public uint ComponentHash { get; } = componentHash;
    public string ComponentName { get; } = componentName;
    public ModContext? Mod { get; } = mod;
    public int Faults;
    public volatile bool Removed;

    /// <summary>Runs the provider. A null result is no value.</summary>
    public byte[]? Provide(EntityId entity) => provide(entity);
}

/// <summary>
/// A replicated extension with values of <typeparamref name="T"/> (<see cref="Replication.Extension{T}"/>). The server
/// computes them (<see cref="On{TComponent}"/>) for the entities each Kiln client with the extension was sent, and
/// sends a value again only when it changed; a client reads them with <see cref="TryGet"/>.
/// </summary>
public sealed class ReplicatedExtension<T> : ReplicatedExtension, IDisposable where T : unmanaged
{
    private SidecarProvider[] _providers = [];
    private readonly object _gate = new();
    private readonly OwnedEvent<Action<ReplExtensionChanged<T>>> _changed = new("ReplicatedExtension.Changed");

    internal ReplicatedExtension(string name, int version, int size, uint layoutHash, ModContext? owner)
        : base(name, version, size, layoutHash) => Owner = owner;

    internal override IReadOnlyList<SidecarProvider> Providers => Volatile.Read(ref _providers);

    /// <summary>
    /// Computes the value on entities that have component <typeparamref name="TComponent"/>: Kiln calls
    /// <paramref name="provider"/> on the server's tick thread once per step for every such entity that some Kiln client with
    /// this extension was sent, and sends the value to those clients when it differs from the last one they got. With
    /// several providers, the first registered whose component the entity has gives the value.
    /// </summary>
    /// <typeparam name="TComponent">A game component (a Kiln.Game type, such as <c>Kiln.Ecs.Fuel</c>).</typeparam>
    /// <returns>Dispose it to remove the provider (the values it gave are cleared on the clients). It also goes when the mod
    /// that added it unloads, whichever mod's extension it is on (since 1.0). A late call (code of a mod that already
    /// unloaded: its own thread, a timer, or an await that resumes after the unload) adds nothing and gets a handle that
    /// stands for nothing.</returns>
    /// <remarks>On a game client that does not host, the provider is kept and never called (only a server computes
    /// values), so one OnLoad can serve both sides.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="provider"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">The extension was disposed or its mod unloaded. Not for the extension a late
    /// call got from <see cref="Replication.Extension{T}"/>: its On adds nothing and returns a handle that stands for nothing
    /// (logged once).</exception>
    /// <exception cref="KilnUnavailableException"><c>repl.sidecar</c> is off on this server (its tracking or kiln.net's
    /// transport).</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(ReplicationCaps.Sidecar)]
    public IDisposable On<TComponent>(ExtensionProvider<T> provider) where TComponent : unmanaged, IGameComponent<TComponent>
    {
        ArgumentNullException.ThrowIfNull(provider);
        // The extension of a late call was never registered: its On does nothing either, never a new throw on the mod's own
        // thread (before 1.0 that extension was registered and On added the provider)
        if (MadeLate)
        {
            if (ModContext.TryCallerOrRetired("ReplicatedExtension.On", out var caller))
            {
                // the unloading instance's own call keeps the capability refusal 33.23 gave it
                if (caller is { Alive: false }) Sidecars.RequireProviders();
                ModContext.LateCall("ReplicatedExtension.On", caller);  // logs the late call once
            }
            return Replication.NoHandle;
        }
        ObjectDisposedException.ThrowIf(!IsRegistered, this);
        Sidecars.RequireProviders();
        return AddProvider(TComponent.Hash, TComponent.Name, provider);
    }

    internal IDisposable AddProvider(uint componentHash, string componentName, ExtensionProvider<T> provider)
    {
        // a late call (code of a mod that already unloaded) adds no provider, which nothing would take out again. With no mod on
        // the thread, a live mod's provider is that mod's (its unload takes it out; 1.0, decision 3), not the extension's mod's.
        if (!ModContext.TryCaller("ReplicatedExtension.On", null, out var caller, provider)) return Replication.NoHandle;
        var entry = new SidecarProvider(componentHash, componentName, Provide(provider, Size), caller ?? Owner);
        var registration = new ProviderRegistration(this, entry);
        // The calling mod's unload takes its provider out, also from another mod's extension (before 1.0 only the extension's
        // own mod's unload did, so a provider of another mod stayed, with its code, until that extension went). Its cleanup
        // holds the extension weakly, and the provider none of it: an extension of another mod that unloads first (its Changed
        // handlers, its owner) is never kept alive by this mod's cleanup.
        if (caller is null) Insert(entry);
        else caller.TryRegister(() => Insert(entry), registration.Dispose, RemoveLater(new(this), entry));
        return registration;
    }

    // Static, so that what they make captures only their parameters (never the extension).
    private static Func<EntityId, byte[]?> Provide(ExtensionProvider<T> provider, int size) => entity =>
    {
        var v = default(T);
        if (!provider(entity, ref v)) return null;
        var into = new byte[size];
        MemoryMarshal.Write(into, in v);
        return into;
    };

    private static Action RemoveLater(WeakReference<ReplicatedExtension<T>> ext, SidecarProvider entry) => () =>
    {
        if (ext.TryGetTarget(out var e)) e.RemoveProvider(entry);
    };

    private void Insert(SidecarProvider entry)
    {
        lock (_gate) Volatile.Write(ref _providers, [.. _providers, entry]);
        Sidecars.ProvidersChanged(this);
    }

    // Takes the provider out (its handle's Dispose, its mod's unload). Idempotent.
    private void RemoveProvider(SidecarProvider entry)
    {
        lock (_gate)
        {
            if (entry.Removed) return;
            entry.Removed = true;
            Volatile.Write(ref _providers, Array.FindAll(_providers, p => !ReferenceEquals(p, entry)));
        }
        Sidecars.ProvidersChanged(this);
    }

    private sealed class ProviderRegistration(ReplicatedExtension<T> ext, SidecarProvider entry) : IDisposable
    {
        public void Dispose() => ext.RemoveProvider(entry);
    }

    /// <summary>
    /// The value of <paramref name="entity"/> as this process knows it: on a Kiln client, the last value the server sent
    /// for the generation of the entity the client has; on a server or a hosted world, the last value the providers gave.
    /// The values are swapped in once per frame, so a read never sees a half-written value.
    /// </summary>
    /// <returns>False when there is none (no provider gives one, the server has not sent it yet, the entity is gone, or the
    /// extension is off here).</returns>
    [AnyThread]
    public bool TryGet(EntityId entity, out T value)
    {
        if (TryView(entity.Value, out var b))
        {
            value = MemoryMarshal.Read<T>(b);
            return true;
        }
        value = default;
        return false;
    }

    /// <summary>A value changed. Server: raised on the tick thread for every value sent to a peer (and cleared there).
    /// Client: raised on the main thread when a value from the server arrives or goes. A handler's exception is logged. A
    /// mod's handler goes when that mod unloads, also on another mod's (or Kiln's) extension, and one added by a late call
    /// (code of a mod that already unloaded: its own thread, a timer, or an await that resumes after the unload) is not added
    /// (since 1.0; before, a handler stayed until the extension went, with its mod's code).</summary>
    public event Action<ReplExtensionChanged<T>>? Changed
    {
        add => _changed.Add(value);
        remove => _changed.Remove(value);
    }

    /// <summary>Tests: how many Changed handlers it holds.</summary>
    internal int ChangedHandlers => _changed.Count;

    // Each handler runs as the mod that added it (1.0, decision 3; before, every handler ran as the extension's mod): what it
    // does, a handler it adds included, is that mod's and goes at its unload, never the extension's mod's. Kiln's own
    // handler (added with no mod) runs as Kiln's. A handler whose mod is gone is skipped (its unload takes it out).
    internal override void RaiseChanged(EntityId entity, uint createTick, ReadOnlySpan<byte> value, NetPeer? peer)
    {
        var entries = _changed.Entries;
        if (entries.Length == 0) return;
        T? v = value.Length == Size ? MemoryMarshal.Read<T>(value) : null;
        var e = new ReplExtensionChanged<T>(entity, createTick, v, peer);
        var outer = ModAttribution.Capture();
        try
        {
            foreach (var entry in entries)
            {
                var mod = entry.Owner;
                if (ModContext.Skips("ReplicatedExtension.Changed", mod)) continue;
                using var admission = ModAttribution.Admit(mod);
                if (admission.Refused) continue;
                outer.SwitchTo(mod);
                try
                {
                    ((Action<ReplExtensionChanged<T>>)entry.Handler)(e);
                }
                catch (Exception ex)
                {
                    Sidecars.Report(mod ?? Owner, $"a Changed handler of extension {this} threw", ex);
                }
            }
        }
        finally
        {
            outer.Restore();
        }
    }

    /// <summary>Removes the extension: the server stops sending it (clients drop its values at the next DEFS) and its
    /// name is free again. Also done when its mod unloads. Idempotent.</summary>
    public void Dispose() => Sidecars.Unregister(this);
}
