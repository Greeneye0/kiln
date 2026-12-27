// SPDX-License-Identifier: MIT
// kiln.log diagnostics for player Buff-slot refusals and >16 saved-buff warnings (since 0.2.0-dev.33.38).
// Single consumer draining kiln.internal.buff_room v1 take_refusals() on the server tick thread: zero allocation on
// steady steps when no refusals are queued, bounded sanitized labels, numbered continuations so lines never clip,
// per-item rate limiting for full refusals, and once-per-player-per-session warning for >16 saved buffs.
using System.Text;

namespace Kiln;

internal static unsafe class BuffSlotDiagnostics
{
    internal const int MaxLineChars = 700;
    internal const int MaxLabelChars = 64;
    internal const long FullCooldownMs = 60_000;
    internal static Func<long>? ClockOverride;
    internal const ulong WindowCooldownSteps = 600;  // ~10 s at 60 Hz while window holders have not changed

    /// <summary>Tests: overrides budget lookup for refusal formatting.</summary>
    internal static Func<EntityId, BuffSlotBudgetResult?>? BudgetOverride;
    /// <summary>Tests: overrides player name lookup.</summary>
    internal static Func<EntityId, string?>? PlayerNameOverride;
    /// <summary>Tests: overrides item name lookup (only called when item != 0).</summary>
    internal static Func<uint, string?>? ItemNameOverride;
    /// <summary>Tests: overrides server session id (null uses Lifecycle.ServerSession).</summary>
    internal static Func<long>? SessionOverride;
    /// <summary>Tests: captures emitted log lines instead of only writing to Backend.Current.Log.</summary>
    internal static Action<LogLevel, string>? LogOverride;

    private static long _session = long.MinValue;
    private static long _seq;
    private static readonly HashSet<(uint Player, uint Handle, string? Fallback)> SavedWarned = [];
    private static readonly Dictionary<(uint Item, uint Type), long> FullWarnings = [];
    private static readonly Dictionary<(uint Player, uint What, uint Item, uint Type), (ulong Step, ulong Fingerprint)> RateLimits = [];

    internal static void ResetForTests()
    {
        _session = long.MinValue;
        _seq = 0;
        SavedWarned.Clear();
        RateLimits.Clear();
        FullWarnings.Clear();
        ClockOverride = null;
        BudgetOverride = null;
        PlayerNameOverride = null;
        ItemNameOverride = null;
        SessionOverride = null;
        LogOverride = null;
    }

    internal static void Tick(ulong step)
    {
        if (!Backend.Current.OnServerWorldThread) return;
        var session = SessionOverride?.Invoke() ?? Lifecycle.ServerSession;
        if (session != _session)
        {
            _session = session;
            SavedWarned.Clear();
            RateLimits.Clear();
            FullWarnings.Clear();
        }
        var room = BuffRoomNative.Room();
        if (room == null || room->TakeRefusals == null) return;
        var buf = stackalloc BuffRoomNative.Refusal[64];
        uint count = 0;
        if (room->TakeRefusals(buf, 64, &count) != BuffRoomNative.Ok || count == 0) return;
        var take = (int)Math.Min(count, 64u);
        for (var i = 0; i < take; i++)
        {
            try { HandleRefusal(in buf[i], step); }
            catch (Exception e) { Emit(LogLevel.Warn, $"buff-slots: refusal log error: {SanitizeLabel(e.Message, 160)}"); }
        }
    }

    internal static void HandleRefusal(in BuffRoomNative.Refusal r, ulong step)
    {
        if (r.What == BuffRoomNative.RefusedFull)
        {
            // Item checks can span several effects and several players can be trying the
            // same item. For direct, itemless applications use the requested buff instead.
            var key = (r.Item, r.Item == 0 ? r.Type : 0u);
            var now = ClockOverride?.Invoke() ?? Environment.TickCount64;
            if (FullWarnings.TryGetValue(key, out var last) && now - last < FullCooldownMs) return;
            FullWarnings[key] = now;
        }
        var player = new EntityId(r.Player);
        var playerLabel = ResolvePlayerLabel(player, out var handle);
        // A slot is reused on disconnect. The connection handle disambiguates
        // occupants even if both players have chosen the same name.
        if (r.What == BuffRoomNative.RefusedSaved &&
            !SavedWarned.Add((r.Player, handle, handle == 0 ? playerLabel : null))) return;
        var budget = TryReadBudget(player);

        switch (r.What)
        {
            case BuffRoomNative.RefusedFull:
                LogFull(in r, playerLabel, budget);
                break;
            case BuffRoomNative.RefusedWindow:
                LogWindow(in r, step, playerLabel, budget);
                break;
            case BuffRoomNative.RefusedSaved:
                LogSaved(in r, playerLabel, budget);
                break;
        }
    }

    private static void LogFull(in BuffRoomNative.Refusal r, string playerLabel, BuffSlotBudgetResult? budget)
    {
        var holders = budget?.Holders ?? [];
        var cap = budget is { Ok: true, Capacity: > 0 } ? budget.Capacity : BuffRoomNative.ExpandedCapacity;
        var used = budget is { Ok: true } ? budget.Used : cap;
        var sb = new StringBuilder(160);
        sb.Append("buff slots full ").Append(used).Append('/').Append(cap).Append(", player ").Append(playerLabel);
        if (r.Item != 0) sb.Append(", item ").Append(ResolveItemLabel(r.Item)).Append(" refused");
        if (r.Type != 0) sb.Append(", requested ").Append(ResolveBuffLabel(r.Type));
        sb.Append(holders.Count > 0 ? "; holders: " : "; no active holders reported");

        EmitSplitLines(LogLevel.Warn, sb.ToString(), FormatHolders(holders));
    }

    private static void LogWindow(in BuffRoomNative.Refusal r, ulong step, string playerLabel, BuffSlotBudgetResult? budget)
    {
        var windowHolders = budget is { Holders.Count: > 0 }
            ? budget.Holders.Where(static h => !h.InBank).ToList()
            : [];
        var fp = Fingerprint(windowHolders);
        var key = (r.Player, r.What, 0u, 0u);
        if (RateLimits.TryGetValue(key, out var prev) && prev.Fingerprint == fp && step >= prev.Step && step - prev.Step < WindowCooldownSteps)
            return;
        RateLimits[key] = (step, fp);

        var winCap = budget is { Ok: true, WindowCapacity: > 0 } ? budget.WindowCapacity : BuffRoomNative.WindowCapacity;
        var winUsed = budget is { Ok: true } ? budget.WindowUsed : winCap;
        var cap = budget is { Ok: true, Capacity: > 0 } ? budget.Capacity : BuffRoomNative.ExpandedCapacity;
        var used = budget is { Ok: true } ? budget.Used : winUsed;
        var prefix = $"buff window full {winUsed}/{winCap} ({used}/{cap} total), player {playerLabel}: " +
                     "all 16 replicated rows are protected (a player's game can refuse a consumable although the server still has room)" +
                     (windowHolders.Count > 0 ? "; window holders: " : "");

        EmitSplitLines(LogLevel.Warn, prefix, FormatHolders(windowHolders));
    }

    private static void LogSaved(in BuffRoomNative.Refusal r, string playerLabel, BuffSlotBudgetResult? budget)
    {
        var savedHolders = budget is { Holders.Count: > 0 }
            ? budget.Holders.Where(static h => h.Saved == true).ToList()
            : [];
        var savedCap = budget is { Ok: true, SavedCapacity: > 0 } ? budget.SavedCapacity : BuffRoomNative.SavedCapacity;
        var saved = budget is { Ok: true, SavedCount: > 0 } ? budget.SavedCount : Math.Max(savedCap + 1, savedHolders.Count);
        var over = Math.Max(1, budget is { Ok: true, SavedOver: > 0 } ? budget.SavedOver : saved - savedCap);
        var sb = new StringBuilder(200);
        sb.Append("saved buffs over 16 (").Append(saved).Append('/').Append(savedCap)
            .Append(", at least ").Append(over).Append(" will end on leaving), player ").Append(playerLabel)
            .Append(": at most 16 carry over, types missing from the save table are skipped");
        if (r.Type != 0) sb.Append("; first beyond 16 flagged ").Append(ResolveBuffLabel(r.Type));
        if (savedHolders.Count > 0) sb.Append("; saved holders: ");

        EmitSplitLines(LogLevel.Warn, sb.ToString(), FormatHolders(savedHolders));
    }

    internal static List<string> FormatHolders(IReadOnlyList<BuffSlotHolder> holders)
    {
        var items = new List<string>(holders.Count);
        for (var i = 0; i < holders.Count; i++)
        {
            var h = holders[i];
            var name = SanitizeLabel(h.DisplayName, 40);
            var flags = new List<string>(6) { h.InBank ? "bank" : "win" };
            if (h.Saved == true) flags.Add("saved");
            if (h.HiddenInUi == true) flags.Add("hidden");
            if (h.ClientDependent == true) flags.Add("client-dep");
            if (h.PendingCleanse) flags.Add("cleansed");
            if (h.PartialRow) flags.Add("partial");
            if (h.Remaining is { } rem) flags.Add(FormatDuration(rem));
            items.Add($"[{h.Index}] {name} ({string.Join(", ", flags)})");
        }
        return items;
    }

    internal static void EmitSplitLines(LogLevel level, string prefix, IReadOnlyList<string> items)
    {
        if (items.Count == 0)
        {
            Emit(level, prefix);
            return;
        }
        // Check single-line fast path.
        var totalLen = prefix.Length;
        for (var i = 0; i < items.Count; i++) totalLen += items[i].Length + (i > 0 ? 2 : 0);
        if (totalLen <= MaxLineChars)
        {
            Emit(level, prefix + string.Join(", ", items));
            return;
        }

        // Split into numbered continuation lines so kiln.log never clips a long holder list.
        // Line 1 always starts with prefix + as many holders as fit (at least 1 holder so log matchers see both).
        var chunks = new List<string>();
        var cur = new StringBuilder(MaxLineChars);
        var tagOverhead = 28;  // "[buff-slots #9999] (12/12) "
        var budget = Math.Max(120, MaxLineChars - tagOverhead);
        cur.Append(prefix);
        var itemsInChunk = 0;
        for (var i = 0; i < items.Count; i++)
        {
            var sep = itemsInChunk > 0 ? ", " : "";
            if (itemsInChunk > 0 && cur.Length + sep.Length + items[i].Length > budget)
            {
                chunks.Add(cur.ToString());
                cur.Clear();
                itemsInChunk = 0;
                sep = "";
            }
            cur.Append(sep).Append(items[i]);
            itemsInChunk++;
        }
        if (cur.Length > 0) chunks.Add(cur.ToString());

        var seq = Interlocked.Increment(ref _seq);
        var total = chunks.Count;
        for (var i = 0; i < total; i++)
            Emit(level, $"[buff-slots #{seq}] ({i + 1}/{total}) {chunks[i]}");
    }

    internal static string SanitizeLabel(string? text, int maxLen = MaxLabelChars)
    {
        if (string.IsNullOrEmpty(text)) return "?";
        var sb = new StringBuilder(Math.Min(text.Length, maxLen));
        var truncated = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is '\r' or '\n' or '\t') c = ' ';
            else if (c < 0x20 || c == 0x7f) c = '?';
            if (sb.Length >= maxLen)
            {
                truncated = true;
                break;
            }
            sb.Append(c);
        }
        var clean = sb.ToString().Trim();
        if (clean.Length == 0) return "?";
        if (truncated)
            clean = clean.Length > 3 ? clean[..Math.Min(clean.Length, maxLen - 3)].TrimEnd() + "..." : "...";
        return clean;
    }

    internal static string FormatDuration(TimeSpan t)
    {
        if (t <= TimeSpan.Zero) return "0s";
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours}h{t.Minutes:D2}m";
        if (t.TotalMinutes >= 1) return $"{(int)t.TotalMinutes}m{t.Seconds:D2}s";
        return $"{Math.Ceiling(t.TotalSeconds):0}s";
    }

    private static BuffSlotBudgetResult? TryReadBudget(EntityId player)
    {
        if (BudgetOverride is { } ov) return ov(player);
        try { return BuffSlotBudgetReader.Read(player); }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static string ResolvePlayerLabel(EntityId player, out uint handle)
    {
        handle = 0;
        string? name = null;
        if (PlayerNameOverride is { } ov) name = ov(player);
        else
        {
            try
            {
                if (Players.Available && Players.Find(player) is { } p)
                {
                    handle = p.Handle;
                    name = p.Name;
                }
            }
            catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or NotSupportedException)
            {
                // Fall back to entity id below.
            }
        }
        return !string.IsNullOrWhiteSpace(name)
            ? $"{SanitizeLabel(name)} (entity {player.Value})"
            : $"entity {player.Value}";
    }

    private static string ResolveItemLabel(uint itemId)
    {
        string? name = null;
        if (ItemNameOverride is { } ov) name = ov(itemId);
        else
        {
            try { name = ItemNames.Of(new ItemId(itemId)).Name; }
            catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or NotSupportedException)
            {
                name = null;
            }
        }
        var clean = string.IsNullOrWhiteSpace(name) ? $"item 0x{itemId:x8}" : SanitizeLabel(name);
        return clean.Contains($"{itemId:x8}", StringComparison.OrdinalIgnoreCase) ? clean : $"{clean} (0x{itemId:x8})";
    }

    private static string ResolveBuffLabel(uint buffId)
    {
        var meta = BuffSlotBudgetReader.ResolveMeta(buffId);
        var clean = SanitizeLabel(meta.DisplayName);
        return clean.Contains($"{buffId:x8}", StringComparison.OrdinalIgnoreCase) ? clean : $"{clean} (0x{buffId:x8})";
    }

    private static ulong Fingerprint(IReadOnlyList<BuffSlotHolder> holders)
    {
        // FNV-1a over holder buff ids, entities, indices and cleanse flags so any change breaks rate limiting.
        var h = 14695981039346656037UL;
        for (var i = 0; i < holders.Count; i++)
        {
            var x = holders[i];
            h = (h ^ (uint)x.Index) * 1099511628211UL;
            h = (h ^ x.Buff.Value) * 1099511628211UL;
            h = (h ^ x.BuffEntity.Value) * 1099511628211UL;
            h = (h ^ (x.PendingCleanse ? 1u : 0u)) * 1099511628211UL;
        }
        return h;
    }

    private static void Emit(LogLevel level, string line)
    {
        if (LogOverride is { } ov) ov(level, line);
        else Backend.Current.Log(0, level, line);
    }
}
