// SPDX-License-Identifier: MIT
// RulesPolicy.AllowFreeCrafting's [Comment] said free crafting is "currently unavailable without an authoritative transaction
// hook", wrong since 33.22's client path (DECISIONS, 12-21 2:48 PM; batch 6b). Kiln owns the comment lines of rules.json and
// writes them again when their text changes; everything else in an existing file stays. The fixture is a rules.json that
// Kiln 0.2.0-dev.33.24's own writer wrote (from one with an admin's values and keys Kiln does not know): the first 1.0
// start changes that comment line and allowCharacterFlight's two (its text and its default, since 0.2.0-dev.33.27: see
// FlightDefaultUpdateTests for the value) and nothing else, byte for byte, keeps every value, and a start after it writes
// nothing new.
using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Rules.Tests;

public sealed class RulesJsonCommentTests
{
    // Kiln.Rules starts its policy once per process: each start gets fresh Kiln assemblies (as NoClipPolicyStartupTests).
    private sealed class Fresh() : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName name) => name.Name!.StartsWith("Kiln.", StringComparison.Ordinal)
            ? LoadFromAssemblyPath(Path.Combine(Path.GetDirectoryName(typeof(RulesJsonCommentTests).Assembly.Location)!, name.Name + ".dll"))
            : null;
    }

    private static (byte[] File, string Values) Start(byte[] file)
    {
        var context = new Fresh();
        try
        {
            var assembly = context.LoadFromAssemblyPath(typeof(RulesJsonCommentTests).Assembly.Location);
            return ((byte[], string))assembly.GetType(typeof(RulesJsonCommentScenario).FullName!)!
                .GetMethod(nameof(RulesJsonCommentScenario.Start))!.Invoke(null, [file])!;
        }
        catch (TargetInvocationException e)
        {
            Assert.Fail(e.InnerException!.ToString());
            throw;
        }
        finally { context.Unload(); }
    }

    // What 33.24 wrote above allowFreeCrafting.
    private const string OldLine = "  // Allows requesting FreeCrafting; currently unavailable without an authoritative transaction hook.";

    // And above allowCharacterFlight, which the fixture's admin had turned on.
    private const string OldFlightLine =
        "  // The character itself may fly for a player (CharacterFlight). Off until the server turns it on: new, and tested on fewer setups than the rest.";

    private static string CommentOf(string property)
    {
        var comment = typeof(RulesPolicy).GetProperty(property)!.GetCustomAttribute<CommentAttribute>()!.Text;
        Assert.DoesNotContain("\n", comment, StringComparison.Ordinal);  // one comment line for one
        return "  // " + comment;
    }

    [Fact]
    public void A_rules_json_written_by_33_24_changes_only_the_comment_lines_kiln_reworded()
    {
        var fixture = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "rules-33.24.json"));
        var text = Encoding.UTF8.GetString(fixture);
        Assert.False(text.Contains('\r'), "the fixture is checked out with LF line ends (.gitattributes eol=lf)");
        Assert.False(fixture.AsSpan().StartsWith(Encoding.UTF8.Preamble), "Kiln writes no BOM");
        var lines = text.Split('\n');
        Assert.Single(lines, l => l == OldLine);
        var comment = CommentOf(nameof(RulesPolicy.AllowFreeCrafting));
        Assert.NotEqual(OldLine, comment);  // RED before: 33.24's text, which the 33.22 client path made wrong
        var expected = (string[])lines.Clone();
        expected[Array.IndexOf(lines, OldLine)] = comment;
        Assert.Single(lines, l => l == OldFlightLine);
        var flight = Array.IndexOf(lines, OldFlightLine);
        Assert.Equal(["  // Default: false", "  \"allowCharacterFlight\": true,"], lines[(flight + 1)..(flight + 3)]);
        expected[flight] = CommentOf(nameof(RulesPolicy.AllowCharacterFlight));
        expected[flight + 1] = "  // Default: true";

        var (once, values) = Start(fixture);
        Assert.Equal(string.Join('\n', expected), Encoding.UTF8.GetString(once));  // readable first
        Assert.Equal(Encoding.UTF8.GetBytes(string.Join('\n', expected)), once);    // then byte for byte
        // the admin's values, as the hand-made file gave them to 33.24 (allowFreeCrafting among them)
        Assert.Equal("True,False,True,0.25,80,250.5,False,0.5", values);
        // and the keys Kiln does not know, as written (in the byte comparison too)
        Assert.Contains("\"serverNote\": \"kept by Kiln, the admin's own\"", Encoding.UTF8.GetString(once));
        Assert.Contains("\"adminExtras\": { \"list\": [1, 2.50, 3], \"flag\": null, \"nested\": { \"a\": \"b\" } }", Encoding.UTF8.GetString(once));

        var (twice, again) = Start(once);
        Assert.Equal(once, twice);  // the next start writes nothing new
        Assert.Equal(values, again);
    }
}

// Runs only in RulesJsonCommentTests' fresh load context.
public static class RulesJsonCommentScenario
{
    public static (byte[] File, string Values) Start(byte[] file)
    {
        using var kiln = new KilnHarness();
        var path = Path.Combine(kiln.ConfigDirectory, "rules.json");
        File.WriteAllBytes(path, file);
        kiln.Run(RulesRuntime.StartPolicy);  // Kiln registers rules.json: reads it, writes it again where Kiln's form differs
        var p = RulesRuntime.Policy;
        var values = string.Join(",", new object[]
        {
            p.AllowNoClip, p.AllowFreeCrafting, p.AllowCharacterFlight, p.MinBuildCost, p.MaxGlideSpeed, p.MaxDigDamage, p.AllowWater,
            p.MinSkillCost,
        }.Select(v => Convert.ToString(v, CultureInfo.InvariantCulture)));
        return (File.ReadAllBytes(path), values);
    }
}
