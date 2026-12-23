// SPDX-License-Identifier: MIT
// CharacterEditor (0.2.0-dev.33.18, experimental KILNX037): client-side hooks, 3D draft preview, and native tabs/controls
// inside the game's character creator and in-game barber. Wraps kiln.character_editor v1.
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
