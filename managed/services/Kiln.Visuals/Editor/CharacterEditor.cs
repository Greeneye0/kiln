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

    /// <summary>True on a game client when character editor lifecycle hooks are active.</summary>
    [AnyThread, CapabilityGuard(Capability)]
    public static bool Available => CharacterEditorRuntime.IsAvailable();

    /// <summary>True on a game client when mods can add native tabs inside the creator and barber.</summary>
    [AnyThread, CapabilityGuard(NativeTabsCapability)]
    public static bool NativeTabsAvailable => CharacterEditorRuntime.IsNativeTabsAvailable();

    /// <summary>True on a game client when 3D draft preview overrides are active.</summary>
    [AnyThread, CapabilityGuard(PreviewCapability)]
    public static bool PreviewAvailable => CharacterEditorRuntime.IsPreviewAvailable();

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
    /// editor is open, or null when closed.</summary>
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
    /// nothing. The screen brings its own light and camera, so it looks the same in a dark cellar. Since 1.0.</summary>
    /// <remarks>
    /// <para>Kiln asks the game in the next frame that shows the plain HUD, and waits 30 frames at most for another screen
    /// (a dialogue, the chat) to close. The task ends when the game draws the screen, or with the reason it did not:
    /// a refusal is a result, never an exception.</para>
    /// <para>The game itself opens the screen in a fight, on a mount and in the air, and so does Kiln. A mod that wants another
    /// rule asks first (<see cref="Player.IsInCombat"/>). A dead player is refused.</para>
    /// <para><see cref="CharacterEditorOpenedEvent"/> and <see cref="CharacterEditorFinishedEvent"/> come as at the barber, with
    /// the mod's id in <c>OpenedBy</c>. The mod's unload takes back a request the game was not asked yet; a screen that is
    /// open stays the player's to close.</para>
    /// </remarks>
    /// <param name="cancellationToken">Takes the request back, unless the game was asked already: then its answer comes.</param>
    /// <returns>Whether the screen opened, and if not why.</returns>
    /// <exception cref="InvalidOperationException">This is a dedicated server, or the caller is no mod.</exception>
    [ClientOnly, AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static Task<CharacterEditorOpenResult> Open(CancellationToken cancellationToken = default) =>
        CharacterEditorOpening.Open(Assembly.GetCallingAssembly(), cancellationToken);

    /// <summary>Whether the server can ask <paramref name="player"/>'s game for the barber screen: it has Kiln 1.0 or newer and
    /// has joined. Whether it opens is the answer of <see cref="Open(EntityId, CancellationToken)"/>. Since 1.0.</summary>
    /// <param name="player">The player.</param>
    [ServerOnly, TickThreadOnly]
    public static bool CanOpenFor(EntityId player) => CharacterEditorOpenNet.CanOpenFor(player);

    /// <summary>On the server: opens the game's barber screen on <paramref name="player"/>'s game, with no barber near, for
    /// example from a mirror or a chat command. The player's game does what <see cref="Open(CancellationToken)"/> does there and
    /// answers. Since 1.0.</summary>
    /// <remarks>A player without Kiln 1.0 is sent nothing: <see cref="CharacterEditorOpenRefusal.NoKiln"/>. The mod's id is told
    /// to the player's game, whose events name it in <c>OpenedBy</c>. What the player picks is checked by the server as at the
    /// barber.</remarks>
    /// <param name="player">The player who gets the screen.</param>
    /// <param name="cancellationToken">Ends the wait for the answer; a screen already asked for can still open.</param>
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

    /// <summary>Previews a full <see cref="CharacterLook"/> on the creator/barber 3D model without modifying the saved
    /// draft. Pass null to clear the calling mod's editor preview. Clears automatically when the editor closes.</summary>
    [ClientOnly, AnyThread, RequiresCapability(PreviewCapability)]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void SetPreview(CharacterLook? look) => CharacterEditorRuntime.SetPreview(look, Assembly.GetCallingAssembly());

    /// <summary>Previews a body-slot override (<see cref="VisualSlot.Skin"/>, <see cref="VisualSlot.EyeBrows"/>,
    /// <see cref="VisualSlot.Eyes"/>, <see cref="VisualSlot.Hair"/>, or <see cref="VisualSlot.Beard"/>) on the
    /// creator/barber 3D model without modifying the saved draft. Clears automatically when the editor closes.</summary>
    [ClientOnly, AnyThread, RequiresCapability(PreviewCapability)]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void SetPreview(VisualOverride entry) => CharacterEditorRuntime.SetPreview(entry, Assembly.GetCallingAssembly());

    /// <summary>Clears every 3D draft preview override owned by the calling mod.</summary>
    [ClientOnly, AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void ClearPreview() => CharacterEditorRuntime.ClearPreview(Assembly.GetCallingAssembly());

    /// <summary>Updates the open editor's live draft look. Vanilla fields are written directly into the game's live
    /// customization draft so vanilla clients and saves remain valid; non-vanilla fields (such as mod hairstyles or beards)
    /// are staged in Kiln's look overlay and written to the character's carried sidecar on Creator finish, or applied via
    /// <see cref="Appearance.Set"/> on Barber apply when this client hosts the world (on a joined server only the vanilla
    /// fields apply).</summary>
    /// <exception cref="InvalidOperationException">No creator or barber is open, or this is a dedicated server.</exception>
    [ClientOnly, AnyThread, RequiresCapability(Capability)]
    public static void SetDraft(CharacterLook look) => CharacterEditorRuntime.SetDraft(look);
}
