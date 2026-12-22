// SPDX-License-Identifier: MIT
// allowCharacterFlight is true by default since 0.2.0-dev.33.27. Every earlier Kiln wrote the whole rules.json at its first
// start, "allowCharacterFlight": false included, so a new default alone would reach new installs only. A line that still
// stands as that Kiln wrote it takes the new default, once; whatever an admin did to it stays.
extern alias rulesapi;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Rules.Tests;

public sealed class FlightDefaultUpdateTests
{
    [Theory]
    [InlineData("untouched")]
    [InlineData("admins-word")]
    [InlineData("unwritable")]
    [InlineData("off-tick")]
    public void AnEarlierKilnsDefaultIsUpdatedOnceAndAnAdminsValueStays(string scenario) =>
        CreativePauseTests.InIsolation(typeof(Scenario), scenario);

    // Runs in fresh Kiln assemblies only (RulesJsonAdminCommentTests says why).
    private static class Scenario
    {
        // the lines as 33.26 and every version before it wrote them (seen in installed profiles)
        private const string Before =
            "  // The character itself may fly for a player (CharacterFlight). Off until the server turns it on: new, and tested on fewer setups than the rest.\n" +
            "  // Default: false\n";
        private const string Off = "  \"allowCharacterFlight\": false,\n", On = "  \"allowCharacterFlight\": true,\n";

        public static void Run(string scenario)
        {
            using var kiln = new KilnHarness();
            // the file as this version writes it, and the block above the entry in it
            var fresh = Path.Combine(kiln.ConfigDirectory, "rules-fresh.json");
            Assert.True(Read("rules-fresh"));
            var today = File.ReadAllText(fresh);
            var end = today.IndexOf(On, StringComparison.Ordinal);
            var start = today.LastIndexOf("\n\n", end, StringComparison.Ordinal) + 2;
            Assert.InRange(start, 2, end - 1);
            var words = today[start..end];
            Assert.EndsWith("  // Default: true\n", words);

            switch (scenario)
            {
                case "untouched":
                {
                    Write("rules-old", Before + Off);
                    Assert.True(Read("rules-old"));
                    Assert.Equal(Today("rules-old"), Text("rules-old"));  // Kiln's own text of today, nothing of the old one left
                    Assert.Single(kiln.Logs, l => l.Text.Contains("allowCharacterFlight was false", StringComparison.Ordinal));

                    // once: a false set after it is the admin's, now and at the next start
                    File.WriteAllText(PathOf("rules-old"), Text("rules-old").Replace(On, Off, StringComparison.Ordinal));
                    Reload("rules-old");
                    Assert.False(Value("rules-old"));
                    Assert.Equal(Today("rules-old").Replace(On, Off, StringComparison.Ordinal), Text("rules-old"));
                    Write("rules-next", words + Off);  // the same file at a later start
                    Assert.False(Read("rules-next"));
                    Assert.Equal(Today("rules-next").Replace(On, Off, StringComparison.Ordinal), Text("rules-next"));

                    // turned on before: stays on, with today's words
                    Write("rules-on", Before + On);
                    Assert.True(Read("rules-on"));
                    Assert.Equal(Today("rules-on"), Text("rules-on"));
                    Assert.Single(kiln.Logs, l => l.Text.Contains("allowCharacterFlight was false", StringComparison.Ordinal));
                    break;
                }
                case "admins-word":
                {
                    // a comment of the admin's at the line says they looked at it
                    foreach (var (id, block, kept) in new[]
                    {
                        ("rules-above", "  // ours: nobody flies here\n" + Before + Off, "  // ours: nobody flies here\n" + words + Off),
                        ("rules-below", Before + "  // ours: nobody flies here\n" + Off, words + "  // ours: nobody flies here\n" + Off),
                        ("rules-behind", Before + Off.Replace(",\n", ", // ours\n", StringComparison.Ordinal), words + Off.Replace(",\n", ", // ours\n", StringComparison.Ordinal)),
                        ("rules-under", Before + Off + "  // ours: nobody flies here\n", words + Off + "\n  // ours: nobody flies here\n"),
                        ("rules-bare", Off, words + Off),  // Kiln's comment taken out
                    })
                    {
                        Write(id, block);
                        Assert.False(Read(id), id);
                        Assert.Equal(With(id, kept), Text(id));
                    }
                    // a file of one's own, and one that gives the key twice (the last counts)
                    File.WriteAllText(PathOf("rules-short"), """{ "allowCharacterFlight": false }""");
                    Assert.False(Read("rules-short"));
                    Write("rules-twice", Before + On + Before + Off);
                    Assert.False(Read("rules-twice"));
                    Assert.DoesNotContain(kiln.Logs, l => l.Text.Contains("allowCharacterFlight was false", StringComparison.Ordinal));
                    break;
                }
                case "unwritable":
                {
                    // Kiln cannot write the file (a folder stands where its temporary file goes): the new default applies, the file
                    // stays whole, and a comment of the admin's keeps the old value
                    Write("rules-held", Before + Off);
                    var old = Text("rules-held");
                    Directory.CreateDirectory(PathOf("rules-held") + ".tmp");
                    Assert.True(Read("rules-held"));
                    Assert.Equal(old, Text("rules-held"));
                    Write("rules-held", "  // ours: nobody flies here\n" + Before + Off);
                    Reload("rules-held");
                    Assert.False(Value("rules-held"));
                    Assert.Equal(With("rules-held", "  // ours: nobody flies here\n" + Before + Off), Text("rules-held"));
                    break;
                }
                case "off-tick":
                {
                    // a mod's task that asks before the file is registered gets the new default already; nothing is written
                    Write("rules", Before + Off);
                    var old = Text("rules");
                    Assert.True(rulesapi::Kiln.Rules.Policy.AllowCharacterFlight);
                    Assert.Null(Config.Find("rules"));
                    Assert.Equal(old, Text("rules"));
                    Assert.DoesNotContain(kiln.Logs, l => l.Text.Contains("allowCharacterFlight was false", StringComparison.Ordinal));
                    // the first read on the tick registers it: updated and said once
                    Assert.True(kiln.Run(() => rulesapi::Kiln.Rules.Policy.AllowCharacterFlight));
                    Assert.Equal(Today("rules"), Text("rules"));
                    Assert.Single(kiln.Logs, l => l.Text.Contains("allowCharacterFlight was false", StringComparison.Ordinal));
                    break;
                }
                default:
                    throw new ArgumentException(scenario);
            }

            string PathOf(string id) => Path.Combine(kiln.ConfigDirectory, id + ".json");
            string Text(string id) => File.ReadAllText(PathOf(id));
            string Today(string id) => today.Replace("// rules-fresh:", $"// {id}:", StringComparison.Ordinal);
            string With(string id, string block) => Today(id).Replace(words + On, block, StringComparison.Ordinal);
            void Write(string id, string block) => File.WriteAllText(PathOf(id), With(id, block));
            bool Read(string id) => kiln.Run(() => Config.Register<RulesPolicy>(name: id).Value.AllowCharacterFlight);
            bool Value(string id) => kiln.Run(() => ((ModConfig<RulesPolicy>)Config.Find(id)!).Value.AllowCharacterFlight);
            void Reload(string id) => kiln.Run(() => Config.Find(id)!.Reload());
        }
    }
}
