// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>What a late call gets where the member answers a handle (a mod that unloaded registers nothing): nothing to
/// take off.</summary>
internal sealed class NothingHandle : IDisposable
{
    internal static readonly NothingHandle Instance = new();
    public void Dispose() { }
}
