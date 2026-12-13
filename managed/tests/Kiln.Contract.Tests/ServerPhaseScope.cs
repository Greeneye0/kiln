// SPDX-License-Identifier: MIT
using System.Reflection;

namespace Kiln;

// These test assemblies serialize access to Lifecycle. Restoring Booting through the
// property would start another session, even for tests that only changed the phase.
internal sealed class ServerPhaseScope : IDisposable
{
    private const BindingFlags Fields = BindingFlags.Static | BindingFlags.NonPublic;
    private readonly ServerPhase _phase = Lifecycle.Phase;
    private readonly long _session = Lifecycle.ServerSession;

    public void Dispose()
    {
        typeof(Lifecycle).GetField("_serverSession", Fields)!.SetValue(null, _session);
        typeof(Lifecycle).GetField("_phase", Fields)!.SetValue(null, (int)_phase);
    }
}
