// SPDX-License-Identifier: MIT
// The read-back of a named-code registration (since 1.0; the contract's "every do gets a get"): a brain, a target or attack
// picker, a rule condition or action, a sense filter, a map action or a map offer provider, a quest action or predicate
// that a mod registered by name for data files, rules and other mods to name. "Is the name registered, and by whom": community libraries discover what
// other mods registered. The record holds no code: another mod's code is never handed out, and a record that keeps no
// delegate, context or assembly cannot keep an unloaded mod alive (as MarkerInfo, CameraLeaseInfo).

namespace Kiln;

/// <summary>One piece of code registered by name (a creature brain, a target or attack picker, a rule condition or action,
/// a sense filter, a map action or a map offer provider, a quest action or predicate) as Kiln keeps it now: its name and
/// whose it is, never the code. The reads that answer it: <c>Blocks.FindBrain</c>, <c>Blocks.FindTarget</c>,
/// <c>Blocks.FindAttackPicker</c>, <c>Blocks.FindSenseFilter</c>, <c>Arsenals.FindCondition</c>,
/// <c>Arsenals.FindAction</c>, <c>MapActions.FindHandler</c>, <c>MapActions.FindOfferProvider</c>,
/// <c>Quests.FindAction</c> and <c>Quests.FindPredicate</c>, and their lists. A snapshot: read again for a newer one.
/// Since 1.0.</summary>
public sealed record NamedCodeInfo
{
    /// <summary>The name as Kiln keeps it, and as data files, rules and calls name it: the name given (a sense filter a
    /// mod registered: <c>mod:name</c>; a map action or offer provider: its id within its mod).</summary>
    public required string Name { get; init; }

    /// <summary>The id of the loaded mod it is filed under; null when no mod's code registered it (Kiln itself).</summary>
    public string? Mod { get; init; }

    /// <summary>The mod whose code reads registered it (the same mod load; a mod loaded again starts without the old load's
    /// entries). False for another mod's, for Kiln's, and outside mod code.</summary>
    public bool Mine { get; init; }

    private readonly string _displayName = "Kiln";

    /// <summary>Whose and which, for a player or an admin: "&lt;holder&gt;: &lt;name&gt;", the holder being the mod's name
    /// (its id when the name is empty), else "Kiln" ("Wolf Pack: pack-hunter"). Never null or empty: an empty value reads
    /// "Kiln".</summary>
    public string DisplayName
    {
        get => _displayName;
        init => _displayName = string.IsNullOrEmpty(value) ? "Kiln" : value;
    }

    /// <summary>The record for <paramref name="name"/> filed under <paramref name="owner"/> (null: Kiln's own), as
    /// <paramref name="reader"/> sees it.</summary>
    internal static NamedCodeInfo Of(string name, ModContext? owner, ModContext? reader) => new()
    {
        Name = name,
        Mod = owner?.Info.Id,
        Mine = reader is not null && ReferenceEquals(owner, reader),
        DisplayName = $"{Holder(owner)}: {name}",
    };

    /// <summary>The record for <paramref name="name"/> filed under the mod id <paramref name="modId"/> (null: Kiln's own),
    /// for a registry that keeps the id; <paramref name="owner"/> is that mod's instance when the registry keeps it.</summary>
    internal static NamedCodeInfo Of(string name, string? modId, ModContext? owner, ModContext? reader) => new()
    {
        Name = name,
        Mod = modId,
        Mine = reader is not null && (owner is not null ? ReferenceEquals(owner, reader) : modId == reader.Info.Id),
        DisplayName = $"{(owner is not null ? Holder(owner) : HolderOf(modId))}: {name}",
    };

    /// <summary>A registration's holder for a display name: the mod's name, else its id; "Kiln" for none.</summary>
    internal static string Holder(ModContext? owner) =>
        owner?.Info is { } info ? info.Name is { Length: > 0 } name ? name : info.Id : "Kiln";

    /// <summary>As <see cref="Holder"/>, for a record that keeps the mod's id only: the name of the mod Kiln knows by it,
    /// else the id; "Kiln" for none.</summary>
    internal static string HolderOf(string? modId) =>
        modId is { Length: > 0 } ? Mods.Get(modId)?.Name is { Length: > 0 } name ? name : modId : "Kiln";
}
