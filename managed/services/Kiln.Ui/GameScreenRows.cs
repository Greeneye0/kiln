// SPDX-License-Identifier: MIT
// Ui.GameScreenRows (0.2.0-dev.32.15, EMBER #14b): a mod's rows on the game's own screens, drawn with the game's own
// widgets: label/value rows in a screen's stat list (an optional next value with the game's upgrade arrow) and clickable
// action rows among its menu entries. kiln-core's kiln.ui.screenrows (native/core/abi/services/kiln_ui_screenrows.h)
// draws them; which screens take rows, and where, is sigdb data (ui.screen_rows.<HudScreenType name>), never compiled in.
// This keeps the mods' rows, computes each UI frame's values (as the mod) for the screen the game shows, hands them to
// kiln-core per mod (its own native owner) and runs a pressed row's action as its mod. docs/kiln/services/game-screen-rows.md.
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

/// <summary>What a row on a game screen is (<see cref="GameScreenRow.Kind"/>). Since 0.2.0-dev.32.15.</summary>
public enum GameScreenRowKind
{
    /// <summary>A label with a value (and an optional next value) in the screen's stat list, drawn like the game's own
    /// (on the Flame Altar: beside "Flame level" and "Shroud time").</summary>
    Value,
    /// <summary>A clickable entry among the screen's menu entries that runs your mod's action.</summary>
    Action,
}

/// <summary>Where a row goes on its screen, beside the game's own rows of its kind. Since 0.2.0-dev.32.15.</summary>
public enum GameScreenRowPlace
{
    /// <summary>After the game's own rows (the default).</summary>
    After,
    /// <summary>Before the game's own rows.</summary>
    Before,
}

/// <summary>A mod's row on one of the game's own screens (<see cref="Ui.GameScreenRows"/>). A value row (the default) shows
/// <see cref="Label"/> with <see cref="Value"/> (and <see cref="Next"/>); a row with <see cref="OnPress"/> is an action
/// row. Since 0.2.0-dev.32.15.</summary>
public sealed class GameScreenRow
{
    /// <summary>A row on <paramref name="screen"/> with this label.</summary>
    /// <param name="screen">The game's screen (<see cref="Ui.GameScreenRows.Screens"/> lists those that take rows).</param>
    /// <param name="label">The row's label, as the game draws its own (literal text, or one per game language).</param>
    public GameScreenRow(HudScreen screen, UiText label)
    {
        ArgumentNullException.ThrowIfNull(label);
        Screen = screen;
        Label = label;
    }

    /// <summary>The game's screen the row is on.</summary>
    public HudScreen Screen { get; }

    /// <summary>The label: literal (not a localization key), one per game language if you like (<see cref="UiText.Of"/>).
    /// 1..128 UTF-8 bytes in every language, no NUL.</summary>
    public UiText Label { get; }

    /// <summary>A value row's value, asked once a UI frame while the screen shows (on the game's UI thread, as your mod;
    /// keep it short). Null, or an answer of null: no value. Longer than 128 UTF-8 bytes: cut at a whole character. A
    /// provider that throws takes the row off (kiln.log says why).</summary>
    public Func<GameScreen, string?>? Value { get; init; }

    /// <summary>A value row's next value (what the value becomes, as the game shows on its upgrade page), drawn with the
    /// game's upgrade arrow when not empty; only on a screen whose rows have one (<see cref="GameScreenRowSupport.NextValues"/>).
    /// Asked like <see cref="Value"/>.</summary>
    public Func<GameScreen, string?>? Next { get; init; }

    /// <summary>Makes the row an action row: called (on the game's UI thread, as your mod) after the UI frame in which the
    /// player pressed the row. A press in the frame the row came or moved is not counted (the game knows its entries by
    /// place). An action that throws takes the row off (kiln.log says why).</summary>
    public Action<GameScreen>? OnPress { get; init; }

    /// <summary>A tooltip for the row: only on a screen whose own rows have one
    /// (<see cref="GameScreenRowSupport.Tooltips"/>; no screen's do yet: a row with a tooltip is refused there).</summary>
    public UiText? Tooltip { get; init; }

    /// <summary>Before or after the game's own rows of its kind. Default <see cref="GameScreenRowPlace.After"/>.</summary>
    public GameScreenRowPlace Place { get; init; }

    /// <summary>Shows the row only while this answers true (asked once a UI frame while the screen shows, as your mod). A
    /// condition that throws takes the row off. Null: always.</summary>
    public Func<GameScreen, bool>? When { get; init; }

    /// <summary>Your mod's rows on a screen are ordered by this (lower first, then in the order they were set).</summary>
    public int Order { get; init; }

    /// <summary><see cref="GameScreenRowKind.Action"/> with <see cref="OnPress"/>, else <see cref="GameScreenRowKind.Value"/>.</summary>
    public GameScreenRowKind Kind => OnPress != null ? GameScreenRowKind.Action : GameScreenRowKind.Value;

    /// <summary>The label in the game's language now; never null.</summary>
    public string DisplayName => Label.ToString();
}

/// <summary>What one of the game's screens takes on this game build (<see cref="Ui.GameScreenRows.Screens"/>). Since
/// 0.2.0-dev.32.15.</summary>
public sealed class GameScreenRowSupport
{
    internal GameScreenRowSupport(HudScreen screen, string reason, uint kinds, uint valuePlaces, uint actionPlaces, int maxRows)
    {
        Screen = screen;
        Available = reason.Length == 0;
        UnavailableReason = reason;
        ValueRows = Available && (kinds & GameScreenRowsNative.KindValue) != 0;
        NextValues = Available && (kinds & GameScreenRowsNative.KindNext) != 0;
        ActionRows = Available && (kinds & GameScreenRowsNative.KindAction) != 0;
        Tooltips = Available && (kinds & GameScreenRowsNative.KindTooltip) != 0;
        ValuePlaces = ValueRows ? Places(valuePlaces) : [];
        ActionPlaces = ActionRows ? Places(actionPlaces) : [];
        MaxRows = maxRows;
    }

    private static GameScreenRowPlace[] Places(uint bits)
    {
        var list = new List<GameScreenRowPlace>(2);
        if ((bits & GameScreenRowsNative.Before) != 0) list.Add(GameScreenRowPlace.Before);
        if ((bits & GameScreenRowsNative.After) != 0) list.Add(GameScreenRowPlace.After);
        return list.ToArray();
    }

    /// <summary>The screen.</summary>
    public HudScreen Screen { get; }

    /// <summary>Rows can show on it now (its capability row <see cref="Capability"/> is on and kiln-core found its sites on
    /// this game build).</summary>
    public bool Available { get; }

    /// <summary>Why <see cref="Available"/> is false, in plain words; empty when it is true.</summary>
    public string UnavailableReason { get; }

    /// <summary>It takes value rows (<see cref="GameScreenRowKind.Value"/>).</summary>
    public bool ValueRows { get; }

    /// <summary>Its value rows can show a next value (<see cref="GameScreenRow.Next"/>).</summary>
    public bool NextValues { get; }

    /// <summary>It takes action rows (<see cref="GameScreenRowKind.Action"/>).</summary>
    public bool ActionRows { get; }

    /// <summary>Its rows carry a tooltip (<see cref="GameScreenRow.Tooltip"/>).</summary>
    public bool Tooltips { get; }

    /// <summary>Where a value row may go.</summary>
    public IReadOnlyList<GameScreenRowPlace> ValuePlaces { get; }

    /// <summary>Where an action row may go.</summary>
    public IReadOnlyList<GameScreenRowPlace> ActionPlaces { get; }

    /// <summary>Rows of one kind the screen shows at most, every mod together (the first set first).</summary>
    public int MaxRows { get; }

    /// <summary>The screen's capability row: <c>ui.screen_rows.</c> and the screen's name.</summary>
    public string Capability => Ui.GameScreenRows.CapabilityOf(Screen);

    /// <summary>The screen's name; never null.</summary>
    public string DisplayName => Screen.ToString();
}

public static partial class Ui
{
    /// <summary>A mod's rows on the game's own screens, drawn with the game's own widgets: value rows (a label and a value,
    /// with an optional next value) in a screen's stat list, beside the game's own (on the Flame Altar: "Flame level" and
    /// "Shroud time"), and action rows, clickable entries among the screen's menu entries that run your mod's code. Rows are
    /// kept by id, per mod; each UI frame Kiln asks the values of the rows on the screen the game shows and kiln-core draws
    /// them from the next frame on, only on that screen. Which screens take rows, and where, is per game build data
    /// (<see cref="Screens"/>, capability <c>ui.screen_rows.&lt;screen&gt;</c>): today the Flame Altar's main page
    /// (<see cref="HudScreen.FlameAltar"/>) and its upgrade page (<see cref="HudScreen.AltarUpgrade"/>). Client only. Read
    /// from the game's code, not yet seen in a running game. Since 0.2.0-dev.32.15.</summary>
    [ClientOnly]
    public static class GameScreenRows
    {
        /// <summary>The start of every screen's capability row: <c>ui.screen_rows.</c>, then the screen's name.</summary>
        public const string CapabilityPrefix = "ui.screen_rows.";

        /// <summary>Rows of one kind on one screen at most, for your mod (a screen shows this many of a kind, every mod
        /// together).</summary>
        public const int MaxRows = 8;

        /// <summary>UTF-8 bytes of a label, value, next value or tooltip at most.</summary>
        public const int MaxTextBytes = 128;

        /// <summary>Rows can show on at least one screen (<see cref="Screens"/>). <see cref="UnavailableReason"/> says why
        /// not. Any thread.</summary>
        [AnyThread]
        public static bool Available => GameScreenRowsRuntime.Available(out _);

        /// <summary>Why <see cref="Available"/> is false, in plain words; empty when it is true. Any thread.</summary>
        [AnyThread]
        public static string UnavailableReason => GameScreenRowsRuntime.Available(out var why) ? "" : why;

        /// <summary>The game's screens Kiln knows rows for on this game build, and what each takes now. Any thread.</summary>
        [AnyThread]
        public static IReadOnlyList<GameScreenRowSupport> Screens => GameScreenRowsRuntime.Screens();

        /// <summary>Rows can show on <paramref name="screen"/> (<see cref="Support"/>). Any thread.</summary>
        /// <param name="screen">A game screen.</param>
        [AnyThread]
        public static bool IsAvailable(HudScreen screen) => GameScreenRowsRuntime.Support(screen).Available;

        /// <summary>What <paramref name="screen"/> takes now; never null (a screen Kiln knows no rows for is not
        /// <see cref="GameScreenRowSupport.Available"/>, with the reason). Any thread.</summary>
        /// <param name="screen">A game screen.</param>
        [AnyThread]
        public static GameScreenRowSupport Support(HudScreen screen) => GameScreenRowsRuntime.Support(screen);

        /// <summary>The capability row of <paramref name="screen"/>: <c>ui.screen_rows.FlameAltar</c> for
        /// <see cref="HudScreen.FlameAltar"/>.</summary>
        /// <param name="screen">A game screen.</param>
        [AnyThread]
        public static string CapabilityOf(HudScreen screen) => CapabilityPrefix + screen;

        /// <summary>Adds or replaces your mod's row <paramref name="id"/>. Refused (not kept, <see cref="GameHudResult.Reason"/>
        /// says why) where the row's screen takes no rows (<see cref="IsAvailable"/>) or not of its kind, at a place the
        /// screen does not offer, for a next value or a tooltip the screen's rows do not have, a row with both a value and an
        /// action, a label that is empty or over 128 UTF-8 bytes in a language, and past <see cref="MaxRows"/> rows of a
        /// kind on a screen. Any thread.</summary>
        /// <param name="id">Your mod's name for the row (any text; another mod's ids are its own).</param>
        /// <param name="row">The row.</param>
        /// <exception cref="ArgumentNullException"><paramref name="id"/> or <paramref name="row"/> is null.</exception>
        /// <remarks>A late call (your mod has unloaded: its own thread, a timer or an await that resumes after the unload) keeps nothing and is
        /// refused with the reason "the mod has unloaded". Since 1.0.</remarks>
        [AnyThread]
        public static GameHudResult Set(string id, GameScreenRow row)
        {
            // the documented ArgumentNullException comes first, for a late call too (as before 1.0)
            ArgumentNullException.ThrowIfNull(id);
            ArgumentNullException.ThrowIfNull(row);
            return UiModCalls.TryCaller("Ui.GameScreenRows.Set", out var mod) ? GameScreenRowsRuntime.Set(mod, id, row) : GameHudResult.No(UiModCalls.Unloaded);
        }

        /// <summary>Your mod's row <paramref name="id"/> as <see cref="Set"/> kept it, or null when there is none (never set,
        /// refused, removed, or your mod's rows were cleared). Another mod's rows are not seen. Any thread. Since
        /// 0.2.0-dev.33.23.</summary>
        /// <param name="id">Your mod's name for the row.</param>
        /// <exception cref="ArgumentNullException"><paramref name="id"/> is null.</exception>
        /// <remarks>A late call (your mod has unloaded: its own thread, a timer or an await that resumes after the unload) reads null. Since
        /// 1.0.</remarks>
        [AnyThread]
        public static GameScreenRow? Get(string id)
        {
            ArgumentNullException.ThrowIfNull(id);  // documented: first, for a late call too (as before 1.0)
            return ModContext.TryCaller("Ui.GameScreenRows.Get", out var mod) ? GameScreenRowsRuntime.Get(mod, id) : null;
        }

        /// <summary>Takes your mod's row <paramref name="id"/> away (from the next UI frame on); false when there was none.
        /// A late call (your mod has unloaded: its own thread, a timer or an await that resumes after the unload) takes nothing away and
        /// answers false (since 1.0). Any thread.</summary>
        /// <exception cref="ArgumentNullException"><paramref name="id"/> is null.</exception>
        [AnyThread]
        public static bool Remove(string id)
        {
            ArgumentNullException.ThrowIfNull(id);  // documented: first, for a late call too (as before 1.0)
            return ModContext.TryCaller("Ui.GameScreenRows.Remove", out var mod) && GameScreenRowsRuntime.Remove(mod, id);
        }

        /// <summary>Takes all of your mod's rows away (unloading the mod does too). A late call
        /// (your mod has unloaded: its own thread, a timer or an await that resumes after the unload) takes nothing away (since 1.0). Any
        /// thread.</summary>
        [AnyThread]
        public static void Clear()
        {
            if (ModContext.TryCaller("Ui.GameScreenRows.Clear", out var mod)) GameScreenRowsRuntime.RemoveOwnedBy(mod);
        }
    }
}

/// <summary>kiln-core's kiln.ui.screenrows v1 (kiln_ui_screenrows.h).</summary>
internal static unsafe class GameScreenRowsNative
{
    public const string Service = "kiln.ui.screenrows";
    public const uint Version = 1;
    public const uint Install = 1;
    public const uint KindValue = 1, KindNext = 2, KindAction = 4, KindTooltip = 8;
    public const uint Before = 1, After = 2;
    public const int TextBytes = 128, NameBytes = 48, ReasonBytes = 160, ScreensMax = 16, RowsMax = 8;
    public const string NoService =
        "kiln.ui.screenrows is not here (a dedicated server, or a kiln-core older than 0.2.0-dev.32.15)";

    [StructLayout(LayoutKind.Sequential)]
    internal struct Screen
    {
        public fixed byte Name[NameBytes];
        public int Hud;
        public uint Ready, Kinds, ValuePlaces, ActionPlaces, MaxRows;
        public ulong Drawn;
        public fixed byte Reason[ReasonBytes];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Row
    {
        public ulong Key;
        public uint Kind, Place, LabelLen, ValueLen, NextLen, TooltipLen;
        public fixed byte Label[TextBytes];
        public fixed byte Value[TextBytes];
        public fixed byte Next[TextBytes];
        public fixed byte Tooltip[TextBytes];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Press
    {
        public ulong Key;
        public int Hud;
        public uint Reserved;
        public ulong Frame;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<uint, Screen*, uint, uint*, int> Prepare;
        public delegate* unmanaged[Cdecl]<ulong, int, Row*, uint, int> SetRows;
        public delegate* unmanaged[Cdecl]<ulong, Press*, uint, uint*, int> TakePresses;
    }

    /// <summary>A screen as kiln-core reports it.</summary>
    internal readonly record struct Info(string Name, int Hud, bool Ready, uint Kinds, uint ValuePlaces, uint ActionPlaces,
        int MaxRows, string Reason);

    private static Table* _t;
    private static int _tried;

    internal static Table* T
    {
        get
        {
            if (_t == null && Interlocked.Exchange(ref _tried, 1) == 0)
            {
                Table* t = null;
                try { t = Services.Get<Table>(Service, Version); }
                catch (Exception e) when (e is InvalidOperationException or TypeLoadException or DllNotFoundException) { }
                if (t != null && t->Header.Size >= sizeof(Table) && t->Prepare != null && t->SetRows != null &&
                    t->TakePresses != null) _t = t;
            }
            return _t;
        }
    }

    internal static string Text(byte* p, int cap)
    {
        var n = 0;
        while (n < cap && p[n] != 0) n++;
        return Encoding.UTF8.GetString(p, n);
    }

    /// <summary>prepare(flags): the screens kiln-core knows (null when the table is missing or refused).</summary>
    internal static Info[]? Prepare(uint flags)
    {
        var t = T;
        if (t == null) return null;
        var buf = stackalloc Screen[ScreensMax];
        uint n = 0;
        if (t->Prepare(flags, buf, ScreensMax, &n) != 0) return null;
        var list = new Info[Math.Min((int)n, ScreensMax)];
        for (var i = 0; i < list.Length; i++)
        {
            var s = &buf[i];
            list[i] = new Info(Text(s->Name, NameBytes), s->Hud, s->Ready != 0, s->Kinds, s->ValuePlaces, s->ActionPlaces,
                (int)s->MaxRows, Text(s->Reason, ReasonBytes));
        }
        return list;
    }

    internal static int SetRows(ulong owner, int hud, ReadOnlySpan<Row> rows)
    {
        var t = T;
        if (t == null) return -1;
        fixed (Row* p = rows) return t->SetRows(owner, hud, p, (uint)rows.Length);
    }

    internal static int TakePresses(ulong owner, Span<Press> into, out int count)
    {
        count = 0;
        var t = T;
        if (t == null) return -1;
        uint n = 0;
        int rc;
        fixed (Press* p = into) rc = t->TakePresses(owner, p, (uint)into.Length, &n);
        count = (int)n;
        return rc;
    }

    /// <summary>Writes <paramref name="text"/> into a row's text field, cut at a whole character; its byte length.</summary>
    internal static uint Put(byte* to, string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        if (text.Contains('\0')) text = text.Replace("\0", "");
        var bytes = Encoding.UTF8.GetBytes(text);
        var len = Math.Min(bytes.Length, TextBytes);
        while (len > 0 && len < bytes.Length && (bytes[len] & 0xC0) == 0x80) len--;  // whole characters only
        for (var i = 0; i < len; i++) to[i] = bytes[i];
        return (uint)len;
    }

    internal static void ReportRows()
    {
        if (T != null) return;
        foreach (var row in Capabilities.All)
            if (row.Name.StartsWith(Ui.GameScreenRows.CapabilityPrefix, StringComparison.Ordinal))
                ServiceCaps.LowerOff(row.Name, CapabilityReason.ServiceOlder, NoService);
    }
}

/// <summary>The mods' rows on the game's screens and what kiln-core draws each UI frame.</summary>
internal static unsafe class GameScreenRowsRuntime
{
    private sealed class Entry(ModContext? mod, string id, GameScreenRow row, long seq)
    {
        public readonly ModContext? Mod = mod;
        public readonly string Id = id;
        public readonly GameScreenRow Row = row;
        public readonly long Seq = seq;  // the row's key in kiln-core (a press names it)
    }

    private static readonly object Lock = new();
    private static readonly List<Entry> Entries = new();
    private static long _seq;
    private static readonly Dictionary<(ulong Owner, int Hud), byte[]> Pushed = new();  // the UI thread's
    private static readonly GameScreenRowsNative.Press[] PressBuffer = new GameScreenRowsNative.Press[16];

    internal static IReadOnlyList<GameScreenRowsNative.Info> Infos() =>
        (IReadOnlyList<GameScreenRowsNative.Info>?)GameScreenRowsNative.Prepare(0) ?? [];

    internal static bool Available(out string why)
    {
        if (GameScreenRowsNative.T == null) { why = GameScreenRowsNative.NoService; return false; }
        var all = Screens();
        if (all.Any(s => s.Available)) { why = ""; return true; }
        why = all.Count == 0
            ? "no game screen takes rows on this game build (sigdb has no ui.screen_rows.* screen that resolved)"
            : string.Join("; ", all.Select(s => $"{s.Screen}: {s.UnavailableReason}"));
        return false;
    }

    internal static IReadOnlyList<GameScreenRowSupport> Screens()
    {
        var list = new List<GameScreenRowSupport>();
        foreach (var info in Infos())
            if (Enum.TryParse<HudScreen>(info.Name, false, out var screen) && screen.ToString() == info.Name)
                list.Add(Describe(screen, info));
        return list;
    }

    internal static GameScreenRowSupport Support(HudScreen screen)
    {
        if (GameScreenRowsNative.T == null) return Unavailable(screen, GameScreenRowsNative.NoService);
        var name = screen.ToString();
        foreach (var info in Infos())
            if (info.Name == name) return Describe(screen, info);
        return Unavailable(screen, $"Kiln knows no rows for the game's {name} screen on this game build (no sigdb screen " +
                                   $"{Ui.GameScreenRows.CapabilityPrefix}{name})");
    }

    private static GameScreenRowSupport Unavailable(HudScreen screen, string why) =>
        new(screen, why, 0, 0, 0, Ui.GameScreenRows.MaxRows);

    internal static GameScreenRowSupport Describe(HudScreen screen, in GameScreenRowsNative.Info info)
    {
        var row = Ui.GameScreenRows.CapabilityOf(screen);
        var why = info.Kinds == 0 ? (info.Reason.Length > 0 ? info.Reason : "kiln-core cannot draw rows there")
            : !Capabilities.Is(row) ? Capabilities.Why(row) : "";
        return new GameScreenRowSupport(screen, why, info.Kinds, info.ValuePlaces, info.ActionPlaces,
            info.MaxRows > 0 ? info.MaxRows : Ui.GameScreenRows.MaxRows);
    }

    /// <summary>A text's refusal, or null: 1..128 UTF-8 bytes (or empty where allowed), no NUL, in every language.</summary>
    internal static string? TextProblem(UiText text, string what)
    {
        foreach (var lang in text.Languages)
        {
            var s = text.For(lang);
            var n = Encoding.UTF8.GetByteCount(s);
            if (n == 0) return $"the {what} is empty ({lang})";
            if (n > Ui.GameScreenRows.MaxTextBytes) return $"the {what} is over {Ui.GameScreenRows.MaxTextBytes} UTF-8 bytes ({lang})";
            if (s.Contains('\0')) return $"the {what} holds a NUL ({lang})";
        }
        return null;
    }

    /// <summary>Why <paramref name="row"/> cannot go on a screen that takes <paramref name="s"/>, or null.</summary>
    internal static string? Problem(GameScreenRow row, GameScreenRowSupport s)
    {
        var screen = row.Screen;
        if (!s.Available) return $"rows cannot show on the game's {screen} screen: {s.UnavailableReason}";
        if (TextProblem(row.Label, "label") is { } bad) return bad;
        if (row.OnPress != null && (row.Value != null || row.Next != null))
            return "a row is a value row (Value, Next) or an action row (OnPress), not both";
        if (row.Tooltip != null)
        {
            if (!s.Tooltips) return $"the {screen} screen's rows have no tooltip";
            if (TextProblem(row.Tooltip, "tooltip") is { } tip) return tip;
        }
        if (row.Kind == GameScreenRowKind.Value)
        {
            if (!s.ValueRows) return $"the {screen} screen takes no value rows";
            if (row.Next != null && !s.NextValues) return $"the {screen} screen's value rows have no next value";
            if (!s.ValuePlaces.Contains(row.Place)) return $"value rows cannot go {Where(row.Place)} the game's on the {screen} screen";
        }
        else
        {
            if (!s.ActionRows) return $"the {screen} screen takes no action rows";
            if (!s.ActionPlaces.Contains(row.Place)) return $"action rows cannot go {Where(row.Place)} the game's on the {screen} screen";
        }
        return null;
    }

    private static string Where(GameScreenRowPlace p) => p == GameScreenRowPlace.Before ? "before" : "after";

    internal static GameHudResult Set(ModContext? mod, string id, GameScreenRow row)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(row);
        UiModCalls.RequireAlive(mod);
        if (Problem(row, Support(row.Screen)) is { } why) return GameHudResult.No(why);
        UiModCalls.Watch(mod);  // unload takes its rows away (UiEngine.Retire -> RemoveOwnedBy)
        lock (Lock)
        {
            UiModCalls.RequireAlive(mod);  // Watch may have already run retirement; serialize this check with removal
            var mine = Entries.Count(e => ReferenceEquals(e.Mod, mod) && e.Id != id && e.Row.Screen == row.Screen &&
                                          e.Row.Kind == row.Kind);
            if (mine >= Ui.GameScreenRows.MaxRows)
                return GameHudResult.No($"your mod has {Ui.GameScreenRows.MaxRows} {row.Kind.ToString().ToLowerInvariant()} " +
                                        $"rows on the {row.Screen} screen already");
            var at = Entries.FindIndex(e => ReferenceEquals(e.Mod, mod) && e.Id == id);
            var entry = new Entry(mod, id, row, at >= 0 ? Entries[at].Seq : ++_seq);
            if (at >= 0) Entries[at] = entry;
            else Entries.Add(entry);
        }
        Ui.Screens.EnsureTickInternal();
        return GameHudResult.Kept;
    }

    internal static bool Remove(ModContext? mod, string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        lock (Lock) return Entries.RemoveAll(e => ReferenceEquals(e.Mod, mod) && e.Id == id) > 0;
    }

    /// <summary>The row <paramref name="mod"/> keeps as <paramref name="id"/>, or null.</summary>
    internal static GameScreenRow? Get(ModContext? mod, string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        lock (Lock) return Entries.Find(e => ReferenceEquals(e.Mod, mod) && e.Id == id)?.Row;
    }

    internal static void RemoveOwnedBy(ModContext? mod)
    {
        lock (Lock) Entries.RemoveAll(e => ReferenceEquals(e.Mod, mod));
    }

    private static void TakeOff(Entry e, string what)
    {
        if (e.Mod is { Alive: false }) { lock (Lock) Entries.Remove(e); return; }  // unloading: not a fault
        UiEngine.Log(LogLevel.Warn, $"Ui.GameScreenRows: row '{e.Id}' of {e.Mod?.Info.Id ?? "kiln"} taken off: its {what} threw");
        lock (Lock) Entries.Remove(e);
    }

    /// <summary>The rows each mod shows on <paramref name="screen"/> this frame, in order, as kiln-core takes them. Runs
    /// each condition and provider as its mod; one that throws takes its row off.</summary>
    internal static List<(ModContext? Mod, GameScreenRowsNative.Row[] Rows)> Build(GameScreen screen, HudScreen hud)
    {
        Entry[] all;
        lock (Lock) all = Entries.Where(e => e.Row.Screen == hud).OrderBy(e => e.Row.Order).ThenBy(e => e.Seq).ToArray();
        var language = GameLanguage.KeyOf(screen.LanguageId);
        var byMod = new List<(ModContext? Mod, List<GameScreenRowsNative.Row> Rows)>();
        foreach (var e in all)
        {
            var r = e.Row;
            if (r.When is { } when)
            {
                var show = false;
                if (!UiModCalls.Invoke(e.Mod, s => show = when(s), screen, $"Ui.GameScreenRows row '{e.Id}' When")) { TakeOff(e, "When"); continue; }
                if (!show) continue;
            }
            string? value = null, next = null;
            if (r.Value is { } fv && !UiModCalls.Invoke(e.Mod, s => value = fv(s), screen, $"Ui.GameScreenRows row '{e.Id}' Value"))
            { TakeOff(e, "Value"); continue; }
            if (r.Next is { } fn && !UiModCalls.Invoke(e.Mod, s => next = fn(s), screen, $"Ui.GameScreenRows row '{e.Id}' Next"))
            { TakeOff(e, "Next"); continue; }
            var n = new GameScreenRowsNative.Row
            {
                Key = (ulong)e.Seq,
                Kind = r.Kind == GameScreenRowKind.Action ? GameScreenRowsNative.KindAction : GameScreenRowsNative.KindValue,
                Place = r.Place == GameScreenRowPlace.Before ? GameScreenRowsNative.Before : GameScreenRowsNative.After,
            };
            n.LabelLen = GameScreenRowsNative.Put(n.Label, r.Label.For(language));
            if (r.Kind == GameScreenRowKind.Value)
            {
                n.ValueLen = GameScreenRowsNative.Put(n.Value, value);
                n.NextLen = GameScreenRowsNative.Put(n.Next, next);
            }
            if (r.Tooltip != null) n.TooltipLen = GameScreenRowsNative.Put(n.Tooltip, r.Tooltip.For(language));
            if (n.LabelLen == 0) continue;
            var at = byMod.FindIndex(m => ReferenceEquals(m.Mod, e.Mod));
            if (at < 0) { byMod.Add((e.Mod, new List<GameScreenRowsNative.Row>())); at = byMod.Count - 1; }
            byMod[at].Rows.Add(n);
        }
        return byMod.Select(m => (m.Mod, m.Rows.ToArray())).ToList();
    }

    private static byte[] Bytes(GameScreenRowsNative.Row[] rows) => MemoryMarshal.AsBytes(rows.AsSpan()).ToArray();

    /// <summary>Every UI frame on the game's UI thread (Ui.Screens' tick): presses of the last frame run as their mods; the
    /// rows of the screen the game shows go to kiln-core for the next frame; rows of a screen the game left are cleared.</summary>
    internal static void Tick(GameScreen screen)
    {
        bool any;
        lock (Lock) any = Entries.Count > 0;
        if (!any && Pushed.Count == 0) return;
        // resolve, and hook every screen that resolved (kiln-core hooks a screen once; one whose game values were not
        // known yet is tried again)
        if (GameScreenRowsNative.Prepare(GameScreenRowsNative.Install) is not { } infos) return;
        RunPresses(screen);
        var hud = screen.State == GameUiState.Play ? screen.Hud : HudScreen.Invalid;
        var info = infos.FirstOrDefault(i => i.Name == hud.ToString() && i.Ready);
        var now = new HashSet<(ulong, int)>();
        if (any && info.Name != null)
        {
            foreach (var (mod, rows) in Build(screen, hud))
            {
                var owner = UiModCalls.OwnerId(mod);
                if (owner == 0) continue;  // kiln-core keeps rows per mod (Kiln's own code has none)
                var key = (owner, info.Hud);
                now.Add(key);
                var bytes = Bytes(rows);
                if (Pushed.TryGetValue(key, out var last) && last.AsSpan().SequenceEqual(bytes)) continue;
                if (GameScreenRowsNative.SetRows(owner, info.Hud, rows) == 0) Pushed[key] = bytes;
                else Pushed.Remove(key);
            }
        }
        foreach (var key in Pushed.Keys.Where(k => !now.Contains(k)).ToArray())
        {
            GameScreenRowsNative.SetRows(key.Owner, key.Hud, ReadOnlySpan<GameScreenRowsNative.Row>.Empty);
            Pushed.Remove(key);
        }
    }

    /// <summary>The presses kiln-core saw since the last tick, for every mod with action rows: each row's action as its mod.</summary>
    private static void RunPresses(GameScreen screen)
    {
        Entry[] actions;
        lock (Lock) actions = Entries.Where(e => e.Row.OnPress != null).ToArray();
        foreach (var owner in actions.Select(e => UiModCalls.OwnerId(e.Mod)).Distinct())
        {
            if (owner == 0) continue;
            while (GameScreenRowsNative.TakePresses(owner, PressBuffer, out var n) == 0 && n > 0)
            {
                for (var i = 0; i < n; i++)
                {
                    var key = (long)PressBuffer[i].Key;
                    var e = actions.FirstOrDefault(a => a.Seq == key && UiModCalls.OwnerId(a.Mod) == owner);
                    if (e?.Row.OnPress is not { } press) continue;
                    lock (Lock) if (!Entries.Contains(e)) continue;  // removed since the press
                    if (!UiModCalls.Invoke(e.Mod, press, screen, $"Ui.GameScreenRows row '{e.Id}' OnPress")) TakeOff(e, "OnPress");
                }
                if (n < PressBuffer.Length) break;
            }
        }
    }
}
