// SPDX-License-Identifier: MIT
// A mod's own action buttons on its page in the Kiln menu's Settings (the in-game UI redesign, 0.2.0-dev.32.2; DESIGN.md
// "Settings and actions", plate 17). Settings apply as they change, so a mod's settings page has no Apply button; a mod that
// needs an action beside its settings (relight the lanterns with the light just chosen, rebuild a cache) adds a row of its
// own buttons under them: a caption, a line saying what they do, the buttons (the first in gold when it is the main action),
// and a status line under them. Ui.AddSettingsActions registers it; the row is drawn by Kiln (PageSettings.cs) in the game's
// look and works with the mouse, the keyboard and a controller.
using System.Diagnostics.CodeAnalysis;

#pragma warning disable KILNX033 // this file defines the experimental surface

namespace Kiln;

/// <summary>
/// One button of a mod's action row in Settings (<see cref="UiSettingsActions"/>). Experimental (KILNX033).
/// </summary>
/// <example><c>new UiSettingsAction("Apply to lanterns", Relight) { Kind = UiButtonKind.Primary }</c></example>
[Experimental("KILNX033", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
public sealed class UiSettingsAction
{
    /// <summary>A button with <paramref name="label"/> that runs <paramref name="onClick"/>.</summary>
    /// <param name="label">The button's words ("Apply to lanterns").</param>
    /// <param name="onClick">What the button does. Runs on the render thread inside Kiln's menu, in your mod's context (an
    /// <c>await</c> in it continues on your mod's scheduler); do world changes on the tick thread.</param>
    public UiSettingsAction(string label, Action onClick)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        ArgumentNullException.ThrowIfNull(onClick);
        Label = label;
        OnClick = onClick;
    }

    /// <summary>The button's words.</summary>
    public string Label { get; }

    /// <summary>What the button does (see the constructor).</summary>
    public Action OnClick { get; }

    /// <summary>Which stone: <see cref="UiButtonKind.Primary"/> (gold) for the row's main action, the plain stone
    /// (<see cref="UiButtonKind.Secondary"/>, the default) for the others, a red one for a destructive action.</summary>
    public UiButtonKind Kind { get; init; } = UiButtonKind.Secondary;

    /// <summary>Asked each frame the row is drawn: false shows the button disabled (nothing to restore yet). Null: always
    /// enabled. Render thread; keep it cheap. One that throws is not asked again: the button stays disabled.</summary>
    public Func<bool>? Enabled { get; init; }
}

/// <summary>
/// A mod's row of action buttons under its settings in the Kiln menu (<see cref="Ui.AddSettingsActions"/>; plate 17 of the
/// design): <c>new UiSettingsActions { Description = "Relight the nearby lanterns.", Buttons = [apply, restore] }</c>.
/// Experimental (KILNX033).
/// </summary>
[Experimental("KILNX033", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
public sealed class UiSettingsActions
{
    /// <summary>The row's caption; null: "&lt;mod name&gt; actions".</summary>
    public string? Caption { get; init; }

    /// <summary>One line saying what the buttons do; null: none.</summary>
    public string? Description { get; init; }

    /// <summary>The buttons, left to right. Read once, when the row is added (<see cref="Ui.AddSettingsActions"/>): a later change
    /// to the list does not show; add the row again to change its buttons.</summary>
    public IReadOnlyList<UiSettingsAction> Buttons { get; init; } = [];

    /// <summary>Asked each frame the row is drawn: a short status line under the buttons ("Nearby lanterns · Moon white");
    /// null or empty: none. Render thread; keep it cheap. One that throws is not asked again (the row then says that something
    /// went wrong; your mod's log has the exception).</summary>
    public Func<string?>? Status { get; init; }
}

public static unsafe partial class Ui
{
    /// <summary>
    /// Adds a row of action buttons under <paramref name="modId"/>'s settings in the Kiln menu (Settings, then the mod): for
    /// actions that belong beside the settings, since each setting applies as it changes and the page has no Apply button.
    /// The mod is listed in Settings even with no config. Several rows are drawn in the order they were added. Owned by the
    /// calling mod (off the tick thread: the mod whose code the callbacks are): Dispose removes the row, and so does the mod
    /// unloading. Any thread. A callback that throws is logged once to your mod's log and the row shows that something went
    /// wrong. A late call (your mod has unloaded: its own thread, a timer or an await that resumes after the unload) adds no
    /// row: its handle disposes nothing (since 1.0). Experimental (KILNX033).
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="modId"/> is blank, or <see cref="UiSettingsActions.Buttons"/> is null
    /// or holds a null button.</exception>
    /// <example><code>
    /// Ui.AddSettingsActions("lantern-keeper", new UiSettingsActions
    /// {
    ///     Description = "Relight the nearby lanterns with your chosen light.",
    ///     Buttons = [new("Apply to lanterns", Relight) { Kind = UiButtonKind.Primary }, new("Restore lanterns", Restore)],
    ///     Status = () => $"Nearby lanterns · {Light}",
    /// });
    /// </code></example>
    [ClientOnly]
    [Experimental("KILNX033", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
    public static IDisposable AddSettingsActions(string modId, UiSettingsActions actions)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modId);
        ArgumentNullException.ThrowIfNull(actions);
        // a late call (the calling mod, or the mod whose code the callbacks are, has unloaded): no row, not even Kiln's own
        // no mod on the thread: the callbacks' mod, then the mod whose thread it is
        if (!UiModCalls.TryThreadsMod("Ui.AddSettingsActions", out var owner)) return UiModCalls.Nothing();
        owner ??= SettingsActions.OwnerOf(actions);
        if (owner is null && !UiModCalls.TryCaller("Ui.AddSettingsActions", out owner)) return UiModCalls.Nothing();
        if (UiModCalls.Late("Ui.AddSettingsActions", owner)) return UiModCalls.Nothing();
        return SettingsActions.Add(modId, actions, owner);
    }
}

/// <summary>The action rows mods added (Ui.AddSettingsActions), for the Settings page. Any thread, but for the calls into the
/// mods (Run, Enabled, Status, ErrorOf: the render thread).</summary>
internal static class SettingsActions
{
    /// <summary>A row: its buttons as they were when it was added (the page never reads the mod's list again).</summary>
    internal sealed record Row(string ModId, UiSettingsActions Actions, IReadOnlyList<UiSettingsAction> Buttons, ModContext? Owner, Handle H)
    {
        // render thread: the callbacks that threw (Enabled and Status are never asked again), the ones logged as throwing and as
        // slow (once each), whether the row shows its error line
        internal readonly HashSet<Delegate> Faulted = new(ReferenceEqualityComparer.Instance);
        internal readonly HashSet<Delegate> Logged = new(ReferenceEqualityComparer.Instance);
        internal readonly HashSet<Delegate> Slow = new(ReferenceEqualityComparer.Instance);
        internal bool Failed;
    }

    internal sealed class Handle(Action dispose) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) dispose();
        }
    }

    // a button's action taking longer than this, or Enabled / Status (asked every frame) longer than EverySlowMs, is logged once
    internal const double ClickSlowMs = 50, EverySlowMs = 4;

    private static readonly object Lock = new();
    private static Row[] _rows = [];

    internal static IDisposable Add(string modId, UiSettingsActions actions, ModContext? owner)
    {
        if (actions.Buttons is not { } given) throw new ArgumentException("Buttons is null", nameof(actions));
        var buttons = given.ToArray();
        if (Array.IndexOf(buttons, null) >= 0) throw new ArgumentException("Buttons holds a null button", nameof(actions));
        Handle? h = null;
        h = new Handle(() =>
        {
            lock (Lock) _rows = _rows.Where(r => !ReferenceEquals(r.H, h)).ToArray();
        });
        lock (Lock)
        {
            UiModCalls.RequireAlive(owner);
            _rows = [.. _rows, new Row(modId, actions, buttons, owner, h)];
        }
        if (owner is not null)
        {
            void Retired()
            {
                lock (Lock) _rows = _rows.Where(r => !ReferenceEquals(r.Owner, owner)).ToArray();
            }
            if (!owner.TryOnRetiring(Retired)) Retired();  // its unload ran between RequireAlive and here
        }
        return h;
    }

    /// <summary>The mod whose code the row's callbacks are (the owner of a row added off the tick thread, where the caller is not
    /// known); null when none is a mod's.</summary>
    internal static ModContext? OwnerOf(UiSettingsActions actions)
    {
        foreach (var b in actions.Buttons ?? [])
        {
            if (b?.OnClick is { } click && ModContext.OwnerOf(click) is { } m) return m;
            if (b?.Enabled is { } enabled && ModContext.OwnerOf(enabled) is { } e) return e;
        }
        return actions.Status is { } s ? ModContext.OwnerOf(s) : null;
    }

    /// <summary>Every row, in the order added.</summary>
    internal static IReadOnlyList<Row> All
    {
        get
        {
            lock (Lock) return _rows;
        }
    }

    /// <summary>A mod's rows, in the order added.</summary>
    internal static IReadOnlyList<Row> Of(string modId)
    {
        lock (Lock) return _rows.Where(r => r.ModId == modId).ToArray();
    }

    /// <summary>Runs a button's action as its mod (each press runs it). False when it threw (the first time logged to the mod's
    /// log; the row then shows its error line until an action of it runs through) or its mod is unloading.</summary>
    internal static bool Run(Row row, UiSettingsAction action)
    {
        var ok = Call(row, action.OnClick, static (Delegate d) => ((Action)d)(), $"settings action '{action.Label}' of {row.ModId}", ClickSlowMs);
        if (ok) row.Failed = false;
        return ok;
    }

    /// <summary>A button is enabled now (its Enabled callback, as its mod). A callback that threw once disables it for good and is
    /// not asked again (it would throw, and log, every frame).</summary>
    internal static bool Enabled(Row row, UiSettingsAction action)
    {
        if (action.Enabled is not { } f) return true;
        if (row.Faulted.Contains(f)) return false;
        var on = false;
        return Call(row, f, d => on = ((Func<bool>)d)(), $"settings action '{action.Label}' of {row.ModId}: Enabled", EverySlowMs) && on;
    }

    /// <summary>The row's status line now (its Status callback, as its mod), or null; one that threw is not asked again.</summary>
    internal static string? Status(Row row)
    {
        if (row.Actions.Status is not { } f || row.Faulted.Contains(f)) return null;
        string? text = null;
        return Call(row, f, d => text = ((Func<string?>)d)(), $"settings actions of {row.ModId}: Status", EverySlowMs) ? text : null;
    }

    /// <summary>The row's error line (a callback of it threw), or null.</summary>
    internal static string? ErrorOf(Row row) => row.Failed ? KilnText.T("settingspage.actions_failed") : null;

    // One call into the row's mod, as the mod (UiModCalls.Invoke), caught here so that it is logged once per callback and not
    // every frame; a call slower than slowMs is logged once too (it runs on the render thread). False when it threw or the mod is
    // unloading (nothing ran).
    private static bool Call(Row row, Delegate callback, Action<Delegate> invoke, string what, double slowMs)
    {
        Exception? failed = null;
        var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        var ran = UiModCalls.Invoke(row.Owner, d =>
        {
            try { invoke(d); }
            catch (Exception e) { failed = e; }
        }, callback, what, requireRun: true);
        var ms = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        if (failed is not null)
        {
            row.Faulted.Add(callback);
            row.Failed = true;
            if (row.Logged.Add(callback))
            {
                if (row.Owner is { } m) m.Log.Error(failed, $"{what} threw");
                else UiEngine.Log(LogLevel.Error, $"{what} threw: {failed}");
            }
            return false;
        }
        if (ran && ms > slowMs && row.Slow.Add(callback))
        {
            var text = $"{what} took {ms:0} ms on the render thread (the frame waits for it): do slow work on the tick thread or in a task";
            if (row.Owner is { } m) m.Log.Warn(text);
            else UiEngine.Log(LogLevel.Warn, text);
        }
        return ran;
    }

    internal static void ResetForTests()
    {
        lock (Lock) _rows = [];
    }
}
