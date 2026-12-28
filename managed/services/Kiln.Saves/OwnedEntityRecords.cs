// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>A character's saved entity record in the open world. Definition IDs belong to the defining mod.</summary>
/// <param name="Id">The stable record ID. It stays the same after reconnect or process restart.</param>
/// <param name="Owner">The owning character, including its account ID.</param>
/// <param name="Definition">The namespaced definition ID.</param>
/// <param name="DisplayName">The saved, nonempty name for this record.</param>
/// <param name="PayloadVersion">The mod's version for the saved payload.</param>
/// <param name="PayloadJson">The mod's saved JSON.</param>
/// <param name="DesiredPresence">Whether the record requests a body when the owner is present.</param>
/// <param name="Revision">The record's revision within this world, starting at 1.</param>
public sealed record OwnedEntityRecord(Guid Id, CharacterKey Owner, string Definition, string DisplayName,
    uint PayloadVersion, string PayloadJson, bool DesiredPresence, ulong Revision)
{
    private readonly string _displayName = Named(DisplayName, Definition);

    /// <summary>The saved, nonempty name for this record. A null or blank name given to the constructor (or a
    /// <c>with</c>) becomes one made from <see cref="Definition"/> (<c>my-mod:war_horse</c> is "War Horse"), never null or
    /// empty (docs/kiln/modding/display-names.md).</summary>
    public string DisplayName
    {
        get => _displayName;
        init => _displayName = Named(value, Definition);
    }

    internal int Session { get; init; }

    private static string Named(string? name, string? definition) =>
        string.IsNullOrWhiteSpace(name) ? DisplayNames.FromId(definition) : name;
}

/// <summary>Confirmation that the game wrote a world file and Kiln confirmed the sidecar containing this record revision.</summary>
/// <param name="WorldId">The persistent world ID.</param>
/// <param name="Owner">The owning character.</param>
/// <param name="Id">The stable record ID.</param>
/// <param name="RecordRevision">The exact revision serialized with this save.</param>
/// <param name="WorldRevision">The revision of the written world file.</param>
/// <param name="WorldUnix">The UTC Unix seconds from the world file header.</param>
/// <param name="Deleted">Whether this revision is a deletion.</param>
public sealed record OwnedEntityReceipt(string WorldId, CharacterKey Owner, Guid Id, ulong RecordRevision,
    uint WorldRevision, uint WorldUnix, bool Deleted);

/// <summary>A change in the live record service, with separate confirmation of the world's save.</summary>
/// <param name="Record">The revision produced by the change.</param>
/// <param name="Receipt">Completes when the exact revision is saved, or with null if superseded without confirmation
/// or the world closes. A failed save leaves a still-current revision waiting for the next save.</param>
public sealed record OwnedEntityChange(OwnedEntityRecord Record, Task<OwnedEntityReceipt?> Receipt);

/// <summary>Character-owned entity records stored with this server world's saves. Each mod sees records for its own definitions.</summary>
/// <remarks>Creating a record requests no gameplay write. Existing pets use their own IDs, storage and lifecycle.</remarks>
public static partial class OwnedEntityRecords
{
    /// <summary>Lists this mod's active records for the character. Unavailable definitions keep their records.</summary>
    [RequiresCapability("kiln.saves")]
    [ServerOnly, TickThreadOnly]
    public static IReadOnlyList<OwnedEntityRecord> For(CharacterKey owner)
    {
        var (store, mod) = Access("OwnedEntityRecords.For");
        return store.For(owner, mod);
    }

    /// <summary>Finds one of this mod's active records for the character by its stable ID. Null when there is none: an
    /// unknown or empty id, a deleted record, or a record of another mod.</summary>
    [RequiresCapability("kiln.saves")]
    [ServerOnly, TickThreadOnly]
    public static OwnedEntityRecord? Find(CharacterKey owner, Guid id)
    {
        var (store, mod) = Access("OwnedEntityRecords.Find");
        return store.Find(owner, id, mod);
    }

    /// <summary>Creates an independent record for a definition in the calling mod's namespace.</summary>
    /// <remarks>The name must contain 1–128 characters after trimming. Payloads are limited to 8 KiB of UTF-8 JSON,
    /// 16 nested levels and a positive payload version. Each object must have unique property names.</remarks>
    [RequiresCapability("kiln.saves")]
    [ServerOnly, TickThreadOnly]
    public static OwnedEntityChange Create(CharacterKey owner, string definition, string displayName,
        uint payloadVersion, string payloadJson, bool desiredPresence)
    {
        var (store, mod) = Access("OwnedEntityRecords.Create");
        return store.Create(owner, mod, definition, displayName, payloadVersion, payloadJson, desiredPresence);
    }

    /// <summary>Updates the record if the supplied snapshot is current in this world session and the payload version
    /// stays the same or increases. Returns null if the record, revision, session or payload version is ineligible.</summary>
    [RequiresCapability("kiln.saves")]
    [ServerOnly, TickThreadOnly]
    public static OwnedEntityChange? Update(OwnedEntityRecord expected, string displayName, uint payloadVersion,
        string payloadJson, bool desiredPresence)
    {
        ArgumentNullException.ThrowIfNull(expected);
        var (store, mod) = Access("OwnedEntityRecords.Update");
        return store.Update(expected, mod, displayName, payloadVersion, payloadJson, desiredPresence);
    }

    /// <summary>Deletes the current revision in this world session. Returns null for a stale or inaccessible record.
    /// The receipt confirms the saved tombstone, which prevents reuse of this ID.</summary>
    [RequiresCapability("kiln.saves")]
    [ServerOnly, TickThreadOnly]
    public static OwnedEntityChange? Delete(OwnedEntityRecord expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        var (store, mod) = Access("OwnedEntityRecords.Delete");
        return store.Delete(expected, mod);
    }

    private static (OwnedRecordStore Store, string Mod) Access(string api)
    {
        var mod = WorldStore.CallerMod(api);
        if (!SavesRuntime.Ensure() || SavesNative.ReadStatus() is not { State: 2 or 3 } status ||
            (status.Features & (SavesNative.CanLoad | SavesNative.CanWrite)) != (SavesNative.CanLoad | SavesNative.CanWrite))
            throw SavesCaps.Off(SavesCaps.Service, "owned entity records require a server world with observed loads and writes");
        var store = SavesRuntime.Store;
        store.EnsureOpen();
        if (!SavesRuntime.WorldDataReady || (store.Root is null && store.ProvisionalWorld == Guid.Empty))
            throw SavesCaps.Off(SavesCaps.Service, "the server world's owned entity data is not ready");
        return (store.OwnedRecords, mod.Info.Id.ToLowerInvariant());
    }
}
