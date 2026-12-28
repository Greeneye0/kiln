// SPDX-License-Identifier: MIT
// CharacterEditor (0.2.0-dev.33.18, experimental KILNX037): client-side hooks, 3D draft preview, and native tabs/controls
// inside the game's character creator and in-game barber. Wraps kiln.character_editor v2.
// Opening the barber screen (1.0): CharacterEditorOpen.cs, CharacterEditorOpenNet.cs.
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>
/// Hooks, 3D draft preview, and native UI tabs inside the game's character creator and in-game barber (client-only).
/// Since 0.2.0-dev.33.18 (experimental).
/// </summary>
/// <remarks>
/// <para>Lifecycle events (<see cref="CharacterEditorOpenedEvent"/>, <see cref="CharacterEditorFinishedEvent"/>,
/// <see cref="CharacterEditorTabChangedEvent"/>) are raised through <see cref="Events"/> on the client. They do not
/// duplicate <see cref="CharacterLookChangingEvent"/> or <see cref="CharacterLookChangedEvent"/>.</para>
/// <para>Preview overrides set with <see cref="SetPreview(CharacterLook?)"/> or <see cref="SetPreview(VisualOverride)"/>
/// apply only to the editor's 3D preview model, beat body-slot <see cref="Visuals.SetLocalPreview(VisualOverride)"/>,
/// and clear automatically when the creator or barber closes.</para>
/// <para>Tabs registered with <see cref="SetTab"/> appear alongside the game's built-in tabs using the game's own UI
/// widgets and are cleaned up automatically when the owning mod unloads. When no mod registers a tab, the game's UI is
/// untouched.</para>
/// <para>Since 1.0 a mod can open the game's barber screen for a player, with no barber near: a client's mod with
/// <see cref="Open(CancellationToken)"/>, a server's mod with <see cref="Open(EntityId, CancellationToken)"/>. The screen, its
/// rules and every way out of it stay the game's own.</para>
/// </remarks>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public static class CharacterEditor
{
    /// <summary>Capability name for character editor lifecycle hooks and draft editing.</summary>
    public const string Capability = "ui.character_editor";

    /// <summary>Capability name for adding native tabs and controls inside the creator and barber.</summary>
    public const string NativeTabsCapability = "ui.character_editor.native";

    /// <summary>Capability name for 3D draft preview overrides inside the creator and barber.</summary>
    public const string PreviewCapability = "ui.character_editor.preview";

    /// <summary>Capability name for opening the game's barber screen from a mod. Since 1.0.</summary>
    public const string OpenCapability = "ui.character_editor.open";

    /// <summary>Capability name for a body shape on the figure in the game's character previews. Since 1.0.</summary>
    public const string PreviewShapeCapability = "visuals.body_preview";

    /// <summary>Capability name for mods' body parts on the figure in the game's character previews. Since 1.0.</summary>
    public const string PreviewPartsCapability = "visuals.preview_parts";

    /// <summary>Capability name for mods' presets as tiles in the game's own creator and barber. Since 1.0.</summary>
    public const string PresetTilesCapability = "ui.character_editor.presets";

    /// <summary>True on a game client when character editor lifecycle hooks are active.</summary>
    [AnyThread, CapabilityGuard(Capability)]
    public static bool Available => CharacterEditorRuntime.IsAvailable();

    /// <summary>True on a game client when mods can add native tabs inside the creator and barber.</summary>
    [AnyThread, CapabilityGuard(NativeTabsCapability)]
    public static bool NativeTabsAvailable => CharacterEditorRuntime.IsNativeTabsAvailable();

    /// <summary>True on a game client when 3D draft preview overrides are active.</summary>
    [AnyThread, CapabilityGuard(PreviewCapability)]
    public static bool PreviewAvailable => CharacterEditorRuntime.IsPreviewAvailable();

    /// <summary>True on a game client when the game's character previews (the creator, the barber, the inventory and character
    /// pages) draw a body shape: the draft's, the character's own, or a mod's <see cref="SetPreviewShape"/>. Not yet seen in a
    /// running game. Since 1.0.</summary>
    [AnyThread, CapabilityGuard(PreviewShapeCapability)]
    public static bool PreviewShapeAvailable => CharacterEditorRuntime.IsPreviewShapeAvailable();

    /// <summary>True on a game client when the figure in the game's character previews (the creator, the barber, the inventory
    /// and character pages) wears mods' body parts: a look a mod shows with <see cref="SetPreview(CharacterLook)"/>, the draft's,
    /// or what the character wears in the world. Not yet seen in a running game. Since 1.0.</summary>
    [AnyThread, CapabilityGuard(PreviewPartsCapability)]
    public static bool PreviewPartsAvailable => CharacterEditorRuntime.IsPreviewPartsAvailable();

    /// <summary>True on a game client when a mod's preset with <c>CharacterPresetBlock.InCreator</c> gets a tile in the first
    /// tab of the game's creator and barber. Not yet seen in a running game. Since 1.0.</summary>
    [AnyThread, CapabilityGuard(PresetTilesCapability)]
    public static bool PresetTilesAvailable => CharacterEditorRuntime.IsPresetTilesAvailable();

    /// <summary>The mods' presets that have a tile in the game's own list now, in its order, locked ones too. In the main menu
    /// that is the creator's list, in a world the barber's: on a joined server only presets that server has too, and none
    /// where <see cref="KeepsWholeDraft"/> is false. Empty when no preset asks for a tile
    /// (<see cref="CharacterPresetInfo.InCreator"/>), and on a dedicated server. Since 1.0.</summary>
    [AnyThread]
    public static IReadOnlyList<CharacterPresetInfo> PresetTiles => CharacterEditorPresets.Current;

    /// <summary>True while either the main-menu character creator or the in-game barber is open on this client.</summary>
    [AnyThread]
    public static bool IsOpen => CharacterEditorRuntime.IsOpen();

    /// <summary>Which customization screen is open on this client (<see cref="CharacterEditorMode.None"/> when closed).</summary>
    [AnyThread]
    public static CharacterEditorMode CurrentMode => CharacterEditorRuntime.CurrentMode();

    /// <summary>The new character's identity while the main-menu character creator is open, or
    /// <see cref="CharacterKey.None"/> otherwise.</summary>
    [AnyThread]
    public static CharacterKey CurrentCharacter => CharacterEditorRuntime.CurrentCharacter();

    /// <summary>The current draft name while the main-menu character creator is open, or empty otherwise.</summary>
    [AnyThread]
    public static string CurrentName => CharacterEditorRuntime.CurrentName();

    /// <summary>The current draft <see cref="CharacterLook"/> (including any staged non-vanilla look overlay) while an
    /// editor is open, or null when closed. At the barber <see cref="CharacterLook.Shape"/> shows the draft's choice or
    /// the character's last known size. Until that size arrives it shows <see cref="BodyShape.Normal"/>. Since 1.0.</summary>
    [AnyThread]
    public static CharacterLook? CurrentLook => CharacterEditorRuntime.CurrentLook();

    /// <summary>The id of the mod that opened the barber screen that is open on this client, or null: the player opened it at
    /// the barber, or none is open. The same as <see cref="CharacterEditorOpenedEvent.OpenedBy"/>. Since 1.0.</summary>
    [AnyThread]
    public static string? CurrentOpener => CharacterEditorOpening.CurrentOpener();

    /// <summary>True on a game client when <see cref="Open(CancellationToken)"/> can ask the game for its barber screen;
    /// <see cref="OpenUnavailableReason"/> says why not. It does not say that the screen would open now. Since 1.0.</summary>
    [AnyThread]
    public static bool CanOpen => CharacterEditorOpening.CanOpen(out _);

    /// <summary>Why <see cref="CanOpen"/> is false, in words; empty when it is true. Since 1.0.</summary>
    [AnyThread]
    public static string OpenUnavailableReason => CharacterEditorOpening.CanOpen(out var why) ? "" : why;

    /// <summary>Opens the game's barber screen for the player at this game, with no barber near. It is the screen the barber's
    /// dialogue opens: the same styles, unlocks and mod hairstyles, the same ways out, and closing it without a choice changes
    /// nothing. The game uses its own preview camera. Since 1.0.</summary>
    /// <remarks>
    /// <para>Kiln waits for the plain HUD, then for the barber page. Each wait times out only after at least 30 UI frames
    /// and one second. The task returns as soon as the page appears or the request is refused.</para>
    /// <para>Call from any client thread. Kiln allows requests in a fight, on a mount and in the air. Check
    /// <see cref="Player.IsInCombat"/> first to restrict combat use. Kiln refuses a player it sees is dead.</para>
    /// <para><see cref="CharacterEditorOpenedEvent"/>, <see cref="CharacterEditorTabChangedEvent"/> and
    /// <see cref="CharacterEditorFinishedEvent"/> carry the mod's id in <c>OpenedBy</c>. Unloading the mod cancels its
    /// pending task and withdraws any request the game has yet to receive. The player can close an open screen as usual.</para>
    /// </remarks>
    /// <param name="cancellationToken">Takes the request back, unless the game was asked already: then its answer comes.</param>
    /// <returns>Whether the screen opened, and if not why.</returns>
    /// <exception cref="InvalidOperationException">This is a dedicated server, or the caller is no mod.</exception>
    [ClientOnly, AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static Task<CharacterEditorOpenResult> Open(CancellationToken cancellationToken = default) =>
        CharacterEditorOpening.Open(Assembly.GetCallingAssembly(), cancellationToken);

    /// <summary>On the server tick thread, checks whether the player's game can be asked to open the barber screen.
    /// <see cref="Open(EntityId, CancellationToken)"/> gives the result of asking. Since 1.0.</summary>
    /// <param name="player">The player.</param>
    [ServerOnly, TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static bool CanOpenFor(EntityId player) =>
        ModContext.TryReader("CharacterEditor.CanOpenFor", Assembly.GetCallingAssembly(), out _) &&
        CharacterEditorOpenNet.CanOpenFor(player);

    /// <summary>On the server: opens the game's barber screen on <paramref name="player"/>'s game, with no barber near, for
    /// example from a mirror or a chat command. The player's game does what <see cref="Open(CancellationToken)"/> does there and
    /// answers. Since 1.0.</summary>
    /// <remarks>Call on the server tick thread. A player without Kiln 1.0 is sent nothing
    /// (<see cref="CharacterEditorOpenRefusal.NoKiln"/>). The player's events name the mod in <c>OpenedBy</c>.
    /// A remote client reports its own result and can misreport it. Never use that reply to authorize a change.
    /// The server checks the player's choice as at the barber. A hosting player's game is asked in process.</remarks>
    /// <param name="player">The player who gets the screen.</param>
    /// <param name="cancellationToken">After sending to another client, cancellation or unloading ends only the wait.
    /// The screen can still open. A hosting player's own request follows <see cref="Open(CancellationToken)"/>.</param>
    /// <returns>Whether the screen opened, and if not why.</returns>
    /// <exception cref="ArgumentException"><paramref name="player"/> is not a player.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, on a joined client, or the caller is no mod.</exception>
    [ServerOnly, TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static Task<CharacterEditorOpenResult> Open(EntityId player, CancellationToken cancellationToken = default) =>
        CharacterEditorOpenNet.Open(player, Assembly.GetCallingAssembly(), cancellationToken);

    /// <summary>Registers or updates a native customization tab owned by the calling mod. Disposing the returned handle
    /// removes the tab; tabs are also removed automatically when the mod unloads.</summary>
    /// <param name="tab">The tab definition and its rows.</param>
    /// <returns>A handle whose disposal removes this tab registration.</returns>
    [ClientOnly, AnyThread, RequiresCapability(NativeTabsCapability)]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IDisposable SetTab(EditorTab tab) => CharacterEditorRuntime.SetTab(tab, Assembly.GetCallingAssembly());

    /// <summary>Removes the calling mod's tab with the given <paramref name="tabId"/>, if present.</summary>
    [ClientOnly, AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void RemoveTab(string tabId) => CharacterEditorRuntime.RemoveTab(tabId, Assembly.GetCallingAssembly());

    /// <summary>Removes every native tab owned by the calling mod.</summary>
    [ClientOnly, AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void ClearTabs() => CharacterEditorRuntime.ClearTabs(Assembly.GetCallingAssembly());

    /// <summary>Shows a body shape on the figure in the game's character previews without staging it: the creator, the barber,
    /// the inventory and character pages. It is drawn with the next picture, over the draft's shape and the character's own;
    /// of several mods the one that set it last shows. It goes with null, <see cref="ClearPreview"/>, the creator or barber
    /// closing, leaving the inventory pages or the world, and the mod's unload. With no such screen open a new shape is
    /// ignored. To keep a shape, give the draft one with <see cref="SetDraft"/>.
    /// Not yet seen in a running game. Since 1.0.</summary>
    /// <param name="shape">The shape (<see cref="BodyShape.Normal"/>: the game's size), or null to take the mod's back.</param>
    /// <exception cref="KilnUnavailableException"><see cref="PreviewShapeAvailable"/> is false.</exception>
    /// <exception cref="InvalidOperationException">This is a dedicated server, or the caller is no mod.</exception>
    [ClientOnly, AnyThread, RequiresCapability(PreviewShapeCapability)]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void SetPreviewShape(BodyShape? shape) => CharacterEditorShape.Set(shape, Assembly.GetCallingAssembly());

    /// <summary>The shape <see cref="SetPreviewShape"/> shows now, of whichever mod set it last; null: none. Since 1.0.</summary>
    [AnyThread]
    public static BodyShape? PreviewShape => CharacterEditorShape.Current;

    /// <summary>Previews a full <see cref="CharacterLook"/>, its <see cref="CharacterLook.Shape"/> too (since 1.0), on the
    /// creator/barber 3D model without modifying the saved draft. Pass null to clear the calling mod's editor preview. Clears automatically when the editor closes.</summary>
    [ClientOnly, AnyThread, RequiresCapability(PreviewCapability)]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void SetPreview(CharacterLook? look) => CharacterEditorRuntime.SetPreview(look, Assembly.GetCallingAssembly());

    /// <summary>Previews a body-slot override (<see cref="VisualSlot.Skin"/>, <see cref="VisualSlot.EyeBrows"/>,
    /// <see cref="VisualSlot.Eyes"/>, <see cref="VisualSlot.Hair"/>, or <see cref="VisualSlot.Beard"/>) on the
    /// creator/barber 3D model without modifying the saved draft. Clears automatically when the editor closes.</summary>
    [ClientOnly, AnyThread, RequiresCapability(PreviewCapability)]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void SetPreview(VisualOverride entry) => CharacterEditorRuntime.SetPreview(entry, Assembly.GetCallingAssembly());

    /// <summary>True when a finished draft keeps everything <see cref="SetDraft"/> gave it, also what the game has no place for:
    /// the shape, custom parts, a mod's preset, styles and colours. So in the creator, in a world this game hosts, and on a
    /// joined server that has Kiln 1.0; there the server decides, as about any look. False on a joined server without Kiln or
    /// with Kiln 33.x, which keeps only the game's own fields. Any time: with no world it is about the creator. Since 1.0.</summary>
    [AnyThread]
    public static bool KeepsWholeDraft => CharacterEditorRuntime.KeepsWholeDraft();

    /// <summary>Clears every 3D draft preview override owned by the calling mod, its <see cref="SetPreviewShape"/> too.</summary>
    [ClientOnly, AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void ClearPreview() => CharacterEditorRuntime.ClearPreview(Assembly.GetCallingAssembly());

    /// <summary>Updates the open editor's live draft look. Vanilla fields are written directly into the game's live
    /// customization draft so vanilla clients and saves remain valid; non-vanilla fields (such as mod hairstyles or beards)
    /// are staged in Kiln's look overlay and written to the character's carried sidecar on Creator finish, or become one
    /// <see cref="LookChangeSource.Barber"/> change together with the player's own picks when the barber is applied: in a world
    /// this game hosts, and since 1.0 on a joined server with Kiln 1.0. On any other joined server only the vanilla fields
    /// apply (<see cref="KeepsWholeDraft"/>). The preview's figure takes the draft's <see cref="CharacterLook.Shape"/> at once
    /// (since 1.0).</summary>
    /// <remarks>At the barber a draft changes the shape only when the mod set one on the look, also the game's
    /// (<see cref="BodyShape.Normal"/>).</remarks>
    /// <exception cref="InvalidOperationException">No creator or barber is open, or this is a dedicated server.</exception>
    [ClientOnly, AnyThread, RequiresCapability(Capability)]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void SetDraft(CharacterLook look) => CharacterEditorRuntime.SetDraft(look, Assembly.GetCallingAssembly());
}
