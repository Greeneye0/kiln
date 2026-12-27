// SPDX-License-Identifier: MIT
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

namespace Known;

public sealed record Item(string Name, int Count);

public static class Step
{
    public static string Where([CallerFilePath] string path = "") => path;

    public static IEnumerable<Item> Count(IEnumerable<string> words) =>
        from w in words group w by w.ToLowerInvariant() into g orderby g.Key select new Item(g.Key, g.Count());
}
