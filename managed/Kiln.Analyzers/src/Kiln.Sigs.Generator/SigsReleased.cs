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
        foreach (var line in released.Select(l => l.Trim()).Where(l => l.Length > 0 && l[0] != '#'))
        {
            var key = Key(line);
            now.TryGetValue(key, out var current);
            if (current == line) continue;
            var type = DefaultRoot + "." + key.Substring(key.IndexOf(' ') + 1);
            var what = current is null ? "its sigdb description is gone" : $"its sigdb description now gives `{current}`";
            var fix = key.StartsWith("struct ", StringComparison.Ordinal)
                ? "Put the struct back as released and declare the new layout under a new name in \"structs\" (the released name with 2 behind it)."
                : "Put the descriptor back as released and describe the new shape under a new symbol name (the released one with 2 behind it), " +
                  "which becomes a new type. The released type is then refused on the new game build by the core's fingerprint check; where " +
                  "that cannot tell the shapes apart, hold sig/<symbol> in the build's record (docs/kiln/sigport.md, \"Holds\").";
            problems.Add($"{type} was released as `{line}` and {what}. A released Kiln.Sigs type never changes. {fix}");
        }
        return problems;
    }
}
