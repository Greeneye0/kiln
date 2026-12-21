// SPDX-License-Identifier: MIT
// Markers read back (since 1.0; the contract's "every do gets a get"): what Set, SetNameplate, Send and SuppressSent store,
// by the same key, from kiln.markers' get_local, list_client and list_sent. Any thread; nothing stored reads as null or
// empty, and so does a late call (a gone mod's leftover code).
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;

namespace Kiln;

/// <summary>One marker as kiln.markers holds it now (<see cref="Markers.Get"/>, <see cref="Markers.All"/>,
/// <see cref="Markers.Sent"/>): whose it is, where it is kept and its stored value. A snapshot of values: read again for a
/// newer one. Since 1.0.</summary>
public sealed record MarkerInfo
{
    /// <summary>The marker's key (<see cref="MarkerSpec.Id"/>).</summary>
    public required string Id { get; init; }

    /// <summary>The publisher's namespace: its mod's id, as <see cref="MarkerChangedEvent.Owner"/>. For a
    /// <see cref="MarkerSource.Received"/> marker, the server mod's id.</summary>
    public required string Owner { get; init; }

    /// <summary>Where it is kept: <see cref="MarkerSource.Local"/> (<see cref="Markers.Set"/> on this client),
    /// <see cref="MarkerSource.ServerBroadcast"/> or <see cref="MarkerSource.ServerTarget"/> (<see cref="Markers.Send"/>'s
    /// layers on this server), or <see cref="MarkerSource.Received"/> (a server's marker shown on this client).</summary>
    public MarkerSource Source { get; init; }

    /// <summary>The player whose own layer holds it (<see cref="MarkerSource.ServerTarget"/>); <see cref="EntityId.None"/>
    /// otherwise.</summary>
    public EntityId Recipient { get; init; }

    /// <summary>The value as kiln.markers keeps it: the spec given, checked and normalized (a -0 as +0; a followed
    /// marker's <see cref="MarkerSpec.Position"/> as the origin, or for a <see cref="MarkerSource.Received"/> one the last
    /// position the server sent). Its <see cref="MarkerSpec.Follow"/> is the reading mod's own live lease on the
    /// followed incarnation while it still holds one (any one of them when it holds several), else null: see
    /// <see cref="Follows"/> and <see cref="FollowedEntity"/>. A native publisher's <c>set_local_ex</c> image is not part of
    /// it (C# sets none; <c>KilnMarkerRecord.image</c> reads it back natively).</summary>
    public required MarkerSpec Spec { get; init; }

    /// <summary>It follows an entity (it was set or sent with a <see cref="MarkerSpec.Follow"/> lease, or a received one the
    /// server moves) rather than staying at <see cref="MarkerSpec.Position"/>.</summary>
    public bool Follows { get; init; }

    /// <summary>The entity a <see cref="Follows"/> marker of this process follows, in its world (also after that
    /// incarnation ended: the marker then reports <c>AnchorEnded</c>); <see cref="EntityId.None"/> for a fixed or a
    /// received one.</summary>
    public EntityId FollowedEntity { get; init; }

    /// <summary>The publisher's binding generation, as <see cref="MarkerChangedEvent.PublisherGeneration"/> (a received
    /// marker: this client's number for the server's publisher).</summary>
    public ulong PublisherGeneration { get; init; }

    /// <summary>The mod whose code reads it published it (the same native owner: on a hosting client a mod's client and
    /// server instances are two). False for a received marker and outside mod code.</summary>
    public bool Mine { get; init; }

    private readonly string _displayName = "Marker";

    /// <summary>The marker's text, or its key when the text is empty. Never null or empty: an empty value reads
    /// "Marker".</summary>
    public string DisplayName
    {
        get => _displayName;
        init => _displayName = string.IsNullOrEmpty(value) ? "Marker" : value;
    }
}

public static unsafe partial class Markers
{
    /// <summary>The calling mod's local marker of <paramref name="id"/> as kiln.markers holds it now
    /// (<see cref="Set"/>, <see cref="SetNameplate"/>); null when there is none: never set, removed, cleared, removed by the
    /// player with the map's Remove, the client world ended, on a dedicated server, or a kiln.markers older than 1.0.
    /// Since 1.0.</summary>
    /// <param name="id">The marker's key.</param>
    /// <returns>The marker, <see cref="MarkerInfo.Mine"/> true; or null. A late call (a gone mod's leftover code) reads
    /// null.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="id"/> is not a key (1 to 64 of <c>A-Z a-z 0-9 _ . : -</c>).</exception>
    /// <seealso cref="Set"/>
    /// <seealso cref="SetNameplate"/>
    /// <seealso cref="Remove"/>
    /// <seealso cref="Clear"/>
    /// <seealso cref="All"/>
    [ClientOnly, AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining)]  // GetCallingAssembly: the mod whose code reads
    public static MarkerInfo? Get(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (!MarkerAnchors.ValidKey(id)) throw new ArgumentException("id must be 1 to 64 characters of A-Z a-z 0-9 _ . : -", nameof(id));
        if (!ReadCaller("Markers.Get", Assembly.GetCallingAssembly(), out var mod) || mod is not { Owner: not 0 }) return null;
        var t = MarkersNative.Reads;
        if (t == null) return null;
        var key = Encoding.UTF8.GetBytes(id);
        MarkersNative.Record r = default;
        r.Size = (uint)sizeof(MarkersNative.Record);
        int rc;
        fixed (byte* k = key) rc = t->GetLocal(mod.Owner, new NativeStr { Ptr = k, Len = (nuint)key.Length }, &r);
        return rc == MarkersNative.Ok ? Info(&r, mod) : null;
    }

    /// <summary>Every marker this client holds now: every mod's local markers (by mod id, then key), then the markers
    /// received from the server (by the server mod's id, then key). <see cref="MarkerInfo.Mine"/> marks the calling mod's
    /// own. Empty on a dedicated server, without a client world, or with a kiln.markers older than 1.0; a late call reads
    /// empty. Since 1.0.</summary>
    /// <remarks>Every mod's markers, not only the caller's: they share the surfaces' room and <see cref="Changed"/> reports
    /// every publisher's changes already. Whether a marker is drawn now is <see cref="VisibilityChanged"/>'s.</remarks>
    /// <seealso cref="Get"/>
    /// <seealso cref="Set"/>
    /// <seealso cref="Clear"/>
    /// <seealso cref="Changed"/>
    [ClientOnly, AnyThread]
    public static IReadOnlyList<MarkerInfo> All
    {
        [MethodImpl(MethodImplOptions.NoInlining)]  // GetCallingAssembly: the mod whose code reads
        get
        {
            if (!ReadCaller("Markers.All", Assembly.GetCallingAssembly(), out var mod)) return [];
            var t = MarkersNative.Reads;
            if (t == null) return [];
            var rows = Fetch(t, 0, 0, false);
            var list = new List<MarkerInfo>(rows.Length);
            fixed (MarkersNative.Record* p = rows)
                for (var i = 0; i < rows.Length; i++) list.Add(Info(p + i, mod));
            return list;
        }
    }

    /// <summary>The calling mod's sent markers in one of its layers on this server, by key: <paramref name="player"/>
    /// <see cref="EntityId.None"/> the broadcast layer (<see cref="Send"/> to everyone); a player, that player's own layer on
    /// their current connection (the values <see cref="Send"/> gave that player alone; what <see cref="SuppressSent"/> hides
    /// is <see cref="SuppressedSent"/>'s). Empty when nothing is stored there: no server world, the player is not
    /// connected (a player's layer ends with the connection), or a kiln.markers older than 1.0; a late call reads empty.
    /// What a player is shown is their own value, nothing for a suppressed key, else the broadcast's. Since 1.0.</summary>
    /// <param name="player">The player, or <see cref="EntityId.None"/> for the broadcast.</param>
    /// <returns>The markers, <see cref="MarkerInfo.Mine"/> true, <see cref="MarkerInfo.Source"/>
    /// <see cref="MarkerSource.ServerBroadcast"/> or <see cref="MarkerSource.ServerTarget"/>.</returns>
    /// <seealso cref="Send"/>
    /// <seealso cref="Unsend"/>
    /// <seealso cref="ClearSent"/>
    /// <seealso cref="SuppressSent"/>
    /// <seealso cref="SuppressedSent"/>
    [ServerOnly, AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining)]  // GetCallingAssembly: the mod whose code reads
    public static IReadOnlyList<MarkerInfo> Sent(EntityId player = default)
    {
        if (!ReadCaller("Markers.Sent", Assembly.GetCallingAssembly(), out var mod) || mod is not { Owner: not 0 }) return [];
        var t = MarkersNative.Reads;
        if (t == null) return [];
        var rows = Fetch(t, mod.Owner, player.Value, true);
        var list = new List<MarkerInfo>(rows.Length);
        fixed (MarkersNative.Record* p = rows)
            for (var i = 0; i < rows.Length; i++)
                if ((p[i].Flags & MarkersNative.RecordSuppressed) == 0) list.Add(Info(p + i, mod));
        return list;
    }

    /// <summary>The keys of the calling mod's markers hidden from <paramref name="player"/> on their current connection:
    /// by <see cref="SuppressSent"/>, or by the player's own Remove on the map (see <see cref="MapDeleteAvailable"/>), in
    /// key order. Empty for <see cref="EntityId.None"/> (a suppression is one player's), a player who is not connected, or a
    /// kiln.markers older than 1.0; a late call reads empty. <see cref="Unsend"/> of that player's key or
    /// <see cref="ClearSent"/> lifts one. Since 1.0.</summary>
    /// <param name="player">The player.</param>
    /// <seealso cref="SuppressSent"/>
    /// <seealso cref="Unsend"/>
    /// <seealso cref="ClearSent"/>
    /// <seealso cref="Sent"/>
    [ServerOnly, AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining)]  // GetCallingAssembly: the mod whose code reads
    public static IReadOnlyList<string> SuppressedSent(EntityId player)
    {
        if (player.IsNone) return [];
        if (!ReadCaller("Markers.SuppressedSent", Assembly.GetCallingAssembly(), out var mod) || mod is not { Owner: not 0 }) return [];
        var t = MarkersNative.Reads;
        if (t == null) return [];
        var rows = Fetch(t, mod.Owner, player.Value, true);
        var keys = new List<string>();
        fixed (MarkersNative.Record* p = rows)
            for (var i = 0; i < rows.Length; i++)
                if ((p[i].Flags & MarkersNative.RecordSuppressed) != 0) keys.Add(MarkersNative.Text(p[i].Key, 65));
        return keys;
    }

    // ---- the reads' parts ----

    // The mod whose code reads (contract §5: a per-mod value reads as the caller's own): the mod whose callback runs on
    // this thread, else the mod whose assembly called (its own thread or task). False for a late call: the read answers
    // null or empty (logged once per mod and API). Null with true: no mod's code (Kiln's own).
    private static bool ReadCaller(string api, Assembly calling, out ModContext? mod)
    {
        if (!ModContext.TryCaller(api, out mod)) return false;
        if (mod is not null) return true;
        mod = ModContext.OwnerOfAssembly(calling);
        return !ModContext.LateCall(api, mod);
    }

    // One list read. Each native answer is one snapshot: the records it wrote are all of one moment, and *count is how many
    // that moment had. When they did not all fit (the first guess was small, or the list grew between two calls), read
    // again with room for the count answered and half as much again. A list that keeps outgrowing that for eight reads
    // answers the newest snapshot's first records rather than nothing.
    private static MarkersNative.Record[] Fetch(MarkersNative.ReadTable* t, ulong owner, uint player, bool sent)
    {
        var capacity = 32u;
        for (var attempt = 1; ; attempt++)
        {
            var rows = new MarkersNative.Record[capacity];
            rows[0].Size = (uint)sizeof(MarkersNative.Record);
            uint count = 0;
            int rc;
            fixed (MarkersNative.Record* p = rows)
                rc = sent ? t->ListSent(owner, player, p, capacity, &count) : t->ListClient(p, capacity, &count);
            if (rc != MarkersNative.Ok || count == 0) return [];
            if (count <= capacity) return count == capacity ? rows : rows[..(int)count];
            if (attempt == 8) return rows;
            capacity = (uint)Math.Min((ulong)Array.MaxLength, count + (ulong)count / 2 + 16);
        }
    }

    private static MarkerInfo Info(MarkersNative.Record* r, ModContext? reader)
    {
        var id = MarkersNative.Text(r->Key, 65);
        var text = MarkersNative.Text(r->Text, 129);
        var mine = reader is { Owner: not 0 } && r->Owner == reader.Owner;
        var follow = mine && r->Follow != 0 ? MarkerAnchors.FindIncarnation(reader!.Owner, r->Follow) : null;
        var spec = new MarkerSpec(id, new WorldPosition(r->Position.X, r->Position.Y, r->Position.Z), text, new MarkerIcon(r->IconType),
            (MarkerSurface)r->Surfaces, follow, r->Height, r->MaxDistance, r->Priority, r->Rgba, (MarkerMapLabel)r->MapLabelMode)
        {
            TextStyle = (MarkerTextStyle)r->TextStyle,
            ShowIcon = r->ShowIcon != 0,
            ShowDistance = (r->Appearance & 1) != 0,
            Bar = (r->Appearance & 2) != 0 ? r->Bar : null,
            Shape = (r->Appearance & 4) != 0 ? (MarkerShape)r->Shape : null,
        };
        return new MarkerInfo
        {
            Id = id,
            Owner = MarkersNative.Text(r->Ns, 65),
            Source = (MarkerSource)r->Source,
            Recipient = new EntityId(r->Recipient),
            Spec = spec,
            Follows = (r->Flags & MarkersNative.RecordFollows) != 0,
            FollowedEntity = new EntityId(r->FollowEntity),
            PublisherGeneration = r->PublisherGeneration,
            Mine = mine,
            DisplayName = text.Length > 0 ? text : id,
        };
    }
}
