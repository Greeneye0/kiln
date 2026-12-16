// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace LibraryFixtures;

// Same contract as Orchard but supplied by the test engine. This package is only built by the host tests.
public sealed class OrchardEngine : Mod
{
    public override void OnLoad()
    {
        Symbols.LoadShipped();
        var descriptor = new SigDescriptor("orchard/Harvest", SigKind.U32, 4, false, SigInvoke.Tick,
            new SigArg("trees", SigKind.U32, 4));
        var attached = LibraryGameAdapter.Attach(Context.Libraries, Orchard.Api.Harvest, descriptor);
        if (!attached.Ok) throw new InvalidOperationException(attached.Reason);
    }
}
