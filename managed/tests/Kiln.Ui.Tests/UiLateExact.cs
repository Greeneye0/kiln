// SPDX-License-Identifier: MIT
// The exact answers of a late call into a Kiln.Ui member (Kiln 1.0), for the member tests outside UiLateCallTests' table.
// LateCalls.LateCall takes one `refused` for every shape it runs: a test that names the retired instance's kept "the mod is
// unloading" there would also pass that throw from the mod's own thread, where a late call must throw nothing at all.
using Kiln.TestKit;

namespace Kiln;

internal static class UiLateExact
{
    private const string Unloading = "the mod is unloading";

    /// <summary>A member whose retired instance keeps its pre-1.0 refusal: with no mod on the thread under the unloaded mod's
    /// flow (its own thread, a timer, an await) the call throws nothing at all; the retired instance's own call (Kiln running
    /// its code as it unloads), on the tick and on a worker it is on, throws exactly "the mod is unloading" (or
    /// <paramref name="message"/>, the member's own wording of its pre-1.0 refusal). No shape changes
    /// <paramref name="state"/> or subscribes a cleanup on the retired mod.</summary>
    internal static void KeepsItsThrow<T>(ModContext mod, Action action, Func<T> state, string message = Unloading)
    {
        LateCalls.LateCall(mod, action, state, LateCallShapes.NullUnderFlow, refused: static _ => false);
        LateCalls.LateCall(mod, () =>
        {
            try { action(); }
            catch (InvalidOperationException e) when (e.Message == message) { return; }
            throw new InvalidOperationException($"the retired instance's own call did not throw its kept \"{message}\"");
        }, state, LateCallShapes.OnTick | LateCallShapes.DeadOnWorker, refused: static _ => false);
    }

    /// <summary>A member that throws nothing for a late call in any shape (nor did it for the retired instance before 1.0):
    /// no shape throws, changes <paramref name="state"/> or subscribes a cleanup on the retired mod.</summary>
    internal static void ThrowsNothing<T>(ModContext mod, Action action, Func<T> state) =>
        LateCalls.LateCall(mod, action, state, refused: static _ => false);
}
