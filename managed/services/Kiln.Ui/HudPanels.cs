// SPDX-License-Identifier: MIT
namespace Kiln;

public static partial class Hud
{
    /// <summary>Whether this client can arrange panels. False on a dedicated server and when overlay drawing is unavailable.</summary>
    public static bool Available => HudPanels.Available;

    /// <summary>Register a self-drawn HUD panel from live mod code. Any thread. Calling again with the same
    /// case-sensitive id in this load returns the first handle with its original options. An unavailable overlay
    /// returns an inert handle, and so does a late call (your mod has unloaded: its own thread, a timer or an await that resumes after the unload)
    /// (since 1.0; it threw before). Disposal or unloading removes the registration and keeps the player's saved layout.</summary>
    /// <param name="id">A stable local id of up to 256 UTF-16 units, nonblank and without control characters.</param>
    /// <param name="options">The default layout and optional preview. Use the returned handle in
    /// <see cref="RenderFrameEvent"/> or <see cref="Ui.Frame"/> to draw the panel yourself.</param>
    [AnyThread]
    public static HudPanel Panel(string id, HudPanelOptions options) => HudPanels.Register(id, options);

    /// <summary>Whether an editor currently has the exclusive arrangement lease. The lease itself takes no input.</summary>
    public static bool IsArranging => HudPanels.Arranging;

    /// <summary>Detached snapshots of registered panels and measured shared HUD-line boxes, including hidden ones.
    /// Read again to see changes. The list contains no draw callbacks or owner handles.</summary>
    public static IReadOnlyList<HudPanelSnapshot> Panels => HudPanels.Snapshots();

    /// <summary>Start an exclusive layout preview as the calling mod. Returns null on an unavailable client or
    /// while another lease is active. Use your own screen for controls. Apply to save, or dispose on close to
    /// discard changes. Unloading the editor also cancels. A late call (your mod has unloaded: its own thread, a timer or an await that resumes after the unload) begins
    /// nothing and returns null (since 1.0; it threw before).</summary>
    [AnyThread]
    public static HudArrangement? BeginArrangement() => HudPanels.Begin();
}

/// <summary>A panel the registering mod draws itself. Geometry is measured before the render frame event and
/// remains available through <see cref="Ui.Frame"/>. Read the handle only when needed. Registration alone
/// does not subscribe to drawing or capture input.</summary>
[ClientOnly]
public sealed class HudPanel : IDisposable
{
    internal readonly HudPanelKey Key;
    internal readonly string ModName;
    internal readonly ModContext? Owner;
    internal readonly ulong NativeOwner;
    internal readonly object Identity = new();
    internal readonly HudAnchor? Group;
    internal GameHudPart? GamePart;
    internal UiRect GameRect;
    internal GameHudPartsPlan.Result? GameResult;
    internal float UnitPixels;
    internal HudPanelOptions Options;
    internal HudPanelLayout? Saved;
    internal HudPanelGeometry Geometry;
    internal UiViewport Viewport;
    internal ulong Frame;
    internal bool Registered, Showing = true, CanDraw, PreviewDrawn;
    internal HudArrangement? PreviewFor;
    internal bool PreviewDisabled;
    internal int Faults;
    internal RenderBudget? Budget;

    internal HudPanel(HudPanelKey key, string modName, HudPanelOptions options, ModContext? owner = null,
        ulong nativeOwner = 0, HudAnchor? group = null)
    {
        Key = key;
        ModName = modName;
        Options = options;
        Owner = owner;
        NativeOwner = nativeOwner;
        Group = group;
    }

    internal bool Live => Registered && Owner is not { Alive: false } and not { Unloading: true };

    /// <summary>The local registration id.</summary>
    public string Id => Key.Id;
    /// <summary>False for an inert, removed or retired handle.</summary>
    public bool Available { get { lock (HudPanels.Gate) return Live; } }
    /// <summary>Whether the owner has content to show. Default true. Set this false when a conditional panel
    /// disappears so toasts can use its space. This does not change the player's hidden setting.</summary>
    [AnyThread]
    public bool Visible
    {
        get { lock (HudPanels.Gate) return Live && Showing; }
        set { lock (HudPanels.Gate) if (Live) Showing = value; }
    }

    /// <summary>Draw the ordinary panel only when true. Accounts for <see cref="Visible"/>, the player's layout,
    /// the game screen and preview takeover. False before the first valid measurement.</summary>
    public bool IsVisible { get { lock (HudPanels.Gate) return Live && Showing && CanDraw; } }
    /// <summary>An editor is arranging panels. With no preview callback you may draw a sample yourself.</summary>
    public bool IsArranging => Available && Hud.IsArranging;
    /// <summary>The measured rectangle in display pixels, also available to a preview. Empty before measurement.</summary>
    public UiRect Rect { get { lock (HudPanels.Gate) return Live ? Geometry.Rect : default; } }
    /// <summary>Last measured placement in window units, or null before measurement or after removal.</summary>
    public UiPlacement? Placement { get { lock (HudPanels.Gate) return Live && Geometry.Scale > 0 ? Geometry.Placement : null; } }
    /// <summary>Effective display pixels per authored unit including user scaling and fitting. Zero before measurement.</summary>
    public float Scale { get { lock (HudPanels.Gate) return Live ? Geometry.Scale : 0; } }
    /// <summary>Restore this panel's defaults in the active profile and discard its pending edit.</summary>
    [AnyThread]
    public void Reset() => HudPanels.Reset(this);
    /// <summary>Unregister this handle. Its saved placement remains available on a future registration.</summary>
    public void Dispose() => HudPanels.Remove(this);
}

/// <summary>One entry in <see cref="Hud.Panels"/>. Safe to retain. A stale snapshot cannot edit a replacement
/// registered under the same id. Layout changes appear in the measured rectangle on the next frame.</summary>
public sealed class HudPanelSnapshot
{
    internal readonly object Identity;
    internal HudPanelSnapshot(HudPanel panel, HudPanelLayout layout)
    {
        Identity = panel.Identity;
        ModId = panel.Key.Mod;
        ModName = panel.ModName;
        Id = panel.Id;
        Title = string.IsNullOrWhiteSpace(panel.Options.Title) ? Id : panel.Options.Title;
        Rect = panel.Geometry.Rect;
        Placement = panel.Placement;
        Scale = panel.Geometry.Scale;
        Layout = layout;
        Defaults = HudLayout.Default(panel.Options);
        LineGroup = panel.Group;
        GamePart = panel.GamePart;
        Units = LineGroup == null ? panel.Options.Units : null;
        Resizable = panel.Options.Resizable;
        MinScale = panel.Options.MinScale;
        MaxScale = panel.Options.MaxScale;
        IsVisible = panel.IsVisible;
        HasPreview = !panel.PreviewDisabled && panel.Options.Preview != null;
        IsPreview = panel.PreviewFor != null || panel.PreviewDrawn;
    }

    /// <summary>Stable owner id. Shared line groups belong to Kiln.</summary>
    public string ModId { get; }
    /// <summary>The owner's display name.</summary>
    public string ModName { get; }
    /// <summary>Stable local id.</summary>
    public string Id { get; }
    /// <summary>Editor label, falling back to the panel id.</summary>
    public string Title { get; }
    /// <summary>Measured display pixels. Empty if there is no current measurement.</summary>
    public UiRect Rect { get; }
    /// <summary>Last placement in window units, or null if unmeasured.</summary>
    public UiPlacement? Placement { get; }
    /// <summary>Effective display pixels per unit, or zero if unmeasured.</summary>
    public float Scale { get; }
    /// <summary>The current authored layout including pending edits, before fitting to the display.</summary>
    public HudPanelLayout Layout { get; }
    /// <summary>The layout restored by a reset.</summary>
    public HudPanelLayout Defaults { get; }
    /// <summary>Panel units. Null for a shared line box, which uses its active look's units.</summary>
    public HudPanelUnits? Units { get; }
    /// <summary>Whether the editor may change the scale.</summary>
    public bool Resizable { get; }
    /// <summary>Minimum user multiplier.</summary>
    public float MinScale { get; }
    /// <summary>Maximum user multiplier.</summary>
    public float MaxScale { get; }
    /// <summary>Whether the normal renderer should draw the panel this frame.</summary>
    public bool IsVisible { get; }
    /// <summary>Whether a preview callback is available to Kiln.</summary>
    public bool HasPreview { get; }
    /// <summary>Whether Kiln selected a preview instead of ordinary drawing this frame.</summary>
    public bool IsPreview { get; }
    /// <summary>The original anchor of a shared HUD-line box, or null for a self-drawn panel.</summary>
    public HudAnchor? LineGroup { get; }
    /// <summary>The game's own HUD part this entry arranges, or null for a mod's panel and a line box. Kiln draws nothing
    /// for it (<see cref="IsVisible"/> is false, there is no preview): the game does, as kiln-core moves, hides and scales
    /// it. Its <see cref="Layout"/> is the difference from the game's own place, not a screen position: offsets in
    /// 1080-high canvas units from where the game draws the part, the anchor always top left, scale 1 and no offset when
    /// untouched. See <see cref="Ui.GameHud"/>. Since 0.2.0-dev.33.1.</summary>
    public GameHudPart? GamePart { get; }
}

/// <summary>One mod's exclusive layout preview. Edit the snapshots from <see cref="Hud.Panels"/> in your own
/// mod callbacks. Calls return false on stale handles or without the owning mod. Invalid layouts throw
/// <see cref="ArgumentException"/>. Changes take effect on the next frame.</summary>
[ClientOnly]
public sealed class HudArrangement : IDisposable
{
    /// <summary>The mod that holds the lease; null for Kiln's own HUD editor (HudArrange.cs, the HUD page), which is no mod.</summary>
    internal readonly ModContext? Owner;
    internal HudArrangement(ModContext? owner) => Owner = owner;

    /// <summary>Whether the lease is still active.</summary>
    public bool IsActive => HudPanels.Active(this);
    /// <summary>Set the whole layout. The owner's scale limits apply.</summary>
    public bool SetLayout(HudPanelSnapshot panel, HudPanelLayout layout) =>
        HudPanels.Edit(this, panel, (_, _) => layout);
    /// <summary>Move the top left to display pixels, keeping the current anchor. Requires a measured panel. For a game part
    /// (<see cref="HudPanelSnapshot.GamePart"/>) the top left is where the game draws the part: scaled, and for a part inside
    /// another part (buffs, shroud) after the outer part's move and scale.</summary>
    public bool MoveTo(HudPanelSnapshot panel, float x, float y) =>
        HudPanels.Edit(this, panel, (p, l) => p.Geometry.Scale <= 0 ? null
            : p.GamePart != null ? HudPanels.MoveGamePart(p, l, x, y) : HudLayout.MoveTo(p.Options, l, p.Viewport, x, y));
    /// <summary>Set an absolute uniform multiplier. Returns false for a fixed-size panel.</summary>
    public bool Resize(HudPanelSnapshot panel, float scale) =>
        HudPanels.Edit(this, panel, (p, l) => p.Options.Resizable ? l with { Scale = scale } : null);
    /// <summary>Change whether this panel is hidden in ordinary play.</summary>
    public bool SetHidden(HudPanelSnapshot panel, bool hidden) =>
        HudPanels.Edit(this, panel, (_, l) => l with { Hidden = hidden });
    /// <summary>Preview the owner's defaults for one panel.</summary>
    public bool Reset(HudPanelSnapshot panel) => HudPanels.Edit(this, panel, null);
    /// <summary>Preview defaults for all currently registered panels and line boxes.</summary>
    public bool ResetAll() => HudPanels.ResetAll(this);
    /// <summary>Commit pending changes to the active profile and end the lease. File writes are deferred.</summary>
    public bool Apply() => HudPanels.End(this, apply: true);
    /// <summary>Discard pending edits and end the lease.</summary>
    public bool Cancel() => HudPanels.End(this, apply: false);
    /// <summary>Cancel an unfinished lease.</summary>
    public void Dispose() => Cancel();
}
