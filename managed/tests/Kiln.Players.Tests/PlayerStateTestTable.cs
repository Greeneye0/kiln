// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln.PlayerTests;

// Both the v1 and gear wrappers cache the table across calls. Clear both before changing
// a fake table's size and before its storage goes away, including on assertion failure.
internal static unsafe class PlayerStateTestTable
{
    private static readonly FieldInfo TableField =
        typeof(PlayerStates).GetField("_table", BindingFlags.NonPublic | BindingFlags.Static)!;
    private static readonly FieldInfo LookedField =
        typeof(PlayerStates).GetField("_looked", BindingFlags.NonPublic | BindingFlags.Static)!;

    internal static void ResetCaches()
    {
        TableField.SetValue(null, Pointer.Box(null, typeof(PlayerStates.Native.Table*)));
        LookedField.SetValue(null, false);
        PlayerGearVisibilityRuntime.ResetForTests();
    }

    // Reporting an unavailable extension can also query the base service.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    internal static int GetStatus(PlayerStates.Native.Status* s)
    {
        if (s == null || s->Size < (uint)sizeof(PlayerStates.Native.Status)) return 1;
        s->Reflection = 1;
        s->Sources = 1;
        return PlayerStates.Native.Ok;
    }
}
