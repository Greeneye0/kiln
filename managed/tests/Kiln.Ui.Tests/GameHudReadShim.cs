// SPDX-License-Identifier: MIT
//
// Ui.GameHints.Get and Ui.GameCompass.Get (0.2.0-dev.33.23) for GameHudLifetimeTests: inside namespace Kiln.* the name Kiln.Ui
// is this assembly's Kiln.Ui.Tests namespace, not the Ui class (as KilnMenuEntryShim), so the tests reach them from here.
using Kiln;

namespace GameHudReadShim
{
    internal static class Reads
    {
        public static GameHint? Hint(string id) => Ui.GameHints.Get(id);
        public static GameCompassMark? Mark(string id) => Ui.GameCompass.Get(id);
    }
}
