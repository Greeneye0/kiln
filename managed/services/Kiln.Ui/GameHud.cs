// SPDX-License-Identifier: MIT
// Ui.GameHints and Ui.GameCompass (0.2.0-dev.32.13): a mod's entries in the game's own key-hint bar and its marks on the
// game's own compass. kiln-core's kiln.ui.gamehud (native/core/abi/services/kiln_ui_gamehud.h) puts the entries into the
// game's bar and reports the compass's layout; this keeps the mods' registrations, picks what shows each UI frame (the
// screen, the mod's condition, the device in use) and draws the compass marks. After Greeneye's MIT mods (GreeneyeDS /
// Greeneye0: Quick Deposit, The Worst Map Mod, Find); docs/kiln/services/game-hud.md.
#pragma warning disable KILNX033 // UiGameLook (scale, art) and UiWidgets.Input (the device in use): Kiln's own experimental surface
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

/// <summary>One entry of a mod in the game's key-hint bar (<see cref="Ui.GameHints"/>): a key cap or controller glyph and a
/// label, drawn by the game like its own entries. Since 0.2.0-dev.32.13.</summary>
public sealed class GameHint
{
    /// <summary>An entry with this label. Set <see cref="Key"/>, <see cref="Pad"/> or <see cref="Binding"/> for its glyph.</summary>
    /// <param name="label">The text beside the glyph, as the game draws its own (literal text, or one per game language).</param>
    public GameHint(UiText label)
    {
        ArgumentNullException.ThrowIfNull(label);
        Label = label;
    }

    /// <summary>The text beside the glyph: literal (not a localization key), one per game language if you like
    /// (<see cref="UiText.Of"/>). 1..128 UTF-8 bytes in every language, no NUL.</summary>
    public UiText Label { get; }

    /// <summary>The keyboard key or mouse button the game draws while the player uses the keyboard and mouse: a key with
    /// Ctrl, Shift or Alt ("Ctrl+G"), or the middle or a side mouse button. <see cref="KeyChord.None"/>: nothing on the
    /// keyboard (the entry is left out there). A key the game has no key cap for shows without one; the wheel cannot
    /// show.</summary>
    public KeyChord Key { get; init; }

    /// <summary>The controller button the game draws while the player uses a controller ("Pad:A", "Pad:LB+X": at most
    /// three held buttons). <see cref="KeyChord.None"/>: nothing on a controller (the entry is left out there).</summary>
    public KeyChord Pad { get; init; }

    /// <summary>A key binding whose key the entry shows, followed as the player rebinds it: its keyboard key goes to the
    /// keyboard half and its controller button to the controller half (<see cref="KeyBinding.KeyboardKey"/>,
    /// <see cref="KeyBinding.PadKey"/>). <see cref="Key"/> and <see cref="Pad"/> win where they are set.</summary>
    public KeyBinding? Binding { get; init; }

    /// <summary>The game's screens the entry shows on (<see cref="GameScreen.Hud"/>); null or empty: every screen with a
    /// hint bar.</summary>
    public IReadOnlyList<HudScreen>? Screens { get; init; }

    /// <summary>Shows the entry only while this answers true (called on the game's UI thread once a UI frame while the
    /// screen matches, as your mod; keep it short). A condition that throws takes the entry off (kiln.log says why).
    /// Null: always.</summary>
    public Func<GameScreen, bool>? When { get; init; }

    /// <summary>Kiln's entries are ordered by this (lower first, then in the order they were set). They come before the
    /// game's own.</summary>
    public int Order { get; init; }

    /// <summary>Also show this hint on the item's card and chest rows while a nonempty inventory slot is
    /// pointed at. The main bar still follows Screens and When. Since 1.0.</summary>
    public bool OnItemCard { get; init; }

    /// <summary>The label in the game's language now; never null.</summary>
    public string DisplayName => Label.ToString();
}

/// <summary>A mark of a mod on the game's own compass (<see cref="Ui.GameCompass"/>). Since 0.2.0-dev.32.13.</summary>
public sealed class GameCompassMark
{
    /// <summary>A mark at this world position.</summary>
    /// <param name="position">Where the mark points to.</param>
    public GameCompassMark(WorldPosition position) => Position = position;

    /// <summary>Where the mark points to: its bearing from the camera's pivot (the character in third person).</summary>
    public WorldPosition Position { get; }

    /// <summary>The mark's colour (the game's star art is tinted with it). Default: Kiln's gold.</summary>
    public Color Color { get; init; } = new(255, 208, 64);

    /// <summary>The mark's shape where <see cref="Image"/> is null. Default <see cref="GameCompassGlyph.Star"/>.</summary>
    public GameCompassGlyph Glyph { get; init; } = GameCompassGlyph.Star;

    /// <summary>A picture of your own instead of <see cref="Glyph"/> (tinted with <see cref="Color"/>).</summary>
    public UiImage? Image { get; init; }

    /// <summary>The mark's size in the game's UI units (a pixel of a 1920x1080 screen; it scales with the game's UI).
    /// 8..96, default 24.</summary>
    public float Size { get; init; } = 24;

    /// <summary>Only within this many metres of the camera's pivot; 0 (the default): at any distance.</summary>
    public float MaxDistance { get; init; }

    /// <summary>What the mark is, for Kiln's tools and logs (not drawn). Null: <see cref="DisplayName"/> says
    /// "Compass mark".</summary>
    public string? Label { get; init; }

    /// <summary><see cref="Label"/>, or "Compass mark"; never null.</summary>
    public string DisplayName => string.IsNullOrEmpty(Label) ? "Compass mark" : Label;
}

/// <summary>A compass mark's shape (<see cref="GameCompassMark.Glyph"/>). Since 0.2.0-dev.32.13.</summary>
public enum GameCompassGlyph
{
    /// <summary>The game's own star art (icons.genericIcons.star5), a drawn star while it loads or where it is missing.</summary>
    Star,
    /// <summary>A diamond.</summary>
    Diamond,
    /// <summary>A dot.</summary>
    Dot,
}

/// <summary>Where a world position sits on the game's compass this frame (<see cref="Ui.GameCompass.TryPlace"/>).
/// Since 0.2.0-dev.32.13.</summary>
/// <param name="Center">The point on the compass in screen pixels.</param>
/// <param name="Bearing">Radians from the view's heading: negative left, positive right.</param>
/// <param name="PixelsPerUnit">Screen pixels per game UI unit this frame (multiply a size in UI units by it).</param>
public readonly record struct GameCompassPlace(Vector2 Center, float Bearing, float PixelsPerUnit);

/// <summary>The answer of <see cref="Ui.GameHints.Set"/> and <see cref="Ui.GameCompass.Set"/>. Since 0.2.0-dev.32.13.</summary>
/// <param name="Ok">The entry or mark is kept (it shows where its conditions hold).</param>
/// <param name="Reason">Why not, in plain words; empty when <paramref name="Ok"/>.</param>
public readonly record struct GameHudResult(bool Ok, string Reason) : IKilnResult
{
    internal static readonly GameHudResult Kept = new(true, "");
    internal static GameHudResult No(string why) => new(false, why);
}

/// <summary>The game's play HUD parts and the hide-only map edge (<see cref="Ui.GameHud"/>). The numbers are
/// kiln-core's part ids. Since 0.2.0-dev.33.1.</summary>
public enum GameHudPart
{
    /// <summary>Health, mana and stamina.</summary>
    Vitals = 0,
    /// <summary>Buffs and food. Sits inside <see cref="Vitals"/>: it moves and scales with it.</summary>
    Buffs = 1,
    /// <summary>The hotbar.</summary>
    Hotbar = 2,
    /// <summary>The compass strip.</summary>
    Compass = 3,
    /// <summary>The shroud timer and meters. Sits inside <see cref="Compass"/>: it moves and scales with it.</summary>
    Shroud = 4,
    /// <summary>The quest tracker.</summary>
    Quests = 5,
    /// <summary>Oxygen and the glider.</summary>
    Oxygen = 6,
    /// <summary>The loot log. Not seen on the current game build.</summary>
    Loot = 7,
    /// <summary>The boss bar.</summary>
    Boss = 8,
    /// <summary>The crosshair. Its rectangle is not in screen space, so it is not offered to layouts.</summary>
    Crosshair = 9,
    /// <summary>The chat.</summary>
    Chat = 10,
    /// <summary>The notifications.</summary>
    Notifications = 11,
    /// <summary>The multitool. Not seen on the current game build.</summary>
    Multitool = 12,
    /// <summary>The floating stamina ring drawn beside the player while sprinting, gliding or climbing. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    StaminaRing = 13,
    /// <summary>The border art around the world on the map. Hide only, without a layout rectangle. Since 1.0.</summary>
    MapEdge = 14,
    /// <summary>The warning below the Shroud timer. Hide only, without a layout rectangle. Since 1.0.</summary>
    ShroudMessage = 15,
}

/// <summary>Options for <see cref="Ui.GameHud.HidePlayDisplay"/>: a disposable hold that hides the game's whole play
/// display (all play HUD parts including the floating stamina ring, prompts, world names and health bars, damage numbers, tips, banners
/// and vignettes) while keeping menus, dialogs, the pause menu, chat and the death screen visible. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
public sealed class PlayDisplayHoldOptions
{
    /// <summary>Maximum time this hold stays active before releasing automatically. Null: no timeout (the hold still
    /// releases on dispose, mod unload, a mod throw, or returning to the main menu). Must be positive when set.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>Also hide Kiln's own play-time overlays (mod HUD lines, <see cref="RenderFrameEvent"/> overlays,
    /// <see cref="Ui.Frame"/> callbacks, non-interactive <see cref="UiWindow"/>s, everyday toasts, native markers and
    /// creature speech bubbles) while playing. Default: <c>false</c>, so a mod's subtitles or skip prompt stay visible
    /// over the hidden game display. Interactive windows, screens, confirmations, safety notices and the Kiln menu
    /// always stay visible.</summary>
    public bool HideKilnOverlay { get; init; }

    /// <summary>Optional short diagnostic label shown in <see cref="Ui.GameHud.PlayDisplay"/> readback (for example,
    /// <c>"intro-cutscene"</c>).</summary>
    public string? Reason { get; init; }
}

/// <summary>One active hold hiding the game's play display (<see cref="Ui.GameHud.PlayDisplay"/>). Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
/// <param name="Owner">Id of the mod holding it (<c>"kiln"</c> for Kiln's own holds).</param>
/// <param name="Until">UTC wall time when this hold's timeout expires, or null when it has no timeout.</param>
/// <param name="HideKilnOverlay">Whether this hold also hides Kiln's own play-time overlays.</param>
/// <param name="Reason">Optional diagnostic label supplied by the holder, or null.</param>
public sealed record PlayDisplayHolder(string Owner, DateTimeOffset? Until, bool HideKilnOverlay, string? Reason)
{
    /// <summary>Short label for logs and diagnostics; never null.</summary>
    public string DisplayName => string.IsNullOrEmpty(Reason) ? Owner : $"{Owner} ({Reason})";
}

/// <summary>Current state of the whole play-display hold (<see cref="Ui.GameHud.PlayDisplay"/>). A detached copy: read
/// the property again to see changes. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
/// <param name="IsHidden">True while at least one live hold is hiding the game's play display.</param>
/// <param name="KilnOverlayHidden">True while at least one live hold also asked for <see cref="PlayDisplayHoldOptions.HideKilnOverlay"/>.</param>
/// <param name="HiddenUntil">UTC wall time when the last hold expires if every active hold has a timeout; null when
/// visible or when any active hold has no timeout.</param>
/// <param name="Holders">The active holds in acquisition order.</param>
public sealed record PlayDisplayState(
    bool IsHidden,
    bool KilnOverlayHidden,
    DateTimeOffset? HiddenUntil,
    IReadOnlyList<PlayDisplayHolder> Holders)
{
    /// <summary>Empty state: nothing is hiding the play display.</summary>
    public static readonly PlayDisplayState Visible = new(false, false, null, []);
}

/// <summary>One of the game's own HUD parts as <see cref="Ui.GameHud.Parts"/> reports it. A detached copy: read the list
/// again to see changes. Since 0.2.0-dev.33.1.</summary>
public sealed class GameHudPartInfo
{
    internal GameHudPartInfo(GameHudPart part, bool seen, bool drawn, UiRect gameRect, UiRect? screenRect, bool hidden)
    {
        Part = part;
        Seen = seen;
        Drawn = drawn;
        GameRect = gameRect;
        ScreenRect = screenRect;
        IsHidden = hidden;
    }

    internal bool Is(bool seen, bool drawn, UiRect gameRect, UiRect? screenRect, bool hidden) =>
        Seen == seen && Drawn == drawn && GameRect == gameRect && ScreenRect == screenRect && IsHidden == hidden;

    /// <summary>Which part.</summary>
    public GameHudPart Part { get; }
    /// <summary>The part's word as the game page and the layout file know it: <c>"vitals"</c>, <c>"hotbar"</c>.</summary>
    public string Name => GameHudPartsPlan.Name(Part);
    /// <summary>The game has opened the part's scope since Kiln hooked the HUD: the part exists on this build and screen.</summary>
    public bool Seen { get; }
    /// <summary>The part was drawn in the latest completed UI frame.</summary>
    public bool Drawn { get; }
    /// <summary>The rectangle the game laid the part out at, in UI units (the game's 1080-high canvas: one unit is a pixel
    /// of a 1920x1080 screen), without Kiln's edits. Empty until the part was drawn once. For a part inside another part
    /// (<see cref="GameHudPart.Buffs"/>, <see cref="GameHudPart.Shroud"/>, <see cref="GameHudPart.Oxygen"/>) the outer
    /// part's move is not in it.</summary>
    public UiRect GameRect { get; }
    /// <summary>The rectangle where the part is placed now, in display pixels, with the player's layout applied (and an
    /// open arrangement's draft): a mod's own panel can sit beside it. The game draws it there while <see cref="Drawn"/> is
    /// true; a hidden part, or one the game is not drawing, keeps the place it would have. For a part inside another part the outer part's move
    /// and scale are in it. Null while Kiln cannot tell: the part was not seen, its rectangle is not in screen space
    /// (<see cref="GameHudPart.Crosshair"/>), or no frame has measured the display yet.</summary>
    public UiRect? ScreenRect { get; }
    /// <summary>The part is hidden on purpose, by the player's layout or by a mod's <see cref="Ui.GameHud.Hide"/>. False
    /// for play HUD parts while an arrangement is open. The map edge keeps its own hide handles.</summary>
    public bool IsHidden { get; }
    /// <summary>The part's name for players, in Kiln's language: "Hotbar", "Quest tracker". Never null or empty.</summary>
    public string DisplayName => GameHudPartsPlan.Title(Part);
}

public static partial class Ui
{
    /// <summary>The game's own HUD parts (the vitals, the hotbar, the compass, ...): read where each one is drawn, and hide
    /// one while your mod needs the space. The player moves, hides and scales the parts in a HUD editor (a mod using
    /// <see cref="Hud.BeginArrangement"/>); the parts appear in <see cref="Hud.Panels"/> as entries with
    /// <see cref="HudPanelSnapshot.GamePart"/> set. Client only; capabilities <c>ui.game_hud_parts</c> and
    /// <c>ui.game_hud_scale</c> (kiln-core's kiln.ui.gamehud). Kiln hooks the game's HUD only while something needs it: a mod
    /// reading <see cref="Parts"/>, an open arrangement, a saved layout of a part in the active profile, or a live
    /// <see cref="Hide"/> handle; a player who uses none of these pays nothing. Seen in a game on one build: a read of
    /// <see cref="Parts"/>, a <see cref="Hide"/> handle, and an arrangement that moved, scaled, hid and saved the parts. A
    /// saved layout as the difference from the game's own place is not yet seen in a game. Since 0.2.0-dev.33.1.</summary>
    [ClientOnly]
    public static class GameHud
    {
        /// <summary>The capability row for moving, hiding and reading the parts: <c>ui.game_hud_parts</c>.</summary>
        public const string Capability = "ui.game_hud_parts";

        /// <summary>The capability row for scaling the parts: <c>ui.game_hud_scale</c>.</summary>
        public const string ScaleCapability = "ui.game_hud_scale";

        /// <summary>The capability row for hiding the whole play display: <c>ui.game_hud_play_hide</c>. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
        public const string PlayDisplayCapability = "ui.game_hud_play_hide";

        /// <summary>The whole play display can be hidden here (capability <c>ui.game_hud_play_hide</c>): a game client
        /// whose PlayStateUi opacity scope Kiln found, with a kiln-core that has play-display hide. A check only: it
        /// installs no hook. <see cref="PlayDisplayUnavailableReason"/> says why not. Any thread. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
        [AnyThread, CapabilityGuard(PlayDisplayCapability)]
        public static bool PlayDisplayAvailable => GameHudPlayHide.Available(out _);

        /// <summary>Why <see cref="PlayDisplayAvailable"/> is false, in plain words; empty when it is true. Any thread.
        /// Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
        [AnyThread]
        public static string PlayDisplayUnavailableReason => GameHudPlayHide.Available(out var why) ? "" : why;

        /// <summary>Current state of the whole play-display hold: whether it is hidden, whether Kiln's own play-time
        /// overlays are hidden too, when the last timed hold expires, and who holds it. A check only: it installs no
        /// hook. Any thread. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
        [AnyThread]
        public static PlayDisplayState PlayDisplay => GameHudPlayHide.Read();

        /// <summary>Hides everything the game draws while playing (all play HUD parts including the floating stamina ring, interaction
        /// prompts, names and health bars over heads, damage numbers, tips, banners and vignettes) until the returned
        /// handle is disposed, its <see cref="PlayDisplayHoldOptions.Timeout"/> expires, your mod unloads or throws an
        /// unhandled exception, or the player returns to the main menu. Multiple mods' holds are reference-counted: the
        /// display stays hidden until the last hold releases. Menus, dialogs, the pause menu, chat being typed and the
        /// death screen always remain visible and reachable. By default Kiln's own overlay stays visible so a mod's
        /// subtitles or skip hint still show; set <see cref="PlayDisplayHoldOptions.HideKilnOverlay"/> to hide Kiln's
        /// play-time overlays too. Any thread. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
        /// <param name="options">Optional timeout, Kiln overlay flag, and diagnostic reason.</param>
        /// <returns>A disposable hold handle owned by your mod.</returns>
        /// <exception cref="ArgumentOutOfRangeException"><see cref="PlayDisplayHoldOptions.Timeout"/> is zero or negative.</exception>
        /// <exception cref="KilnUnavailableException"><see cref="PlayDisplayAvailable"/> is false.</exception>
        /// <remarks>A late call (your mod has unloaded) holds nothing and returns a handle that does nothing.</remarks>
        [AnyThread, RequiresCapability(PlayDisplayCapability)]
        public static IDisposable HidePlayDisplay(PlayDisplayHoldOptions? options = null) =>
            UiModCalls.TryOwner("Ui.GameHud.HidePlayDisplay", out var mod) ? GameHudPlayHide.Hide(mod, options) : UiModCalls.Nothing();

        /// <summary>The parts can be read, moved and hidden here (capability <c>ui.game_hud_parts</c>): a game client whose HUD
        /// scopes Kiln found, with a kiln-core that has the parts. A check only: it does not hook the HUD (reading
        /// <see cref="Parts"/> does), so it can be true while <see cref="Parts"/> is still empty.
        /// <see cref="UnavailableReason"/> says why not. Any thread.</summary>
        [AnyThread, CapabilityGuard(Capability)]
        public static bool PartsAvailable => GameHudParts.Available(out _, wantRead: false);

        /// <summary>The parts can be scaled here too (capability <c>ui.game_hud_scale</c>); when false a layout's scale is
        /// kept but the game draws every part at its own size. Any thread.</summary>
        [AnyThread, CapabilityGuard(ScaleCapability)]
        public static bool ScaleAvailable => GameHudParts.ScaleAvailable;

        /// <summary>Why <see cref="PartsAvailable"/> is false, in plain words; empty when it is true. Any thread.</summary>
        [AnyThread]
        public static string UnavailableReason => GameHudParts.Available(out var why, wantRead: false) ? "" : why;

        /// <summary>A copy of every part, in <see cref="GameHudPart"/> order: where the game laid it out and where it is
        /// drawn now. Empty while <see cref="PartsAvailable"/> is false and until the hooks are in (the next UI frame after
        /// the first read). Reading it keeps the hooks wanted for five seconds; after five seconds without a read it is
        /// empty again until the next UI frame, so read it each time you need it. Any thread.</summary>
        [AnyThread]
        public static IReadOnlyList<GameHudPartInfo> Parts => GameHudParts.Read();

        /// <summary>One part, or false while <see cref="Parts"/> is empty. Any thread; it allocates nothing, so a draw callback
        /// can call it every frame.</summary>
        /// <param name="part">Which part.</param>
        /// <param name="info">Its copy.</param>
        [AnyThread]
        public static bool TryGetPart(GameHudPart part, [NotNullWhen(true)] out GameHudPartInfo? info)
        {
            var parts = GameHudParts.Read();  // in part order, all of them or none: no search, nothing allocated
            info = (uint)part < (uint)parts.Count ? parts[(int)part] : null;
            return info != null;
        }

        /// <summary>Hides the game's <paramref name="part"/> for your mod until you dispose the handle or your mod unloads.
        /// A part is hidden while the player's layout hides it or any mod's handle does, and shown while an arrangement is
        /// open so an editor can select it. The map edge is hide-only and independent of arrangements and
        /// <see cref="HidePlayDisplay"/>. A part inside another
        /// (<see cref="GameHudPart.Buffs"/>, <see cref="GameHudPart.Shroud"/>, <see cref="GameHudPart.Oxygen"/>) goes with its outer
        /// part. The hide takes effect at the next UI frame once the hooks are in. Any thread.</summary>
        /// <param name="part">Which part.</param>
        /// <returns>A handle your mod owns: dispose it to show the part again (when nothing else hides it).</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="part"/> is not one of the parts.</exception>
        /// <exception cref="KilnUnavailableException"><see cref="PartsAvailable"/> is false.</exception>
        /// <remarks>A late call (your mod has unloaded: its own thread, a timer or an await that resumes after the unload) hides nothing and
        /// returns a handle that does nothing. Since 1.0.</remarks>
        [AnyThread, RequiresCapability(Capability)]
        public static IDisposable Hide(GameHudPart part) =>
            UiModCalls.TryCaller("Ui.GameHud.Hide", out var mod) ? GameHudParts.Hide(mod, part) : UiModCalls.Nothing();
    }

    /// <summary>A mod's entries in the game's own key-hint bar, the row of key caps and controller glyphs at the bottom of
    /// the game's menu screens (the inventory, a chest, a crafting screen): a key cap or glyph and a label, drawn by the game
    /// like its own, the glyph for the device in use. Entries are kept by id, per mod; each UI frame Kiln shows those whose
    /// screens and condition match and that have a binding on the device in use, at most 8, before the game's own, on the
    /// screen's main bar (where a screen draws two, the one with more entries). The entry only shows a key: act on the key
    /// yourself (a <see cref="KeyBinding"/>). Client only; capability <c>ui.game_hints</c> (a client build whose hint bar
    /// Kiln found). Read from the game's code, not yet seen in a running game. Since 0.2.0-dev.32.13.</summary>
    [ClientOnly]
    public static class GameHints
    {
        /// <summary>The capability row: <c>ui.game_hints</c>.</summary>
        public const string Capability = "ui.game_hints";

        /// <summary>Entries shown in one bar at most (every mod together).</summary>
        public const int MaxShown = 8;

        /// <summary>Entries can show here (capability <c>ui.game_hints</c>): a game client whose hint bar Kiln found, with
        /// kiln-core's kiln.ui.gamehud. <see cref="UnavailableReason"/> says why not. Any thread.</summary>
        [AnyThread, CapabilityGuard(Capability)]
        public static bool Available => GameHintsRuntime.Available(out _);

        /// <summary>Why <see cref="Available"/> is false, in plain words; empty when it is true. Any thread.</summary>
        [AnyThread]
        public static string UnavailableReason => GameHintsRuntime.Available(out var why) ? "" : why;

        /// <summary>Adds or replaces your mod's entry <paramref name="id"/>. Refused (not kept, <see cref="GameHudResult.Reason"/>
        /// says why) where entries cannot show (<see cref="Available"/>), and for a label that is empty or over 128 UTF-8
        /// bytes in a language, or an entry with no key, no controller button and no binding. Any thread.</summary>
        /// <param name="id">Your mod's name for the entry (any text; another mod's ids are its own).</param>
        /// <param name="hint">The entry.</param>
        /// <exception cref="ArgumentNullException"><paramref name="id"/> or <paramref name="hint"/> is null.</exception>
        /// <remarks>A late call (your mod has unloaded: its own thread, a timer or an await that resumes after the unload) keeps nothing and is
        /// refused with the reason "the mod has unloaded". Since 1.0.</remarks>
        [AnyThread]
        public static GameHudResult Set(string id, GameHint hint)
        {
            // the documented ArgumentNullException comes first, for a late call too (as before 1.0)
            ArgumentNullException.ThrowIfNull(id);
            ArgumentNullException.ThrowIfNull(hint);
            return UiModCalls.TryCaller("Ui.GameHints.Set", out var mod) ? GameHintsRuntime.Set(mod, id, hint) : GameHudResult.No(UiModCalls.Unloaded);
        }

        /// <summary>Your mod's entry <paramref name="id"/> as <see cref="Set"/> kept it, or null when there is none (never set,
        /// refused, removed, or your mod's entries were cleared). Another mod's entries are not seen. Any thread. Since
        /// 0.2.0-dev.33.23.</summary>
        /// <param name="id">Your mod's name for the entry.</param>
        /// <exception cref="ArgumentNullException"><paramref name="id"/> is null.</exception>
        /// <example><code>
        /// if (Ui.GameHints.Get("dig") is null) Ui.GameHints.Set("dig", new GameHint("Dig") { Key = new KeyChord('G', KeyMods.None) });
        /// </code></example>
        /// <remarks>A late call (your mod has unloaded: its own thread, a timer or an await that resumes after the unload) reads null. Since
        /// 1.0.</remarks>
        [AnyThread]
        public static GameHint? Get(string id)
        {
            ArgumentNullException.ThrowIfNull(id);  // documented: first, for a late call too (as before 1.0)
            return UiModCalls.TryOwner("Ui.GameHints.Get", out var mod) ? GameHintsRuntime.Get(mod, id) : null;
        }

        /// <summary>Takes your mod's entry <paramref name="id"/> away; false when there was none. A late call
        /// (your mod has unloaded: its own thread, a timer or an await that resumes after the unload) takes nothing away and answers false
        /// (since 1.0). Any thread.</summary>
        /// <exception cref="ArgumentNullException"><paramref name="id"/> is null.</exception>
        [AnyThread]
        public static bool Remove(string id)
        {
            ArgumentNullException.ThrowIfNull(id);  // documented: first, for a late call too (as before 1.0)
            return UiModCalls.TryOwner("Ui.GameHints.Remove", out var mod) && GameHintsRuntime.Remove(mod, id);
        }

        /// <summary>Takes all of your mod's entries away (unloading the mod does too). A late call
        /// (your mod has unloaded: its own thread, a timer or an await that resumes after the unload) takes nothing away (since 1.0). Any
        /// thread.</summary>
        [AnyThread]
        public static void Clear()
        {
            if (UiModCalls.TryOwner("Ui.GameHints.Clear", out var mod)) GameHintsRuntime.RemoveOwnedBy(mod);
        }
    }

    /// <summary>A mod's marks on the game's own compass, the strip of bearings at the top of the play HUD (Kiln's own compass
    /// strip is another thing: Markers). Kiln draws each mark over the game's compass at its bearing from the camera's pivot,
    /// with the game's star art by default, on the play HUD only (not over the game's menus). Kept by id, per mod. The
    /// compass's place and scale are the game's as measured (they follow the game's UI scale); a game setting that hides the
    /// compass does not hide the marks. Client only; capability <c>ui.game_compass</c>. Read from the game's code, not yet
    /// seen in a running game. Since 0.2.0-dev.32.13.</summary>
    [ClientOnly]
    public static class GameCompass
    {
        /// <summary>The capability row: <c>ui.game_compass</c>.</summary>
        public const string Capability = "ui.game_compass";

        /// <summary>Marks can show here (capability <c>ui.game_compass</c>): a game client whose compass Kiln found, with
        /// kiln-core's kiln.ui.gamehud, Kiln's drawing (kiln.render) and the camera. <see cref="UnavailableReason"/> says
        /// why not. Any thread.</summary>
        [AnyThread, CapabilityGuard(Capability)]
        public static bool Available => GameCompassRuntime.Available(out _);

        /// <summary>Why <see cref="Available"/> is false, in plain words; empty when it is true. Any thread.</summary>
        [AnyThread]
        public static string UnavailableReason => GameCompassRuntime.Available(out var why) ? "" : why;

        /// <summary>Adds or replaces your mod's mark <paramref name="id"/>. Refused (not kept, <see cref="GameHudResult.Reason"/>
        /// says why) where marks cannot show (<see cref="Available"/>), for a size outside 8..96, a negative
        /// <see cref="GameCompassMark.MaxDistance"/>, or a position that is not finite. At most 256 marks per mod. Any
        /// thread.</summary>
        /// <param name="id">Your mod's name for the mark.</param>
        /// <param name="mark">The mark.</param>
        /// <exception cref="ArgumentNullException"><paramref name="id"/> or <paramref name="mark"/> is null.</exception>
        /// <remarks>A late call (your mod has unloaded: its own thread, a timer or an await that resumes after the unload) keeps nothing and is
        /// refused with the reason "the mod has unloaded". Since 1.0.</remarks>
        [AnyThread]
        public static GameHudResult Set(string id, GameCompassMark mark)
        {
            // the documented ArgumentNullException comes first, for a late call too (as before 1.0)
            ArgumentNullException.ThrowIfNull(id);
            ArgumentNullException.ThrowIfNull(mark);
            return UiModCalls.TryCaller("Ui.GameCompass.Set", out var mod) ? GameCompassRuntime.Set(mod, id, mark) : GameHudResult.No(UiModCalls.Unloaded);
        }

        /// <summary>Your mod's mark <paramref name="id"/> as <see cref="Set"/> kept it, or null when there is none (never set,
        /// refused, removed, or your mod's marks were cleared). Another mod's marks are not seen. Any thread. Since
        /// 0.2.0-dev.33.23.</summary>
        /// <param name="id">Your mod's name for the mark.</param>
        /// <exception cref="ArgumentNullException"><paramref name="id"/> is null.</exception>
        /// <remarks>A late call (your mod has unloaded: its own thread, a timer or an await that resumes after the unload) reads null. Since
        /// 1.0.</remarks>
        [AnyThread]
        public static GameCompassMark? Get(string id)
        {
            ArgumentNullException.ThrowIfNull(id);  // documented: first, for a late call too (as before 1.0)
            return UiModCalls.TryOwner("Ui.GameCompass.Get", out var mod) ? GameCompassRuntime.Get(mod, id) : null;
        }

        /// <summary>Takes your mod's mark <paramref name="id"/> away; false when there was none. A late call
        /// (your mod has unloaded: its own thread, a timer or an await that resumes after the unload) takes nothing away and answers false
        /// (since 1.0). Any thread.</summary>
        /// <exception cref="ArgumentNullException"><paramref name="id"/> is null.</exception>
        [AnyThread]
        public static bool Remove(string id)
        {
            ArgumentNullException.ThrowIfNull(id);  // documented: first, for a late call too (as before 1.0)
            return UiModCalls.TryOwner("Ui.GameCompass.Remove", out var mod) && GameCompassRuntime.Remove(mod, id);
        }

        /// <summary>Takes all of your mod's marks away (unloading the mod does too). A late call
        /// (your mod has unloaded: its own thread, a timer or an await that resumes after the unload) takes nothing away (since 1.0). Any
        /// thread.</summary>
        [AnyThread]
        public static void Clear()
        {
            if (UiModCalls.TryOwner("Ui.GameCompass.Clear", out var mod)) GameCompassRuntime.RemoveOwnedBy(mod);
        }

        /// <summary>Where <paramref name="position"/> sits on the game's compass in <paramref name="frame"/>, to draw a mark
        /// of your own there: false while marks cannot show, the camera is not known, or the bearing is past the compass's
        /// ends.</summary>
        /// <param name="frame">The frame being drawn (in your <see cref="RenderFrameEvent"/> handler).</param>
        /// <param name="position">A world position.</param>
        /// <param name="place">Its place on the compass.</param>
        /// <exception cref="ArgumentNullException"><paramref name="frame"/> is null.</exception>
        [AnyThread]
        public static bool TryPlace(RenderFrameEvent frame, WorldPosition position, out GameCompassPlace place)
        {
            ArgumentNullException.ThrowIfNull(frame);
            return GameCompassRuntime.TryPlace(frame, position, out place);
        }
    }
}

/// <summary>kiln-core's kiln.ui.gamehud v1 (kiln_ui_gamehud.h).</summary>
internal static unsafe class GameHudNative
{
    public const string Service = "kiln.ui.gamehud";
    public const uint Version = 1;
    public const uint Hints = 1, Compass = 2, Parts = 4, PartScale = 8, PlayHide = 16;
    public const uint PartHidden = 1, PartOutline = 2;
    public const uint PartSeen = 1, PartDrawn = 2, PartEdited = 4;
    public const int PlayPartCount = (int)GameHudPart.StaminaRing + 1;
    public const int PartCount = (int)GameHudPart.ShroudMessage + 1;
    public const int LabelBytes = 128;
    public const string NoService = "kiln.ui.gamehud is not here (a dedicated server, or a kiln-core older than 0.2.0-dev.32.13)";
    public const string NoParts = "kiln.ui.gamehud has no HUD parts (a kiln-core older than 0.2.0-dev.33.1)";
    public const string NoPlayHide = "kiln.ui.gamehud has no play-display hide (a kiln-core older than mod API 0.2.80)";

    [StructLayout(LayoutKind.Sequential)]
    internal struct Hint
    {
        public uint Key, KeyMods, Pad, PadMods, LabelLen, Reserved;
        public fixed byte Label[LabelBytes];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct State
    {
        public uint Size, Ready, Hints, Reserved;
        public ulong Bars;
        public float CompassY, CompassUnitsPerRadian, CompassHalfSpan;
        public uint Reserved2;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<uint, State*, int> Prepare;
        public delegate* unmanaged[Cdecl]<Hint*, uint, int> SetHints;
    }

    /// <summary>One HUD part as <c>parts</c> reports it (KilnUiGameHudPart, 48 bytes). X, Y, W, H are UI units.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct Part
    {
        public uint Size, Id, Flags, Reserved;
        public float X, Y, W, H;
        public nint NamePtr;
        public nuint NameLen;
    }

    /// <summary>One edit of <c>set_part_edits</c> (KilnUiGameHudPartEdit, 24 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct PartEdit
    {
        public uint Id, Flags;
        public float Dx, Dy, Scale;
        public uint Reserved;
    }

    /// <summary>The 40-byte table: the 24-byte prefix, then the HUD parts' two calls (header.size says whether they are there).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct PartsTable
    {
        public Table Base;
        public delegate* unmanaged[Cdecl]<Part*, uint, uint*, float*, float*, int> Parts;
        public delegate* unmanaged[Cdecl]<PartEdit*, uint, int> SetPartEdits;
    }

    /// <summary>The 56-byte table: the 40-byte prefix, then set_play_hidden and play_hidden (since mod API 0.2.80, 0.2.0-dev.33.37).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct PlayHideTable
    {
        public PartsTable Base;
        public delegate* unmanaged[Cdecl]<byte, byte, int> SetPlayHidden;
        public delegate* unmanaged[Cdecl]<byte*, byte*, int> PlayHidden;
    }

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
                if (t != null && t->Header.Size >= sizeof(Table) && t->Prepare != null && t->SetHints != null) _t = t;
            }
            return _t;
        }
    }

    /// <summary>The 40-byte table, or null where kiln-core's table is the older 24-byte one (hints and compass only): the HUD
    /// parts then report themselves unavailable and everything built on them stays inert.</summary>
    internal static PartsTable* P
    {
        get
        {
            var t = T;
            if (t == null || t->Header.Size < (uint)sizeof(PartsTable)) return null;
            var p = (PartsTable*)t;
            return p->Parts != null && p->SetPartEdits != null ? p : null;
        }
    }

    /// <summary>The 56-byte table, or null where kiln-core's table is older than mod API 0.2.80 (no play-display hide).</summary>
    internal static PlayHideTable* H
    {
        get
        {
            var t = T;
            if (t == null || t->Header.Size < (uint)sizeof(PlayHideTable)) return null;
            var h = (PlayHideTable*)t;
            return h->SetPlayHidden != null && h->PlayHidden != null ? h : null;
        }
    }

    /// <summary>Forget the table (tests that hand the binding a fake one).</summary>
    internal static void ResetForTests()
    {
        _t = null;
        Volatile.Write(ref _tried, 0);
    }

    /// <summary>prepare(kinds): installs what they need once; the state now (default when the table is missing or refused).</summary>
    internal static State Prepare(uint kinds)
    {
        var s = new State { Size = (uint)sizeof(State) };
        var t = T;
        if (t == null || t->Prepare(kinds, &s) != 0) return default;
        return s;
    }

    internal static bool SetHints(ReadOnlySpan<Hint> hints)
    {
        var t = T;
        if (t == null) return false;
        fixed (Hint* p = hints) return t->SetHints(p, (uint)hints.Length) == 0;
    }

    internal static void ReportRows()
    {
        if (T == null)
        {
            ServiceCaps.LowerOff(Ui.GameHints.Capability, CapabilityReason.ServiceOlder, NoService);
            ServiceCaps.LowerOff(Ui.GameCompass.Capability, CapabilityReason.ServiceOlder, NoService);
        }
        if (P == null)
        {
            ServiceCaps.LowerOff(Ui.GameHud.Capability, CapabilityReason.ServiceOlder, T == null ? NoService : NoParts);
            ServiceCaps.LowerOff(Ui.GameHud.ScaleCapability, CapabilityReason.ServiceOlder, T == null ? NoService : NoParts);
        }
        if (H == null)
            ServiceCaps.LowerOff(Ui.GameHud.PlayDisplayCapability, CapabilityReason.ServiceOlder, T == null ? NoService : NoPlayHide);
    }
}

/// <summary>The mods' hint entries and what the bar shows each UI frame.</summary>
internal static unsafe class GameHintsRuntime
{
    private sealed class Entry(ModContext? mod, string id, GameHint hint, long seq)
    {
        public readonly ModContext? Mod = mod;
        public readonly string Id = id;
        public readonly GameHint Hint = hint;
        public readonly long Seq = seq;
    }

    private static readonly object Lock = new();
    private static readonly List<Entry> Entries = new();
    private static long _seq;
    private static int _prepared;  // 0 not yet, 1 ready, -1 refused
    private static GameHudNative.Hint[] _pushed = [];
    private static readonly GameHudNative.Hint[] Scratch = new GameHudNative.Hint[Ui.GameHints.MaxShown];

    internal static bool Available(out string why)
    {
        if (GameHudNative.T == null) { why = GameHudNative.NoService; return false; }
        if (Volatile.Read(ref _prepared) < 0) { why = "Kiln could not hook the game's key-hint bar (see kiln.log)"; return false; }
        if (!Capabilities.Is(Ui.GameHints.Capability)) { why = Capabilities.Why(Ui.GameHints.Capability); return false; }
        why = "";
        return true;
    }

    /// <summary>A label's refusal, or null: 1..128 UTF-8 bytes, no NUL, in every language it has.</summary>
    internal static string? LabelProblem(UiText label)
    {
        foreach (var lang in label.Languages)
        {
            var text = label.For(lang);
            var n = Encoding.UTF8.GetByteCount(text);
            if (n == 0) return $"the label is empty ({lang})";
            if (n > GameHudNative.LabelBytes) return $"the label is over {GameHudNative.LabelBytes} UTF-8 bytes ({lang})";
            if (text.Contains('\0')) return $"the label holds a NUL ({lang})";
        }
        return null;
    }

    internal static GameHudResult Set(ModContext? mod, string id, GameHint hint)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(hint);
        UiModCalls.RequireAlive(mod);
        if (!Available(out var why)) return GameHudResult.No(why);
        if (LabelProblem(hint.Label) is { } bad) return GameHudResult.No(bad);
        if (hint.Key == KeyChord.None && hint.Pad == KeyChord.None && hint.Binding == null)
            return GameHudResult.No("the entry has no key, no controller button and no binding");
        if (hint.Key != KeyChord.None && hint.Key.IsPad) return GameHudResult.No("Key is a controller button: set it as Pad");
        if (hint.Pad != KeyChord.None && !hint.Pad.IsPad) return GameHudResult.No("Pad is not a controller button (\"Pad:A\")");
        UiModCalls.Watch(mod);  // unload takes its entries away (UiEngine.Retire -> RemoveOwnedBy)
        lock (Lock)
        {
            UiModCalls.RequireAlive(mod);  // Watch may have already run retirement; serialize this check with removal
            var at = Entries.FindIndex(e => ReferenceEquals(e.Mod, mod) && e.Id == id);
            var entry = new Entry(mod, id, hint, at >= 0 ? Entries[at].Seq : ++_seq);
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

    /// <summary>The entry <paramref name="mod"/> keeps as <paramref name="id"/>, or null.</summary>
    internal static GameHint? Get(ModContext? mod, string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        lock (Lock) return Entries.Find(e => ReferenceEquals(e.Mod, mod) && e.Id == id)?.Hint;
    }

    internal static void RemoveOwnedBy(ModContext? mod)
    {
        lock (Lock) Entries.RemoveAll(e => ReferenceEquals(e.Mod, mod));
    }

    /// <summary>The keyboard half and the controller half an entry shows now (None: nothing there).</summary>
    internal static (KeyChord Key, KeyChord Pad) Halves(GameHint h)
    {
        var key = h.Key;
        var pad = h.Pad;
        if (h.Binding is { Disposed: false } b)
        {
            var keys = b.Keys;  // its keyboard key and its controller button (0.2.0-dev.33.1: one of each)
            if (pad == KeyChord.None) pad = keys.Pad;
            if (key == KeyChord.None) key = keys.Keyboard;
        }
        if (key != KeyChord.None && MouseKeys.IsWheel(key.VirtualKey)) key = KeyChord.None;  // no key cap for a wheel notch
        return (key, pad);
    }

    /// <summary>The entries to show on <paramref name="screen"/> for the device in use, in order, at most MaxShown.
    /// Runs each condition as its mod; a condition that throws takes its entry off.</summary>
    internal static List<(GameHint Hint, KeyChord Key, KeyChord Pad)> Pick(GameScreen screen, bool gamepad)
    {
        Entry[] all;
        lock (Lock) all = Entries.OrderBy(e => e.Hint.Order).ThenBy(e => e.Seq).ToArray();
        var shown = new List<(GameHint, KeyChord, KeyChord)>();
        foreach (var e in all)
        {
            if (shown.Count >= Ui.GameHints.MaxShown) break;
            var h = e.Hint;
            if (h.Screens is { Count: > 0 } screens && !screens.Contains(screen.Hud)) continue;
            var (key, pad) = Halves(h);
            if (gamepad ? pad == KeyChord.None : key == KeyChord.None) continue;
            if (h.When is { } when)
            {
                var show = false;
                if (!UiModCalls.Invoke(e.Mod, s => show = when(s), screen, $"Ui.GameHints entry '{e.Id}' When"))
                {
                    lock (Lock) Entries.Remove(e);
                    continue;
                }
                if (!show) continue;
            }
            shown.Add((h, key, pad));
        }
        return shown;
    }

    internal static GameHudNative.Hint ToNative(GameHint h, KeyChord key, KeyChord pad, string language)
    {
        var n = new GameHudNative.Hint
        {
            Reserved = h.OnItemCard ? 1u : 0u,
            Key = key.VirtualKey, KeyMods = (uint)(key.Mods & (KeyMods.Ctrl | KeyMods.Shift | KeyMods.Alt)),
            Pad = pad.VirtualKey, PadMods = (uint)(pad.Mods & PadKeys.Mods),
        };
        var text = h.Label.For(language);
        var bytes = Encoding.UTF8.GetBytes(text);
        var len = Math.Min(bytes.Length, GameHudNative.LabelBytes);
        while (len > 0 && len < bytes.Length && (bytes[len] & 0xC0) == 0x80) len--;  // whole characters only
        for (var i = 0; i < len; i++) n.Label[i] = bytes[i];
        n.LabelLen = (uint)len;
        return n;
    }

    private static bool Same(ReadOnlySpan<GameHudNative.Hint> a, GameHudNative.Hint[] b) =>
        a.Length == b.Length && MemoryMarshal.AsBytes(a).SequenceEqual(MemoryMarshal.AsBytes(b.AsSpan()));

    /// <summary>Every UI frame on the game's UI thread (Ui.Screens' tick): what the bar shows from the next frame on.</summary>
    internal static void Tick(GameScreen screen)
    {
        bool any;
        lock (Lock) any = Entries.Count > 0;
        if (!any && _pushed.Length == 0) return;
        if (_prepared == 0)
        {
            var s = GameHudNative.Prepare(GameHudNative.Hints);
            Volatile.Write(ref _prepared, (s.Ready & GameHudNative.Hints) != 0 ? 1 : -1);
        }
        if (_prepared < 0) return;
        var count = 0;
        if (any)
        {
            var gamepad = UiWidgets.Input.Device == UiInputDevice.Gamepad;
            var language = GameLanguage.KeyOf(screen.LanguageId);
            bool? pointed = null;
            foreach (var (h, key, pad) in Pick(screen, gamepad))
            {
                var entry = ToNative(h, key, pad, language);
                if (h.OnItemCard)
                {
                    pointed ??= UiInventoryBridge.PointerScreen(screen) && Ui.Inventory.Pointed is { Item.Value: > 0 };
                    if (!pointed.Value) entry.Reserved = 0;
                }
                Scratch[count++] = entry;
            }
        }
        var now = Scratch.AsSpan(0, count);
        if (Same(now, _pushed)) return;
        if (GameHudNative.SetHints(now)) _pushed = now.ToArray();
    }
}

/// <summary>The mods' compass marks, drawn over the game's compass on the play HUD.</summary>
internal static unsafe class GameCompassRuntime
{
    private const int MaxPerMod = 256;
    private const string StarArt = "icons.genericIcons.star5";  // the game's star (Find draws it on the compass)

    private sealed record Mark(ModContext? Mod, string Id, GameCompassMark Value);

    private static readonly object Lock = new();
    private static Mark[] _marks = [];
    private static int _subscribed;
    private static int _layoutState;  // 0 not asked, 1 known, -1 not available
    private static (float Y, float UnitsPerRadian, float HalfSpan) _layout;

    internal static bool Available(out string why)
    {
        if (GameHudNative.T == null) { why = GameHudNative.NoService; return false; }
        if (Volatile.Read(ref _layoutState) < 0) { why = "kiln-core did not report the game compass's layout (see kiln.log)"; return false; }
        if (!Capabilities.Is(Ui.GameCompass.Capability)) { why = Capabilities.Why(Ui.GameCompass.Capability); return false; }
        if (!RenderNative.Available) { why = "kiln.render (Kiln's drawing) is not here"; return false; }
        if (!Capabilities.Is("render.camera")) { why = $"the camera is not known: {Capabilities.Why("render.camera")}"; return false; }
        why = "";
        return true;
    }

    internal static GameHudResult Set(ModContext? mod, string id, GameCompassMark mark)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(mark);
        UiModCalls.RequireAlive(mod);
        if (!Available(out var why)) return GameHudResult.No(why);
        if (!(mark.Size is >= 8 and <= 96)) return GameHudResult.No("Size is outside 8..96 UI units");
        if (!(mark.MaxDistance >= 0) || float.IsInfinity(mark.MaxDistance)) return GameHudResult.No("MaxDistance is negative or not finite");
        var p = mark.Position;
        if (!double.IsFinite(p.X) || !double.IsFinite(p.Y) || !double.IsFinite(p.Z)) return GameHudResult.No("the position is not finite");
        UiModCalls.Watch(mod);  // unload takes its marks away (UiEngine.Retire -> RemoveOwnedBy)
        lock (Lock)
        {
            UiModCalls.RequireAlive(mod);  // retirement either ran already or removes this mark after the lock
            var at = Array.FindIndex(_marks, m => ReferenceEquals(m.Mod, mod) && m.Id == id);
            if (at < 0 && _marks.Count(m => ReferenceEquals(m.Mod, mod)) >= MaxPerMod)
                return GameHudResult.No($"the mod has {MaxPerMod} marks already");
            var next = (Mark[])_marks.Clone();
            if (at >= 0) next[at] = new Mark(mod, id, mark);
            else next = [.. next, new Mark(mod, id, mark)];
            _marks = next;
        }
        Subscribe();
        return GameHudResult.Kept;
    }

    internal static bool Remove(ModContext? mod, string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        lock (Lock)
        {
            var next = _marks.Where(m => !(ReferenceEquals(m.Mod, mod) && m.Id == id)).ToArray();
            var removed = next.Length != _marks.Length;
            _marks = next;
            return removed;
        }
    }

    internal static void RemoveOwnedBy(ModContext? mod)
    {
        lock (Lock) _marks = _marks.Where(m => !ReferenceEquals(m.Mod, mod)).ToArray();
    }

    /// <summary>The mark <paramref name="mod"/> keeps as <paramref name="id"/>, or null.</summary>
    internal static GameCompassMark? Get(ModContext? mod, string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        lock (Lock) return Array.Find(_marks, m => ReferenceEquals(m.Mod, mod) && m.Id == id)?.Value;
    }

    private static void Subscribe()
    {
        if (Interlocked.Exchange(ref _subscribed, 1) != 0) return;
        // This draws every mod's marks: it belongs to Kiln, not the first mod that called Set.
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try { Events.On<RenderFrameEvent>(Draw); }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException)
        {
            UiEngine.Log(LogLevel.Info, $"Ui.GameCompass: no marks on this side: {e.Message}");
        }
        finally { ModContext.CurrentMod = outer; }
    }

    private static bool Layout(out (float Y, float UnitsPerRadian, float HalfSpan) layout)
    {
        if (Volatile.Read(ref _layoutState) == 0)
        {
            var s = GameHudNative.Prepare(GameHudNative.Compass);
            if ((s.Ready & GameHudNative.Compass) != 0 && s.CompassY > 0 && s.CompassUnitsPerRadian > 0 && s.CompassHalfSpan > 0)
            {
                _layout = (s.CompassY, s.CompassUnitsPerRadian, s.CompassHalfSpan);
                Volatile.Write(ref _layoutState, 1);
            }
            else Volatile.Write(ref _layoutState, -1);
        }
        layout = _layout;
        return Volatile.Read(ref _layoutState) > 0;
    }

    /// <summary>The bearing of <paramref name="to"/> from <paramref name="from"/> relative to <paramref name="headingDegrees"/>,
    /// in (-pi, pi]: negative left, positive right (0 north +z, east +x on the right, as RenderCamera.Heading).</summary>
    internal static double RelativeBearing(WorldPosition from, WorldPosition to, double headingDegrees)
    {
        var bearing = Math.Atan2(to.X - from.X, to.Z - from.Z);
        var rel = bearing - headingDegrees * Math.PI / 180;
        rel = Math.IEEERemainder(rel, 2 * Math.PI);
        return rel <= -Math.PI ? rel + 2 * Math.PI : rel;
    }

    /// <summary>Screen pixels per game UI unit: the game's own where Kiln reads it, else min(width / 1920, height / 1080).</summary>
    internal static float PixelsPerUnit(float width, float height, UiScaleInfo scale) =>
        scale.FromGame && scale.PixelsPerUnit > 0 ? scale.PixelsPerUnit : Math.Min(width / 1920f, height / 1080f);

    internal static bool Place(float width, float height, float ppu, (float Y, float UnitsPerRadian, float HalfSpan) layout,
        double rel, out GameCompassPlace place)
    {
        place = default;
        if (!(Math.Abs(rel) <= layout.HalfSpan) || !(ppu > 0)) return false;
        place = new GameCompassPlace(new Vector2(width / 2 + (float)rel * layout.UnitsPerRadian * ppu, layout.Y * ppu), (float)rel, ppu);
        return true;
    }

    internal static bool TryPlace(RenderFrameEvent frame, WorldPosition position, out GameCompassPlace place)
    {
        place = default;
        var cam = frame.Camera;
        if (!Available(out _) || !cam.Valid || !Layout(out var layout)) return false;
        var ppu = PixelsPerUnit(frame.Width, frame.Height, UiGameLook.Scale);
        return Place(frame.Width, frame.Height, ppu, layout, RelativeBearing(cam.Pivot, position, cam.Heading), out place);
    }

    private static void Draw(RenderFrameEvent ev)
    {
        var marks = Volatile.Read(ref _marks);
        if (marks.Length == 0 || !ev.PlayHudShown) return;
        var cam = ev.Camera;
        if (!cam.Valid || !Layout(out var layout)) return;
        var ppu = PixelsPerUnit(ev.Width, ev.Height, UiGameLook.Scale);
        var pivot = cam.Pivot;
        var heading = cam.Heading;
        UiImage? star = null;
        var starAsked = false;
        foreach (var m in marks)
        {
            var v = m.Value;
            if (v.MaxDistance > 0 && pivot.DistanceTo(v.Position) > v.MaxDistance) continue;
            if (!Place(ev.Width, ev.Height, ppu, layout, RelativeBearing(pivot, v.Position, heading), out var at)) continue;
            var half = v.Size * ppu / 2;
            var image = v.Image;
            if (image == null && v.Glyph == GameCompassGlyph.Star)
            {
                if (!starAsked) { star = UiGameLook.ArtAt(StarArt)?.Image; starAsked = true; }
                image = star;
            }
            if (image != null)
            {
                ev.PlayHud.ImageCentered(image, at.Center.X, at.Center.Y, half * 2, half * 2, v.Color);
                continue;
            }
            Shape(ev.PlayHud, v.Glyph, at.Center, half, v.Color);
        }
    }

    private static void Shape(RenderDraw d, GameCompassGlyph glyph, Vector2 c, float r, Color color)
    {
        switch (glyph)
        {
            case GameCompassGlyph.Dot:
                d.FillCircle(c.X, c.Y, r * 0.6f, color);
                break;
            case GameCompassGlyph.Diamond:
                Span<Vector2> diamond = [new(c.X, c.Y - r), new(c.X + r * 0.7f, c.Y), new(c.X, c.Y + r), new(c.X - r * 0.7f, c.Y)];
                d.FillPolygon(diamond, color);
                break;
            default:
                // a five-pointed star: the centre fan of its ten corners (FillPolygon wants a convex outline)
                Span<Vector2> star = stackalloc Vector2[10];
                for (var i = 0; i < 10; i++)
                {
                    var a = -Math.PI / 2 + i * Math.PI / 5;
                    var rr = i % 2 == 0 ? r : r * 0.45f;
                    star[i] = new Vector2(c.X + (float)(Math.Cos(a) * rr), c.Y + (float)(Math.Sin(a) * rr));
                }
                for (var i = 0; i < 10; i++) d.FillTriangle(c, star[i], star[(i + 1) % 10], color);
                break;
        }
    }
}
