// SPDX-License-Identifier: MIT
using Kiln;

namespace Community;

public sealed class Market : Mod
{
    public override void OnLoad() => Context.Libraries.Provide(Kiln.Contracts.Entries.Api.Seconds,
        static clock => LibraryAnswer<uint>.Accept(clock / 60));
}

// Valid part of the assembly, but not a constructible entry point. The
// presence of a different usable mod in this image cannot stand in for it.
public sealed class Closed : Mod
{
    private Closed() { }
}
