// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>What a call of a mod that has unloaded answers where a handle is due: disposing it does nothing (1.0 late
/// calls).</summary>
internal sealed class InertHandle : IDisposable
{
    internal static readonly InertHandle Instance = new();
    public void Dispose() { }
}
