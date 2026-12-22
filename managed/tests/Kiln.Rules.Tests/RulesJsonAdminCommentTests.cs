// SPDX-License-Identifier: MIT
// A server admin's own comments in rules.json stay; Kiln's comments are written anew, also the ones an earlier Kiln
// worded differently (with no schema snapshot to tell them by: a rules.json copied to another server).
using System.Reflection;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Rules.Tests;

public sealed class RulesJsonAdminCommentTests
{
    [Fact]
    public void Admin_comments_stay_and_an_earlier_Kilns_comment_is_replaced() =>
        CreativePauseTests.InIsolation(typeof(Scenario), "rules");

    // Runs in fresh Kiln assemblies only: KilnHarness installs its backend for the life of the process, and the other tests
    // of this project that run after it would then meet that backend.
    private static class Scenario
    {
        public static void Run(string name)
        {
            using var kiln = new KilnHarness();
            var path = Path.Combine(kiln.ConfigDirectory, name + ".json");
            kiln.Run(() => { Config.Register<RulesPolicy>(name: name); });
            var current = File.ReadAllText(path);
            var now = "  // " + typeof(RulesPolicy).GetProperty(nameof(RulesPolicy.AllowFreeCrafting))!.GetCustomAttribute<CommentAttribute>()!.Text;
            // what 33.24 wrote, and what 33.25 and 33.26 did
            string[] earlier =
            [
                "  // Allows requesting FreeCrafting; currently unavailable without an authoritative transaction hook.",
                "  // Allows requesting FreeCrafting: a craft from a crafting menu (inventory, crafting station, NPC crafter) takes no materials, " +
                "paid on the server. A recipe's water and a production station's cycle (smelter, loom, ...) still cost. Craft lights up " +
                "without the materials only in a game with Kiln.",
            ];
            var mine = current.Replace("  \"allowFreeCrafting\"", "  // ours: off during the event\n  \"allowFreeCrafting\"", StringComparison.Ordinal)
                .Replace("\"allowWater\": true,", "\"allowWater\": true, // ours: keep", StringComparison.Ordinal);
            Assert.Contains("// ours: off", mine);
            Assert.Contains("// ours: keep", mine);

            // as the earlier Kiln wrote it, with the admin's lines, and no snapshot beside it
            for (var i = 0; i < earlier.Length; i++)
            {
                var copy = "rules-copy" + i;
                var other = Path.Combine(kiln.ConfigDirectory, copy + ".json");
                var theirs = mine.Replace(now, earlier[i], StringComparison.Ordinal).Replace("// rules:", $"// {copy}:", StringComparison.Ordinal);
                Assert.Contains(earlier[i], theirs);
                File.WriteAllText(other, theirs);
                kiln.Run(() => { Config.Register<RulesPolicy>(name: copy); });
                Assert.Equal(mine.Replace("// rules:", $"// {copy}:", StringComparison.Ordinal), File.ReadAllText(other));
            }

            File.WriteAllText(path, mine);
            kiln.Run(() => Config.Find(name)!.Reload());
            Assert.Equal(mine, File.ReadAllText(path));
        }
    }
}
