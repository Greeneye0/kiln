// SPDX-License-Identifier: MIT
// Network.HandshakeProperty's answer (since 1.0; the contract's "every do gets a get"): what Network.SetHandshakeProperty
// keeps for a key and whose it is. Keys are kept by key alone (the last setter wins), so the read answers every mod's
// keys; the provider itself goes back only to the mod that set it, as Camera.InfoOf and Markers.Get give a live lease
// back only to its own mod: another mod's (or Kiln's) code is never handed out to run on the reader's thread or to keep
// an unloaded mod's assembly alive.

namespace Kiln;

/// <summary>One handshake property as this side keeps it (<see cref="Network.HandshakeProperty"/>): its key, whose it is
/// and, for the mod that set it, the provider. A snapshot: read again for a newer one. Since 1.0.</summary>
public sealed record HandshakePropertyInfo
{
    /// <summary>The key, as given to <see cref="Network.SetHandshakeProperty"/>.</summary>
    public required string Key { get; init; }

    /// <summary>The id of the loaded mod that set it last; null when code that is no mod's did (Kiln itself).</summary>
    public string? Mod { get; init; }

    /// <summary>The mod whose code reads it set it (the same mod load; a mod loaded again starts without the old load's
    /// keys). On any thread: the mod's tick, its own code on a thread of its own, or a task it started. False outside mod
    /// code.</summary>
    public bool Mine { get; init; }

    /// <summary>The provider <see cref="Network.SetHandshakeProperty"/> was given, which the handshake runs each time it is
    /// built: only when <see cref="Mine"/>; null for another mod's or Kiln's key. The read never runs it.</summary>
    public Func<string>? Provider { get; init; }

    private readonly string _displayName = "Kiln";

    /// <summary>Whose key and which, for a player or an admin: "&lt;holder&gt;: &lt;key&gt;", the holder being the mod's name
    /// (its id when the name is empty), else "Kiln" ("Content Hash: mymod:hash"). Never null or empty: an empty value reads
    /// "Kiln".</summary>
    public string DisplayName
    {
        get => _displayName;
        init => _displayName = string.IsNullOrEmpty(value) ? "Kiln" : value;
    }

    internal static HandshakePropertyInfo Of(string key, Func<string> provider, ModContext? owner, ModContext? caller)
    {
        var mine = caller is not null && ReferenceEquals(owner, caller);
        var holder = owner?.Info is { } info ? info.Name is { Length: > 0 } name ? name : info.Id : "Kiln";
        return new HandshakePropertyInfo
        {
            Key = key,
            Mod = owner?.Info.Id,
            Mine = mine,
            Provider = mine ? provider : null,
            DisplayName = $"{holder}: {key}",
        };
    }
}
