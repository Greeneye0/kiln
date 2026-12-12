// SPDX-License-Identifier: MIT
using static Kiln.ServerCharacterWire;

namespace Kiln;

internal sealed partial class ServerCharacterCodec
{
    private static string Qualified(string name, SkillNode node) =>
        FormattableString.Invariant($"{name}@{Math.Floor(node.UiX + 0.5)},{Math.Floor(node.UiY + 0.5)}");

    private Dictionary<string, SkillNode> Nodes()
    {
        var nodes = new Dictionary<string, SkillNode>(StringComparer.OrdinalIgnoreCase);
        var tree = SkillTree().Where(n => n.Type != SkillNodeType.Root);
        foreach (var group in tree.GroupBy(SkillName, StringComparer.OrdinalIgnoreCase))
        {
            if (group.Count() == 1) nodes.Add(group.Key, group.First());
            foreach (var node in group)
                if (!nodes.TryAdd(Qualified(group.Key, node), node))
                    throw new NotSupportedException($"Several '{group.Key}' skill nodes share this position.");
        }
        return nodes;
    }

    private int Unspent(ServerCharacterWire c, int spent) =>
        checked((c.Level - 1) * PointsPerLevel() + Books.Points(c.Knowledge) - spent);

    private void ApplySkills(ServerCharacterWire c, BuildValue build)
    {
        var nodes = Nodes();
        c.Skills = [];
        var spent = 0;
        foreach (var value in build.Nodes)
        {
            if (!nodes.TryGetValue(value.Name, out var node))
                throw new NotSupportedException($"Unknown or ambiguous skill '{value.Name}'. Use its English name followed by @x,y.");
            Require(value.Level <= Math.Max(1, node.MaxLevel), $"Invalid skill level for '{value.Name}'.");
            Require(c.Skills.TryAdd(node.Id, node.MaxLevel == 0 ? (byte)0 : (byte)value.Level), $"Repeated skill '{value.Name}'.");
            spent = checked(spent + node.Cost * value.Level);
        }
        var left = Unspent(c, spent);
        Require(left >= 0, "This skill build costs more points than the level and knowledge grant.");
        if (build.Unspent is { } requested && left != requested)
            throw new NotSupportedException($"The game derives unspent points from level, knowledge and skills ({left}, requested {requested}).");
    }

    private BuildValue CaptureSkills(ServerCharacterWire c)
    {
        var catalog = Nodes();
        var nodes = catalog.Values.DistinctBy(n => n.Id).ToDictionary(n => n.Id);
        var values = new List<SkillValue>();
        var spent = 0;
        foreach (var (id, raw) in c.Skills)
        {
            if (!nodes.TryGetValue(id, out var node)) throw new NotSupportedException("Saved skill missing from the server tree.");
            var level = node.MaxLevel == 0 ? 1 : raw;
            Require(level > 0 && level <= Math.Max(1, node.MaxLevel), "Saved skill level is outside the server tree.");
            var name = SkillName(node);
            values.Add(new(catalog.ContainsKey(name) ? name : Qualified(name, node), level));
            spent = checked(spent + node.Cost * level);
        }
        return new([.. values], Unspent(c, spent));
    }
}
