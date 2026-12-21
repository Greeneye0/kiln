// SPDX-License-Identifier: MIT
//
// Ui.Menus for KilnMenuEntryTests: inside namespace Kiln.* the name Kiln.Ui is this assembly's Kiln.Ui.Tests namespace, not the
// Ui class (as SfiNoticeMenuShim), so the tests reach it from a namespace outside Kiln, with using Kiln.
using Kiln;

namespace KilnMenuEntryShim
{
    internal static class Menus
    {
        public static void ModVisible(bool visible) => Ui.Menus.KilnEntryVisible = visible;
        public static bool Visible => Ui.Menus.KilnEntryVisible;  // the read (33.23)
        public static void PlayerVisible(bool visible) => Ui.Menus.SetPlayerEntryVisible(visible);
        public static void Attention(bool on) => GameMenuEntries.SafetyAttention(on);
        public static uint NativeFlags(uint asked) => Ui.Menus.KilnEntryNativeFlags(asked);
        public static void Reset() => Ui.Menus.ResetKilnEntryForTests();
    }
}
