// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

// A test-only transition. Old packages used a capability snapshot. The
// forwarding package can implement the same predicate with the direct query.
// The separate gate lookup has no equivalent in the core API.
public sealed class VoyageRelay : Mod
{
    public override void OnLoad()
    {
        Context.Libraries.Provide(Voyager.Api.Available, Available);
#if !MISSING_SERVICE
        Context.Libraries.Provide(Voyager.Api.Gate, Gate);
#endif
    }

    private static LibraryAnswer<bool> Available(string name) =>
#if FORWARD
        LibraryAnswer<bool>.Accept(Capabilities.Is(name));
#else
        LibraryAnswer<bool>.Accept(Capabilities.Get(name).State == CapabilityState.Available);
#endif

#if !MISSING_SERVICE
    private static LibraryAnswer<uint> Gate(uint destination) => destination == 12
        ? LibraryAnswer<uint>.Accept(3) : LibraryAnswer<uint>.Reject();
#endif
}
