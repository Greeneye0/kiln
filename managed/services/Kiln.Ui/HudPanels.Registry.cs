// SPDX-License-Identifier: MIT
using System.Diagnostics;

namespace Kiln;

internal static partial class HudPanels
{
    // Render and mod threads share handles. This lock guards only in-memory state. Callbacks, owner watch,
    // demand updates and disk operations run outside it. Snapshots carry an identity token, never the handle.
    internal static readonly object Gate = new();
    private static readonly Dictionary<HudPanelKey, HudPanel> Entries = [];
    private static readonly Dictionary<HudPanel, HudPanelLayout?> Changes = [];
    private static readonly Dictionary<ModContext, int> RunningPreviews = new(ReferenceEqualityComparer.Instance);
    private static HudArrangement? _editor;
    private static UiViewport _viewport;
    private static ulong? _frame;
    private static GameScreen _screen = GameScreen.None;

    internal static bool Available
    {
        get
        {
            if (!UiNative.Available || ModsBackend.Current?.Side == ModSide.Server) return false;
            if (!UiEngine.HudReady) UiEngine.EnsureStarted();
            return UiEngine.HudReady && UiNative.DrawingOffReason == null;
        }
    }

    private static ModContext RequireOwner(ModContext? caller)
    {
        if (caller is not { Alive: true, Unloading: false } owner)
            throw new InvalidOperationException("Register HUD panels and editors from live mod code.");
        UiModCalls.Watch(owner);
        return owner;
    }

    internal static HudPanel Register(string id, HudPanelOptions options)
    {
        // a late call registers nothing: the inert handle of an overlay that is not here, where it threw "from live mod code";
        // a retired mod's own call still throws that (RequireOwner)
        if (!UiModCalls.TryCaller("Hud.Panel", out var caller) || !Available) return new(new("", id ?? ""), "", new() { Width = 1, Height = 1 });
        var owner = RequireOwner(caller);
        return Add(new(owner.Info.Id, id), owner.Info.Name, options, owner, 0);
    }

    // Native participant names have their own namespace and cannot supply a managed preview delegate.
    internal static HudPanel RegisterNative(ulong owner, string modId, string modName, string id, HudPanelOptions options)
    {
        if (owner == 0 || !modId.StartsWith("native:", StringComparison.Ordinal) || options.Preview != null)
            throw new ArgumentException("Invalid native HUD owner or preview.");
        return Add(new(modId, id), modName, options, null, owner);
    }

    private static HudPanel Add(HudPanelKey key, string modName, HudPanelOptions options, ModContext? owner, ulong native)
    {
        if (!HudLayouts.ValidId(key.Mod) || !HudLayouts.ValidId(key.Id))
            throw new ArgumentException("A HUD panel needs a nonblank id of at most 256 UTF-16 units without control characters.");
        lock (Gate)
        {
            if (owner is { Alive: false } or { Unloading: true })
                throw new InvalidOperationException("The mod is unloading.");
            if (Entries.TryGetValue(key, out var existing))
            {
                if (existing.Owner == owner && existing.NativeOwner == native) return existing;
                if (existing.Live && native == 0) throw new InvalidOperationException("Another instance owns this panel.");
            }
            HudLayout.Validate(options);
            if (existing != null) RemoveLocked(existing);
            var panel = new HudPanel(key, modName, options, owner, native) { Registered = true };
            if (HudLayouts.Read(key) is { } saved) panel.Saved = HudLayout.Normalize(options, saved);
            Entries.Add(key, panel);
            return panel;
        }
    }

    internal static bool TryReadNative(HudPanel panel, out UiRect rect, out float scale,
        out bool visible, out bool arranging, out ulong frame)
    {
        lock (Gate)
        {
            rect = panel.Geometry.Rect;
            scale = panel.Geometry.Scale;
            visible = panel.IsVisible && !GameHudPlayHide.ShouldHideKilnOverlay(_screen, MenuHost.None);
            arranging = _editor != null;
            frame = panel.Frame;
            return panel.NativeOwner != 0 && panel.Live && scale > 0 && frame == _frame;
        }
    }

    private static void RemoveLocked(HudPanel panel)
    {
        if (!panel.Registered) return;
        panel.Registered = false;
        panel.PreviewFor = null;
        Changes.Remove(panel);
        Entries.Remove(panel.Key);
    }

    internal static void Remove(HudPanel panel)
    {
        lock (Gate) RemoveLocked(panel);
    }

    internal static void Reset(HudPanel panel)
    {
        lock (Gate)
        {
            if (!panel.Live) return;
            HudLayouts.Write(new Dictionary<HudPanelKey, HudPanelLayout?> { [panel.Key] = null });
            panel.Saved = null;
            Changes.Remove(panel);
        }
    }

    // The host can defer retirement for other work. Release the draft now and let the host poll for
    // previews already inside the owner, including one that disposed its own panel. Never wait here.
    internal static string? UnloadStarting(ModContext owner)
    {
        bool closed;
        int running;
        lock (Gate)
        {
            closed = _editor is { Owner: not null } e && e.Owner == owner;
            if (closed) Close();
            running = RunningPreviews.GetValueOrDefault(owner);
        }
        if (closed) UiEngine.Recount();
        return running == 0 ? null : $"{running} HUD preview callback(s) still running (Kiln.Ui)";
    }

    internal static void Retire(ModContext owner)
    {
        lock (Gate)
        {
            foreach (var panel in Entries.Values.Where(p => p.Owner == owner).ToArray()) RemoveLocked(panel);
            if (_editor is { Owner: not null } e && e.Owner == owner) Close();
        }
    }

    // A registration is passive. Its render subscription drives normal frames. Only an open arrangement
    // requests extra frames and it never requests input capture on its own.
    internal static bool Arranging { get { lock (Gate) return _editor != null; } }

    internal static HudArrangement? Begin()
    {
        // a late call begins nothing (null), where it threw "from live mod code"; a retired mod's own call still throws that
        if (!UiModCalls.TryCaller("Hud.BeginArrangement", out var caller) || !Available) return null;
        var owner = RequireOwner(caller);
        HudArrangement lease;
        lock (Gate)
        {
            if (_editor != null || !owner.Alive || owner.Unloading) return null;
            lease = _editor = new(owner);
        }
        UiEngine.Recount();
        GameHudParts.Want();  // an editor arranges the game's own HUD parts too: they need the hooks
        return lease;
    }

    /// <summary>Kiln's own HUD editor's lease (the HUD page and the arrange mode): the same exclusive lease as
    /// <see cref="Begin"/> gives a mod, held by Kiln itself (no mod, so nothing unloads it; the editor's screen ends it).
    /// Null while another editor has it or the HUD cannot be arranged here. Render or window thread.</summary>
    internal static HudArrangement? BeginForKiln()
    {
        if (!Available) return null;
        HudArrangement lease;
        lock (Gate)
        {
            if (_editor != null) return null;
            lease = _editor = new(null);
        }
        UiEngine.Recount();
        GameHudParts.Want();
        return lease;
    }

    /// <summary>The lease is Kiln's own (not a mod's): the HUD page and the arrange mode may start only without one.</summary>
    internal static bool ArrangingByKiln { get { lock (Gate) return _editor is { Owner: null }; } }

    internal static bool Active(HudArrangement lease)
    {
        lock (Gate) return lease == _editor && Live(lease);
    }

    // a mod's lease lives while its mod does; Kiln's own has no mod to end it
    private static bool Live(HudArrangement lease) => lease.Owner is null || lease.Owner is { Alive: true, Unloading: false };

    // a late call edits nothing with its mod's lease (it is not Live then) nor with another's
    private static bool CanEdit(HudArrangement lease) =>
        lease == _editor && (lease.Owner is null ||
                             (Live(lease) && UiModCalls.TryOwner("HudArrangement", out var caller) && ReferenceEquals(lease.Owner, caller)));

    private static HudPanelLayout? Override(HudPanel panel) =>
        Changes.TryGetValue(panel, out var value) ? value : panel.Saved;

    private static HudPanelLayout Layout(HudPanel panel) => Override(panel) ?? HudLayout.Default(panel.Options);

    internal static IReadOnlyList<HudPanelSnapshot> Snapshots()
    {
        lock (Gate)
        {
            if (Entries.Count == 0) return [];
            return Entries.Values.Where(p => p.Live).Select(p => new HudPanelSnapshot(p, Layout(p))).ToArray();
        }
    }

    internal static bool Edit(HudArrangement lease, HudPanelSnapshot snapshot,
        Func<HudPanel, HudPanelLayout, HudPanelLayout?>? change)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (Gate)
        {
            if (!CanEdit(lease) || !Entries.TryGetValue(new(snapshot.ModId, snapshot.Id), out var p) ||
                !p.Live || snapshot.Identity != p.Identity) return false;
            if (change == null) Changes[p] = null;
            else
            {
                // Only the built-in transforms on HudArrangement are accepted here.
                if (change(p, Layout(p)) is not { } next) return false;
                Changes[p] = p.GamePart != null ? GameLayout(p.Options, next) : HudLayout.Normalize(p.Options, next);
            }
            return true;
        }
    }

    internal static bool ResetAll(HudArrangement lease)
    {
        lock (Gate)
        {
            if (!CanEdit(lease)) return false;
            foreach (var p in Entries.Values)
                if (p.Live) Changes[p] = null;
            return true;
        }
    }

    internal static bool End(HudArrangement lease, bool apply)
    {
        lock (Gate)
        {
            if (!CanEdit(lease)) return false;
            if (apply && Changes.Count > 0)
            {
                var edits = Changes.Where(c => c.Key.Live).ToDictionary(c => c.Key.Key, c => c.Value);
                HudLayouts.Write(edits);
                foreach (var (key, layout) in edits) Entries[key].Saved = layout;
            }
            Close();
        }
        UiEngine.Recount();
        return true;
    }

    private static void Close()
    {
        Changes.Clear();
        foreach (var p in Entries.Values) p.PreviewFor = null;
        _editor = null;
    }

    // A native frame subscriber can be the first reader. Share its screen sample with RenderFrameEvent
    // and HUD lines, even if a game menu opens between callbacks. Never query the host under Gate.
    internal static GameScreen PlanFrame(in UiNative.Frame frame)
    {
        lock (Gate)
            if (_frame == frame.Number) return _screen;
        Ui.Screens.TryRead(out var screen);
        lock (Gate)
        {
            if (_frame != frame.Number)
            {
                _screen = screen;
                Plan(new(frame.Width, frame.Height, frame.DpiScale), frame.Number, screen.CoversWorld);
            }
            return _screen;
        }
    }

    internal static void Plan(UiViewport viewport, ulong frame, bool covered)
    {
        lock (Gate)
        {
            if (_frame == frame) return;
            _frame = frame;
            _viewport = viewport;
            PlanGameGeometry(viewport);
            foreach (var p in Entries.Values)
            {
                if (!p.Live) continue;
                p.Frame = frame;
                if (p.GamePart != null)
                {
                    // the game draws it: no ordinary drawing and no preview (PlanGameGeometry measured it)
                    p.PreviewDrawn = false;
                    p.PreviewFor = null;
                    p.CanDraw = false;
                    continue;
                }
                if (p.Group != null)
                {
                    p.CanDraw = false;
                    p.Geometry = default;
                    continue;
                }
                p.PreviewDrawn = false;
                var layout = Layout(p);
                p.Viewport = viewport;
                p.Geometry = HudLayout.Plan(p.Options, layout, viewport);
                p.PreviewFor = p.Geometry.Scale > 0 && !p.PreviewDisabled && p.Options.Preview != null ? _editor : null;
                p.CanDraw = p.Geometry.Scale > 0 && !layout.Hidden && p.PreviewFor == null &&
                            !(covered && p.Options.PlayHudOnly);
            }
        }
    }

    internal static void DrawPreviews(UiDraw ui)
    {
        HudPanel[] pending;
        lock (Gate)
        {
            if (_editor == null) return;
            pending = Entries.Values.Where(p => p.PreviewFor != null).ToArray();
        }
        foreach (var p in pending)
        {
            var owner = p.Owner!;
            lock (Gate)
            {
                if (!p.Live || p.PreviewFor == null || p.PreviewFor != _editor || !Live(_editor)) continue;
                RunningPreviews[owner] = RunningPreviews.GetValueOrDefault(owner) + 1;
            }
            var depth = ui.LookDepth;
            var start = Stopwatch.GetTimestamp();
            bool ok;
            try { ok = UiModCalls.Invoke(owner, p.Options.Preview!, ui, $"HUD preview '{p.Id}'"); }
            finally
            {
                lock (Gate)
                    if (--RunningPreviews[owner] == 0) RunningPreviews.Remove(owner);
                ui.RestoreLooks(depth);
            }
            // The editor can close in a screen callback before the toast pass. Pixels already drawn
            // still occupy this frame even though the lease and its drafts have gone away.
            if (ok) lock (Gate) p.PreviewDrawn = true;
            var why = (p.Budget ??= new RenderBudget()).Record(Stopwatch.GetElapsedTime(start).TotalMilliseconds, Render.HandlerBudgetMs);
            if (!ok && ++p.Faults >= 5) why = "it threw five times";
            if (why == null) continue;
            lock (Gate) p.PreviewDisabled = true;
            UiEngine.Log(LogLevel.Warn, $"HUD preview '{p.Key.Mod}/{p.Id}' disabled: {why}");
        }
    }

    // A shared line box is identified by its original anchor, even after it has been moved. Its look
    // supplies the default rectangle (including the game's margins) and the units for inverse drags.
    private static readonly HudPanelKey[] LineKeys = Enum.GetValues<HudAnchor>()
        .Select(a => new HudPanelKey("@kiln", $"hud-lines-{a}")).ToArray();
    private static int _lines;

    internal static void SyncLines(HudLine[] lines)
    {
        var mask = 0;
        foreach (var line in lines)
            if (!line.Disposed && line.Owner is not { Alive: false } and not { Unloading: true } && Enum.IsDefined(line.Anchor))
                mask |= 1 << (int)line.Anchor;
        lock (Gate)
        {
            var dropped = _lines & ~mask;
            _lines = mask;
            if (dropped == 0) return;
            for (var i = 0; i < LineKeys.Length; i++)
                if ((dropped & (1 << i)) != 0 && Entries.TryGetValue(LineKeys[i], out var panel)) RemoveLocked(panel);
        }
    }

    internal static HudPanelLayout? LineLayout(HudAnchor anchor)
    {
        if (!Enum.IsDefined(anchor)) return null;
        var key = LineKeys[(int)anchor];
        lock (Gate)
        {
            var layout = Entries.TryGetValue(key, out var panel) ? Override(panel) : HudLayouts.Read(key);
            if (layout is not { } l) return null;
            return l with { Scale = Math.Clamp(l.Scale, .5f, 2) };
        }
    }

    internal static void LineDrawn(HudAnchor anchor, HudBox box, bool measuredOnly = false)
    {
        if (!Enum.IsDefined(anchor) || !(box.Scale > 0 && box.BaseScale > 0)) return;
        lock (Gate)
        {
            if (!_viewport.Valid || (_lines & (1 << (int)anchor)) == 0) return;
            var original = box.Original;
            var width = original.Width / box.BaseScale;
            var height = original.Height / box.BaseScale;
            var x = (original.X + (original.Width - _viewport.Width) * ((int)anchor % 3 * .5f)) / box.BaseScale;
            var y = (original.Y + (original.Height - _viewport.Height) * ((int)anchor / 3 * .5f)) / box.BaseScale;
            var key = LineKeys[(int)anchor];
            if (!Entries.TryGetValue(key, out var p) || p.Options.Width != width || p.Options.Height != height ||
                p.Options.OffsetX != x || p.Options.OffsetY != y)
            {
                var options = new HudPanelOptions
                {
                    Title = anchor.ToString(), Width = width, Height = height, Anchor = anchor, OffsetX = x, OffsetY = y,
                };
                if (p == null)
                {
                    p = new(key, "Kiln", options, group: anchor) { Registered = true };
                    if (HudLayouts.Read(key) is { } saved) p.Saved = HudLayout.Normalize(options, saved);
                    Entries.Add(key, p);
                }
                else p.Options = options;
            }
            var r = box.Rect;
            p.Viewport = _viewport with { Scale = box.BaseScale };
            p.Geometry = new(r, UiPlacement.FromPixels(_viewport, r.X, r.Y, r.Width, r.Height), box.Scale);
            p.CanDraw = !measuredOnly && !Layout(p).Hidden;
        }
    }

    internal static IReadOnlyList<UiRect> Boxes(bool includeLines)
    {
        lock (Gate)
        {
            if (Entries.Count == 0) return Array.Empty<UiRect>();
            List<UiRect>? boxes = null;
            foreach (var p in Entries.Values)
            {
                if ((!includeLines && p.Group != null) || !p.Live || !(p.IsVisible || p.PreviewDrawn)) continue;
                var rect = !p.PreviewDrawn && p.Occupied is { } occupied ? occupied : p.Geometry.Rect;
                if (rect.Width > 0 && rect.Height > 0) (boxes ??= new List<UiRect>()).Add(rect);
            }
            return boxes ?? (IReadOnlyList<UiRect>)Array.Empty<UiRect>();
        }
    }
}
