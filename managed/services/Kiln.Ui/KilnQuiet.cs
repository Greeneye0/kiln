// SPDX-License-Identifier: MIT
// What Kiln keeps to itself when the player turns off "Show Kiln in the game's menus and notices" (kiln.json
// ui.kilnMenusAndNotices, on by default; Settings > Kiln in the game, Settings > Game & Kiln in the launcher). The line between
// what goes quiet and what always shows is drawn once, here: Kiln goes quiet about being there (its Mods entry, its footer
// line, its What's new window), and never about a problem the player has to act on or needs explained (a mod that did not
// start, a server's refusal, the do-not-save warning, a menu feature a crash turned off, a joined world a mod cannot edit, one key that does two things;
// and in the native parts: a broken install, a game build Kiln has not checked, the crash guard's and the overlay's reasons).
// A notice added later chooses its side in KilnNotice and asks Shown only if it is one that only tells the player something.
namespace Kiln;

/// <summary>Kiln's own notices in the game that Kiln.Ui knows (the native ones, with no entry here, are listed in the file's header
/// and in docs/kiln/ui.md "Making Kiln quiet"). The first three go quiet with the player's switch, the rest never do.</summary>
internal enum KilnNotice
{
    /// <summary>Kiln's own "Mods" entry in the main menu and the pause menu (Ui.Menus; the attention marker is on that entry).</summary>
    MainMenuEntry,
    /// <summary>Kiln's line in the main menu's footer, "Kiln &lt;version&gt; - N Mods Loaded" (MainMenuFooter).</summary>
    FooterLine,
    /// <summary>The "What's new" window after a mod updates (ModChangelogNotice).</summary>
    WhatsNew,
    /// <summary>The toast for mods that did not start, and a package's refusal (ModStartNotice).</summary>
    ModsDidNotStart,
    /// <summary>A server's refusal of this client, and why (RefusalNotice).</summary>
    ServerRefusal,
    /// <summary>The do-not-save warning of a kiln-sfi start: the banner and the line at the bottom of the main menu (SfiSafetyNotice).</summary>
    DoNotSave,
    /// <summary>The pause menu's scrolling was turned off after a crash (GameMenuEntries.StartNotice).</summary>
    MenuScrollOff,
    /// <summary>A ShroudForge mod tried to change the blocks of a joined world (ShroudForgeJoinedNotice).</summary>
    JoinedWorldEdit,
    /// <summary>ShroudForge's key also does something else (SharedKeyNotice).</summary>
    SharedKey,
}

internal static class KilnQuiet
{
    /// <summary>The player turned the switch off.</summary>
    internal static bool Active => !PlayerLook.Current.KilnMenusAndNotices;

    /// <summary>Does the switch quiet this notice (pure: tests)?</summary>
    internal static bool Quiets(KilnNotice notice) => notice is KilnNotice.MainMenuEntry or KilnNotice.FooterLine or KilnNotice.WhatsNew;

    /// <summary>Does Kiln show this notice now: unless the switch is off and it is one the switch quiets.</summary>
    internal static bool Shown(KilnNotice notice) => !(Active && Quiets(notice));
}
