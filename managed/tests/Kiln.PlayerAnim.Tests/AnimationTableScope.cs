// SPDX-License-Identifier: MIT
using System.Reflection;
using Kiln.TestKit;

namespace Kiln.PlayerAnimTests;

internal sealed class AnimationTableScope : IDisposable
{
    private static readonly FieldInfo States = typeof(PlayerAnimStates).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
    private readonly object? _previous = States.GetValue(null);
    private readonly KilnHarness _kiln;
    private readonly Dictionary<string, nint> _tables;

    internal AnimationTableScope(KilnHarness kiln, nint table)
    {
        _kiln = kiln;
        var backend = typeof(KilnHarness).Assembly.GetType("Kiln.TestKit.KitBackend")!;
        _tables = (Dictionary<string, nint>)backend.GetField("_tables", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(backend.GetProperty("Instance")!.GetValue(null))!;
        _tables.Add(PlayerAnimNative.Service, table);
    }

    public void Dispose()
    {
        _tables.Remove(PlayerAnimNative.Service);
        States.SetValue(null, _previous);
        // Some tests end while a stop still awaits confirmation. End their layers on a tick
        // without the fake service before the next harness can install its own table.
        _kiln.Step();
    }
}
