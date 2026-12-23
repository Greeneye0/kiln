// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;

namespace Kiln;

// Runtime package refusals can precede a UI frame. The host produces diagnostics; Kiln.Ui alone draws them. Kiln.Saves
// says a failed save of mod data the same way (SaveFailures).
internal static class PackageFileNotices
{
    internal static readonly ConcurrentQueue<string> Pending = new();
}
