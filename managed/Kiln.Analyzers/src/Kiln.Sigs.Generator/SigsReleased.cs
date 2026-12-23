// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Linq;

namespace Kiln.Sigs.Generator;

/// <summary>
/// Kiln.Sigs' released types (managed/services/Kiln.Sigs/Sigs.released.txt, one line per class and struct a release has
/// shipped, with its shape). A released type never changes: when a game update changes a function's shape, the released
/// descriptor stays and is refused on that build, and the new shape gets a new name
/// (docs/kiln/modding/contract.md, "Typed game functions"). The regeneration of Sigs.g.cs asks
/// <see cref="ReleasedProblems"/> first.
/// </summary>
internal static partial class SigsEmitter
{
    /// <summary>One line per struct and class of the model: <c>kind Name shape</c>. The shape is what a mod compiled against
    /// and what the call does with it: C# types and names, where the values travel, and whether there is an Invoke. A
    /// function's fingerprint (<c>abi</c>) and its symbol patterns are not part of it.</summary>
    public static IEnumerable<string> Shapes(SigsModel m, string root = DefaultRoot)
    {
        string Cs(SigType t) => CsType(t, root).Replace($"global::{root}.", "");
        foreach (var s in m.Structs.Values.Where(s => !s.External).OrderBy(s => s.Name, StringComparer.Ordinal))
            yield return $"struct {Pascal(s.Name)} size={s.Size} align={s.Align} fields=" +
                         string.Join(",", s.Fields.Select(f => $"{Pascal(f.Name)}:{FieldType(f.Type)}@{f.Offset}"));
        foreach (var d in m.Sigs.Values)
        {
            var (area, name) = NameOf(d.Symbol);
            yield return $"sig {area}.{name} symbol={d.Symbol} returns={Cs(d.Ret)}({d.Ret.Kind} {d.Ret.Size}{(d.Sret ? " hidden-buffer" : "")}) " +
                         $"invoke={d.Invoke} args=" + string.Join(",", d.Args.Select(a => $"{a.Name}:{Cs(a.Type)}({a.Type.Kind} {a.Type.Size})"));
        }
    }

    /// <summary>What to do about every released line the model no longer matches (empty: nothing released changed).</summary>
    public static List<string> ReleasedProblems(SigsModel m, IEnumerable<string> released)
    {
        static string Key(string line) => string.Join(" ", line.Split(' ').Take(2));
        var now = Shapes(m).ToDictionary(Key, StringComparer.Ordinal);
        var problems = new List<string>();
        // the first free name for the new shape: Count2, then Count3
        string Next(string name, Func<string, bool> taken)
        {
            for (var n = 2; ; n++)
                if (!taken(name + n)) return name + n;
        }
        foreach (var line in released.Select(l => l.Trim()).Where(l => l.Length > 0 && l[0] != '#'))
        {
            var key = Key(line);
            now.TryGetValue(key, out var current);
            if (current == line) continue;
            var name = key.Substring(key.IndexOf(' ') + 1);
            var what = current is null ? "its sigdb description is gone" : $"its sigdb description now gives `{current}`";
            const string after = "Then run KILN_SIGS_REGEN=1 dotnet test managed/Kiln.Analyzers/tests/Kiln.Sigs.Generator.Tests and commit Sigs.g.cs " +
                                 "with the new type's PublicAPI.Unshipped.txt lines. Do not edit Sigs.released.txt or PublicAPI.Shipped.txt";
            string fix;
            if (key.StartsWith("struct ", StringComparison.Ordinal))
            {
                var next = Next(name, n => now.ContainsKey("struct " + n));
                fix = $"Do this: (1) in sigdb/symbols, put \"{name}\" under \"structs\" back as it was released. (2) Declare the new layout there as " +
                      $"\"{next}\", and give every function that uses it a new name too (its shape changed with it). (3) {after}.";
            }
            else
            {
                var symbol = line.Split(' ').FirstOrDefault(p => p.StartsWith("symbol=", StringComparison.Ordinal))?.Substring("symbol=".Length) ?? name;
                var next = Next(symbol, n => m.Sigs.ContainsKey(n));
                var (area, member) = NameOf(next);
                fix = $"Do this: (1) in sigdb/symbols, put the description of \"{symbol}\" back as it was released. (2) Describe the new shape as " +
                      $"\"{next}\", which becomes the new type {DefaultRoot}.{area}.{member}. (3) {after}. The released type is then refused on the " +
                      $"new game build by the core's fingerprint check; where that cannot tell the two shapes apart (f32 against f64), hold sig/{symbol} " +
                      "in that build's record (docs/kiln/sigport.md, \"Holds\").";
            }
            problems.Add($"{DefaultRoot}.{name} was released as `{line}` and {what}. A released Kiln.Sigs type never changes. {fix}");
        }
        return problems;
    }
}
