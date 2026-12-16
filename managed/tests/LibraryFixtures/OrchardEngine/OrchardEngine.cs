// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace LibraryFixtures;

// Same contract as Orchard but supplied by the test engine. For offline host and SDK tests only.
public sealed class OrchardEngine : Mod
{
    public override void OnLoad()
    {
        try
        {
            Symbols.LoadShipped();
            var descriptor = new SigDescriptor("orchard/Harvest", SigKind.U32, 4, false, SigInvoke.Tick,
                new SigArg("trees", SigKind.U32, 4));
            var attached = LibraryGameAdapter.Attach(Context.Libraries, Orchard.Api.Harvest, descriptor);
            if (!attached.Ok) throw new InvalidOperationException(attached.Reason);
        }
        catch (KilnUnavailableException error)
        {
            throw new InvalidOperationException($"Cannot register the harvest action for this build. {error.Message}", error);
        }
    }
}
