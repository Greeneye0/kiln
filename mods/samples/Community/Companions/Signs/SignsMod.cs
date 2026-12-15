// SPDX-License-Identifier: MIT
using System.Globalization;
using Kiln;
using Kiln.Contracts;

namespace Community;

public sealed class SignsMod : Mod
{
    public override void OnLoad() => Context.Libraries.Provide(Signs.Api.Amount, Amount);

    private static LibraryAnswer<string> Amount(uint price) =>
        LibraryAnswer<string>.Accept(price.ToString(CultureInfo.InvariantCulture));
}
