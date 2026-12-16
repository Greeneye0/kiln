// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

namespace Kiln;

internal enum LibraryGameTextField : uint
{
    Id = 1,
    DisplayName = 2,
    Owner = 3,
    Version = 4,
}

internal interface ILibraryGameNameResolver
{
    bool TryReadText(uint stableId, LibraryGameTextField field, out string text);
}

internal interface ILibraryGameAdapterNotifier : ILibraryGameAdapterState
{
    void SetStateObserver(Action? onStateChanged);
}

internal sealed record LibraryGameRow(
    string Id,
    string Owner,
    string Version,
    LibraryRole Role,
    string[] Modes,
    string State,
    string[] Subscribers,
    string[] Overrides);

internal static class LibraryGameCatalog
{
    private const int MaxIdLength = 256;
    internal const uint DynamicIdMin = 0x80000000u;
    internal const uint DynamicIdMax = 0xFFFFFFFEu;

    private static readonly object Gate = new();
    private static readonly ConditionalWeakTable<ModContext, Entry> Entries = new();
    private static long _sequence;
    private static int _attached;
    private static ILibraryGameNameResolver? _nameResolver;

    /// <summary>Deterministic nonzero uint32 stable_id in [0x80000000, 0xFFFFFFFE] matching C++
    /// GameFunctionsCore::derive_dynamic_stable_id bit-for-bit.</summary>
    internal static uint DeriveStableId(string? id)
    {
        if (string.IsNullOrEmpty(id)) return 0u;
        var utf8Len = Encoding.UTF8.GetByteCount(id);
        if (utf8Len == 0 || utf8Len > MaxIdLength) return 0u;
        Span<byte> buf = stackalloc byte[21 + utf8Len];
        "kiln.gameFunction.v1\0"u8.CopyTo(buf);
        Encoding.UTF8.GetBytes(id, buf[21..]);
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(buf, digest);
        var raw = BinaryPrimitives.ReadUInt32LittleEndian(digest);
        var sid = DynamicIdMin | (raw & 0x7FFFFFFFu);
        return sid > DynamicIdMax ? DynamicIdMin : sid;
    }

    internal static void SetNameResolver(ILibraryGameNameResolver? resolver) =>
        Volatile.Write(ref _nameResolver, resolver);

    internal static void ClearNameResolver(ILibraryGameNameResolver expected) =>
        Interlocked.CompareExchange(ref _nameResolver, null, expected);

    internal static bool TryReadEntryText(uint stableId, LibraryGameTextField field, out string text)
    {
        var resolver = Volatile.Read(ref _nameResolver);
        if (resolver is not null && stableId != 0 && resolver.TryReadText(stableId, field, out text))
            return true;
        text = "";
        return false;
    }

    private sealed class Entry(long sequence, Func<LibraryGameRow[]> snapshot, Func<string?> onUnload, Action onRetire)
    {
        private Func<LibraryGameRow[]>? _snapshot = snapshot;
        public readonly long Sequence = sequence;
        public readonly Func<string?> OnUnload = onUnload;
        public readonly Action OnRetire = onRetire;

        public Func<LibraryGameRow[]>? Snapshot => Volatile.Read(ref _snapshot);

        public void Detach() => Volatile.Write(ref _snapshot, null);
    }

    internal static void Attach(ModContext owner, Func<LibraryGameRow[]> snapshot)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(snapshot);

        lock (Gate)
        {
            RemoveLocked(owner);
            if (!owner.Alive || owner.Unloading || !IsValidOwnerId(owner.Info.Id))
                return;

            var weak = new WeakReference<ModContext>(owner);
            Entry? box = null;
            Func<string?> onUnload = () =>
            {
                DetachEntry(weak, box!);
                return null;
            };
            Action onRetire = () => DetachEntry(weak, box!);
            var entry = new Entry(++_sequence, snapshot, onUnload, onRetire);
            box = entry;

            owner.UnloadStarting += onUnload;
            owner.Retiring += onRetire;

            // Close the race window where BeginUnload or Retire ran before event subscription completed.
            if (!owner.Alive || owner.Unloading)
            {
                entry.Detach();
                owner.UnloadStarting -= onUnload;
                owner.Retiring -= onRetire;
                return;
            }

            Entries.AddOrUpdate(owner, entry);
            Volatile.Write(ref _attached, 1);
        }
    }

    internal static void Detach(ModContext owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        lock (Gate) RemoveLocked(owner);
    }

    internal static bool HasAny()
    {
        if (Volatile.Read(ref _attached) == 0) return false;
        var live = CollectLive(default, filterOwner: false);
        if (live is null || live.Count == 0) return false;

        foreach (var (owner, entry, snap) in live)
        {
            if (!owner.Alive || owner.Unloading || !ReferenceEquals(entry.Snapshot, snap))
                continue;

            LibraryGameRow[]? rows;
            try
            {
                rows = snap();
            }
            catch
            {
                continue;
            }

            if (rows is null || rows.Length == 0) continue;
            if (!owner.Alive || owner.Unloading || !ReferenceEquals(entry.Snapshot, snap))
                continue;

            var ownerId = owner.Info.Id;
            if (!IsValidOwnerId(ownerId)) continue;

            foreach (var row in rows)
            {
                if (Sanitize(row, ownerId) is not null)
                    return true;
            }
        }
        return false;
    }

    internal static bool TryFind(string id, [NotNullWhen(true)] out LibraryGameRow? found)
    {
        found = null;
        if (Volatile.Read(ref _attached) == 0 || string.IsNullOrEmpty(id) || id.Length > MaxIdLength)
            return false;

        var colon = id.IndexOf(':');
        if (colon <= 0 || colon >= id.Length - 1) return false;
        var ownerSpan = id.AsSpan(0, colon);
        if (!IsValidOwnerId(ownerSpan)) return false;

        var live = CollectLive(ownerSpan, filterOwner: true);
        if (live is null || live.Count == 0) return false;

        foreach (var (owner, entry, snap) in live)
        {
            if (!owner.Alive || owner.Unloading || !ReferenceEquals(entry.Snapshot, snap))
                continue;

            LibraryGameRow[]? rows;
            try
            {
                rows = snap();
            }
            catch
            {
                continue;
            }

            if (rows is null || rows.Length == 0) continue;
            if (!owner.Alive || owner.Unloading || !ReferenceEquals(entry.Snapshot, snap))
                continue;

            var ownerId = owner.Info.Id;
            if (!IsValidOwnerId(ownerId)) continue;

            foreach (var row in rows)
            {
                if (row is null || !string.Equals(row.Id, id, StringComparison.Ordinal)) continue;
                if (Sanitize(row, ownerId) is { } clean)
                    found = clean;
            }
        }
        return found is not null;
    }

    internal static LibraryGameRow[] Snapshot()
    {
        if (Volatile.Read(ref _attached) == 0) return [];
        var live = CollectLive(default, filterOwner: false);
        if (live is null || live.Count == 0) return [];

        Dictionary<string, LibraryGameRow>? byId = null;
        foreach (var (owner, entry, snap) in live)
        {
            if (!owner.Alive || owner.Unloading || !ReferenceEquals(entry.Snapshot, snap))
                continue;

            LibraryGameRow[]? rows;
            try
            {
                rows = snap();
            }
            catch
            {
                continue;
            }

            if (rows is null || rows.Length == 0) continue;
            if (!owner.Alive || owner.Unloading || !ReferenceEquals(entry.Snapshot, snap))
                continue;

            var ownerId = owner.Info.Id;
            if (!IsValidOwnerId(ownerId)) continue;

            foreach (var row in rows)
            {
                if (Sanitize(row, ownerId) is not { } clean) continue;
                (byId ??= new Dictionary<string, LibraryGameRow>(StringComparer.Ordinal))[clean.Id] = clean;
            }
        }

        if (byId is null || byId.Count == 0) return [];
        var result = new LibraryGameRow[byId.Count];
        var index = 0;
        foreach (var row in byId.Values) result[index++] = row;
        if (result.Length > 1)
            Array.Sort(result, static (a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
        return result;
    }

    private static List<(ModContext Owner, Entry Entry, Func<LibraryGameRow[]> Snapshot)>? CollectLive(
        ReadOnlySpan<char> ownerFilter, bool filterOwner)
    {
        List<(ModContext Owner, Entry Entry, Func<LibraryGameRow[]> Snapshot)>? live = null;
        List<ModContext>? stale = null;
        var anyLive = false;

        lock (Gate)
        {
            foreach (var pair in Entries)
            {
                var owner = pair.Key;
                var entry = pair.Value;
                var snap = entry.Snapshot;
                if (snap is null || !owner.Alive || owner.Unloading)
                {
                    entry.Detach();
                    (stale ??= []).Add(owner);
                    continue;
                }
                anyLive = true;
                if (!filterOwner || owner.Info.Id.AsSpan().SequenceEqual(ownerFilter))
                    (live ??= []).Add((owner, entry, snap));
            }

            if (stale is not null)
            {
                foreach (var dead in stale)
                {
                    if (Entries.TryGetValue(dead, out var current) && current.Snapshot is null)
                    {
                        Entries.Remove(dead);
                        dead.UnloadStarting -= current.OnUnload;
                        dead.Retiring -= current.OnRetire;
                    }
                }
            }

            if (!anyLive) Volatile.Write(ref _attached, 0);
        }

        if (live is { Count: > 1 })
            live.Sort(static (a, b) => a.Entry.Sequence.CompareTo(b.Entry.Sequence));
        return live;
    }

    private static void UpdateAttachedLocked()
    {
        foreach (var _ in Entries)
        {
            Volatile.Write(ref _attached, 1);
            return;
        }
        Volatile.Write(ref _attached, 0);
    }

    private static void RemoveLocked(ModContext owner)
    {
        if (!Entries.TryGetValue(owner, out var previous)) return;
        previous.Detach();
        Entries.Remove(owner);
        owner.UnloadStarting -= previous.OnUnload;
        owner.Retiring -= previous.OnRetire;
        UpdateAttachedLocked();
    }

    private static void DetachEntry(WeakReference<ModContext> weak, Entry target)
    {
        target.Detach();
        if (!weak.TryGetTarget(out var owner)) return;
        lock (Gate)
        {
            if (Entries.TryGetValue(owner, out var current) && ReferenceEquals(current, target))
            {
                Entries.Remove(owner);
                owner.UnloadStarting -= target.OnUnload;
                owner.Retiring -= target.OnRetire;
                UpdateAttachedLocked();
            }
        }
    }

    private static bool IsValidOwnerId(string? ownerId) =>
        ownerId is { Length: > 0 } && IsValidOwnerId(ownerId.AsSpan());

    private static bool IsValidOwnerId(ReadOnlySpan<char> ownerId)
    {
        if (ownerId.IsEmpty || ownerId.Length > 64) return false;
        if (ownerId.Equals("kiln", StringComparison.OrdinalIgnoreCase) ||
            ownerId.Equals("game", StringComparison.OrdinalIgnoreCase) ||
            ownerId.Equals("native", StringComparison.OrdinalIgnoreCase) ||
            ownerId.Equals("permissions", StringComparison.OrdinalIgnoreCase) ||
            ownerId.Equals("enshrouded", StringComparison.OrdinalIgnoreCase))
            return false;
        foreach (var c in ownerId)
            if (char.IsWhiteSpace(c) || char.IsControl(c) || c == ':') return false;
        return true;
    }

    private static LibraryGameRow? Sanitize(LibraryGameRow? row, string ownerId)
    {
        if (row is null) return null;
        if (!string.Equals(row.Owner, ownerId, StringComparison.Ordinal)) return null;
        if (string.IsNullOrEmpty(row.Id) || row.Id.Length > MaxIdLength) return null;
        if (row.Id.Length <= ownerId.Length + 1 ||
            !row.Id.StartsWith(ownerId, StringComparison.Ordinal) ||
            row.Id[ownerId.Length] != ':')
            return null;
        for (var i = ownerId.Length + 1; i < row.Id.Length; i++)
        {
            var c = row.Id[i];
            if (char.IsWhiteSpace(c) || char.IsControl(c)) return null;
        }

        var version = string.IsNullOrWhiteSpace(row.Version) ? "" : row.Version.Trim();
        var role = row.Role is LibraryRole.Authority or LibraryRole.Client ? row.Role : LibraryRole.None;
        var modes = SanitizeModes(row.Modes);
        var state = NormalizeState(row.State);
        var subscribers = SanitizeNames(row.Subscribers);
        var overrides = SanitizeNames(row.Overrides);

        return new LibraryGameRow(row.Id, ownerId, version, role, modes, state, subscribers, overrides);
    }

    private static string[] SanitizeModes(string[]? raw)
    {
        if (raw is null || raw.Length == 0) return [];
        var mask = 0;
        foreach (var mode in raw)
        {
            mask |= mode switch
            {
                "after" => 1 << 0,
                "before" => 1 << 1,
                "call" => 1 << 2,
                "cancel" => 1 << 3,
                "edit" => 1 << 4,
                "observe" => 1 << 5,
                "override" => 1 << 6,
                _ => 0,
            };
        }
        // Per contract: cancel and edit require before.
        if ((mask & (1 << 1)) == 0)
            mask &= ~((1 << 3) | (1 << 4));
        if (mask == 0) return [];

        // Bit order matches exact ordinal alphabetical order: after, before, call, cancel, edit, observe, override.
        var list = new List<string>(7);
        if ((mask & (1 << 0)) != 0) list.Add("after");
        if ((mask & (1 << 1)) != 0) list.Add("before");
        if ((mask & (1 << 2)) != 0) list.Add("call");
        if ((mask & (1 << 3)) != 0) list.Add("cancel");
        if ((mask & (1 << 4)) != 0) list.Add("edit");
        if ((mask & (1 << 5)) != 0) list.Add("observe");
        if ((mask & (1 << 6)) != 0) list.Add("override");
        return list.ToArray();
    }

    private static string NormalizeState(string? state)
    {
        if (string.IsNullOrWhiteSpace(state)) return "unavailable";
        if (string.Equals(state, "resolved", StringComparison.OrdinalIgnoreCase)) return "resolved";
        if (string.Equals(state, "hooked", StringComparison.OrdinalIgnoreCase)) return "hooked";
        if (string.Equals(state, "faulted", StringComparison.OrdinalIgnoreCase)) return "faulted";
        return "unavailable";
    }

    private static string[] SanitizeNames(string[]? raw)
    {
        if (raw is null || raw.Length == 0) return [];
        var list = new List<string>(raw.Length);
        foreach (var item in raw)
        {
            if (string.IsNullOrWhiteSpace(item)) continue;
            list.Add(item.Trim());
        }
        return list.Count == 0 ? [] : list.ToArray();
    }
}
