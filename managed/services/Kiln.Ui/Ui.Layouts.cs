// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>What a UI layout holds, in short. Since Kiln 1.0.</summary>
/// <param name="DisplayName">What the player called it. Two layouts never have the same name (upper and lower case count as the same).</param>
/// <param name="Windows">How many windows and screens it places.</param>
/// <param name="HudPieces">How many pieces of the HUD it moves, resizes or hides. The ones it leaves where they belong are not counted.</param>
/// <param name="Hidden">The names of the HUD pieces it hides, in the player's language.</param>
/// <param name="MissingMods">The ids of the mods it names that are not in this game. Their places are kept and count once the mod is there.</param>
/// <param name="MissingPlaces">How many of its windows and HUD pieces belong to those mods.</param>
public sealed record UiLayoutInfo(string DisplayName, int Windows, int HudPieces, IReadOnlyList<string> Hidden,
    IReadOnlyList<string> MissingMods, int MissingPlaces);

/// <summary>What became of a change to the UI layouts. Since Kiln 1.0.</summary>
public enum UiLayoutResult
{
    /// <summary>It is done.</summary>
    Done = 0,
    /// <summary>There is no layout with this name, or nothing to take back.</summary>
    NotFound = 1,
    /// <summary>Nothing changed: a HUD editor is open (a mod's, Kiln's own, or unsaved changes to the player bars).</summary>
    EditorOpen = 2,
    /// <summary>Nothing changed: a server, a game without Kiln's overlay, or code of a mod that has unloaded.</summary>
    Unavailable = 3,
    /// <summary>Another layout has the new name.</summary>
    NameTaken = 4,
    /// <summary>The name is empty.</summary>
    BadName = 5,
}

public static partial class Ui
{
    /// <summary>The player's UI layouts: where windows and the pieces of the HUD sit, how big they are and which HUD pieces are
    /// hidden, each saved under a name (F10 &gt; HUD &gt; Layouts). The same layouts are there in every profile. Any thread; on a
    /// server there are none and every change does nothing. Since Kiln 1.0.</summary>
    /// <remarks>They are the player's own. Change one when the player asked for it, for example with a button of your mod.
    /// docs/kiln/ui.md, "Layouts from a mod".</remarks>
    public static class Layouts
    {
        /// <summary>Whether layouts can be saved and used here: a game client with Kiln's overlay.</summary>
        [ClientOnly, AnyThread]
        public static bool Available => Hud.Available && !GameInputShare.NotAClient;

        /// <summary>The saved layouts, oldest first. A snapshot.</summary>
        [ClientOnly, AnyThread]
        public static IReadOnlyList<UiLayoutInfo> All => Available ? [.. UiLayoutStore.All().Select(UiLayouts.Info)] : [];

        /// <summary>The layout this profile used last, or null. The player may have moved things since.</summary>
        [ClientOnly, AnyThread]
        public static UiLayoutInfo? LastUsed => Available && UiLayouts.Used is { } l ? UiLayouts.Info(l) : null;

        /// <summary>The layout with this name (upper and lower case count as the same), or null.</summary>
        /// <param name="name">What the player called it.</param>
        [ClientOnly, AnyThread]
        public static UiLayoutInfo? Find(string name)
        {
            ArgumentNullException.ThrowIfNull(name);
            return Available && UiLayoutStore.Find(name) is { } l ? UiLayouts.Info(l) : null;
        }

        /// <summary>Saves the present arrangement under a name. A layout with that name is saved over. Changes in an open HUD
        /// editor are not in it until they are applied.</summary>
        /// <param name="name">The name: one line, cut after 40 characters.</param>
        /// <returns>The saved layout, or null when the name is empty or nothing can be saved here.</returns>
        [ClientOnly, AnyThread]
        public static UiLayoutInfo? Save(string name)
        {
            ArgumentNullException.ThrowIfNull(name);
            if (!Available || !UiModCalls.TryOwner("Ui.Layouts.Save", out _)) return null;
            return UiLayouts.Save(name) is { } l ? UiLayouts.Info(l) : null;
        }

        /// <summary>Puts a layout in place, all at once and without a restart. What it does not name stays as it is, and so do
        /// windows their mod fixed in place. <see cref="Undo"/> takes it back.</summary>
        /// <param name="name">The layout's name.</param>
        [ClientOnly, AnyThread]
        public static UiLayoutResult Use(string name)
        {
            ArgumentNullException.ThrowIfNull(name);
            return Available && UiModCalls.TryOwner("Ui.Layouts.Use", out _) ? UiLayouts.Use(name) : UiLayoutResult.Unavailable;
        }

        /// <summary>Whether <see cref="Undo"/> has something to take back in this profile.</summary>
        [ClientOnly, AnyThread]
        public static bool CanUndo => Available && UiLayouts.CanUndo;

        /// <summary>Puts back what was there before the last <see cref="Use"/>, by a mod or by the player. One step.</summary>
        [ClientOnly, AnyThread]
        public static UiLayoutResult Undo() =>
            Available && UiModCalls.TryOwner("Ui.Layouts.Undo", out _) ? UiLayouts.Undo() : UiLayoutResult.Unavailable;

        /// <summary>Gives a layout another name.</summary>
        /// <param name="name">The layout's name now.</param>
        /// <param name="newName">The new one: one line, cut after 40 characters.</param>
        [ClientOnly, AnyThread]
        public static UiLayoutResult Rename(string name, string newName)
        {
            ArgumentNullException.ThrowIfNull(name);
            ArgumentNullException.ThrowIfNull(newName);
            return Available && UiModCalls.TryOwner("Ui.Layouts.Rename", out _) ? UiLayouts.Rename(name, newName) : UiLayoutResult.Unavailable;
        }

        /// <summary>Removes a saved layout. What is on the screen stays where it is.</summary>
        /// <param name="name">The layout's name.</param>
        [ClientOnly, AnyThread]
        public static UiLayoutResult Remove(string name)
        {
            ArgumentNullException.ThrowIfNull(name);
            if (!Available || !UiModCalls.TryOwner("Ui.Layouts.Remove", out _)) return UiLayoutResult.Unavailable;
            return UiLayoutStore.Remove(name) ? UiLayoutResult.Done : UiLayoutResult.NotFound;
        }

        /// <summary>A layout as a short text to share ("KILNUI1:..."). Null when there is no layout with this name, or it holds
        /// more than a code can (4,000 windows and panels).</summary>
        /// <param name="name">The layout's name.</param>
        [ClientOnly, AnyThread]
        public static string? ToCode(string name)
        {
            ArgumentNullException.ThrowIfNull(name);
            return Available && UiLayoutStore.Find(name) is { } l ? UiLayoutCode.Write(l) : null;
        }

        /// <summary>Reads what a layout code holds, without saving or changing anything. The text can come from anybody: it is
        /// checked, and there may be other words around the code.</summary>
        /// <param name="text">The text with the code in it.</param>
        /// <param name="layout">What the layout holds, or null.</param>
        /// <param name="reason">Why there is no layout, as a sentence in the player's language; null when there is one.</param>
        [ClientOnly, AnyThread]
        public static bool TryReadCode(string text, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out UiLayoutInfo? layout,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out string? reason)
        {
            ArgumentNullException.ThrowIfNull(text);
            layout = null;
            reason = null;
            if (!Available)
            {
                reason = KilnText.T("hudlayouts.unavailable");
                return false;
            }
            if (UiLayoutCode.Read(text, out var problem) is { } l)
            {
                layout = UiLayouts.Info(l);
                return true;
            }
            reason = UiLayouts.Words(problem);
            return false;
        }

        /// <summary>Saves the layout of a code as a new one. A name that is taken gets a number: "Raid (2)". Nothing on the screen
        /// changes until it is used.</summary>
        /// <param name="text">The text with the code in it.</param>
        /// <returns>The saved layout with the name it got, or null when the text holds no layout (<see cref="TryReadCode"/> says why).</returns>
        [ClientOnly, AnyThread]
        public static UiLayoutInfo? SaveCode(string text)
        {
            ArgumentNullException.ThrowIfNull(text);
            if (!Available || !UiModCalls.TryOwner("Ui.Layouts.SaveCode", out _)) return null;
            return UiLayoutCode.Read(text, out _) is { } l ? UiLayouts.Info(UiLayoutStore.Add(l)) : null;
        }

        /// <summary>After a layout was put in place, by the player or a mod: that layout, or null when the last one was taken back
        /// (<see cref="Undo"/>). Runs on the thread that did it. Unloading removes your handlers.</summary>
        public static event Action<UiLayoutInfo?>? Applied
        {
            add => UiLayouts.Applied.Add(value);
            remove => UiLayouts.Applied.Remove(value);
        }
    }
}
