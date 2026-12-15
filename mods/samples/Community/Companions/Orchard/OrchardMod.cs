// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace Community;

public sealed class OrchardMod : Mod
{
    public override void OnLoad() => Context.Libraries.Provide(Orchard.Api.Quote, Quote);

    // This is a local authority query. Client prices are never inputs.
    private static LibraryAnswer<uint> Quote(uint apples) =>
        apples is >= 1 and <= 100 ? LibraryAnswer<uint>.Accept(3 * apples) : LibraryAnswer<uint>.Reject();
}
